using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.TimeBase;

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

        // GF-BUGS-4 check F8: a further start in the same tick (firstAlways false) runs a step only when its estimate fits the budget left
        [TestMethod]
        public void AFurtherStartInTheTickNeedsTheBudget()
        {
            var ran = new List<int>();
            var clock = new double[1];
            StagedStart s = Fake(new[] { 1.0, 1.0 }, new[] { 1.0, 1.0 }, ran, clock);
            Assert.AreEqual(0.0, s.RunFrame(0.0, null, false));
            Assert.AreEqual(0, ran.Count, "no budget, not the first start of the tick: nothing");
            Assert.AreEqual(0, s.Frames);
            Assert.AreEqual(0.0, s.RunFrame(1.0, null, false), "estimate 1.05 > 1.0");
            s.RunFrame(1.05, null, false);
            CollectionAssert.AreEqual(new[] { 0 }, ran);
        }

        // GF-BUGS-4 check F6 / F7: a REBIND in flight in a 19.8 ms view (h .15 ms): the starts take the frame's headroom first, the producers
        // get what is left, so every frame stays <= 20 ms - m while the steps are within the headroom; a step above it still runs alone
        // (its frame is 19.8 + the step: the open point of steps that can not be split). The pot's p95 does not see the start ms.
        [TestMethod]
        public void ARebindInAHeavyViewKeepsFiftyFps()
        {
            const double baseMs = 19.8, dt = 0.02;
            var pot = new BackgroundGpuPot();
            double t = 0.0;
            for (int i = 0; i < 120; i++)
            {
                t += dt;
                pot.BeginFrame(baseMs, t);
            }
            Assert.AreEqual(0.15, pot.B, 1e-9);
            var ran = new List<int>();
            var clock = new double[1];
            // 60 upload steps of 0.04 ms (estimate 0.05 + 0 MB) and one of 2 ms (estimate 2.05)
            var ms = new double[61];
            var mb = new double[61];
            for (int i = 0; i < 60; i++) ms[i] = 0.04;
            ms[60] = 2.0;
            mb[60] = 2.0;
            StagedStart s = Fake(ms, mb, ran, clock);
            double frameMax = 0.0, lastFrame = baseMs, bigFrame = 0.0;
            int frames = 0;
            while (!s.Done)
            {
                t += dt;
                pot.BeginFrame(lastFrame, t);
                Assert.AreEqual(0.15, pot.B, 1e-9, "the start frames do not move B (check F7)");
                int before = s.Next;
                double start = s.RunFrame(pot.StartBudgetMs(), null);
                pot.NoteStart(start);
                // the generator runs on beside the rebind's start (it takes all it may)
                pot.TrySpend(pot.Left());
                lastFrame = baseMs + start + pot.Spent;
                if (before == 60) bigFrame = lastFrame;
                else frameMax = Math.Max(frameMax, lastFrame);
                frames++;
            }
            Console.WriteLine("rebind at 19.8 ms: " + frames + " start frames, frame max " + frameMax.ToString("0.000") + " ms, the 2 ms step's frame "
                              + bigFrame.ToString("0.000") + " ms");
            Assert.IsTrue(frameMax <= BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs + 1e-9, "every frame within 20 ms - m");
            Assert.AreEqual(baseMs + 2.0, bigFrame, 1e-9, "a step above the headroom runs alone, the producers wait");
            // 60 small steps three per frame, then the large one alone (the old fixed 8 ms put ~8 ms on each start frame instead)
            Assert.AreEqual(21, frames);
            // a FIRST LOAD of a body may use the 45 fps frame (<= 3 s): 1000 / 45 - m - 19.8
            t += dt;
            pot.BeginFrame(lastFrame, t);
            Assert.AreEqual(0.15, pot.B, 1e-9);
            pot.StartFirstLoad(t);
            Assert.AreEqual(1000.0 / 45.0 - 0.05 - baseMs, pot.StartBudgetMs(), 1e-9);
            t += BackgroundGpuPot.InitialRealS + dt;
            pot.BeginFrame(baseMs, t);
            Assert.IsFalse(pot.FirstLoad);
            Assert.AreEqual(0.15, pot.StartBudgetMs(), 1e-9, "after 3 s the 50 fps headroom again");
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
