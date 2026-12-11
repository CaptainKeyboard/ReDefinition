using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.TimeBase
{
    // One 1 s window of the line fit.
    internal struct WindowFit
    {
        internal int Frames;
        // the mean per-frame increment of the fitted value: (last - first) / (frames - 1)
        internal double MeanIncrement;
        // the largest and the root-mean-square distance of a frame from the least-squares line
        internal double MaxResidual;
        internal double RmsResidual;

        // the K5 bar's measure: the largest residual over the mean per-frame increment (NaN when the value stood still)
        internal double MaxRelative
        {
            get { return MeanIncrement != 0.0 ? MaxResidual / Math.Abs(MeanIncrement) : double.NaN; }
        }

        internal double RmsRelative
        {
            get { return MeanIncrement != 0.0 ? RmsResidual / Math.Abs(MeanIncrement) : double.NaN; }
        }
    }

    // THE TIME BASE'S SMOOTHNESS (P10-v4 WP1 done; S0-PLAN P15 done "K5 rows: line-fit residual <= 2 % per 1 s window at 1x, 4x,
    // 1 000x, 100 000x"): at a constant rate RenderUt over every 1 s window lies on a least-squares line in Time.time with a residual of
    // at most 2 % of the mean per-frame increment. The windows are consecutive 1 s spans of REAL time (Time.realtimeSinceStartup), so a
    // window holds the frames of one real second also under physics warp (where Time.time runs 4x). The residual is the LARGEST distance of
    // a frame from the window's line (the stricter reading of "residual"); the RMS is reported beside it. Both axes are taken relative to
    // the window's first frame before the fit (UT up to 1e9 s keeps its double precision in the differences).
    internal static class LineFit
    {
        internal const double WindowSeconds = 1.0;
        internal const double MaxRelativeResidual = 0.02;
        internal const int MinFrames = 3;

        // The least-squares line through (x[i], y[i]) for i in [start, start + count) and the frames' distances from it.
        internal static WindowFit Fit(IList<double> x, IList<double> y, int start, int count)
        {
            var w = new WindowFit { Frames = count, MeanIncrement = double.NaN, MaxResidual = double.NaN, RmsResidual = double.NaN };
            if (count < MinFrames) return w;
            double x0 = x[start], y0 = y[start];
            double sx = 0.0, sy = 0.0;
            for (int i = start; i < start + count; i++)
            {
                sx += x[i] - x0;
                sy += y[i] - y0;
            }
            double mx = sx / count, my = sy / count;
            double sxx = 0.0, sxy = 0.0;
            for (int i = start; i < start + count; i++)
            {
                double dx = x[i] - x0 - mx, dy = y[i] - y0 - my;
                sxx += dx * dx;
                sxy += dx * dy;
            }
            double slope = sxx > 0.0 ? sxy / sxx : 0.0;
            double max = 0.0, sq = 0.0;
            for (int i = start; i < start + count; i++)
            {
                double dx = x[i] - x0 - mx, dy = y[i] - y0 - my;
                double res = Math.Abs(dy - slope * dx);
                if (res > max) max = res;
                sq += res * res;
            }
            w.MaxResidual = max;
            w.RmsResidual = Math.Sqrt(sq / count);
            w.MeanIncrement = (y[start + count - 1] - y0) / (count - 1);
            return w;
        }

        // The fits of consecutive windows of `seconds` of real time (by the frames' real times), each with at least MinFrames frames. A
        // window is closed by the first frame `seconds` or more after its first frame, which opens the next; the frames after the last
        // closed window (less than `seconds`) are left out.
        internal static List<WindowFit> Windows(IList<double> realTime, IList<double> x, IList<double> y, double seconds)
        {
            if (realTime.Count != x.Count || x.Count != y.Count) throw new ArgumentException("one real time, x and y per frame");
            var fits = new List<WindowFit>();
            int n = realTime.Count;
            if (n == 0 || !(seconds > 0.0)) return fits;
            int start = 0;
            for (int i = 1; i < n; i++)
            {
                if (realTime[i] - realTime[start] < seconds) continue;
                int count = i - start;
                if (count >= MinFrames) fits.Add(Fit(x, y, start, count));
                start = i;
            }
            return fits;
        }

        // The largest MaxRelative over the windows (NaN if there is none).
        internal static double WorstRelative(List<WindowFit> fits)
        {
            double worst = double.NaN;
            foreach (WindowFit w in fits)
            {
                double r = w.MaxRelative;
                if (double.IsNaN(r)) continue;
                worst = double.IsNaN(worst) ? r : Math.Max(worst, r);
            }
            return worst;
        }
    }
}
