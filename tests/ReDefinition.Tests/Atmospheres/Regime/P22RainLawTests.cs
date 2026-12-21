using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using P17I1LayoutTests = ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests;
using R = ReDefinition.Atmospheres.Regime.RegimeReference;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P22 ROUND 2 THE RAIN LAWS (D-P22-R2-1 / D-P22-R2-2; design .local/work/s0/p22-round2/DESIGN.md rev 3, checks DESIGN-CHECK.md F1-F9
    // and DESIGN-CHECK-REV3.md R1-R8): the Ns law (R21 kept, the ascent closed once on Earth's tropical column), the Cu law (Snodgrass et al.
    // 2009 over water), the organised Cb rate (Schumacher and Houze 2003), the steered deep cells (footprint, tile index, overflow row,
    // determinism, R0 = W) and option A'.
    [TestClass]
    public class P22RainLawTests
    {
        private static string F(double v, string f) { return v.ToString(f, CultureInfo.InvariantCulture); }

        // ================================================================ the Ns law

        // Earth's tropical ocean column (NCEP/NCAR R1 MAM+SON 2013-2022, 20S-20N; tools/p22_ns_closure.py; P22/ns_closure_derivation.md) as
        // the generator's column: T and ln p linear in height between the eight pressure levels (extended linearly beyond the ends)
        internal static BodyWeather EarthTropicalColumn()
        {
            string path = Path.Combine(P17I1LayoutTests.RepoRoot(), "tests", "ReDefinition.Tests", "Atmospheres", "Regime", "P22", "earth_tropical_column.txt");
            var rows = File.ReadAllLines(path).Where(l => l.Length > 0 && l[0] != '#')
                .Select(l => l.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()).ToArray();
            double[] p = rows.Select(r => r[0]).ToArray(), z = rows.Select(r => r[1]).ToArray(), t = rows.Select(r => r[2]).ToArray();
            Func<double[], double, double> lin = (ys, zz) =>
            {
                int k = 0;
                while (k < z.Length - 2 && zz > z[k + 1]) k++;
                return ys[k] + (ys[k + 1] - ys[k]) * (zz - z[k]) / (z[k + 1] - z[k]);
            };
            double[] lnp = p.Select(v => Math.Log(v)).ToArray();
            return BodyWeather.FromColumn(GeneratorColumn.FromFunctions((la, zz) => lin(t, zz), (la, zz) => Math.Exp(lin(lnp, zz)), 9500.0));
        }

        // THE ONE CLOSURE (D-P22-R2-2): with NsAscentK the generator's own Ns law gives Schumacher and Houze 2003's stratiform conditional
        // rate 1.8 mm/h on Earth's tropical column (Ns from NsBaseE above the sea to NsTopE); NsAscentK is the K of that closure to 0.1 %
        [TestMethod]
        public void TheNsAscentConstantIsClosedOnEarthsTropicalColumn()
        {
            BodyWeather earth = EarthTropicalColumn();
            double baseE = R.NsBaseE, topE = Math.Max(R.NsTopE, baseE + 2000.0);
            double rate = RegimeDiagnosis.NsRainMmH(earth, 0.0, baseE, topE, 0.0, 0.0);
            double k = R.NsAscentK * R.StratRainMmH / rate;
            Console.WriteLine("Earth tropical column: r_Ns " + F(rate, "0.0000") + " mm/h with K " + R.NsAscentK + "; the closure's K = " + F(k, "0.00000")
                              + " m/s (T base " + F(earth.Column.TemperatureK(0.0, baseE), "0.00") + " K, top " + F(earth.Column.TemperatureK(0.0, topE), "0.00") + " K)");
            Assert.AreEqual(R.StratRainMmH, rate, 1e-3 * R.StratRainMmH, "the closure");
        }

        // the law on the body's column: rho x dq_s from its own temperatures; it falls as the column cools (the Kerbin plausibility row's
        // ingredient: colder bands rain less per Ns share, D-P22-R2-2 / R4), and it does not depend on w (the bridged input)
        [TestMethod]
        public void TheNsRateFollowsTheBodysColumnMoisture()
        {
            Skel sk = P19RdfTests.Kerbin();
            BodyWeather kw = sk.Body.RequiredWeather;
            double prev = double.MaxValue;
            foreach (double latDeg in new[] { 0.0, 15.0, 30.0, 45.0, 55.0, 65.0 })
            {
                double lat = latDeg * Math.PI / 180.0;
                double r = RegimeDiagnosis.NsRainMmH(kw, lat, R.NsBaseE, R.NsTopE, 0.0, 0.0);
                Console.WriteLine("Kerbin " + latDeg + " deg: T(900 m) " + F(kw.Column.TemperatureK(lat, R.NsBaseE) - 273.15, "0.0") + " C, r_Ns " + F(r, "0.000") + " mm/h");
                Assert.IsTrue(r > 0.0 && r < prev, "falls toward colder columns");
                prev = r;
            }
            // a warm anomaly raises it, a cold one lowers it
            double r0 = RegimeDiagnosis.NsRainMmH(kw, 0.8, R.NsBaseE, R.NsTopE, 0.0, 0.0);
            Assert.IsTrue(RegimeDiagnosis.NsRainMmH(kw, 0.8, R.NsBaseE, R.NsTopE, 5.0, 0.0) > r0);
            Assert.IsTrue(RegimeDiagnosis.NsRainMmH(kw, 0.8, R.NsBaseE, R.NsTopE, -5.0, 0.0) < r0);
        }

        // ================================================================ the Cu law and the organised Cb rate

        // Snodgrass, Di Girolamo and Rauber 2009: 2.37 mm/day of trade-cumulus rain = 63 W/m2, 31-39 % of the surface LHF. A pure Cu layer
        // over the sea with LHF 180 W/m2 rains 0.35 x E: 2.2 mm/day; the share is the cumuliform share of the low cloud; land 0 [CLAUDE]
        [TestMethod]
        public void TheCuRainIsTheTradeWindShareOfTheEvaporationOverWaterOnly()
        {
            const double lv = 2.501e6, lhf = 180.0;
            double e = lhf / lv * 3600.0;
            Assert.AreEqual(0.35 * e, RegimeDiagnosis.CuRainMmH(1.0, lhf, lv, 0.3f, 0f, 0f), 1e-12);
            Console.WriteLine("RICO-like pure Cu layer, LHF 180 W/m2: " + F(24.0 * RegimeDiagnosis.CuRainMmH(1.0, lhf, lv, 0.3f, 0f, 0f), "0.00") + " mm/day (source 2.37)");
            Assert.AreEqual(0.0, RegimeDiagnosis.CuRainMmH(0.0, lhf, lv, 0.3f, 0f, 0f), "land: no source, no term");
            Assert.AreEqual(0.5 * 0.35 * e, RegimeDiagnosis.CuRainMmH(0.5, lhf, lv, 0.3f, 0f, 0f), 1e-12, "linear in the water share");
            Assert.AreEqual(0.35 * e * 0.2 / 0.5, RegimeDiagnosis.CuRainMmH(1.0, lhf, lv, 0.2f, 0.2f, 0.1f), 1e-7, "the cumuliform share");
            Assert.AreEqual(0.0, RegimeDiagnosis.CuRainMmH(1.0, lhf, lv, 0f, 0f, 0f), "no low cloud, no rain");
            Assert.AreEqual(10.2, RegimeDiagnosis.ConvRainMmH(0.0), 1e-12);
            Assert.AreEqual(5.8, RegimeDiagnosis.ConvRainMmH(1.0), 1e-12);
        }

        // ON THE GENERATOR (Kerbin, one key UT, 600 texels): the texel's rate is the sum of the laws (Ns share x r_Ns, organised Cb x the
        // SH03 rate, Cu, drizzle; no cells here), free Cb adds nothing, the Ns in-cloud rate is the column law at the texel; the raining area
        // takes the organised Cb share only
        [TestMethod]
        public void TheTexelRateIsTheSumOfTheLaws()
        {
            Skel sk = P19RdfTests.Kerbin();
            SkeletonBody b = sk.Body;
            SkeletonSnapshot snap = sk.At(P19RdfTests.KeyUts(1, 4242)[0]);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            var rng = new Random(4243);
            var sc = new SkeletonSample();
            int ns = 0, freeOnly = 0, cu = 0;
            for (int i = 0; i < 600; i++)
            {
                double lat, lon;
                P19RdfTests.Arrival(rng.Next(L0Cube.Count), out lat, out lon);
                var rec = new I1Record();
                var rain = new RainParts();
                RegimeTexel.Diagnose(sk, snap, lat, lon, 0.55 + 0.4 * rng.NextDouble(), 0.4 + 0.55 * rng.NextDouble(), 0.3 + 0.6 * rng.NextDouble(), sc, rec, lv, rain);
                double[] r = rain.InCloudRate;
                double sum = r[RegimeDiagnosis.Ns] * rec.Amount[RegimeDiagnosis.Ns] + r[RegimeDiagnosis.Cb] * rain.CbShare + r[RegimeDiagnosis.Cu] * rec.Amount[RegimeDiagnosis.Cu]
                             + r[RegimeDiagnosis.Sc] * rec.Amount[RegimeDiagnosis.Sc] + r[RegimeDiagnosis.St] * rec.Amount[RegimeDiagnosis.St];
                Assert.AreEqual(sum, rec["precip_rate"], 1e-6 * Math.Max(1.0, sum), "the sum of the laws");
                Assert.IsTrue(rain.CbShare <= rec.Amount[RegimeDiagnosis.Cb] + 1e-6, "the raining Cb is a part of the Cb amount");
                if (rec.Amount[RegimeDiagnosis.Cb] > 0f && rain.CbShare == 0.0)
                {
                    freeOnly++;
                    Assert.AreEqual(0.0, r[RegimeDiagnosis.Cb], "free Cb does not rain");
                }
                if (rain.CbShare > 0.0) Assert.AreEqual(RegimeDiagnosis.ConvRainMmH(b.WaterAt(lat, lon)), r[RegimeDiagnosis.Cb], 1e-9);
                if (rec.Amount[RegimeDiagnosis.Cu] > 0f) cu++;
                if (rec.Amount[RegimeDiagnosis.Ns] > 0f)
                {
                    ns++;
                    double hE = Math.Max(0.0, b.HEffAt(lat, lon) * b.Sv), baseE = hE + R.NsBaseE;
                    // the column's anomaly term: air-mass anomaly + the east-basin dSST (GEN-1 item 3, RegimeDiagnosis.Diagnose)
                    double want = RegimeDiagnosis.NsRainMmH(b.RequiredWeather, lat, baseE, Math.Max(R.NsTopE, baseE + 2000.0), sc.TAnomK + b.DsstAt(lat, lon),
                        Math.Max(0.0, Math.Min(1.0, sc.WarmFront)));
                    Assert.AreEqual(want, r[RegimeDiagnosis.Ns], 1e-9 * Math.Max(1.0, want), "the Ns column law");
                }
            }
            Console.WriteLine(ns + " texels with Ns, " + cu + " with Cu, " + freeOnly + " with free Cb only");
            Assert.IsTrue(ns > 0 && cu > 0, "the sample reaches Ns and Cu");
        }

        // ================================================================ the steered cells

        private static WeatherCellList ListAt(Skel sk, double ut)
        {
            var list = new WeatherCellList(sk);
            list.At(ut, sk.At(ut));
            return list;
        }

        // THE FOOTPRINT CONSERVES A CELL'S AREA (DESIGN.md section 4 step 6 "footprint area conservation <= 2 %"): over the L0 texels of
        // Kerbin, sum of the share x the texel's own area = pi r^2, the mean over 300 random cell places (each place is one sample of the
        // grid offset; the convolution identity holds on average), for the core and the raining disc
        [TestMethod]
        public void TheFootprintConservesTheCellArea()
        {
            Skel sk = P19RdfTests.Kerbin();
            double rBody = sk.Body.RadiusM;
            var list = new WeatherCellList(sk);
            double core = list.CoreRadiusBodyM, rain = list.RainRadiusBodyM;
            int n = L0Cube.N, count = L0Cube.Count;
            var dir = new double[3 * count];
            for (int t = 0; t < count; t++)
            {
                double la, lo, x, y, z;
                L0Cube.LatLon(t, out la, out lo);
                CellSteering.Direction(la * Math.PI / 180.0, lo * Math.PI / 180.0, out x, out y, out z);
                dir[3 * t] = x;
                dir[3 * t + 1] = y;
                dir[3 * t + 2] = z;
            }
            double aMax = CellSteering.TexelRadiusM(rBody, n);
            var rng = new Random(2202);
            const int places = 300;
            var ratio = new double[2, places];
            Parallel.For(0, places, j =>
            {
                double lat, lon;
                lock (rng)
                {
                    lat = Math.Asin(2.0 * rng.NextDouble() - 1.0);
                    lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                }
                double cx, cy, cz;
                CellSteering.Direction(lat, lon, out cx, out cy, out cz);
                double sCore = 0.0, sRain = 0.0;
                for (int t = 0; t < count; t++)
                {
                    double dx = dir[3 * t] - cx, dy = dir[3 * t + 1] - cy, dz = dir[3 * t + 2] - cz;
                    double d = rBody * Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (d > rain + 2.0 * aMax) continue;
                    double a = CellSteering.TexelRadiusAt(aMax, dir[3 * t], dir[3 * t + 1], dir[3 * t + 2]);
                    double area = Math.PI * a * a;
                    sCore += CellSteering.LensShare(core, a, d) * area;
                    sRain += CellSteering.LensShare(rain, a, d) * area;
                }
                ratio[0, j] = sCore / (Math.PI * core * core);
                ratio[1, j] = sRain / (Math.PI * rain * rain);
            });
            for (int k = 0; k < 2; k++)
            {
                double[] v = Enumerable.Range(0, places).Select(j => ratio[k, j]).ToArray();
                Console.WriteLine((k == 0 ? "core" : "raining disc") + " radius " + F(k == 0 ? core : rain, "0") + " m (texel radius <= " + F(aMax, "0")
                                  + " m): summed share x texel area / pi r^2 mean " + F(v.Average(), "0.0000") + ", range " + F(v.Min(), "0.000") + "-" + F(v.Max(), "0.000"));
                Assert.AreEqual(1.0, v.Average(), 0.02, "area conserved within 2 %");
            }
        }

        // THE TILE INDEX IS COMPLETE: for every L0 texel of Kerbin the GPU's order (the items of the texel's tile) gives the same bits as the
        // brute force over every packed cell (C# twin), on the real alive list at a key UT
        [TestMethod]
        public void TheTileGatherEqualsTheBruteForceOnEveryTexel()
        {
            Skel sk = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 2203)[0];
            WeatherCellList list = ListAt(sk, ut);
            var p = new CellSteeringPack();
            p.Build(list, sk.Body, L0Cube.N, ut);
            Assert.IsTrue(p.Count > 100 && p.Fits);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int r = 0; r < 5; r++) p.BuildIndex();
            Console.WriteLine("tile index of " + p.Count + " cells: " + F(sw.Elapsed.TotalMilliseconds / 5.0, "0.00") + " ms");
            int touched = 0, bad = 0;
            Parallel.For(0, L0Cube.Count, () => 0, (t, st, local) =>
            {
                double la, lo;
                L0Cube.LatLon(t, out la, out lo);
                la *= Math.PI / 180.0;
                lo *= Math.PI / 180.0;
                CellSteer a = CellSteering.Gather(p, la, lo), b = CellSteering.GatherTile(p, t, L0Cube.N, la, lo);
                if (a.Core != b.Core || a.ConvMmH != b.ConvMmH || a.StratMmH != b.StratMmH || a.RainArea != b.RainArea || a.TopM != b.TopM)
                    System.Threading.Interlocked.Increment(ref bad);
                return local + (a.ConvMmH + a.StratMmH > 0.0 ? 1 : 0);
            }, local => System.Threading.Interlocked.Add(ref touched, local));
            Console.WriteLine(p.Count + " deep cells, " + p.Items + " tile items (" + F(p.Items / (double)p.Count, "0.00") + " per cell), " + touched
                              + " texels steered, " + bad + " differing");
            Assert.AreEqual(0, bad);
            Assert.IsTrue(touched > p.Count, "the cells reach texels");
        }

        // THE OVERFLOW ROW: a list beyond WeatherCellList.Capacity never makes a pack that fits (GeneratorI1Host refuses the keyframe,
        // KeyCellOverflows); within the capacity it fits; the real list's overflow is carried
        [TestMethod]
        public void AListBeyondTheCapacityIsRefused()
        {
            var cells = new WeatherCell[WeatherCellList.Capacity];
            var rng = new Random(2204);
            for (int i = 0; i < cells.Length; i++)
                cells[i] = new WeatherCell
                {
                    Kind = WeatherCellKind.DeepCell, LatRad = Math.Asin(2.0 * rng.NextDouble() - 1.0), LonRad = Math.PI * (2.0 * rng.NextDouble() - 1.0),
                    Stage = rng.NextDouble(), RadiusM = 2100.0, CoreRadiusM = 1090.0, RainMmH = 8.0, TopM = 3000.0,
                };
            var p = new CellSteeringPack();
            p.Build(cells, cells.Length, 0, 600000.0, L0Cube.N, 0.0);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int r = 0; r < 5; r++) p.BuildIndex();
            Console.WriteLine("tile index of " + p.Count + " cells: " + F(sw.Elapsed.TotalMilliseconds / 5.0, "0.00") + " ms, " + p.Items + " items");
            Assert.IsTrue(p.Fits, "a full list fits");
            Assert.AreEqual(cells.Length, p.Count);
            p.Build(cells, cells.Length, 5, 600000.0, L0Cube.N, 0.0);
            Assert.IsFalse(p.Fits, "entries beyond the capacity: refused");
            Assert.AreEqual(5, p.ListOverflow);
            Skel sk = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 2205)[0];
            WeatherCellList list = ListAt(sk, ut);
            var q = new CellSteeringPack();
            q.Build(list, sk.Body, L0Cube.N, ut);
            Assert.AreEqual(list.Overflow, q.ListOverflow);
            Console.WriteLine("Kerbin list at " + F(ut, "0") + ": " + list.Count + " entries, overflow " + list.Overflow + ", pack fits " + q.Fits);
        }

        // the regime pass's sequence asks for the keyframe's cells anew with every keyframe (GeneratorI1Host uploads them before the pack;
        // a refused list keeps CellsUploaded false, so the keyframe is never completed)
        [TestMethod]
        public void EveryKeyframeUploadsItsOwnCells()
        {
            var q = new RegimeSliceSequence(L0Cube.Count, 4);
            q.Begin(600.0, 0);
            Assert.IsFalse(q.CellsUploaded);
            q.CellsSent();
            q.PackSent();
            Assert.IsTrue(q.CellsUploaded);
            q.Begin(600.0, 0);
            Assert.IsTrue(q.CellsUploaded, "the same keyframe keeps its upload");
            q.Begin(1200.0, 1);
            Assert.IsFalse(q.CellsUploaded, "a new keyframe needs its own list");
            q.CellsSent();
            q.Reset();
            Assert.IsFalse(q.CellsUploaded);
        }

        // DETERMINISM AND R0 = W: the pack of the warp tier's builder (per-frame UTs off the lattice first, then ut) equals bit for bit the
        // pack of a fresh list at ut, and a second build gives the same bits (the list is a pure function of (body, seed, UT); the gather's
        // order is fixed)
        [TestMethod]
        public void ThePackIsDeterministicAndTheSameInEveryRateClass()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 2206)[0];
            var w = new WarpTierBuilder(new Skel(s0.Body), L0Cube.N);
            var f = new WarpTierFrame();
            w.Build(ut - 7777.0, f);
            w.Build(ut, f);
            var skF = new Skel(s0.Body);
            var fresh = new CellSteeringPack();
            fresh.Build(ListAt(skF, ut), skF.Body, L0Cube.N, ut);
            var again = new CellSteeringPack();
            again.Build(ListAt(new Skel(s0.Body), ut), s0.Body, L0Cube.N, ut);
            foreach (CellSteeringPack x in new[] { f.CellPack, again })
            {
                Assert.AreEqual(fresh.Count, x.Count);
                Assert.AreEqual(fresh.Items, x.Items);
                for (int i = 0; i < CellSteeringPack.CellFloats * fresh.Count; i++) Assert.AreEqual(BitConverter.ToInt32(BitConverter.GetBytes(fresh.Cells[i]), 0), BitConverter.ToInt32(BitConverter.GetBytes(x.Cells[i]), 0));
                for (int i = 0; i < CellSteeringPack.Tiles + 1 + fresh.Items; i++) Assert.AreEqual(fresh.Index[i], x.Index[i]);
            }
            Console.WriteLine("pack at " + F(ut, "0") + ": " + fresh.Count + " deep cells, " + fresh.Items + " items: W = fresh = again");
        }

        // THE CELLS STEER THE TEXEL UNDER THEM (option A' and the rain): at a texel on a living cell the Cb amount reaches the core share, the
        // rate gains the cells' texel means, the Cb top reaches the cell's top, the raining area holds the cells' area; far from every cell
        // the record is bit for bit the one without cells
        [TestMethod]
        public void TheCellsSteerTheTexelUnderThem()
        {
            Skel sk = P19RdfTests.Kerbin();
            SkeletonBody b = sk.Body;
            double ut = P19RdfTests.KeyUts(1, 2207)[0];
            SkeletonSnapshot snap = sk.At(ut);
            WeatherCellList list = ListAt(sk, ut);
            var p = new CellSteeringPack();
            p.Build(list, b, L0Cube.N, ut);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            var sc = new SkeletonSample();
            int on = 0;
            for (int i = 0; i < list.Count && on < 40; i++)
            {
                WeatherCell c = list.Cells[i];
                if (c.Kind != WeatherCellKind.DeepCell || !(c.Stage > 0.5)) continue;
                on++;
                CellSteer s = CellSteering.Gather(p, c.LatRad, c.LonRad);
                Assert.IsTrue(s.Core > 0.0 && s.ConvMmH > 0.0 && s.TopM >= c.TopM - 1e-3, "core, rate and top on the cell's own texel");
                // the stratiform ring reaches the centre texel only where the texel is wider than the core; at grid L0 512 (texel radius
                // ~1.6 km on Kerbin) a texel inside the core has none and is all core (D-GF-39: the law is resolution-free, this bar was not)
                Assert.IsTrue(s.StratMmH > 0.0 || Math.Abs(s.Core - c.Stage) < 1e-6 /* the pack holds the stage in float */,
                    "a ring share, or the texel lies wholly in the core: strat " + F(s.StratMmH, "0.0000") + ", core " + F(s.Core, "0.0000") + " of stage " + F(c.Stage, "0.0000"));
                var with = new I1Record();
                var without = new I1Record();
                var rain = new RainParts();
                RegimeTexel.Diagnose(sk, snap, c.LatRad, c.LonRad, 0.8, 0.6, 0.5, sc, with, lv, rain, null, null, p);
                RegimeTexel.Diagnose(sk, snap, c.LatRad, c.LonRad, 0.8, 0.6, 0.5, sc, without, lv);
                Assert.IsTrue(with.Amount[RegimeDiagnosis.Cb] >= Math.Min(1.0, s.Core) - 1e-6, "A': Cb >= the core share");
                Assert.AreEqual(without["precip_rate"] + s.ConvMmH + s.StratMmH, with["precip_rate"],
                    0.02 * (without["precip_rate"] + s.ConvMmH + s.StratMmH) + 1e-6, "the cells' rain adds (Cu and the A' change aside)");
                Assert.IsTrue(with.TopM[RegimeDiagnosis.Cb] * b.Sv >= Math.Min(ReDefinition.Atmospheres.Moisture.RdfReference.TropopauseE, s.TopM * b.Sv) - 1.0, "the cell's top");
                Assert.AreEqual(Math.Min(1.0, s.RainArea), rain.CellArea, 1e-12);
                Assert.IsTrue(RegimeDiagnosis.RainArea(with.Amount, rain, CellSteering.RainThresholdMmH) >= rain.CellArea - 1e-12);
            }
            Assert.IsTrue(on > 0, "living cells");
            // a texel far from every cell: the same bits with and without the pack
            var rng = new Random(2208);
            int far = 0;
            for (int i = 0; i < 400 && far < 30; i++)
            {
                double lat, lon;
                P19RdfTests.Arrival(rng.Next(L0Cube.Count), out lat, out lon);
                CellSteer s = CellSteering.Gather(p, lat, lon);
                if (s.Core != 0.0 || s.ConvMmH != 0.0 || s.StratMmH != 0.0) continue;
                far++;
                var a = new I1Record();
                var c = new I1Record();
                RegimeTexel.Diagnose(sk, snap, lat, lon, 0.7, 0.5, 0.4, sc, a, lv, null, null, null, p);
                RegimeTexel.Diagnose(sk, snap, lat, lon, 0.7, 0.5, 0.4, sc, c, lv);
                var ba = new byte[I1Layout.StrideBytes];
                var bc = new byte[I1Layout.StrideBytes];
                I1Layout.Pack(a, ba, 0);
                I1Layout.Pack(c, bc, 0);
                CollectionAssert.AreEqual(bc, ba);
            }
            Console.WriteLine(on + " texels on living cells checked, " + far + " far texels bit-identical");
        }

        // D-P22-R2-4: a forced regime suppresses the steered cells by its weight (forced I11 regimes carry no free deep convection,
        // D-P21C-8): in a full force's core a texel on a living cell is bit for bit the texel without cells, in the RDF and W twins; the
        // HLSL twin scales by dForce.w the same way
        [TestMethod]
        public void AFullForceSuppressesTheCells()
        {
            Skel sk = P19RdfTests.Kerbin();
            SkeletonBody b = sk.Body;
            double ut = P19RdfTests.KeyUts(1, 2211)[0];
            SkeletonSnapshot snap = sk.At(ut);
            WeatherCellList list = ListAt(sk, ut);
            var p = new CellSteeringPack();
            p.Build(list, b, L0Cube.N, ut);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            var sc = new SkeletonSample();
            int n = 0;
            for (int i = 0; i < list.Count && n < 6; i++)
            {
                WeatherCell c = list.Cells[i];
                if (c.Kind != WeatherCellKind.DeepCell || !(c.Stage > 0.5)) continue;
                n++;
                foreach (I11RegimeKind kind in new[] { I11RegimeKind.CumulusAlone, I11RegimeKind.NsSc })
                {
                    var f = new I11Force { Kind = kind, LatRad = c.LatRad, LonRad = c.LonRad, RadiusM = 200000.0, Ut0 = ut, Cover = 0.3 };
                    f.Solve(sk, snap, lv);
                    var forces = new[] { f };
                    var with = new I1Record();
                    var without = new I1Record();
                    RegimeTexel.Diagnose(sk, snap, c.LatRad, c.LonRad, 0.8, 0.6, 0.5, sc, with, lv, null, forces, null, p);
                    RegimeTexel.Diagnose(sk, snap, c.LatRad, c.LonRad, 0.8, 0.6, 0.5, sc, without, lv, null, forces);
                    AssertSameBytes(without, with, "RDF " + kind);
                    WarpTierTexel.Diagnose(sk, snap, c.LatRad, c.LonRad, sc, with, lv, forces, p);
                    WarpTierTexel.Diagnose(sk, snap, c.LatRad, c.LonRad, sc, without, lv, forces);
                    AssertSameBytes(without, with, "W " + kind);
                    if (kind == I11RegimeKind.CumulusAlone)
                        for (int g = 0; g < 10; g++)
                            if (g != RegimeDiagnosis.Cu) Assert.AreEqual(0f, with.Amount[g], "only Cu in the full Cu core, genus " + g);
                }
            }
            Assert.IsTrue(n > 0);
            string inc = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "I1Regime.cginc"));
            StringAssert.Contains(inc, "float cellW = 1.0 - dForce.w;");
        }

        private static void AssertSameBytes(I1Record a, I1Record b, string what)
        {
            var ba = new byte[I1Layout.StrideBytes];
            var bb = new byte[I1Layout.StrideBytes];
            I1Layout.Pack(a, ba, 0);
            I1Layout.Pack(b, bb, 0);
            CollectionAssert.AreEqual(ba, bb, what);
        }

        // THE HLSL TWIN of the gather (I1Regime.cginc RegGatherCells, ReDefinitionAtmospheresRegime.compute): the tile constants, the tile
        // formula and both kernels reading the gather; the float operations of the twin (emulated here in float, the kernels' order) agree
        // with the double C# twin to the count form's bar on texels under cells
        [TestMethod]
        public void TheGatherTwinAgreesWithTheCSharpTwin()
        {
            string dir = Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders");
            string inc = File.ReadAllText(Path.Combine(dir, "I1Regime.cginc"));
            string kern = File.ReadAllText(Path.Combine(dir, "ReDefinitionAtmospheresRegime.compute"));
            StringAssert.Contains(inc, "#define REGCELL_TILES " + CellSteeringPack.Tiles);
            StringAssert.Contains(inc, "#define REGCELL_FACE_TILES " + CellSteeringPack.FaceTiles);
            Assert.AreEqual(2, Regex.Matches(kern, @"RegGatherCells\(pv, RegCellTile\(t,").Count, "both kernels gather");
            Assert.IsFalse(Regex.IsMatch(inc, @"\bacos\s*\("), "no acos (shader lint: RdfAtan2 only)");
            // the tile of every texel of grids 256, 64 and 48 holds its centre (the integer formula = the geometric tile)
            foreach (int n in new[] { 256, 64, 48 })
                for (int t = 0; t < 6 * n * n; t += 7)
                {
                    double la, lo;
                    L0Cube.LatLonOnGrid(n, t, out la, out lo);
                    double x, y, z;
                    CellSteering.Direction(la * Math.PI / 180.0, lo * Math.PI / 180.0, out x, out y, out z);
                    int tile = CellSteering.TileOfTexel(t, n);
                    double dot = x * CellSteering.TileCentre[3 * tile] + y * CellSteering.TileCentre[3 * tile + 1] + z * CellSteering.TileCentre[3 * tile + 2];
                    Assert.IsTrue(Math.Acos(Math.Min(1.0, dot)) <= CellSteering.TileRadius[tile] + 1e-9, "texel " + t + " of grid " + n + " lies in its tile's cap");
                }
            // the float emulation
            Skel sk = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 2209)[0];
            WeatherCellList list = ListAt(sk, ut);
            var p = new CellSteeringPack();
            p.Build(list, sk.Body, L0Cube.N, ut);
            double worst = 0.0;
            int rows = 0;
            for (int i = 0; i < list.Count; i++)
            {
                WeatherCell c = list.Cells[i];
                if (c.Kind != WeatherCellKind.DeepCell) continue;
                int t = L0Cube.TexelAt(c.LatRad * 180.0 / Math.PI, c.LonRad * 180.0 / Math.PI);
                double la, lo;
                L0Cube.LatLon(t, out la, out lo);
                float fla = (float)(la * Math.PI / 180.0), flo = (float)(lo * Math.PI / 180.0);
                CellSteer d = CellSteering.GatherTile(p, t, L0Cube.N, fla, flo);
                float[] g = FloatGather(p, t, fla, flo);
                double rate = d.ConvMmH + d.StratMmH;
                if (!(rate > 0.0)) continue;
                rows++;
                worst = Math.Max(worst, Math.Abs(g[1] + g[2] - rate) / Math.Max(0.2, rate));
                worst = Math.Max(worst, Math.Abs(g[0] - d.Core));
            }
            Console.WriteLine(rows + " texels under cells: float twin vs double, worst " + F(worst, "0.0E0") + " (relative rate / absolute core share)");
            Assert.IsTrue(rows > 50);
            Assert.IsTrue(worst < 1e-3, "the float twin within 0.1 %");
        }

        // RegGatherCells in float (the kernels' operations; acos as atan2, here Math.Atan2 rounded to float)
        private static float[] FloatGather(CellSteeringPack p, int texel, float lat, float lon)
        {
            float cl = (float)Math.Cos(lat);
            float px = cl * (float)Math.Cos(lon), py = cl * (float)Math.Sin(lon), pz = (float)Math.Sin(lat);
            float qx = Math.Abs(px), qy = Math.Abs(py), qz = Math.Abs(pz);
            float m = Math.Max(qx, Math.Max(qy, qz)), s = qx * qy * qz;
            float a = (float)p.TexelRadiusM * (float)Math.Sqrt(m + s * s / (m * m * m));
            float bodyR = (float)p.BodyRadiusM;
            float core = 0f, conv = 0f, strat = 0f;
            int tile = CellSteering.TileOfTexel(texel, L0Cube.N);
            for (uint i = p.Index[tile]; i < p.Index[tile + 1]; i++)
            {
                int o = CellSteeringPack.CellFloats * (int)p.Index[CellSteeringPack.Tiles + 1 + i];
                float dx = px - p.Cells[o], dy = py - p.Cells[o + 1], dz = pz - p.Cells[o + 2];
                float d = bodyR * (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (d >= p.Cells[o + 5] + a) continue;
                float fc = FloatLens(p.Cells[o + 4], a, d), fs = FloatLens(p.Cells[o + 5], a, d);
                float ring = Math.Max(0f, fs - fc);
                core += p.Cells[o + 3] * fc;
                conv += p.Cells[o + 3] * fc * p.Cells[o + 6];
                strat += p.Cells[o + 3] * ring * (float)R.StratRainMmH;
            }
            return new[] { core, conv, strat };
        }

        private static float FloatLens(float r, float a, float d)
        {
            if (!(r > 0f) || d >= r + a) return 0f;
            if (d <= Math.Abs(r - a))
            {
                float mm = Math.Min(r, a);
                return mm * mm / (a * a);
            }
            float x1 = Math.Max(-1f, Math.Min(1f, (d * d + r * r - a * a) / (2f * d * r)));
            float x2 = Math.Max(-1f, Math.Min(1f, (d * d + a * a - r * r) / (2f * d * a)));
            float k = (float)Math.Sqrt(Math.Max(0f, (-d + r + a) * (d + r - a) * (d - r + a) * (d + r + a)));
            float area = r * r * (float)Math.Atan2(Math.Sqrt(Math.Max(0f, 1f - x1 * x1)), x1) + a * a * (float)Math.Atan2(Math.Sqrt(Math.Max(0f, 1f - x2 * x2)), x2) - 0.5f * k;
            return Math.Max(0f, Math.Min(1f, area / ((float)Math.PI * a * a)));
        }
    }
}
