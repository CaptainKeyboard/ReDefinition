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
    // urgent steps borrowing at most one frame's B ahead, the window rows; and the sequencer's trace steps cut to the pot's step cap;
    // D-GF-97 the raster cost model (per-dispatch part plus work) and the raster step sized per path from the budget and the dispatch bar.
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
            // map / orbit at 135-170 fps: the high cap (rev 4 B1 clamp(h / 2, 0.5, 4.0); h 12.95 -> 4.0, reached after 400 frames of rise)
            pot = new BackgroundGpuPot();
            Feed(pot, 7.0, 420);
            Assert.AreEqual(4.0, pot.B, 1e-9, "high cap");
            // the rev 4 map view (87.6 fps at B 4.0: base 7.41 ms, h 12.54): cap 4.0
            var map = new BackgroundGpuPot();
            Feed(map, 7.41, 420);
            Assert.AreEqual(4.0, map.B, 1e-9);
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
            // 3 slow frames: the mean of 60 moves by 0.3 ms, the fall's median of 7 not (LOAD PATH; before the p95's 57th of 60): B unchanged
            Feed(pot, 25.0, 3);
            Assert.AreEqual(0.5, pot.B, 1e-9);
            // a 4th moves the median (as it reached the p95 before)
            Feed(pot, 25.0, 1);
            Assert.AreEqual(0.0, pot.B, 1e-12);
        }

        // LOAD PATH item 4 (D-GF-105; k20 132021 flight_20km clear: mean 16.25 ms, p99 21.1, guard on 940 of 1 000 frames, B 0.0015 ms, a
        // non-initial catch-up stalled): a view whose own frames have a tail above 20 ms at a mean far below it keeps the headroom its mean
        // leaves (the gate is the mean fps), the guard stays off, and with the producers spending all of B the window's mean frame stays at
        // or below 20 ms - m; a step to a heavy base still takes B down within 4 frames
        [TestMethod]
        public void AViewWithATailAboveTwentyMsKeepsTheHeadroomOfItsMean()
        {
            var pot = new BackgroundGpuPot();
            var rng = new Random(3);
            double t = 0.0, spent = 0.0, sum = 0.0, bSum = 0.0;
            int n = 0, guarded = 0;
            for (int i = 0; i < 3000; i++)
            {
                t += Dt;
                // 9 % of the frames at 21.5 ms, the rest at 15.7 ms: mean 16.2, p95 of any window above 20
                double baseMs = rng.NextDouble() < 0.09 ? 21.5 : 15.7, frame = baseMs + spent;
                pot.BeginFrame(frame, t);
                pot.TrySpend(pot.Left());
                spent = pot.Spent;
                if (i >= 1000)
                {
                    sum += frame;
                    bSum += pot.B;
                    n++;
                    if (pot.Guard) guarded++;
                }
            }
            double mean = sum / n, bMean = bSum / n;
            Console.WriteLine("frame mean " + mean.ToString("0.00") + " ms, B mean " + bMean.ToString("0.000") + " ms, guard triggers " + pot.GuardTriggers
                              + ", guard frames " + guarded + " of " + n);
            // the guard only where 4 of 7 frames in a row are slow (~0.2 % of the frames at a 9 % tail): before, 940 of 1 000 frames
            Assert.IsTrue(guarded < 0.1 * n, "the guard stays a backstop");
            Assert.IsTrue(bMean > 1.0, "the catch-up gets a budget (before: ~0)");
            Assert.IsTrue(mean <= BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs + 0.05, "the window's mean stays at 50 fps or better");
            // the heavy step: B falls within 4 frames (as the p95 of 60 did)
            Feed(pot, 20.2, 4, t);
            Assert.AreEqual(0.0, pot.B, 1e-12, "a base above 20 ms: nothing, within 4 frames");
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
                    Assert.IsTrue(pot.TrySpend(pot.Left()));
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

        // GF-BUGS-4 check F4 (rev 4 B4 / B7): no step goes beyond B, urgent or not - there is no borrowing ahead
        [TestMethod]
        public void NoStepGoesBeyondB()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.0, 60);
            Assert.AreEqual(0.5, pot.B, 1e-9);
            Assert.IsTrue(pot.TrySpend(0.3));
            Assert.IsFalse(pot.TrySpend(0.3), "a step never goes over the pot");
            Assert.IsTrue(pot.TrySpend(0.2));
            Assert.AreEqual(0.0, pot.Left(), 1e-12);
            Assert.AreEqual(0.0, pot.Left(true), 1e-12, "nor the owner's");
            // a spender taking all it may every frame: exactly B per frame, never a borrow
            // (LOAD PATH: the fed frame leaves the spend out, so its base reads 18.5 ms and B rises from 0.5 by the mean; the sum is B's)
            double total = 0.0, bTotal = 0.0;
            for (int i = 0; i < 50; i++)
            {
                t += Dt;
                pot.BeginFrame(19.0, t);
                double s = pot.Left();
                Assert.IsTrue(pot.TrySpend(s));
                Assert.IsTrue(pot.Spent <= pot.B + 1e-12);
                total += s;
                bTotal += pot.B;
            }
            Assert.AreEqual(bTotal, total, 1e-6, "exactly B per frame");
            Assert.AreEqual(0, pot.BorrowFrames);
            Assert.AreEqual(0, pot.OverFrames);
            // the lowest pose (k20b 19.82 ms, h .13 = B): an urgent generator plus the tier can not put the frame over 20 ms - m
            var low = new BackgroundGpuPot();
            double tl = Feed(low, 19.82, 60);
            for (int i = 0; i < 100; i++)
            {
                double frame = 19.82 + low.Spent;
                tl += Dt;
                low.BeginFrame(frame, tl);
                low.TrySpend(low.Left());
                low.TrySpend(0.095);
                Assert.IsTrue(19.82 + low.Spent <= BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs + 1e-9);
            }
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
            Assert.AreEqual(1, pot.OverFrames, "beyond B: counted, never silent");
            Assert.AreEqual(1, pot.BorrowFrames);
            Assert.AreEqual(0.0, pot.Available, 1e-12);
            Assert.AreEqual(0.285 - 0.13 - pot.B, pot.Debt, 1e-9, "the rest of the debt carries on");
            Assert.AreEqual(0.0, pot.Left(), 1e-12, "the others wait for the debt");
            // priority 1 is not starved by the debt (check F1): its reserve stands
            pot.SetReserve(0.05);
            Assert.AreEqual(0.05, pot.Reserve, 1e-12);
            Assert.AreEqual(0.05, pot.Left(true), 1e-9);
            Assert.AreEqual(0.0, pot.Left(), 1e-12);
            // the debt is paid down: by B less the reserve per frame at least
            for (int i = 0; i < 3; i++)
            {
                t += Dt;
                pot.BeginFrame(19.82, t);
            }
            Assert.AreEqual(0.0, pot.Debt, 1e-12);
            Assert.AreEqual(0.13, pot.Available, 1e-9);
        }

        [TestMethod]
        public void TheReserveIsKeptForItsOwner()
        {
            var pot = new BackgroundGpuPot();
            Feed(pot, 19.0, 60);
            pot.SetReserve(0.2);
            Assert.AreEqual(0.3, pot.Left(), 1e-9);
            Assert.AreEqual(0.5, pot.Left(true), 1e-9);
            Assert.AreEqual(0.125, pot.StepCapMs(), 1e-9, "<= B / 4");
            Assert.AreEqual(0.3, pot.ShareMs(), 1e-9);
            Assert.IsTrue(pot.TrySpend(0.3));
            Assert.IsFalse(pot.TrySpend(0.05));
            Assert.IsTrue(pot.TrySpend(0.2, true), "the chain takes its reserve");
            // the reserve is at most MaxReserveShare of B
            pot.SetReserve(10.0);
            Assert.AreEqual(BackgroundGpuPot.MaxReserveShare * 0.5, pot.Reserve, 1e-12);
            // what the chain needs: one band while it bakes plus its mix while the pair moves, when the mix fits the reserve
            Assert.AreEqual(0.36, BackgroundGpuPot.ChainReserveMs(0.5, true, true, 0.26, 0.1, 0.0), 1e-12, "B .5: mix + band");
            Assert.AreEqual(0.1, BackgroundGpuPot.ChainReserveMs(0.5, true, false, 0.26, 0.1, 0.0), 1e-12, "no mix wanted");
            Assert.AreEqual(0.0975, BackgroundGpuPot.ChainReserveMs(0.13, true, true, 0.26, 0.1, 0.0), 1e-12, "lowest pose: the mix does not fit");
            Assert.AreEqual(0.2, BackgroundGpuPot.ChainReserveMs(0.5, false, false, 0.26, 0.1, 0.2), 1e-12, "at least the last spend");
            Assert.AreEqual(0.0, BackgroundGpuPot.ChainReserveMs(0.5, false, false, 0.26, 0.1, 0.0), 1e-12, "idle");
        }

        // GF-BUGS-4 check F1: under warp the generator is urgent every frame and takes all it may; the chain (priority 1, rev 4 B5) runs after
        // it in the tick and must still get its reserve every frame (mix + one band at B .5), and no frame goes beyond B
        [TestMethod]
        public void UnderSustainedUrgencyTheChainGetsItsReserve()
        {
            foreach (double baseMs in new[] { 19.0, 19.5 })
            {
                var pot = new BackgroundGpuPot();
                double t = Feed(pot, baseMs, 120);
                double chainLast = 0.0, frameMax = 0.0;
                bool mixed = false;
                int mixes = 0;
                for (int i = 0; i < 100; i++)
                {
                    double frame = baseMs + pot.Spent;
                    frameMax = Math.Max(frameMax, frame);
                    t += Dt;
                    pot.BeginFrame(frame, t);
                    // the host: the reserve first (the chain bakes and mixes every frame under warp, MixMs .26 at N 512)
                    pot.SetReserve(BackgroundGpuPot.ChainReserveMs(pot.B, true, i == 0 || mixed, 0.26, 0.1, chainLast));
                    // the urgent generator: every step it may (B / 4 steps), then the warp tier's slice
                    double cap;
                    while ((cap = pot.StepCapMs()) > 1e-9) Assert.IsTrue(pot.TrySpend(cap));
                    pot.TrySpend(0.095);
                    // the chain: its budget, the mix when the budget holds it, the bake's bands in the rest; charged after its run
                    double budget = pot.Left(true);
                    Assert.IsTrue(budget >= pot.Reserve - 1e-9, "frame " + i + ": the chain gets its reserve " + pot.Reserve + " (got " + budget + ")");
                    mixed = budget >= 0.26;
                    if (mixed) mixes++;
                    double spent = (mixed ? 0.26 : 0.0) + Math.Max(0.025, Math.Floor(Math.Max(0.0, budget - (mixed ? 0.26 : 0.0)) / 0.1 + 1e-9) * 0.1);
                    spent = Math.Min(spent, Math.Max(budget, 0.025));
                    pot.Charge(spent);
                    chainLast = spent;
                    Assert.IsTrue(pot.Spent <= pot.B + 0.025 + 1e-9, "frame " + i + ": spent " + pot.Spent + " > B " + pot.B);
                }
                Console.WriteLine("base " + baseMs + ": B " + pot.B.ToString("0.000") + ", reserve " + pot.Reserve.ToString("0.000") + ", mixes " + mixes + " / 100, frame max "
                                  + frameMax.ToString("0.000"));
                if (pot.B >= 0.36 / BackgroundGpuPot.MaxReserveShare - 1e-9) Assert.AreEqual(100, mixes, "B >= .48: the mix runs every frame");
                Assert.IsTrue(frameMax <= BackgroundGpuPot.FrameTargetMs, "50 fps");
                Assert.AreEqual(0, pot.OverFrames, "no frame beyond B");
            }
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
                pot.TrySpend(i % 2 == 0 ? 0.4 : 0.1);
                // the first mix after a swap: charged beyond what the frame had
                if (i == 150) pot.Charge(0.5);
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
            var seq = new RdfGridSequencer(sch, 1, 2, 400000, 32);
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
                Assert.IsTrue(est <= Math.Max(cap, RdfGridSequencer.MinTraceStepMs) + 1e-12, "step " + k + ": " + est + " ms over the cap " + cap);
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

        // the default slices put every init / upsample / regime step under B / 4 at B 0.5 ms and inside the lowest pose's B 0.13 ms. A raster
        // step that does not fit what a frame has left WAITS (D-GF-98 (5)): the host defers it, dispatches nothing over the cap, and takes it
        // in a frame that has room; its smallest step is the measured fixed part (0.133 ms)
        [TestMethod]
        public void EveryDefaultStepFitsTheLowestPose()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var seq = new RdfGridSequencer(sch);
            double raster = seq.EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Raster, Count = 1 });
            double init = seq.EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Init });
            double up = seq.EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Upsample });
            double regime = ReDefinition.Atmospheres.Regime.GeneratorI1Host.RegimeStepMs * ReDefinition.Atmospheres.Regime.RegimeI1Gpu.MeasuredSlices
                            / ReDefinition.Atmospheres.Regime.RegimeI1Gpu.DefaultSlices;
            Console.WriteLine("raster " + raster.ToString("0.0000") + " init " + init.ToString("0.0000") + " upsample " + up.ToString("0.0000") + " regime "
                              + regime.ToString("0.0000") + " ms");
            // the raster: at the lowest pose's B nothing is dispatched (deferred, the frame ends), in the next frame with room the step goes
            var core = new RdfGridHostCore(new RdfGridSequencer(sch), P19RdfTests.Kerbin(), null);
            var w = new RdfSliceWork { Any = true, Buffer = 0, KeyUt = 3e8, Count = 1 };
            // joint1 (A3 H5): the raster's first step uploads its pack, booked with it (RdfGridHostCore.StepMs)
            double upload = RdfGridHostCore.UploadMs(new RdfGridStep { Kind = RdfGridStepKind.Raster, Count = 1, UploadPack = true });
            Console.WriteLine("raster pack upload " + upload.ToString("0.0000") + " ms");
            RdfGridStep held = core.Next(w, 0.13);
            bool fits = raster + upload <= 0.13;
            Assert.AreEqual(!fits, core.Deferred, "a raster step above the frame's room waits, one inside it goes");
            if (!fits) Assert.AreEqual(RdfGridStepKind.None, held.Kind, "nothing dispatched over the cap");
            else Assert.IsTrue(core.StepMs(held) <= 0.13 + 1e-12);
            if (fits) core.Dispatched(held);
            RdfGridStep next = core.Next(w, 0.5);
            Assert.IsFalse(core.Deferred);
            Assert.AreEqual(RdfGridStepKind.Raster, next.Kind, "the next frame with room takes it");
            Assert.IsTrue(core.StepMs(next) <= 0.5 + 1e-12);
            foreach (double ms in new[] { init, up, regime })
            {
                Assert.IsTrue(ms <= 0.25 * 0.5 + 1e-12, ms + " ms > B / 4 at B 0.5");
                Assert.IsTrue(ms <= 0.13, ms + " ms > the lowest pose's B 0.13");
            }
            // the trace floor (check F5): 0.025 ms at every iteration budget, inside the lowest pose's B
            Assert.IsTrue(RdfGridSequencer.MinTraceStepMs <= 0.13);
        }

        // GF-BUGS-4 check F5: the trace floor is in estimated ms, so a tail round (iteration budget 32) floors at ~0.025 ms, not 0.20 ms, and
        // the host's floor (<= the generator's share of B) keeps a step inside a small B instead of stalling the keyframe
        [TestMethod]
        public void TheTraceFloorIsInMsAndFitsASmallB()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var seq = new RdfGridSequencer(sch);
            seq.Begin(3e8, 0);
            RdfGridStep s;
            do
            {
                s = seq.Next(i => true);
                if (s.Kind != RdfGridStepKind.Trace) seq.Dispatched(s);
            } while (s.Kind != RdfGridStepKind.Trace);
            // a tail round: 10 000 active -> budget min(32, 400 000 / 10 000) = 32
            seq.Observed(RdfGrid.Trajectories - 10000);
            seq.TraceStepMaxMs = 0.01;
            s = seq.Next(i => true);
            Assert.AreEqual(32, s.Budget, "a tail round");
            double est = seq.EstimateMs(s);
            Console.WriteLine("tail round floor: " + s.Count + " entries, " + est.ToString("0.00000") + " ms (entries floor 4 500 gave "
                              + (4500 * 32 * RdfGridSequencer.TraceMsPerEntryIteration).ToString("0.000") + " ms)");
            Assert.IsTrue(est <= RdfGridSequencer.MinTraceStepMs + 1e-12 && est >= 0.9 * RdfGridSequencer.MinTraceStepMs);
            Assert.AreEqual(523, s.Count);
            // a B below the floor (here 0.01 ms for the generator): the floor follows it, the step fits, the keyframe moves on
            seq.TraceStepFloorMs = 0.005;
            seq.TraceStepMaxMs = 0.001;
            s = seq.Next(i => true);
            Assert.AreEqual(104, s.Count);
            Assert.IsTrue(seq.EstimateMs(s) <= 0.005 + 1e-12);
            seq.TraceStepFloorMs = 0.0;
            seq.TraceStepMaxMs = 0.0;
            s = seq.Next(i => true);
            Assert.AreEqual(1, s.Count, "at least one entry");
            // budget 4 (a full round): the floor's entries ~4 185 (D-GF-98's highest measured trace rate), near rev 4 B4's 4 500
            Assert.AreEqual(4185, new RdfGridSequencer(sch).TraceFloorEntries(4));
        }

        // GF-BUGS-4 check F2: the generator's step limit never caps the spend below B (rev 4 B1 cap 4.0 ms at the smallest steps)
        [TestMethod]
        public void TheStepLimitFollowsB()
        {
            foreach (double b in new[] { 0.13, 0.5, 1.0, 4.0 })
            {
                int n = ReDefinition.Atmospheres.Regime.GeneratorI1Host.MaxStepsFor(b);
                Assert.IsTrue(n * RdfGridSequencer.MinTraceStepMs >= b - 1e-9, "B " + b + ": " + n + " steps");
                Assert.IsTrue(n >= ReDefinition.Atmospheres.Regime.GeneratorI1Host.MaxStepsPerFrame);
            }
            Assert.AreEqual(ReDefinition.Atmospheres.Regime.GeneratorI1Host.MaxStepsPerFrame, ReDefinition.Atmospheres.Regime.GeneratorI1Host.MaxStepsFor(0.0));
            // the smallest raster steps (one item, ~0.13 ms) at B 4.0: enough of them fit the limit
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            double raster = new RdfGridSequencer(sch).EstimateMs(new RdfGridStep { Kind = RdfGridStepKind.Raster, Count = 1 });
            Assert.IsTrue(ReDefinition.Atmospheres.Regime.GeneratorI1Host.MaxStepsFor(4.0) * raster >= 4.0);
        }

        // D-GF-97 / D-GF-98 THE RASTER COST MODEL against every measured point: per raster max(W, n x d) (work-bound 3-6 steps, one partial
        // wave per dispatch at 24) and per step the least-squares maximum oMax + WMax x share; the old model (0.37 x 6 / slices) took slicing
        // as free and put 24 slices at 0.0925 ms per step and 2.22 ms per raster against the measured 3.78
        [TestMethod]
        public void TheRasterCostModelMeetsEveryMeasuredPoint()
        {
            // every measured mean within its own spread: the 3-6 step points within 4.5 % of W, the 24-step point exactly
            for (int i = 0; i < RdfGridSequencer.RasterMeanSteps.Length; i++)
            {
                double model = RdfGridSequencer.RasterMs(RdfGridSequencer.RasterMeanSteps[i]), measured = RdfGridSequencer.RasterMeanMs[i];
                Console.WriteLine(RdfGridSequencer.RasterMeanSteps[i] + " steps: measured " + measured + " model " + model.ToString("0.000"));
                Assert.IsTrue(Math.Abs(model - measured) <= 0.045 * measured, RdfGridSequencer.RasterMeanSteps[i] + " steps");
            }
            Assert.AreEqual(1.994, RdfGridSequencer.RasterWorkMs, 1e-3);
            Assert.AreEqual(3.782 / 24, RdfGridSequencer.RasterDispatchMs, 1e-12);
            // NO GAIN CLAIMED where none was measured: 3, 4 and 6 steps cost the same raster (W); only past ~12.7 steps the waves add up
            Assert.AreEqual(RdfGridSequencer.RasterMs(3), RdfGridSequencer.RasterMs(6), 1e-12);
            Assert.AreEqual(RdfGridSequencer.RasterWorkMs, RdfGridSequencer.RasterMs(12), 1e-12);
            Assert.IsTrue(RdfGridSequencer.RasterMs(13) > RdfGridSequencer.RasterWorkMs);
            for (int n = 1; n < 96; n++) Assert.IsTrue(RdfGridSequencer.RasterMs(n) <= RdfGridSequencer.RasterMs(n + 1));
            // the step maximum: the least-squares line through the four measured raster maxima (0.127 + 2.137 x share), each within 0.02 ms
            Assert.AreEqual(0.127, RdfGridSequencer.RasterDispatchMaxMs, 1e-3);
            Assert.AreEqual(2.137, RdfGridSequencer.RasterWorkMaxMs, 1e-3);
            int items = RdfRasterRing.Items;
            for (int i = 0; i < RdfGridSequencer.RasterMaxShare.Length; i++)
                Assert.AreEqual(RdfGridSequencer.RasterMaxMs[i], RdfGridSequencer.RasterDispatchMaxMs + RdfGridSequencer.RasterWorkMaxMs * RdfGridSequencer.RasterMaxShare[i], 0.02);
            // the per-dispatch maximum is above the per-dispatch mean (the estimate is a maximum) over the measured range 3-24 steps
            foreach (int n in new[] { 3, 4, 6, 24 })
                Assert.IsTrue(RdfGridSequencer.RasterStepMs(items / n) >= RdfGridSequencer.RasterMs(n) / n, n + " dispatches");
            Assert.AreEqual(0, RdfGridSequencer.RasterItemsWithin(RdfGridSequencer.RasterDispatchMaxMs), "the fixed part alone fits no item");
            Assert.AreEqual(items, RdfGridSequencer.RasterItemsWithin(double.PositiveInfinity));
            foreach (double ms in new[] { 0.14, 0.2, 0.375, 0.5, 1.0 })
            {
                int fit = RdfGridSequencer.RasterItemsWithin(ms);
                Assert.IsTrue(RdfGridSequencer.RasterStepMs(fit) <= ms + 1e-12 && (fit == items || RdfGridSequencer.RasterStepMs(fit + 1) > ms), ms + " ms");
            }
        }

        // D-GF-97 / D-GF-98 ONE STEP RULE ON EVERY PATH (no fixed count): every step is as large as the caller's ms and the SIZING TARGET
        // (the 0.5 ms bar / the measured spread of the repeated maxima, per kind) allow, the rest of a raster cut into the fewest equal steps.
        // Players and the initial build (B_init 2.31 ms): the target decides (8 steps; the cost is flat to ~12.7); a steady frame: what the
        // pot has left; nothing fits below the fixed part (the host defers). The trace slice: its mean measured rate within bar / spread.
        [TestMethod]
        public void TheRasterStepFollowsTheBudgetAndTheDispatchBar()
        {
            Console.WriteLine("raster spread " + RdfGridSequencer.RasterSpread.ToString("0.0000") + ", target " + RdfGridSequencer.RasterStepTargetMs.ToString("0.0000")
                              + " ms; trace spread " + RdfGridSequencer.TraceSpread.ToString("0.0000") + ", mean rate " + RdfGridSequencer.TraceRateMeanMs.ToString("0.0000e0")
                              + ", highest " + RdfGridSequencer.TraceMsPerEntryIteration.ToString("0.0000e0"));
            Assert.AreEqual(0.4803 / 0.3932, RdfGridSequencer.RasterSpread, 1e-9);
            Assert.AreEqual(0.5 / RdfGridSequencer.RasterSpread, RdfGridSequencer.RasterStepTargetMs, 1e-12);
            int cold = RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity);
            Assert.AreEqual(cold, RdfGridSequencer.RasterDispatchesWithin(BackgroundGpuPot.InitialCapMs), "the initial build: the target decides");
            Assert.AreEqual(8, cold, "8 steps within bar / spread by the measured maxima");
            Assert.IsTrue(RdfGridSequencer.RasterStepMs((RdfRasterRing.Items + cold - 1) / cold) <= RdfGridSequencer.RasterStepTargetMs);
            Assert.IsTrue(RdfGridSequencer.RasterStepMs((RdfRasterRing.Items + cold - 2) / (cold - 1)) > RdfGridSequencer.RasterStepTargetMs, "one fewer breaks the target");
            Assert.AreEqual(RdfGridSequencer.RasterMs(6), RdfGridSequencer.RasterMs(cold), 1e-12, "8 steps cost what 6 cost (work-bound)");
            // the trace slice: the mean measured rate at 4 iterations within bar / spread, one entry more would not be; at the highest
            // measured rate the full slice stays under the bar
            int sl = RdfGridSequencer.DefaultTraceSlice;
            double target = RdfGridSequencer.DispatchBarMs / RdfGridSequencer.TraceSpread;
            Assert.IsTrue(sl * 4 * RdfGridSequencer.TraceRateMeanMs <= target);
            Assert.IsTrue((sl + 1) * 4 * RdfGridSequencer.TraceRateMeanMs > target);
            double atHighest = sl * 4 * RdfGridSequencer.TraceMsPerEntryIteration;
            Console.WriteLine("trace slice " + sl + ": " + atHighest.ToString("0.0000") + " ms at the highest measured rate");
            Assert.IsTrue(atHighest < RdfGridSequencer.DispatchBarMs);
            double perRaster = RdfGridSequencer.RasterMs(cold);
            // steady frames: the step shrinks with what is left, the raster takes more dispatches; below the fixed part nothing fits
            Assert.AreEqual(9, RdfGridSequencer.RasterDispatchesWithin(0.375));
            Assert.IsTrue(RdfGridSequencer.RasterDispatchesWithin(0.2) > RdfGridSequencer.RasterDispatchesWithin(0.375));
            Assert.AreEqual(0, RdfGridSequencer.RasterDispatchesWithin(0.12));
            Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "dispatches per raster / mean ms per raster: cold {0} / {1:0.000}; B-left 0.375: {2} / {3:0.000}; 0.2: {4} / {5:0.000}; old 24 slices {6:0.000}",
                cold, perRaster, RdfGridSequencer.RasterDispatchesWithin(0.375), RdfGridSequencer.RasterMs(RdfGridSequencer.RasterDispatchesWithin(0.375)),
                RdfGridSequencer.RasterDispatchesWithin(0.2), RdfGridSequencer.RasterMs(RdfGridSequencer.RasterDispatchesWithin(0.2)), RdfGridSequencer.RasterMs(24)));

            // the sequencer: a whole cold raster in `cold` equal steps; a steady frame's cap cuts the step; a cap below the fixed part gives one
            // item, which the host defers (its estimate is above the cap); the cursor covers every item once whatever the caps
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var core = new RdfGridHostCore(new RdfGridSequencer(sch), P19RdfTests.Kerbin(), null);
            var w = new RdfSliceWork { Any = true, Buffer = 0, KeyUt = 3e8, Count = 1 };
            var caps = new[] { double.PositiveInfinity, 0.375, 0.05, 0.13, 2.31, 0.2 };
            int next = 0, steps = 0, deferred = 0;
            long index = long.MinValue;
            for (int k = 0; k < 10000; k++)
            {
                double cap = caps[k % caps.Length];
                RdfGridStep s = core.Next(w, cap);
                if (core.Deferred)
                {
                    deferred++;
                    // joint1 (A3 H5): a step that uploads its pack needs room for the upload too (RdfGridHostCore.StepMs)
                    Assert.IsTrue(cap < RdfGridSequencer.RasterStepMs(1) + RdfGridHostCore.UploadMs(new RdfGridStep { Kind = RdfGridStepKind.Raster, UploadPack = true }));
                    continue;
                }
                Assert.AreEqual(RdfGridStepKind.Raster, s.Kind);
                if (index == long.MinValue) index = s.RasterIndex;
                if (s.RasterIndex != index) break;
                Assert.AreEqual(next, s.First, "the cursor: no gap, no double");
                Assert.IsTrue(core.Sequencer.EstimateMs(s) <= Math.Min(cap, RdfGridSequencer.DispatchBarMs) + 1e-12);
                Assert.IsTrue(core.StepMs(s) <= cap + 1e-12, "the step with its upload fits the cap");
                next = s.First + s.Count;
                steps++;
                core.Dispatched(s);
            }
            Assert.AreEqual(RdfRasterRing.Items, next, "the raster's items once");
            Assert.IsTrue(core.Sequencer.Ring.Ready(index));
            Assert.IsTrue(deferred > 0 && steps > cold);
        }

        // GF-BUGS-4 check F3 (rev 4 B1 guard): the REAL p95 above 20 ms (producers costing more than their estimates) -> B = 0 for 60 frames,
        // counted; not while initial-build frames are in the window
        [TestMethod]
        public void TheGuardStopsTheProducersForAWindow()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.0, 60);
            Assert.AreEqual(0.5, pot.B, 1e-9);
            // 4 frames whose real time is 20.3 ms with .5 ms booked: base 19.8 (B would stay > 0), raw 20.3 > 20
            for (int i = 0; i < 4; i++)
            {
                pot.TrySpend(pot.Left());
                t += Dt;
                pot.BeginFrame(19.3 + 2.0 * pot.Spent, t);
            }
            Assert.IsTrue(pot.Guard);
            Assert.AreEqual(1, pot.GuardTriggers);
            Assert.AreEqual(0.0, pot.B, 1e-12);
            Assert.AreEqual(0.0, pot.Left(true), 1e-12, "only the chain's named exceptions (Charge) run");
            Assert.AreEqual(0.0, pot.StartBudgetMs(), 1e-12);
            // B = 0 for the guard's Window frames, then the ordinary rise
            int guarded = 1;
            for (int i = 0; i < 100; i++)
            {
                t += Dt;
                pot.BeginFrame(19.0, t);
                if (pot.Guard) guarded++;
                else break;
                Assert.AreEqual(0.0, pot.B, 1e-12);
            }
            Assert.AreEqual(BackgroundGpuPot.Window, guarded);
            Assert.AreEqual(BackgroundGpuPot.RiseMsPerFrame, pot.B, 1e-12, "B rises again from 0");
            Assert.AreEqual(1, pot.GuardTriggers);
            // an initial build aims at 45 fps: its frames above 20 ms do not trigger the guard, nor while they are in the window
            var init = new BackgroundGpuPot();
            double ti = Feed(init, 19.82, 60);
            init.StartInitial(ti);
            for (int i = 0; i < 300; i++)
            {
                ti += Dt;
                init.BeginFrame(19.82 + init.Spent, ti);
                init.TrySpend(init.Left());
            }
            Assert.AreEqual(0, init.GuardTriggers);
            Assert.IsFalse(init.Initial);
        }

        // AUDIT 2026-12-21 H2: a body's first load is an I3 window from its first start frame (StartFirstLoad at the bind), not only from
        // the initial build (StartInitial, when the generator's staged start completes seconds later). Its start frames aim at 45 fps and
        // their GPU share stays in the frame time (NoteStart takes only the main thread's ms off): the guard must not fire in them, nor in
        // the gap up to StartInitial past the 3 s allowance, nor for Window frames after; a guard running from the scene's load is dropped
        [TestMethod]
        public void TheGuardDoesNotFireInsideAFirstLoad()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.82, 60);
            // the scene's own load left the guard running
            t = Feed(pot, 20.5, 4, t);
            Assert.IsTrue(pot.Guard);
            long triggers = pot.GuardTriggers;
            pot.StartFirstLoad(t);
            Assert.IsFalse(pot.Guard, "a guard from before the first load is dropped");
            Assert.IsTrue(pot.FirstLoadOpen);
            double firstLoadStart = t;
            // 4 s of start frames: up to 2 ms of main-thread start work taken off, 1 ms of upload GPU left in each real frame (raw 20.82 > 20)
            for (int i = 0; i < 200; i++)
            {
                double start = Math.Min(2.0, pot.StartBudgetMs());
                pot.NoteStart(start);
                pot.TrySpend(pot.Left());
                t += Dt;
                pot.BeginFrame(19.82 + start + 1.0 + pot.Spent, t);
                Assert.IsFalse(pot.Guard, "frame " + i + " of the first load");
                Assert.IsTrue(!pot.FirstLoad || pot.FrameHeadroomMs > 0.0, "the starts keep their 45 fps budget, frame " + i);
            }
            Assert.IsFalse(pot.FirstLoad, "the 45 fps allowance itself ends after 3 s");
            Assert.IsTrue(pot.FirstLoadOpen, "the guard stays off until the initial build takes over");
            // the generator's start completes: the initial build takes over without a gap
            pot.StartInitial(t);
            Assert.IsFalse(pot.FirstLoadOpen);
            // 3 s of initial build (150 frames) and most of the Window frames after it
            for (int i = 0; i < 150 + BackgroundGpuPot.Window - 10; i++)
            {
                pot.TrySpend(pot.Left());
                t += Dt;
                pot.BeginFrame(19.82 + 1.0 + pot.Spent, t);
                Assert.IsFalse(pot.Guard, "initial build and its window, frame " + i);
            }
            Assert.AreEqual(triggers, pot.GuardTriggers, "no trigger from the first load to the end of the initial window");
            PotWindow w = pot.WindowOf(firstLoadStart + 0.5 * Dt, firstLoadStart + 200.5 * Dt);
            Assert.AreEqual(200, w.FirstLoadFrames);
            Assert.AreEqual(0, w.FirstLoadGuardFrames);
            // past the window a real overload (no I3 event) still triggers the guard
            Feed(pot, 21.0, 20, t);
            Assert.IsTrue(pot.Guard);
            Assert.AreEqual(triggers + 1, pot.GuardTriggers);
            // a first load that leads to no initial build (the generator refused) ends by EndFirstLoad: the guard is back after Window frames
            var refused = new BackgroundGpuPot();
            double tr = Feed(refused, 19.82, 60);
            refused.StartFirstLoad(tr);
            tr = Feed(refused, 21.0, 20, tr);
            Assert.IsFalse(refused.Guard);
            refused.EndFirstLoad();
            tr = Feed(refused, 21.0, BackgroundGpuPot.Window - 1, tr);
            Assert.IsFalse(refused.Guard, "Window frames after the first load");
            Feed(refused, 21.0, 1, tr);
            Assert.IsTrue(refused.Guard);
        }

        // GF-BUGS-4 check F7: the staged starts' ms are taken off the frame time the pot reads, so start frames do not poison the p95 (and so
        // B_init) right when the initial build begins
        [TestMethod]
        public void StartFramesDoNotPoisonTheP95()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.82, 60);
            // 23 start frames of 8 ms each (the old fixed start budget) in a heavy view
            for (int i = 0; i < 23; i++)
            {
                pot.NoteStart(8.0);
                t += Dt;
                pot.BeginFrame(19.82 + 8.0, t);
            }
            Assert.AreEqual(0.13, pot.B, 1e-9, "the view's own headroom, not 19.82 + 8");
            Assert.AreEqual(0, pot.GuardTriggers);
            pot.StartInitial(t);
            t += Dt;
            pot.BeginFrame(19.82, t);
            Assert.AreEqual(BackgroundGpuPot.InitialCapMs, pot.B, 1e-9, "B_init at once");
        }

        // SAV-1 item 0 (a) THE POT-IDLE PROBE SWITCH: while Idle no producer but the reserve's owner gets any of B (priority 1, rev 4 B5,
        // runs as always); B itself, the guard and the headroom rows are unchanged; the window rows count the idle frames; off again, the
        // others spend as before
        [TestMethod]
        public void AnIdlePotLeavesOnlyTheChainsReserve()
        {
            var pot = new BackgroundGpuPot();
            double t = Feed(pot, 19.0, 60);
            Assert.AreEqual(0.5, pot.B, 1e-9);
            pot.Idle = true;
            t += Dt;
            pot.BeginFrame(19.0, t);
            pot.SetReserve(0.2);
            Assert.AreEqual(0.5, pot.B, 1e-9, "B unchanged");
            Assert.AreEqual(0.0, pot.Left(), 1e-12, "the generator / tier get nothing");
            Assert.AreEqual(0.0, pot.ShareMs(), 1e-12);
            Assert.AreEqual(0.0, pot.StepCapMs(), 1e-12);
            Assert.IsFalse(pot.TrySpend(0.01), "no step of another producer");
            Assert.AreEqual(0.2, pot.Left(true), 1e-12, "the chain keeps its reserve");
            Assert.IsTrue(pot.TrySpend(0.2, true));
            pot.Charge(0.05);
            Assert.AreEqual(0.25, pot.Spent, 1e-12, "the named exceptions are booked as always");
            double idleStart = t;
            for (int i = 0; i < 9; i++)
            {
                t += Dt;
                pot.BeginFrame(19.0, t);
            }
            PotWindow w = pot.WindowOf(idleStart + 0.5 * Dt, t);
            Assert.AreEqual(9, w.Frames);
            Assert.AreEqual(9, w.IdleFrames, "every frame closed while idle is flagged");
            pot.Idle = false;
            t += Dt;
            pot.BeginFrame(19.0, t);
            Assert.IsTrue(pot.Left() > 0.0, "off again: the others spend");
            double offStart = t;
            t += Dt;
            pot.BeginFrame(19.0, t);
            Assert.AreEqual(0, pot.WindowOf(offStart + 0.5 * Dt, t).IdleFrames);
        }
    }
}
