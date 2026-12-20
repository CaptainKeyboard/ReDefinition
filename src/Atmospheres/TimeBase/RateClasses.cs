using System;

namespace ReDefinition.Atmospheres.TimeBase
{
    // THE CLASS TABLE (P10-v4 2.2, computed ONCE from P2's T2 per C4; S0-PLAN P15, P21). Class Rn uses every 2^n-th lattice keyframe
    // (dk_n = 2^n dk_0 on the body's lattice, G6 WeatherLattice; Kerbin 600 x 2^n s); a class-n keyframe builds 2^n new skeleton rasters, so its GPU time is C_n = KeyframeGpuMs + (2^n - 1) x
    // RasterGpuMs (P10-v4 2.2); a body keeps pace while C_n fits into the generator's GPU budget per real second (GpuMsPerRealSecond; GPF-1
    // item 1: b_gen 0.5 ms per frame x 50 fps, D-GF-15): keep-pace rate = dk_n x GpuMsPerRealSecond / C_n (Kerbin: see the constants). No R4: its residual position error (2 027 m) fails O3's 0.5 grid-L0 texel (P10-v4 2.2
    // table). The class rule: the smallest Rn whose margin rate >= the rate, above R3 the warp tier W.
    // KeyframeGpuMs and RasterGpuMs [MEASURED] P21 T2 (player scene p21-t2, run p21-t2b 2026-12-14, RTX A4500, proxy GPU timestamps, exclusive
    // GPU lock): the median of 6 steady production keyframes (GeneratorI1Host: raster + init + trace + upsample + regime pass; lost
    // timestamps counted with their kind's mean) and the median per-raster time. Fixed in the build (P10-v4 X10); replaces P2-v3's 4.7 ms
    // estimate.
    internal static class RateClasses
    {
        internal const int FullLevels = WeatherLattice.FullLevels;
        // GPF-1 item 1 (DESIGN-GPU-FIELD 7.3, D-GF-11, D-GF-33): the generator at raster 128 / nodes 170 / grid L0 512 - KeyframeGpuMs and
        // RasterGpuMs [MEASURED] rdf-res-cost on the GPF-1 build (gpf1-512-rdfcost3, 2026-12-20: median of 4 steady R0 keyframes, the trace in
        // slices of RdfGridSequencer.DefaultTraceSlice, records off; D-GF-11's variant D2 measured 199 ms without slices), the budget b_gen
        // 0.5 ms per frame x 50 fps (D-GF-15): keep-pace 93 / 184 / 360 / 689x, with the margin 75 / 148 / 288 / 551x (stock 50x R0, 100x R1,
        // 1 000x W)
        internal const double KeyframeGpuMs = 160.727;
        internal const double RasterGpuMs = 1.917;
        internal const double GpuMsPerRealSecond = 25.0;
        internal const double Margin = 1.25;

        // C_n: one class-n keyframe's GPU time (ms)
        internal static double ClassKeyframeGpuMs(int n)
        {
            if (n < 0 || n >= FullLevels) throw new ArgumentOutOfRangeException("n", "R0..R3 only");
            return KeyframeGpuMs + ((1 << n) - 1) * RasterGpuMs;
        }

        // G6: the keep-pace rate on a body's lattice (dk_n is the body's: a slow rotator keeps pace to a higher rate)
        internal static double KeepPaceRate(int n, WeatherLattice lattice)
        {
            return lattice.KeyframeStep(n) * GpuMsPerRealSecond / ClassKeyframeGpuMs(n);
        }

        internal static double MarginRate(int n, WeatherLattice lattice)
        {
            return KeepPaceRate(n, lattice) / Margin;
        }

        // The class of a rate (FilteredRate, or s x FilteredRate under the viewer's speed override) on a body's lattice. A rate that is not
        // a positive finite number (paused, no TimeWarp) is R0's.
        internal static RateClass ClassFor(double rate, WeatherLattice lattice)
        {
            if (double.IsNaN(rate) || rate <= 0.0) return RateClass.R0;
            for (int n = 0; n < FullLevels; n++)
            {
                if (rate <= MarginRate(n, lattice)) return (RateClass)n;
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

        // G6: the bound body's lattice (TimeCore.Lattice; the reference lattice until a body binds)
        internal WeatherLattice Lattice = WeatherLattice.Reference;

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
            RateClass target = RateClasses.ClassFor(rate, Lattice);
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
