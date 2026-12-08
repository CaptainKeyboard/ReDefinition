using System;
using System.Diagnostics;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): src/Atmospheres/DensityField/FootprintField.cs as of 2026-12-06
    // (the FS7 product state at the FS7 freeze); changed: the namespace. FS8 changes the product code; the product file is the source.
    //
    // S0 FS6 (8a) THE FOOTPRINT FIELD: ONE horizontal power-law field whose excursion set is the cloud footprint (LOOK-1121-STUDY 2.1,
    // reimplemented from the 11-19 body, commit 7a3f1051 CloudField.cs; own code).
    //
    // g(x) = a Gaussian field with the power spectrum |k|^-8/3 between the wavelengths LambdaMin and LambdaMax (spectral synthesis: amplitude
    // |k|^-4/3, the phase a hash of the wavenumber, the real part of the inverse FFT), then replaced by its NORMAL SCORE (rank -> standard
    // normal quantile), so its one-point distribution is exactly N(0, 1). A type has cloud where g < g_f = Phi^-1(f), f the map's local cover:
    // the share of the plane with cloud is f for every f (cover = map share by construction), and the sets {g < g_f} carry the field's
    // scale-free sizes, clusters and gaps (Cahalan and Snider 1989: |k|^-5/3 in 1D, |k|^-8/3 in 2D, for cloud fields; the size law of the
    // excursion sets n(l) ~ l^-1.66, Wood and Field 2011). Normal scores instead of 11-19's ranks: the stochastic tiling's variance-preserving
    // blend keeps a Gaussian value Gaussian (a rank does not stay uniform), so the cover stays f through the blend.
    //
    // Channels (UNorm16 values, one texture): R g (normal score at level 0, [-GRange, GRange]); G the slope |grad (g_k / sqrt(V_k))| per
    // metre of level k's variance-normalised field, box-smoothed over 7 x 7 texels as 11-19 (the dome's distance to the edge is read from the
    // field's slope, not from its finest octave); B the CLUSTER channel: g smoothed by a Gaussian of CoarseSigma, normal-scored at level 0
    // (low = a cluster core: taller clouds); A the BASE-LUMP channel: an independent Gaussian field between LumpLambdaMin and LumpLambdaMax,
    // normal-scored at level 0 (the base height per region).
    //
    // FAR (one N at every footprint): the mip chain of R, B, A is the plain BOX chain (level k = the 2 x 2 mean of level k - 1, in float).
    // A box mean of a Gaussian field is Gaussian, so the read at lod l is g_w ~ N(0, V(l)), V falling with the footprint (VarianceAt: the
    // sampled variance of the bilinear-mip read). The query thresholds g_w / sqrt(V) near (cover f at every lod) and reads the cover of the
    // footprint as the excursion probability of the unresolved residual far (DensityFieldSlice.ShareN6: Phi((g_f - g_w) / sqrt(1 - V))),
    // whose mean over g_w is Phi(g_f) = f. Resynthesised = true bakes the FS6 chain instead (every level normal-scored again: N(0, 1) at every
    // footprint; the knob fs6form only).
    //
    // All lengths are REFERENCE metres times the sheet's width factor (the cloud scale of the body, ScaleSheet.SingleCellWidthM).
    internal sealed class FootprintField
    {
        internal const int Channels = 4;
        internal const int DefaultSize = 2048;
        internal const double LambdaMinRefM = 400.0, LambdaMaxRefM = 20000.0, CoarseSigmaRefM = 3000.0;
        internal const double LumpLambdaMinRefM = 1000.0, LumpLambdaMaxRefM = 8000.0;
        // The tile period in reference metres (11-19: 102.4 km for the same band, 5.1 x the longest wavelength).
        internal const double PeriodRefM = 102400.0;
        internal const double Slope = 8.0 / 3.0;
        internal const float GRange = 5.5f;
        // Box half-width of the slope smoothing (texels at level 0; 11-19: 3, a 7 x 7 box).
        internal const int GradSmoothR = 3;
        internal const int VariancePoints = 16384;
        internal const uint Seed = 0x46503646u;   // "FP6F"

        internal readonly int Size, Levels;
        internal readonly float PeriodM, TexelM;
        internal readonly ushort[][] Mips;   // RGBA interleaved, x fastest
        // decoded G = raw x GradMax (per metre)
        internal readonly float GradMax;
        // sampled variance of the decoded R channel per level and covariance of consecutive levels (the bilinear-mip read's variance)
        internal readonly float[] GVariance, GCovariance;
        internal double BakeMs;
        internal int WeightBits;
        internal bool WeightRound = true;

        private FootprintField(int size, float periodM, ushort[][] mips, float gradMax)
        {
            Size = size;
            Levels = mips.Length;
            PeriodM = periodM;
            TexelM = periodM / size;
            Mips = mips;
            GradMax = gradMax;
            GVariance = new float[Levels];
            GCovariance = new float[Levels];
        }

        // The mean slope of level 0 (per metre, before encoding): the far rule's dome inset (DensityFieldSlice.ShareN6).
        internal float GMean0;
        // The variance of the directional derivative of the level-0 field (per field metre^2), from its spectrum: lambda_2 =
        // sum (2 pi k_x / period)^2 a_k^2 / sum a_k^2 over the synthesised wavenumbers (a unit-variance field; normal scores of a Gaussian field
        // keep it). The mean chord of {g < g_f} along a line is 2 pi f exp(g_f^2 / 2) / sqrt(lambda_2) (Rice's level-crossing rate: up-crossings
        // per metre sqrt(lambda_2) exp(-g_f^2 / 2) / (2 pi), each chord one up-crossing); ChordFactorM = 2 pi / sqrt(lambda_2) (field metres).
        internal float SlopeVariance, ChordFactorM;
        // true: the FS6 re-synthesised mip chain (knob fs6form)
        internal bool Resynthesised;

        // The mean chord of the set {g < g_f(cover)} along a line (field metres).
        internal float MeanChordM(float cover)
        {
            float gf = NormalQuantile(cover);
            return ChordFactorM * Math.Min(Math.Max(cover, CoverMin), CoverMax) * (float)Math.Exp(0.5f * gf * gf);
        }

        internal int LevelSize(int level)
        {
            return Math.Max(1, Size >> level);
        }

        // ---------------------------------------------------------------- bake

        // widthFactor: body metres per reference metre (ScaleSheet.SingleCellWidthM(1)). resynthesise: the FS6 mip chain (knob fs6form).
        internal static FootprintField Bake(double widthFactor, int size = DefaultSize, uint seed = Seed, bool resynthesise = false)
        {
            var watch = Stopwatch.StartNew();
            double period = PeriodRefM * widthFactor;
            double lambda2 = SpectralSlopeVariance(size, Slope, PeriodRefM / LambdaMaxRefM, PeriodRefM / LambdaMinRefM, period);
            double[] gRaw = Gaussian(size, Slope, PeriodRefM / LambdaMaxRefM, PeriodRefM / LambdaMinRefM, seed, 0.0);
            double[] cRaw = Gaussian(size, Slope, PeriodRefM / LambdaMaxRefM, PeriodRefM / LambdaMinRefM, seed, CoarseSigmaRefM / PeriodRefM);
            double[] aRaw = Gaussian(size, Slope, PeriodRefM / LumpLambdaMaxRefM, PeriodRefM / LumpLambdaMinRefM, seed + 0x2fu, 0.0);
            double[] g = NormalScores(gRaw), c = NormalScores(cRaw), a = NormalScores(aRaw);
            double texel = period / size;
            double[] grad = SmoothedGradient(g, size, texel);
            double gmax = 0, gmean0 = 0;
            foreach (double v in grad)
            {
                gmax = Math.Max(gmax, v);
                gmean0 += v;
            }
            gmax = Math.Max(gmax, 1e-9);
            gmean0 /= grad.Length;
            int levels = 1;
            while ((size >> (levels - 1)) > 1) levels++;
            var mips = new ushort[levels][];
            int n = size;
            for (int k = 0; k < levels; k++)
            {
                if (k > 0)
                {
                    if (resynthesise)
                    {
                        g = NormalScores(Mean4(g, n));
                        c = NormalScores(Mean4(c, n));
                        a = NormalScores(Mean4(a, n));
                    }
                    else
                    {
                        g = Mean4(g, n);
                        c = Mean4(c, n);
                        a = Mean4(a, n);
                    }
                    n = Math.Max(1, n >> 1);
                    // the slope of THIS level's variance-normalised field (its own texel), smoothed as level 0: the distance to the edge of
                    // the sets {g_k / sqrt(V_k) < g_f} in metres
                    grad = SmoothedGradient(resynthesise ? g : Normalised(g), n, period / n);
                }
                var m = new ushort[n * n * Channels];
                for (int i = 0; i < n * n; i++)
                {
                    m[i * 4] = EncodeSigned(g[i]);
                    m[i * 4 + 1] = Encode(grad[i] / gmax);
                    m[i * 4 + 2] = EncodeSigned(c[i]);
                    m[i * 4 + 3] = EncodeSigned(a[i]);
                }
                mips[k] = m;
            }
            var f = new FootprintField(size, (float)period, mips, (float)gmax);
            f.SampledMoments(seed);
            f.GMean0 = (float)gmean0;
            f.SlopeVariance = (float)lambda2;
            f.ChordFactorM = (float)(2.0 * Math.PI / Math.Sqrt(Math.Max(lambda2, 1e-30)));
            f.Resynthesised = resynthesise;
            f.BakeMs = watch.Elapsed.TotalMilliseconds;
            return f;
        }

        // v / sqrt(mean v^2) (a level's field at unit variance; the field's mean is 0 by construction).
        private static double[] Normalised(double[] v)
        {
            double s2 = 0;
            foreach (double x in v) s2 += x * x;
            double k = 1.0 / Math.Sqrt(Math.Max(s2 / v.Length, 1e-30));
            var o = new double[v.Length];
            for (int i = 0; i < v.Length; i++) o[i] = v[i] * k;
            return o;
        }

        // The variance of the x derivative of the unit-variance field synthesised by Gaussian over the same wavenumbers (per metre^2 at the
        // period periodM): sum (2 pi k_x / periodM)^2 a^2 / sum a^2, a = |k|^(-slope / 2).
        internal static double SpectralSlopeVariance(int size, double slope, double kMin, double kMax, double periodM)
        {
            double num = 0, den = 0;
            for (int j = 0; j < size; j++)
            {
                int ky = j < size / 2 ? j : j - size;
                for (int i = 0; i < size; i++)
                {
                    int kx = i < size / 2 ? i : i - size;
                    double kk = Math.Sqrt((double)kx * kx + (double)ky * ky);
                    if (kk < kMin || kk > kMax) continue;
                    double a2 = Math.Pow(kk, -slope);
                    double d = 2.0 * Math.PI * kx / periodM;
                    num += d * d * a2;
                    den += a2;
                }
            }
            return den > 0 ? num / den : 0;
        }

        private static ushort Encode(double u)
        {
            u = u < 0 ? 0 : (u > 1 ? 1 : u);
            return (ushort)Math.Floor(u * 65535.0 + 0.5);
        }

        private static ushort EncodeSigned(double g)
        {
            return Encode(g / (2.0 * GRange) + 0.5);
        }

        internal static float DecodeSigned(float raw)
        {
            return (raw - 0.5f) * (2f * GRange);
        }

        // The Gaussian field (size^2, x fastest) with |k|^-slope power between the wavenumbers kMin and kMax (cycles per period); sigmaP > 0
        // multiplies the spectrum by a Gaussian smoothing of that width (in periods).
        internal static double[] Gaussian(int size, double slope, double kMin, double kMax, uint seed, double sigmaP)
        {
            var re = new double[size * size];
            var im = new double[size * size];
            Parallel.For(0, size, j =>
            {
                int ky = j < size / 2 ? j : j - size;
                for (int i = 0; i < size; i++)
                {
                    int kx = i < size / 2 ? i : i - size;
                    double kk = Math.Sqrt((double)kx * kx + (double)ky * ky);
                    if (kk < kMin || kk > kMax) continue;
                    double amp = Math.Pow(kk, -0.5 * slope);
                    if (sigmaP > 0.0)
                    {
                        double s = 2.0 * Math.PI * sigmaP * kk;
                        amp *= Math.Exp(-0.5 * s * s);
                    }
                    double ph = 2.0 * Math.PI * CellularNoise.Hash(seed, kx, ky, 0, 0x50u);
                    re[j * size + i] = amp * Math.Cos(ph);
                    im[j * size + i] = amp * Math.Sin(ph);
                }
            });
            Fft2(re, im, size);
            return re;
        }

        // Each value replaced by the standard normal quantile of its rank, Phi^-1((r + 1/2) / n) (ties keep their order: a continuous field).
        internal static double[] NormalScores(double[] v)
        {
            int n = v.Length;
            var keys = (double[])v.Clone();
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(keys, order);
            var r = new double[n];
            for (int k = 0; k < n; k++) r[order[k]] = InverseNormal((k + 0.5) / n);
            return r;
        }

        // Standard normal quantile in double, BAKE ONLY: KneeTable's (Acklam's rational approximation, checked there).
        internal static double InverseNormal(double p)
        {
            return KneeTable.InverseNormal(p);
        }

        // |grad g| per metre (central differences, wrap), box-smoothed over (2 GradSmoothR + 1)^2 texels (separable).
        private static double[] SmoothedGradient(double[] g, int n, double texel)
        {
            var d = new double[n * n];
            Parallel.For(0, n, j =>
            {
                for (int i = 0; i < n; i++)
                {
                    double dx = (g[j * n + (i + 1) % n] - g[j * n + (i + n - 1) % n]) / (2.0 * texel);
                    double dy = (g[((j + 1) % n) * n + i] - g[((j + n - 1) % n) * n + i]) / (2.0 * texel);
                    d[j * n + i] = Math.Sqrt(dx * dx + dy * dy);
                }
            });
            const int R = GradSmoothR;
            var h = new double[n * n];
            Parallel.For(0, n, j =>
            {
                for (int i = 0; i < n; i++)
                {
                    double s = 0;
                    for (int k = -R; k <= R; k++) s += d[j * n + Wrap(i + k, n)];
                    h[j * n + i] = s / (2 * R + 1);
                }
            });
            var o = new double[n * n];
            Parallel.For(0, n, j =>
            {
                for (int i = 0; i < n; i++)
                {
                    double s = 0;
                    for (int k = -R; k <= R; k++) s += h[Wrap(j + k, n) * n + i];
                    o[j * n + i] = s / (2 * R + 1);
                }
            });
            return o;
        }

        // The mean of each 2 x 2 block (n -> n / 2).
        private static double[] Mean4(double[] v, int n)
        {
            int h = Math.Max(1, n >> 1);
            var m = new double[h * h];
            if (n == 1)
            {
                m[0] = v[0];
                return m;
            }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < h; x++)
                    m[y * h + x] = 0.25 * (v[2 * y * n + 2 * x] + v[2 * y * n + 2 * x + 1] + v[(2 * y + 1) * n + 2 * x] + v[(2 * y + 1) * n + 2 * x + 1]);
            return m;
        }

        // ---------------------------------------------------------------- FFT (own radix-2; inverse, unnormalised: the field is ranked)

        private static void Fft2(double[] re, double[] im, int n)
        {
            Parallel.For(0, n, row =>
            {
                var r = new double[n];
                var i2 = new double[n];
                Array.Copy(re, row * n, r, 0, n);
                Array.Copy(im, row * n, i2, 0, n);
                Fft(r, i2);
                Array.Copy(r, 0, re, row * n, n);
                Array.Copy(i2, 0, im, row * n, n);
            });
            Parallel.For(0, n, col =>
            {
                var r = new double[n];
                var i2 = new double[n];
                for (int row = 0; row < n; row++)
                {
                    r[row] = re[row * n + col];
                    i2[row] = im[row * n + col];
                }
                Fft(r, i2);
                for (int row = 0; row < n; row++)
                {
                    re[row * n + col] = r[row];
                    im[row * n + col] = i2[row];
                }
            });
        }

        private static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i];
                    re[i] = re[j];
                    re[j] = t;
                    t = im[i];
                    im[i] = im[j];
                    im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = 2.0 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1.0, ci = 0.0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr;
                        im[b] = im[a] - xi;
                        re[a] += xr;
                        im[a] += xi;
                        double t = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = t;
                    }
                }
            }
        }

        // ---------------------------------------------------------------- reads (GPU twin: CloudDensityField.cginc FieldFoot*)

        private static int Wrap(int i, int n)
        {
            int r = i % n;
            return r < 0 ? r + n : r;
        }

        // Bilinear read (wrap) of one level's raw UNorm16 channels at uv.
        internal void SampleLevel(int level, float u, float v, float[] s)
        {
            int n = LevelSize(level);
            float gx = u * n - 0.5f, gy = v * n - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
            float tx = WaveletNoiseTile.Quantise(gx - x0, WeightBits, WeightRound), ty = WaveletNoiseTile.Quantise(gy - y0, WeightBits, WeightRound);
            s[0] = s[1] = s[2] = s[3] = 0f;
            ushort[] m = Mips[level];
            for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    float w = (dx == 0 ? 1f - tx : tx) * (dy == 0 ? 1f - ty : ty);
                    int idx = (Wrap(y0 + dy, n) * n + Wrap(x0 + dx, n)) * Channels;
                    for (int c = 0; c < Channels; c++) s[c] += w * (m[idx + c] / 65535f);
                }
        }

        private readonly float[] tmp = new float[Channels];

        // Bilinear-mip read at a fractional lod (clamped to the chain), raw UNorm.
        internal void Sample(float u, float v, float lod, float[] s)
        {
            float l = lod < 0f ? 0f : (lod > Levels - 1 ? Levels - 1 : lod);
            int i = (int)Math.Floor(l);
            float f = WaveletNoiseTile.Quantise(l - i, WeightBits, WeightRound);
            SampleLevel(i, u, v, s);
            if (f > 0f && i + 1 < Levels)
            {
                SampleLevel(i + 1, u, v, tmp);
                for (int c = 0; c < Channels; c++) s[c] += f * (tmp[c] - s[c]);
            }
        }

        // The smallest variance a read is normalised by (the 1 x 1 top level of the box chain holds the field's mean, variance ~0).
        internal const float VarianceMin = 1e-6f;

        // The variance of the decoded R read at a fractional lod (bilinear blend of two correlated levels).
        internal float VarianceAt(float lod)
        {
            if (!(lod > 0f)) return GVariance[0];
            int top = Levels - 1;
            if (lod >= top) return GVariance[top];
            int i = (int)Math.Floor(lod);
            float f = lod - i, g = 1f - f;
            return g * g * GVariance[i] + f * f * GVariance[i + 1] + 2f * f * g * GCovariance[i];
        }

        private void SampledMoments(uint seed)
        {
            var s = new float[Channels];
            var t = new float[Channels];
            for (int k = 0; k < Levels; k++)
            {
                double sum = 0, sum2 = 0, sumT = 0, sumST = 0;
                bool next = k + 1 < Levels;
                for (int n = 0; n < VariancePoints; n++)
                {
                    float u = CellularNoise.Hash(seed ^ 0x2545f491u, n, 0, 0, 1u), v = CellularNoise.Hash(seed ^ 0x2545f491u, n, 0, 0, 2u);
                    SampleLevel(k, u, v, s);
                    double a = DecodeSigned(s[0]);
                    sum += a;
                    sum2 += a * a;
                    if (next)
                    {
                        SampleLevel(k + 1, u, v, t);
                        double b = DecodeSigned(t[0]);
                        sumT += b;
                        sumST += a * b;
                    }
                }
                double mean = sum / VariancePoints;
                // about the true mean 0 (the field is N(0, 1) by construction; the sampled mean is noise)
                GVariance[k] = (float)Math.Max(1e-6, sum2 / VariancePoints);
                GCovariance[k] = next ? (float)(sumST / VariancePoints) : 0f;
                if (Math.Abs(mean) > 1.0) GVariance[k] = 1f;   // degenerate top levels (one texel)
            }
        }

        // ---------------------------------------------------------------- the stochastic tiling of the footprint texture
        //
        // As the FS2 heap read (DensityFieldSlice.HeapCentred; Heitz and Neyret 2018 tiling and blending, variance-preserving): a triangle
        // grid of GridM = PeriodM x GridPerPeriod; every vertex reads the texture at its own hashed offset; g, the cluster and the lump
        // channel blend as sum wn_k v_k (wn = w / sqrt(sum w^2): a Gaussian stays N(0, 1)), the slope as sqrt(sum wn_k^2 G_k^2) (a magnitude).
        // The period (9.7 km for the S0 W-h sheet) is shorter than an orbit view; one vertex reaches 0.707 GridM = 0.24 period, so a shift by
        // the period always lands under other vertices.
        internal const float GridPerPeriod = 1f / 3f;
        internal const uint GridSeed = 0x46504744u;   // "FPGD"

        internal float GridM { get { return PeriodM * GridPerPeriod; } }

        internal static float VertexHash(int i, int j, uint k)
        {
            uint h = DensityFieldSlice.LowBias32(unchecked((uint)i * 0x85ebca6bu) ^ DensityFieldSlice.LowBias32(unchecked((uint)j * 0xc2b2ae35u) ^ k ^ GridSeed));
            return (h >> 8) * (1f / 16777216f);
        }

        private readonly int[] vi = new int[3], vj = new int[3];
        private readonly float[] wn = new float[3], rs = new float[Channels];

        // The blended, decoded footprint channels at (x, y) metres (already rotated / scaled into the field's frame) at lod:
        // out4 = (g normalised by sqrt(VarianceAt(lod)), G per metre, cluster c, lump a). The raw box mean is out4[0] sqrt(VarianceAt(lod)).
        internal void Read(float x, float y, float lod, float[] out4)
        {
            float grid = GridM;
            DensityFieldSlice.HeapVerticesOn(x, y, grid, vi, vj, wn);
            float g = 0f, g2 = 0f, c = 0f, a = 0f;
            for (int k = 0; k < 3; k++)
            {
                if (!(wn[k] > 0f)) continue;
                Sample(x / PeriodM + VertexHash(vi[k], vj[k], 0u), y / PeriodM + VertexHash(vi[k], vj[k], 1u), lod, rs);
                float gk = rs[1] * GradMax;
                g += wn[k] * DecodeSigned(rs[0]);
                g2 += wn[k] * wn[k] * gk * gk;
                c += wn[k] * DecodeSigned(rs[2]);
                a += wn[k] * DecodeSigned(rs[3]);
            }
            out4[0] = g / (float)Math.Sqrt(Math.Max(VarianceAt(lod), VarianceMin));
            out4[1] = (float)Math.Sqrt(g2);
            out4[2] = c;
            out4[3] = a;
        }

        // ---------------------------------------------------------------- the normal quantile shared by CPU and GPU

        // erfinv(x) in single precision (Giles 2011, "Approximating the erfinv function", GPU Computing Gems Jade Edition, ch. 10: the
        // single-precision branch pair); the twin of the shader's FsErfInv, same operation order. Verified against the double quantile in
        // the tests (TheNormalQuantileMatchesTheDoubleReference).
        internal static float ErfInv(float x)
        {
            float w = -(float)Math.Log((1f - x) * (1f + x));
            float p;
            if (w < 5f)
            {
                w = w - 2.5f;
                p = 2.81022636e-08f;
                p = 3.43273939e-07f + p * w;
                p = -3.5233877e-06f + p * w;
                p = -4.39150654e-06f + p * w;
                p = 0.00021858087f + p * w;
                p = -0.00125372503f + p * w;
                p = -0.00417768164f + p * w;
                p = 0.246640727f + p * w;
                p = 1.50140941f + p * w;
            }
            else
            {
                w = (float)Math.Sqrt(w) - 3f;
                p = -0.000200214257f;
                p = 0.000100950558f + p * w;
                p = 0.00134934322f + p * w;
                p = -0.00367342844f + p * w;
                p = 0.00573950773f + p * w;
                p = -0.0076224613f + p * w;
                p = 0.00943887047f + p * w;
                p = 1.00167406f + p * w;
                p = 2.83297682f + p * w;
            }
            return p * x;
        }

        // The cover range the query accepts (f outside: no cloud / all cloud handled by the clamp).
        internal const float CoverMin = 1e-4f, CoverMax = 1f - 1e-4f;

        // The standard normal CDF Phi(x) = (1 + erf(x / sqrt 2)) / 2 in single precision, erf from Abramowitz and Stegun 1964, formula 7.1.26
        // (|error| <= 1.5e-7); the twin of the shader's FsPhi, same operation order.
        internal static float Phi(float x)
        {
            float a = Math.Abs(x) * 0.70710678f;
            float t = 1f / (1f + 0.3275911f * a);
            float y = 1f - ((((1.061405429f * t - 1.453152027f) * t + 1.421413741f) * t - 0.284496736f) * t + 0.254829592f) * t * (float)Math.Exp(-a * a);
            return x >= 0f ? 0.5f + 0.5f * y : 0.5f - 0.5f * y;
        }

        // g_f = Phi^-1(f) = sqrt(2) erfinv(2 f - 1), f clamped to [CoverMin, CoverMax].
        internal static float NormalQuantile(float f)
        {
            float c = f < CoverMin ? CoverMin : (f > CoverMax ? CoverMax : f);
            return 1.41421356f * ErfInv(2f * c - 1f);
        }
    }
}
