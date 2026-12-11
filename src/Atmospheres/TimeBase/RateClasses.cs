using System;

namespace ReDefinition.Atmospheres.TimeBase
{
    // THE CLASS TABLE (P10-v4 2.2, computed ONCE from P2's T2 bound per C4; S0-PLAN P15). Class Rn uses every 2^n-th lattice keyframe
    // (dk_n = 600 x 2^n s); a body keeps pace while one keyframe's GPU time (KeyframeGpuMs) fits into F2's GPU budget per real second
    // (GpuMsPerRealSecond = 0.1 ms per frame x 48 fps): keep-pace rate = dk_n x 4.8 / 4.7; with the 1.25 margin 490 / 981 / 1 961 /
    // 3 922x. No R4: its residual position error (2 027 m) fails O3's 0.5 grid-L0 texel (P10-v4 2.2 table). The class rule: the smallest
    // Rn whose margin rate >= the rate, above R3 the warp tier W. KeyframeGpuMs is P2-v3's ESTIMATE; when T2 measures it (P21), the
    // table is re-run once with the measured value and fixed in the build (P10-v4 X10).
    internal static class RateClasses
    {
        internal const double LatticeSeconds = 600.0;
        internal const int FullLevels = 4;
        internal const double KeyframeGpuMs = 4.7;
        internal const double GpuMsPerRealSecond = 4.8;
        internal const double Margin = 1.25;

        // dk_n, the game seconds between the keyframes class Rn uses
        internal static double KeyframeStep(int n)
        {
            if (n < 0 || n >= FullLevels) throw new ArgumentOutOfRangeException("n", "R0..R3 only");
            return LatticeSeconds * (1 << n);
        }

        internal static double KeepPaceRate(int n)
        {
            return KeyframeStep(n) * GpuMsPerRealSecond / KeyframeGpuMs;
        }

        internal static double MarginRate(int n)
        {
            return KeepPaceRate(n) / Margin;
        }

        // The class of a rate (FilteredRate, or s x FilteredRate under the viewer's speed override). A rate that is not a positive finite
        // number (paused, no TimeWarp) is R0's.
        internal static RateClass ClassFor(double rate)
        {
            if (double.IsNaN(rate) || rate <= 0.0) return RateClass.R0;
            for (int n = 0; n < FullLevels; n++)
            {
                if (rate <= MarginRate(n)) return (RateClass)n;
            }
            return RateClass.W;
        }

        // A class for slower rates than another (R0 slowest, W fastest).
        internal static bool Slower(RateClass a, RateClass b)
        {
            return (int)a < (int)b;
        }
    }

    // THE CLASS TRANSITIONS (P10-v4 2.2 "FilteredRate and hysteresis" and "CLASS CHANGES"): the class follows the rate after the rate has
    // stood in the new class for HoldSeconds of REAL time; a pending change toward a slower class names that class as PrefetchClass at once
    // (its keyframes are built while the faster class is still shown). A change that crosses the R3 / W border needs the consumer's blend
    // (>= 0.5 s); a change between R0..R3 needs none (class-n keyframes are a subset of level 0's). Reset (at a cut) drops the history:
    // the next Update takes the rate's class at once (nothing is shown across a cut that could blend).
    internal sealed class RateClassTracker
    {
        internal const double HoldSeconds = 0.5;

        private bool started;
        private RateClass candidate;
        private double candidateSince = double.NaN;

        internal RateClass Current { get; private set; }
        internal RateClass Prefetch { get; private set; }
        internal bool Changed { get; private set; }
        internal bool ChangeNeedsBlend { get; private set; }

        internal void Reset()
        {
            started = false;
            candidateSince = double.NaN;
        }

        internal void Update(double realTime, double rate)
        {
            Changed = false;
            ChangeNeedsBlend = false;
            RateClass target = RateClasses.ClassFor(rate);
            if (!started)
            {
                started = true;
                Current = target;
                Prefetch = target;
                candidate = target;
                candidateSince = double.NaN;
                return;
            }
            if (target == Current)
            {
                candidate = target;
                candidateSince = double.NaN;
                Prefetch = Current;
                return;
            }
            if (target != candidate || double.IsNaN(candidateSince))
            {
                candidate = target;
                candidateSince = realTime;
            }
            Prefetch = RateClasses.Slower(target, Current) ? target : Current;
            if (realTime - candidateSince < HoldSeconds) return;
            RateClass previous = Current;
            Current = target;
            Prefetch = target;
            Changed = true;
            ChangeNeedsBlend = (previous == RateClass.W) != (target == RateClass.W);
            candidateSince = double.NaN;
        }
    }
}
