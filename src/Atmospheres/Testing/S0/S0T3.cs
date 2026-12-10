using System;
using System.Collections.Generic;
using System.Globalization;

namespace ReDefinition.Atmospheres
{
    // S0 P09 T3 GAME-PLAYER IMAGE PARITY (P9-v4 3.6 T3; C rule 19: player look verdicts only for kinds where T3 passed). The comparator of two
    // images of the same frame (the game's capture and the player's replay; on the cloud buffer or on the composited pre-upscale frame).
    // FAILS IF (P9-v4 3.6, after H = 64 frames):
    //   (1) the per-pixel relative difference at the 99.9th percentile > 1e-3, or
    //   (2) its mean > 1e-4, or
    //   (3) any 40 x 40 tile's mean differs by > 0.5 %, or
    //   (4) FLIP mean > 0.01.
    // A failure is a defect, never a tolerance (P9-v4 3.6).
    // DEFINITIONS (Claude; the planner names the bars, not the formulas): per element r = |a - b| / max(|a|, |b|, Floor) with Floor = 1e-6
    // (only so that 0 against 0 is 0 and a denormal does not divide; any difference of a visible value counts relatively); per pixel the
    // largest r over the compared channels; (3) per tile and channel the relative difference of the two tile means (same Floor), tiles of
    // 40 x 40 from the image's origin, the partial tiles at the right / top edge included. A NaN or Inf in either image where the other is
    // finite fails. (4) is computed outside C# by NVIDIA's reference implementation (tools/s0_t3_flip.py: flip-evaluator, LDR-FLIP on
    // the values clamped to [0, 1] as sRGB display values: KSP renders in Gamma space) and passed in as flipMean. A T3 PASS needs all four
    // criteria (P09-CHECK N2): without FLIP the result is incomplete and never passed (NoFailure says only that no computed one failed).
    internal sealed class S0T3Result
    {
        internal int Pixels, NonFinite;
        internal double P999, Mean, MaxTile, MaxAbs, FlipMean = double.NaN;
        internal bool FlipComputed;
        internal readonly List<string> Failures = new List<string>();

        // No computed criterion failed (FLIP may be missing: no T3 verdict yet).
        internal bool NoFailure { get { return Failures.Count == 0; } }
        // All four criteria computed.
        internal bool Complete { get { return FlipComputed; } }
        // THE T3 PASS (P09-CHECK N2): all four criteria computed and none failed; never without FLIP.
        internal bool Passed { get { return Complete && NoFailure; } }

        internal string Line()
        {
            return "p99.9 " + P999.ToString("G4", CultureInfo.InvariantCulture) + ", mean " + Mean.ToString("G4", CultureInfo.InvariantCulture)
                   + ", max tile " + MaxTile.ToString("G4", CultureInfo.InvariantCulture) + ", max abs " + MaxAbs.ToString("G4", CultureInfo.InvariantCulture)
                   + ", non-finite " + NonFinite + ", FLIP " + (FlipComputed ? FlipMean.ToString("G4", CultureInfo.InvariantCulture) : "not computed")
                   + (!NoFailure ? ": FAILS " + string.Join("; ", Failures.ToArray()) : Passed ? ": PASSES" : ": no computed criterion failed, INCOMPLETE (FLIP not computed)");
        }
    }

    internal static class S0T3
    {
        internal const double P999Bar = 1e-3, MeanBar = 1e-4, TileBar = 0.005, FlipBar = 0.01, Floor = 1e-6;
        internal const int Tile = 40;
        // the injected change of the done criterion (S0-PLAN P09 "flags an injected 1e-3 change")
        internal const double Injected = 1e-3;

        internal static double Relative(double a, double b)
        {
            return Math.Abs(a - b) / Math.Max(Math.Max(Math.Abs(a), Math.Abs(b)), Floor);
        }

        // reference and test: width x height pixels of channels values each (the same layout); compared: the first `use` channels
        // (3 = colour without alpha, 4 = with). flipMean: NaN when not computed.
        internal static S0T3Result Compare(float[] reference, float[] test, int width, int height, int channels, int use, double flipMean = double.NaN)
        {
            if (reference == null || test == null) throw new ArgumentNullException(reference == null ? "reference" : "test");
            int n = width * height;
            if (reference.Length != n * channels || test.Length != n * channels)
                throw new ArgumentException("the images have " + reference.Length + " / " + test.Length + " values, not " + n + " x " + channels);
            if (use < 1 || use > channels) throw new ArgumentOutOfRangeException("use");
            var r = new S0T3Result { Pixels = n };
            var perPixel = new float[n];
            double sum = 0.0;
            for (int i = 0; i < n; i++)
            {
                double m = 0.0;
                for (int c = 0; c < use; c++)
                {
                    float a = reference[i * channels + c], b = test[i * channels + c];
                    bool fa = !float.IsNaN(a) && !float.IsInfinity(a), fb = !float.IsNaN(b) && !float.IsInfinity(b);
                    if (!fa || !fb)
                    {
                        // both the same non-finite value is no difference; anything else is
                        if (!(fa == fb && (a.Equals(b))))
                        {
                            r.NonFinite++;
                            m = double.PositiveInfinity;
                        }
                        continue;
                    }
                    r.MaxAbs = Math.Max(r.MaxAbs, Math.Abs((double)a - b));
                    m = Math.Max(m, Relative(a, b));
                }
                perPixel[i] = (float)m;
                sum += double.IsInfinity(m) ? 0.0 : m;
            }
            r.Mean = sum / n;
            r.P999 = Percentile(perPixel, 0.999);
            r.MaxTile = MaxTileDifference(reference, test, width, height, channels, use);
            if (!double.IsNaN(flipMean))
            {
                r.FlipComputed = true;
                r.FlipMean = flipMean;
            }
            if (r.NonFinite > 0) r.Failures.Add(r.NonFinite + " non-finite values where the other image has another");
            if (r.P999 > P999Bar) r.Failures.Add("p99.9 relative " + r.P999.ToString("G4", CultureInfo.InvariantCulture) + " > " + P999Bar);
            if (r.Mean > MeanBar) r.Failures.Add("mean relative " + r.Mean.ToString("G4", CultureInfo.InvariantCulture) + " > " + MeanBar);
            if (r.MaxTile > TileBar) r.Failures.Add("a 40 x 40 tile mean differs by " + r.MaxTile.ToString("G4", CultureInfo.InvariantCulture) + " > " + TileBar);
            if (r.FlipComputed && r.FlipMean > FlipBar) r.Failures.Add("FLIP mean " + r.FlipMean.ToString("G4", CultureInfo.InvariantCulture) + " > " + FlipBar);
            return r;
        }

        // The q-quantile (nearest rank) of the per-pixel values.
        internal static double Percentile(float[] values, double q)
        {
            if (values.Length == 0) return 0.0;
            var sorted = (float[])values.Clone();
            Array.Sort(sorted);
            int rank = (int)Math.Ceiling(q * sorted.Length) - 1;
            return sorted[Math.Max(0, Math.Min(sorted.Length - 1, rank))];
        }

        internal static double MaxTileDifference(float[] a, float[] b, int width, int height, int channels, int use)
        {
            double worst = 0.0;
            var sa = new double[use];
            var sb = new double[use];
            for (int ty = 0; ty < height; ty += Tile)
            for (int tx = 0; tx < width; tx += Tile)
            {
                Array.Clear(sa, 0, use);
                Array.Clear(sb, 0, use);
                int count = 0;
                for (int y = ty; y < Math.Min(height, ty + Tile); y++)
                for (int x = tx; x < Math.Min(width, tx + Tile); x++)
                {
                    int i = (y * width + x) * channels;
                    for (int c = 0; c < use; c++)
                    {
                        float va = a[i + c], vb = b[i + c];
                        if (float.IsNaN(va) || float.IsInfinity(va) || float.IsNaN(vb) || float.IsInfinity(vb)) continue;
                        sa[c] += va;
                        sb[c] += vb;
                    }
                    count++;
                }
                for (int c = 0; c < use; c++) worst = Math.Max(worst, Relative(sa[c] / count, sb[c] / count));
            }
            return worst;
        }

        // A copy with every value scaled by (1 + rel): the injected change of the done criterion.
        internal static float[] Inject(float[] values, double rel)
        {
            var o = new float[values.Length];
            for (int i = 0; i < o.Length; i++) o[i] = (float)(values[i] * (1.0 + rel));
            return o;
        }
    }

    // S0 P09 T1b (P9-v4 3.3): "the same composite kernel injected in the game and run in the player at the same pixel count. FAILS IF the
    // cost differs > 10 % (then S0's ms come from the in-game confirming run only)". THE KERNEL PAIR: the field's recorded frame (every pass
    // FieldHostRenderer records: light fill, merged distance, march, accumulate, depth write + composite = the segments
    // Atmospheres/Field/<pass>) replayed from ONE capture (S0CaptureReplay: the same constants, restored resources, scene colour and depth),
    // held at the capture's last pose: (a) injected into the game's flight camera by S0Probe (the live host off), (b) run in the player.
    // Both sum the same segments over >= 1 000 frames. The factor game / player converts player ms into game ms (P9-v4 3.3 PASS "via
    // the T1b factor") only when T1b passes.
    internal static class S0T1b
    {
        internal const double Bar = 0.10;

        // |player - game| / game, the verdict and the factor game / player.
        internal static bool Passes(double gameMs, double playerMs, out double difference, out double factor)
        {
            difference = Math.Abs(playerMs - gameMs) / gameMs;
            factor = gameMs / playerMs;
            return gameMs > 0.0 && playerMs > 0.0 && !double.IsNaN(difference) && difference <= Bar;
        }
    }
}
