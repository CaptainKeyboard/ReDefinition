using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // D-GF-28: the chain's clock (FieldChainClock) on a simulated feed (a bake takes a fixed number of frames; the source holds keyframes
    // up to a UT) and the lift union (FieldTerrainChain.BakeLift over two states bounds every mix of the pair, FieldChainMix).
    [TestClass]
    public class FieldChainClockTests
    {
        // the game's numbers at N 256 on Kerbin: a quarter level-0 texel at 30 m/s
        private const double MinWindowS = 0.25 * (0.5 * Math.PI * 600000.0 / 256) / 30.0;

        private sealed class Run
        {
            internal int Frames, Jumps, Swaps;
            internal double MaxStepW, MaxLagS, MaxShownAheadS, MinSpanS, MeanDt;
        }

        // fps frames per real s at a warp rate; bakeFrames per bake; the source holds keyframes up to floor(ut / step) x step (step 0: any
        // UT); the UT starts at 1e6 s; frameScale(k) the k-th frame's length over 1 / fps (null: 1)
        private static Run Simulate(double rate, int bakeFrames, double seconds, double fps = 60.0, double sourceStepS = 0.0, double settleS = 5.0,
            Func<int, double> frameScale = null)
        {
            var c = new FieldChainClock(MinWindowS);
            double ut = 1e6, dtSum = 0.0;
            int left = -1;
            double bakeUt = double.NaN;
            var r = new Run();
            int settle = (int)(settleS * fps), frames = (int)(seconds * fps);
            for (int k = 0; k < settle + frames; k++)
            {
                // the feed's BakeGameS: the bake's frames at this frame's length
                double dt = (frameScale != null ? frameScale(k) : 1.0) / fps, d = bakeFrames * dt * rate;
                if (k >= settle) dtSum += dt;
                ut += rate * dt;
                c.Frame(ut, d);
                double target;
                if (left < 0 && c.WantsBake(ut, d, out target))
                {
                    // the source's newest keyframe (behind the UT, as the warp tier's newest state)
                    double tb = sourceStepS > 0.0 ? Math.Floor(ut / sourceStepS) * sourceStepS : double.PositiveInfinity;
                    double t = Math.Min(target, tb);
                    if (c.CanStart(t))
                    {
                        bakeUt = t;
                        left = bakeFrames;
                    }
                }
                if (left > 0) left--;
                if (left == 0 && c.CanSwap(bakeUt))
                {
                    c.Swapped(bakeUt, ut);
                    left = -1;
                }
                if (k == settle)
                {
                    c.ResetRows();
                    r.Jumps = c.Jumps;
                    r.Swaps = c.Swaps;
                }
                if (k >= settle && c.HasFront)
                {
                    r.MaxLagS = Math.Max(r.MaxLagS, c.LagS(ut));
                    r.MaxShownAheadS = Math.Max(r.MaxShownAheadS, -c.LagS(ut));
                }
            }
            r.Frames = frames;
            r.Jumps = c.Jumps - r.Jumps;
            r.Swaps = c.Swaps - r.Swaps;
            r.MaxStepW = c.MaxStepW;
            r.MinSpanS = c.MinSpanS;
            r.MeanDt = dtSum / Math.Max(1, frames);
            return r;
        }

        // S0Probe's D-GF-31 row: the shortest span over the game seconds of a mean frame at the catch-up speed
        private static double MinWindowFrames(Run r, double rate)
        {
            return r.MinSpanS / (FieldChainClock.CatchUp * rate * r.MeanDt);
        }

        // GF-BUGS-4 (k20b 20261221-030054: min_window_frames 17.7 / 18.4, max_step_w 0.106 / 0.111): with the shared pot's B up to 4 ms a
        // bake takes few frames (4: one band frame + the readback, the floor; 13: B 4 ms at N 512 by the feed's estimates; 21: k20b's,
        // 17.7 x CatchUp / Margin), so the window d x Margin alone would be 5 - 26 frames. The pacing keeps every window >= 40 frames of the
        // weather's motion at 160 fps, the weight step <= 0.05 (also with a 3x hitch frame), no jump, the lag within one pace span + a bake
        [TestMethod]
        public void UnderTheSharedPotEachBlendLastsTheWindowAndTheWeightMovesSmoothly()
        {
            foreach (double rate in new[] { 1000.0, 100000.0 })
                foreach (int bake in new[] { 4, 13, 21 })
                    foreach (bool hitches in new[] { false, true })
                    {
                        // frame times jitter +-20 %, every 97th frame a 3x hitch
                        var rng = new Random(bake * 31 + (int)Math.Log10(rate));
                        Func<int, double> scale = hitches ? k => (k % 97 == 0 ? 3.0 : 0.8 + 0.4 * rng.NextDouble()) : (Func<int, double>)null;
                        Run r = Simulate(rate, bake, 60.0, 160.0, 0.0, 5.0, scale);
                        double row = MinWindowFrames(r, rate), lagFrames = r.MaxLagS / (rate * r.MeanDt);
                        Console.WriteLine("x" + rate + " bake " + bake + (hitches ? " hitches" : "") + ": swaps " + r.Swaps + ", jumps " + r.Jumps
                            + ", min_window_frames " + row.ToString("0.0") + ", max_step_w " + r.MaxStepW.ToString("0.0000") + ", max lag "
                            + r.MaxLagS.ToString("0") + " s (" + lagFrames.ToString("0.0") + " frames)");
                        string q = "x" + rate + " bake " + bake + (hitches ? " hitches" : "") + ": ";
                        Assert.AreEqual(0, r.Jumps, q + "no jump");
                        Assert.IsTrue(r.Swaps > 0, q + "the fronts move on");
                        Assert.IsTrue(row >= 24.0, q + "min_window_frames " + row);
                        Assert.IsTrue(r.MaxStepW <= 0.05 + 1e-9, q + "max_step_w " + r.MaxStepW);
                        Assert.IsTrue(lagFrames <= FieldChainClock.MinWindowFrames + bake * FieldChainClock.Margin + 3.0, q + "lag " + lagFrames + " frames");
                    }
        }

        // a SYNTHETIC source behind the UT in steps of 100 s game at 1000x (the warp tier's real stride is >= 600 s, WarpTier.StrideS; this
        // one is shorter than the pace span 250 s at 160 fps) is taken only every few states: the windows keep the pace, the lag stays within
        // the pace span and two states
        [TestMethod]
        public void ASourceInShortStepsIsTakenAtThePace()
        {
            const double rate = 1000.0;
            Run r = Simulate(rate, 13, 60.0, 160.0, 100.0);
            double row = MinWindowFrames(r, rate);
            Console.WriteLine("swaps " + r.Swaps + ", jumps " + r.Jumps + ", min_window_frames " + row.ToString("0.0") + ", max_step_w "
                + r.MaxStepW.ToString("0.0000") + ", max lag " + r.MaxLagS.ToString("0") + " s");
            Assert.AreEqual(0, r.Jumps, "no jump");
            Assert.IsTrue(r.Swaps > 0, "the fronts move on");
            Assert.IsTrue(row >= 24.0, "min_window_frames " + row);
            Assert.IsTrue(r.MaxStepW <= 0.05 + 1e-9, "max_step_w " + r.MaxStepW);
            Assert.IsTrue(r.MaxLagS <= FieldChainClock.MinWindowFrames * rate / 160.0 * FieldChainClock.CatchUp + 2.0 * 100.0, "lag " + r.MaxLagS);
        }

        [TestMethod]
        public void AtOneXTheShownWeatherMovesWithoutAJumpAndFollowsTheUt()
        {
            Run r = Simulate(1.0, 40, 300.0);
            Console.WriteLine("swaps " + r.Swaps + ", jumps " + r.Jumps + ", max step w " + r.MaxStepW + ", max lag " + r.MaxLagS + " s");
            Assert.AreEqual(0, r.Jumps, "no jump in a steady rate");
            Assert.IsTrue(r.Swaps >= 300.0 / MinWindowS - 2, "a front per window");
            // a window of MinWindowS s at 60 fps (the catch-up's speed in the frame after a swap)
            Assert.IsTrue(r.MaxStepW <= FieldChainClock.CatchUp / (MinWindowS * 60.0) * 1.01, "the mix spread over the window: " + r.MaxStepW);
            Assert.IsTrue(r.MaxLagS <= 1.0 / 60.0 + 1e-9, "the shown UT follows the UT: lag " + r.MaxLagS);
        }

        [TestMethod]
        public void UnderWarpTheMixIsSpreadOverTheBakeAndNeverJumps()
        {
            foreach (double rate in new[] { 50.0, 1000.0, 100000.0 })
            {
                Run r = Simulate(rate, 30, 120.0);
                Console.WriteLine("x" + rate + ": swaps " + r.Swaps + ", jumps " + r.Jumps + ", max step w " + r.MaxStepW + ", max lag " + r.MaxLagS + " s");
                Assert.AreEqual(0, r.Jumps, "x" + rate + ": no jump");
                Assert.IsTrue(r.Swaps > 0, "x" + rate + ": the fronts move on");
                // the window is >= the bake time x Margin: the weight moves at most 1 / (30 x 1.25) per frame (+ the catch-up's share)
                Assert.IsTrue(r.MaxStepW <= FieldChainClock.CatchUp / (30.0 * FieldChainClock.Margin) + 1e-9, "x" + rate + ": step " + r.MaxStepW);
                // the shown UT at most one window behind
                Assert.IsTrue(r.MaxLagS <= 30.0 * FieldChainClock.Margin * rate / 60.0 + 1e-6, "x" + rate + ": lag " + r.MaxLagS);
            }
        }

        [TestMethod]
        public void ASourceThatLagsInStepsIsShownLateButContinuously()
        {
            // the warp tier at 1000x: a state every 3 s real (3000 s game); the bake 30 frames
            Run r = Simulate(1000.0, 30, 120.0, 60.0, 3000.0);
            Console.WriteLine("swaps " + r.Swaps + ", jumps " + r.Jumps + ", max step w " + r.MaxStepW + ", max lag " + r.MaxLagS + " s");
            Assert.AreEqual(0, r.Jumps, "no jump");
            Assert.IsTrue(r.Swaps >= 120.0 / 3.0 - 2, "a front per state");
            Assert.IsTrue(r.MaxLagS <= 2.0 * 3000.0, "behind by at most two states: " + r.MaxLagS);
        }

        // ---------------------------------------------------------------- GF-BUGS-4 check F1-F3: the pace estimate under rate changes

        private sealed class Paced
        {
            internal int Jumps, Swaps, HoldFrames, ForcedAt = -1;
            internal double MaxStepW, MinSpanS = double.PositiveInfinity, FirstSpanAfterJumpS = double.NaN, MaxLagS, MaxFrameGameS, MeanDt;
        }

        // A feed at fps with rate(real s), frame lengths frameScale(k) x 1 / fps, the source's newest keyframe source(ut, rate) (bakes clamp
        // their target to it), a forced jump (D-GF-40's class change) at forceAtS real s (the bake in progress dropped). Rows from rowsFromS
        // real s: holds (the shown UT stopped at the newer front behind the UT), the first span after the jump, the step / span / lag rows.
        private static Paced SimulatePaced(Func<double, double> rate, int bakeFrames, double seconds, double fps, Func<double, double, double> source,
            double forceAtS = double.NaN, double rowsFromS = 0.0, Func<int, double> frameScale = null)
        {
            var c = new FieldChainClock(MinWindowS);
            var r = new Paced();
            double ut = 1e6, real = 0.0, dtSum = 0.0, bakeUt = double.NaN;
            int left = -1, rowFrames = 0, jumps0 = 0, swaps0 = 0;
            bool rows = false, forced = false, jumpSeen = false;
            for (int k = 0; k < (int)(seconds * fps); k++)
            {
                double dt = (frameScale != null ? frameScale(k) : 1.0) / fps, rr = rate(real), d = bakeFrames * dt * rr;
                real += dt;
                ut += rr * dt;
                if (c.Frame(ut, d)) left = -1;
                if (!forced && real >= forceAtS)
                {
                    forced = true;
                    c.Force();
                    left = -1;
                    r.ForcedAt = k;
                }
                double target;
                if (left < 0 && c.WantsBake(ut, d, out target))
                {
                    double t = Math.Min(target, source(ut, rr));
                    if (c.CanStart(t))
                    {
                        bakeUt = t;
                        left = bakeFrames;
                    }
                }
                if (left > 0) left--;
                if (left == 0 && c.CanSwap(bakeUt))
                {
                    bool jump = c.ForceNext;
                    c.Swapped(bakeUt, ut);
                    left = -1;
                    if (forced && !jump && jumpSeen && double.IsNaN(r.FirstSpanAfterJumpS)) r.FirstSpanAfterJumpS = c.NewerUt - c.OlderUt;
                    if (forced && jump) jumpSeen = true;
                }
                if (!rows && real >= rowsFromS)
                {
                    rows = true;
                    c.ResetRows();
                    jumps0 = c.Jumps;
                    swaps0 = c.Swaps;
                }
                if (rows && c.HasFront)
                {
                    rowFrames++;
                    dtSum += dt;
                    if (!c.ForceNext && c.ShownUt >= c.NewerUt && ut - c.ShownUt > 0.5 * rr * dt) r.HoldFrames++;
                    r.MaxLagS = Math.Max(r.MaxLagS, c.LagS(ut));
                    r.MaxFrameGameS = Math.Max(r.MaxFrameGameS, c.FrameGameS);
                }
            }
            r.Jumps = c.Jumps - jumps0;
            r.Swaps = c.Swaps - swaps0;
            r.MaxStepW = c.MaxStepW;
            r.MinSpanS = c.MinSpanS;
            r.MeanDt = dtSum / Math.Max(1, rowFrames);
            return r;
        }

        // the generator's horizon at 1x (RdfKeyframes: Held 3, dk0 600 s: keyframes up to floor(ut / 600) x 600 + 1200); under warp any UT
        private static double GeneratorSource(double ut, double rate)
        {
            return rate > 1.0 ? double.PositiveInfinity : Math.Floor(ut / 600.0) * 600.0 + 1200.0;
        }

        // F1 / F3 (a): a stop from 100 000x to 1x; D-GF-40's jump after the class hold (0.5 s); the first 1x window is MinWindowS (not a
        // pace span left over from the warp) and the shown weather does not stop after the jump
        [TestMethod]
        public void AStopFromWarpGivesNoHoldAndTheFirstWindowAtOneX()
        {
            foreach (double fps in new[] { 60.0, 160.0 })
            {
                Paced r = SimulatePaced(t => t < 5.0 ? 100000.0 : 1.0, 13, 30.0, fps, GeneratorSource, 5.5, 5.5);
                double bound = Math.Max(MinWindowS, FieldChainClock.MinWindowFrames / fps) * 1.1;
                Console.WriteLine(fps + " fps: jumps " + r.Jumps + ", first span after the jump " + r.FirstSpanAfterJumpS.ToString("0.00") + " s (MinWindowS "
                    + MinWindowS.ToString("0.00") + "), hold frames " + r.HoldFrames + ", max step w " + r.MaxStepW.ToString("0.0000") + ", largest pace estimate "
                    + r.MaxFrameGameS.ToString("0.0000") + " s");
                Assert.AreEqual(1, r.Jumps, fps + " fps: the class change's jump only");
                Assert.IsTrue(r.FirstSpanAfterJumpS <= bound, fps + " fps: first 1x window " + r.FirstSpanAfterJumpS + " s > " + bound);
                // D-GF-28's jump (unchanged): the jump front lands d x Margin ahead and the next bake takes d, so the shown UT waits at most
                // (2 - Margin) x the bake (8 frames = 0.13 s game at 60 fps); before the check fix the pace estimate held it ~45 frames and
                // the first 1x window was 600 - 1200 s
                Assert.IsTrue(r.HoldFrames <= 13 * (2.0 - FieldChainClock.Margin) + 1.0, fps + " fps: hold frames " + r.HoldFrames);
                Assert.IsTrue(r.MaxStepW <= 0.05 + 1e-9, fps + " fps: step " + r.MaxStepW);
            }
        }

        // the warp tier's states behind the UT at its stride (lagging one stride, as BracketAt's lag rule allows)
        private static Func<double, double, double> TierSource(double strideS)
        {
            return (ut, rate) => Math.Floor(ut / strideS) * strideS - strideS;
        }

        // F2 / F3 (b): one hitch frame (3x, every 97th frame) does not raise the pace estimate, so the tier's next state is not refused: no
        // more holds than the same run without hitches (the tier's own run/hold pattern, F5, stays)
        [TestMethod]
        public void AHitchFrameCausesNoHold()
        {
            const double rate = 1000.0, fps = 160.0;
            var rng = new Random(7);
            Func<int, double> jitter = k => 0.8 + 0.4 * rng.NextDouble();
            var rng2 = new Random(7);
            Func<int, double> hitches = k => k % 97 == 0 ? 3.0 : 0.8 + 0.4 * rng2.NextDouble();
            Paced plain = SimulatePaced(t => rate, 13, 65.0, fps, TierSource(600.0), double.NaN, 5.0, jitter);
            Paced hit = SimulatePaced(t => rate, 13, 65.0, fps, TierSource(600.0), double.NaN, 5.0, hitches);
            Console.WriteLine("hold frames without / with hitches " + plain.HoldFrames + " / " + hit.HoldFrames + "; largest pace estimate "
                + plain.MaxFrameGameS.ToString("0.00") + " / " + hit.MaxFrameGameS.ToString("0.00") + " s (nominal " + (rate / fps).ToString("0.00") + ")");
            Assert.AreEqual(0, hit.Jumps, "no jump");
            Assert.IsTrue(hit.MaxFrameGameS <= 1.25 * rate / fps, "one hitch frame raised the pace estimate to " + hit.MaxFrameGameS);
            // a hitch frame may end a catch-up a frame early (its 3x step), never refuse a state
            Assert.IsTrue(hit.HoldFrames <= plain.HoldFrames + 60.0 * fps / 97.0, "holds " + hit.HoldFrames + " vs " + plain.HoldFrames);
        }

        // F3: the tier's real strides (>= 600 s: 600 s at 1000x, 19 200 s at 100 000x, behind the UT by a stride) under the pacing
        [TestMethod]
        public void TheTiersRealStrideKeepsThePaceAndABoundedLag()
        {
            foreach (var c in new[] { new[] { 1000.0, 600.0 }, new[] { 100000.0, 19200.0 } })
            {
                double rate = c[0], stride = c[1], fps = 160.0;
                Paced r = SimulatePaced(t => rate, 13, 65.0, fps, TierSource(stride), double.NaN, 5.0);
                double row = r.MinSpanS / (FieldChainClock.CatchUp * rate * r.MeanDt), pace = FieldChainClock.MinWindowFrames * rate / fps;
                Console.WriteLine("x" + rate + " stride " + stride + ": swaps " + r.Swaps + ", jumps " + r.Jumps + ", min_window_frames " + row.ToString("0.0")
                    + ", max_step_w " + r.MaxStepW.ToString("0.0000") + ", max lag " + r.MaxLagS.ToString("0") + " s (pace span " + pace.ToString("0") + " s)");
                Assert.AreEqual(0, r.Jumps, "x" + rate + ": no jump");
                Assert.IsTrue(r.Swaps > 0, "x" + rate + ": the fronts move on");
                Assert.IsTrue(row >= 24.0, "x" + rate + ": min_window_frames " + row);
                Assert.IsTrue(r.MaxStepW <= 0.05 + 1e-9, "x" + rate + ": step " + r.MaxStepW);
                // the source's own lag (up to two strides) and one span taken (the states the pace span covers)
                Assert.IsTrue(r.MaxLagS <= 2.0 * stride + Math.Ceiling(pace / stride) * stride + 1e-6, "x" + rate + ": lag " + r.MaxLagS);
            }
        }

        // GPF-1-CODE-CHECK F9: a rate change (1x -> 1000x -> 1x, KSP steps the rate within a few frames, here at once) and a source gap
        // (no keyframe for 20 s real) stay without a jump; the bake keeps 30 frames
        private static Run SimulateVarying(Func<double, double> rateAt, Func<double, bool> sourceAt, double seconds)
        {
            var c = new FieldChainClock(MinWindowS);
            double ut = 1e6, dt = 1.0 / 60.0, real = 0.0;
            int left = -1;
            double bakeUt = double.NaN;
            var r = new Run();
            int start = c.Jumps;
            for (int k = 0; k < (int)(seconds * 60.0); k++)
            {
                real += dt;
                double rate = rateAt(real), d = 30 * dt * rate;
                ut += rate * dt;
                c.Frame(ut, d);
                double target;
                if (left < 0 && sourceAt(real) && c.WantsBake(ut, d, out target) && c.CanStart(target))
                {
                    bakeUt = target;
                    left = 30;
                }
                if (left > 0) left--;
                if (left == 0 && c.CanSwap(bakeUt))
                {
                    c.Swapped(bakeUt, ut);
                    left = -1;
                }
                if (c.HasFront) r.MaxLagS = Math.Max(r.MaxLagS, c.LagS(ut));
            }
            r.Jumps = c.Jumps - start;
            r.Swaps = c.Swaps;
            return r;
        }

        [TestMethod]
        public void ARateChangeAndASourceGapStayWithoutAJump()
        {
            Run rate = SimulateVarying(t => t < 20.0 ? 1.0 : (t < 40.0 ? 1000.0 : 1.0), t => true, 60.0);
            Console.WriteLine("rate change: swaps " + rate.Swaps + ", jumps " + rate.Jumps + ", max lag " + rate.MaxLagS + " s");
            Assert.AreEqual(0, rate.Jumps, "1x -> 1000x -> 1x without a jump");
            Run gap = SimulateVarying(t => 100.0, t => t < 10.0 || t > 30.0, 60.0);
            Console.WriteLine("source gap: swaps " + gap.Swaps + ", jumps " + gap.Jumps + ", max lag " + gap.MaxLagS + " s");
            Assert.AreEqual(0, gap.Jumps, "a 20 s gap of the source: the shown weather waits and catches up, no jump");
            Assert.IsTrue(gap.Swaps > 5, "the fronts move on after the gap");
        }

        [TestMethod]
        public void ATimeSkipIsACut()
        {
            var c = new FieldChainClock(MinWindowS);
            double target;
            c.Frame(1000.0, 0.5);
            Assert.IsTrue(c.WantsBake(1000.0, 0.5, out target));
            c.Swapped(target, 1000.6);
            Assert.IsFalse(c.Frame(1001.0, 0.5), "a frame's step is no cut");
            Assert.IsTrue(c.Frame(1001.0 + 4.0 * c.Window(0.5), 0.5), "a step beyond MaxStepWindows windows is a cut");
            Assert.IsTrue(c.ForceNext, "the next front jumps in");
        }

        [TestMethod]
        public void ARevertDropsTheBakeAndTheNextFrontIsShownAsItLands()
        {
            var c = new FieldChainClock(MinWindowS);
            Assert.IsFalse(c.Frame(1000.0, 0.5));
            double target;
            Assert.IsTrue(c.WantsBake(1000.0, 0.5, out target));
            Assert.IsTrue(c.CanSwap(target));
            c.Swapped(target, 1000.6);
            Assert.AreEqual(0, c.Jumps, "the first front is no jump");
            Assert.IsFalse(c.Frame(1001.0, 0.5));
            Assert.IsTrue(c.Frame(900.0, 0.5), "a UT going back");
            Assert.IsTrue(c.ForceNext);
            Assert.IsTrue(c.WantsBake(900.0, 0.5, out target));
            Assert.IsTrue(c.CanSwap(target));
            c.Swapped(target, 900.6);
            Assert.AreEqual(1, c.Jumps, "the revert's front is a jump");
            Assert.AreEqual(target, c.ShownUt);
            Assert.AreEqual(1.0, c.W);
        }

        [TestMethod]
        public void TheMixTwinsEndsAreTheFrontsBitForBit()
        {
            var rng = new Random(5);
            for (int i = 0; i < 10000; i++)
            {
                float o = HalfPrecision.FromBits(HalfPrecision.ToBits((float)(rng.NextDouble() * 4000.0))),
                    n = HalfPrecision.FromBits(HalfPrecision.ToBits((float)(rng.NextDouble() * 4000.0)));
                Assert.AreEqual(o, FieldChainMix.Texel(o, n, 0f));
                Assert.AreEqual(n, FieldChainMix.Texel(o, n, 1f));
                Assert.AreEqual(o, FieldChainMix.Texel(o, o, (float)rng.NextDouble()));
            }
        }

        // ---------------------------------------------------------------- the lift union

        private const int N = 64;
        private static readonly PlaceFrame Place = new PlaceFrame(10.0, 20.0, 600000.0);

        private static FieldTerrainChain.LiftParams P()
        {
            return new FieldTerrainChain.LiftParams { Top0 = 2000f, Top1 = 1500f, Hi0 = 2100f, Hi1 = 1600f, Base0 = 600f, Base1 = 800f, HbLo = 1500f, HbHi = 1500f };
        }

        // two states whose deltas differ where the covers differ: in one the Cu tops are high where its cover is thin, in the other low
        private static FieldChainRead State(double phase)
        {
            FieldChainRead w = FieldChainRead.FromFunction(N, (x, y, z, c, h) =>
            {
                double s = Math.Sin(7.0 * x + phase);
                c[0] = s > -0.3 ? 0.2 + 0.3 * (s + 0.3) : 0.0;
                h[0] = c[0] * (600.0 + 1200.0 * Math.Max(0.0, Math.Cos(5.0 * z + 2.0 * phase)));
                c[1] = 0.3 + 0.2 * Math.Sin(5.0 * y + phase);
                h[1] = c[1] * (800.0 + 300.0 * Math.Cos(3.0 * z - phase));
            });
            w.SetFrame(Place, 600f, 800f);
            return w;
        }

        private static FieldTerrainChain Ground()
        {
            return FieldTerrainChain.FromFunction(N, (x, y, z, o) =>
            {
                o[0] = (float)(1200.0 * Math.Max(0.0, Math.Sin(9.0 * x) * Math.Cos(4.0 * z)));
                o[1] = (float)(400.0 * Math.Sin(13.0 * y));
                return true;
            }, "synthetic");
        }

        [TestMethod]
        public void TheSpreadBoundsEveryReadsOffsetFromTheFrame()
        {
            // D-GF-28: the light volume's frame offset is the cover-weighted delta (FieldFrameOffset); every read's delta_t - offset within
            // +-S (the lift pass's G channel, global max) for the mixes of a pair (the union's S)
            FieldChainRead older = State(0.0), newer = State(1.3);
            FieldTerrainChain union = Ground();
            union.BakeLift(newer, P(), older);
            Assert.IsTrue(union.SpreadMaxM > 100f, "the states' offsets differ: S " + union.SpreadMaxM);
            var rng = new Random(11);
            var s = new float[4];
            int checks = 0;
            float worst = 0f;
            foreach (float w in new[] { 0f, 0.3f, 0.7f, 1f })
            {
                FieldChainRead m = FieldChainMix.Mix(older, newer, w);
                m.SetFrame(Place, 600f, 800f);
                for (int i = 0; i < 20000; i++)
                {
                    float x = (float)((rng.NextDouble() * 2.0 - 1.0) * 1.5e6), y = (float)((rng.NextDouble() * 2.0 - 1.0) * 1.5e6);
                    float wF = (float)(Math.Pow(rng.NextDouble(), 3.0) * 4e5);
                    m.Sample(x, y, wF, s);
                    float sum = s[0] + s[1];
                    if (!(s[0] > 0f && s[1] > 0f)) continue;
                    float off = (s[0] * s[2] + s[1] * s[3]) / sum;
                    worst = Math.Max(worst, Math.Max(Math.Abs(s[2] - off), Math.Abs(s[3] - off)));
                    Assert.IsTrue(Math.Abs(s[2] - off) <= union.SpreadMaxM + 1f && Math.Abs(s[3] - off) <= union.SpreadMaxM + 1f,
                        "w " + w + " point " + x + ", " + y + ": offsets " + (s[2] - off) + " / " + (s[3] - off) + " beyond S " + union.SpreadMaxM);
                    checks++;
                }
            }
            Console.WriteLine("checks " + checks + ", largest |delta - offset| " + worst + " m, S " + union.SpreadMaxM + " m");
            Assert.IsTrue(checks > 10000);
        }

        [TestMethod]
        public void TheUnionLiftBoundsEveryMixOfThePair()
        {
            FieldChainRead older = State(0.0), newer = State(1.3);
            FieldTerrainChain.LiftParams p = P();
            FieldTerrainChain union = Ground();
            union.BakeLift(newer, p, older);
            FieldTerrainChain single = Ground(), singleO = Ground();
            single.BakeLift(newer, p);
            singleO.BakeLift(older, p);
            long checkedTexels = 0, overMaxOfSingles = 0;
            foreach (float w in new[] { 0.1f, 0.25f, 0.5f, 0.75f, 0.9f })
            {
                FieldTerrainChain mixed = Ground();
                mixed.BakeLift(FieldChainMix.Mix(older, newer, w), p);
                for (int l = 0; l < union.Levels; l++)
                    for (int k = 0; k < union.Lift[l].Length; k++)
                    {
                        float u = HalfPrecision.FromBits(union.Lift[l][k]), m = HalfPrecision.FromBits(mixed.Lift[l][k]);
                        float s = Math.Max(HalfPrecision.FromBits(single.Lift[l][k]), HalfPrecision.FromBits(singleO.Lift[l][k]));
                        // the bound a lift L gives a type: its material stays under max(hi, top + L) (the march's shell); compared there, so a
                        // delta the half store rounds a few tenths of a metre above 0 (the lift's step to (hi - top) + shift) counts by what it
                        // moves the bound: at most the pad
                        for (int t = 0; t < 2; t++)
                        {
                            float hi = t == 0 ? p.Hi0 : p.Hi1, top = t == 0 ? p.Top0 : p.Top1;
                            float bm = Math.Max(hi, top + m), bu = Math.Max(hi, top + u), bs = Math.Max(hi, top + s);
                            Assert.IsTrue(bm <= bu + 2f, "level " + l + " texel " + k + " w " + w + " type " + t + ": mixed bound " + bm + " > union " + bu);
                            if (bm > bs + 2f) overMaxOfSingles++;
                        }
                        checkedTexels++;
                    }
            }
            Console.WriteLine("texels " + checkedTexels + "; mixed lifts above the larger single lift (max of the two is no bound): " + overMaxOfSingles);
            Assert.IsTrue(checkedTexels > 100000);
        }
    }
}
