using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.Modularity
{
    // MOD (D-MOD-1) THE BODY PROOFS ON THE CPU CHAIN (BODY-MODULARITY-AUDIT 5): the generator chain (skeleton -> RDF -> regime) run on
    // other bodies from their facts alone. No GPU, no game.
    [TestClass]
    public class ModBodyTests
    {
        private const ulong Seed = 0x5EEDUL;

        private static string F(double v, string fmt = "0.000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        // the stock body's skeleton record from its facts (sheet by the dynamics rule, raster where dumped, the I6 generator record)
        internal static SkeletonBody BodyOf(string name)
        {
            StockBody s = StockBodies.Get(name);
            // the resolver from the facts alone (P1-v3 2.8): references, column, composition, the body's own sheet
            BodyWeather w = BodyWeather.Resolve(ModCompositionTests.FactsOf(name));
            ScaleSheet sheet = w.Sheet;
            TerrainRaster r = s.Raster();
            if (r != null) r.Derive(sheet);
            return new SkeletonBody(sheet, s.RadiusM, 0.0, s.YearS, Seed, r, true, w);
        }

        // G6: a UT on the body's own keyframe lattice
        private static double LatticeUt(double ut, SkeletonBody b) { return Math.Floor(ut / b.Lattice.KeyframeSeconds) * b.Lattice.KeyframeSeconds; }

        // T-MOD-LAYTHE (audit 5.1): Laythe through the full chain. Its belts and storm track sit where Kerbin's do (the same Earth dynamics
        // reference, reference-equivalent frame); its systems per reference area match Kerbin's; the chain gives finite, bounded I1 records;
        // and the I1 surface temperature follows LAYTHE's game air (G2), not an Earth stand-in.
        [TestMethod]
        public void LaytheRunsThroughTheFullChainWithItsOwnAir()
        {
            SkeletonBody laythe = BodyOf("Laythe");
            var sk = new Skeleton(laythe);
            Skeleton ks = P19RdfTests.Kerbin();
            Console.WriteLine("Laythe: s_h " + F(laythe.Sh, "0.00") + ", s_v " + F(laythe.Sv, "0.00") + ", s_t " + F(laythe.St, "0.0000") + ", reference "
                              + laythe.Sheet.Reference);
            // belts in the reference frame: the same latitudes
            Assert.AreEqual(Belts.JetLatitude(ks.Body, 1, 0.0), Belts.JetLatitude(laythe, 1, 0.0), 0.0, "storm track latitude");
            Assert.AreEqual(Belts.HighLatitude(ks.Body, 1, 0.0), Belts.HighLatitude(laythe, 1, 0.0), 0.0, "subtropical high latitude");
            // systems per reference area (the whole sphere is one reference sphere on both bodies): mean counts over 24 snapshots spread over
            // the same reference time
            double nK = 0.0, nL = 0.0, cK = 0.0, cL = 0.0;
            for (int i = 0; i < 24; i++)
            {
                double refT = 1.0e7 * ks.Body.St + i * 6.0 * 86400.0;
                SkeletonSnapshot a = ks.At(LatticeUt(refT / ks.Body.St, ks.Body)), b = sk.At(LatticeUt(refT / laythe.St, laythe));
                nK += a.Systems.Count;
                nL += b.Systems.Count;
                cK += a.Systems.Count(y => SkeletonSnapshot.IsCyclone(y.Kind));
                cL += b.Systems.Count(y => SkeletonSnapshot.IsCyclone(y.Kind));
            }
            Console.WriteLine("systems per snapshot: Kerbin " + F(nK / 24, "0.0") + " (cyclones " + F(cK / 24, "0.0") + "), Laythe " + F(nL / 24, "0.0")
                              + " (cyclones " + F(cL / 24, "0.0") + ")");
            // [CLAUDE bar] the cyclone catalogue is per reference sphere: within 15 %; all systems (TC and MCS follow the water mask) within 35 %
            Assert.AreEqual(1.0, cL / cK, 0.15, "cyclones per reference area");
            Assert.AreEqual(1.0, nL / nK, 0.35, "systems per reference area");

            // the chain at one key UT: 400 random texels, the double RDF and the regime diagnosis
            double keyUt = LatticeUt(1.0e7, laythe);
            RdfSchedule sch = RdfSchedule.GridL0(laythe.St);
            var field = new SkeletonRdfField(sk, sch, keyUt, false);
            field.Prepare();
            SkeletonSnapshot snap = sk.At(keyUt);
            double lv = CoverUnion.DecorrelationLengthM(laythe.Sheet);
            SurfaceTemperatureProfile air = StockBodies.Get("Laythe").Surface;
            var rng = new Random(77);
            const int n = 400;
            var tex = new int[n];
            for (int i = 0; i < n; i++) tex[i] = rng.Next(L0Cube.Count);
            var recs = new I1Record[n];
            var lats = new double[n];
            var waters = new double[n];
            Parallel.For(0, n, i =>
            {
                double lat, lon;
                P19RdfTests.Arrival(tex[i], out lat, out lon);
                var rh = new double[3];
                for (int m = 0; m < 3; m++) rh[m] = RdfTrace.Trace(field, sch, laythe.Sv, laythe.St, laythe.RadiusM, lat, lon, m).Rh;
                var r = new I1Record();
                RegimeTexel.Diagnose(sk, snap, lat, lon, rh[0], rh[1], rh[2], new SkeletonSample(), r, lv);
                recs[i] = r;
                lats[i] = lat;
                waters[i] = laythe.WaterAt(lat, lon);
            });
            double sumDev = 0.0, sumOld = 0.0, maxDev = 0.0, cover = 0.0;
            int ocean = 0;
            for (int i = 0; i < n; i++)
            {
                I1Record r = recs[i];
                foreach (float[] a in new[] { r.Amount, r.BaseM, r.TopM, r.TauE, r.Halves, r.Bytes })
                    foreach (float v in a) Assert.IsFalse(float.IsNaN(v) || float.IsInfinity(v), "finite I1");
                for (int g = 0; g < 10; g++) Assert.IsTrue(r.Amount[g] >= 0f && r.Amount[g] <= 1f, "amount in [0, 1]");
                cover += r["total_cover"] / n;
                if (waters[i] < 0.999) continue;
                ocean++;
                double latDeg = lats[i] * 180.0 / Math.PI, s = Math.Sin(lats[i]);
                double dev = Math.Abs(r["t_surface"] + 273.15 - air.At(latDeg));
                sumDev += dev;
                maxDev = Math.Max(maxDev, dev);
                sumOld += Math.Abs(300.0 - 45.0 * s * s - air.At(latDeg));
            }
            Console.WriteLine("Laythe I1 over " + n + " texels: mean total cover " + F(cover) + "; ocean texels " + ocean + ": |t_surface - game air| mean "
                              + F(sumDev / ocean, "0.00") + " K, max " + F(maxDev, "0.00") + " K (the former stand-in column would be off by "
                              + F(sumOld / ocean, "0.00") + " K on average)");
            Assert.IsTrue(ocean > 50, "enough ocean texels");
            // [CLAUDE bar] the surface temperature is the column's at sea level plus the skeleton's thermal anomaly (fronts, a few K)
            Assert.IsTrue(sumDev / ocean < 2.0, "t_surface follows Laythe's game air");
        }

        // T-MOD-SCALE (audit 5.2): a synthetic Earth-dynamics body with 2 x Kerbin's radius and 0.5 x its rotation (twice the sidereal day),
        // the same seed, raster and air. In reference-equivalent units it IS Kerbin: s_h and s_t halve, U = U_E s_t / s_h is the same, w = w_E
        // s_t / s_v halves, body times double. Compared at matching reference times (Kerbin UT u, the synthetic body 2 u): the skeleton's
        // winds and reference w at random places, and the RDF RH of the generator chain per texel.
        [TestMethod]
        public void ATwiceAsLargeHalfAsFastBodyIsKerbinInReferenceUnits()
        {
            // both bodies from the same census facts (Kerbin through the resolver; the synthetic one with radius x 2, sidereal day x 2)
            SkeletonBody k = BodyOf("Kerbin");
            var ks = new Skeleton(k);
            GeneratorFacts f = ModCompositionTests.FactsOf("Kerbin");
            f.RadiusM *= 2.0;
            f.SiderealDayS *= 2.0;
            BodyWeather w = BodyWeather.Resolve(f);
            TerrainRaster r = StockBodies.Get("Kerbin").Raster();
            r.Derive(w.Sheet);
            var big = new SkeletonBody(w.Sheet, f.RadiusM, 0.0, 2.0 * StockBodies.Get("Kerbin").YearS, Seed, r, true, w);
            var bs = new Skeleton(big);
            Console.WriteLine("Kerbin s_h " + F(k.Sh, "0.0000") + " s_t " + F(k.St, "0.0000") + "; synthetic s_h " + F(big.Sh, "0.0000") + " s_t "
                              + F(big.St, "0.0000") + "; speed factors " + F(k.SpeedFactor, "0.000000") + " / " + F(big.SpeedFactor, "0.000000"));
            Assert.AreEqual(k.Sh / 2.0, big.Sh, 0.0);
            Assert.AreEqual(k.St / 2.0, big.St, 0.0);
            Assert.AreEqual(k.SpeedFactor, big.SpeedFactor, 1e-15 * k.SpeedFactor);
            // the skeleton at matching reference times
            var rng = new Random(23);
            var a = new SkeletonSample();
            var b = new SkeletonSample();
            double maxWind = 0.0, maxW = 0.0, sumWind = 0.0;
            int n = 0;
            foreach (double ut in P19RdfTests.KeyUts(4, 31))
            {
                SkeletonSnapshot sa = ks.At(ut), sb = bs.At(2.0 * ut);
                Assert.AreEqual(sa.Systems.Count, sb.Systems.Count, "the same systems at " + ut);
                for (int i = 0; i < 300; i++)
                {
                    double la = Math.Asin(2.0 * rng.NextDouble() - 1.0), lo = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                    ks.Sample(sa, la, lo, a);
                    bs.Sample(sb, la, lo, b);
                    for (int m = 0; m < 4; m++)
                    {
                        double d = Math.Sqrt((a.WindE[m] - b.WindE[m]) * (a.WindE[m] - b.WindE[m]) + (a.WindN[m] - b.WindN[m]) * (a.WindN[m] - b.WindN[m]));
                        maxWind = Math.Max(maxWind, d);
                        sumWind += d;
                        n++;
                    }
                    for (int m = 0; m < 3; m++) maxW = Math.Max(maxW, Math.Abs(a.W[m] / k.WFactor - b.W[m] / big.WFactor));
                }
            }
            Console.WriteLine("skeleton at matching reference times: wind max " + F(maxWind, "0.0000") + " m/s (mean " + F(sumWind / n, "0.000000")
                              + "), reference w max " + F(maxW, "0.000000") + " m/s");
            // the RDF RH per texel at one matching key UT
            double keyUt = P19RdfTests.KeyUts(1, 2020)[0];
            RdfSchedule schK = RdfSchedule.GridL0(k.St), schB = RdfSchedule.GridL0(big.St);
            var fk = new SkeletonRdfField(ks, schK, keyUt, false);
            var fb = new SkeletonRdfField(bs, schB, 2.0 * keyUt, false);
            fk.Prepare();
            fb.Prepare();
            const int texels = 200;
            var diffs = new double[texels * 3];
            var trng = new Random(41);
            var tex = new int[texels];
            for (int i = 0; i < texels; i++) tex[i] = trng.Next(L0Cube.Count);
            Parallel.For(0, texels, i =>
            {
                double lat, lon;
                P19RdfTests.Arrival(tex[i], out lat, out lon);
                for (int m = 0; m < 3; m++)
                    diffs[i * 3 + m] = Math.Abs(RdfTrace.Trace(fk, schK, k.Sv, k.St, k.RadiusM, lat, lon, m).Rh
                                                - RdfTrace.Trace(fb, schB, big.Sv, big.St, big.RadiusM, lat, lon, m).Rh);
            });
            Array.Sort(diffs);
            double mean = diffs.Average(), p95 = diffs[(int)(0.95 * (diffs.Length - 1))], max = diffs[diffs.Length - 1];
            Console.WriteLine("RDF RH, Kerbin vs the synthetic body over " + texels + " texels x 3 levels: mean |dRH| " + F(mean, "0.0000") + ", p95 "
                              + F(p95, "0.0000") + ", max " + F(max, "0.0000") + "; schedules: Kerbin " + schK.Steps + " steps / " + F(schK.Window, "0")
                              + " s, synthetic " + schB.Steps + " steps / " + F(schB.Window, "0") + " s");
            // [CLAUDE bars] the skeleton: the same field in reference units up to the track integration's body-second steps (P16's 300 s) and
            // rounding; the RDF: P19's parity bar 0.01 RH as the error bar, on the mean, and 0.05 on the 95th percentile (the schedules'
            // lattice is in body seconds, K16: the steps round differently in reference time)
            Assert.IsTrue(sumWind / n < 0.05, "skeleton wind in reference units");
            Assert.IsTrue(mean <= 0.01, "RDF RH mean within P19's error bar");
            Assert.IsTrue(p95 <= 0.05, "RDF RH p95");
        }

        // G4: s_v is a per-body I6 field. Every body defaults to the frozen home value (W-v 3.5) until its own G-SV run; Kerbin's sheet is
        // the former product sheet bit for bit; an override moves only that body
        [TestMethod]
        public void TheVerticalScaleIsPerBodyAndKerbinsIsUnchanged()
        {
            GeneratorFacts kf = ModCompositionTests.FactsOf("Kerbin");
            StockBody k = StockBodies.Get("Kerbin");
            ScaleSheet old = ScaleSheet.ForHomeBody(k.RadiusM, k.SiderealDayS, k.Solid, k.Ocean, k.SurfaceKpa, ScaleSheet.ProductVariant);
            ScaleSheet now = BodyWeather.Resolve(kf).Sheet;
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(old.Sv), BitConverter.DoubleToInt64Bits(now.Sv), "Kerbin s_v");
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(old.Sh), BitConverter.DoubleToInt64Bits(now.Sh), "Kerbin s_h");
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(old.St), BitConverter.DoubleToInt64Bits(now.St), "Kerbin s_t");
            Assert.AreEqual(old.Width, now.Width);
            Assert.AreEqual(3.5, now.Sv);
            // WP2-REST's own values for Laythe (2.69, W-v) as an override: only Laythe's sheet moves
            GeneratorFacts lf = ModCompositionTests.FactsOf("Laythe");
            Assert.AreEqual(3.5, BodyWeather.Resolve(lf).Sheet.Sv, "the default until Laythe's own G-SV run");
            lf.SvOverride = 2.69;
            Assert.AreEqual(2.69, BodyWeather.Resolve(lf).Sheet.Sv, "the body's own s_v");
            Assert.AreEqual(3.5, BodyWeather.Resolve(ModCompositionTests.FactsOf("Kerbin")).Sheet.Sv, "Kerbin unchanged by another body's s_v");
            foreach (string name in StockBodies.WithAtmosphere)
            {
                ScaleSheet s = BodyWeather.Resolve(ModCompositionTests.FactsOf(name)).Sheet;
                Console.WriteLine(name + ": s_h " + F(s.Sh, "0.000") + ", s_v " + F(s.Sv, "0.00") + ", s_t " + F(s.St, "0.000") + ", " + s.Reference
                                  + (s.Clamped.Length > 0 ? " (clamped " + s.Clamped + ")" : ""));
            }
        }

        // T-MOD-COST (audit 5.6, K16/K17): what the generator would hold per stock body with an atmosphere, from its s_t alone: the RDF
        // window and steps (body s), the snapshots one keyframe reads (distinct lattice UTs) against the slot ring (RdfPackLayout.SlotCount),
        // the rasters per keyframe and the raster ring (RdfGrid.RingSize), the ring's VRAM, the body-independent buffers (trajectory states,
        // node results, Held RH outputs, Held I1 keyframes) and the cold-start packs (one ~6 ms worker pack per raster, GeneratorI1Host).
        // Printed for MOD-REPORT; asserted: Kerbin's slots fit (the production body) and the numbers are finite.
        [TestMethod]
        public void TheCostTableOfTheStockBodiesIsReported()
        {
            long rasterBytes = 3L * RdfGrid.RasterTexels * 8 + (long)RdfGridRaster.TcFloat4 * 16;
            long fixedBytes = (long)RdfGrid.Trajectories * RdfGridGpu.StateFloat4 * 16 + (long)RdfGrid.Trajectories * 4
                              + (long)RdfKeyframePlan.Held * L0Cube.Count * (16 + 8)
                              // GPF-1 (D-GF-33): the game holds the packed states, not the 120 B I1 records
                              + (long)RdfKeyframePlan.Held * L0Cube.Count * ReDefinition.Atmospheres.DensityField.Chain.FieldChainState.Bytes;
            Console.WriteLine("| body | dynamics ref | s_t | window body s | steps | snapshots | slot ring need / " + RdfPackLayout.SlotCount
                              + " | rasters per keyframe | ring | ring VRAM MB | + fixed MB | cold-start packs | generator |");
            foreach (string name in StockBodies.WithAtmosphere)
            {
                BodyWeather bw = BodyWeather.Resolve(ModCompositionTests.FactsOf(name));
                ScaleSheet sheet = bw.Sheet;
                RdfSchedule sch = RdfSchedule.GridL0(sheet.St);
                int need = RdfSchedule.SlotNeed(sheet.St);
                int perKey = RdfGrid.RastersPerKeyframe(sch), ring = RdfGrid.RingSize(sch);
                double ringMb = ring * rasterBytes / 1048576.0;
                Console.WriteLine("| " + name + " | " + sheet.Reference + " | " + F(sheet.St, "0.000") + " | " + F(sch.Window, "0") + " | " + sch.Steps + " | "
                                  + sch.Offsets().Length + " | " + need + (need < RdfPackLayout.SlotCount ? " fits" : " OVER") + " | " + perKey + " | " + ring + " | "
                                  + F(ringMb, "0.0") + " | " + F(fixedBytes / 1048576.0, "0.0") + " | " + perKey + " | " + bw.StatusRow + " |");
                Assert.IsFalse(double.IsNaN(ringMb) || ring <= 0);
                // G6 (DESIGN-GPU-FIELD 7.1): the reference-equivalent lattice fits EVERY stock atmospheric body into one slot ring (~510 of 544)
                Assert.IsTrue(need < RdfPackLayout.SlotCount, name + "'s keyframe fits the slot ring: " + need);
                // GPF-1 Done "SlotNeed rows for all stock bodies" (DESIGN-GPU-FIELD 7.1: 259 200 / 600 + 64 = 496, + the rounding of the
                // body's lattice to whole seconds)
                Assert.IsTrue(need >= 496 && need <= 496 + 16, name + "'s slot need is the reference window's 496 (+ rounding): " + need);
                if (name == "Kerbin") Assert.AreEqual(600.0, RdfGrid.RasterSpacing(sch), "Kerbin keeps its 600 s keyframe lattice");
            }
        }
    }
}
