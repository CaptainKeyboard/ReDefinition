using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.MoistureTests
{
    using ReDefinition.Atmospheres.Advection;

    // S0 P19 diagnosis (category Explore, not in the suite): one arrival traced under several schedules, node by node (the production lattice
    // schedule, the same schedule at exact UTs, the halved schedule at exact UTs, the quartered one), to see where step-doubling differences
    // come from. Environment: P19_LAT, P19_LON (deg), P19_UT, P19_LEVEL.
    [TestClass]
    public class P19RdfExplore
    {
        private static double Env(string n, double d)
        {
            string v = Environment.GetEnvironmentVariable(n);
            return string.IsNullOrEmpty(v) ? d : double.Parse(v, CultureInfo.InvariantCulture);
        }

        // the flow rule's etaMax against the step criterion and the cost (P19_ETAS: comma list; P19_N: arrivals per level)
        [TestMethod, TestCategory("Explore")]
        public void SweepTheFlowRule()
        {
            // pairs "tolTexel:gate" separated by commas (the step controller)
            string etas = Environment.GetEnvironmentVariable("P19_ETAS") ?? "0.125:4";
            int n = (int)Env("P19_N", 10000);
            foreach (string e in etas.Split(','))
            {
                string[] p = e.Split(':');
                P19RdfTests.StepDoubling(n, double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture), 3);
            }
        }

        // a field taking the wind from one field and w from another (which float part moves the parity)
        private sealed class Hybrid : IRdfField
        {
            private readonly IRdfField wind, vert;
            internal Hybrid(IRdfField windFrom, IRdfField wFrom) { wind = windFrom; vert = wFrom; }
            public object NewScratch() { return new[] { wind.NewScratch(), vert.NewScratch() }; }
            public void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north, out double w,
                out double zetaAbs)
            {
                var s = (object[])scratch;
                double e2, n2, z2, w1;
                wind.Eval(s[0], step, age, latRad, lonRad, level, out east, out north, out w1, out zetaAbs);
                vert.Eval(s[1], step, age, latRad, lonRad, level, out e2, out n2, out w, out z2);
            }
            public double WaterAt(double latRad, double lonRad) { return wind.WaterAt(latRad, lonRad); }
            public double HEffAt(double latRad, double lonRad) { return wind.HEffAt(latRad, lonRad); }
            public ClimateTable Climate { get { return wind.Climate; } }
            public double SpeedFactor { get { return wind.SpeedFactor; } }
            public ReDefinition.Atmospheres.BodyParameters.BodyWeather Weather { get { return wind.Weather; } }
            public double SaturationQ(double latRad, double zE) { return wind.SaturationQ(latRad, zE); }
        }

        // a field with a constant offset on w and on the east wind (the problem's conditioning)
        private sealed class Offset : IRdfField
        {
            private readonly IRdfField f;
            private readonly double dw, du;
            internal Offset(IRdfField field, double wOffset, double eastOffset) { f = field; dw = wOffset; du = eastOffset; }
            public object NewScratch() { return f.NewScratch(); }
            public void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north, out double w,
                out double zetaAbs)
            {
                f.Eval(scratch, step, age, latRad, lonRad, level, out east, out north, out w, out zetaAbs);
                w += dw;
                east += du;
            }
            public double WaterAt(double latRad, double lonRad) { return f.WaterAt(latRad, lonRad); }
            public double HEffAt(double latRad, double lonRad) { return f.HEffAt(latRad, lonRad); }
            public ClimateTable Climate { get { return f.Climate; } }
            public double SpeedFactor { get { return f.SpeedFactor; } }
            public ReDefinition.Atmospheres.BodyParameters.BodyWeather Weather { get { return f.Weather; } }
            public double SaturationQ(double latRad, double zE) { return f.SaturationQ(latRad, zE); }
        }

        // the parity prediction split: float wind + double w, double wind + float w; and the double field against itself with the arrival moved
        // by 1 m (the problem's own conditioning)
        [TestMethod, TestCategory("Explore")]
        public void ParityPredictionSplit()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster r = P11TerrainRasterTests.HomeRaster();
            r.Derive(sheet);
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, r, true, Modularity.StockBodies.Weather("Kerbin"));
            var sk = new Skeleton(body);
            RdfSchedule sch = RdfSchedule.GridL0(body.St);
            double keyUt = 12445800;
            double gate = Env("P19_GATE", RdfReference.StepGate);
            float[] slots = new float[RdfPackLayout.SlotCount * RdfPackLayout.SlotFloats];
            long key = WeatherLattice.Reference.PackIndexOf(keyUt);
            foreach (int off in sch.Offsets()) RdfPack.PackSnapshot(body, sk.At((key - off) * WeatherLattice.Reference.PackSeconds), slots, RdfPackLayout.SlotOf(key - off) * RdfPackLayout.SlotFloats);
            var dbl = new SkeletonRdfField(sk, sch, keyUt, false);
            dbl.Prepare();
            var flt = new PackedRdfField(body, slots, RdfPack.Body(body), sch, key);
            var fw = new Hybrid(flt, dbl);
            var fv = new Hybrid(dbl, flt);
            var w6 = new Offset(dbl, 1e-6, 0.0);
            var w5 = new Offset(dbl, 1e-5, 0.0);
            var u5 = new Offset(dbl, 0.0, 1e-5);
            var rng = new Random(91);
            var max = new double[7];
            var cnt = new int[7];
            for (int i = 0; i < 300; i++)
            {
                double la, lo;
                L0Cube.LatLon(rng.Next(L0Cube.Count), out la, out lo);
                double lat = la * Math.PI / 180.0, lon = lo * Math.PI / 180.0;
                for (int m = 0; m < 3; m++)
                {
                    double a = RdfTrace.Trace(dbl, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh;
                    var v = new[]
                    {
                        RdfTrace.Trace(flt, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                        RdfTrace.Trace(fw, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                        RdfTrace.Trace(fv, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                        RdfTrace.Trace(dbl, sch, body.Sv, body.St, body.RadiusM, lat + 1.0 / body.RadiusM, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                        RdfTrace.Trace(w6, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                        RdfTrace.Trace(w5, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                        RdfTrace.Trace(u5, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, gate).Rh,
                    };
                    for (int k = 0; k < 7; k++)
                    {
                        max[k] = Math.Max(max[k], Math.Abs(v[k] - a));
                        if (Math.Abs(v[k] - a) > 0.01) cnt[k]++;
                    }
                }
            }
            string[] names = { "float all", "float wind only", "float w only", "double, arrival +1 m", "double, w + 1e-6 m/s", "double, w + 1e-5 m/s",
                "double, east wind + 1e-5 m/s" };
            for (int k = 0; k < 7; k++)
                Console.WriteLine(names[k] + ": |dRH| max " + max[k].ToString("0.00000", CultureInfo.InvariantCulture) + ", > 0.01: " + cnt[k] + " of 900");
        }

        // the shifted snapshot (SkeletonRdfField.ShiftTracked) against the catalogue at the later UT: centre distances per kind
        [TestMethod, TestCategory("Explore")]
        public void ShiftedSnapshotAgainstTheCatalogue()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, null, true, Modularity.StockBodies.Weather("Kerbin"));
            var sk = new Skeleton(body);
            RdfSchedule s1 = RdfSchedule.GridL0(body.St);
            double t0 = 13868400, d = 450.0;
            var f = new SkeletonRdfField(sk, s1, t0, false);
            SkeletonSnapshot a = sk.At(t0), b = sk.At(t0 + d), c = f.ShiftTracked(a, d);
            var byId = new Dictionary<long, SkeletonSystem>();
            foreach (SkeletonSystem y in b.Systems) byId[y.Id] = y;
            for (int i = 0; i < a.Systems.Count; i++)
            {
                SkeletonSystem ya = a.Systems[i], yc = c.Systems[i];
                SkeletonSystem yb;
                if (!byId.TryGetValue(ya.Id, out yb)) continue;
                double la = ya.LatRad, lo = ya.LonRad, lc = yc.LatRad, oc = yc.LonRad;
                if (ya.Template >= 0)
                {
                    la = a.Templates[ya.Template].LatT;
                    lo = a.Templates[ya.Template].LonT;
                    lc = c.Templates[ya.Template].LatT;
                    oc = c.Templates[ya.Template].LonT;
                }
                double lb = ya.Template >= 0 ? b.Templates[yb.Template].LatT : yb.LatRad, ob = ya.Template >= 0 ? b.Templates[yb.Template].LonT : yb.LonRad;
                Console.WriteLine(ya.Kind + " " + ya.Id + ": true move " + Sphere.Distance(RdfTrace.FromLatLonRad(la, lo), RdfTrace.FromLatLonRad(lb, ob), body.RadiusM).ToString("0")
                                  + " m, shifted vs true " + Sphere.Distance(RdfTrace.FromLatLonRad(lc, oc), RdfTrace.FromLatLonRad(lb, ob), body.RadiusM).ToString("0") + " m");
            }
            // the fields: shifted slot / unshifted slot against the catalogue at t0 + d, near every system
            var rng = new Random(5);
            var sa = new SkeletonSample();
            var sb = new SkeletonSample();
            var sc = new SkeletonSample();
            double maxS = 0, maxN = 0, sumS = 0, sumN = 0;
            int n = 0;
            foreach (SkeletonSystem y in a.Systems)
            {
                for (int k = 0; k < 20; k++)
                {
                    double plat = y.LatRad + 0.05 * (rng.NextDouble() - 0.5), plon = y.LonRad + 0.05 * (rng.NextDouble() - 0.5);
                    sk.Sample(b, plat, plon, sb);
                    sk.Sample(c, plat, plon, sc);
                    sk.Sample(a, plat, plon, sa);
                    for (int lv = 1; lv < 4; lv++)
                    {
                        double ds = Math.Sqrt(Math.Pow(sc.WindE[lv] - sb.WindE[lv], 2) + Math.Pow(sc.WindN[lv] - sb.WindN[lv], 2));
                        double dn = Math.Sqrt(Math.Pow(sa.WindE[lv] - sb.WindE[lv], 2) + Math.Pow(sa.WindN[lv] - sb.WindN[lv], 2));
                        maxS = Math.Max(maxS, ds);
                        maxN = Math.Max(maxN, dn);
                        sumS += ds;
                        sumN += dn;
                        n++;
                    }
                    if (Math.Abs(sc.W[0] - sb.W[0]) > 0.02) Console.WriteLine("  w0 differs at " + y.Kind + ": shifted " + sc.W[0] + " true " + sb.W[0] + " slot " + sa.W[0]);
                }
            }
            Console.WriteLine("wind vs the catalogue at t0 + d: shifted max " + maxS.ToString("0.0000") + " mean " + (sumS / n).ToString("0.00000") + "; unshifted max "
                              + maxN.ToString("0.0000") + " mean " + (sumN / n).ToString("0.00000") + " m/s");
        }

        // a double field that evaluates the float field at every same stage and records the difference with the double w parts
        private sealed class Recording : IRdfField
        {
            private readonly SkeletonRdfField d;
            private readonly PackedRdfField f;
            internal readonly List<double[]> Rows = new List<double[]>();
            internal Recording(SkeletonRdfField dbl, PackedRdfField flt) { d = dbl; f = flt; }
            public object NewScratch() { return d.NewScratch(); }
            public void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north, out double w,
                out double zetaAbs)
            {
                d.Eval(scratch, step, age, latRad, lonRad, level, out east, out north, out w, out zetaAbs);
                double fe, fn, fw, fz;
                f.Eval(null, step, age, latRad, lonRad, level, out fe, out fn, out fw, out fz);
                var o = (SkeletonSample)scratch;
                Rows.Add(new[]
                {
                    step, age, latRad, lonRad, fe - east, fn - north, fw - w, w, o.WFrontal[level], o.WBelts[level], o.WHighs[level], o.WTc[level],
                    o.WMcs[level], o.WEkman, o.WOrographic, east, north, fz - zetaAbs, zetaAbs
                });
            }
            public double WaterAt(double latRad, double lonRad) { return d.WaterAt(latRad, lonRad); }
            public double HEffAt(double latRad, double lonRad) { return d.HEffAt(latRad, lonRad); }
            public ClimateTable Climate { get { return d.Climate; } }
            public double SpeedFactor { get { return d.SpeedFactor; } }
            public ReDefinition.Atmospheres.BodyParameters.BodyWeather Weather { get { return d.Weather; } }
            public double SaturationQ(double latRad, double zE) { return d.SaturationQ(latRad, zE); }
        }

        private static string F(double v, string fmt = "0.000000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        // P19 R3: where float and double separate on the worst real trajectories (the parity test's arrivals): node by node (position, z, w
        // used, q_s, C) and stage by stage (the float field against the double field at the double trajectory's own stages, with the w parts)
        [TestMethod, TestCategory("Explore")]
        public void ParityDivergenceLocate()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody body = s.Body;
            RdfSchedule sch = RdfSchedule.GridL0(body.St);
            float[] bc = RdfPack.Body(body);
            var rng = new Random(91);
            int worstN = (int)Env("P19_WORST", 6);
            foreach (double keyUt in P19RdfTests.KeyUts(3, 11))
            {
                int mt, mh, mc, mm;
                bool of;
                float[] slots = P19RdfTests.PackKeyframe(s, sch, keyUt, out mt, out mh, out mc, out mm, out of);
                long key = WeatherLattice.Reference.PackIndexOf(keyUt);
                var dbl = new SkeletonRdfField(s, sch, keyUt, false);
                dbl.Prepare();
                var pf = new PackedRdfField(body, slots, bc, sch, key);
                var flt = new RdfTraceFloat(body, slots, bc, sch, key);
                int[] texels = Enumerable.Range(0, 600).Select(i => rng.Next(L0Cube.Count)).ToArray();
                var dd = new double[texels.Length * 3];
                var dh = new double[texels.Length * 3];
                System.Threading.Tasks.Parallel.For(0, texels.Length, i =>
                {
                    double lat, lon;
                    P19RdfTests.Arrival(texels[i], out lat, out lon);
                    for (int m = 0; m < 3; m++)
                    {
                        double a = RdfTrace.Trace(dbl, sch, body.Sv, body.St, body.RadiusM, lat, lon, m).Rh;
                        float ola, olo;
                        int ex;
                        dd[i * 3 + m] = Math.Abs(flt.Trace((float)lat, (float)lon, m, out ola, out olo, out ex) - a);
                        dh[i * 3 + m] = Math.Abs(RdfTrace.Trace(pf, sch, body.Sv, body.St, body.RadiusM, lat, lon, m).Rh - a);
                    }
                });
                Console.WriteLine("key UT " + keyUt + ": float trace max " + F(dd.Max()) + " (> 0.01: " + dd.Count(v => v > 0.01) + "), double trace over float field max "
                                  + F(dh.Max()) + " (> 0.01: " + dh.Count(v => v > 0.01) + ")");
                foreach (int k in Enumerable.Range(0, dd.Length).OrderByDescending(k => dd[k]).Take(worstN))
                {
                    int i = k / 3, m = k % 3;
                    double lat, lon;
                    P19RdfTests.Arrival(texels[i], out lat, out lon);
                    var ld = new List<double[]>();
                    var lf = new List<double[]>();
                    var lh = new List<double[]>();
                    RdfResult a = RdfTrace.Trace(dbl, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, RdfReference.StepGate, ld);
                    RdfResult hres = RdfTrace.Trace(pf, sch, body.Sv, body.St, body.RadiusM, lat, lon, m, null, RdfReference.StepTolTexel, RdfReference.StepGate, lh);
                    float ola, olo;
                    int ex;
                    float rf = flt.Trace((float)lat, (float)lon, m, out ola, out olo, out ex, lf);
                    Console.WriteLine(" ARRIVAL level " + m + " at " + F(lat * 180 / Math.PI, "0.000") + " / " + F(lon * 180 / Math.PI, "0.000") + ": RH double " + F(a.Rh, "0.0000")
                                      + ", float " + F(rf, "0.0000") + ", double-over-float-field " + F(hres.Rh, "0.0000") + "; nodes " + ld.Count + " / " + lf.Count + " / " + lh.Count);
                    // node comparison double vs double-over-float-field (same substeps unless a count flipped) and vs float
                    foreach (var pair in new[] { new KeyValuePair<string, List<double[]>>("dbl-over-float", lh), new KeyValuePair<string, List<double[]>>("float", lf) })
                    {
                        List<double[]> lo = pair.Value;
                        int n = Math.Min(ld.Count, lo.Count);
                        int first10 = -1, first100 = -1, firstZ = -1, firstNs = -1;
                        double maxDz = 0, maxDx = 0;
                        for (int q = 0; q < n; q++)
                        {
                            double dx = Sphere.Distance(RdfTrace.FromLatLonRad(ld[q][2], ld[q][3]), RdfTrace.FromLatLonRad(lo[q][2], lo[q][3]), body.RadiusM);
                            double dz = Math.Abs(ld[q][5] - lo[q][5]);
                            if (dx > 10 && first10 < 0) first10 = q;
                            if (dx > 100 && first100 < 0) first100 = q;
                            if (dz > 10 && firstZ < 0) firstZ = q;
                            if (ld[q][11] != lo[q][11] && firstNs < 0) firstNs = q;
                            maxDx = Math.Max(maxDx, dx);
                            maxDz = Math.Max(maxDz, dz);
                        }
                        Console.WriteLine("   " + pair.Key + ": first node > 10 m " + first10 + ", > 100 m " + first100 + ", first dz > 10 m " + firstZ + ", first ns flip "
                                          + firstNs + "; max dx " + F(maxDx, "0.0") + " m, max dz " + F(maxDz, "0.0") + " m");
                        // the binding node of C (the last node where C dropped) on each side
                        int bd = Binding(ld), bo = Binding(lo);
                        Console.WriteLine("   binding node (C last set) double " + bd + " other " + bo + "; C " + F(ld[ld.Count - 1][8], "0.000000e0") + " / " + F(lo[lo.Count - 1][8], "0.000000e0")
                                          + ", A " + F(ld[ld.Count - 1][9], "0.0000") + " / " + F(lo[lo.Count - 1][9], "0.0000"));
                        // the rows around the first divergence
                        int c0 = Math.Max(0, (firstZ >= 0 ? firstZ : (first10 >= 0 ? first10 : 0)) - 2);
                        for (int q = c0; q < Math.Min(n, c0 + 5); q++)
                            Console.WriteLine("     node " + q + " step " + ld[q][0] + " age " + F(ld[q][1], "0") + " ns " + ld[q][11] + "/" + lo[q][11] + ": z " + F(ld[q][5], "0.0") + " / "
                                              + F(lo[q][5], "0.0") + ", w " + F(ld[q][6], "0.000000") + " / " + F(lo[q][6], "0.000000") + ", dx "
                                              + F(Sphere.Distance(RdfTrace.FromLatLonRad(ld[q][2], ld[q][3]), RdfTrace.FromLatLonRad(lo[q][2], lo[q][3]), body.RadiusM), "0.00") + " m");
                    }
                    // stage comparison along the double trajectory
                    var rec = new Recording(dbl, pf);
                    RdfTrace.Trace(rec, sch, body.Sv, body.St, body.RadiusM, lat, lon, m);
                    Console.WriteLine("   stages: " + rec.Rows.Count + "; |dw| sum " + F(rec.Rows.Sum(r => Math.Abs(r[6])), "0.00000") + ", |dwind| max "
                                      + F(rec.Rows.Max(r => Math.Sqrt(r[4] * r[4] + r[5] * r[5])), "0.00000"));
                    foreach (double[] r in rec.Rows.OrderByDescending(r => Math.Abs(r[6])).Take(4))
                        Console.WriteLine("     dw " + F(r[6], "0.0000000") + " at step " + r[0] + " age " + F(r[1], "0") + " (" + F(r[2] * 180 / Math.PI, "0.000") + " / "
                                          + F(r[3] * 180 / Math.PI, "0.000") + "): w " + F(r[7], "0.00000") + " = front " + F(r[8], "0.00000") + " belts " + F(r[9], "0.00000")
                                          + " highs " + F(r[10], "0.00000") + " tc " + F(r[11], "0.00000") + " mcs " + F(r[12], "0.00000") + " ekman " + F(r[13], "0.00000")
                                          + " oro " + F(r[14], "0.00000") + "; dwind " + F(Math.Sqrt(r[4] * r[4] + r[5] * r[5]), "0.000000") + ", zeta " + F(r[18], "0.0000e0")
                                          + " dzeta " + F(r[17], "0.0000e0"));
                    foreach (double[] r in rec.Rows.OrderByDescending(r => r[4] * r[4] + r[5] * r[5]).Take(3))
                        Console.WriteLine("     dwind " + F(Math.Sqrt(r[4] * r[4] + r[5] * r[5]), "0.000000") + " at step " + r[0] + " age " + F(r[1], "0") + " ("
                                          + F(r[2] * 180 / Math.PI, "0.000") + " / " + F(r[3] * 180 / Math.PI, "0.000") + "): wind " + F(r[15], "0.000") + " / " + F(r[16], "0.000")
                                          + ", w parts front " + F(r[8], "0.00000") + " tc " + F(r[11], "0.00000"));
                }
            }
        }

        // P19 R3: the float field against the double field at random stages: on a lattice stage (no shift) and between (shifted, interpolated)
        [TestMethod, TestCategory("Explore")]
        public void FieldParityOnAndOffTheLattice()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody body = s.Body;
            RdfSchedule sch = RdfSchedule.GridL0(body.St);
            float[] bc = RdfPack.Body(body);
            double keyUt = P19RdfTests.KeyUts(3, 11)[0];
            int mt, mh, mc, mm;
            bool of;
            float[] slots = P19RdfTests.PackKeyframe(s, sch, keyUt, out mt, out mh, out mc, out mm, out of);
            var dbl = new SkeletonRdfField(s, sch, keyUt, false);
            dbl.Prepare();
            var pf = new PackedRdfField(body, slots, bc, sch, WeatherLattice.Reference.PackIndexOf(keyUt));
            var rng = new Random(3);
            object sc = dbl.NewScratch();
            foreach (double frac in new[] { 0.0, 0.5, 0.25, 0.1, 0.75 })
            {
                double maxW = 0, maxV = 0, sumV = 0;
                int n = 0;
                for (int i = 0; i < 4000; i++)
                {
                    int j = rng.Next(sch.Steps);
                    double age = sch.Age[j] + frac * sch.Dt[j];
                    double lat = Math.Asin(2 * rng.NextDouble() - 1), lon = Math.PI * (2 * rng.NextDouble() - 1);
                    int m = rng.Next(3);
                    double e, nn, w, z, fe, fn, fw, fz;
                    dbl.Eval(sc, j, age, lat, lon, m, out e, out nn, out w, out z);
                    pf.Eval(null, j, age, lat, lon, m, out fe, out fn, out fw, out fz);
                    double dv = Math.Sqrt((fe - e) * (fe - e) + (fn - nn) * (fn - nn));
                    maxV = Math.Max(maxV, dv);
                    sumV += dv;
                    maxW = Math.Max(maxW, Math.Abs(fw - w));
                    n++;
                }
                Console.WriteLine("stage at " + F(frac, "0.00") + " of the step: wind max " + F(maxV) + " mean " + F(sumV / n, "0.0000000") + ", w max " + F(maxW, "0.0000000"));
            }
            // the keyframe's slots against a fresh pack of the double field's own snapshot per step start
            {
                long key = WeatherLattice.Reference.PackIndexOf(keyUt);
                var fresh = new float[RdfPackLayout.SlotFloats];
                var o2 = new SkeletonSample();
                foreach (int j in new[] { 0, 5, 20, 40, 60, sch.Steps - 1 })
                {
                    SkeletonSnapshot sn = dbl.SnapshotAt(keyUt - sch.Age[j]);
                    RdfPack.PackSnapshot(body, sn, fresh, 0);
                    int slotIx = RdfPackLayout.SlotOf(key - sch.StartOffset[j]);
                    int diff = 0, first = -1;
                    for (int q = 0; q < RdfPackLayout.SlotFloats; q++)
                        if (fresh[q] != slots[slotIx * RdfPackLayout.SlotFloats + q])
                        {
                            diff++;
                            if (first < 0) first = q;
                        }
                    double maxV = 0;
                    for (int i = 0; i < 500; i++)
                    {
                        double lat = Math.Asin(2 * rng.NextDouble() - 1), lon = Math.PI * (2 * rng.NextDouble() - 1);
                        s.Sample(sn, lat, lon, o2);
                        double e, nn, w;
                        SkeletonRdfField.LevelValues(o2, 1, out e, out nn, out w);
                        float fe, fn, fw, fz;
                        PackedSkeleton.Eval(slots, slotIx * RdfPackLayout.SlotFloats, bc, body.Ref, (float)lat, (float)lon, 1, 0f, (la, lo) => (float)body.WaterAt(la, lo),
                            (la, lo) => (float)body.HEffAt(la, lo), out fe, out fn, out fw, out fz);
                        maxV = Math.Max(maxV, Math.Sqrt((fe - e) * (fe - e) + (fn - nn) * (fn - nn)));
                    }
                    Console.WriteLine("step " + j + " age " + sch.Age[j] + " offset " + sch.StartOffset[j] + " slot " + slotIx + " snapshot UT " + sn.Ut + " (key " + key * 150.0
                                      + "): floats differing " + diff + " first " + first + "; wind max " + F(maxV));
                }
            }
            // purity: the same UT built twice with other UTs between (the slots were packed from one build, the double field from another)
            {
                double ut0 = keyUt - 30000.0;
                SkeletonSnapshot a1 = s.At(ut0);
                s.At(ut0 - 200000.0);
                s.At(ut0 + 400000.0);
                SkeletonSnapshot a2 = s.At(ut0);
                SkeletonSnapshot a3 = new Skeleton(body).At(ut0);
                double maxT = 0, maxS = 0, maxT3 = 0;
                for (int i = 0; i < Math.Min(a1.Templates.Length, a2.Templates.Length); i++)
                {
                    maxT = Math.Max(maxT, Sphere.Distance(RdfTrace.FromLatLonRad(a1.Templates[i].LatT, a1.Templates[i].LonT), RdfTrace.FromLatLonRad(a2.Templates[i].LatT, a2.Templates[i].LonT), body.RadiusM));
                    if (i < a3.Templates.Length)
                        maxT3 = Math.Max(maxT3, Sphere.Distance(RdfTrace.FromLatLonRad(a1.Templates[i].LatT, a1.Templates[i].LonT), RdfTrace.FromLatLonRad(a3.Templates[i].LatT, a3.Templates[i].LonT), body.RadiusM));
                }
                for (int i = 0; i < Math.Min(a1.Systems.Count, a2.Systems.Count); i++)
                    maxS = Math.Max(maxS, Sphere.Distance(RdfTrace.FromLatLonRad(a1.Systems[i].LatRad, a1.Systems[i].LonRad), RdfTrace.FromLatLonRad(a2.Systems[i].LatRad, a2.Systems[i].LonRad), body.RadiusM));
                Console.WriteLine("purity: templates " + a1.Templates.Length + "/" + a2.Templates.Length + "/" + a3.Templates.Length + ", systems " + a1.Systems.Count + "/" + a2.Systems.Count
                                  + "; template T moved max " + F(maxT, "0.000") + " m (fresh skeleton " + F(maxT3, "0.000") + " m), systems max " + F(maxS, "0.000") + " m; WComp "
                                  + string.Join(",", a1.WComp.Select(v => F(v, "0.0000000"))) + " vs " + string.Join(",", a2.WComp.Select(v => F(v, "0.0000000"))) + " vs "
                                  + string.Join(",", a3.WComp.Select(v => F(v, "0.0000000"))));
            }
            // a single snapshot shifted by d: the double ShiftTracked copy against the float slot moved by d
            SkeletonSnapshot snap = s.At(keyUt);
            var slot = new float[RdfPackLayout.SlotFloats];
            RdfPack.PackSnapshot(body, snap, slot, 0);
            var o = new SkeletonSample();
            foreach (double d in new[] { 0.0, 1.0, 150.0, -450.0, 1050.0 })
            {
                SkeletonSnapshot sh = d == 0.0 ? snap : dbl.ShiftTracked(snap, d);
                double maxW = 0, maxV = 0, sumV = 0;
                int n = 0;
                for (int i = 0; i < 3000; i++)
                {
                    double lat = Math.Asin(2 * rng.NextDouble() - 1), lon = Math.PI * (2 * rng.NextDouble() - 1);
                    s.Sample(sh, lat, lon, o);
                    for (int m = 0; m < 3; m++)
                    {
                        double e, nn, w;
                        SkeletonRdfField.LevelValues(o, m, out e, out nn, out w);
                        float fe, fn, fw, fz;
                        PackedSkeleton.Eval(slot, 0, bc, body.Ref, (float)lat, (float)lon, m, (float)d, (la, lo) => (float)body.WaterAt(la, lo), (la, lo) => (float)body.HEffAt(la, lo),
                            out fe, out fn, out fw, out fz);
                        double dv = Math.Sqrt((fe - e) * (fe - e) + (fn - nn) * (fn - nn));
                        maxV = Math.Max(maxV, dv);
                        sumV += dv;
                        maxW = Math.Max(maxW, Math.Abs(fw - w));
                        n++;
                    }
                }
                Console.WriteLine("snapshot shifted by " + d + " s: wind max " + F(maxV) + " mean " + F(sumV / n, "0.0000000") + ", w max " + F(maxW, "0.0000000"));
            }
        }

        private static int Binding(List<double[]> l)
        {
            int b = -1;
            for (int q = 1; q < l.Count; q++)
                if (l[q][8] < l[q - 1][8]) b = q;
            return b;
        }

        [TestMethod, TestCategory("Explore")]
        public void TraceOneArrivalUnderFourSchedules()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster r = P11TerrainRasterTests.HomeRaster();
            r.Derive(sheet);
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, r, true, Modularity.StockBodies.Weather("Kerbin"));
            var sk = new Skeleton(body);
            double lat = Env("P19_LAT", 29.09) * Math.PI / 180.0, lon = Env("P19_LON", -16.00) * Math.PI / 180.0, ut = Math.Floor(Env("P19_UT", 13868400) / WeatherLattice.Reference.PackSeconds) * WeatherLattice.Reference.PackSeconds;
            int m = (int)Env("P19_LEVEL", 0);
            RdfSchedule s1 = RdfSchedule.GridL0(body.St), s2 = s1.Halved(), s4 = s2.Halved();
            var runs = new[]
            {
                new KeyValuePair<string, IRdfField>("lattice", new SkeletonRdfField(sk, s1, ut, false)),
                new KeyValuePair<string, IRdfField>("exact", new SkeletonRdfField(sk, s1, ut, true)),
                new KeyValuePair<string, IRdfField>("half", new SkeletonRdfField(sk, s2, ut, true)),
                new KeyValuePair<string, IRdfField>("quarter", new SkeletonRdfField(sk, s4, ut, true)),
            };
            var sch = new[] { s1, s1, s2, s4 };
            var paths = new List<Vec3d>[4];
            for (int i = 0; i < 4; i++)
            {
                paths[i] = new List<Vec3d>();
                RdfResult res = RdfTrace.Trace(runs[i].Value, sch[i], body.Sv, body.St, body.RadiusM, lat, lon, m, paths[i]);
                Console.WriteLine(runs[i].Key + ": RH " + res.Rh.ToString("0.0000", CultureInfo.InvariantCulture) + ", extra substeps " + res.ExtraSubsteps);
            }
            // nodes of the production schedule: every node of s1 = every 2nd of s2 = every 4th of s4
            var snap = sk.At(ut);
            for (int j = 0; j < s1.Steps; j++)
            {
                Vec3d a = paths[0][j], b = paths[1][j], c = paths[2][2 * j + 1], d = paths[3][4 * j + 3];
                double la, lo;
                Sphere.ToLatLon(d, out la, out lo);
                // the nearest TC at the node's UT
                double best = double.MaxValue;
                SkeletonSnapshot sn = sk.At(ut - s1.Age[j] - s1.Dt[j]);
                foreach (SkeletonSystem y in sn.Systems)
                    if (y.Kind == SystemKind.TropicalCyclone)
                        best = Math.Min(best, Sphere.Distance(d, RdfTrace.FromLatLonRad(y.Tc.LatC, y.Tc.LonC), body.RadiusM) / y.Tc.RmwM);
                Console.WriteLine("node " + (j + 1) + " age " + (s1.Age[j] + s1.Dt[j]) + " dt " + s1.Dt[j] + ": quarter at " + la.ToString("0.000", CultureInfo.InvariantCulture)
                                  + " / " + lo.ToString("0.000", CultureInfo.InvariantCulture) + "; lattice-exact "
                                  + Sphere.Distance(a, b, body.RadiusM).ToString("0", CultureInfo.InvariantCulture) + " m, exact-half "
                                  + Sphere.Distance(b, c, body.RadiusM).ToString("0", CultureInfo.InvariantCulture) + " m, half-quarter "
                                  + Sphere.Distance(c, d, body.RadiusM).ToString("0", CultureInfo.InvariantCulture) + " m; nearest TC "
                                  + (best < 1e9 ? best.ToString("0.0", CultureInfo.InvariantCulture) + " RMW" : "none"));
            }
        }
    }
}
