using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS10 (2) CAUSE EXPLORE (S0-PLAN FS10 (2); no bar, numbers for the cause): far brightness and grain at orbit_nadir on the CPU twin.
    // Geometry as the scene's orbit_nadir: the light volume laid about the chart origin (FieldScene lay_centre (0, 0)), the scene's sun,
    // nadir rays at the 95 m orbit footprint (FS9-CAUSE-FAR 0), on a 32 x 32 pixel grid in the Cu field (cover from the map) and in the
    // high Cu region's core. Per pixel the far ray of FieldLightTests.FarRay (4 m steps, the coverage step, the light estimator SunTau)
    // with J split into its parts, weighted by each sample's alpha increment:
    //   tau_near (the near tap), up(q) (the cascade above the tap end), T = tau_c mu0 (the slab depth of the multiple scattering), and the
    //   radiance parts: single sun scattering, Eddington sun, Eddington sky.
    // Grain split: the high-pass (pixel minus its 3 x 3 mean) rms of alpha, of J = L / alpha (covered pixels) and the two terms of the
    // rendered radiance's high-pass, J_mean hp(alpha) and alpha_mean hp(J). Dark pits: covered pixels with J below half the median J,
    // their share and their mean tau_near against the rest.
    // The same with the near tap's query at the footprint max(w_F, ln / 2) (the fill's tap rule) instead of w_F (the FS10 (2) candidate).
    // Read noise: the far share's column mean at beta = 1 with the footprint read g perturbed by +-0.03 (uniform, hashed per point) against
    // the unperturbed one (a bias = a nonlinear response of the far rule to read differences, the GPU's filter included).
    [TestClass]
    public class Fs10FarExplore
    {
        private const float W = 95f, PixelM = 95f;
        private const int N = 32;
        private const float SunE = (float)Math.PI * 0.97f, SkyA = 0.30f;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static Func<int, int, int, int, float[]> Stored(FieldLightVolume v, FieldLight.Extinction ext, Dictionary<long, float[]> memo)
        {
            return (c, i, j, k) =>
            {
                long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                float[] val;
                if (!memo.TryGetValue(key, out val))
                {
                    float up, down;
                    v.FillTau(c, i, j, k, ext, out up, out down);
                    val = new[] { FieldLightVolume.Encode(up), FieldLightVolume.Encode(down) };
                    memo[key] = val;
                }
                return val;
            };
        }

        private sealed class Px
        {
            public double L, A, WSum, TauN, Up, Tmu, Single, Edd, Sky, Level;
        }

        private static Px Ray(DensityFieldSlice f, FieldLight.Cover cover, FieldLightVolume v, Func<int, int, int, int, float[]> stored, float x, float y,
            float cosT, float sunZ, bool tapAtHalfLength)
        {
            const float de = 4f;
            var px = new Px();
            CoverageMarchState st = CoverageMarchState.Start();
            bool before = false;
            float zLast = 0f, mu0 = FieldLight.Mu0(v.LightZ);
            for (float z = v.ZTopM - 0.5f * de; z > v.ZBaseM; z -= de)
            {
                float clear;
                CoverageSample s = f.Sample(x, y, z, W, de, 0f, 0f, -1f, 0f, out clear);
                if (!(s.CVol > 0f)) continue;
                float alphaO = before ? CoverageMarch.OverlapAlpha(zLast - z, f.LastUnionLvM, 0f, s.LPar) : 1f;
                // SunTau with the tap's footprint as a switch
                float ln = FieldLight.NearLength(v, x, y, z, W), tauN = 0f;
                if (ln > 0f)
                {
                    float k, beta;
                    float wt = tapAtHalfLength ? Math.Max(W, 0.5f * ln) : W;
                    float c = cover(x + v.LightX * 0.5f * ln, y + v.LightY * 0.5f * ln, z + v.LightZ * 0.5f * ln, wt, 0f, out k, out beta);
                    tauN = FieldLight.NearTau(c, k, ln, beta);
                }
                float qx = x + v.LightX * ln, qy = y + v.LightY * ln, qz = z + v.LightZ * ln;
                float level = v.Level(qx, qy, W), up, down;
                int fetches;
                v.Read(qx, qy, qz, level, stored, out up, out down, out fetches);
                float tauS = tauN + up, tauC = up + down;
                float sun, sky;
                FieldLight.Sources(cosT, tauS, tauC, v.LightZ, sunZ, 1f, out sun, out sky);
                float single = FieldLight.Phase(cosT) * (float)Math.Exp(-tauS);
                s.Omega0 = 1f;
                if (!(s.LPar > 0f)) s.LPar = 100f;
                float tb = CoverageMarch.ExpectedTransmittance(st);
                CoverageMarch.Step(ref st, s, de, alphaO, MarchRgb.Grey(SunE * sun + SkyA * sky), ContinuousMedia.None);
                double wgt = Math.Max(tb - CoverageMarch.ExpectedTransmittance(st), 0f);
                px.WSum += wgt;
                px.TauN += wgt * tauN;
                px.Up += wgt * up;
                px.Tmu += wgt * tauC * mu0;
                px.Single += wgt * SunE * single;
                px.Edd += wgt * SunE * (sun - single);
                px.Sky += wgt * SkyA * sky;
                px.Level += wgt * level;
                before = true;
                zLast = z;
                if (CoverageMarch.ExpectedTransmittance(st) < 1e-3f) break;
            }
            px.L = st.L.R;
            px.A = 1 - CoverageMarch.ExpectedTransmittance(st);
            return px;
        }

        private static void Grid(string name, DensityFieldSlice f, float x0, float y0, bool tapHalf)
        {
            float sx, sy, sz;
            FieldSlicePoses.SunLocal(out sx, out sy, out sz);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var v = new FieldLightVolume(0f, 0f, zb, zt, sx, sy, sz);
            FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
            Func<int, int, int, int, float[]> stored = Stored(v, ext, new Dictionary<long, float[]>());
            FieldLight.Cover cover = FieldLight.FieldCover(f);
            float cosT = -sz;
            var pxs = new Px[N * N];
            for (int j = 0; j < N; j++)
                for (int i = 0; i < N; i++)
                    pxs[j * N + i] = Ray(f, cover, v, stored, x0 + (i + 0.5f) * PixelM, y0 + (j + 0.5f) * PixelM, cosT, sz, tapHalf);
            // covered pixels (the scene's CoveredAlpha 0.05)
            double aSum = 0, jSum = 0, w = 0, tn = 0, upS = 0, tm = 0, si = 0, ed = 0, sk = 0, lv = 0;
            int cov = 0;
            var js = new List<double>();
            var a = new double[N * N];
            var jv = new double[N * N];
            for (int p = 0; p < N * N; p++)
            {
                Px q = pxs[p];
                a[p] = q.A;
                aSum += q.A;
                jv[p] = q.A >= 0.05 ? q.L / q.A : double.NaN;
                if (q.A < 0.05) continue;
                cov++;
                jSum += q.L / q.A;
                js.Add(q.L / q.A);
                w += q.WSum;
                tn += q.TauN;
                upS += q.Up;
                tm += q.Tmu;
                si += q.Single;
                ed += q.Edd;
                sk += q.Sky;
                lv += q.Level;
            }
            js.Sort();
            double median = js.Count > 0 ? js[js.Count / 2] : 0;
            int pits = 0;
            double pitTau = 0, restTau = 0, pitT = 0, restT = 0, pitA = 0, restA = 0;
            for (int p = 0; p < N * N; p++)
            {
                Px q = pxs[p];
                if (q.A < 0.05) continue;
                double tauNp = q.WSum > 0 ? q.TauN / q.WSum : 0, tP = q.WSum > 0 ? q.Tmu / q.WSum : 0;
                if (q.L / q.A < 0.5 * median)
                {
                    pits++;
                    pitTau += tauNp;
                    pitT += tP;
                    pitA += q.A;
                }
                else
                {
                    restTau += tauNp;
                    restT += tP;
                    restA += q.A;
                }
            }
            // high-pass rms (pixel minus its 3 x 3 mean) over interior pixels: alpha everywhere, J where the 3 x 3 is covered
            double hpA = 0, hpJ = 0, nA = 0, nJ = 0;
            for (int j = 1; j < N - 1; j++)
                for (int i = 1; i < N - 1; i++)
                {
                    double ma = 0, mj = 0;
                    bool allJ = true;
                    for (int b = -1; b <= 1; b++)
                        for (int c = -1; c <= 1; c++)
                        {
                            ma += a[(j + b) * N + i + c];
                            double jj = jv[(j + b) * N + i + c];
                            if (double.IsNaN(jj)) allJ = false;
                            else mj += jj;
                        }
                    double da = a[j * N + i] - ma / 9;
                    hpA += da * da;
                    nA++;
                    if (allJ)
                    {
                        double dj = jv[j * N + i] - mj / 9;
                        hpJ += dj * dj;
                        nJ++;
                    }
                }
            double rA = Math.Sqrt(hpA / Math.Max(nA, 1)), rJ = Math.Sqrt(hpJ / Math.Max(nJ, 1));
            double meanA = aSum / (N * N), meanJ = cov > 0 ? jSum / cov : 0;
            Console.WriteLine(name + (tapHalf ? " [tap at max(w_F, ln / 2)]" : " [tap at w_F]") + ": alpha mean " + F(meanA) + ", covered px " + cov +
                              ", J = L / alpha mean " + F(meanJ) + " (median " + F(median) + ")");
            if (w > 0)
                Console.WriteLine("  J parts (alpha-weighted, covered px): tau_near " + F(tn / w) + ", up(q) " + F(upS / w) + ", T = tau_c mu0 " + F(tm / w) +
                                  ", level " + F(lv / w) + "; radiance single sun " + F(si / w) + ", Eddington sun " + F(ed / w) + ", Eddington sky " + F(sk / w));
            Console.WriteLine("  grain: hp rms alpha " + F(rA) + ", J " + F(rJ) + " (" + nJ + " px); rendered L terms: J_mean hp(alpha) " + F(meanJ * rA) +
                              ", alpha_mean hp(J) " + F(meanA * rJ));
            int rest = cov - pits;
            Console.WriteLine("  dark pits (J < median / 2): " + pits + " of " + cov + ", mean tau_near " + F(pits > 0 ? pitTau / pits : 0) + " vs the rest " +
                              F(rest > 0 ? restTau / rest : 0) + "; T " + F(pits > 0 ? pitT / pits : 0) + " vs " + F(rest > 0 ? restT / rest : 0) + "; alpha " +
                              F(pits > 0 ? pitA / pits : 0) + " vs " + F(rest > 0 ? restA / rest : 0));
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreFarBrightnessAndGrainSplit()
        {
            // cu_field: a patch away from the high region and the deck; cu_high: its core (r < HighR - EdgeZoneM)
            float fx = -16000f, fy = -16000f;
            float hx = FieldWeatherMap.HighX - 0.5f * N * PixelM, hy = FieldWeatherMap.HighY - 0.5f * N * PixelM;
            // (the tap at max(w_F, ln / 2) changed no number on the FS9 state, 2026-12-07: the tap is clamped to the short path up; kept as a
            // switch of Ray, run with false only)
            foreach (bool tapHalf in new[] { false })
            {
                Grid("product cu_field", DensityFieldSliceTests.Field, fx, fy, tapHalf);
                Grid("product cu_high", DensityFieldSliceTests.Field, hx, hy, tapHalf);
                Grid("fs7form cu_field", Fs7FieldTests.Fs7FormField, fx, fy, tapHalf);
                Grid("fs7form cu_high", Fs7FieldTests.Fs7FormField, hx, hy, tapHalf);
            }
        }

        // The far share's column mean at beta = 1 (orbit footprint) of the Cu genus at forced cover, with the footprint read's g perturbed by
        // +-amp (uniform, hashed per column) or not: the product's DomeShare far branch (FootAt, Dome, BillowDisp, FarShare) with the
        // perturbation between the read and the dome.
        private static double ColumnFarMean(DensityFieldSlice f, float cover, float amp, int seed)
        {
            FieldType t = f.Types[0];
            var fp = new float[4];
            var r = new Random(seed);
            double sum = 0;
            int n = 0;
            for (int p = 0; p < 3000; p++)
            {
                float x = -60000f + (float)r.NextDouble() * 40000f, y = -60000f + (float)r.NextDouble() * 40000f;
                float noise = amp * (2f * (float)r.NextDouble() - 1f);
                f.FootAt(t, x, y, W, fp);
                fp[0] += noise;
                float lod = f.FootLod(t, W);
                float v = Math.Max(f.Foot.VarianceAt(lod), FootprintField.VarianceMin);
                for (int k = 0; k < 24; k++)
                {
                    float z = t.BaseM + (k + 0.5f) / 24f * (t.TopM - t.BaseM);
                    float baseM, semiH, rimM, excess, qd, nh, nv, rampM, capM, gf;
                    f.Dome(t, cover, fp, z, out baseM, out semiH, out rimM, out excess, out qd, out nh, out nv, out rampM, out capM, out gf, W);
                    float disp = f.BillowDisp(t, x, y, z, baseM, t.BillowAmp * semiH, W);
                    float u;
                    sum += f.FarShare(t, gf, fp[0] * (float)Math.Sqrt(v), v, z, baseM, capM, rimM, disp, t.BandM, 0f, out u, f.ModResidual(lod));
                    n++;
                }
            }
            return sum / n;
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreFarShareReadNoiseBias()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            foreach (float cover in new[] { 0.30f, 0.70f })
            {
                double c0 = ColumnFarMean(f, cover, 0f, 3), c1 = ColumnFarMean(f, cover, 0.03f, 3), c2 = ColumnFarMean(f, cover, 0.06f, 3);
                Console.WriteLine("Cu cover " + cover + ": far share column mean " + F(c0) + ", with g read noise +-0.03 " + F(c1) + " (x" + F(c1 / c0) + "), +-0.06 " + F(c2) +
                                  " (x" + F(c2 / c0) + ")");
            }
        }
    }
}
