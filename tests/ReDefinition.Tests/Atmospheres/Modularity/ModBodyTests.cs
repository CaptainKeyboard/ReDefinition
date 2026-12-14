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
            ScaleSheet sheet = ScaleSheet.ForHomeBody(s.RadiusM, s.SiderealDayS, s.Solid, s.Ocean, s.SurfaceKpa, ScaleSheet.ProductVariant);
            TerrainRaster r = s.Raster();
            if (r != null) r.Derive(sheet);
            return new SkeletonBody(sheet, s.RadiusM, 0.0, s.YearS, Seed, r, true, StockBodies.Weather(name));
        }

        private static double LatticeUt(double ut) { return Math.Floor(ut / RateClasses.LatticeSeconds) * RateClasses.LatticeSeconds; }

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
                SkeletonSnapshot a = ks.At(LatticeUt(refT / ks.Body.St)), b = sk.At(LatticeUt(refT / laythe.St));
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
            double keyUt = LatticeUt(1.0e7);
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
                              + (long)RdfKeyframePlan.Held * L0Cube.Count * (16 + 8) + (long)RdfKeyframePlan.Held * I1Layout.KeyframeBytes();
            Console.WriteLine("| body | dynamics ref | s_t | window body s | steps | snapshots | slot ring need / " + RdfPackLayout.SlotCount
                              + " | rasters per keyframe | ring | ring VRAM MB | + fixed MB | cold-start packs |");
            foreach (string name in StockBodies.WithAtmosphere)
            {
                StockBody s = StockBodies.Get(name);
                ScaleSheet sheet = ScaleSheet.ForHomeBody(s.RadiusM, s.SiderealDayS, s.Solid, s.Ocean, s.SurfaceKpa, ScaleSheet.ProductVariant);
                RdfSchedule sch = RdfSchedule.GridL0(sheet.St);
                int dk3 = (int)(RateClasses.KeyframeStep(3) / RdfReference.LatticeSeconds);
                int need = sch.OriginOffset + 2 * dk3;
                int perKey = RdfGrid.RastersPerKeyframe(sch), ring = RdfGrid.RingSize(sch);
                double ringMb = ring * rasterBytes / 1048576.0;
                Console.WriteLine("| " + name + " | " + sheet.Reference + " | " + F(sheet.St, "0.000") + " | " + F(sch.Window, "0") + " | " + sch.Steps + " | "
                                  + sch.Offsets().Length + " | " + need + (need < RdfPackLayout.SlotCount ? " fits" : " OVER") + " | " + perKey + " | " + ring + " | "
                                  + F(ringMb, "0.0") + " | " + F(fixedBytes / 1048576.0, "0.0") + " | " + perKey + " |");
                Assert.IsFalse(double.IsNaN(ringMb) || ring <= 0);
                if (name == "Kerbin") Assert.IsTrue(need < RdfPackLayout.SlotCount, "Kerbin's keyframe fits the slot ring");
            }
        }
    }
}
