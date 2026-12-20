using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // GF-BIND (k20b 20261220-203639: the bind 114.7 ms, the generator's start 125.4 ms, the chain's targets 49.0 ms in one frame each): the
    // staged start runs its steps in order over frames within a budget (the first pending step always, a further one while the frame's ms
    // plus its estimate fit), records each step's ms by group, and the footprint field's tiles cover every texel of every level once.
    [TestClass]
    public class GfBindStagedStartTests
    {
        // a start whose steps advance a fake clock by their ms
        private static StagedStart Fake(double[] ms, double[] mb, List<int> ran, double[] clock)
        {
            var s = new StagedStart { NowMs = () => clock[0] };
            for (int i = 0; i < ms.Length; i++)
            {
                int k = i;
                s.Add("step#" + k, () =>
                {
                    clock[0] += ms[k];
                    ran.Add(k);
                }, mb[k]);
            }
            return s;
        }

        [TestMethod]
        public void StepsRunInOrderWithinTheFrameBudget()
        {
            var ran = new List<int>();
            var clock = new double[1];
            // estimates 0.05 + mb: 2.05, 2.05, 2.05, 6.05, 0.05
            StagedStart s = Fake(new[] { 2.0, 2.0, 2.0, 6.0, 0.0 }, new[] { 2.0, 2.0, 2.0, 6.0, 0.0 }, ran, clock);
            var log = new StartLog();
            double f1 = s.RunFrame(8.0, log);
            // 2 + 2.05 <= 8, 4 + 2.05 <= 8, 6 + 6.05 > 8: three steps
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, ran);
            Assert.AreEqual(6.0, f1, 1e-9);
            double f2 = s.RunFrame(8.0, log);
            // 6 + 0.05 <= 8: the last step joins the frame
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4 }, ran);
            Assert.AreEqual(6.0, f2, 1e-9);
            Assert.IsTrue(s.Done);
            Assert.AreEqual(2, s.Frames);
            Assert.AreEqual(0.0, s.RunFrame(8.0, log));
            Assert.AreEqual(2, log.Frames);
            Assert.AreEqual(6.0, log.FrameMaxMs, 1e-9);
            StartLog.Group g = log.Of("step");
            Assert.AreEqual(5, g.Steps);
            Assert.AreEqual(6.0, g.MaxMs, 1e-9);
            Assert.AreEqual(12.0, g.SumMs, 1e-9);
        }

        [TestMethod]
        public void AStepAboveTheBudgetRunsAloneInItsFrame()
        {
            var ran = new List<int>();
            var clock = new double[1];
            StagedStart s = Fake(new[] { 1.0, 30.0, 1.0 }, new[] { 1.0, 30.0, 1.0 }, ran, clock);
            s.RunFrame(8.0, null);
            CollectionAssert.AreEqual(new[] { 0 }, ran);
            s.RunFrame(8.0, null);
            CollectionAssert.AreEqual(new[] { 0, 1 }, ran);
            s.RunFrame(8.0, null);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, ran);
            Assert.IsTrue(s.Done);
            // a budget the earlier starts used up still runs one step (a start always moves on)
            var ran2 = new List<int>();
            StagedStart t = Fake(new[] { 1.0, 1.0 }, new[] { 0.0, 0.0 }, ran2, clock);
            t.RunFrame(0.0, null);
            CollectionAssert.AreEqual(new[] { 0 }, ran2);
        }

        [TestMethod]
        public void RunAllRunsEveryStepAndAThrowingStepStaysPending()
        {
            var ran = new List<int>();
            var clock = new double[1];
            StagedStart s = Fake(new[] { 50.0, 50.0, 50.0 }, new[] { 50.0, 50.0, 50.0 }, ran, clock);
            s.RunAll();
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, ran);
            var bad = new StagedStart();
            bad.Add("a", () => { });
            bad.Add("b", () => throw new InvalidOperationException("x"));
            Assert.ThrowsException<InvalidOperationException>(() => bad.RunFrame(100.0, null));
            Assert.AreEqual(1, bad.Next);
            Assert.IsFalse(bad.Done);
        }

        [TestMethod]
        public void GroupsAndTickSpans()
        {
            Assert.AreEqual("renderer.foot", StartLog.GroupOf("renderer.foot#3.0.512"));
            Assert.AreEqual("renderer.map", StartLog.GroupOf("renderer.map"));
            var log = new StartLog();
            log.Record("generator.rdf.out#0", 3.0);
            log.Record("generator.rdf.out#1", 5.0);
            log.Record("renderer.map", 4.0);
            CollectionAssert.AreEqual(new[] { "generator.rdf.out", "renderer.map" }, log.Groups.ToArray());
            log.Frame(3.0);
            log.Frame(4.0);
            log.EndTick();
            log.Frame(5.0);
            log.EndTick();
            Assert.AreEqual(7.0, log.FrameSpanMaxMs, 1e-9);
            Assert.AreEqual(5.0, log.FrameMaxMs, 1e-9);
            Assert.AreEqual(8.0, log.Of("generator.rdf.out").SumMs, 1e-9);
        }

        [TestMethod]
        public void FootTilesCoverEveryTexelOfEveryLevelOnce()
        {
            const int size = 2048;
            int levels = FieldHostRenderer.FullChain(size);
            Assert.AreEqual(12, levels);
            Assert.AreEqual(1, FieldHostRenderer.FullChain(1));
            int steps = 0;
            for (int k = 0; k < levels; k++)
            {
                int s = Math.Max(1, size >> k);
                var hit = new int[s * s];
                foreach (int[] t in FieldHostRenderer.FootTiles(size, k))
                {
                    steps++;
                    Assert.IsTrue(t[2] <= FieldHostRenderer.FootTile);
                    for (int y = t[1]; y < t[1] + t[2]; y++)
                        for (int x = t[0]; x < t[0] + t[2]; x++) hit[y * s + x]++;
                }
                Assert.IsTrue(hit.All(h => h == 1), "level " + k);
            }
            // 16 + 4 + 10 single tiles
            Assert.AreEqual(30, steps);
        }

        [TestMethod]
        public void CopyTileTakesTheTilesRgbaRows()
        {
            const int s = 8, e = 4;
            var level = new ushort[4 * s * s];
            for (int i = 0; i < level.Length; i++) level[i] = (ushort)i;
            var tile = new ushort[4 * e * e];
            FieldHostRenderer.CopyTile(level, s, 4, 2, e, tile);
            for (int r = 0; r < e; r++)
                for (int x = 0; x < e; x++)
                    for (int c = 0; c < 4; c++)
                        Assert.AreEqual(level[((2 + r) * s + 4 + x) * 4 + c], tile[(r * e + x) * 4 + c]);
        }
    }
}
