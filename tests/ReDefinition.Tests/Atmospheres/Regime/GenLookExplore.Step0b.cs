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
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // GENERATOR-DESIGN STEP 0b (test only, production code read only; measures, no pass bars):
    //   (1) the band CORE's w_mid (prof x taper >= 0.9 of the cold-front slab, sampled in the template frame, N2);
    //   (2) the skeleton's w split by term along the step-0 back-trajectories (band / off-cold / off-warm / warm-sector, level m1): the
    //       template ascent, the envelope pair's positive and negative part (D2), the dry slot, belts and subtropical subsidence, migratory
    //       highs (D4), Ekman up / down (D3), orographic, TC, MCS and the mass balance's compensation (D1 = W - raw); each as the time integral
    //       (reference metres) over the window, the segment inside the parent's footprint (born, rho < cull) and the last 24 h, plus the
    //       terms at the path's descent minimum; N3c on the footprint segment and the last 24 h (check R3 (b));
    //   (3) the structure function of the RDF node values at today's 170 nodes (P21CCoverExplore F3 method) for ClosureA;
    //   (4) N6 as chord lengths along rows (and columns) of the 0.5-deg mask cover >= 0.5;
    //   (5) N7 at 90 deg for mature+ cyclones.
    public partial class GenLookExplore
    {
        private static readonly string[] TermNames =
        {
            "tmpl ascent", "env +", "env - (D2)", "dry slot + (C)", "belt +", "subtrop -", "migr highs (D4)", "Ekman +", "Ekman - (D3)", "orographic", "TC", "MCS",
            "compensation (D1)"
        };

        private const int NT = 13, TD1 = 12;
        private static readonly double[] EkShare = { 1.0, 0.5, 0.0 };

        private static double Ss(double a, double b, double x)
        {
            double t = (x - a) / (b - a);
            t = t < 0 ? 0 : (t > 1 ? 1 : t);
            return t * t * (3 - 2 * t);
        }

        // the skeleton's w terms per level k (reference m/s) at a place; returns the largest recomposition error (body m/s) against the sample
        private static double LevelTerms(Skel s, SkeletonSnapshot snap, double lat, double lon, SkeletonSample sc, double[,] t)
        {
            SkeletonBody b = s.Body;
            DynamicsReferenceTable T = b.Ref;
            double wf = b.WFactor;
            s.Sample(snap, lat, lon, sc);
            double belt, sub;
            Belts.At(b, lat, lon, snap.Ut, out belt, out sub);
            var to = new TemplateOutput();
            to.Clear(sub);
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
            double zL = T.WHeightRefM(0) / T.TroposphereE, zM = T.WHeightRefM(1) / T.TroposphereE, zH = T.WHeightRefM(2) / T.TroposphereE;
            CycloneTemplate[] tp = snap.Templates;
            if (tp != null)
                for (int i = 0; i < tp.Length; i++)
                    if (CycloneTemplates.InReach(tp[i], sinLat, cosLat, lon))
                        CycloneTemplates.Evaluate(tp[i], sinLat, cosLat, lat, lon, zL, zM, zH, false, ref to);
            double err = 0;
            double[] asc = { to.AscentLow, to.AscentMid, to.AscentHigh }, env = { to.EnvLow, to.EnvMid, to.EnvHigh };
            double[] bnd = { to.BandLow, to.BandMid, to.BandHigh };
            // GENERATOR-DESIGN 5.1 (C): the templates' own compensating descent joins the dry-slot term (both are the cyclone's descent)
            double[] cmp = { 0.0, to.CompMid, to.CompHigh };
            // GEN-1 item 1 (Skeleton.Sample): mid / high levels with the band at WBandE, the masks and the subtropical renormalisation
            double c0, c1, c2, c3;
            s.CellWeights(lat, snap.DeclinationLag, out c0, out c1, out c2, out c3);
            double subR = snap.SubR != null ? snap.SubR[0] * c0 + snap.SubR[1] * c1 + snap.SubR[2] * c2 + snap.SubR[3] * c3 : 0.0;
            for (int k = 0; k < 3; k++)
            {
                double keep = k == 0 ? 1.0 : 1.0 - sc.Ms;
                double a = k == 0 ? T.WFrontE * asc[k] : Math.Max(T.WFrontE * asc[k], T.WBandE * bnd[k]), e = T.WFrontE * env[k], d = -(T.WDryE * to.Descent + cmp[k]) * keep;
                err = Math.Max(err, Math.Abs((a + e + d) * wf - sc.WFrontal[k]));
                double bp = T.WBeltE * belt, sn = k == 0 ? -0.5 * T.WSubE * sub : -T.WSubE * sub * keep * (1.0 + subR);
                err = Math.Max(err, Math.Abs((bp + sn) * wf - sc.WBelts[k]));
                double ek = EkShare[k] * sc.WEkman / wf, oro = EkShare[k] * sc.WOrographic / wf;
                t[k, 0] = a;
                t[k, 1] = Math.Max(e, 0.0);
                t[k, 2] = Math.Min(e, 0.0);
                t[k, 3] = d;
                t[k, 4] = bp;
                t[k, 5] = sn;
                t[k, 6] = sc.WHighs[k] / wf;
                t[k, 7] = Math.Max(ek, 0.0);
                t[k, 8] = Math.Min(ek, 0.0);
                t[k, 9] = oro;
                t[k, 10] = sc.WTc[k] / wf;
                t[k, 11] = sc.WMcs[k] / wf;
                double raw = 0;
                for (int j = 0; j < TD1; j++) raw += t[k, j];
                t[k, TD1] = sc.W[k] / wf - raw;
            }
            return err;
        }

        // the terms at height z (reference m): linear between the three w heights, held beyond them
        private static void AtHeight(DynamicsReferenceTable T, double[,] t, double z, double[] o)
        {
            double h0 = T.WHeightRefM(0), h1 = T.WHeightRefM(1), h2 = T.WHeightRefM(2);
            int k;
            double f;
            if (z <= h0) { k = 0; f = 0; }
            else if (z < h1) { k = 0; f = (z - h0) / (h1 - h0); }
            else if (z < h2) { k = 1; f = (z - h1) / (h2 - h1); }
            else { k = 1; f = 1; }
            for (int j = 0; j < NT; j++) o[j] = (1 - f) * t[k, j] + f * t[k + 1, j];
        }

        // prof x taper of the cold-front slab (CycloneTemplate.cs Evaluate) at (along, n)
        private static double CoreProf(in CycloneTemplate t, double along, double n)
        {
            double eL = Math.Max(0.25 * t.Wc, t.MinW), eT = Math.Max(0.5 * t.Wc, t.MinW);
            double prof = n >= 0.0 ? 1.0 - Ss(0.25 * t.Wc, 0.25 * t.Wc + eL, n) : 1.0 - Ss(0.5 * t.Wc, 0.5 * t.Wc + eT, -n);
            double taper = Ss(-0.05 * t.Lc, 0.15 * t.Lc, along) * (1.0 - Ss(0.85 * t.Lc, t.Lc, along));
            return prof * taper;
        }

        private static double FrontsOn(in CycloneTemplate t, double latRad)
        {
            if (t.HeadOnly) return 0.0;
            return (1.0 - t.GD) * Ss(t.ClipLat - CycloneTemplates.ClipFade, t.ClipLat, t.Hs * latRad);
        }

        private static string Cm(double ms) { return double.IsNaN(ms) ? "nan" : (100.0 * ms).ToString("0.00", CultureInfo.InvariantCulture); }

        private void Step0b(Skel s, SnapRasterCache cache, RdfGridCpu cpu, SkeletonSnapshot snap, double ut, float[][] g, int w, int h, double deg, string tag, string dir,
            StringBuilder o, Baseline bl)
        {
            o.AppendLine();
            o.AppendLine("## " + tag);
            Step0bCore(s, snap, o, bl);
            Step0bPaths(s, cache, cpu, snap, ut, w, h, deg, tag, dir, o, bl);
            Step0bStructure(cpu, o, bl, sfSum, sfCnt, "key");
            Step0bChords(g, w, h, deg, o, bl);
            Step0bDrySlot(snap, g[0], w, h, deg, o, bl);
        }

        // ---------------------------------------------------------------- (1) the band core

        private static void Step0bCore(Skel s, SkeletonSnapshot snap, StringBuilder o, Baseline bl)
        {
            CycloneTemplate[] tp = snap.Templates;
            double wf = s.Body.WFactor;
            if (tp == null)
            {
                o.AppendLine("(1) no templates");
                return;
            }
            // per sample: w_mid ref, template ascent ref, compensation ref, along / Lc, the full band factor, template, n / Wc
            var bag = new ConcurrentBag<double[]>();
            double maxErr = 0;
            object gate = new object();
            Parallel.For(0, tp.Length, () => new SkeletonSample(), (i, ls, sc) =>
            {
                CycloneTemplate t = tp[i];
                if (!t.Valid || t.HeadOnly) return sc;
                var lt = new double[3, NT];
                double eL = Math.Max(0.25 * t.Wc, t.MinW), eT = Math.Max(0.5 * t.Wc, t.MinW);
                double nLo = -(0.5 * t.Wc + eT), nHi = 0.25 * t.Wc + eL;
                double err = 0;
                for (int ia = 0; ia <= 100; ia++)
                {
                    double along = -0.05 * t.Lc + 1.05 * t.Lc * ia / 100.0;
                    for (int jn = 0; jn <= 40; jn++)
                    {
                        double n = nLo + (nHi - nLo) * jn / 40.0;
                        double pt = CoreProf(t, along, n);
                        if (pt < 0.9) continue;
                        double nRaw = n + t.Kappa * along * along;
                        double x = -along * t.SinTc + nRaw * t.CosTc, y = -along * t.CosTc - nRaw * t.SinTc;
                        double lat, lon;
                        CycloneTemplates.FrameToLatLon(t, x, y, out lat, out lon);
                        double fo = FrontsOn(t, lat);
                        if (!(fo > 0.0)) continue;
                        double fracture = 1.0;
                        if (t.ShapiroKeyser && t.GF > 0.0)
                        {
                            double fa = along / (0.6 * t.L);
                            fracture = 1.0 - 0.9 * t.GF * Math.Exp(-fa * fa);
                        }
                        err = Math.Max(err, LevelTerms(s, snap, lat, lon, sc, lt));
                        double w1 = sc.W[1] / wf;
                        bag.Add(new[] { w1, lt[1, 0], lt[1, TD1], along / t.Lc, pt * fo * fracture, i, n / t.Wc, t.GD, t.W });
                    }
                }
                lock (gate) maxErr = Math.Max(maxErr, err);
                return sc;
            }, sc => { });
            var all = bag.ToList();
            Func<IEnumerable<double[]>, string> stats = xs =>
            {
                var a = xs.ToList();
                if (a.Count == 0) return "n 0";
                var wv = a.Select(x => x[0]).ToList();
                return "n " + a.Count + " | w_mid ref cm/s median " + Cm(Median(wv)) + ", mean " + Cm(wv.Average()) + ", p10 " + Cm(Quantile(wv, 0.1)) + ", p25 " + Cm(Quantile(wv, 0.25))
                       + ", p75 " + Cm(Quantile(wv, 0.75)) + ", p90 " + Cm(Quantile(wv, 0.9)) + "; share >= 4 cm/s ref " + Fx(Share(wv.Select(x => x >= 0.04)))
                       + " | template ascent part median " + Cm(Median(a.Select(x => x[1]))) + " | compensation median " + Cm(Median(a.Select(x => x[2])));
            };
            int nT = all.Select(x => (int)x[5]).Distinct().Count();
            o.AppendLine("(1) N2 band CORE (prof x taper >= 0.9, frontsOn > 0; template frame grid 101 along x 41 across; " + nT + " templates; recomposition error max "
                         + F(maxErr, "0.0e+0") + " m/s body; w ref = body / WFactor " + F(wf, "0.###") + ")");
            o.AppendLine("   all core samples: " + stats(all));
            o.AppendLine("   band factor incl. frontsOn x fracture >= 0.9: " + stats(all.Where(x => x[4] >= 0.9)));
            o.AppendLine("   along/Lc 0.10-0.40: " + stats(all.Where(x => x[3] >= 0.1 && x[3] < 0.4)));
            o.AppendLine("   along/Lc 0.40-0.70: " + stats(all.Where(x => x[3] >= 0.4 && x[3] < 0.7)));
            o.AppendLine("   along/Lc 0.70-0.90: " + stats(all.Where(x => x[3] >= 0.7 && x[3] <= 0.9)));
            o.AppendLine("   GD < 0.05 (not dissolving): " + stats(all.Where(x => x[7] < 0.05)));
            var perT = all.GroupBy(x => (int)x[5]).Select(gp => Median(gp.Select(x => x[0]))).OrderBy(x => x).ToList();
            o.AppendLine("   per-template core median w_mid ref cm/s (sorted): " + string.Join(" ", perT.Select(Cm)) + "; templates with median >= 4 cm/s "
                         + perT.Count(x => x >= 0.04) + "/" + perT.Count);
            // the P0 subset (GENERATOR-DESIGN rev 5 K9: mature templates, W >= 0.5 and GD < 0.05)
            var perM = all.Where(x => x[8] >= 0.5 && x[7] < 0.05).GroupBy(x => (int)x[5]).Select(gp => Median(gp.Select(x => x[0]))).ToList();
            o.AppendLine("   mature (W >= 0.5, GD < 0.05) templates with median >= 4 cm/s " + perM.Count(x => x >= 0.04) + "/" + perM.Count);
            bl.Add("(1) N2 core w_mid ref cm/s median", 100.0 * Median(all.Select(x => x[0])));
            bl.Add("(1) N2 core w_mid ref cm/s mean", all.Count > 0 ? 100.0 * all.Average(x => x[0]) : double.NaN);
            bl.Add("(1) N2 core share >= 4 cm/s ref", Share(all.Select(x => x[0] >= 0.04)));
            bl.Add("(1) N2 core (band >= 0.9 incl. fade) w_mid ref cm/s median", 100.0 * Median(all.Where(x => x[4] >= 0.9).Select(x => x[0])));
        }

        // ---------------------------------------------------------------- (2) + (6) the descent decomposition and N3c split

        private static ConcurrentDictionary<string, ConcurrentBag<int[]>> ClassifyNodes0b(Skel s, RdfGridCpu cpu, SkeletonSnapshot snap)
        {
            double R = s.Body.RadiusM;
            CycloneTemplate[] tp = snap.Templates;
            var bags = new ConcurrentDictionary<string, ConcurrentBag<int[]>>();
            if (tp == null) return bags;
            Action<string, int, int> put = (k, node, ti) => bags.GetOrAdd(k, x => new ConcurrentBag<int[]>()).Add(new[] { node, ti });
            // the same classes as Step0Trajectories (band / off-cold / off-warm / warm-sector)
            Parallel.For(0, 6 * RdfGrid.NodeN, () => new SkeletonSample(), (fr, ls, sc) =>
            {
                int face = fr / RdfGrid.NodeN, row = fr % RdfGrid.NodeN;
                for (int col = 0; col < RdfGrid.NodeN; col++)
                {
                    int node = RdfGrid.NodeIndex(face, row, col);
                    float la, lo;
                    cpu.Arrival(node, out la, out lo);
                    double lat = la, lon = lo, sinLat = Math.Sin(lat), cosLat = Math.Cos(lat);
                    s.Sample(snap, lat, lon, sc);
                    double bestN = double.MaxValue;
                    int bandT = -1, offT = -1, wsT = -1, offSide = 0;
                    for (int i = 0; i < tp.Length; i++)
                    {
                        if (!tp[i].Valid || !CycloneTemplates.InReach(tp[i], sinLat, cosLat, lon)) continue;
                        double x, y;
                        CycloneTemplates.LatLonToFrame(tp[i], lat, lon, out x, out y);
                        double along, n, rho;
                        BandFrame(tp[i], lat, lon, out along, out n, out rho);
                        if (!tp[i].HeadOnly && along > -tp[i].Wc && along < tp[i].Lc + tp[i].Wc && Math.Abs(n) < bestN)
                        {
                            bestN = Math.Abs(n);
                            bandT = i;
                        }
                        if (!tp[i].HeadOnly && tp[i].GD <= 0.5 && along >= 0.15 * tp[i].Lc && along <= 0.85 * tp[i].Lc)
                        {
                            double an = Math.Abs(n) / R * 180.0 / Math.PI;
                            if (an >= 4.0 && an <= 5.0 && sc.ColdFront < 0.2)
                            {
                                offT = i;
                                offSide = n < 0 ? -1 : 1;
                            }
                        }
                        double ewx = -tp[i].CosTw, ewy = tp[i].SinTw;
                        double xw = x * tp[i].SinTw + y * tp[i].CosTw, d = x * ewx + y * ewy;
                        double dc = d - 0.25 * (xw - 0.45 * tp[i].Lw) * (xw - 0.45 * tp[i].Lw) / tp[i].L;
                        if (!tp[i].HeadOnly && n > tp[i].Wc && -dc > Math.Max(0.35 * tp[i].Ds, 3.0 * tp[i].MinW) && rho < 1.5 * tp[i].L && sc.ColdFront < 0.2 && sc.WarmFront < 0.2)
                            wsT = i;
                    }
                    if (sc.ColdFront >= 0.5 && bandT >= 0) put("band", node, bandT);
                    if (offT >= 0) put(offSide < 0 ? "off-cold" : "off-warm", node, offT);
                    if (wsT >= 0) put("warm-sector", node, wsT);
                }
                return sc;
            }, sc => { });
            return bags;
        }

        private sealed class PathTerms
        {
            internal readonly double[] All = new double[NT], Fp = new double[NT], L24 = new double[NT], AtMin = new double[NT];
            internal double DzAll, DzFp, Dz24, FpH, BornH, WMin = double.NaN, WMinBackH = double.NaN;
            internal double CoreH, CoreW = double.NaN; // band paths: hours in the arrival template's core and the mean level-1 w there
            internal double SkNet;
            internal float LatA, LonA;
        }

        private static void Step0bPaths(Skel s, SnapRasterCache cache, RdfGridCpu cpu, SkeletonSnapshot snap, double ut, int w, int h, double deg, string tag, string dir,
            StringBuilder o, Baseline bl)
        {
            SkeletonBody body = s.Body;
            DynamicsReferenceTable T = body.Ref;
            float[] bc = RdfPack.Body(body);
            double kSec = body.Lattice.KeyframeSeconds, st = body.St, wf = body.WFactor;
            double hourRef = 3600.0 / st;
            ConcurrentDictionary<string, ConcurrentBag<int[]>> bags = ClassifyNodes0b(s, cpu, snap);
            string[] keys = { "band", "off-cold", "off-warm", "warm-sector" };
            o.AppendLine("(2) w BY TERM along the step-0 m1 back-trajectories (skeleton terms at each point's own UT and place, interpolated in z between the w heights "
                         + "1/5/9 km ref; integrals = sum w_ref x dt_ref in REFERENCE metres; window = the trace's 74 h; footprint = segments where the arrival's parent "
                         + "exists and rho < cull; last 24 h = segments within 24 h ref of the arrival). Terms: " + string.Join(" | ", TermNames));
            var csv = new StringBuilder("cat,lat_a,lon_a,dz_all,dz_fp,dz_24,fp_h,born_h,sk_net,w_min,w_min_back_h,core_h,core_w,"
                                        + string.Join(",", TermNames.Select(x => "all:" + x)) + "," + string.Join(",", TermNames.Select(x => "fp:" + x)) + ","
                                        + string.Join(",", TermNames.Select(x => "l24:" + x)) + "," + string.Join(",", TermNames.Select(x => "min:" + x)) + "\n");
            foreach (string key in keys)
            {
                ConcurrentBag<int[]> bag;
                if (!bags.TryGetValue(key, out bag)) continue;
                var sel = bag.OrderBy(x => x[0]).ToList();
                int stride = Math.Max(1, (int)Math.Ceiling(sel.Count / (double)MaxPerCategory));
                var nodes = new List<int[]>();
                for (int i = 0; i < sel.Count; i += stride) nodes.Add(sel[i]);
                var res = new PathTerms[nodes.Count];
                double maxErr = 0;
                object gate = new object();
                Parallel.For(0, nodes.Count, () => new SkeletonSample(), (ii, ls, sc) =>
                {
                    int node = nodes[ii][0], ti = nodes[ii][1];
                    float la, lo;
                    cpu.Arrival(node, out la, out lo);
                    float rhT, rhS;
                    List<Pt> p = TracePath(cpu, body, bc, la, lo, 1, out rhT, out rhS);
                    var r = new PathTerms { LatA = la, LonA = lo };
                    long id = -1;
                    foreach (SkeletonSystem y in snap.Systems)
                        if (y.Template == ti)
                            id = y.Id;
                    int nP = p.Count;
                    var tv = new double[nP][];
                    var born = new bool[nP];
                    var inFp = new bool[nP];
                    var core = new bool[nP];
                    var w1 = new double[nP];
                    var lt = new double[3, NT];
                    double err = 0;
                    for (int k = 0; k < nP; k++)
                    {
                        SkeletonSnapshot sk = k == 0 ? snap : cache.Snap((long)Math.Round((ut - p[k].T) / kSec));
                        err = Math.Max(err, LevelTerms(s, sk, p[k].Lat, p[k].Lon, sc, lt));
                        tv[k] = new double[NT];
                        AtHeight(T, lt, p[k].Z, tv[k]);
                        w1[k] = sc.W[1] / wf;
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
                        core[k] = CoreProf(t0, along, n) >= 0.9 && FrontsOn(t0, p[k].Lat) > 0.0;
                    }
                    double wMin = double.MaxValue, coreW = 0;
                    int kMin = 0;
                    for (int k = 1; k < nP; k++)
                    {
                        double dt = p[k].H * st, dz = p[k - 1].Z - p[k].Z;
                        double wt = tv[k].Sum();
                        r.DzAll += dz;
                        r.SkNet += wt * dt;
                        bool fp = born[k] && inFp[k];
                        bool l24 = p[k].T <= 24.0 * hourRef;
                        if (fp)
                        {
                            r.DzFp += dz;
                            r.FpH += p[k].H / hourRef;
                        }
                        if (born[k]) r.BornH += p[k].H / hourRef;
                        if (l24) r.Dz24 += dz;
                        for (int j = 0; j < NT; j++)
                        {
                            r.All[j] += tv[k][j] * dt;
                            if (fp) r.Fp[j] += tv[k][j] * dt;
                            if (l24) r.L24[j] += tv[k][j] * dt;
                        }
                        if (wt < wMin)
                        {
                            wMin = wt;
                            kMin = k;
                        }
                        if (core[k])
                        {
                            r.CoreH += p[k].H / hourRef;
                            coreW += w1[k] * p[k].H / hourRef;
                        }
                    }
                    if (nP > 1)
                    {
                        r.WMin = wMin;
                        r.WMinBackH = p[kMin].T / hourRef;
                        Array.Copy(tv[kMin], r.AtMin, NT);
                    }
                    if (r.CoreH > 0) r.CoreW = coreW / r.CoreH;
                    lock (gate) maxErr = Math.Max(maxErr, err);
                    res[ii] = r;
                    return sc;
                }, sc => { });
                var l = res.ToList();
                o.AppendLine("  " + key + " m1 (of " + sel.Count + ") n " + l.Count + "; recomposition error max " + F(maxErr, "0.0e+0") + " m/s body");
                Action<string, Func<PathTerms, double[]>, Func<PathTerms, double>> block = (name, arr, dzOf) =>
                {
                    var mean = new double[NT];
                    for (int j = 0; j < NT; j++) mean[j] = l.Average(x => arr(x)[j]);
                    double neg = mean.Where(x => x < 0).Sum(), pos = mean.Where(x => x > 0).Sum();
                    o.AppendLine("     " + name + ": trace dz mean " + F(l.Average(dzOf), "0") + " m, median " + F(Median(l.Select(dzOf)), "0") + " m; skeleton terms net "
                                 + F(mean.Sum(), "0") + " m (ascent parts " + F(pos, "0") + ", descent parts " + F(neg, "0") + ")");
                    o.AppendLine("        mean m per term: " + string.Join(", ", Enumerable.Range(0, NT).Where(j => Math.Abs(mean[j]) >= 0.5).Select(j => TermNames[j] + " " + F(mean[j], "0"))));
                    o.AppendLine("        share of the descent parts: " + string.Join(", ", Enumerable.Range(0, NT).Where(j => mean[j] < 0 && neg < 0 && mean[j] / neg >= 0.005)
                        .OrderBy(j => mean[j]).Select(j => TermNames[j] + " " + F(mean[j] / neg, "0.00"))));
                    if (neg < 0) bl.Add("(2) " + key + " " + name + " D1 share of descent", Math.Min(mean[TD1], 0.0) / neg);
                    bl.Add("(2) " + key + " " + name + " D1 compensation m", mean[TD1]);
                    bl.Add("(2) " + key + " " + name + " D2 envelope - m", mean[2]);
                    bl.Add("(2) " + key + " " + name + " D3 Ekman - m", mean[8]);
                    bl.Add("(2) " + key + " " + name + " D4 highs m", mean[6]);
                };
                block("window", x => x.All, x => x.DzAll);
                block("footprint", x => x.Fp, x => x.DzFp);
                block("last 24 h", x => x.L24, x => x.Dz24);
                o.AppendLine("     footprint hours ref median " + Fx(Median(l.Select(x => x.FpH))) + " (born " + Fx(Median(l.Select(x => x.BornH))) + "); share of paths with footprint >= 6 h "
                             + Fx(Share(l.Select(x => x.FpH >= 6.0))));
                var mins = l.Where(x => !double.IsNaN(x.WMin)).ToList();
                if (mins.Count > 0)
                    o.AppendLine("     descent minimum: w ref median " + Cm(Median(mins.Select(x => x.WMin))) + " cm/s at " + Fx(Median(mins.Select(x => x.WMinBackH))) + " h back; terms there (median cm/s): "
                                 + string.Join(", ", Enumerable.Range(0, NT).Select(j => new { j, v = Median(mins.Select(x => x.AtMin[j])) }).Where(z => Math.Abs(z.v) >= 5e-5)
                                     .Select(z => TermNames[z.j] + " " + Cm(z.v))));
                if (key == "band")
                {
                    var cs = l.Where(x => x.CoreH > 0).ToList();
                    o.AppendLine("     band CORE along the band paths (arrival template, prof x taper >= 0.9): paths touching the core " + cs.Count + "/" + l.Count + ", hours in core median "
                                 + Fx(Median(cs.Select(x => x.CoreH))) + ", level-1 w ref while in core median " + Cm(Median(cs.Select(x => x.CoreW))) + " cm/s");
                    bl.Add("(1) band paths: hours in core median", Median(cs.Select(x => x.CoreH)));
                    bl.Add("(1) band paths: w_mid ref in core cm/s", 100.0 * Median(cs.Select(x => x.CoreW)));
                }
                if (key == "warm-sector")
                {
                    o.AppendLine("     (6) N3c warm-sector m1 net z: window median " + F(Median(l.Select(x => x.DzAll)), "0") + " m; footprint segment median " + F(Median(l.Select(x => x.DzFp)), "0")
                                 + " m (mean " + F(l.Average(x => x.DzFp), "0") + "); last 24 h median " + F(Median(l.Select(x => x.Dz24)), "0") + " m (mean " + F(l.Average(x => x.Dz24), "0")
                                 + "); share >= -200 m: window " + Fx(Share(l.Select(x => x.DzAll >= -200))) + ", footprint " + Fx(Share(l.Select(x => x.DzFp >= -200))) + ", last 24 h "
                                 + Fx(Share(l.Select(x => x.Dz24 >= -200))));
                    bl.Add("(6) N3c window median m", Median(l.Select(x => x.DzAll)));
                    bl.Add("(6) N3c footprint median m", Median(l.Select(x => x.DzFp)));
                    bl.Add("(6) N3c last 24 h median m", Median(l.Select(x => x.Dz24)));
                }
                foreach (PathTerms x in l)
                    csv.AppendLine(string.Join(",", new[] { key, F(x.LatA * 180 / Math.PI, "0.00"), F(x.LonA * 180 / Math.PI, "0.00"), F(x.DzAll, "0"), F(x.DzFp, "0"), F(x.Dz24, "0"),
                            Fx(x.FpH), Fx(x.BornH), F(x.SkNet, "0"), F(x.WMin, "0.00000"), Fx(x.WMinBackH), Fx(x.CoreH), F(x.CoreW, "0.00000") }
                        .Concat(x.All.Select(v => F(v, "0"))).Concat(x.Fp.Select(v => F(v, "0"))).Concat(x.L24.Select(v => F(v, "0"))).Concat(x.AtMin.Select(v => F(v, "0.00000")))));
            }
            File.WriteAllText(Path.Combine(dir, tag + "-step0b-terms.csv"), csv.ToString());
        }

        // ---------------------------------------------------------------- (3) the structure function at 170 nodes

        private static readonly double[] SfEdges = { 50, 70, 100, 140, 200, 280, 400, 560, 800, 1130, 1600 };
        private readonly double[,] sfSum = new double[3, 10];
        private readonly long[] sfCnt = new long[10];

        private static void Step0bStructure(RdfGridCpu cpu, StringBuilder o, Baseline bl, double[,] poolSum, long[] poolCnt, string label)
        {
            int nb = SfEdges.Length - 1;
            var sum = new double[3, nb];
            var cnt = new long[nb];
            if (cpu != null)
            {
                var la = new List<double>();
                var lo = new List<double>();
                var rv = new List<float[]>();
                var nodeOf = new List<int>();
                for (int face = 0; face < 6; face++)
                for (int row = 0; row < RdfGrid.NodeN; row++)
                for (int col = 0; col < RdfGrid.NodeN; col++)
                {
                    int node = RdfGrid.NodeIndex(face, row, col);
                    double a, b;
                    RdfGrid.NodeLatLon(node, out a, out b);
                    if (Math.Abs(a) > 70.0 * Math.PI / 180.0) continue;
                    la.Add(a);
                    lo.Add(b);
                    rv.Add(new float[3]);
                    nodeOf.Add(node);
                }
                int n = la.Count;
                Parallel.For(0, n, i =>
                {
                    for (int m = 0; m < 3; m++) rv[i][m] = cpu.NodeFloat(nodeOf[i], m);
                });
                var ux = new double[n];
                var uy = new double[n];
                var uz = new double[n];
                const int rows = 140, cols = 360;
                var buckets = new List<int>[rows * cols];
                for (int i = 0; i < buckets.Length; i++) buckets[i] = new List<int>();
                var bi0 = new int[n];
                var bj0 = new int[n];
                for (int i = 0; i < n; i++)
                {
                    double cl = Math.Cos(la[i]);
                    ux[i] = cl * Math.Cos(lo[i]);
                    uy[i] = cl * Math.Sin(lo[i]);
                    uz[i] = Math.Sin(la[i]);
                    int r = Math.Max(0, Math.Min(rows - 1, (int)Math.Floor(la[i] * 180.0 / Math.PI + 70.0)));
                    int c = ((int)Math.Floor(lo[i] * 180.0 / Math.PI + 180.0) % cols + cols) % cols;
                    bi0[i] = r;
                    bj0[i] = c;
                    buckets[r * cols + c].Add(i);
                }
                double maxLat = 5.0 * Math.PI / 180.0, dMaxDeg = SfEdges[nb] / 6371.0 * 180.0 / Math.PI;
                object gate = new object();
                Parallel.For(0, n, () => new Tuple<double[,], long[]>(new double[3, nb], new long[nb]), (i, ls, loc) =>
                {
                    int r0 = bi0[i], c0 = bj0[i];
                    double latMax = Math.Min(75.0, Math.Abs(la[i] * 180.0 / Math.PI) + 6.0);
                    int dl = Math.Min(179, (int)Math.Ceiling(dMaxDeg / Math.Cos(latMax * Math.PI / 180.0)) + 1);
                    for (int r = Math.Max(0, r0 - 6); r <= Math.Min(rows - 1, r0 + 6); r++)
                    for (int dc = -dl; dc <= dl; dc++)
                    {
                        int c = ((c0 + dc) % cols + cols) % cols;
                        foreach (int j in buckets[r * cols + c])
                        {
                            if (j <= i || Math.Abs(la[i] - la[j]) > maxLat) continue;
                            double cc = ux[i] * ux[j] + uy[i] * uy[j] + uz[i] * uz[j];
                            double dkm = Math.Acos(Math.Max(-1.0, Math.Min(1.0, cc))) * 6371.0;
                            if (dkm < SfEdges[0] || dkm >= SfEdges[nb]) continue;
                            int bi = 0;
                            while (dkm >= SfEdges[bi + 1]) bi++;
                            loc.Item2[bi]++;
                            for (int m = 0; m < 3; m++)
                            {
                                double dr = rv[i][m] - rv[j][m];
                                loc.Item1[m, bi] += 0.5 * dr * dr;
                            }
                        }
                    }
                    return loc;
                }, loc =>
                {
                    lock (gate)
                    {
                        for (int bi = 0; bi < nb; bi++)
                        {
                            cnt[bi] += loc.Item2[bi];
                            for (int m = 0; m < 3; m++) sum[m, bi] += loc.Item1[m, bi];
                        }
                    }
                });
                for (int bi = 0; bi < nb; bi++)
                {
                    poolCnt[bi] += cnt[bi];
                    for (int m = 0; m < 3; m++) poolSum[m, bi] += sum[m, bi];
                }
                o.AppendLine("(3) STRUCTURE FUNCTION (" + label + "; RDF node values NodeFloat at " + RdfGrid.NodeN + " nodes per face edge = 90 / " + RdfGrid.NodeN + " deg = "
                             + F(90.0 / RdfGrid.NodeN * Math.PI / 180.0 * 6371.0, "0.0") + " km Eq spacing; " + n + " nodes 0-70 deg; pairs |dlat| <= 5 deg)");
            }
            else
            {
                sum = poolSum;
                cnt = poolCnt;
                o.AppendLine("(3) STRUCTURE FUNCTION (" + label + ")");
            }
            // the W&F k^-2 line through their 60 km point: D(d) = 0.0022 d / 60 km (RegimeReference.cs ClosureA comment)
            for (int m = 0; m < 3; m++)
            {
                var line = new StringBuilder("   " + new[] { "low ", "mid ", "high" }[m] + ":");
                double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                double lEff = double.NaN, prevD = double.NaN, prevR = double.NaN;
                for (int bi = 0; bi < nb; bi++)
                {
                    double dc = Math.Sqrt(SfEdges[bi] * SfEdges[bi + 1]);
                    double dv = cnt[bi] > 0 ? sum[m, bi] / cnt[bi] : double.NaN;
                    double ratio = dv / (0.0022 * dc / 60.0);
                    line.Append(" " + F(dc, "0") + ":" + F(dv, "0.00000") + "(x" + F(ratio, "0.00") + ",n" + cnt[bi] + ")");
                    if (double.IsNaN(lEff) && ratio >= 1.0) lEff = bi == 0 ? dc : Math.Exp(Math.Log(prevD) + (Math.Log(dc) - Math.Log(prevD)) * (1.0 - prevR) / (ratio - prevR));
                    prevD = dc;
                    prevR = ratio;
                    if (dc >= 280.0 && cnt[bi] > 0)
                    {
                        double wgt = cnt[bi];
                        sw += wgt;
                        sx += wgt * dc;
                        sy += wgt * dv;
                        sxx += wgt * dc * dc;
                        sxy += wgt * dc * dv;
                    }
                }
                double slope = (sw * sxy - sx * sy) / (sw * sxx - sx * sx), icept = (sy - slope * sx) / sw, d0 = -icept / slope;
                line.Append(" | fit (d >= 280) D = c (d - d0): d0 " + F(d0, "0") + " km -> 17 sqrt(60/d0) = " + F(d0 > 0 ? 17.0 * Math.Sqrt(60.0 / d0) : double.NaN, "0.0")
                            + " | first scale at or above the k^-2 line " + F(lEff, "0") + " km -> 17 sqrt(60/L) = " + F(lEff > 0 ? 17.0 * Math.Sqrt(60.0 / lEff) : double.NaN, "0.0"));
                o.AppendLine(line.ToString());
                string lv = new[] { "low", "mid", "high" }[m];
                bl.Add("(3) " + label + " " + lv + " D(59 km)/line", cnt[0] > 0 ? sum[m, 0] / cnt[0] / (0.0022 * Math.Sqrt(SfEdges[0] * SfEdges[1]) / 60.0) : double.NaN);
                bl.Add("(3) " + label + " " + lv + " D(84 km)/line", cnt[1] > 0 ? sum[m, 1] / cnt[1] / (0.0022 * Math.Sqrt(SfEdges[1] * SfEdges[2]) / 60.0) : double.NaN);
                bl.Add("(3) " + label + " " + lv + " D(118 km)/line", cnt[3] > 0 ? sum[m, 3] / cnt[3] / (0.0022 * Math.Sqrt(SfEdges[3] * SfEdges[4]) / 60.0) : double.NaN);
                bl.Add("(3) " + label + " " + lv + " L at line km", lEff);
            }
        }

        // ---------------------------------------------------------------- (4) chord lengths

        // chords of mask = region && cover >= 0.5 along rows (zonal, wrapping) or columns (meridional); a chord end is CLOSED when the pixel
        // beyond it is in the region with cover < 0.5, else CENSORED (region edge: land, latitude limit). L50 = the length-weighted median.
        private static void Chords(float[] c, Func<int, bool> region, int w, int h, double deg, bool zonal, List<double> all, List<double> closed)
        {
            Func<int, bool> m = i => region(i) && c[i] >= 0.5f;
            if (zonal)
            {
                for (int y = 0; y < h; y++)
                {
                    double km = deg * KmDeg * Math.Cos(LatOf(y, deg) * Math.PI / 180.0);
                    int start = -1;
                    for (int x = 0; x < w; x++)
                        if (!m(y * w + x))
                        {
                            start = x;
                            break;
                        }
                    if (start < 0)
                    {
                        all.Add(w * km);
                        continue;
                    }
                    int run = 0;
                    for (int q = 1; q <= w; q++)
                    {
                        int x = (start + q) % w, i = y * w + x;
                        if (m(i) && q < w) run++;
                        else
                        {
                            if (run > 0)
                            {
                                int before = y * w + ((x - run - 1) % w + w) % w;
                                double len = run * km;
                                all.Add(len);
                                if (region(i) && region(before)) closed.Add(len);
                            }
                            run = 0;
                        }
                    }
                }
            }
            else
            {
                double km = deg * KmDeg;
                for (int x = 0; x < w; x++)
                {
                    int run = 0;
                    for (int y = 0; y <= h; y++)
                    {
                        int i = y < h ? y * w + x : -1;
                        if (i >= 0 && m(i)) run++;
                        else
                        {
                            if (run > 0)
                            {
                                int y0 = y - run - 1;
                                bool endOk = i >= 0 && region(i), startOk = y0 >= 0 && region(y0 * w + x);
                                all.Add(run * km);
                                if (endOk && startOk) closed.Add(run * km);
                            }
                            run = 0;
                        }
                    }
                }
            }
        }

        private static double LengthWeightedMedian(List<double> l)
        {
            if (l.Count == 0) return double.NaN;
            var a = l.OrderByDescending(x => x).ToList();
            double tot = a.Sum(), acc = 0;
            foreach (double x in a)
            {
                acc += x;
                if (acc >= 0.5 * tot) return x;
            }
            return a.Last();
        }

        private static void Step0bChords(float[][] g, int w, int h, double deg, StringBuilder o, Baseline bl)
        {
            float[] c = g[0], water = g[7];
            bool[] landE, landW;
            LandWithin(water, w, h, deg, 25.0, out landE, out landW);
            Func<int, double> latI = i => Math.Abs(LatOf(i / w, deg));
            var regions = new List<Tuple<string, Func<int, bool>>>
            {
                Tuple.Create("midlat ocean 30-60", (Func<int, bool>)(i => water[i] > 0.5f && latI(i) >= 30 && latI(i) < 60)),
                Tuple.Create("trade ocean 10-30 outside east basins", (Func<int, bool>)(i => water[i] > 0.5f && latI(i) >= 10 && latI(i) < 30 && !landE[i])),
                Tuple.Create("all surfaces 30-60", (Func<int, bool>)(i => latI(i) >= 30 && latI(i) < 60)),
            };
            o.AppendLine("(4) N6 L50 AS CHORD LENGTHS (cover >= 0.5 runs along rows = zonal / columns = meridional of the 0.5-deg grid; km Eq; L50 = length-weighted median; "
                         + "'closed' = both chord ends on cover < 0.5 inside the region, i.e. not cut by land or the latitude limit)");
            foreach (var rg in regions)
            {
                var za = new List<double>();
                var zc = new List<double>();
                var ma = new List<double>();
                var mc = new List<double>();
                Chords(c, rg.Item2, w, h, deg, true, za, zc);
                Chords(c, rg.Item2, w, h, deg, false, ma, mc);
                double zA = LengthWeightedMedian(za), zC = LengthWeightedMedian(zc), mA = LengthWeightedMedian(ma), mC = LengthWeightedMedian(mc);
                o.AppendLine("   " + rg.Item1 + ": zonal L50 " + F(zA, "0") + " (closed " + F(zC, "0") + ", " + za.Count + "/" + zc.Count + " chords, median chord " + F(Median(za), "0")
                             + "); meridional L50 " + F(mA, "0") + " (closed " + F(mC, "0") + ", " + ma.Count + "/" + mc.Count + " chords, median chord " + F(Median(ma), "0") + ")");
                bl.Add("(4) N6 " + rg.Item1 + " zonal L50 km", zA);
                bl.Add("(4) N6 " + rg.Item1 + " zonal L50 closed km", zC);
                bl.Add("(4) N6 " + rg.Item1 + " meridional L50 km", mA);
            }
        }

        // ---------------------------------------------------------------- (5) N7 at 90 deg

        private static void Step0bDrySlot(SkeletonSnapshot snap, float[] c, int w, int h, double deg, StringBuilder o, Baseline bl)
        {
            int matN = 0, mat90 = 0, mat60 = 0, allN = 0, all90 = 0;
            var lines = new StringBuilder();
            foreach (SkeletonSystem y in snap.Systems)
            {
                if (!SkeletonSnapshot.IsCyclone(y.Kind)) continue;
                double la0 = y.LatRad * 180.0 / Math.PI, lo0 = y.LonRad * 180.0 / Math.PI;
                double[] r5 = Ring(c, w, h, deg, la0, lo0, 5);
                // the largest CONTIGUOUS clear (< 0.3) arc (24 azimuths, 15 deg each, wrapping)
                int best = 0;
                for (int s0 = 0; s0 < 24; s0++)
                {
                    int run = 0;
                    while (run < 24 && r5[(s0 + run) % 24] < 0.3) run++;
                    best = Math.Max(best, run);
                }
                int clearDeg = r5.Count(x => x < 0.3) * 15, arcDeg = best * 15;
                string st = y.Stage ?? "";
                bool mature = st == "mature" || st == "occluded" || st == "bent-back" || st == "seclusion";
                allN++;
                if (clearDeg >= 90) all90++;
                if (mature)
                {
                    matN++;
                    if (clearDeg >= 90) mat90++;
                    if (clearDeg >= 60) mat60++;
                }
                if (mature) lines.AppendLine("     " + y.Kind + " " + st + " " + F(la0, "0.0") + "/" + F(lo0, "0.0") + " clear total " + clearDeg + " deg, largest contiguous arc " + arcDeg + " deg");
            }
            o.AppendLine("(5) N7 dry slot at 5 deg (clear < 0.3, total clear azimuth as step 0): mature+ " + mat90 + "/" + matN + " at >= 90 deg (" + mat60 + " at >= 60); all cyclones "
                         + all90 + "/" + allN + " at >= 90 deg");
            o.Append(lines);
            bl.Add("(5) N7 mature+ share >= 90 deg", matN > 0 ? (double)mat90 / matN : double.NaN);
            bl.Add("(5) N7 mature+ n", matN);
            bl.Add("(5) N7 mature+ count >= 90 deg", mat90);
        }
    }
}
