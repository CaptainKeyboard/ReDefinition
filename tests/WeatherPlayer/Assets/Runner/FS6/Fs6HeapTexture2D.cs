using System;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/HeapTexture2D.cs as of 2026-12-06
    // (the FS6 product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField
    // (CellularNoise). FS7 changes the product code; the product file is the source.
    //
    // S0 FS2 (FS1-CHECK rank 1, fix A): the 2D HEAP CHANNELS of the one field in their own LARGE periodic 2D texture instead of tile A's
    // 1536 m period: R = the Cu heap channel (HeapRecipe), G = the Sc dome channel. Size x texel = the period (4096 x 12 m = 49.2 km), so
    // no structure of the heap layout repeats inside any view below orbit, and at orbit the rotation against the other tiles, the map warp
    // and the clustering hide the 49 km period. Stored as RG16 UNorm (the coarse-mip precision item of FS1-CHECK rank 9: 8-bit coarse mips
    // divided by a small sigma_box quantised x).
    // Same storage rules as WaveletNoiseTile (normalised channels, box-mean mips from exact sums rounded once, decoded mean offsets per
    // level, sampled variances per level and covariances of consecutive levels at hashed points), in 2D. Bilinear-mip ("trilinear" 2D) read
    // emulated in float like the GPU's filter (WeightBits for the filter emulation, 0 = exact).
    internal sealed class HeapTexture2D
    {
        internal const int Channels = 2;
        internal const float Range = 7f;
        internal const int VariancePoints = 16384;

        internal readonly int Size, Levels;
        internal readonly ushort[][] Mips;   // RG interleaved, x fastest
        internal readonly float[] Scale = new float[Channels], Bias = new float[Channels];
        internal readonly float[][] MipVariance = new float[Channels][], MipCovariance = new float[Channels][], MeanOffset = new float[Channels][];
        internal int WeightBits;
        internal bool WeightRound = true;

        private HeapTexture2D(int size, ushort[][] mips)
        {
            Size = size;
            Levels = mips.Length;
            Mips = mips;
        }

        internal int LevelSize(int level)
        {
            return Math.Max(1, Size >> level);
        }

        internal static HeapTexture2D FromChannels(int size, float[][] values, uint seed)
        {
            if (size < 8 || (size & (size - 1)) != 0)
                throw new ArgumentOutOfRangeException("size");
            int n2 = size * size;
            foreach (float[] v in values)
            {
                double s = 0, s2 = 0;
                foreach (float x in v)
                {
                    s += x;
                    s2 += (double)x * x;
                }
                double mean = s / n2, sd = Math.Sqrt(Math.Max(s2 / n2 - mean * mean, 1e-20));
                for (int i = 0; i < n2; i++)
                    v[i] = (float)((v[i] - mean) / sd);
            }
            int levels = 1;
            while ((size >> (levels - 1)) > 1)
                levels++;
            var mips = new ushort[levels][];
            mips[0] = new ushort[n2 * Channels];
            for (int i = 0; i < n2; i++)
                for (int c = 0; c < Channels; c++)
                {
                    float u = values[c][i] / Range + 0.5f;
                    u = u < 0f ? 0f : (u > 1f ? 1f : u);
                    mips[0][i * Channels + c] = (ushort)Math.Floor(u * 65535f + 0.5f);
                }
            long[] sums = new long[mips[0].Length];
            for (int i = 0; i < sums.Length; i++)
                sums[i] = mips[0][i];
            for (int k = 1; k < levels; k++)
            {
                int n = size >> (k - 1), h = Math.Max(1, n >> 1);
                var dst = new long[h * h * Channels];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < h; x++)
                        for (int c = 0; c < Channels; c++)
                        {
                            long s = 0;
                            for (int dy = 0; dy < 2; dy++)
                                for (int dx = 0; dx < 2; dx++)
                                    s += sums[(((2 * y + dy) % n) * n + (2 * x + dx) % n) * Channels + c];
                            dst[(y * h + x) * Channels + c] = s;
                        }
                sums = dst;
                long count = 1L << (2 * k);
                var m = new ushort[sums.Length];
                for (int i = 0; i < sums.Length; i++)
                    m[i] = (ushort)WaveletNoiseTile.RoundHalfEven(sums[i], count);
                mips[k] = m;
            }
            var t = new HeapTexture2D(size, mips);
            for (int c = 0; c < Channels; c++)
            {
                double s = 0, s2 = 0;
                for (int i = c; i < mips[0].Length; i += Channels)
                {
                    double x = mips[0][i] / 65535.0;
                    s += x;
                    s2 += x * x;
                }
                double mean = s / n2, sd = Math.Sqrt(Math.Max(s2 / n2 - mean * mean, 1e-12));
                t.Scale[c] = (float)(1.0 / sd);
                t.Bias[c] = (float)(-mean / sd);
                t.MipVariance[c] = new float[levels];
                t.MipCovariance[c] = new float[levels];
                t.MeanOffset[c] = new float[levels];
                double m0 = t.DecodedMean(0, c);
                for (int k = 1; k < levels; k++)
                    t.MeanOffset[c][k] = (float)(t.DecodedMean(k, c) - m0);
            }
            t.SampledMoments(seed);
            return t;
        }

        private double DecodedMean(int level, int c)
        {
            ushort[] b = Mips[level];
            long s = 0;
            for (int i = c; i < b.Length; i += Channels)
                s += b[i];
            return s / (double)(b.Length / Channels) / 65535.0 * Scale[c] + Bias[c];
        }

        private void SampledMoments(uint seed)
        {
            var s = new float[Channels];
            var t = new float[Channels];
            for (int k = 0; k < Levels; k++)
            {
                var sum = new double[Channels];
                var sum2 = new double[Channels];
                var sumT = new double[Channels];
                var sumST = new double[Channels];
                bool next = k + 1 < Levels;
                for (int n = 0; n < VariancePoints; n++)
                {
                    float u = CellularNoise.Hash(seed ^ 0x2545f491u, n, 0, 0, 1u), v = CellularNoise.Hash(seed ^ 0x2545f491u, n, 0, 0, 2u);
                    SampleLevel(k, u, v, s);
                    if (next) SampleLevel(k + 1, u, v, t);
                    for (int c = 0; c < Channels; c++)
                    {
                        double a = s[c] * Scale[c] + Bias[c];
                        sum[c] += a;
                        sum2[c] += a * a;
                        if (next)
                        {
                            double b = t[c] * Scale[c] + Bias[c];
                            sumT[c] += b;
                            sumST[c] += a * b;
                        }
                    }
                }
                for (int c = 0; c < Channels; c++)
                {
                    double mean = sum[c] / VariancePoints;
                    MipVariance[c][k] = (float)Math.Max(0.0, sum2[c] / VariancePoints - mean * mean);
                    MipCovariance[c][k] = next ? (float)(sumST[c] / VariancePoints - mean * (sumT[c] / VariancePoints)) : 0f;
                }
            }
        }

        internal float VarianceAt(int c, float lod)
        {
            if (!(lod > 0f)) return MipVariance[c][0];
            int top = Levels - 1;
            if (lod >= top) return MipVariance[c][top];
            int i = (int)Math.Floor(lod);
            float f = lod - i, g = 1f - f;
            return g * g * MipVariance[c][i] + f * f * MipVariance[c][i + 1] + 2f * f * g * MipCovariance[c][i];
        }

        internal float MeanOffsetAt(int c, float lod)
        {
            if (!(lod > 0f)) return 0f;
            int top = Levels - 1;
            if (lod >= top) return MeanOffset[c][top];
            int i = (int)Math.Floor(lod);
            float f = lod - i;
            return MeanOffset[c][i] + f * (MeanOffset[c][i + 1] - MeanOffset[c][i]);
        }

        private static int Wrap(int i, int n)
        {
            int r = i % n;
            return r < 0 ? r + n : r;
        }

        // Bilinear read (wrap) of one level's raw UNorm16 channels at uv (texel centres at (i + 1/2) / n).
        internal void SampleLevel(int level, float u, float v, float[] s)
        {
            int n = LevelSize(level);
            float gx = u * n - 0.5f, gy = v * n - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
            float tx = WaveletNoiseTile.Quantise(gx - x0, WeightBits, WeightRound), ty = WaveletNoiseTile.Quantise(gy - y0, WeightBits, WeightRound);
            s[0] = s[1] = 0f;
            ushort[] m = Mips[level];
            for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    float w = (dx == 0 ? 1f - tx : tx) * (dy == 0 ? 1f - ty : ty);
                    int idx = (Wrap(y0 + dy, n) * n + Wrap(x0 + dx, n)) * Channels;
                    s[0] += w * (m[idx] / 65535f);
                    s[1] += w * (m[idx + 1] / 65535f);
                }
        }

        // Bilinear-mip read at a fractional lod (clamped to the chain).
        internal void Sample(float u, float v, float lod, float[] s)
        {
            float l = lod < 0f ? 0f : (lod > Levels - 1 ? Levels - 1 : lod);
            int i = (int)Math.Floor(l);
            float f = WaveletNoiseTile.Quantise(l - i, WeightBits, WeightRound);
            SampleLevel(i, u, v, s);
            if (f > 0f && i + 1 < Levels)
            {
                var t = new float[Channels];
                SampleLevel(i + 1, u, v, t);
                s[0] += f * (t[0] - s[0]);
                s[1] += f * (t[1] - s[1]);
            }
        }

        // The level's raw RG16 bytes for the GPU upload (little-endian ushort pairs).
        internal byte[] LevelBytes(int level)
        {
            ushort[] m = Mips[level];
            var b = new byte[m.Length * 2];
            Buffer.BlockCopy(m, 0, b, 0, b.Length);
            return b;
        }

        internal static void ParallelRows(int rows, Action<int> body)
        {
            Parallel.For(0, rows, body);
        }
    }
}
