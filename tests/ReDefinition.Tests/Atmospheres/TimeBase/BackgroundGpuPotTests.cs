using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.TimeBaseTests
{
    // D-GF-49 THE ONE BACKGROUND GPU POT (BackgroundGpuPot; draft rev 4 B1-B4, check R1/R13): B from the view's own frame time (the pot's
    // spend taken off), the cap 0.5 .. 1.0 ms by the headroom, the initial build's B_init for <= 3 s, normal steps only inside the pot,
    // urgent steps borrowing at most one frame's B ahead, the window rows; and the sequencer's trace steps cut to the pot's step cap.
    [TestClass]
    public class BackgroundGpuPotTests
    {
        private const double Dt = 0.02;

        // n frames of frameMs each (no spend), the clock advancing by Dt
        private static double Feed(BackgroundGpuPot pot, double frameMs, int n, double t0 = 0.0)
        {
            double t = t0;
            for (int i = 0; i < n; i++)
            {
                t += Dt;
                pot.BeginFrame(frameMs, t);
            }
            return t;
        }

        [TestMethod]
        public void BIsTheHeadroomToTwentyMsUnderTheCapAndTheCapFollowsTheHeadroom()
        {
            // heavy pose (k20b lowest pose 19.82 ms): B = 20 - .05 - 19.82 = .13
            var pot = new BackgroundGpuPot();
            Feed(pot, 19.82, 60);
            Assert.AreEqual(0.13, pot.B, 1e-9, "heaviest pose: the headroom");
            // a view at 19 ms: headroom .95 > .5, half of it .475 < .5 -> the base cap .5
            pot = new BackgroundGpuPot();
            Feed(pot, 19.0, 60);
            Assert.AreEqual(0.5, pot.B, 1e-9, "base cap");
            // 18.5 ms: headroom 1.45 -> cap = half the headroom .725 (B rises by .01 ms per frame: 73 frames)
            pot = new BackgroundGpuPot();
            Feed(pot, 18.5, 40);
            Assert.AreEqual(0.4, pot.B, 1e-9, "B rises by RiseMsPerFrame");
            Feed(pot, 18.5, 80);
            Assert.AreEqual(0.725, pot.B, 1e-9, "cap between .5 and 1.0: half the headroom");
            // map / orbit at 135-170 fps: the high cap
            pot = new BackgroundGpuPot();
            Feed(pot, 7.0, 120);
            Assert.AreEqual(1.0, pot.B, 1e-9, "high cap");
            // B falls at once
            Feed(pot, 19.82, 4);
            Assert.AreEqual(0.13, pot.B, 1e-9, "falls at once");
            // a view below 50 fps: nothing
            pot = new BackgroundGpuPot();
            Feed(pot, 20.5, 60);
            Assert.AreEqual(0.0, pot.B, 1e-12, "no headroom, no pot");
        }

        [TestMethod]
        public void TheP95OfTheWindowDecidesNotOneFrame()
        {
            var pot = new BackgroundGpuPot();
            Feed(pot, 19.0, 60);
            // 3 slow frames of 60 stay above the p95 index (the 57th of 60): B unchanged
            Feed(pot, 25.0, 3);
            Assert.AreEqual(0.5, pot.B, 1e-9);
            // a 4th reaches the p95
            Feed(pot, 25.0, 1);
            Assert.AreEqual(0.0, pot.B, 1e-12);
        }

        [TestMethod]
        public void TheViewsOwnFrameTimeLeavesThePotsSpendOut()
        {
            // a GPU-bound view: frame = base + k x (the estimated spend of the frame before); the pot spends all of B every frame
            foreach (double k in new[] { 1.0, 2.0 })
            foreach (double baseMs in new[] { 19.5, 19.82, 15.0 })
            {
                var pot = new BackgroundGpuPot();
                double t = 0.0, spent = 0.0, frameMax = 0.0, bSum = 0.0;
                for (int i = 0; i < 1200; i++)
                {
                    t += Dt;
                    double frame = baseMs + k * spent;
                    pot.BeginFrame(frame, t);
                    Assert.IsTrue(pot.TrySpend(pot.Left(false), false));
                    spent = pot.Spent;
                    if (i >= 600)
                    {
                        frameMax = Math.Max(frameMax, frame);
                        bSum += pot.B;
                    }
                }
                double h = BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs - baseMs;
                double mean = bSum / 600;
                Console.WriteLine("base " + baseMs + " k " + k + ": B mean " + mean.ToString("0.000") + " ms (h / k " + (h / k).ToString("0.000") + "), frame max "
                                  + frameMax.ToString("0.000") + " ms");
                Assert.IsTrue(frameMax < BackgroundGpuPot.FrameTargetMs, "never below 50 fps");
                if (k == 1.0) Assert.IsTrue(frameMax <= BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs + 1e-6, "exact estimates: at or below 20 ms - m");
                if (baseMs > 19.0 && k == 1.0) Assert.AreEqual(h, mean, 1e-6, "headroom-bound, exact estimates: B = h (no halving, no duty cycle)");
                else if (baseMs > 19.0) Assert.IsTrue(mean >= 0.7 * h / k && mean <= h / k + 0.01, "headroom-bound, real cost k x the estimates: B ~ h / k");
                else Assert.IsTrue(mean >= BackgroundGpuPot.BaseCapMs - 1e-9 && mean <= BackgroundGpuPot.HighCapMs + 1e-9, "a light view: between the caps");
            }
        }

        [TestMethod]
        public void NormalStepsStayInsideThePotUrgentStepsBorrowAtMostOneFrameAhead()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.0, 60);
            Assert.AreEqual(0.5, pot.B, 1e-9);
            Assert.IsTrue(pot.TrySpend(0.3, false));
            Assert.IsFalse(pot.TrySpend(0.3, false), "a normal step never goes over the pot");
            Assert.IsTrue(pot.TrySpend(0.2, false));
            Assert.AreEqual(0.0, pot.Left(false), 1e-12);
            // urgent: one frame's B ahead
            Assert.AreEqual(0.5, pot.Left(true), 1e-9);
            Assert.IsTrue(pot.TrySpend(0.4, true));
            Assert.IsFalse(pot.TrySpend(0.2, true), "no more than one frame's B borrowed");
            // next frame: the debt .4 is paid first from this frame's B; .1 is available, an urgent step may again borrow the NEXT frame's B
            t += Dt;
            pot.BeginFrame(19.0, t);
            Assert.AreEqual(1, pot.BorrowFrames);
            Assert.AreEqual(0, pot.OverFrames);
            Assert.AreEqual(0.1, pot.Available, 1e-9);
            Assert.AreEqual(0.0, pot.Debt, 1e-12, "paid");
            Assert.AreEqual(0.6, pot.Left(true), 1e-9);
            // urgent every frame: after the first frame the realised spend per frame is B (the debt never exceeds one B)
            double total = 0.9;
            for (int i = 0; i < 50; i++)
            {
                double s = pot.Left(true);
                Assert.IsTrue(pot.TrySpend(s, true));
                total += s;
                t += Dt;
                pot.BeginFrame(19.0, t);
                Assert.IsTrue(pot.Debt <= pot.B + 1e-9);
            }
            Assert.AreEqual(0, pot.OverFrames);
            Assert.AreEqual(51 * 0.5 + 0.5, total, 1e-6, "over n frames urgent steps take n x B plus one B borrowed ahead");
        }

        [TestMethod]
        public void ChargedWorkBeyondTheBorrowLimitIsCountedAndPaidBack()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.82, 60);
            Assert.AreEqual(0.13, pot.B, 1e-9);
            // the first mix after a swap at N 512 (0.26 ms) plus a MinRows band: charged anyway
            pot.Charge(0.26 + 0.025);
            t += Dt;
            pot.BeginFrame(19.82, t);
            Assert.AreEqual(1, pot.OverFrames, "beyond the borrow limit: counted, never silent");
            Assert.AreEqual(0.0, pot.Available, 1e-12);
            Assert.AreEqual(0.285 - 0.13 - pot.B, pot.Debt, 1e-9, "the rest of the debt carries on");
            Assert.AreEqual(0.13 - pot.Debt, pot.Left(true), 1e-9, "an urgent step borrows only up to one B of total debt");
            Assert.AreEqual(0.0, pot.Left(false), 1e-12);
        }

        [TestMethod]
        public void TheReserveIsKeptForItsOwner()
        {
            var pot = new BackgroundGpuPot();
            Feed(pot, 19.0, 60);
            pot.SetReserve(0.2);
            Assert.AreEqual(0.3, pot.Left(false), 1e-9);
            Assert.AreEqual(0.5, pot.Left(false, true), 1e-9);
            Assert.AreEqual(0.125, pot.StepCapMs(false), 1e-9, "<= B / 4");
            Assert.IsTrue(pot.TrySpend(0.3, false));
            Assert.IsFalse(pot.TrySpend(0.05, false));
            Assert.IsTrue(pot.TrySpend(0.2, false, true), "the chain takes its reserve");
        }

        [TestMethod]
        public void TheInitialBuildGetsBInitForThreeSecondsOnly()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.82, 60);
            pot.StartInitial(t);
            t += Dt;
            pot.BeginFrame(19.82, t);
            Assert.IsTrue(pot.Initial);
            // min(2.31, 1000 / 45 - .05 - 19.82) = 2.31
            Assert.AreEqual(BackgroundGpuPot.InitialCapMs, pot.B, 1e-9);
            // a heavier base caps it at the 45 fps frame
            var heavy = new BackgroundGpuPot();
            double th = Feed(heavy, 21.0, 60);
            heavy.StartInitial(th);
            heavy.BeginFrame(21.0, th + Dt);
            Assert.AreEqual(1000.0 / 45.0 - 0.05 - 21.0, heavy.B, 1e-9);
            // after 3 s real: the ordinary B even if the build is not done
            t = Feed(pot, 19.82, (int)(BackgroundGpuPot.InitialRealS / Dt) + 1, t);
            Assert.IsFalse(pot.Initial);
            Assert.AreEqual(0.13, pot.B, 1e-9);
        }

        [TestMethod]
        public void TheWindowRowsGiveBAndTheRealisedMsPerFrame()
        {
            var pot = new BackgroundGpuPot();
            double t = 0.0;
            for (int i = 0; i < 200; i++)
            {
                t += Dt;
                pot.BeginFrame(19.0, t);
                pot.TrySpend(i % 2 == 0 ? 0.4 : 0.1, false);
                if (i == 150) pot.TrySpend(0.5, true);
            }
            t += Dt;
            pot.BeginFrame(19.0, t);
            // frame i is recorded at the next frame's clock (i + 2) x Dt: frames 100..199
            PotWindow w = pot.WindowOf(101 * Dt + 1e-9, t + 1e-9);
            Assert.AreEqual(100, w.Frames);
            Assert.AreEqual(1, w.BorrowFrames);
            Assert.AreEqual(0.9, w.SpentMax, 1e-9);
            Assert.AreEqual(0.4, w.SpentP95, 1e-9);
            Assert.IsTrue(w.BMin > 0.0 && w.BP95 <= BackgroundGpuPot.HighCapMs);
            Assert.AreEqual(0, pot.WindowOf(1e6, 2e6).Frames);
        }

        // the sequencer's trace steps follow the pot's step cap; the cursor covers every list entry once even when the cap changes inside a
        // round (the iteration budget stays latched); the step estimate never exceeds the cap above the floor
        [TestMethod]
        public void TraceStepsAreCutToTheCapAndTheRoundCoversEveryEntryOnce()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var seq = new RdfGridSequencer(sch, 4, 1, 2, 400000, 32);
            seq.Begin(3e8, 0);
            RdfGridStep s;
            do
            {
                s = seq.Next(i => true);
                if (s.Kind != RdfGridStepKind.Trace) seq.Dispatched(s);
            } while (s.Kind != RdfGridStepKind.Trace);
            int t3 = RdfGrid.Trajectories;
            var caps = new[] { 0.125, 0.0325, 0.01, 0.25, double.PositiveInfinity };
            var covered = new List<int>();
            int next = 0;
            for (int k = 0; k < 100000; k++)
            {
                double cap = caps[k % caps.Length];
                seq.TraceStepMaxMs = cap;
                s = seq.Next(i => true);
                Assert.AreEqual(RdfGridStepKind.Trace, s.Kind);
                Assert.AreEqual(next, s.First, "the cursor: no gap, no double");
                Assert.AreEqual(4, s.Budget, "the iteration budget stays latched");
                double est = seq.EstimateMs(s);
                double floorMs = RdfGridSequencer.MinTraceEntries * 4 * RdfGridSequencer.TraceMsPerEntryIteration;
                Assert.IsTrue(est <= Math.Max(cap, floorMs) + 1e-12, "step " + k + ": " + est + " ms over the cap " + cap);
                Assert.IsTrue(s.Count <= RdfGridSequencer.DefaultTraceSlice);
                covered.Add(s.First);
                next = s.First + s.Count;
                seq.Dispatched(s);
                if (s.RoundEnd) break;
            }
            Assert.IsTrue(next >= t3, "the round reached the active bound");
            Assert.IsTrue(covered.Count > 5, "several step sizes in one round");
            // the next round starts at 0
            s = seq.Next(i => true);
            Assert.AreEqual(0, s.First);
        }

        // the default slices put every non-trace generator step under B / 4 at B 0.5 ms and inside the lowest pose's B 0.13 ms
        [TestMethod]
        public void EveryDefaultStepFitsTheLowestPose()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var seq = new RdfGridSequencer(sch);
            double raster = seq.EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Raster });
            double init = seq.EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Init });
            double up = seq.EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Upsample });
            double regime = ReDefinition.Atmospheres.Regime.GeneratorI1Host.RegimeStepMs * ReDefinition.Atmospheres.Regime.RegimeI1Gpu.MeasuredSlices
                            / ReDefinition.Atmospheres.Regime.RegimeI1Gpu.DefaultSlices;
            Console.WriteLine("raster " + raster.ToString("0.0000") + " init " + init.ToString("0.0000") + " upsample " + up.ToString("0.0000") + " regime "
                              + regime.ToString("0.0000") + " ms");
            foreach (double ms in new[] { raster, init, up, regime })
            {
                Assert.IsTrue(ms <= 0.25 * 0.5 + 1e-12, ms + " ms > B / 4 at B 0.5");
                Assert.IsTrue(ms <= 0.13, ms + " ms > the lowest pose's B 0.13");
            }
        }
    }
}
