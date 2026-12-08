using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // The mean of a set of batch means, their spread and the 95 % half-width of the mean (P9-v4 2.1: h = t(0.975, n - 1) x s_b / sqrt(n)).
    internal struct BatchSummary
    {
        internal double Mean;
        internal double Sd;
        internal double HalfWidth;
        // The batches that held at least one sample.
        internal int Count;

        internal static readonly BatchSummary None = new BatchSummary { Mean = double.NaN, Sd = double.NaN, HalfWidth = double.NaN, Count = 0 };
    }

    // An on-minus-off difference of two summaries with its 95 % half-width (Welch: the two conditions may differ in spread and batch count).
    internal struct BatchDifference
    {
        internal double Mean;
        internal double HalfWidth;
        internal double Df;
    }

    // The arithmetic of the measured base of G0 (P9-v4 3.1 T1): a window of W seconds is cut into 10 batches by time, each batch's mean is
    // one sample, and the windows of one condition pool their batches. Pure functions, tested without the game (G0StatsTests).
    internal static class G0Stats
    {
        internal const int Batches = 10;

        // The frame-time budget at 48 fps (C rule 20), milliseconds.
        internal const double FrameBudgetMs = 1000.0 / 48.0;

        // P9-v4 3.1 T1's method criteria.
        internal const double GpuHalfWidthLimitMs = 0.22;
        internal const double MainHalfWidthLimitMs = 0.3;
        internal const double DummyAbsoluteLimitMs = 0.3;
        internal const double DummyHalfWidthFactor = 3.0;
        internal const double ProfilerGpuLimitMs = 0.05;
        internal const double ProfilerMainLimitMs = 0.1;

        // Student's t at the 0.975 quantile for 1 to 30 degrees of freedom (standard tables).
        private static readonly double[] T975 =
        {
            12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228, 2.201, 2.179, 2.160, 2.145, 2.131,
            2.120, 2.110, 2.101, 2.093, 2.086, 2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042
        };

        // t(0.975, df); a fractional df (Welch) is interpolated in the table; above 30 the Cornish-Fisher expansion of the normal quantile
        // (error below 0.001 at df 30). NaN below one degree of freedom.
        internal static double TQuantile975(double df)
        {
            if (double.IsNaN(df) || df < 1.0) return double.NaN;
            if (df <= 30.0)
            {
                int whole = (int)Math.Floor(df);
                double frac = df - whole;
                double lower = T975[whole - 1];
                if (frac <= 0.0 || whole >= 30) return lower;
                double upper = T975[whole];
                return lower + (upper - lower) * frac;
            }
            const double z = 1.959963985;
            double z3 = z * z * z, z5 = z3 * z * z;
            return z + (z3 + z) / (4.0 * df) + (5.0 * z5 + 16.0 * z3 + 3.0 * z) / (96.0 * df * df);
        }

        // The batch means of values sampled at times: batch b holds the samples with t0 + b w / n <= t < t0 + (b + 1) w / n. A batch
        // without a sample is NaN.
        internal static double[] BatchMeans(IList<double> times, IList<double> values, double t0, double windowSeconds, int batches = Batches)
        {
            if (times == null || values == null || times.Count != values.Count) throw new ArgumentException("times and values must be of one length");
            if (batches < 1 || !(windowSeconds > 0.0)) throw new ArgumentException("a window needs a length and at least one batch");
            var sum = new double[batches];
            var count = new int[batches];
            double width = windowSeconds / batches;
            for (int i = 0; i < times.Count; i++)
            {
                double v = values[i];
                if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                double offset = times[i] - t0;
                if (offset < 0.0 || offset >= windowSeconds) continue;
                int b = Math.Min(batches - 1, (int)(offset / width));
                sum[b] += v;
                count[b]++;
            }
            var means = new double[batches];
            for (int b = 0; b < batches; b++) means[b] = count[b] > 0 ? sum[b] / count[b] : double.NaN;
            return means;
        }

        // Mean, spread and half-width of a set of batch means (NaN entries are left out). One batch has a mean and no spread.
        internal static BatchSummary Summarise(IEnumerable<double> batchMeans)
        {
            var list = new List<double>();
            if (batchMeans != null)
            {
                foreach (double v in batchMeans)
                {
                    if (!double.IsNaN(v) && !double.IsInfinity(v)) list.Add(v);
                }
            }
            if (list.Count == 0) return BatchSummary.None;
            double mean = 0.0;
            foreach (double v in list) mean += v;
            mean /= list.Count;
            if (list.Count == 1) return new BatchSummary { Mean = mean, Sd = double.NaN, HalfWidth = double.NaN, Count = 1 };
            double ss = 0.0;
            foreach (double v in list) ss += (v - mean) * (v - mean);
            double sd = Math.Sqrt(ss / (list.Count - 1));
            return new BatchSummary { Mean = mean, Sd = sd, HalfWidth = TQuantile975(list.Count - 1) * sd / Math.Sqrt(list.Count), Count = list.Count };
        }

        // On minus off with the Welch half-width; NaN where either side has fewer than two batches.
        internal static BatchDifference Difference(BatchSummary on, BatchSummary off)
        {
            var d = new BatchDifference { Mean = on.Mean - off.Mean, HalfWidth = double.NaN, Df = double.NaN };
            if (on.Count < 2 || off.Count < 2) return d;
            double a = on.Sd * on.Sd / on.Count, b = off.Sd * off.Sd / off.Count;
            double se2 = a + b;
            if (se2 <= 0.0)
            {
                d.HalfWidth = 0.0;
                d.Df = on.Count + off.Count - 2;
                return d;
            }
            d.Df = se2 * se2 / (a * a / (on.Count - 1) + b * b / (off.Count - 1));
            d.HalfWidth = TQuantile975(d.Df) * Math.Sqrt(se2);
            return d;
        }

        // P9-v4 3.1 T1: the stand-in's on-minus-off agrees with its direct timing when the two differ by no more than 3 x the half-width of
        // that difference (the two half-widths combined) and no more than 0.3 ms. False where a number is missing.
        internal static bool StandInAgrees(BatchDifference onMinusOff, BatchSummary direct, out double gapMs, out double gapHalfWidthMs)
        {
            gapMs = onMinusOff.Mean - direct.Mean;
            double hd = double.IsNaN(direct.HalfWidth) ? 0.0 : direct.HalfWidth;
            gapHalfWidthMs = double.IsNaN(onMinusOff.HalfWidth) ? double.NaN : Math.Sqrt(onMinusOff.HalfWidth * onMinusOff.HalfWidth + hd * hd);
            if (double.IsNaN(gapMs) || double.IsNaN(gapHalfWidthMs)) return false;
            return Math.Abs(gapMs) <= DummyHalfWidthFactor * gapHalfWidthMs && Math.Abs(gapMs) <= DummyAbsoluteLimitMs;
        }

        // The window length (seconds) for the rest of a view: the half-width falls about as 1 / sqrt(W) (P9-v4 2.1), so the shortest of
        // the lengths offered whose predicted half-width meets the limit, else the longest. The measured length when the half-width is
        // unknown.
        internal static double WindowFor(double measuredHalfWidth, double measuredWindowSeconds, double limit, IList<double> lengths)
        {
            if (lengths == null || lengths.Count == 0) return measuredWindowSeconds;
            if (double.IsNaN(measuredHalfWidth) || measuredHalfWidth <= limit) return measuredWindowSeconds;
            foreach (double w in lengths)
            {
                if (w < measuredWindowSeconds) continue;
                if (measuredHalfWidth * Math.Sqrt(measuredWindowSeconds / w) <= limit) return w;
            }
            return lengths[lengths.Count - 1];
        }

        // The window for two quantities with their own limits (G and M, P9-v4 3.1 T1): the larger ratio of half-width to limit decides; a
        // missing half-width does not count. The measured length where neither is known.
        internal static double WindowForBoth(double hwA, double limitA, double hwB, double limitB, double measuredWindowSeconds, IList<double> lengths)
        {
            double ra = double.IsNaN(hwA) || !(limitA > 0.0) ? double.NaN : hwA / limitA;
            double rb = double.IsNaN(hwB) || !(limitB > 0.0) ? double.NaN : hwB / limitB;
            double r = double.IsNaN(ra) ? rb : double.IsNaN(rb) ? ra : Math.Max(ra, rb);
            return WindowFor(r, measuredWindowSeconds, 1.0, lengths);
        }

        // Which resource bounds the frame, from the base means (fix round 2): "gpu" where G exceeds M by more than the margin, "main" where M
        // exceeds G by more than it, "balanced" between, "unknown" where either is missing. The margin is the larger of 0.5 ms and 5 % of the
        // frame time. A stand-in on the other resource hides in that resource's idle time, so its agreement is judged only where it is the
        // bounding one (plausibility check F6).
        internal static string Bound(double frameMs, double mainMs, double gpuMs)
        {
            if (double.IsNaN(mainMs) || double.IsNaN(gpuMs)) return "unknown";
            double margin = Math.Max(0.5, double.IsNaN(frameMs) ? 0.0 : 0.05 * frameMs);
            if (gpuMs - mainMs > margin) return "gpu";
            if (mainMs - gpuMs > margin) return "main";
            return "balanced";
        }

        // The budget left at 48 fps once the base and the slack are spent: B = 20.83 - s - X (P9-v4 2.1), X = G, M or R.
        internal static double Budget(double slackMs, double baseMs)
        {
            return FrameBudgetMs - slackMs - baseMs;
        }

        // The slack of the frame model T = max(M, R, G) + s; a missing part is left out of the max.
        internal static double Slack(double frameMs, double mainMs, double renderMs, double gpuMs)
        {
            double max = double.NaN;
            foreach (double v in new[] { mainMs, renderMs, gpuMs })
            {
                if (double.IsNaN(v)) continue;
                max = double.IsNaN(max) ? v : Math.Max(max, v);
            }
            return double.IsNaN(max) ? double.NaN : frameMs - max;
        }

        // The number of blits the dummy pass needs for the target time, from a measured time with a known count; at least 1, at most the cap.
        internal static int ScaleCount(int count, double measuredMs, double targetMs, int cap)
        {
            if (count < 1) count = 1;
            if (double.IsNaN(measuredMs) || measuredMs <= 0.0) return count;
            double scaled = count * targetMs / measuredMs;
            return Math.Max(1, Math.Min(cap, (int)Math.Round(scaled)));
        }
    }
}
