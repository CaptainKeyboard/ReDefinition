using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P20 D-FPS-3 (with its ADDENDUM; FIELD-I1-MERGE-CHECK fix 1): one record per weather apply (S0ApplyLog), its frames read one frame
    // later, the pose attribution with the pose's bar max(1 000 / 48, ordinary p99), "outside" with the floor, and the 2-frame rule.
    [TestClass]
    public class S0ApplyLogTests
    {
        // D-FPS-8: the 50 fps floor (was 48)
        private const double Floor = 1000.0 / 50.0;

        // D-FPS-9 (OWNER 2026-12-19): an apply outside every pose window is judged against max(floor, p99 of the ordinary frames within
        // +-2 s); ordinary frames at time t with length ms, one every 1/60 s from t0 to t1
        private static void OrdinaryStretch(S0ApplyLog log, double t0, double t1, double ms)
        {
            for (double t = t0; t <= t1; t += 1.0 / 60.0) log.Ordinary(t, ms);
        }

        [TestMethod]
        public void AnApplyOutsidePosesInASlowStretchPassesItsWindowBar()
        {
            var log = new S0ApplyLog();
            OrdinaryStretch(log, 8.0, 9.99, 21.0);
            log.Applied(10.0, 200, 21, .3, 600, " swap");
            log.FrameLength(20.4);
            log.FrameLength(20.9);
            OrdinaryStretch(log, 10.04, 11.9, 21.0);
            log.ResolveWindows(11.9);
            Assert.IsFalse(log.Records[0].WindowResolved, "the window's after side is not complete yet");
            Assert.AreEqual(Floor, log.Records[0].BarMs, "the floor until resolved");
            OrdinaryStretch(log, 11.92, 12.5, 21.0);
            log.ResolveWindows(12.5);
            S0ApplyLog.Record r = log.Records[0];
            Assert.IsTrue(r.WindowResolved);
            Assert.AreEqual(S0ApplyLog.Outside, r.Cell);
            Assert.AreEqual(21.0, r.WindowP99Ms, 1e-9);
            Assert.AreEqual(21.0, r.BarMs, 1e-9);
            Assert.AreEqual(S0ApplyLog.BarWindow, r.BarSource);
            Assert.IsTrue(r.WindowFrames > 200, "both sides' 2 s: " + r.WindowFrames);
            Assert.IsFalse(r.Over, "20.4 / 20.9 ms under the window's 21 ms");
            Assert.AreEqual(0, log.OverBar);
        }

        [TestMethod]
        public void AnApplyOutsidePosesOverTheFloorInAFastStretchFails()
        {
            var log = new S0ApplyLog();
            OrdinaryStretch(log, 8.0, 9.99, 17.0);
            log.Applied(10.0, 200, 17, .3, 600, " swap");
            log.FrameLength(22.0);
            log.FrameLength(17.2);
            OrdinaryStretch(log, 10.04, 12.5, 17.0);
            log.ResolveWindows(12.5);
            S0ApplyLog.Record r = log.Records[0];
            Assert.AreEqual(17.0, r.WindowP99Ms, 1e-9);
            Assert.AreEqual(Floor, r.BarMs, 1e-9);
            Assert.AreEqual(S0ApplyLog.BarFloor, r.BarSource);
            Assert.IsTrue(r.Over);
            Assert.AreEqual(1, log.OverBar);
        }

        // code check F3: a window with fewer than WindowMinFrames ordinary frames (a long hitch stretch) keeps the floor bar
        [TestMethod]
        public void AThinWindowKeepsTheFloorBar()
        {
            var log = new S0ApplyLog();
            for (int i = 0; i < 40; i++) log.Ordinary(8.0 + 0.05 * i, 30.0);
            log.Applied(10.0, 200, 30, .3, 600, " swap");
            log.FrameLength(25.0);
            log.FrameLength(25.0);
            for (int i = 0; i < 40; i++) log.Ordinary(10.1 + 0.05 * i, 30.0);
            log.ResolveWindows(12.5);
            S0ApplyLog.Record r = log.Records[0];
            Assert.IsTrue(r.WindowFrames < S0ApplyLog.WindowMinFrames);
            Assert.AreEqual(Floor, r.BarMs, 1e-9);
            Assert.AreEqual(S0ApplyLog.BarFloor, r.BarSource);
            Assert.IsTrue(r.Over);
        }

        // the ring's frames far from the apply do not count; the end of the run resolves the last applies with the frames there are
        [TestMethod]
        public void TheWindowIsTwoSecondsEachSideAndTheEndResolvesTheRest()
        {
            var log = new S0ApplyLog();
            OrdinaryStretch(log, 0.0, 7.9, 40.0);
            OrdinaryStretch(log, 8.0, 9.99, 17.0);
            log.Applied(10.0, 200, 17, .3, 600, " swap");
            log.FrameLength(20.5);
            log.FrameLength(17.0);
            OrdinaryStretch(log, 10.04, 11.0, 17.0);
            log.ResolveWindows(11.0);
            Assert.IsFalse(log.Records[0].WindowResolved);
            log.ResolveWindows(11.0, true);
            S0ApplyLog.Record r = log.Records[0];
            Assert.IsTrue(r.WindowResolved);
            Assert.AreEqual(17.0, r.WindowP99Ms, 1e-9, "the 40 ms frames lie more than 2 s before");
            Assert.IsTrue(r.Over);
        }

        // inside a pose window the pose's bar holds, before or after the window is resolved
        [TestMethod]
        public void InsideAPoseWindowThePoseBarIsUnchanged()
        {
            var log = new S0ApplyLog();
            OrdinaryStretch(log, 8.0, 9.99, 25.0);
            log.Applied(10.0, 200, 25, .3, 600, " swap");
            log.FrameLength(20.4);
            log.FrameLength(20.9);
            log.Applied(10.5, 201, 25, .3, 630, " swap");
            log.FrameLength(20.4);
            log.FrameLength(20.9);
            Assert.AreEqual(1, log.Attribute(9.0, 10.2, "low_above_overcast", 18.0));
            OrdinaryStretch(log, 10.6, 13.0, 25.0);
            log.ResolveWindows(13.0);
            S0ApplyLog.Record a = log.Records[0], b = log.Records[1];
            Assert.AreEqual(Floor, a.BarMs, "the pose's bar max(floor, 18)");
            Assert.AreEqual(S0ApplyLog.BarPose, a.BarSource);
            Assert.AreEqual(25.0, a.WindowP99Ms, 1e-9, "recorded, not used");
            Assert.IsTrue(a.Over);
            Assert.AreEqual(25.0, b.BarMs, 1e-9);
            Assert.AreEqual(S0ApplyLog.BarWindow, b.BarSource);
            // attributed after the window was resolved: the pose's bar replaces the window's
            Assert.AreEqual(1, log.Attribute(10.4, 10.6, "near_side_overcast", 21.73));
            Assert.AreEqual(21.73, b.BarMs, 1e-9);
            Assert.AreEqual(S0ApplyLog.BarPose, b.BarSource);
            Assert.IsFalse(b.Over);
        }

        [TestMethod]
        public void NeighbourAndCpuDiagnosticsDoNotChangeTheTwoFrameRule()
        {
            var log = new S0ApplyLog();
            log.Applied(1, 200, 30, .7, 42);
            log.FrameLength(18);
            log.FrameLength(19);
            var r = log.Records[0];
            Assert.AreEqual(42, r.Frame);
            Assert.AreEqual(30.0, r.BeforeMs);
            Assert.AreEqual(.7, r.CpuMs);
            Assert.AreEqual(18.0, r.Ms);
            Assert.AreEqual(19.0, r.AfterMs);
            Assert.IsTrue(r.Judged);
            Assert.AreEqual(0, log.OverBar);
        }

        // GF-PKG-3 item 2: the probe's mark of a frame reaches the applied frame's flags (taken before the probe acted in that frame), once;
        // the 2-frame rule is unchanged (a marked frame over the bar still counts)
        [TestMethod]
        public void TheProbeMarkReachesTheAppliedFrameOnceAndTheRuleStays()
        {
            var log = new S0ApplyLog();
            log.Applied(1, 200, 10, .7, 42, " swap move relay");
            log.FrameLength(21.06, " swap move relay", true);
            log.FrameLength(7.56, " relay coarse_upload probe", true);
            S0ApplyLog.Record r = log.Records[0];
            Assert.AreEqual(" swap move relay probe", r.Flags);
            Assert.AreEqual(" relay coarse_upload probe", r.AfterFlags);
            Assert.IsTrue(r.Over);
            Assert.AreEqual(1, log.OverBar);
        }

        // GF-PKG-3 item 2: a ready swap waits after a hitch (the frame before longer than the floor) for at most HitchHoldMaxFrames frames
        // in a row, and while the probe's mark stands for at most ProbeHoldMaxFrames
        [TestMethod]
        public void TheSwapWaitsForACalmFrameBounded()
        {
            Assert.IsFalse(S0ApplyLog.HitchHold(Floor, 0));
            Assert.IsTrue(S0ApplyLog.HitchHold(106.1, 0));
            Assert.IsTrue(S0ApplyLog.HitchHold(106.1, S0ApplyLog.HitchHoldMaxFrames - 1));
            Assert.IsFalse(S0ApplyLog.HitchHold(106.1, S0ApplyLog.HitchHoldMaxFrames));
            // gf-pkg-5 (k20 #59: 18.58 ms before, swap frame 20.17 ms): the swap needs room for its own work under the floor
            Assert.IsTrue(S0ApplyLog.SwapHold(18.58, 0));
            Assert.IsFalse(S0ApplyLog.SwapHold(17.9, 0));
            Assert.IsFalse(S0ApplyLog.SwapHold(18.58, S0ApplyLog.HitchHoldMaxFrames), "bounded");
            Assert.IsTrue(S0ApplyLog.ProbeHold(100, 109, 0));
            Assert.IsFalse(S0ApplyLog.ProbeHold(110, 109, 0));
            Assert.IsTrue(S0ApplyLog.ProbeHold(100, int.MaxValue, S0ApplyLog.ProbeHoldMaxFrames - 1));
            Assert.IsFalse(S0ApplyLog.ProbeHold(100, int.MaxValue, S0ApplyLog.ProbeHoldMaxFrames));
            Assert.IsFalse(S0ApplyLog.ProbeHold(100, int.MinValue, 0));
        }

        // GF-PKG-4 item 2: a pending cube slice keeps off the swap's frame and the frame after it (k20 20261219-055010 #52), waits like the
        // swap after a hitch and while the probe works (both bounded), and goes in on a calm frame; the probe's lead is >= 2 frames, so a
        // swap of the frame before the mark has its frame after it free of the action
        [TestMethod]
        public void TheCoarseUploadGetsItsOwnCalmFrame()
        {
            const int swap = 500;
            Assert.IsTrue(S0ApplyLog.UploadHold(swap, swap, 16.0, 0, int.MinValue, 0), "the swap frame");
            Assert.IsTrue(S0ApplyLog.UploadHold(swap + 1, swap, 16.0, 0, int.MinValue, 0), "the frame after the swap");
            Assert.IsFalse(S0ApplyLog.UploadHold(swap + 2, swap, 16.0, 0, int.MinValue, 0), "a calm frame after them");
            Assert.IsTrue(S0ApplyLog.UploadHold(swap + 2, swap, 23.5, 0, int.MinValue, 0), "after a hitch");
            Assert.IsFalse(S0ApplyLog.UploadHold(swap + 2, swap, 23.5, S0ApplyLog.HitchHoldMaxFrames, int.MinValue, 0), "the hitch hold is bounded");
            Assert.IsTrue(S0ApplyLog.UploadHold(swap + 2, swap, 16.0, 0, int.MaxValue, 0), "while the probe works");
            Assert.IsFalse(S0ApplyLog.UploadHold(swap + 2, swap, 16.0, 0, int.MaxValue, S0ApplyLog.ProbeHoldMaxFrames), "the probe hold is bounded");
            Assert.IsFalse(S0ApplyLog.UploadHold(10, int.MinValue / 2, 16.0, 0, int.MinValue, 0), "no swap yet");
            Assert.IsTrue(S0ApplyLog.ProbeLeadFrames >= 2);
        }

        // GF-PKG-2 item 2: the applied frame keeps its own flags, the frame after it the flags its length came with; the rule is unchanged
        [TestMethod]
        public void TheFlagsOfBothFramesStayWithTheRecord()
        {
            var log = new S0ApplyLog();
            log.Applied(1, 200, 30, .7, 42, " swap move");
            log.FrameLength(23.1, " swap move");
            log.FrameLength(17.6, " relay probe");
            var r = log.Records[0];
            Assert.AreEqual(" swap move", r.Flags);
            Assert.AreEqual(" relay probe", r.AfterFlags);
            Assert.AreEqual(1, log.OverBar, "23.1 ms over the 20 ms floor");
        }

        [TestMethod]
        public void EachApplyGetsItsFramesThePoseAndTheBar()
        {
            var log = new S0ApplyLog();
            // apply 0 at t 10 s inside a pose window [9, 12]: applied frame 22 ms, after frame 21 ms
            log.Applied(10.0, 12445200.0);
            log.FrameLength(22.0);
            log.FrameLength(21.0);
            log.FrameLength(16.0);
            // apply 1 at t 20 s outside every window: applied frame 18 ms, after frame 21.5 ms (the after frame alone is over the floor)
            log.Applied(20.0, 12445260.0);
            log.FrameLength(18.0);
            log.FrameLength(21.5);
            // apply 2 at t 30 s outside: 17 / 18 ms
            log.Applied(30.0, 12445320.0);
            log.FrameLength(17.0);
            log.FrameLength(18.0);
            Assert.AreEqual(3, log.Records.Count);
            Assert.AreEqual(3, log.Applies);
            Assert.AreEqual(22.0, log.Records[0].Ms);
            Assert.AreEqual(21.0, log.Records[0].AfterMs);
            Assert.AreEqual(12445200.0, log.Records[0].Ut);
            Assert.AreEqual(S0ApplyLog.Outside, log.Records[0].Cell);
            Assert.AreEqual(Floor, log.Records[0].BarMs);
            // before the attribution every apply is outside and judged against the floor: 0 (22 > 20.83) and 1 (after 21.5) are over
            Assert.AreEqual(2, log.OverBar);
            // the pose's ordinary p99 24.6 ms: apply 0 is inside its tail, 1 and 2 stay outside with the floor
            Assert.AreEqual(1, log.Attribute(9.0, 12.0, "S0.cell.pose.flight_20km", 24.6));
            Assert.AreEqual("S0.cell.pose.flight_20km", log.Records[0].Cell);
            Assert.AreEqual(24.6, log.Records[0].BarMs);
            Assert.IsFalse(log.Records[0].Over);
            Assert.IsTrue(log.Records[1].Over, "outside: the floor and the 2-frame rule (the after frame 21.5 > 20.83)");
            Assert.IsFalse(log.Records[2].Over);
            Assert.AreEqual(1, log.OverBar);
            Assert.AreEqual(2, log.OutsideCount);
            Assert.AreEqual(0, log.Unjudged);
            // an attributed apply keeps its pose: a later window over all three takes only the two outside ones
            Assert.AreEqual(2, log.Attribute(0.0, 100.0, "S0.cell.pose.other", 30.0));
            Assert.AreEqual("S0.cell.pose.flight_20km", log.Records[0].Cell);
        }

        [TestMethod]
        public void TheBarIsTheFloorOrThePosesOrdinaryP99()
        {
            Assert.AreEqual(Floor, S0ApplyLog.BarOf(double.NaN));
            Assert.AreEqual(Floor, S0ApplyLog.BarOf(14.78), "a fast pose: never below 1 000 / 48 ms");
            Assert.AreEqual(23.11, S0ApplyLog.BarOf(23.11));
            Assert.AreEqual(Floor, S0ApplyLog.FloorMs);
            // a pose with no ordinary p99 judges against the floor
            var log = new S0ApplyLog();
            log.Applied(5.0, 0.0);
            log.FrameLength(21.0);
            log.FrameLength(16.0);
            log.Attribute(0.0, 10.0, "S0.cell.pose.x", double.NaN);
            Assert.AreEqual(Floor, log.Records[0].BarMs);
            Assert.AreEqual(1, log.OverBar);
        }

        [TestMethod]
        public void AnUnmeasuredApplyIsUnjudgedAndTheStagesAndCapacityAreKept()
        {
            var log = new S0ApplyLog();
            log.Applied(1.0, 0.0);
            Assert.AreEqual(1, log.Unjudged);
            Assert.IsFalse(log.Records[0].Over, "no frame measured yet: not over");
            log.FrameLength(40.0);
            Assert.AreEqual(1, log.Unjudged, "the after frame is still missing");
            Assert.IsTrue(log.Records[0].Over);
            // staging times, read back by span
            for (int i = 0; i < 33; i++) log.Staged(2.0 + 0.016 * i);
            var into = new List<double>();
            log.StageTimesBetween(2.0, 2.2, into);
            Assert.AreEqual(13, into.Count);
            Assert.AreEqual(33, log.Stages);
            var times = new List<double>();
            log.TimesBetween(0.5, 1.5, times);
            CollectionAssert.AreEqual(new[] { 1.0 }, times);
            // past the capacity: counted, not recorded
            for (int i = 1; i < S0ApplyLog.MaxRecords + 3; i++) log.Applied(10.0 + i, 0.0);
            Assert.AreEqual(S0ApplyLog.MaxRecords, log.Records.Count);
            Assert.AreEqual(3, log.Dropped);
            Assert.AreEqual(S0ApplyLog.MaxRecords + 3, log.Applies);
            log.Reset();
            Assert.AreEqual(0, log.Records.Count);
            Assert.AreEqual(0, log.Applies);
            Assert.AreEqual(0, log.Dropped);
            Assert.AreEqual(0, log.Stages);
        }
    }
}
