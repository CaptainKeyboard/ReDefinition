using System;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // D-GF-28 THE CHAIN'S CLOCK (DESIGN-GPU-FIELD rev 3 7.2 "baked every frame ... no step jumps"; engine-free, the feed's schedule): the
    // field reads a SHOWN pair mixed every frame from two baked fronts, older (UT To) and newer (UT Tn), at the weight
    // w = (ShownUt - To) / (Tn - To). ShownUt follows the weather UT; it never passes Tn (no front beyond it yet) and, when it lags, runs
    // CatchUp times the weather's speed until it is back. So the shown weather moves continuously at every rate; it jumps only at a cut
    // (a revert, a time skip) or a forced rebake (the keyframes' content changed, the terrain bound) (Jumps counts them).
    // The next bake starts when ShownUt is within one bake time D of Tn, for the target UT max(Tn + W, UT + D), W = max(MinWindowS,
    // D x Margin, PaceSpanS) (WindowS; PaceSpanS since GF-BUGS-4, below):
    // it is done when the shown UT reaches Tn, so the windows follow each other without a hold. A finished bake waits until ShownUt has
    // reached Tn (the shown pair is then exactly the newer front), then the fronts rotate: older = newer, newer = the bake.
    // GF-BUGS-4 PACING (k20b 20261221-030054: with the shared pot's B up to 4 ms a bake took ~21 frames, the window d x Margin ~26 frames,
    // smooth.min_window_frames 17.7 / 18.4 and max_step_w 0.106 / 0.111 at 1000x / 100000x): the window also spans at least MinWindowFrames
    // frames of the weather's motion (PaceSpanS, from the UT's step per frame), a bake is started only for a front at least that far past
    // the newer one (CanStart: a source behind the UT is not taken in short steps), and the shown UT moves by at most MaxFrameW of the span
    // per frame (a hitch frame becomes lag the catch-up takes back, not a step).
    // LOAD PATH (D-GF-105 "einblenden"; LOAD-PATH-DESIGN 2): with FadeS > 0 (the feed's FieldFadeS) a swap that would jump - the first
    // front, a cut, a forced rebake (the tier -> generator upgrade, a force, the terrain bound) - is a FADE: the front is shown as it lands
    // (ShownUt = OlderUt = NewerUt = its UT, as the jump), but the shown pair's weight W runs from 0 (the front shown before, or clear sky
    // when there was none: FadeFromClear) to 1 over FadeS of real time (Frame's realS; at most MaxFrameW per frame). No bake starts and no
    // swap happens while it runs; the feed ends it (EndFade) once the pair was mixed at 1. FadeS 0 keeps the jump (the clock's tests).
    internal sealed class FieldChainClock
    {
        // [CLAUDE] LOAD PATH: the field's one fade length (the chart re-anchor's cross-fade, FieldHostRenderer.FadeSeconds, D-GF-2 revised)
        internal const double FieldFadeS = 1.5;
        // this clock's fade length (s real; 0: jumps)
        internal readonly double FadeS;
        // a fade runs; it started from clear sky (no front before); its weight 0..1; fades started; the largest weight step of a fade frame
        internal bool Fading { get; private set; }
        internal bool FadeFromClear { get; private set; }
        internal double FadeW { get; private set; }
        internal int Fades { get; private set; }
        internal double FadeMaxStepW { get; private set; }
        // the real seconds of the last finished fade (NaN before) and of the one running
        internal double LastFadeRealS { get; private set; } = double.NaN;
        private double fadeRealS;
        // [CLAUDE] the shortest window in frames of the weather's motion: D-GF-31's row counts the span at the catch-up speed, so it reads
        // >= 40 / CatchUp = 26.7 frames (bar 20)
        internal const double MinWindowFrames = 40.0;
        // [CLAUDE] the largest weight step of the shown pair in one frame
        internal const double MaxFrameW = 0.05;
        // [CLAUDE] the share by which the frame's UT step estimate falls toward a shorter step per frame (FrameGameS)
        internal const double PaceFall = 0.05;
        // [CLAUDE] the shortest window (s game): a quarter of a level-0 texel at the body's largest pattern speed (D-GF-19's rebake lag)
        internal readonly double MinWindowS;
        // [CLAUDE] the bake time's margin (the budget and the frame time move during a bake)
        internal const double Margin = 1.25;
        // [CLAUDE] the shown UT's speed while it lags, in units of the weather's
        internal const double CatchUp = 1.5;
        // [CLAUDE] a UT step beyond this many windows in one frame is a time skip (a cut)
        internal const double MaxStepWindows = 3.0;

        internal bool HasFront { get; private set; }
        internal double OlderUt { get; private set; } = double.NaN;
        internal double NewerUt { get; private set; } = double.NaN;
        internal double ShownUt { get; private set; } = double.NaN;
        // the next swap is a jump (the first front, a cut, a forced rebake)
        internal bool ForceNext { get; private set; } = true;
        private double lastUt = double.NaN;

        // rows: rotations, jumps, the largest weight step in one frame (since ResetRows), the last window (s game)
        internal int Swaps { get; private set; }
        internal int Jumps { get; private set; }
        internal double MaxStepW { get; private set; }
        internal double WindowS { get; private set; } = double.NaN;

        internal FieldChainClock(double minWindowS, double fadeS = 0.0)
        {
            if (!(minWindowS > 0.0)) throw new ArgumentOutOfRangeException("minWindowS");
            if (!(fadeS >= 0.0)) throw new ArgumentOutOfRangeException("fadeS");
            MinWindowS = minWindowS;
            FadeS = fadeS;
        }

        internal double W
        {
            get
            {
                if (!HasFront) return double.NaN;
                if (Fading) return FadeW;
                double span = NewerUt - OlderUt;
                return span > 0.0 ? Math.Max(0.0, Math.Min(1.0, (ShownUt - OlderUt) / span)) : 1.0;
            }
        }

        // the weather UT behind the shown one (s game)
        internal double LagS(double ut) { return HasFront ? ut - ShownUt : double.NaN; }

        // the window for a bake time d (s game) (the cut's scale; the bake's window is also >= PaceSpanS)
        internal double Window(double d) { return Math.Max(MinWindowS, d * Margin); }

        // the weather UT's step per frame (s game), the estimate behind PaceSpanS (GF-BUGS-4 check F1 / F2): it rises to the smaller of
        // the last two steps when both are above it (a rate rise within two frames; one hitch frame does not raise it), falls to the larger
        // of the last two when both are below half of it (a stop from warp: 100 000x -> 1x within two frames), else falls by PaceFall per
        // frame toward a shorter step (frame jitter)
        internal double FrameGameS { get; private set; }
        private double prevStep = double.NaN;

        private void Pace(double step)
        {
            double prev = prevStep;
            prevStep = step;
            if (double.IsNaN(prev)) return;
            double lo = Math.Min(step, prev), hi = Math.Max(step, prev);
            if (lo > FrameGameS) FrameGameS = lo;
            else if (hi < 0.5 * FrameGameS) FrameGameS = hi;
            else if (step < FrameGameS) FrameGameS += (step - FrameGameS) * PaceFall;
        }

        // the shortest span between two fronts (s game): MinWindowFrames frames of the weather's motion
        internal double PaceSpanS { get { return MinWindowFrames * FrameGameS; } }

        // whether a bake for UT t may start: the first front and a jump always; else t at least PaceSpanS past the newer front
        internal bool CanStart(double t)
        {
            if (Fading) return false;
            if (!HasFront || ForceNext) return true;
            return t > NewerUt && t - NewerUt >= 0.999 * PaceSpanS;
        }

        // One frame at weather UT ut; d the bake's expected time (s game). Moves ShownUt. A CUT - the UT going back (a revert) or forward by
        // more than MaxStepWindows windows in one frame (a time skip) - makes the next swap a jump; true: the bake in progress is for
        // another time and is dropped. A lag is no cut: the shown UT catches up (a source behind the UT, the warp tier's, lags on purpose).
        // LOAD PATH: realS the frame's real seconds (a running fade moves by realS / FadeS, at most MaxFrameW)
        internal bool Frame(double ut, double d, double realS = 0.0)
        {
            if (Fading)
            {
                double fs = Math.Min(Math.Max(0.0, realS) / FadeS, MaxFrameW), w0f = FadeW;
                FadeW = Math.Min(1.0, FadeW + fs);
                FadeMaxStepW = Math.Max(FadeMaxStepW, FadeW - w0f);
                fadeRealS += Math.Max(0.0, realS);
            }
            double step = double.IsNaN(lastUt) ? 0.0 : ut - lastUt;
            lastUt = ut;
            if (step < 0.0 || step > MaxStepWindows * Window(d))
            {
                ForceNext = true;
                // the skip's step is no frame step
                prevStep = double.NaN;
                return true;
            }
            Pace(step);
            if (!HasFront) return false;
            double w0 = W;
            // (a front ahead of the UT is allowed: the first front and a jump are baked for the UT they land at)
            double s = ShownUt;
            if (s < ut) s = Math.Min(ut, s + step * (ut - s > step ? CatchUp : 1.0));
            double span = NewerUt - OlderUt;
            if (span > 0.0) s = Math.Min(s, ShownUt + MaxFrameW * span);
            ShownUt = Math.Min(s, NewerUt);
            MaxStepW = Math.Max(MaxStepW, Math.Abs(W - w0));
            return false;
        }

        // Whether a bake starts now (not baking, no finished bake waiting) and its target UT; d the bake's expected time (s game)
        internal bool WantsBake(double ut, double d, out double target)
        {
            target = double.NaN;
            if (Fading) return false;
            if (!HasFront || ForceNext)
            {
                target = ut + d * Margin;
                return true;
            }
            if (ShownUt < NewerUt - d * Margin) return false;
            WindowS = Math.Max(Window(d), PaceSpanS);
            target = Math.Max(NewerUt + WindowS, ut + d * Margin);
            return true;
        }

        // Whether a finished bake at UT t may become the newer front now
        internal bool CanSwap(double t)
        {
            if (Fading) return false;
            if (!HasFront || ForceNext) return true;
            return ShownUt >= NewerUt && t > NewerUt;
        }

        // The finished bake at UT t became the newer front (CanSwap was true). A jump shows it at once (older = newer = it).
        internal void Swapped(double t, double ut)
        {
            if (!HasFront || ForceNext)
            {
                if (HasFront) Jumps++;
                // LOAD PATH: a fade from the front shown before (or from clear sky without one) instead of the jump
                if (FadeS > 0.0)
                {
                    Fading = true;
                    FadeFromClear = !HasFront;
                    FadeW = 0.0;
                    fadeRealS = 0.0;
                    Fades++;
                }
                // shown as it lands (a front ahead of the weather UT waits there until the UT reaches it)
                OlderUt = NewerUt = ShownUt = t;
                HasFront = true;
                ForceNext = false;
            }
            else
            {
                OlderUt = NewerUt;
                NewerUt = t;
                MinSpanS = Math.Min(MinSpanS, NewerUt - OlderUt);
            }
            Swaps++;
        }

        // the keyframes' content changed at the same UTs (a force) or the body was rebound: the next bake is shown as it lands
        internal void Force() { ForceNext = true; }

        // LOAD PATH: the feed ends a fade whose weight reached 1 once the pair was mixed there (the shown pair is the newer front exactly)
        internal void EndFade()
        {
            if (!Fading || FadeW < 1.0) return;
            Fading = false;
            FadeFromClear = false;
            LastFadeRealS = fadeRealS;
        }

        // the shortest span between two fronts mixed (s game) since ResetRows: the cross-fade's length (D-GF-31)
        internal double MinSpanS { get; private set; } = double.PositiveInfinity;

        internal void ResetRows()
        {
            MaxStepW = 0.0;
            MinSpanS = double.PositiveInfinity;
            FadeMaxStepW = 0.0;
        }
    }

    // D-GF-28 THE MIX'S CPU TWIN (kernel ChainMix): the shown pair's texel from the older and the newer front's at weight w, every level
    // from the fronts' own levels, stored as half
    internal static class FieldChainMix
    {
        internal static float Texel(float older, float newer, float w)
        {
            return w <= 0f ? older : (w >= 1f ? newer : older + (newer - older) * w);
        }

        // LOAD PATH: the fade from clear sky (kernel ChainMix with _MixW.y 1): the older front read as zero. Cover and the premultiplied
        // height scale alike, so a texel's height (height / cover) is the newer front's at every w
        internal static float Texel(float older, float newer, float w, bool fromClear)
        {
            return Texel(fromClear ? 0f : older, newer, w);
        }

        internal static FieldChainRead Mix(FieldChainRead older, FieldChainRead newer, float w, bool fromClear = false)
        {
            if (older == null || newer == null) throw new ArgumentNullException(older == null ? "older" : "newer");
            if (older.N != newer.N) throw new ArgumentException("the fronts have another N");
            var cover = new ushort[older.Levels][];
            var height = new ushort[older.Levels][];
            for (int l = 0; l < older.Levels; l++)
            {
                cover[l] = Level(older.Cover[l], newer.Cover[l], w, fromClear);
                height[l] = Level(older.Height[l], newer.Height[l], w, fromClear);
            }
            return FieldChainRead.FromTexels(older.N, cover, height);
        }

        private static ushort[] Level(ushort[] o, ushort[] n, float w, bool fromClear)
        {
            var r = new ushort[o.Length];
            for (int k = 0; k < r.Length; k++)
                r[k] = FieldQuery.HalfPrecision.ToBits(Texel(FieldQuery.HalfPrecision.FromBits(o[k]), FieldQuery.HalfPrecision.FromBits(n[k]), w, fromClear));
            return r;
        }
    }
}
