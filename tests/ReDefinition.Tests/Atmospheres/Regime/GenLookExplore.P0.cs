using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // GENERATOR-DESIGN rev 5 P0 (section 6; 5.1 REV 5): THE PREDICTION RUN BEFORE ITEM 1 IS BUILT. Test only, switch GENLOOK_P0=1 (with
    // GENLOOK=1); no production code changes. It re-weights the w terms that Step0bPaths / Step0bCore decompose, on the UNCHANGED step-0
    // paths (first order: the trace's paths and heights are not re-integrated):
    //   masks (per template, max over templates; mid and high levels only, level 0 unchanged):
    //     P   = (1 - ss(2.5 L, 3.5 L, rho_T)) (1 - ss(0.85 CullRho, CullRho, rho_T)) fade (HeadOnly ? 0 : 1)
    //     S_w = ss(0, max(0.35 Ds, 3 minW), -dc);  M_b = ss(0, Wc, n) S_w P;  M_s = ss(-0.5 Wc - eT, 0, n) S_w P
    //   subtropical subsidence x (1 - M_s) x (1 + R(lat)), R(lat) = sum_j phi_j R_j, R_j = sum(phi_j sub M_s) / sum(phi_j sub (1 - M_s))
    //     over Balance's Fibonacci points; migratory highs x (1 - M_s) x (1 + R_h), R_h over a 16 x 8 polar quadrature of each ellipse;
    //     dry slot (all templates' Descent) x (1 - M_s) (or kept: the conservative column); the band slab at WBandE on the mid / high
    //     levels: ascent = max(recorded ascent, WBandE x Amp x band x window) (exact, since the slabs are max-combined and WBandE > WFrontE);
    //     the Galerkin balance re-solved per snapshot with weight(w_raw) x (1 - M_b) on the mid / high levels (fold guard as Balance).
    //   N3c = recorded trace dz + the integral of the predicted w change (primary), per segment (window / footprint / last 24 h);
    //   N2 = per mature template (W >= 0.5, GD < 0.05) the core median of the predicted w_mid; pooled over every key file in p0/.
    // One key per invocation (GENLOOK_DAYS); the pooled summary is rewritten from all key files after each key.
    public partial class GenLookExplore
    {
        // band constants: 0 = masks only (the slab stays at WFrontE), then the rev-5 sweep
        // REV 6 (GENLOOK_P0=6; 5.1 REV 6 M6 1-3): masks x X(lat) = c0 + c3 (the extratropical cells' weights), the guard 0.6 per extratropical
        // cell on the balance weight, WBandE 0.050 with 0.055 as the sensitivity row; outputs to p0-rev6/
        private static int p0Rev = 5;
        private static double[] P0Band = { 0.0, 0.045, 0.050, 0.055, 0.060 };
        private const double P0Guard = 0.6;
        private static int P0NB { get { return P0Band.Length; } }
        private static int P0NC { get { return 2 * P0Band.Length; } } // config = band index x 2 + (0 dry slot removed, 1 dry slot kept)
        private const int P0Terms = 6; // per level: total, d ascent, d subtrop, d highs, d dry slot, d compensation

        private static string P0CfgName(int c) { return (c / 2 == 0 ? "masks only" : "WBandE " + F(P0Band[c / 2], "0.000")) + (c % 2 == 0 ? "" : " (dry slot kept)"); }

        private sealed class P0Parts
        {
            internal readonly double[,] T = new double[3, NT];
            internal readonly double[] Band = new double[3];
            internal readonly double[] Phi = new double[4];
            internal double Ms, Mb, Sub, Err;
            internal int[] HighIdx;
            internal double[] HighV;
        }

        private sealed class P0Ctx
        {
            internal readonly double[] Rj = new double[4], RjRatio = new double[4];
            internal readonly Dictionary<int, double> Rh = new Dictionary<int, double>();
            internal readonly double[][] C = new double[P0NC][];
            // REV 6 guard per config: k_j [level, cell] and the descent-weight sums unmasked / masked / guarded
            internal readonly double[][,] K = new double[P0NC][,];
            internal readonly double[][,] SumU = Enumerable.Range(0, P0NC).Select(i => new double[3, 4]).ToArray();
            internal readonly double[][,] SumM = Enumerable.Range(0, P0NC).Select(i => new double[3, 4]).ToArray();
            internal readonly double[][,] SumG = Enumerable.Range(0, P0NC).Select(i => new double[3, 4]).ToArray();
            internal readonly int[] Clamped = new int[P0NC];
            internal double[] COld;
            internal double CheckErr, HighErr, BandErr, SubResid;
            // level m1 per cell: diagonal descent-weight sum D_jj and M_j today and with the masks only; phi-weighted mean M_s / M_b and phi sum
            internal readonly double[] DOld = new double[4], DMask = new double[4], MOld = new double[4], MMask = new double[4], MsMean = new double[4], MbMean = new double[4], PhiSum = new double[4];
        }

        private static double P0KAt(double[,] kg, int k, double[] phi)
        {
            double v = 0;
            for (int j = 0; j < 4; j++) v += phi[j] * kg[k, j];
            return v;
        }

        private static double P0Wrap(double x) { return x - 2.0 * Math.PI * Math.Floor((x + Math.PI) / (2.0 * Math.PI)); }

        private static double P0Win(double b, double t, double z) { return Ss(b - 0.15, b, z) * (1.0 - Ss(t, t + 0.15, z)); }

        // M_s and M_b (5.1 REV 5 (M)): max over the snapshot's templates
        private static void P0Mask(SkeletonSnapshot snap, double lat, double lon, out double ms, out double mb)
        {
            ms = mb = 0.0;
            CycloneTemplate[] tp = snap.Templates;
            if (tp == null) return;
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            for (int i = 0; i < tp.Length; i++)
            {
                if (!tp[i].Valid || tp[i].HeadOnly || !CycloneTemplates.InReach(tp[i], sinLat, cosLat, lon)) continue;
                CycloneTemplate t = tp[i];
                double x, y;
                CycloneTemplates.LatLonToFrame(t, lat, lon, out x, out y);
                double rho = Math.Sqrt(x * x + y * y), cull = CycloneTemplates.CullRho(t);
                double p = (1.0 - Ss(2.5 * t.L, 3.5 * t.L, rho)) * (1.0 - Ss(0.85 * cull, cull, rho)) * (1.0 - t.GD);
                if (!(p > 0.0)) continue;
                double along = -x * t.SinTc - y * t.CosTc, n = x * t.CosTc - y * t.SinTc - t.Kappa * along * along;
                double xw = x * t.SinTw + y * t.CosTw, d = -x * t.CosTw + y * t.SinTw;
                double dc = d - 0.25 * (xw - 0.45 * t.Lw) * (xw - 0.45 * t.Lw) / t.L;
                double sw = Ss(0.0, Math.Max(0.35 * t.Ds, 3.0 * t.MinW), -dc);
                if (!(sw > 0.0)) continue;
                double eT = Math.Max(0.5 * t.Wc, t.MinW);
                double b = Ss(0.0, t.Wc, n) * sw * p, s = Ss(-0.5 * t.Wc - eT, 0.0, n) * sw * p;
                if (b > mb) mb = b;
                if (s > ms) ms = s;
            }
        }

        // the cold-front slab's own ascent per level (slab units, Amp x band x window; max over templates), CycloneTemplate.cs Evaluate
        private static void P0BandSlab(SkeletonSnapshot snap, double lat, double lon, double[] z, double[] band)
        {
            band[0] = band[1] = band[2] = 0.0;
            CycloneTemplate[] tp = snap.Templates;
            if (tp == null) return;
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            for (int i = 0; i < tp.Length; i++)
            {
                if (!tp[i].Valid || tp[i].HeadOnly || !CycloneTemplates.InReach(tp[i], sinLat, cosLat, lon)) continue;
                CycloneTemplate t = tp[i];
                double x, y;
                CycloneTemplates.LatLonToFrame(t, lat, lon, out x, out y);
                if (Math.Sqrt(x * x + y * y) > CycloneTemplates.CullRho(t)) continue;
                double fo = FrontsOn(t, lat);
                if (!(fo > 0.0)) continue;
                double along = -x * t.SinTc - y * t.CosTc, n = x * t.CosTc - y * t.SinTc - t.Kappa * along * along;
                if (!(along > -t.Wc && along < t.Lc + t.Wc)) continue;
                double fracture = 1.0;
                if (t.ShapiroKeyser && t.GF > 0.0)
                {
                    double fa = along / (0.6 * t.L);
                    fracture = 1.0 - 0.9 * t.GF * Math.Exp(-fa * fa);
                }
                double bnd = CoreProf(t, along, n) * fo * fracture;
                if (!(bnd > 0.0)) continue;
                double tBand = 1.0 - 0.6 * Math.Max(0.0, Math.Min(1.0, along / t.Lc));
                for (int k = 0; k < 3; k++)
                {
                    double v = t.Amp * bnd * P0Win(0.05, tBand, z[k]);
                    if (v > band[k]) band[k] = v;
                }
            }
        }

        // the migratory highs' weight x window at a place (Skeleton.HighPressure), per high (index into snap.Systems)
        private static double P0HighWgt(Skel s, SkeletonSystem y, double lat, double lon)
        {
            double a = s.Body.RadiusM;
            double dx = P0Wrap(lon - y.LonRad) * a * Math.Cos(lat), dy = (lat - y.LatRad) * a;
            double e = dx * dx / (y.AxisEastM * y.AxisEastM) + dy * dy / (y.AxisNorthM * y.AxisNorthM);
            if (e >= Skel.HighCut) return 0.0;
            double g, g1, g2;
            CycloneTemplates.CompactGauss(e, Skel.HighCut, out g, out g1, out g2);
            return g;
        }

        private static void P0PartsAt(Skel s, SkeletonSnapshot snap, double lat, double lon, SkeletonSample sc, P0Parts r)
        {
            DynamicsReferenceTable T = s.Body.Ref;
            r.Err = LevelTerms(s, snap, lat, lon, sc, r.T);
            r.Sub = sc.Sub;
            P0Mask(snap, lat, lon, out r.Ms, out r.Mb);
            var z = new[] { T.WHeightRefM(0) / T.TroposphereE, T.WHeightRefM(1) / T.TroposphereE, T.WHeightRefM(2) / T.TroposphereE };
            P0BandSlab(snap, lat, lon, z, r.Band);
            s.CellWeights(lat, snap.DeclinationLag, out r.Phi[0], out r.Phi[1], out r.Phi[2], out r.Phi[3]);
            if (p0Rev >= 6)
            {
                double xe = r.Phi[0] + r.Phi[3];
                r.Ms *= xe;
                r.Mb *= xe;
            }
            var hi = new List<int>();
            var hv = new List<double>();
            for (int i = 0; i < snap.Systems.Count; i++)
            {
                SkeletonSystem y = snap.Systems[i];
                if (y.Kind != SystemKind.MigratoryHigh) continue;
                double g = P0HighWgt(s, y, lat, lon);
                if (!(g > 0.0)) continue;
                hi.Add(i);
                hv.Add(y.Window * g);
            }
            r.HighIdx = hi.ToArray();
            r.HighV = hv.ToArray();
        }

        // the predicted raw w (reference m/s) at level k for config c, its parts' changes and the balance weight factor
        private static double P0Raw(Skel s, P0Parts r, P0Ctx x, int c, int k, double[] d)
        {
            DynamicsReferenceTable T = s.Body.Ref;
            double raw = 0;
            for (int j = 0; j < TD1; j++) raw += r.T[k, j];
            if (d != null) Array.Clear(d, 0, P0Terms);
            if (c < 0 || k == 0) return raw;
            double wb = P0Band[c / 2];
            bool dry = c % 2 == 0;
            double a = r.T[k, 0], a2 = wb > 0.0 ? Math.Max(a, wb * r.Band[k]) : a;
            double rl = 0;
            for (int j = 0; j < 4; j++) rl += r.Phi[j] * x.Rj[j];
            double sub2 = r.T[k, 5] * (1.0 - r.Ms) * (1.0 + rl);
            double hi2 = 0;
            for (int q = 0; q < r.HighIdx.Length; q++)
            {
                double rh;
                if (!x.Rh.TryGetValue(r.HighIdx[q], out rh)) rh = 0.0;
                hi2 -= T.WHighE * r.HighV[q] * (1.0 - r.Ms) * (1.0 + rh);
            }
            double dry2 = dry ? r.T[k, 3] * (1.0 - r.Ms) : r.T[k, 3];
            if (d != null)
            {
                d[1] = a2 - a;
                d[2] = sub2 - r.T[k, 5];
                d[3] = hi2 - r.T[k, 6];
                d[4] = dry2 - r.T[k, 3];
            }
            return raw + (a2 - a) + (sub2 - r.T[k, 5]) + (hi2 - r.T[k, 6]) + (dry2 - r.T[k, 3]);
        }

        // the predicted total w per level (reference m/s) and the parts' changes: o[k][0] total, [1..4] as P0Raw, [5] d compensation
        private static void P0Predict(Skel s, P0Parts r, P0Ctx x, int c, double[][] o)
        {
            double wf = s.Body.WFactor;
            for (int k = 0; k < 3; k++)
            {
                double raw = P0Raw(s, r, x, c, k, o[k]);
                double[] cc = c < 0 ? x.COld : x.C[c];
                double comp = 0;
                if (cc != null)
                {
                    double cl = 0;
                    for (int j = 0; j < 4; j++) cl += cc[k * 4 + j] * r.Phi[j];
                    double fac = c >= 0 && k > 0 ? 1.0 - r.Mb * (x.K[c] != null ? P0KAt(x.K[c], k, r.Phi) : 1.0) : 1.0;
                    comp = -cl * s.BalanceWeight(raw * wf) * fac / wf;
                }
                o[k][0] = raw + comp;
                o[k][5] = comp - r.T[k, TD1];
            }
        }

        private static void P0Solve(double[,] a, double[] r)
        {
            int n = r.Length;
            for (int col = 0; col < n; col++)
            {
                int p = col;
                for (int i = col + 1; i < n; i++)
                    if (Math.Abs(a[i, col]) > Math.Abs(a[p, col])) p = i;
                if (p != col)
                {
                    for (int q = 0; q < n; q++)
                    {
                        double t = a[col, q];
                        a[col, q] = a[p, q];
                        a[p, q] = t;
                    }
                    double tr = r[col];
                    r[col] = r[p];
                    r[p] = tr;
                }
                if (!(Math.Abs(a[col, col]) > 1e-12)) continue;
                for (int i = col + 1; i < n; i++)
                {
                    double f = a[i, col] / a[col, col];
                    if (f == 0.0) continue;
                    for (int q = col; q < n; q++) a[i, q] -= f * a[col, q];
                    r[i] -= f * r[col];
                }
            }
            for (int i = n - 1; i >= 0; i--)
            {
                if (!(Math.Abs(a[i, i]) > 1e-12))
                {
                    r[i] = 0.0;
                    continue;
                }
                double sm = r[i];
                for (int q = i + 1; q < n; q++) sm -= a[i, q] * r[q];
                r[i] = sm / a[i, i];
            }
        }

        // R_j, R_h and the re-solved balance per config for one snapshot
        private static P0Ctx P0BuildCtx(Skel s, SkeletonSnapshot snap)
        {
            var x = new P0Ctx { COld = snap.WComp };
            int n = SkeletonLayout.BalancePoints, nc = SkeletonLayout.BalanceCells;
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0)), wf = s.Body.WFactor;
            var pts = new P0Parts[n];
            Parallel.For(0, n, () => new SkeletonSample(), (i, ls, sc) =>
            {
                double z = 1.0 - (2.0 * i + 1.0) / n;
                pts[i] = new P0Parts();
                P0PartsAt(s, snap, Math.Asin(z), P0Wrap(golden * i), sc, pts[i]);
                return sc;
            }, sc => { });
            // R_j: the design's ratio sum(phi_j sub M_s) / sum(phi_j sub (1 - M_s)) does not conserve each cell's weighted integral once the
            // point value is blended R(lat) = sum_q phi_q R_q (the subtropical descent peaks on the blended cell edge). The Galerkin form does:
            // G R = b, G_jq = sum phi_j phi_q sub (1 - M_s), b_j = sum phi_j sub M_s (the ratio form is kept for the report)
            var num = new double[nc];
            var den = new double[nc];
            var gm = new double[nc, nc];
            foreach (P0Parts p in pts)
                for (int j = 0; j < nc; j++)
                {
                    num[j] += p.Phi[j] * p.Sub * p.Ms;
                    den[j] += p.Phi[j] * p.Sub * (1.0 - p.Ms);
                    for (int q = 0; q < nc; q++) gm[j, q] += p.Phi[j] * p.Phi[q] * p.Sub * (1.0 - p.Ms);
                    x.PhiSum[j] += p.Phi[j];
                    x.MsMean[j] += p.Phi[j] * p.Ms;
                    x.MbMean[j] += p.Phi[j] * p.Mb;
                }
            for (int j = 0; j < nc; j++)
                if (x.PhiSum[j] > 0.0)
                {
                    x.MsMean[j] /= x.PhiSum[j];
                    x.MbMean[j] /= x.PhiSum[j];
                }
            for (int j = 0; j < nc; j++) x.RjRatio[j] = den[j] > 0.0 ? num[j] / den[j] : 0.0;
            Array.Copy(num, x.Rj, nc);
            P0Solve(gm, x.Rj);
            // R_h: 16 azimuths x 8 radii over e < HighCut (r = sqrt(e) to 4 semi-axes), area element r dr dtheta
            double a = s.Body.RadiusM, rMax = Math.Sqrt(Skel.HighCut);
            for (int i = 0; i < snap.Systems.Count; i++)
            {
                SkeletonSystem y = snap.Systems[i];
                if (y.Kind != SystemKind.MigratoryHigh) continue;
                double rem = 0, keep = 0;
                for (int ir = 0; ir < 8; ir++)
                {
                    double rr = (ir + 0.5) / 8.0 * rMax;
                    for (int ia = 0; ia < 16; ia++)
                    {
                        double th = (ia + 0.5) / 16.0 * 2.0 * Math.PI;
                        double lat = y.LatRad + rr * Math.Sin(th) * y.AxisNorthM / a;
                        if (Math.Abs(lat) >= 0.5 * Math.PI) continue;
                        double lon = P0Wrap(y.LonRad + rr * Math.Cos(th) * y.AxisEastM / (a * Math.Cos(lat)));
                        double g = P0HighWgt(s, y, lat, lon) * rr;
                        double ms, mb;
                        P0Mask(snap, lat, lon, out ms, out mb);
                        if (p0Rev >= 6)
                        {
                            double e0, e1, e2, e3;
                            s.CellWeights(lat, snap.DeclinationLag, out e0, out e1, out e2, out e3);
                            ms *= e0 + e3;
                        }
                        rem += g * ms;
                        keep += g * (1.0 - ms);
                    }
                }
                x.Rh[i] = keep > 0.0 ? rem / keep : 0.0;
            }
            // checks: the highs and band recomposition, the subtropical term's conservation per cell, and the identity config reproduces WComp
            DynamicsReferenceTable T = s.Body.Ref;
            {
                var dsum = new double[nc];
                var dcheck = new double[P0Terms];
                foreach (P0Parts p in pts)
                {
                    P0Raw(s, p, x, 0, 1, dcheck);
                    for (int j = 0; j < nc; j++) dsum[j] += p.Phi[j] * dcheck[2];
                }
                for (int j = 0; j < nc; j++)
                    if (num[j] > 0.0) x.SubResid = Math.Max(x.SubResid, Math.Abs(dsum[j]) / (T.WSubE * num[j]));
            }
            foreach (P0Parts p in pts)
                for (int k = 0; k < 3; k++)
                {
                    double h = 0;
                    for (int q = 0; q < p.HighIdx.Length; q++) h -= (k == 0 ? 0.5 : 1.0) * T.WHighE * p.HighV[q];
                    x.HighErr = Math.Max(x.HighErr, Math.Abs(h - p.T[k, 6]));
                    x.BandErr = Math.Max(x.BandErr, T.WFrontE * p.Band[k] - p.T[k, 0]);
                }
            for (int c = -1; c < P0NC; c++)
            {
                var m = new double[3, nc];
                var dd = new double[3, nc, nc];
                // REV 6 guard (M6 2): per level and extratropical cell, the masked descent-weight sum sum(phi_j d (1 - M_b')) is kept >= 0.6 of
                // the unmasked sum(phi_j d) by scaling M_b' with k_j = 0.4 U / (U - masked); a point's factor is sum_j phi_j k_j (Hadley k = 1)
                var kg = new double[3, nc];
                for (int k = 0; k < 3; k++)
                    for (int j = 0; j < nc; j++) kg[k, j] = 1.0;
                if (c >= 0)
                {
                    var su = new double[3, nc];
                    var sm = new double[3, nc];
                    foreach (P0Parts p in pts)
                        for (int k = 1; k < 3; k++)
                        {
                            double bw0 = s.BalanceWeight(P0Raw(s, p, x, c, k, null) * wf);
                            for (int j = 0; j < nc; j++)
                            {
                                su[k, j] += p.Phi[j] * bw0;
                                sm[k, j] += p.Phi[j] * bw0 * (1.0 - p.Mb);
                            }
                        }
                    for (int k = 1; k < 3; k++)
                        for (int j = 0; j < nc; j++)
                        {
                            if (p0Rev >= 6 && (j == 0 || j == nc - 1) && sm[k, j] < P0Guard * su[k, j] && su[k, j] - sm[k, j] > 0.0)
                                kg[k, j] = (1.0 - P0Guard) * su[k, j] / (su[k, j] - sm[k, j]);
                            x.SumU[c][k, j] = su[k, j];
                            x.SumM[c][k, j] = sm[k, j];
                        }
                    x.K[c] = kg;
                }
                foreach (P0Parts p in pts)
                    for (int k = 0; k < 3; k++)
                    {
                        double raw = P0Raw(s, p, x, c, k, null) * wf;
                        double bw0 = s.BalanceWeight(raw);
                        double bw = bw0 * (c >= 0 && k > 0 ? 1.0 - p.Mb * P0KAt(kg, k, p.Phi) : 1.0);
                        if (c >= 0 && k > 0)
                            for (int j = 0; j < nc; j++) x.SumG[c][k, j] += p.Phi[j] * bw;
                        for (int j = 0; j < nc; j++)
                        {
                            if (p.Phi[j] == 0.0) continue;
                            m[k, j] += p.Phi[j] * raw;
                            for (int q = 0; q < nc; q++) dd[k, j, q] += p.Phi[j] * p.Phi[q] * bw;
                        }
                    }
                var cc = new double[3 * nc];
                var aa = new double[nc, nc];
                var rr = new double[nc];
                for (int k = 0; k < 3; k++)
                {
                    for (int j = 0; j < nc; j++)
                    {
                        rr[j] = m[k, j];
                        for (int q = 0; q < nc; q++) aa[j, q] = dd[k, j, q];
                    }
                    P0Solve(aa, rr);
                    for (int j = 0; j < nc; j++) cc[k * nc + j] = rr[j];
                }
                double bound = Skel.FoldGuardShare * s.FoldBound;
                int clamped = 0;
                for (int i = 0; i < cc.Length; i++)
                    if (cc[i] < -bound)
                    {
                        cc[i] = -bound;
                        clamped++;
                    }
                for (int j = 0; j < nc; j++)
                {
                    if (c == -1) { x.DOld[j] = dd[1, j, j]; x.MOld[j] = m[1, j]; }
                    if (c == 0) { x.DMask[j] = dd[1, j, j]; x.MMask[j] = m[1, j]; }
                }
                if (c < 0)
                {
                    if (x.COld != null)
                        for (int i = 0; i < cc.Length; i++) x.CheckErr = Math.Max(x.CheckErr, Math.Abs(cc[i] - x.COld[i]));
                }
                else
                {
                    x.C[c] = cc;
                    x.Clamped[c] = clamped;
                }
            }
            return x;
        }

        private static void P0AtHeight(DynamicsReferenceTable T, double[][] lv, double z, double[] o)
        {
            double h0 = T.WHeightRefM(0), h1 = T.WHeightRefM(1), h2 = T.WHeightRefM(2);
            int k;
            double f;
            if (z <= h0) { k = 0; f = 0; }
            else if (z < h1) { k = 0; f = (z - h0) / (h1 - h0); }
            else if (z < h2) { k = 1; f = (z - h1) / (h2 - h1); }
            else { k = 1; f = 1; }
            for (int j = 0; j < P0Terms; j++) o[j] = (1 - f) * lv[k][j] + f * lv[k + 1][j];
        }

        private sealed class P0Path
        {
            internal double DzAll, DzFp, Dz24, FpH;
            // [config][segment 0 window, 1 footprint, 2 last 24 h][term]
            internal readonly double[,,] D = new double[P0NC, 3, P0Terms];
            internal readonly double[] SkOld = new double[3];
            // today's step-0b terms per segment (reference m)
            internal readonly double[,] TOld = new double[3, NT];
            internal double MsFp, MsFpH; // the mean M_s over the footprint segment (time-weighted)
            internal float LatA, LonA;
        }

        private static double[][] P0Lv()
        {
            var o = new double[3][];
            for (int k = 0; k < 3; k++) o[k] = new double[P0Terms];
            return o;
        }

        private void RunP0(string outDir, double[] days, int rev)
        {
            p0Rev = rev;
            P0Band = rev >= 6 ? new[] { 0.0, 0.050, 0.055 } : new[] { 0.0, 0.045, 0.050, 0.055, 0.060 };
            string dir = Path.Combine(outDir, rev >= 6 ? "p0-rev6" : "p0");
            Directory.CreateDirectory(dir);
            Skel s = P19RdfTests.Kerbin();
            SkeletonBody body = s.Body;
            double kSec = body.Lattice.KeyframeSeconds;
            double base0 = Math.Floor(1e7 / kSec) * kSec;
            foreach (double day in days)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                double ut = base0 + Math.Round(day * 21600.0 / kSec) * kSec;
                string tag = "ut" + F(ut, "0");
                var cache = new SnapRasterCache(s);
                var cpu = new RdfGridCpu(s, ut, cache.Get);
                double tRaster = watch.Elapsed.TotalSeconds;
                SkeletonSnapshot snap = s.At(ut);
                long idx0 = (long)Math.Round(ut / kSec);
                var ctxs = new ConcurrentDictionary<long, Lazy<P0Ctx>>();
                ctxs[idx0] = new Lazy<P0Ctx>(() => P0BuildCtx(s, snap));
                Func<long, P0Ctx> ctxOf = i => ctxs.GetOrAdd(i, q => new Lazy<P0Ctx>(() => P0BuildCtx(s, cache.Snap(q)))).Value;
                var o = new StringBuilder();
                o.AppendLine("# P0 " + tag + " (day " + F(day) + ")");
                P0Ctx c0 = ctxOf(idx0);
                P0Cost(s, snap, o);
                P0CtxReport(s, snap, c0, o);
                P0Core(s, snap, c0, tag, day, dir, o);
                P0Paths(s, cache, cpu, snap, ut, idx0, ctxOf, tag, day, dir, o);
                double[] ce = ctxs.Values.Where(v => v.IsValueCreated).Select(v => v.Value.CheckErr).ToArray();
                o.AppendLine("snapshots with a re-solved balance " + ce.Length + "; identity re-solve vs WComp max abs " + F(ce.Max(), "0.0e+0") + " m/s body; highs recomposition max "
                             + F(ctxs.Values.Where(v => v.IsValueCreated).Max(v => v.Value.HighErr), "0.0e+0") + " m/s ref; band slab above ascent max "
                             + F(ctxs.Values.Where(v => v.IsValueCreated).Max(v => v.Value.BandErr), "0.0e+0") + " m/s ref; subtropical term per-cell residual / removed max "
                             + F(ctxs.Values.Where(v => v.IsValueCreated).Max(v => v.Value.SubResid), "0.0e+0") + "; clamps per config (sum over snapshots) "
                             + string.Join(" ", Enumerable.Range(0, P0NC).Select(c => ctxs.Values.Where(v => v.IsValueCreated).Sum(v => v.Value.Clamped[c]))));
                o.AppendLine("time: rasters " + F(tRaster, "0.0") + " s, all " + F(watch.Elapsed.TotalSeconds, "0.0") + " s");
                File.WriteAllText(Path.Combine(dir, tag + "-p0.txt"), o.ToString());
                Console.WriteLine(o.ToString());
            }
            string sum = P0Summary(dir);
            File.WriteAllText(Path.Combine(dir, "P0-SUMMARY.md"), sum);
            Console.WriteLine(sum);
        }

        // the masks' CPU cost against Skeleton.Sample on the same points (a proxy for the raster share; single thread)
        private static void P0Cost(Skel s, SkeletonSnapshot snap, StringBuilder o)
        {
            int n = SkeletonLayout.BalancePoints;
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
            var la = new double[n];
            var lo = new double[n];
            for (int i = 0; i < n; i++)
            {
                la[i] = Math.Asin(1.0 - (2.0 * i + 1.0) / n);
                lo[i] = P0Wrap(golden * i);
            }
            var sc = new SkeletonSample();
            double acc = 0;
            for (int i = 0; i < n; i++) s.Sample(snap, la[i], lo[i], sc);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int rep = 0; rep < 8; rep++)
                for (int i = 0; i < n; i++)
                {
                    s.Sample(snap, la[i], lo[i], sc);
                    acc += sc.W[1];
                }
            double tS = sw.Elapsed.TotalSeconds;
            sw.Restart();
            for (int rep = 0; rep < 8; rep++)
                for (int i = 0; i < n; i++)
                {
                    double ms, mb;
                    P0Mask(snap, la[i], lo[i], out ms, out mb);
                    acc += ms + mb;
                }
            double tM = sw.Elapsed.TotalSeconds;
            o.AppendLine("(cost) CPU, " + 8 * n + " Fibonacci points, one thread: Skeleton.Sample " + F(tS / (8 * n) * 1e6, "0.00") + " us/point, both masks (max over templates) "
                         + F(tM / (8 * n) * 1e6, "0.00") + " us/point = " + F(100.0 * tM / tS, "0.0") + " % of Sample (the masks reuse the template frame Evaluate already has, "
                         + "so the built cost is below this standalone figure) [" + F(acc, "0.0e+0") + "]");
        }

        private static void P0CtxReport(Skel s, SkeletonSnapshot snap, P0Ctx x, StringBuilder o)
        {
            double wf = s.Body.WFactor;
            o.AppendLine("(R_j) per cell S-extra / S-Hadley / N-Hadley / N-extra, Galerkin form (used): " + string.Join(" ", x.Rj.Select(v => F(v, "0.0000")))
                         + "; the design's ratio form (not conserving when blended, reference only): " + string.Join(" ", x.RjRatio.Select(v => F(v, "0.0000"))));
            o.AppendLine("(R_h) migratory highs (index: R_h): " + string.Join(", ", x.Rh.OrderBy(k => k.Key).Select(k => k.Key + ": " + F(k.Value, "0.0000"))));
            if (x.COld == null) return;
            o.AppendLine("(cells) per cell S-extra / S-Hadley / N-Hadley / N-extra (Fibonacci points, phi-weighted): mean M_s " + string.Join(" ", x.MsMean.Select(v => F(v, "0.000")))
                         + "; mean M_b " + string.Join(" ", x.MbMean.Select(v => F(v, "0.000"))) + "; level m1 D_jj today -> masks only " + string.Join(" ", Enumerable.Range(0, 4).Select(j => F(x.DOld[j], "0.0") + "->" + F(x.DMask[j], "0.0")))
                         + "; level m1 M_j (mm/s ref x points) today -> masks only " + string.Join(" ", Enumerable.Range(0, 4).Select(j => F(1000.0 * x.MOld[j] / wf, "0.0") + "->" + F(1000.0 * x.MMask[j] / wf, "0.0"))));
            for (int c = 0; c < P0NC; c += 2)
            {
                if (c == 0 && p0Rev < 6) continue;
                var sbg = new StringBuilder("(guard) " + P0CfgName(c) + ", per level m1 / m2 and cell S-extra S-Hadley N-Hadley N-extra: descent-weight sum unmasked / masked / guarded (k_j): ");
                for (int k = 1; k < 3; k++)
                    sbg.Append("m" + k + " " + string.Join(" ", Enumerable.Range(0, 4).Select(j => F(x.SumU[c][k, j], "0.0") + "/" + F(x.SumM[c][k, j], "0.0") + "/" + F(x.SumG[c][k, j], "0.0")
                                                                                                   + " (k " + F(x.K[c] != null ? x.K[c][k, j] : 1.0, "0.000") + ")")) + (k == 1 ? "; " : ""));
                o.AppendLine(sbg.ToString());
                o.AppendLine("   compensation c_j before -> after (mm/s ref), m0 | m1 | m2: " + string.Join(" | ", Enumerable.Range(0, 3).Select(k => string.Join(" ", Enumerable.Range(0, 4)
                    .Select(j => F(1000.0 * x.COld[k * 4 + j] / wf, "0.000") + "->" + F(1000.0 * x.C[c][k * 4 + j] / wf, "0.000"))))));
            }
            o.AppendLine("(Galerkin) today's c_j and the delta per config, mm/s ref, per level m0/m1/m2 x cell S-extra S-Hadley N-Hadley N-extra:");
            o.AppendLine("   today: " + string.Join(" | ", Enumerable.Range(0, 3).Select(k => string.Join(" ", Enumerable.Range(0, 4).Select(j => F(1000.0 * x.COld[k * 4 + j] / wf, "0.000"))))));
            for (int c = 0; c < P0NC; c++)
                o.AppendLine("   " + P0CfgName(c) + ": delta " + string.Join(" | ", Enumerable.Range(0, 3).Select(k => string.Join(" ", Enumerable.Range(0, 4).Select(j => F(1000.0 * (x.C[c][k * 4 + j] - x.COld[k * 4 + j]) / wf, "0.000")))))
                             + "; clamped " + x.Clamped[c]);
        }

        // ---------------------------------------------------------------- N2: the band core
        private static void P0Core(Skel s, SkeletonSnapshot snap, P0Ctx x, string tag, double day, string dir, StringBuilder o)
        {
            CycloneTemplate[] tp = snap.Templates;
            var csv = new StringBuilder("tag,day,template,w,gd,mature,n,today," + string.Join(",", Enumerable.Range(0, P0NC).Select(c => "\"" + P0CfgName(c) + "\"")) + "\n");
            if (tp == null)
            {
                File.WriteAllText(Path.Combine(dir, tag + "-p0-templates.csv"), csv.ToString());
                return;
            }
            var per = new List<double>[tp.Length][];
            Parallel.For(0, tp.Length, () => new SkeletonSample(), (i, ls, sc) =>
            {
                CycloneTemplate t = tp[i];
                if (!t.Valid || t.HeadOnly) return sc;
                var lists = new List<double>[P0NC + 1];
                for (int c = 0; c <= P0NC; c++) lists[c] = new List<double>();
                var r = new P0Parts();
                double[][] lv = P0Lv();
                double eT = Math.Max(0.5 * t.Wc, t.MinW), eL = Math.Max(0.25 * t.Wc, t.MinW);
                double nLo = -(0.5 * t.Wc + eT), nHi = 0.25 * t.Wc + eL;
                for (int ia = 0; ia <= 100; ia++)
                {
                    double along = -0.05 * t.Lc + 1.05 * t.Lc * ia / 100.0;
                    for (int jn = 0; jn <= 40; jn++)
                    {
                        double n = nLo + (nHi - nLo) * jn / 40.0;
                        if (CoreProf(t, along, n) < 0.9) continue;
                        double nRaw = n + t.Kappa * along * along;
                        double fx = -along * t.SinTc + nRaw * t.CosTc, fy = -along * t.CosTc - nRaw * t.SinTc;
                        double lat, lon;
                        CycloneTemplates.FrameToLatLon(t, fx, fy, out lat, out lon);
                        if (!(FrontsOn(t, lat) > 0.0)) continue;
                        P0PartsAt(s, snap, lat, lon, sc, r);
                        P0Predict(s, r, x, -1, lv);
                        lists[0].Add(lv[1][0]);
                        for (int c = 0; c < P0NC; c++)
                        {
                            P0Predict(s, r, x, c, lv);
                            lists[c + 1].Add(lv[1][0]);
                        }
                    }
                }
                per[i] = lists;
                return sc;
            }, sc => { });
            var mature = new List<double[]>();
            var excluded = new List<double[]>();
            for (int i = 0; i < tp.Length; i++)
            {
                if (per[i] == null || per[i][0].Count == 0) continue;
                CycloneTemplate t = tp[i];
                bool mat = t.W >= 0.5 && t.GD < 0.05;
                double[] med = per[i].Select(l => Median(l)).ToArray();
                (mat ? mature : excluded).Add(med);
                csv.AppendLine(string.Join(",", new[] { tag, F(day), i.ToString(CultureInfo.InvariantCulture), F(t.W, "0.000"), F(t.GD, "0.000"), mat ? "1" : "0",
                    per[i][0].Count.ToString(CultureInfo.InvariantCulture) }.Concat(med.Select(v => F(v, "0.000000")))));
            }
            File.WriteAllText(Path.Combine(dir, tag + "-p0-templates.csv"), csv.ToString());
            o.AppendLine("(N2) band core, mature templates (W >= 0.5, GD < 0.05) " + mature.Count + ", excluded " + excluded.Count + "; per config: share of mature templates with core median >= 4 cm/s ref "
                         + "(median of the template medians, cm/s):");
            o.AppendLine("   today: " + Fx(Share(mature.Select(m => m[0] >= 0.04))) + " (" + Cm(Median(mature.Select(m => m[0]))) + ")");
            for (int c = 0; c < P0NC; c++)
                o.AppendLine("   " + P0CfgName(c) + ": " + Fx(Share(mature.Select(m => m[c + 1] >= 0.04))) + " (" + Cm(Median(mature.Select(m => m[c + 1]))) + "); excluded templates' medians "
                             + string.Join(" ", excluded.Select(m => Cm(m[c + 1]))));
        }

        // ---------------------------------------------------------------- N3c: the warm-sector paths
        private static void P0Paths(Skel s, SnapRasterCache cache, RdfGridCpu cpu, SkeletonSnapshot snap, double ut, long idx0, Func<long, P0Ctx> ctxOf, string tag, double day,
            string dir, StringBuilder o)
        {
            SkeletonBody body = s.Body;
            DynamicsReferenceTable T = body.Ref;
            float[] bc = RdfPack.Body(body);
            double kSec = body.Lattice.KeyframeSeconds, st = body.St;
            double hourRef = 3600.0 / st;
            ConcurrentDictionary<string, ConcurrentBag<int[]>> bags = ClassifyNodes0b(s, cpu, snap);
            ConcurrentBag<int[]> bag;
            if (!bags.TryGetValue("warm-sector", out bag))
            {
                o.AppendLine("(N3c) no warm-sector paths");
                return;
            }
            var sel = bag.OrderBy(q => q[0]).ToList();
            int stride = Math.Max(1, (int)Math.Ceiling(sel.Count / (double)MaxPerCategory));
            var nodes = new List<int[]>();
            for (int i = 0; i < sel.Count; i += stride) nodes.Add(sel[i]);
            var res = new P0Path[nodes.Count];
            Parallel.For(0, nodes.Count, () => new SkeletonSample(), (ii, ls, sc) =>
            {
                int node = nodes[ii][0], ti = nodes[ii][1];
                float la, lo;
                cpu.Arrival(node, out la, out lo);
                float rhT, rhS;
                List<Pt> p = TracePath(cpu, body, bc, la, lo, 1, out rhT, out rhS);
                var r = new P0Path { LatA = la, LonA = lo };
                long id = -1;
                foreach (SkeletonSystem y in snap.Systems)
                    if (y.Template == ti)
                        id = y.Id;
                int nP = p.Count;
                var born = new bool[nP];
                var inFp = new bool[nP];
                var ms = new double[nP];
                var dOld = new double[nP][];
                var tOld = new double[nP][];
                var dNew = new double[nP, P0NC][];
                var parts = new P0Parts();
                double[][] lv = P0Lv();
                for (int k = 0; k < nP; k++)
                {
                    long idx = k == 0 ? idx0 : (long)Math.Round((ut - p[k].T) / kSec);
                    SkeletonSnapshot sk = k == 0 ? snap : cache.Snap(idx);
                    P0Ctx x = ctxOf(idx);
                    P0PartsAt(s, sk, p[k].Lat, p[k].Lon, sc, parts);
                    ms[k] = parts.Ms;
                    P0Predict(s, parts, x, -1, lv);
                    dOld[k] = new double[P0Terms];
                    P0AtHeight(T, lv, p[k].Z, dOld[k]);
                    tOld[k] = new double[NT];
                    AtHeight(T, parts.T, p[k].Z, tOld[k]);
                    for (int c = 0; c < P0NC; c++)
                    {
                        P0Predict(s, parts, x, c, lv);
                        dNew[k, c] = new double[P0Terms];
                        P0AtHeight(T, lv, p[k].Z, dNew[k, c]);
                    }
                    SkeletonSystem sy = null;
                    foreach (SkeletonSystem y in sk.Systems)
                        if (y.Id == id && y.Template >= 0)
                            sy = y;
                    if (sy == null || sk.Templates == null || !sk.Templates[sy.Template].Valid) continue;
                    CycloneTemplate t0 = sk.Templates[sy.Template];
                    double along, n, rho;
                    BandFrame(t0, p[k].Lat, p[k].Lon, out along, out n, out rho);
                    born[k] = true;
                    inFp[k] = rho < CycloneTemplates.CullRho(t0);
                }
                for (int k = 1; k < nP; k++)
                {
                    double dt = p[k].H * st, dz = p[k - 1].Z - p[k].Z;
                    bool fp = born[k] && inFp[k];
                    bool l24 = p[k].T <= 24.0 * hourRef;
                    r.DzAll += dz;
                    if (fp)
                    {
                        r.DzFp += dz;
                        r.FpH += p[k].H / hourRef;
                        r.MsFp += ms[k] * p[k].H / hourRef;
                    }
                    if (l24) r.Dz24 += dz;
                    for (int g = 0; g < 3; g++)
                    {
                        if ((g == 1 && !fp) || (g == 2 && !l24)) continue;
                        r.SkOld[g] += dOld[k][0] * dt;
                        for (int j = 0; j < NT; j++) r.TOld[g, j] += tOld[k][j] * dt;
                        for (int c = 0; c < P0NC; c++)
                        {
                            r.D[c, g, 0] += (dNew[k, c][0] - dOld[k][0]) * dt;
                            for (int j = 1; j < P0Terms; j++) r.D[c, g, j] += (dNew[k, c][j] - dOld[k][j]) * dt;
                        }
                    }
                }
                if (r.FpH > 0) r.MsFpH = r.MsFp / r.FpH;
                res[ii] = r;
                return sc;
            }, sc => { });
            var l = res.ToList();
            Func<P0Path, int, double> dzOf = (q, g) => g == 0 ? q.DzAll : (g == 1 ? q.DzFp : q.Dz24);
            string[] segN = { "window", "in-footprint", "last 24 h" };
            o.AppendLine("(N3c) warm-sector m1 paths " + l.Count + " (of " + sel.Count + "); predicted = trace dz + integral of the predicted w change (reference m); footprint hours median "
                         + Fx(Median(l.Select(q => q.FpH))) + ", time-weighted M_s on the footprint segment median " + Fx(Median(l.Where(q => q.FpH > 0).Select(q => q.MsFpH))));
            o.AppendLine("   today (trace): window " + F(Median(l.Select(q => q.DzAll)), "0") + " / in-footprint " + F(Median(l.Select(q => q.DzFp)), "0") + " / last 24 h " + F(Median(l.Select(q => q.Dz24)), "0")
                         + " m median; skeleton net today " + string.Join(" / ", Enumerable.Range(0, 3).Select(g => F(Median(l.Select(q => q.SkOld[g])), "0"))));
            var n3 = new StringBuilder();
            for (int c = 0; c < P0NC; c++)
            {
                var line = new StringBuilder("   " + P0CfgName(c) + ":");
                for (int g = 0; g < 3; g++)
                {
                    int gg = g;
                    var pr = l.Select(q => dzOf(q, gg) + q.D[c, gg, 0]).ToList();
                    double med = Median(pr), sh = Share(pr.Select(v => v >= -200));
                    line.Append(" " + segN[g] + " " + F(med, "0") + " (>= -200: " + Fx(sh) + ")");
                    n3.AppendLine(string.Join(",", tag, F(day), c.ToString(CultureInfo.InvariantCulture), "\"" + P0CfgName(c) + "\"", segN[g], F(Median(l.Select(q => dzOf(q, gg))), "0"), F(med, "0"), Fx(sh),
                        F(l.Average(q => q.D[c, gg, 1]), "0"), F(l.Average(q => q.D[c, gg, 2]), "0"), F(l.Average(q => q.D[c, gg, 3]), "0"), F(l.Average(q => q.D[c, gg, 4]), "0"),
                        F(l.Average(q => q.D[c, gg, 5]), "0")));
                }
                o.AppendLine(line.ToString());
                o.AppendLine("      mean change per term (m), in-footprint: ascent " + F(l.Average(q => q.D[c, 1, 1]), "0") + ", subtrop " + F(l.Average(q => q.D[c, 1, 2]), "0") + ", highs "
                             + F(l.Average(q => q.D[c, 1, 3]), "0") + ", dry slot " + F(l.Average(q => q.D[c, 1, 4]), "0") + ", compensation " + F(l.Average(q => q.D[c, 1, 5]), "0")
                             + "; last 24 h: ascent " + F(l.Average(q => q.D[c, 2, 1]), "0") + ", subtrop " + F(l.Average(q => q.D[c, 2, 2]), "0") + ", highs " + F(l.Average(q => q.D[c, 2, 3]), "0")
                             + ", dry slot " + F(l.Average(q => q.D[c, 2, 4]), "0") + ", compensation " + F(l.Average(q => q.D[c, 2, 5]), "0"));
            }
            // the term split as in step 0b (mean m per term), today and predicted for the main config (band index 1, dry slot removed)
            {
                int cm = 2;
                // term index -> changed part of D: 0 ascent (1), 3 dry slot (4), 5 subtrop (2), 6 highs (3), 12 compensation (5)
                var map = new Dictionary<int, int> { { 0, 1 }, { 3, 4 }, { 5, 2 }, { 6, 3 }, { TD1, 5 } };
                for (int g = 1; g < 3; g++)
                {
                    int gg = g;
                    o.AppendLine("   term split " + segN[g] + " (mean m), today -> " + P0CfgName(cm) + ": " + string.Join(", ", Enumerable.Range(0, NT).Select(j =>
                    {
                        double t0 = l.Average(q => q.TOld[gg, j]);
                        double t1 = t0 + (map.ContainsKey(j) ? l.Average(q => q.D[cm, gg, map[j]]) : 0.0);
                        return TermNames[j] + " " + F(t0, "0") + "->" + F(t1, "0");
                    })));
                }
            }
            File.WriteAllText(Path.Combine(dir, tag + "-p0-n3c.csv"), "tag,day,cfg,name,segment,today_median,pred_median,pred_share_ge_m200,d_ascent,d_subtrop,d_highs,d_dry,d_comp\n" + n3);
            var pc = new StringBuilder("lat_a,lon_a,dz_all,dz_fp,dz_24,fp_h,ms_fp," + string.Join(",", Enumerable.Range(0, P0NC).SelectMany(c => segN.Select(g => "c" + c + ":" + g))) + "\n");
            foreach (P0Path q in l)
                pc.AppendLine(string.Join(",", new[] { F(q.LatA * 180 / Math.PI, "0.00"), F(q.LonA * 180 / Math.PI, "0.00"), F(q.DzAll, "0"), F(q.DzFp, "0"), F(q.Dz24, "0"), Fx(q.FpH), Fx(q.MsFpH) }
                    .Concat(Enumerable.Range(0, P0NC).SelectMany(c => Enumerable.Range(0, 3).Select(g => F(dzOf(q, g) + q.D[c, g, 0], "0"))))));
            File.WriteAllText(Path.Combine(dir, tag + "-p0-paths.csv"), pc.ToString());
        }

        // ---------------------------------------------------------------- the pooled summary and the build gate
        private static List<string[]> P0Csv(string path)
        {
            var rows = new List<string[]>();
            foreach (string line in File.ReadAllLines(path).Skip(1))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var cells = new List<string>();
                var cur = new StringBuilder();
                bool q = false;
                foreach (char ch in line)
                {
                    if (ch == '"') q = !q;
                    else if (ch == ',' && !q)
                    {
                        cells.Add(cur.ToString());
                        cur.Clear();
                    }
                    else cur.Append(ch);
                }
                cells.Add(cur.ToString());
                rows.Add(cells.ToArray());
            }
            return rows;
        }

        private static double P0D(string v) { return double.Parse(v, CultureInfo.InvariantCulture); }

        private static string P0Summary(string dir)
        {
            var sb = new StringBuilder("# P0 SUMMARY (GENERATOR-DESIGN rev 5 section 6; pooled over the key files in this folder)\n\n");
            var n3 = Directory.GetFiles(dir, "*-p0-n3c.csv").SelectMany(P0Csv).ToList();
            var tm = Directory.GetFiles(dir, "*-p0-templates.csv").SelectMany(P0Csv).ToList();
            var keys = n3.Select(r => r[0]).Distinct().OrderBy(k => P0D(n3.First(r => r[0] == k)[1])).ToList();
            sb.AppendLine("Keys: " + string.Join(", ", keys.Select(k => k + " (day " + n3.First(r => r[0] == k)[1] + ")")));
            sb.AppendLine();
            sb.AppendLine("## N3c predicted per-path median (m ref): window / in-footprint / last 24 h; today first");
            sb.AppendLine();
            sb.AppendLine("| config | " + string.Join(" | ", keys.Select(k => "day " + n3.First(r => r[0] == k)[1])) + " |");
            sb.AppendLine("|---|" + string.Concat(keys.Select(k => "---|")));
            Func<string, int, string, string[]> row = (k, c, g) => n3.FirstOrDefault(r => r[0] == k && r[2] == c.ToString(CultureInfo.InvariantCulture) && r[4] == g);
            string[] segs = { "window", "in-footprint", "last 24 h" };
            sb.AppendLine("| today | " + string.Join(" | ", keys.Select(k => string.Join(" / ", segs.Select(g => row(k, 0, g)[5])))) + " |");
            for (int c = 0; c < P0NC; c++)
                sb.AppendLine("| " + P0CfgName(c) + " | " + string.Join(" | ", keys.Select(k => string.Join(" / ", segs.Select(g => row(k, c, g)[6])))) + " |");
            sb.AppendLine();
            sb.AppendLine("Share of paths >= -200 m (in-footprint / last 24 h):");
            sb.AppendLine();
            sb.AppendLine("| config | " + string.Join(" | ", keys.Select(k => "day " + n3.First(r => r[0] == k)[1])) + " |");
            sb.AppendLine("|---|" + string.Concat(keys.Select(k => "---|")));
            for (int c = 0; c < P0NC; c++)
                sb.AppendLine("| " + P0CfgName(c) + " | " + string.Join(" | ", keys.Select(k => row(k, c, "in-footprint")[7] + " / " + row(k, c, "last 24 h")[7])) + " |");
            sb.AppendLine();
            sb.AppendLine("## N2 pooled (mature templates W >= 0.5, GD < 0.05): share with core median >= 4 cm/s ref");
            sb.AppendLine();
            var mat = tm.Where(r => r[5] == "1").ToList();
            int nKeysT = tm.Select(r => r[0]).Distinct().Count();
            sb.AppendLine("keys " + nKeysT + ", mature templates " + mat.Count + ", excluded " + (tm.Count - mat.Count) + " (K9 needs >= 6 keys and >= 20 templates)");
            sb.AppendLine();
            sb.AppendLine("| config | share >= 4 cm/s | median of template medians cm/s | excluded templates' median of medians cm/s |");
            sb.AppendLine("|---|---|---|---|");
            Func<int, double> n2 = col => Share(mat.Select(r => P0D(r[col]) >= 0.04));
            sb.AppendLine("| today | " + Fx(n2(7)) + " | " + Cm(Median(mat.Select(r => P0D(r[7])))) + " | " + Cm(Median(tm.Where(r => r[5] != "1").Select(r => P0D(r[7])))) + " |");
            for (int c = 0; c < P0NC; c++)
                sb.AppendLine("| " + P0CfgName(c) + " | " + Fx(n2(8 + c)) + " | " + Cm(Median(mat.Select(r => P0D(r[8 + c])))) + " | " + Cm(Median(tm.Where(r => r[5] != "1").Select(r => P0D(r[8 + c])))) + " |");
            sb.AppendLine();
            // the build gate, per band constant, on the full design (dry slot removed)
            sb.AppendLine("## Build gate for item 1 (N3c median >= -100 m in BOTH segments on >= 5 of 6 keys, no key below -200 m; N2 >= 70 % pooled at some WBandE <= 0.060)");
            sb.AppendLine();
            bool enough = keys.Count >= 6 && nKeysT >= 6 && mat.Count >= 20;
            string smallest = null;
            for (int b = 1; b < P0NB; b++)
            {
                int c = 2 * b;
                int pass = keys.Count(k => P0D(row(k, c, "in-footprint")[6]) >= -100 && P0D(row(k, c, "last 24 h")[6]) >= -100);
                bool low = keys.Any(k => P0D(row(k, c, "in-footprint")[6]) < -200 || P0D(row(k, c, "last 24 h")[6]) < -200);
                bool n3ok = pass >= 5 && !low;
                bool n2ok = n2(8 + c) >= 0.70;
                if (n3ok && n2ok && smallest == null && enough) smallest = F(P0Band[b], "0.000");
                sb.AppendLine("- WBandE " + F(P0Band[b], "0.000") + ": N3c keys passing " + pass + "/" + keys.Count + (low ? ", a key below -200 m" : ", none below -200 m") + " -> " + (n3ok ? "PASS" : "FAIL")
                              + "; N2 " + Fx(n2(8 + c)) + " -> " + (n2ok ? "PASS" : "FAIL"));
            }
            sb.AppendLine();
            sb.AppendLine(!enough ? "VERDICT: incomplete (fewer than 6 keys or 20 mature templates)" : smallest != null ? "VERDICT: PASS, smallest passing WBandE " + smallest : "VERDICT: FAIL");
            return sb.ToString();
        }
    }
}
