using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // S0 P20 M1 (FIELD-I1-CHECK merge condition M1: ">= 48 fps on every view, no hitch tied to the builds"; memory fps-48-always-ours)
    // THE FRAME-TIME TAIL of a pose's windows, from every frame (not the batch means of the fps row): the 99th percentile frame time
    // (nearest rank, G0UnitTable.Quantile, as the player's ms_p99 rows), the 1 % LOW (1 000 / the mean of the slowest 1 % of the frames,
    // at least one frame), the longest frame; and THE FRAMES THAT APPLIED A FIELD I1 BUILD: a frame whose interval [start, start + length)
    // holds an apply time (S0FieldHost.ApplyTimesBetween, the same Stopwatch clock as G0Sampler), with the frame after it.
    // D-FPS-3 (with its ADDENDUM): THE ORDINARY TAIL, the p99 of the frames that are neither an applied frame, nor the frame after one, nor a
    // staging frame (a frame whose interval holds a staging time, S0FieldHost.StageTimesBetween), so that the bar does not grow with what it
    // judges; the pose's APPLY BAR max(1 000 / 48 ms, ordinary p99) (S0ApplyLog.BarOf), and the applied frames over it (the applied frame
    // or the frame after it longer than the bar, on the windows' clock). Engine-free.
    internal sealed class S0FrameTail
    {
        // [SRC owner rule D-FPS-8 (2026-12-18, was 48): every view >= 50 fps] the 50 fps floor as a frame time. [CLAUDE] the tail's
        // definitions: p99 by nearest rank (as G0UnitTable / the player's ms_p99), the 1 % low as 1 000 / the mean of the slowest 1 %.
        internal const double FloorMs = 1000.0 / 50.0;

        internal int Frames;
        internal double P99Ms = double.NaN, OnePercentLowFps = double.NaN, MaxMs = double.NaN;
        internal int BuildFrames, BuildFramesOver48;
        internal double BuildFrameMsMax = double.NaN, BuildFrameMsMean = double.NaN, AfterBuildFrameMsMax = double.NaN;
        // D-FPS-3: the ordinary frames (count, p99), the pose's apply bar and the applied frames over it
        internal int OrdinaryFrames, StageFrames, BuildFramesOverBar;
        internal double OrdinaryP99Ms = double.NaN;
        internal double ApplyBarMs { get { return ReDefinition.Atmospheres.DensityField.Host.S0ApplyLog.BarOf(OrdinaryP99Ms); } }

        internal static S0FrameTail Of(IList<double[]> startS, IList<double[]> ms, IList<double> applyS)
        {
            return Of(startS, ms, applyS, new double[0]);
        }

        // startS / ms: per frame its start (Stopwatch seconds) and length (ms), in order, one array pair per window; applyS / stageS: the
        // apply and staging times (Stopwatch seconds) of the same span.
        internal static S0FrameTail Of(IList<double[]> startS, IList<double[]> ms, IList<double> applyS, IList<double> stageS)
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
            var ordinary = new List<double>();
            var appliedAt = new List<bool[]>();
            for (int w = 0; w < ms.Count; w++)
            {
                double[] s = startS[w], m = ms[w];
                var applied = new bool[m.Length];
                for (int i = 0; i < m.Length; i++)
                {
                    if (double.IsNaN(m[i])) continue;
                    applied[i] = Holds(applyS, s[i], m[i]);
                }
                appliedAt.Add(applied);
                for (int i = 0; i < m.Length; i++)
                {
                    if (double.IsNaN(m[i])) continue;
                    bool staged = Holds(stageS, s[i], m[i]);
                    if (staged) t.StageFrames++;
                    if (applied[i] || (i > 0 && applied[i - 1]) || staged) continue;
                    ordinary.Add(m[i]);
                }
            }
            t.OrdinaryFrames = ordinary.Count;
            if (ordinary.Count > 0)
            {
                ordinary.Sort();
                t.OrdinaryP99Ms = G0UnitTable.Quantile(ordinary, 0.99);
            }
            double bar = t.ApplyBarMs;
            for (int w = 0; w < ms.Count; w++)
            {
                double[] m = ms[w];
                bool[] applied = appliedAt[w];
                for (int i = 0; i < m.Length; i++)
                {
                    if (double.IsNaN(m[i]) || !applied[i]) continue;
                    bool overBar = m[i] > bar || (i + 1 < m.Length && m[i + 1] > bar);
                    if (overBar) t.BuildFramesOverBar++;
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

        // a time of the list within the frame [start, start + length)
        private static bool Holds(IList<double> times, double startS, double lengthMs)
        {
            foreach (double a in times)
                if (a >= startS && a < startS + lengthMs / 1000.0) return true;
            return false;
        }
    }
}
