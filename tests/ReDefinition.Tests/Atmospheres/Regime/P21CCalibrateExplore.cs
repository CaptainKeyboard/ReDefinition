using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21C, D-P21C-4: THE DERIVATION SCRIPT of the calibrated cover threshold table ClimateTable.CoverBDerived (category Explore; the
    // production code is read, the table is printed and then pasted into ClimateTable and RdfTraceCommon.cginc, whose equality test
    // compares them). The closure C = 0.5 (1 + tanh(A (r - B))) keeps its slope A; its threshold B per height class (low / mid / high) and
    // band is found so that the LONG-TERM MEAN cover in the GOCCP LIDAR VIEW (P21CCoverExplore.LidarView, the view the validation probe
    // judges) matches CALIPSO-GOCCP's band value (P14-TARGETS T1-2) in every band 0-90 deg.
    // THE SAMPLE: its own (seed 4242, 16 key UTs, 60 area-uniform points per band and hemisphere), not the validation probe's (seed 2121).
    // The RDF field does not depend on B, so its texel RH is computed once; each evaluation reruns only the diagnosis and the lidar view.
    // THE INVERSION: damped Newton on the band means, the slope per class from a finite difference (all bands of the class moved by dB),
    // the cross-class coupling (attenuation of the lidar by higher layers) by iterating; steps <= 0.1, B in [0.30, 1.30] (low) / [0.30, 1.00] (mid, high); ends at a largest
    // error <= 0.005 or after MaxIter. Output: the console and P21C_CAL_OUT (the table as C# and HLSL lines, the per-band residuals).
    [TestClass]
    public class P21CCalibrateExplore
    {
        private const int Keys = 16, PerBand = 60, Bands = 9, MaxIter = 14, Seed = 4242;
        // THE UPPER BOUND PER CLASS (D-P21C-5 / D-P21C-7): B is the box-mean ratio q_t / q_s at which half the box is cloudy. For a
        // SYMMETRIC sub-box distribution that is B = 1, so for the stratiform MID and HIGH classes (As / Ns / Ac, Cs / Cc / Ci) B <= 1.00 is
        // the bound [CLAUDE: near-symmetric PDFs]; the LOW class keeps 1.30 (positively skewed shallow-cumulus PDFs put the median below the
        // mean, B > 1 possible: Tompkins 2002 beta PDF, as P21C-R6-CHECK 3 notes). (The 1.30 bound for all classes let the 0-10 deg mid
        // threshold run to 1.30 once the tropical Cb filled the lidar mid: no Ns / As / Ac there, the I11 Ns + Sc force test broke.)
        private const double DB = 0.02, StepMax = 0.1, BMin = 0.30, BMaxLow = 1.30, BMaxStratiform = 1.00, Damp = 0.8;

        private sealed class Tx
        {
            internal int Band, Key;
            internal double La, Lo;
            internal readonly double[] Rh = new double[3];
        }

        private static string F(double v, string fmt = "0.000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void TheCoverThresholdsFromGoccp()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double sv = b.Sv;
            double[] keyUts = P19RdfTests.KeyUts(Keys, Seed);
            var tx = new List<Tx>();
            var snaps = new SkeletonSnapshot[Keys];
            string cacheDir = Environment.GetEnvironmentVariable("P21C_CAL_CACHE");
            if (!string.IsNullOrEmpty(cacheDir)) Directory.CreateDirectory(cacheDir);
            else cacheDir = null;
            string tm = Environment.GetEnvironmentVariable("P21C_CAL_TRACE_MAX");
            int traceMax = string.IsNullOrEmpty(tm) ? Keys : int.Parse(tm, CultureInfo.InvariantCulture), traced = 0, missing = 0;
            for (int k = 0; k < Keys; k++)
            {
                var rng = new Random(Seed + k);
                var pts = new List<Tx>();
                for (int bnd = 0; bnd < Bands; bnd++)
                    for (int hemi = 0; hemi < 2; hemi++)
                        for (int i = 0; i < PerBand; i++)
                        {
                            double s0 = Math.Sin(bnd * 10.0 * Math.PI / 180.0), s1 = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0);
                            double latDeg = Math.Asin(s0 + rng.NextDouble() * (s1 - s0)) * 180.0 / Math.PI * (hemi == 0 ? 1.0 : -1.0);
                            double lonDeg = rng.NextDouble() * 360.0 - 180.0;
                            int texel = L0Cube.TexelAt(latDeg, lonDeg);
                            double la, lo;
                            P19RdfTests.Arrival(texel, out la, out lo);
                            pts.Add(new Tx { Band = bnd, Key = k, La = la, Lo = lo });
                        }
                snaps[k] = s.At(keyUts[k]);
                // GEN-1 item 3: the traced RH per key can be kept in P21C_CAL_CACHE (the RDF field does not depend on the diagnosis), so the
                // 16 keys are traced over several invocations under the runner's 10-minute hang limit; P21C_CAL_TRACE_MAX new keys per
                // invocation; the fit runs only when every key is in the cache
                string keyFile = cacheDir == null ? null : Path.Combine(cacheDir, "key" + k + "_" + F(keyUts[k], "0") + ".rh");
                if (keyFile != null && File.Exists(keyFile))
                {
                    double[] v = File.ReadAllLines(keyFile).Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                    Assert.AreEqual(3 * pts.Count, v.Length, keyFile);
                    for (int i = 0; i < pts.Count; i++)
                        for (int m = 0; m < 3; m++) pts[i].Rh[m] = v[3 * i + m];
                    tx.AddRange(pts);
                    continue;
                }
                if (traced >= traceMax)
                {
                    missing++;
                    continue;
                }
                var cache = new RdfGridRasterCache(s);
                var cpu = new RdfGridCpu(s, keyUts[k], cache.Get);
                Parallel.For(0, pts.Count, i =>
                {
                    Tx t = pts[i];
                    int texel = L0Cube.TexelAt(t.La * 180.0 / Math.PI, t.Lo * 180.0 / Math.PI);
                    for (int m = 0; m < 3; m++) t.Rh[m] = Math.Max(0.0, Math.Min(1.0, cpu.TexelDouble(texel, m)));
                });
                tx.AddRange(pts);
                cache.Clear();
                traced++;
                if (keyFile != null)
                    File.WriteAllLines(keyFile, pts.SelectMany(t => t.Rh).Select(x => x.ToString("R", CultureInfo.InvariantCulture)));
                Console.WriteLine("key " + k + " traced");
            }

            if (missing > 0)
            {
                Console.WriteLine(missing + " keys still to trace (P21C_CAL_TRACE_MAX " + traceMax + "): run again");
                return;
            }
            // one evaluation: per band the lidar-view means (low, mid, high) and the total cover
            Func<double[], double[,]> eval = bv =>
            {
                var ct = new ClimateTable(bv);
                var sum = new double[Bands, 4];
                var cnt = new int[Bands];
                var lid = new double[tx.Count, 4];
                Parallel.For(0, tx.Count, () => new SkeletonSample(), (i, ls, sc) =>
                {
                    Tx t = tx[i];
                    var rec = new I1Record();
                    RegimeTexel.Diagnose(s, snaps[t.Key], t.La, t.Lo, t.Rh[0], t.Rh[1], t.Rh[2], sc, rec, lv, null, null, ct);
                    double[] l = new double[3], na = new double[3], fa = new double[3];
                    P21CCoverExplore.LidarView(rec, sv, 3.0, l, na, fa);
                    lid[i, 0] = l[0];
                    lid[i, 1] = l[1];
                    lid[i, 2] = l[2];
                    lid[i, 3] = rec["total_cover"];
                    return sc;
                }, sc => { });
                for (int i = 0; i < tx.Count; i++)
                {
                    for (int c = 0; c < 4; c++) sum[tx[i].Band, c] += lid[i, c];
                    cnt[tx[i].Band]++;
                }
                for (int bnd = 0; bnd < Bands; bnd++)
                    for (int c = 0; c < 4; c++) sum[bnd, c] /= Math.Max(1, cnt[bnd]);
                return sum;
            };

            var o = new StringBuilder();
            Action<string> W = line =>
            {
                Console.WriteLine(line);
                o.AppendLine(line);
            };
            // THE TARGETS per threshold class: the LOW threshold is fitted to GOCCP's TOTAL cover (the column's cover, free of the lidar's
            // attenuation), the mid and high thresholds to the lidar-view mid and high cover. Reason (measured, first derivation run): with every
            // mid / high layer at HRW01's MEAN tau (4-9, above the lidar's 3) any upper cloud hides the low cloud completely, so matching the
            // LIDAR low forced a near-overcast low deck and a total of 0.99 at 40-70 deg (GOCCP 0.80); real thin cirrus is transparent. The
            // lidar low is then reported, not fitted.
            Func<double[,], int, int, double> model = (mm, bnd, c) => c == 0 ? mm[bnd, 3] : mm[bnd, c];
            Func<int, int, double> target = (bnd, c) => c == 0 ? P21CCoverExplore.Goccp[bnd, 0] : P21CCoverExplore.Goccp[bnd, c + 1];
            // GEN-1 item 3 (GENERATOR-DESIGN rev 3 5.3, check F7): P21C_CAL_LOW_TOL > 0 fits the LOW class only to the edge of that tolerance
            // (the D-P21C-4 DONE criterion +-0.1 per band): the error inside the tolerance counts as 0. P21C_CAL_TOL > 0 does the same for
            // EVERY class (D-GF-64 (3)). Default 0: the fit of 2026-12-15 (every class to 0.005).
            string lt = Environment.GetEnvironmentVariable("P21C_CAL_LOW_TOL"), at = Environment.GetEnvironmentVariable("P21C_CAL_TOL");
            double allTol = string.IsNullOrEmpty(at) ? 0.0 : double.Parse(at, CultureInfo.InvariantCulture);
            double lowTol = string.IsNullOrEmpty(lt) ? allTol : double.Parse(lt, CultureInfo.InvariantCulture);
            Func<double[,], int, int, double> fitErr = (mm, bnd, c) =>
            {
                double e = model(mm, bnd, c) - target(bnd, c);
                double tol = c == 0 ? lowTol : allTol;
                if (!(tol > 0.0)) return e;
                return Math.Sign(e) * Math.Max(0.0, Math.Abs(e) - tol);
            };
            // D-GF-64 (3) "Kalibrierung glaetten": P21C_CAL_SMOOTH = lambda > 0 fits the nodes of each class as ONE curve in latitude: the step
            // minimises sum_k (e_k + s_k d_k)^2 + lambda sum_k (B_k+1 + d_k+1 - B_k - d_k)^2 (the band errors, linearised on the class slope
            // s_k, plus a first-difference penalty on neighbouring nodes; a tridiagonal system per class). Its fixed point is
            // s_k e_k = -lambda (g_k-1 - g_k) (g the node differences): inside the tolerance (e = 0) the nodes go flat, outside they bend
            // only as far as the band error pays for. Stops when the largest node change < 0.002. The per-texel evaluation reads the nodes
            // through ClimateTable.CoverB (the monotone latitude curve) like production. Default 0: the per-band step of 2026-12-15.
            string sm = Environment.GetEnvironmentVariable("P21C_CAL_SMOOTH"), mi = Environment.GetEnvironmentVariable("P21C_CAL_MAXITER");
            double lambda = string.IsNullOrEmpty(sm) ? 0.0 : double.Parse(sm, CultureInfo.InvariantCulture);
            int maxIter = string.IsNullOrEmpty(mi) ? MaxIter : int.Parse(mi, CultureInfo.InvariantCulture);
            W("tolerance low " + F(lowTol) + ", mid / high " + F(allTol) + "; smoothness lambda " + F(lambda, "0.000##") + "; max iterations " + maxIter);
            double[] B = Enumerable.Repeat(RegimeReference.ClosureB, 3 * Bands).ToArray();
            string start = Environment.GetEnvironmentVariable("P21C_CAL_START");
            if (start == "derived") B = (double[])ClimateTable.CoverBDerived.Clone();
            double[,] M = eval(B);
            for (int it = 0; it < maxIter; it++)
            {
                double worst = 0.0;
                for (int bnd = 0; bnd < Bands; bnd++)
                    for (int c = 0; c < 3; c++) worst = Math.Max(worst, Math.Abs(fitErr(M, bnd, c)));
                W("iteration " + it + ": largest |lidar mean - GOCCP| " + F(worst) + "; B low " + string.Join(" ", Enumerable.Range(0, Bands).Select(k => F(B[k])))
                  + " | mid " + string.Join(" ", Enumerable.Range(0, Bands).Select(k => F(B[Bands + k]))) + " | high "
                  + string.Join(" ", Enumerable.Range(0, Bands).Select(k => F(B[2 * Bands + k]))));
                if (lambda <= 0.0 && worst <= 0.005) break;
                var slope = new double[Bands, 3];
                for (int c = 0; c < 3; c++)
                {
                    var bp = (double[])B.Clone();
                    for (int bnd = 0; bnd < Bands; bnd++) bp[c * Bands + bnd] += DB;
                    double[,] mp = eval(bp);
                    for (int bnd = 0; bnd < Bands; bnd++) slope[bnd, c] = Math.Min(-0.2, (model(mp, bnd, c) - model(M, bnd, c)) / DB);
                }
                double moved = 0.0;
                for (int c = 0; c < 3; c++)
                {
                    var step = new double[Bands];
                    if (lambda > 0.0)
                    {
                        // tridiagonal (S^2 + lambda D^T D) d = -S e - lambda D^T D B, solved by the Thomas algorithm
                        var a = new double[Bands];
                        var dg = new double[Bands];
                        var cc = new double[Bands];
                        var r = new double[Bands];
                        for (int k = 0; k < Bands; k++)
                        {
                            double s2 = slope[k, c] * slope[k, c];
                            double nb = (k > 0 ? 1.0 : 0.0) + (k < Bands - 1 ? 1.0 : 0.0);
                            a[k] = k > 0 ? -lambda : 0.0;
                            cc[k] = k < Bands - 1 ? -lambda : 0.0;
                            dg[k] = s2 + lambda * nb;
                            double gPrev = k > 0 ? B[c * Bands + k] - B[c * Bands + k - 1] : 0.0;
                            double gNext = k < Bands - 1 ? B[c * Bands + k + 1] - B[c * Bands + k] : 0.0;
                            r[k] = -slope[k, c] * fitErr(M, k, c) - lambda * (gPrev - gNext);
                        }
                        for (int k = 1; k < Bands; k++)
                        {
                            double w = a[k] / dg[k - 1];
                            dg[k] -= w * cc[k - 1];
                            r[k] -= w * r[k - 1];
                        }
                        step[Bands - 1] = r[Bands - 1] / dg[Bands - 1];
                        for (int k = Bands - 2; k >= 0; k--) step[k] = (r[k] - cc[k] * step[k + 1]) / dg[k];
                    }
                    else
                        for (int k = 0; k < Bands; k++) step[k] = -fitErr(M, k, c) / slope[k, c];
                    for (int k = 0; k < Bands; k++)
                    {
                        double old = B[c * Bands + k];
                        double d = Math.Max(-StepMax, Math.Min(StepMax, Damp * step[k]));
                        B[c * Bands + k] = Math.Max(BMin, Math.Min(c == 0 ? BMaxLow : BMaxStratiform, old + d));
                        moved = Math.Max(moved, Math.Abs(B[c * Bands + k] - old));
                    }
                }
                M = eval(B);
                if (lambda > 0.0 && moved < 0.002)
                {
                    W("converged: largest node change " + F(moved, "0.0000"));
                    break;
                }
            }
            W("");
            W("RESULT (lidar view; the derivation sample, seed " + Seed + ", " + Keys + " key UTs): band | low model / GOCCP | mid | high | total model / GOCCP");
            for (int bnd = 0; bnd < Bands; bnd++)
                W("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " | " + F(M[bnd, 0]) + " / " + F(P21CCoverExplore.Goccp[bnd, 1]) + " | " + F(M[bnd, 1]) + " / "
                  + F(P21CCoverExplore.Goccp[bnd, 2]) + " | " + F(M[bnd, 2]) + " / " + F(P21CCoverExplore.Goccp[bnd, 3]) + " | " + F(M[bnd, 3]) + " / "
                  + F(P21CCoverExplore.Goccp[bnd, 0]));
            W("");
            W("// C# ClimateTable.CoverBDerived");
            for (int c = 0; c < 3; c++) W("            " + string.Join(", ", Enumerable.Range(0, Bands).Select(k => F(B[c * Bands + k], "0.0000"))) + ",");
            W("// HLSL RdfTraceCommon.cginc RDF_CoverB");
            for (int c = 0; c < 3; c++)
                W("    " + string.Join(", ", Enumerable.Range(0, Bands).Select(k => F(B[c * Bands + k], "0.0000"))) + (c < 2 ? "," : " };"));
            string path = Environment.GetEnvironmentVariable("P21C_CAL_OUT");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, o.ToString());
        }
    }
}
