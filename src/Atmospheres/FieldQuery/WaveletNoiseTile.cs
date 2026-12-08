using System;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // How a tile channel's band coefficients are made: Published = Cook and DeRose's wavelet noise (the production construction); White =
    // unfiltered Gaussian coefficients (no band limit; the negative control of the spectral test).
    internal enum NoiseConstruction
    {
        Published = 0,
        White = 1,
    }

    // A periodic 3D tile of band-limited noise with its mip chain (P3-v4 2.1 Prop A3/A4, L-a; MISSING-METHODS M7): four channels, channel c
    // one octave. Channel c's band coefficients live on an M^3 grid, M = N >> (c + 1), so its band sits at about 2^(c+2) tile cells per
    // wavelength (a band at the tile's own Nyquist would be mostly removed by the GPU's trilinear read: measured 0.27 of its variance left).
    // One RGBA fetch at lod L returns the box filter of four octaves at once (box(N_tex) = the mip, Prop A3: the box of a sum is the sum of
    // the boxes, so one lod serves every channel).
    //
    // Construction per channel: wavelet noise, Cook, R. L. and DeRose, T. 2005, "Wavelet noise", ACM Trans. Graph. 24(3), 803-811 (primary
    // source; NOT READ: graphics.pixar.com redirects, ACM DL 403). The analysis filter coefficients, the refinement filter's alignment, the
    // odd-offset step and the quadratic B-spline evaluation weights were READ in the secondary source Wavelet Turbulence, Kim, T. and
    // Thuerey, N. 2008, WAVELET_NOISE.h (whose header states it is based on the C code of the paper's appendices); no code was taken from it,
    // this is an own implementation. Steps:
    //   1. R = white Gaussian values on the M^3 grid (counter-based hash, not a stateful generator);
    //   2. per axis x, y, z in turn: the line is projected to the coarser grid and back, Up(Down(line)), Down the 32-tap analysis filter
    //      DownTaps (output i reads inputs 2i - 16 .. 2i + 15, periodic), Up the quadratic B-spline refinement (output 2k = 3/4 c[k] + 1/4
    //      c[k + 1], output 2k + 1 = 1/4 c[k] + 3/4 c[k + 1], periodic); the three projections give the coarse part L;
    //   3. B = R - L (the band, no energy below half the grid's Nyquist up to the filter's precision);
    //   4. B += B shifted by the odd offset M/2 (+1 if even) along every axis (the paper's even/odd variance correction);
    //   5. B is evaluated with the quadratic B-spline basis (weights t^2/2, 1 - t^2/2 - (1-t)^2/2, (1-t)^2/2 for the coefficients mid - 1,
    //      mid, mid + 1; mid = ceil(p - 1/2), t = mid - (p - 1/2)) at the N^3 tile texel centres, p = (x + 1/2) M / N, separably per axis.
    // The GPU then reads the tile trilinearly (one fetch per tile, P3-v4 3's budget); the B-spline is the tile's construction, not its read.
    //
    // Storage as the GPU reads it (RGBA8 UNorm, 3D, wrap, trilinear): byte = round(255 (v / Range + 1/2)) clamped; the mip chain is made here
    // (each level the box mean of level 0's bytes from exact integer sums, rounded once half-to-even: mean-preserving) and uploaded level by level, so the GPU's mips are these bytes. A sample s in [0, 1] decodes to
    // unit-variance noise as v = s Scale[c] + Bias[c] - MeanOffsetAt(c, lod) (mean and spread measured on the stored level 0; the offset
    // removes the level means' byte rounding, see MeanOffset).
    // MipVariance[c][k] = variance of the decoded channel as SAMPLED (trilinear) at level k; MipCovariance[c][k] = covariance of the samples
    // at levels k and k + 1 at the same points. The variance a footprint realises at a fractional lod k + f (the hardware's blend
    // (1 - f) S_k + f S_k+1) is (1 - f)^2 V_k + f^2 V_k+1 + 2 f (1 - f) C_k (VarianceAt); the residual is V_0 minus it (A4: the moved
    // variance keeps the total constant).
    internal sealed class WaveletNoiseTile
    {
        internal const int Channels = 4;
        // Encoding span in units of the channel's spread (+-3.5 sigma).
        internal const float Range = 7f;
        // Points per level for the sampled variances and covariances.
        internal const int VariancePoints = 16384;

        // The analysis filter (32 taps, tap j at index 16 + j for j = -16 .. 15), as read in the secondary source (see the class comment).
        internal static readonly float[] DownTaps =
        {
            0.000334f, -0.001528f, 0.000410f, 0.003545f, -0.000938f, -0.008233f, 0.002172f, 0.019120f,
            -0.005040f, -0.044412f, 0.011655f, 0.103311f, -0.025936f, -0.243780f, 0.033979f, 0.655340f,
            0.655340f, 0.033979f, -0.243780f, -0.025936f, 0.103311f, 0.011655f, -0.044412f, -0.005040f,
            0.019120f, 0.002172f, -0.008233f, -0.000938f, 0.003546f, 0.000410f, -0.001528f, 0.000334f,
        };

        internal readonly int Size;
        internal readonly int Levels;
        // Bytes per level, RGBA interleaved, x fastest (Unity Texture3D layout).
        internal readonly byte[][] Mips;
        internal readonly float[] Scale = new float[Channels];
        internal readonly float[] Bias = new float[Channels];
        // [channel][level]
        internal readonly float[][] MipVariance = new float[Channels][];
        // [channel][level]: covariance of levels k and k + 1 (the last entry 0).
        internal readonly float[][] MipCovariance = new float[Channels][];
        // [channel][level]: decoded mean of level k's texels minus level 0's (exact sums). The byte storage cannot hold a level's box mean
        // exactly: the top levels (1 and 8 texels) round the whole tile's mean to one byte, up to 1/2 byte = ~0.014 sigma per channel
        // (measured -0.0137 at level 7 of a 128 tile), and the eight channels add it into N_box at the far footprints. The decode subtracts it
        // (MeanOffsetAt): exact, since the trilinear read of a periodic level has that level's texel mean as its mean over positions.
        internal readonly float[][] MeanOffset = new float[Channels][];

        private WaveletNoiseTile(int size, byte[][] mips)
        {
            Size = size;
            Levels = mips.Length;
            Mips = mips;
        }

        internal int LevelSize(int level)
        {
            return Math.Max(1, Size >> level);
        }

        // Decoded value of channel c at integer texel (x, y, z) of a level (wrapped).
        internal float Texel(int level, int x, int y, int z, int c)
        {
            return Mips[level][Index(level, x, y, z) * 4 + c] / 255f * Scale[c] + Bias[c];
        }

        // Raw UNorm value as the sampler returns it.
        internal float TexelUnorm(int level, int x, int y, int z, int c)
        {
            return Mips[level][Index(level, x, y, z) * 4 + c] / 255f;
        }

        private int Index(int level, int x, int y, int z)
        {
            int n = LevelSize(level);
            x = Wrap(x, n);
            y = Wrap(y, n);
            z = Wrap(z, n);
            return (z * n + y) * n + x;
        }

        private static int Wrap(int i, int n)
        {
            int r = i % n;
            return r < 0 ? r + n : r;
        }

        // The band grid size of channel c in a tile of `size` (>= 4).
        internal static int BandGrid(int size, int c)
        {
            return Math.Max(4, size >> (c + 1));
        }

        // Builds the tile (size a power of two >= 8) from a seed.
        internal static WaveletNoiseTile Build(int size, uint seed)
        {
            return Build(size, seed, NoiseConstruction.Published);
        }

        internal static WaveletNoiseTile Build(int size, uint seed, NoiseConstruction construction)
        {
            if (size < 8 || (size & (size - 1)) != 0)
                throw new ArgumentOutOfRangeException("size", "a power of two >= 8");
            var values = new float[Channels][];
            for (int c = 0; c < Channels; c++)
            {
                int m = BandGrid(size, c);
                float[] band = Coefficients(m, seed * 4u + (uint)c + 1u, construction);
                values[c] = Raise(band, m, size);
            }
            return FromChannels(size, values, seed);
        }

        // A tile from four channels of texel values (size^3 each, x fastest; any construction), each normalised to zero mean and unit
        // variance, with the same storage, mip chain and sampled moments as the wavelet tiles (S0 FS1's cellular tiles use it: the
        // storage and the L-a moments do not depend on how the values were made).
        internal static WaveletNoiseTile FromChannels(int size, float[][] values, uint seed)
        {
            if (size < 8 || (size & (size - 1)) != 0)
                throw new ArgumentOutOfRangeException("size", "a power of two >= 8");
            if (values == null || values.Length != Channels)
                throw new ArgumentException("four channels", "values");
            int n3 = size * size * size;
            for (int c = 0; c < Channels; c++)
            {
                if (values[c] == null || values[c].Length != n3)
                    throw new ArgumentException("channel " + c + " needs size^3 values", "values");
                Normalise(values[c]);
            }

            int levels = 1;
            while ((size >> (levels - 1)) > 1)
                levels++;
            var mips = new byte[levels][];
            mips[0] = new byte[n3 * 4];
            for (int i = 0; i < n3; i++)
            {
                for (int c = 0; c < Channels; c++)
                {
                    float u = values[c][i] / Range + 0.5f;
                    u = u < 0f ? 0f : (u > 1f ? 1f : u);
                    mips[0][i * 4 + c] = (byte)Math.Floor(u * 255f + 0.5f);
                }
            }
            long[] sums = new long[mips[0].Length];
            for (int i = 0; i < sums.Length; i++)
                sums[i] = mips[0][i];
            for (int k = 1; k < levels; k++)
            {
                sums = SumBlocks(sums, size >> (k - 1));
                mips[k] = RoundMeans(sums, 1L << (3 * k));
            }

            var tile = new WaveletNoiseTile(size, mips);
            for (int c = 0; c < Channels; c++)
            {
                double sum = 0.0, sum2 = 0.0;
                for (int i = 0; i < n3; i++)
                {
                    double s = mips[0][i * 4 + c] / 255.0;
                    sum += s;
                    sum2 += s * s;
                }
                double mean = sum / n3;
                double sd = Math.Sqrt(Math.Max(sum2 / n3 - mean * mean, 1e-12));
                tile.Scale[c] = (float)(1.0 / sd);
                tile.Bias[c] = (float)(-mean / sd);
                tile.MipVariance[c] = new float[levels];
                tile.MipCovariance[c] = new float[levels];
                tile.MeanOffset[c] = new float[levels];
                double m0 = tile.DecodedMean(0, c);
                for (int k = 1; k < levels; k++)
                    tile.MeanOffset[c][k] = (float)(tile.DecodedMean(k, c) - m0);
            }
            tile.SampledMoments(seed);
            return tile;
        }

        // Exact decoded mean of a level's texels for channel c.
        internal double DecodedMean(int level, int c)
        {
            byte[] b = Mips[level];
            long sum = 0;
            for (int i = c; i < b.Length; i += 4)
                sum += b[i];
            return sum / (double)(b.Length / 4) / 255.0 * Scale[c] + Bias[c];
        }

        // The mean offset at a fractional lod (the trilinear-mip blend's mean: linear in f), clamped to the chain.
        internal float MeanOffsetAt(int c, float lod)
        {
            if (!(lod > 0f))
                return 0f;
            int top = Levels - 1;
            if (lod >= top)
                return MeanOffset[c][top];
            int i = (int)Math.Floor(lod);
            float f = lod - i;
            return MeanOffset[c][i] + f * (MeanOffset[c][i + 1] - MeanOffset[c][i]);
        }

        // The variances of the decoded channels as the sampler returns them per level (trilinear at hashed points), and the covariance of
        // consecutive levels at the same points. Texel variances would overstate what a footprint realises (trilinear interpolation removes
        // part of the finest band; measured +24 % far mean density with texel variances).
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
                    uint i = (uint)n;
                    uint h = Mix(seed ^ 0x2545f491u);
                    float u = (Mix(h ^ (3u * i)) >> 8) / 16777216f;
                    float v = (Mix(h ^ (3u * i + 1u)) >> 8) / 16777216f;
                    float w = (Mix(h ^ (3u * i + 2u)) >> 8) / 16777216f;
                    SampleLevel(k, u, v, w, s);
                    if (next)
                        SampleLevel(k + 1, u, v, w, t);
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

        // Variance of channel c realised at a fractional lod k + f: the variance of (1 - f) S_k + f S_k+1, clamped to the chain.
        internal float VarianceAt(int c, float lod)
        {
            if (!(lod > 0f))
                return MipVariance[c][0];
            int top = Levels - 1;
            if (lod >= top)
                return MipVariance[c][top];
            int i = (int)Math.Floor(lod);
            float f = lod - i;
            float g = 1f - f;
            return g * g * MipVariance[c][i] + f * f * MipVariance[c][i + 1] + 2f * f * g * MipCovariance[c][i];
        }

        // MIP CHAIN (fix round 2): level k's texel is the box mean of the 8^k level-0 bytes it covers, from exact integer sums (each level's
        // sums are the 2x2x2 sums of the level above's, no intermediate rounding), rounded ONCE with round-half-to-even. The first chain
        // rounded every level's 8-texel mean half up ((sum + 4) / 8): +1/16 byte per level, ~+0.035 in N at the top level, +5.8 % far mean
        // density at tile 128. Rounding once removes that systematic bias, but not the rounding of the few-texel top levels (the whole
        // tile's mean in one byte); the residual level mean is removed exactly in the decode (MeanOffset).
        private static long[] SumBlocks(long[] src, int n)
        {
            int h = Math.Max(1, n >> 1);
            var dst = new long[h * h * h * 4];
            for (int z = 0; z < h; z++)
            {
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < h; x++)
                    {
                        for (int c = 0; c < Channels; c++)
                        {
                            long sum = 0;
                            for (int dz = 0; dz < 2; dz++)
                                for (int dy = 0; dy < 2; dy++)
                                    for (int dx = 0; dx < 2; dx++)
                                        sum += src[(((2 * z + dz) % n * n + (2 * y + dy) % n) * n + (2 * x + dx) % n) * 4 + c];
                            dst[((z * h + y) * h + x) * 4 + c] = sum;
                        }
                    }
                }
            }
            return dst;
        }

        private static byte[] RoundMeans(long[] sums, long count)
        {
            var dst = new byte[sums.Length];
            for (int i = 0; i < sums.Length; i++)
                dst[i] = (byte)RoundHalfEven(sums[i], count);
            return dst;
        }

        // round(sum / count) with ties to even (sum >= 0, count > 0).
        internal static long RoundHalfEven(long sum, long count)
        {
            long q = sum / count, r = sum % count;
            if (2 * r > count || (2 * r == count && (q & 1) != 0))
                q++;
            return q;
        }

        // The band coefficients of one channel on an m^3 periodic grid (steps 1-4 of the class comment; White: step 1 only).
        internal static float[] Coefficients(int m, uint seed, NoiseConstruction construction)
        {
            int n3 = m * m * m;
            var r = new float[n3];
            for (int i = 0; i < n3; i++)
                r[i] = Gaussian(seed, (uint)i);
            if (construction == NoiseConstruction.White)
                return r;
            float[] low = r;
            for (int axis = 0; axis < 3; axis++)
                low = ProjectAxis(low, m, axis);
            var b = new float[n3];
            for (int i = 0; i < n3; i++)
                b[i] = r[i] - low[i];
            int off = OddOffset(m);
            var o = new float[n3];
            for (int z = 0; z < m; z++)
                for (int y = 0; y < m; y++)
                    for (int x = 0; x < m; x++)
                        o[(z * m + y) * m + x] = b[(z * m + y) * m + x] + b[(((z + off) % m) * m + (y + off) % m) * m + (x + off) % m];
            return o;
        }

        // The odd offset of step 4: m / 2, made odd.
        internal static int OddOffset(int m)
        {
            int off = m / 2;
            return (off & 1) == 0 ? off + 1 : off;
        }

        // Up(Down(line)) along one axis of an m^3 grid.
        private static float[] ProjectAxis(float[] a, int m, int axis)
        {
            var o = new float[a.Length];
            var line = new float[m];
            var coarse = new float[m / 2];
            int stride = axis == 0 ? 1 : (axis == 1 ? m : m * m);
            for (int p = 0; p < m; p++)
            {
                for (int q = 0; q < m; q++)
                {
                    int start = axis == 0 ? (p * m + q) * m : (axis == 1 ? p * m * m + q : p * m + q);
                    for (int i = 0; i < m; i++)
                        line[i] = a[start + i * stride];
                    for (int i = 0; i < m / 2; i++)
                    {
                        float s = 0f;
                        for (int j = -16; j < 16; j++)
                            s += DownTaps[16 + j] * line[Wrap(2 * i + j, m)];
                        coarse[i] = s;
                    }
                    int h = m / 2;
                    for (int k = 0; k < h; k++)
                    {
                        float c0 = coarse[k], c1 = coarse[(k + 1) % h];
                        o[start + 2 * k * stride] = 0.75f * c0 + 0.25f * c1;
                        o[start + (2 * k + 1) * stride] = 0.25f * c0 + 0.75f * c1;
                    }
                }
            }
            return o;
        }

        // Quadratic B-spline weights of the coefficients mid - 1, mid, mid + 1 at position p (grid units): mid = ceil(p - 1/2).
        internal static int BSpline(float p, out float w0, out float w1, out float w2)
        {
            int mid = (int)Math.Ceiling(p - 0.5f);
            float t = mid - (p - 0.5f);
            w0 = 0.5f * t * t;
            w2 = 0.5f * (1f - t) * (1f - t);
            w1 = 1f - w0 - w2;
            return mid;
        }

        // Quadratic B-spline evaluation of the m^3 coefficients at the n^3 texel centres (p = (x + 1/2) m / n), separably per axis.
        private static float[] Raise(float[] b, int m, int n)
        {
            float[] a = b;
            int nx = m, ny = m, nz = m;
            for (int axis = 0; axis < 3; axis++)
            {
                int ox = axis == 0 ? n : nx, oy = axis == 1 ? n : ny, oz = axis == 2 ? n : nz;
                var o = new float[ox * oy * oz];
                for (int z = 0; z < oz; z++)
                {
                    for (int y = 0; y < oy; y++)
                    {
                        for (int x = 0; x < ox; x++)
                        {
                            int j = axis == 0 ? x : (axis == 1 ? y : z);
                            float p = (j + 0.5f) * m / n;
                            float w0, w1, w2;
                            int mid = BSpline(p, out w0, out w1, out w2);
                            float v = 0f;
                            for (int d = -1; d <= 1; d++)
                            {
                                int k = Wrap(mid + d, m);
                                int sx = axis == 0 ? k : x, sy = axis == 1 ? k : y, sz = axis == 2 ? k : z;
                                v += (d == -1 ? w0 : (d == 0 ? w1 : w2)) * a[(sz * ny + sy) * nx + sx];
                            }
                            o[(z * oy + y) * ox + x] = v;
                        }
                    }
                }
                a = o;
                nx = ox;
                ny = oy;
                nz = oz;
            }
            return a;
        }

        private static void Normalise(float[] v)
        {
            double sum = 0.0, sum2 = 0.0;
            foreach (float x in v)
            {
                sum += x;
                sum2 += (double)x * x;
            }
            double mean = sum / v.Length;
            double sd = Math.Sqrt(Math.Max(sum2 / v.Length - mean * mean, 1e-20));
            for (int i = 0; i < v.Length; i++)
                v[i] = (float)((v[i] - mean) / sd);
        }

        // Standard normal by Box-Muller from two counter-based uniforms (lowbias32, as the site hash).
        private static float Gaussian(uint seed, uint i)
        {
            uint a = Mix(Mix(seed) ^ (2u * i));
            uint b = Mix(Mix(seed ^ 0x68e31da4u) ^ (2u * i + 1u));
            double u1 = ((a >> 8) + 0.5) / 16777216.0;
            double u2 = (b >> 8) / 16777216.0;
            return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
        }

        private static uint Mix(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        // GPU FILTER EMULATION (S0 FS1 phase 2, MEASUREMENT / parity reference only; 0 = exact float weights, the default): the sub-texel
        // weights and the mip-level fraction are rounded to WeightBits fractional bits (WeightRound: to nearest, else truncated), as the
        // hardware's fixed-point filter does.
        internal int WeightBits;
        internal bool WeightRound = true;

        internal static float Quantise(float t, int bits, bool round)
        {
            if (bits <= 0) return t;
            float s = 1 << bits;
            return (round ? (float)Math.Floor(t * s + 0.5f) : (float)Math.Floor(t * s)) / s;
        }

        // Trilinear sample (wrap) of the raw UNorm channels of one level at uvw (texel centres at (i + 1/2) / n), into s[0..3].
        internal void SampleLevel(int level, float u, float v, float w, float[] s)
        {
            int n = LevelSize(level);
            float gx = u * n - 0.5f, gy = v * n - 0.5f, gz = w * n - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy), z0 = (int)Math.Floor(gz);
            float tx = Quantise(gx - x0, WeightBits, WeightRound), ty = Quantise(gy - y0, WeightBits, WeightRound), tz = Quantise(gz - z0, WeightBits, WeightRound);
            for (int c = 0; c < Channels; c++)
                s[c] = 0f;
            for (int dz = 0; dz < 2; dz++)
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                float wt = (dx == 0 ? 1f - tx : tx) * (dy == 0 ? 1f - ty : ty) * (dz == 0 ? 1f - tz : tz);
                int idx = Index(level, x0 + dx, y0 + dy, z0 + dz) * 4;
                for (int c = 0; c < Channels; c++)
                    s[c] += wt * (Mips[level][idx + c] / 255f);
            }
        }

        // Trilinear-mip sample (SampleLevel with a fractional lod, clamped to the chain), raw UNorm channels.
        internal void Sample(float u, float v, float w, float lod, float[] s)
        {
            float l = lod < 0f ? 0f : (lod > Levels - 1 ? Levels - 1 : lod);
            int i = (int)Math.Floor(l);
            float f = Quantise(l - i, WeightBits, WeightRound);
            SampleLevel(i, u, v, w, s);
            if (f > 0f && i + 1 < Levels)
            {
                var t = new float[Channels];
                SampleLevel(i + 1, u, v, w, t);
                for (int c = 0; c < Channels; c++)
                    s[c] += f * (t[c] - s[c]);
            }
        }
    }
}
