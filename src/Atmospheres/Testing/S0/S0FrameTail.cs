using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // S0 P20 M1 (FIELD-I1-CHECK merge condition M1: ">= 48 fps on every view, no hitch tied to the builds"; memory fps-48-always-ours)
    // THE FRAME-TIME TAIL of a pose's windows, from every frame (not the batch means of the fps row): the 99th percentile frame time
    // (nearest rank, G0UnitTable.Quantile, as the player's ms_p99 rows), the 1 % LOW (1 000 / the mean of the slowest 1 % of the frames,
    // at least one frame), the longest frame; and THE FRAMES THAT APPLIED A FIELD I1 BUILD: a frame whose interval [start, start + length)
    // holds an apply time (S0FieldHost.ApplyTimesBetween, the same Stopwatch clock as G0Sampler), with the frame after it. Engine-free.
    internal sealed class S0FrameTail
    {
        // [SRC owner rule, memory fps-48-always-ours: every view >= 48 fps] the 48 fps floor as a frame time. [CLAUDE] the tail's
        // definitions: p99 by nearest rank (as G0UnitTable / the player's ms_p99), the 1 % low as 1 000 / the mean of the slowest 1 %.
        internal const double FloorMs = 1000.0 / 48.0;

        internal int Frames;
        internal double P99Ms = double.NaN, OnePercentLowFps = double.NaN, MaxMs = double.NaN;
        internal int BuildFrames, BuildFramesOver48;
        internal double BuildFrameMsMax = double.NaN, BuildFrameMsMean = double.NaN, AfterBuildFrameMsMax = double.NaN;

        // startS / ms: per frame its start (Stopwatch seconds) and length (ms), in order, one array pair per window; applyS: the apply
        // times (Stopwatch seconds) of the same span.
        internal static S0FrameTail Of(IList<double[]> startS, IList<double[]> ms, IList<double> applyS)
        {
            var t = new S0FrameTail();
            var all = new List<double>();
            for (int w = 0; w < ms.Count; w++)
                foreach (double v in ms[w])
                    if (!double.IsNaN(v)) all.Add(v);
            t.Frames = all.Count;
            if (all.Count > 0)
            {
                all.Sort();
                t.P99Ms = G0UnitTable.Quantile(all, 0.99);
                t.MaxMs = all[all.Count - 1];
                int k = Math.Max(1, (int)Math.Ceiling(0.01 * all.Count));
                double sum = 0.0;
                for (int i = all.Count - k; i < all.Count; i++) sum += all[i];
                t.OnePercentLowFps = 1000.0 / (sum / k);
            }
            double buildSum = 0.0;
            for (int w = 0; w < ms.Count; w++)
            {
                double[] s = startS[w], m = ms[w];
                for (int i = 0; i < m.Length; i++)
                {
                    if (double.IsNaN(m[i])) continue;
                    bool applied = false;
                    foreach (double a in applyS)
                        if (a >= s[i] && a < s[i] + m[i] / 1000.0) applied = true;
                    if (!applied) continue;
                    t.BuildFrames++;
                    buildSum += m[i];
                    t.BuildFrameMsMax = double.IsNaN(t.BuildFrameMsMax) ? m[i] : Math.Max(t.BuildFrameMsMax, m[i]);
                    bool over = m[i] > FloorMs;
                    if (i + 1 < m.Length && !double.IsNaN(m[i + 1]))
                    {
                        t.AfterBuildFrameMsMax = double.IsNaN(t.AfterBuildFrameMsMax) ? m[i + 1] : Math.Max(t.AfterBuildFrameMsMax, m[i + 1]);
                        over |= m[i + 1] > FloorMs;
                    }
                    if (over) t.BuildFramesOver48++;
                }
            }
            if (t.BuildFrames > 0) t.BuildFrameMsMean = buildSum / t.BuildFrames;
            return t;
        }
    }
}
