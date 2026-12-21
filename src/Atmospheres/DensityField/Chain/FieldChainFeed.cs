using System;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 3 (a) THE CHAIN'S FEED (DESIGN-GPU-FIELD rev 3 7.2; D-GF-18 (2) slicing, D-GF-15 budget, D-GF-28 the shown mix). Per frame
    // the host calls Advance (the clock, FieldChainClock, at the weather UT), then - if WantsBake - finds the bracket of the target UT
    // (two packed keyframes: the regime pass's held keyframes, or the warp tier's states with sourceN its grid) and calls Start, else
    // checks that the bake's source still holds its keyframes (Reset if not), then Run: the bake's bands within the frame's budget
    // (dispatches of at most SliceMsCap by the measured cost per texel), the swap of a finished bake when the clock allows it, and the mix
    // of the shown pair at the clock's weight. Rows: bakes started / finished, dispatches, the last dispatch's estimated ms, the lag at
    // the last swap, the bake's expected time.
    internal sealed class FieldChainFeed : IDisposable
    {
        // [CLAUDE] D-GF-18 (2): one dispatch costs at most 0.1 ms
        internal const double SliceMsCap = 0.1;
        // [CLAUDE] the smallest window: a quarter of a level-0 texel of displacement at PatternSpeedMaxMs (D-GF-19's rebake lag)
        internal const double RebakeTexelShare = 0.25;
        // [CLAUDE] the body's largest pattern speed (design 1.1: Kerbin u_max 30 m/s); per body in GPF-5
        internal const double PatternSpeedMaxMs = 30.0;
        // [CLAUDE] the smallest band (rows) a dispatch bakes even when the budget is short, so a bake always completes
        internal const int MinRows = 8;
        // [CLAUDE] D-GF-28: the mix's GPU cost per frame, ESTIMATED from its bytes (every level's 6 x Size^2 x 4/3 texels, 2 x 2 RGBAHalf
        // reads + 2 writes = 48 B, at ~600 GB/s: 0.065 ms at N 256) until the parity scene measures it; taken off the bake's budget
        internal const double MixMsEstimate = 0.065;

        // [CLAUDE] A3 H5: the GPU bandwidth MixMsEstimate assumes (~600 GB/s), for the bake's copies (mips, lift level copies) booked with
        // their band (FieldChainGpu.NextStepCopyBytes); like the mix an estimate until a GPU timestamp measures it (S0Probe chain.mix_gpu)
        internal const double GpuBytesPerMs = 6e8;

        internal static double GpuMs(long bytes) { return bytes / GpuBytesPerMs; }

        // GPF-1-ITEM1-CHECK F2: the estimate scales with the texels (N^2): ~0.26 ms at N 512
        internal double MixMs { get { double k = Gpu.N / 256.0; return MixMsEstimate * k * k; } }
        // [CLAUDE] frames between a bake's last band and its swap (the lift readback's latency)
        internal const int ReadbackFrames = 3;

        internal readonly FieldChainGpu Gpu;
        internal readonly FieldChainClock Clock;
        private readonly double radiusM;
        // [CLAUDE] the measured bake cost (ns per output texel; field-chain-parity fc.bake.face_ms_median 0.559 ms / 102 400 texels at N 256,
        // A4500, after the item-3 kernel optimisation; 0.585 ms before)
        internal double NsPerTexel = 5.5;

        internal int BakesStarted { get; private set; }
        internal int Dispatches { get; private set; }
        internal double LastDispatchMs { get; private set; }
        // the weather UT behind the newer front's UT (s game) at the last swap (negative: the front is ahead)
        internal double LastSwapLagS { get; private set; } = double.NaN;
        // the bake's expected time (s game) of the last frame
        internal double BakeGameS { get; private set; } = double.NaN;

        private double ut, rate, frameRealS, budgetMs;

        // stage (GF-BIND, the field host's staged start): the chain's targets and its kernels' warm-up go through stage(name, step, MB) in
        // order instead of running here (null: at once); the feed is used only after every staged step ran
        internal FieldChainFeed(ComputeShader compute, int n, double radiusM, Action<string, Action, double> stage = null)
        {
            if (stage == null) stage = (s, a, mb) => a();
            Gpu = new FieldChainGpu(compute, n, stage);
            this.radiusM = radiusM;
            // LOAD PATH (D-GF-105): every swap that used to jump fades over the field's fade length
            Clock = new FieldChainClock(RebakeTexelShare * (0.5 * Math.PI * radiusM / n) / PatternSpeedMaxMs, FieldChainClock.FieldFadeS);
            stage("chain.warm_up", () => Gpu.WarmUp(), 0.0);
        }

        // the dispatches per frame and the rows of each at a budget (ms): the budget less the mix in dispatches of at most SliceMsCap
        internal int DispatchesFor(double budget)
        {
            return Math.Max(1, (int)Math.Floor(Math.Max(0.0, budget - MixMs) / SliceMsCap + 1e-9));
        }

        internal int RowsFor(double budget)
        {
            double ms = Math.Min(SliceMsCap, Math.Max(0.0, budget - MixMs));
            return Math.Max(MinRows, (int)(ms * 1e6 / Math.Max(NsPerTexel, 1e-3) / Gpu.Size));
        }

        // the frames a whole bake takes at a budget: its dispatches (FieldChainGpu.StepsPerBake, the bands Step cuts) over the dispatches
        // per frame, and the readback's latency
        internal double FramesPerBake(double budget)
        {
            return Math.Ceiling(Gpu.StepsPerBake(RowsFor(budget)) / (double)DispatchesFor(budget)) + ReadbackFrames;
        }

        // One frame's clock: weatherUt the shown UT's target, rate the warp rate (game s per real s), frameRealS the frame's real seconds,
        // budget the GPU ms the bake may take this frame. A UT going back drops the bake in progress.
        internal void Advance(double weatherUt, double warpRate, double realS, double budget)
        {
            ut = weatherUt;
            rate = Math.Max(0.0, warpRate);
            frameRealS = Math.Max(0.0, realS);
            budgetMs = budget;
            BakeGameS = FramesPerBake(budget) * frameRealS * rate;
            if (Clock.Frame(ut, BakeGameS, frameRealS)) Gpu.Reset();
        }

        // whether a bake starts now (none in progress or waiting) and its target UT
        internal bool WantsBake(out double target)
        {
            target = double.NaN;
            if (Gpu.Baking || Gpu.Done) return false;
            return Clock.WantsBake(ut, BakeGameS, out target);
        }

        // Starts the bake of keyframes a (UT ta) and b (UT tb > ta) at the target clamped into the bracket. False (nothing started): the
        // clamped UT is not the clock's pace span past the newer front (the source is not far enough ahead yet; a jump starts anyway).
        internal bool Start(ComputeBuffer a, ComputeBuffer b, int sourceN, double ta, double tb, double target)
        {
            double t = Math.Max(ta, Math.Min(tb, target));
            if (!Clock.CanStart(t)) return false;
            Gpu.Begin(a, b, sourceN, ta, tb, t, radiusM);
            BakesStarted++;
            return true;
        }

        // D-GF-49: the estimated GPU ms of the last Run (bake bands + the mix if it ran; the host books them in its pot), whether its mix
        // ran, and the mixes held back for room (a row)
        internal double SpentMsLastRun { get; private set; }
        internal bool MixedLastRun { get; private set; }
        internal long MixesHeld { get; private set; }
        // GF-BUGS-4 check F1: the last Run held a weight-only mix back (the host sizes the chain's reserve from what it needed, not only from
        // what it got: a starved chain would else shrink its own reserve)
        internal bool MixHeldLastRun { get; private set; }
        // A3 H5: the estimated GPU ms of the bake's copies in the last Run (part of SpentMsLastRun; the host's row sums them)
        internal double CopyMsLastRun { get; private set; }
        private int mixedSwaps = -1;
        // LOAD PATH check F2: the fade mixes that ran as named exceptions (the pot had no room for a mix; a row)
        internal long FadeStepMixes { get; private set; }

        // LOAD PATH check F2: a fade's mix is due regardless of the pot - at its end (w 1), and whenever its weight moved by MaxFrameW since
        // the last mix (mixedW: the shown pair's weight)
        internal static bool FadeMixDue(bool fading, double fadeW, double mixedW)
        {
            if (!fading) return false;
            if (fadeW >= 1.0) return true;
            return !double.IsNaN(mixedW) && fadeW - mixedW >= FieldChainClock.MaxFrameW - 1e-9;
        }

        // The bake's bands within the budget, the swap when the clock allows it, the shown pair's mix. mixAllowed false (D-GF-49: the pot has
        // no room for MixMs): a mix that only moves the weight waits; the first mix after a swap runs anyway (the shown front moves on,
        // priority 1; the host books it, counted when beyond the pot)
        internal void Run(bool mixAllowed = true)
        {
            SpentMsLastRun = 0.0;
            CopyMsLastRun = 0.0;
            MixedLastRun = false;
            MixHeldLastRun = false;
            if (Gpu.Baking)
            {
                int rows = RowsFor(budgetMs), n = DispatchesFor(budgetMs);
                double room = Math.Max(0.0, budgetMs - MixMs);
                for (int k = 0; k < n && Gpu.Baking; k++)
                {
                    // A3 H5: a band is booked with the copies it records (the mips after the last bake band, a lift level's copy); a further
                    // band whose dispatch and copies would go beyond the budget less the mix waits for the next frame (the first band runs as
                    // before: the MinRows exception)
                    double dispatchMs = Math.Min(rows, Gpu.Size) * (double)Gpu.Size * NsPerTexel * 1e-6;
                    double copyMs = GpuMs(Gpu.NextStepCopyBytes(rows));
                    if (k > 0 && SpentMsLastRun + dispatchMs + copyMs > room + 1e-12) break;
                    if (!Gpu.Step(rows)) break;
                    Dispatches++;
                    LastDispatchMs = dispatchMs;
                    SpentMsLastRun += dispatchMs + copyMs;
                    CopyMsLastRun += copyMs;
                }
            }
            if (Gpu.Done && Clock.CanSwap(Gpu.BakeUt))
            {
                bool jump = !Clock.HasFront || Clock.ForceNext;
                // LOAD PATH: a fade from a shown front rotates the sets (older = the shown newer front, the mix runs from it to the bake);
                // from clear sky and a plain jump (FadeS 0) the bake is both fronts
                bool fadeFromFront = jump && Clock.HasFront && Clock.FadeS > 0.0;
                // check F4: the fade starts from the mix on screen (its copy is the older set; booked as a copy of the swap)
                if (fadeFromFront)
                {
                    double copyMs = GpuMs(Gpu.SwapFromShown());
                    SpentMsLastRun += copyMs;
                    CopyMsLastRun += copyMs;
                }
                else Gpu.Swap(jump);
                Clock.Swapped(Gpu.FrontUt, ut);
                LastSwapLagS = ut - Gpu.FrontUt;
            }
            if (Gpu.Ready)
            {
                // the first mix after a swap and the mix at a fade's end are required (the named exceptions: the shown front moves on).
                // Check F2: where the pot cannot hold a mix every frame (B < MixMs: the lowest pose, the guard) a fade would otherwise show
                // nothing between its start and its end - a late pop. Its smallest smooth form: a required mix whenever the weight moved by
                // the clock's own largest step MaxFrameW since the last mix, i.e. 1 / MaxFrameW = 20 mixes per fade, ~one in 3.75 frames at
                // 50 fps; 20 x MixMs = 5.2 ms over FadeS at N 512 (0.07 ms per frame on the mean, +0.26 ms in a mix frame: the lowest pose
                // 19.82 + 0.26 = 20.08 ms, below its ordinary p99 20.6 ms in k20 132021, D-FPS-9). Where the pot holds a mix, every frame mixes
                bool fadeEnd = Clock.Fading && Clock.FadeW >= 1.0;
                bool fadeDue = FadeMixDue(Clock.Fading, Clock.FadeW, Gpu.MixW);
                bool required = mixedSwaps != Gpu.Swaps || fadeDue;
                if (!mixAllowed && fadeDue && mixedSwaps == Gpu.Swaps) FadeStepMixes++;
                if (!mixAllowed && !required)
                {
                    MixesHeld++;
                    MixHeldLastRun = true;
                    return;
                }
                long m0 = Gpu.Mixes;
                // a fade mixes at every weight it reached (no skip step); its end mixes the newer front exactly
                Gpu.Mix(Clock.W, Clock.Fading ? 0.0 : MixStepW(), Clock.Fading && Clock.FadeFromClear);
                if (Gpu.Mixes != m0)
                {
                    mixedSwaps = Gpu.Swaps;
                    MixedLastRun = true;
                    SpentMsLastRun += MixMs;
                }
                if (fadeEnd)
                {
                    Clock.EndFade();
                    Gpu.Collapse();
                }
            }
        }

        // [CLAUDE] D-GF-33: the shown pair is mixed again once it would move by this share of a level-0 texel of pattern motion
        // (PatternSpeedMaxMs over the fronts' span): 1/16 texel = 115 m at N 512 - at 1x every ~4 s, under warp every frame
        internal const double MixStepTexelShare = 1.0 / 16.0;

        internal double MixStepW()
        {
            double span = Gpu.FrontUt - Gpu.OlderUt;
            if (!(span > 0.0)) return 0.0;
            return MixStepTexelShare * (0.5 * Math.PI * radiusM / Gpu.N) / (span * PatternSpeedMaxMs);
        }

        // a cut / rebind: the bake in progress is dropped; the next front is shown as it lands
        internal void Reset()
        {
            Gpu.Reset();
            Clock.Force();
        }

        // the generator's keyframes were rebuilt at the same UTs (a force set or removed): the bake in progress is dropped and the next
        // bracket is baked anew and shown as it lands
        internal void Rebake() { Reset(); }

        public void Dispose() { Gpu.Dispose(); }
    }
}
