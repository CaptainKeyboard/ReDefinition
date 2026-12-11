using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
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
        }

        // the parity prediction split: float wind + double w, double wind + float w; and the double field against itself with the arrival moved
        // by 1 m (the problem's own conditioning)
        [TestMethod, TestCategory("Explore")]
        public void ParityPredictionSplit()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster r = P11TerrainRasterTests.HomeRaster();
            r.Derive(sheet);
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, r);
            var sk = new Skeleton(body);
            RdfSchedule sch = RdfSchedule.GridL0(body.St);
            double keyUt = 12445600;
            double gate = Env("P19_GATE", RdfReference.StepGate);
            float[] slots = new float[RdfPackLayout.SlotCount * RdfPackLayout.SlotFloats];
            long key = RdfKeyframePlan.LatticeOf(keyUt);
            foreach (int off in sch.Offsets()) RdfPack.PackSnapshot(body, sk.At((key - off) * RdfReference.LatticeSeconds), slots, RdfPackLayout.SlotOf(key - off) * RdfPackLayout.SlotFloats);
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
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL);
            var sk = new Skeleton(body);
            RdfSchedule s1 = RdfSchedule.GridL0(body.St);
            double t0 = 13868200, d = 450.0;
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

        [TestMethod, TestCategory("Explore")]
        public void TraceOneArrivalUnderFourSchedules()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster r = P11TerrainRasterTests.HomeRaster();
            r.Derive(sheet);
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, r);
            var sk = new Skeleton(body);
            double lat = Env("P19_LAT", 29.09) * Math.PI / 180.0, lon = Env("P19_LON", -16.00) * Math.PI / 180.0, ut = Env("P19_UT", 13868200);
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
