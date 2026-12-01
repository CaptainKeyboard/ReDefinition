using System;

namespace ReDefinition.Atmospheres
{
    // ITEM 9.1, THE SKY CLOCK (konzepte/9.md (d), INTEGRATION I6): the time the clouds live and drift by. It advances with the game's universal time, not with the
    // real frame time: it stops in pause (the real-time clock ran on there) and follows warp, capped at MaxRate times the real rate (dS = dUT x min(1, MaxRate / warp)),
    // so at 1x the clouds move with the weather maps and under warp they live faster without turning to noise. A jump of UT (a cut: a load, a switch of vessel,
    // the probe's pinned time) advances nothing. It drives the life phase, the layers' drift, the noise's drift and the motion vectors (OwnCloudModule.Run).
    // No Unity type here (the tests).
    internal sealed class SkyClock
    {
        // The largest rate of the clouds' life against real time (konzepte/9.md: R = 60).
        internal const double MaxRate = 60.0;

        private double lastUt = double.NaN;

        // The sky's seconds of this frame: the universal time's advance since the last call, capped by the warp; 0 at the first call, at a cut, in pause and for
        // a step back in time.
        internal double Step(double ut, double warpRate, bool cut)
        {
            double last = lastUt;
            lastUt = ut;
            if (double.IsNaN(last) || cut || double.IsNaN(ut) || double.IsInfinity(ut)) return 0.0;
            double d = ut - last;
            if (!(d > 0.0)) return 0.0;
            double warp = warpRate > 1.0 ? warpRate : 1.0;
            return d * Math.Min(1.0, MaxRate / warp);
        }

        // Starts again at a time (a new body or stack): the next step counts from there.
        internal void Reset(double ut)
        {
            lastUt = ut;
        }
    }
}
