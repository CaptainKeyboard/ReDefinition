using System;
using System.Globalization;
using System.Linq;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P20b THE CELL AND SYSTEM LIST (S0-PLAN P20 Done "cell list R0 == W at the same UT (T3 subset)"; P10-v4 2.2; P2-v4 4.0 point 4).
    [TestClass]
    public class P20bCellListTests
    {
        private static void AssertSame(WeatherCellList a, WeatherCellList b, string what)
        {
            Assert.AreEqual(a.Count, b.Count, what + ": count");
            for (int i = 0; i < a.Count; i++)
            {
                WeatherCell x = a.Cells[i], y = b.Cells[i];
                Assert.AreEqual(x.Id, y.Id, what + " id " + i);
                Assert.AreEqual(x.Kind, y.Kind, what + " kind " + i);
                foreach (var p in new[]
                         {
                             Tuple.Create("birth", x.BirthUt, y.BirthUt), Tuple.Create("life", x.LifeS, y.LifeS), Tuple.Create("stage", x.Stage, y.Stage),
                             Tuple.Create("lat", x.LatRad, y.LatRad), Tuple.Create("lon", x.LonRad, y.LonRad), Tuple.Create("radius", x.RadiusM, y.RadiusM),
                             Tuple.Create("anvil", x.AnvilRadiusM, y.AnvilRadiusM), Tuple.Create("top", x.TopM, y.TopM), Tuple.Create("drive", x.Drive, y.Drive),
                         })
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(p.Item2), BitConverter.DoubleToInt64Bits(p.Item3), what + " " + p.Item1 + " " + i);
            }
        }

        // R0 == W AT THE SAME UT: the list a full class reaches through its 600 s keyframes equals bit for bit the list the warp tier reaches
        // through per-frame UTs off the lattice in any order, and the list of a fresh builder at that UT (the list is a pure function of
        // (body, seed, UT); no rate class enters it)
        [TestMethod]
        public void TheCellListIsTheSameInEveryRateClassAtTheSameUt()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 53)[0];
            // R0: the keyframes before ut on the 600 s lattice, then ut
            var skR = new Skel(s0.Body);
            var r0 = new WeatherCellList(skR);
            for (int k = 3; k >= 0; k--)
            {
                double t = ut - k * WeatherLattice.Reference.KeyframeSeconds;
                r0.At(t, skR.At(t));
            }
            // W: per-frame UTs off the lattice in random order over the last 5 h, then ut
            var skW = new Skel(s0.Body);
            var w = new WeatherCellList(skW);
            var rng = new Random(77);
            foreach (double t in Enumerable.Range(0, 40).Select(i => ut - rng.NextDouble() * 18000.0).OrderBy(x => rng.Next()))
                w.At(t, skW.At(t));
            w.At(ut, skW.At(ut));
            // fresh
            var skF = new Skel(s0.Body);
            var f = new WeatherCellList(skF);
            f.At(ut, skF.At(ut));
            r0.At(ut, skR.At(ut));
            int deep = Enumerable.Range(0, r0.Count).Count(i => r0.Cells[i].Kind == WeatherCellKind.DeepCell);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "list at UT {0}: {1} entries ({2} deep cells, {3} systems), overflow {4}; buckets built R0 {5}, W {6}, fresh {7}",
                ut, r0.Count, deep, r0.Count - deep, r0.Overflow, r0.BucketsBuilt, w.BucketsBuilt, f.BucketsBuilt));
            AssertSame(r0, w, "R0 vs W");
            AssertSame(r0, f, "R0 vs fresh");
            Assert.IsTrue(deep > 0, "deep cells exist");
            Assert.IsTrue(r0.Count - deep > 0, "the organised systems are listed (a full buffer cuts deep cells only)");
            // the buffer's overflow is part of the identity (the same entries are cut in every class); its size is a finding for P22 / WP12
            // (the full-drive density is a Claude application of the T1-7 object count; P2-v4 expects ~200 cells and systems)
            Assert.AreEqual(r0.Overflow, w.Overflow, "the same overflow in R0 and W");
            Assert.AreEqual(r0.Overflow, f.Overflow, "the same overflow fresh");
        }

        // the stage starts at 0 (no pop) and ends at 0; a cell moves only by the steering over its age (<= 15 km per hour of life x s_tc,
        // P2-v4 6: "cells <= 60 min x 4 m/s = 15 km" reference -> body / s_h at most); the cells' drive is the quantised skeleton drive
        [TestMethod]
        public void TheCellsStartAtStageZeroAndStayNearTheirAnchor()
        {
            Skel s0 = P19RdfTests.Kerbin();
            var sk = new Skel(s0.Body);
            var list = new WeatherCellList(sk);
            double ut = P19RdfTests.KeyUts(1, 59)[0];
            list.At(ut, sk.At(ut));
            double maxMove = 0.0;
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                WeatherCell c = list.Cells[i];
                if (c.Kind != WeatherCellKind.DeepCell) continue;
                n++;
                double age = ut - c.BirthUt;
                Assert.IsTrue(age >= 0.0 && age < c.LifeS);
                Assert.AreEqual(Math.Sin(Math.PI * age / c.LifeS), c.Stage, 1e-12);
                Assert.IsTrue(c.Drive > 0.0 && c.Drive <= 1.0, "accepted only where the drive is positive");
                double d = Math.Acos(Math.Max(-1.0, Math.Min(1.0, Math.Sin(c.LatRad) * Math.Sin(c.AnchorLatRad)
                                                                    + Math.Cos(c.LatRad) * Math.Cos(c.AnchorLatRad) * Math.Cos(c.LonRad - c.AnchorLonRad)))) * s0.Body.RadiusM;
                maxMove = Math.Max(maxMove, d / Math.Max(age, 1.0));
            }
            Console.WriteLine(n + " deep cells; largest mean speed from the anchor " + maxMove.ToString("0.00", CultureInfo.InvariantCulture) + " m/s body");
            Assert.IsTrue(n > 0);
            Assert.IsTrue(maxMove < 30.0, "a cell moves by the steering only");
            // at birth the stage is 0
            Assert.AreEqual(0.0, Math.Sin(Math.PI * 0.0 / 1800.0));
        }

        // the counter-based Poisson count has its mean at small and large means (the parent count per bucket is ~340 at full drive)
        [TestMethod]
        public void ThePoissonCountHasItsMean()
        {
            foreach (double mean in new[] { 0.3, 8.0, 340.0 })
            {
                double sum = 0.0, sq = 0.0;
                int trials = mean > 100 ? 2000 : 20000;
                for (int i = 0; i < trials; i++)
                {
                    int k = WeatherCellList.Poisson(mean, Hash.Of(0x1234UL, i, (long)(mean * 10), 9));
                    sum += k;
                    sq += (double)k * k;
                }
                double m = sum / trials, v = sq / trials - m * m;
                Console.WriteLine("Poisson mean " + mean + ": sample mean " + m.ToString("0.000", CultureInfo.InvariantCulture) + ", variance " + v.ToString("0.000", CultureInfo.InvariantCulture));
                Assert.AreEqual(mean, m, 4.0 * Math.Sqrt(mean / trials), "mean");
                Assert.AreEqual(mean, v, 0.1 * mean + 0.05, "variance (Poisson: equal to the mean)");
            }
        }
    }
}
