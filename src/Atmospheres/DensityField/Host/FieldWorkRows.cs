using System;
using System.Globalization;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P20 R4 THE MARCH'S WORK ROWS (FIELD-I1-R4, S0 gate (b)): what the march kernel did per pixel in one frame, measured on the GPU by the
    // kernel MarchWork (March with counters only: the same samples, ReDefinitionAtmospheresFieldMarchBody.cginc) and read back into two
    // RGBAFloat pictures:
    //   steps  (march queries N, of them with cloud, near-tap queries, loop iterations)
    //   stats  (march queries whose density was skipped: 0 since the slabs-first lever (b) was reverted, a net GPU loss (MARCH-REGRESSION);
    //          J computed, J requested, 1 = the loop ran)
    // The march's dispatch is COMPACT under the interleave (cell n, this frame's slot s: thread (i, j) marches pixel (n i + s % n, n j + s / n),
    // (W / n + 7) / 8 x (H / n + 7) / 8 groups of 8 x 8 threads). Rows per marched lattice pixel (a thread whose pixel lies in the target):
    //   samples (N), cloudy, clear (N - cloudy), skipped (of the clear), taps, j_computed, j_requested, iterations, the share of rays whose loop
    //   ran; and THE ACTIVE-LANE SHARE of the march loop: per warp of 32 threads (8 x 4, the A4500's warp over a group's rows 0-3 / 4-7) the
    //   sum of the lanes' iterations over 32 x the warp's largest, pooled as sum / sum over the warps (threads outside the target count as idle
    //   lanes); lanes64 the same over the 8 x 8 group (a 64-wide wave). L4-2 (lane compaction) is allowed only below 0.60 (P4-v4).
    internal sealed class FieldWorkRows
    {
        internal int Threads, Marched;
        internal double Samples, Cloudy, Skipped, Taps, JComputed, JRequested, Iterations;
        internal double Lanes32, Lanes64;

        internal double Per(double v)
        {
            return Threads > 0 ? v / Threads : double.NaN;
        }

        internal double SamplesPerPx { get { return Per(Samples); } }
        internal double CloudyPerPx { get { return Per(Cloudy); } }
        internal double ClearPerPx { get { return Per(Samples - Cloudy); } }
        internal double SkippedPerPx { get { return Per(Skipped); } }
        internal double TapsPerPx { get { return Per(Taps); } }
        internal double JComputedPerPx { get { return Per(JComputed); } }
        internal double JRequestedPerPx { get { return Per(JRequested); } }
        internal double IterationsPerPx { get { return Per(Iterations); } }
        internal double MarchedShare { get { return Threads > 0 ? (double)Marched / Threads : double.NaN; } }

        // The rows of one frame's pictures (width x height texels, 4 floats each, row y at y x width x 4), the interleave cell n and slot.
        internal static FieldWorkRows Reduce(float[] steps, float[] stats, int width, int height, int cell, int slot)
        {
            if (steps == null || stats == null || steps.Length < 4 * width * height || stats.Length < 4 * width * height)
                throw new ArgumentException("the work pictures do not hold width x height RGBA texels");
            int n = Math.Max(1, cell), s = ((slot % (n * n)) + n * n) % (n * n), sx = s % n, sy = s / n;
            int gx = (width / n + 7) / 8, gy = (height / n + 7) / 8;
            var r = new FieldWorkRows();
            double sum32 = 0.0, max32 = 0.0, sum64 = 0.0, max64 = 0.0;
            for (int gj = 0; gj < gy; gj++)
            for (int gi = 0; gi < gx; gi++)
            {
                double gSum = 0.0, gMax = 0.0;
                for (int half = 0; half < 2; half++)
                {
                    double wSum = 0.0, wMax = 0.0;
                    for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int i = 8 * gi + x, j = 8 * gj + 4 * half + y;
                        int px = n > 1 ? n * i + sx : i, py = n > 1 ? n * j + sy : j;
                        if (px >= width || py >= height) continue;
                        int k = 4 * (py * width + px);
                        double it = steps[k + 3];
                        r.Threads++;
                        r.Samples += steps[k];
                        r.Cloudy += steps[k + 1];
                        r.Taps += steps[k + 2];
                        r.Iterations += it;
                        r.Skipped += stats[k];
                        r.JComputed += stats[k + 1];
                        r.JRequested += stats[k + 2];
                        if (stats[k + 3] > 0.5f) r.Marched++;
                        wSum += it;
                        wMax = Math.Max(wMax, it);
                    }
                    sum32 += wSum;
                    max32 += 32.0 * wMax;
                    gSum += wSum;
                    gMax = Math.Max(gMax, wMax);
                }
                sum64 += gSum;
                max64 += 64.0 * gMax;
            }
            r.Lanes32 = max32 > 0.0 ? sum32 / max32 : double.NaN;
            r.Lanes64 = max64 > 0.0 ? sum64 / max64 : double.NaN;
            return r;
        }

        // The rows as (name, value) pairs under a prefix (the probe's Emit, the player's Sink).
        internal void Each(string prefix, Action<string, double> emit)
        {
            emit(prefix + "work.pixels", Threads);
            emit(prefix + "work.samples_per_px", SamplesPerPx);
            emit(prefix + "work.cloudy_per_px", CloudyPerPx);
            emit(prefix + "work.clear_per_px", ClearPerPx);
            emit(prefix + "work.clear_skipped_per_px", SkippedPerPx);
            emit(prefix + "work.taps_per_px", TapsPerPx);
            emit(prefix + "work.j_computed_per_px", JComputedPerPx);
            emit(prefix + "work.j_requested_per_px", JRequestedPerPx);
            emit(prefix + "work.iterations_per_px", IterationsPerPx);
            emit(prefix + "work.marched_share", MarchedShare);
            emit(prefix + "work.active_lanes", Lanes32);
            emit(prefix + "work.active_lanes64", Lanes64);
        }

        internal string Line()
        {
            Func<double, string> f = v => double.IsNaN(v) ? "-" : v.ToString("0.000", CultureInfo.InvariantCulture);
            return "work: " + Threads + " lattice px, samples/px " + f(SamplesPerPx) + " (cloudy " + f(CloudyPerPx) + ", clear " + f(ClearPerPx) + " of them skipped "
                   + f(SkippedPerPx) + "), taps/px " + f(TapsPerPx) + ", J computed/px " + f(JComputedPerPx) + " of requested " + f(JRequestedPerPx)
                   + ", iterations/px " + f(IterationsPerPx) + ", marched " + f(MarchedShare) + ", active lanes " + f(Lanes32) + " (64-wide " + f(Lanes64) + ")";
        }
    }
}
