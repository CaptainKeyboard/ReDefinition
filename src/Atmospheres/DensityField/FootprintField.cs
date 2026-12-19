using System;
using System.Diagnostics;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.Atmospheres.DensityField
{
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
    // Channels (one RGBAHalf texture: IEEE binary16 values of the [0, 1] encodings below, round to nearest even, every level baked on the
    // CPU; the CPU twin decodes the same 16-bit values, FS8 (6)): R g (normal score at level 0, [-GRange, GRange]); G the slope |grad (g_k / sqrt(V_k))| per
    // metre of level k's variance-normalised field, box-smoothed over 7 x 7 texels as 11-19 (the dome's distance to the edge is read from the
    // field's slope, not from its finest octave); B the MODULATION m (FS9 (1)): a separate Gaussian field over ModLambdaMin .. ModLambdaMax
    // (the band removed from g), normal-scored at level 0; it raises / lowers the local threshold (DensityFieldSlice.LocalThreshold: cover
    // modulation, mean preserving) and the cluster channel is derived from it (cluster = -m: high m = a cluster core, taller clouds); A the BASE-LUMP channel: an independent Gaussian field between LumpLambdaMin and LumpLambdaMax,
    // normal-scored at level 0 (the base height per region).
    //
    // FAR (one N at every footprint): the mip chain of R, B, A is the plain BOX chain (level k = the 2 x 2 mean of level k - 1, in double before
    // each level's encoding; every level is uploaded from the CPU, so CPU and GPU read the same stored values).
    // A box mean of a Gaussian field is Gaussian, so the read at lod l is g_w ~ N(0, V(l)), V falling with the footprint (VarianceAt: the
    // sampled variance of the bilinear-mip read). The query thresholds g_w / sqrt(V) near (cover f at every lod) and reads the cover of the
    // footprint as the excursion probability of the unresolved residual far (DensityFieldSlice.ShareN6: Phi((g_f - g_w) / sqrt(1 - V))),
    // whose mean over g_w is Phi(g_f) = f.
    //
    // All lengths are REFERENCE metres times the sheet's width factor (the cloud scale of the body, ScaleSheet.SingleCellWidthM).
    internal sealed class FootprintField
    {
        internal const int Channels = 4;
        internal const int DefaultSize = 2048;
        // FS9 (1) (coordinator 12-07 after phase A, FS9-REPORT 2 / FS9-SOURCES 1): the cloud band ends at 4 km reference (Earth) metres
        // instead of 20 km, so the excursion set's clouds are mostly below 2-4 km Earth (Zhao and Di Girolamo 2007: half the trade-Cu cover
        // in clouds < 2 km; Dey et al. 2008: a 1 km pixel is mostly partly covered). On the S0 W-h sheet (width factor 1 / 10.6) 4 km
        // reference = 377 m body = 4.0 orbit pixels (95 m). The removed 4-40 km band is the MODULATION channel B (ModLambdaMin / Max).
        internal const double LambdaMinRefM = 400.0, LambdaMaxRefM = 4000.0;
        internal const double ModLambdaMinRefM = 4000.0, ModLambdaMaxRefM = 40000.0;
        // The modulation's amplitude in normal score (a look value, coordinator 12-07: sd 0.5) and the threshold's scale sqrt(1 + ModAmp^2)
        // that keeps the mean point cover over the modulation at the threshold cover: E_m[Phi(s q + A m)] = Phi(s q / sqrt(1 + A^2)) = Phi(q)
        // for m ~ N(0, 1) (DensityFieldSlice.LocalThreshold).
        // FS14 phase A: a static field so that the CPU study's candidate (2) (a stronger broad-band threshold modulation) can raise it per
        // process; the product value stays 0.5 (the GPU reads it through the host, FieldScene _FsMod).
        internal static float ModAmp = 0.5f;
        // gf-pkg-5 item 2 (k20 20261219-080219 orbit_slant: the far deck a uniform leopard pattern of equal-sized holes; coordinator 12-19
        // "yes"): THE LARGE MODULATION M, an independent band of ModLargeMinRefM .. ModLargeMaxRefM reference metres (x the meso factor) baked
        // INTO the same modulation texture, m' = m + ModLargeGain M (m and M each unit variance; no extra read). The 4-40 km band keeps its
        // variance (the near look), M adds cells and gaps of 40-400 km whose size varies; the threshold's scale takes M's variance so the mean
        // cover over m' stays the threshold cover: ModScale = sqrt(1 + A^2 (1 + b^2)).
        // [CLAUDE] b = 1: a 1/f modulation has equal variance per decade, so the second decade (40-400 km) carries the first's (4-40 km);
        // the sharpening of the local threshold this costs is sqrt(1.5) / sqrt(1.25) - 1 = 9.5 % at every cover (0 at f = 1/2, where
        // Phi^-1(f) = 0).
        internal const double ModLargeMinRefM = 40000.0, ModLargeMaxRefM = 400000.0;
        internal static float ModLargeGain = 1f;
        // the variance of m' (M only where the modulation texture carries it, ModTextureOn)
        internal static double ModVarianceTotal { get { return 1.0 + (ModTextureOn ? ModLargeGain * (double)ModLargeGain : 0.0); } }
        internal static float ModScale { get { return (float)Math.Sqrt(1.0 + ModAmp * (double)ModAmp * ModVarianceTotal); } }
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
        internal readonly ushort[][] Mips;   // RGBA interleaved, x fastest, binary16 bit patterns (the GPU texture's bytes)
        // decoded G = raw x GradMax (per metre)
        internal readonly float GradMax;
        // sampled variance of the decoded R channel per level and covariance of consecutive levels (the bilinear-mip read's variance)
        internal readonly float[] GVariance, GCovariance;
        // FS10 (2) the same for the decoded B channel (the modulation m; ModVarianceAt): the far share's sub-footprint residual of m
        internal readonly float[] MVariance, MCovariance;
        // FS14 phase C: the same for the decoded A channel (the size channel when SizeInA)
        internal readonly float[] AVariance, ACovariance;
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
            MVariance = new float[Levels];
            MCovariance = new float[Levels];
            AVariance = new float[Levels];
            ACovariance = new float[Levels];
        }

        // The mean slope of level 0 (per metre, before encoding): the far rule's dome inset (DensityFieldSlice.ShareN6).
        internal float GMean0;
        // The variance of the directional derivative of the level-0 field (per field metre^2), from its spectrum: lambda_2 =
        // sum (2 pi k_x / period)^2 a_k^2 / sum a_k^2 over the synthesised wavenumbers (a unit-variance field; normal scores of a Gaussian field
        // keep it). The mean chord of {g < g_f} along a line is 2 pi f exp(g_f^2 / 2) / sqrt(lambda_2) (Rice's level-crossing rate: up-crossings
        // per metre sqrt(lambda_2) exp(-g_f^2 / 2) / (2 pi), each chord one up-crossing); ChordFactorM = 2 pi / sqrt(lambda_2) (field metres).
        internal float SlopeVariance, ChordFactorM;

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

        // FS13 (1) THE TWO SCALES (FEATURE-PLAN 12 "TWO SCALES"; FS12-REPORT 4.3): the cloud band g, the lump band a and the tile period are
        // individual-cloud lengths (widthFactor = ScaleSheet.SingleCellWidthM(1)); the MODULATION band (cover clusters, 4 - 40 km reference)
        // is meso organisation (mesoFactor = ScaleSheet.OrganisedLengthM(1), 1 / s_h). Its short end never reaches into the cloud band: at
        // W-v the meso band's 4 km / s_h lies below the cloud band's 4 km / s_v, and a cluster smaller than its clouds is no cluster, so
        // ModLambdaMinM = max(ModLambdaMinRefM mesoFactor, LambdaMaxRefM widthFactor) (own rule). At W-h both factors are 1 / s_h: as before.
        internal static double ModLambdaMinM(double cloudLambdaMaxM, double mesoFactor)
        {
            return Math.Max(ModLambdaMinRefM * mesoFactor, cloudLambdaMaxM);
        }

        internal static double ModLambdaMaxM(double cloudLambdaMaxM, double mesoFactor)
        {
            // at least one octave above the short end
            return Math.Max(ModLambdaMaxRefM * mesoFactor, 2.0 * ModLambdaMinM(cloudLambdaMaxM, mesoFactor));
        }

        // FS13 review 2 (coordinator decision): THE CLOUD BAND'S LONG END TIED TO THE CLOUD DEPTH: lambda_max = DepthWidthRatio x 2 semiH_mid
        // (semiH_mid the Cu dome's half height at cover 1/2, from the sheet's H-geo heights), so no single excursion set is much wider than
        // its dome allows (Earth: fair-weather Cu about as wide as deep; a wider cloudy area is several clouds); the larger organisation
        // stays in the meso modulation (s_h). DensityFieldSlice.Build passes it; NaN = the reference band x the width factor.
        internal const double DepthWidthRatio = 2.5;
        // the band's long end of the last bake (body m)
        internal double LambdaMaxM, LambdaMinM;

        // widthFactor: body metres per reference metre of a single cloud (ScaleSheet.SingleCellWidthM(1)); mesoFactor: of organised lengths
        // (ScaleSheet.OrganisedLengthM(1)); NaN = widthFactor (the W-h sheets, where both are 1 / s_h). periodScale: the tile period in units
        // of PeriodRefM x widthFactor (1 = the product; > 1 a longer tile at size x periodScale for the same texel, FS13 (0) reference).
        internal static FootprintField Bake(double widthFactor, int size = DefaultSize, uint seed = Seed, double mesoFactor = double.NaN,
            double periodScale = 1.0, double lambdaMaxM = double.NaN, double lambdaMinM = double.NaN, bool sizeChannel = false)
        {
            var watch = Stopwatch.StartNew();
            if (double.IsNaN(mesoFactor)) mesoFactor = widthFactor;
            // FS14 phase A (CPU study): lambdaMinM NaN = the reference short end x the width factor (the product)
            double lMin = double.IsNaN(lambdaMinM) ? LambdaMinRefM * widthFactor : lambdaMinM;
            // the long end never below two short ends (one octave)
            double lMax = double.IsNaN(lambdaMaxM) ? LambdaMaxRefM * widthFactor : Math.Max(lambdaMaxM, 2.0 * lMin);
            double period = PeriodRefM * widthFactor * periodScale;
            // wavenumbers in cycles per period: the period over the band's body wavelength
            double kMin = period / lMax, kMax = period / lMin;
            double lambda2 = SpectralSlopeVariance(size, Slope, kMin, kMax, period);
            double[] gRaw = Gaussian(size, Slope, kMin, kMax, seed, 0.0);
            // the modulation: the same seed (the same phase per wavenumber), so over 4-20 km it is the large-scale part the FS8 band held
            // FS14 phase C (3): with the size channel the modulation spans two octaves (x4 its short end) so the small-scale cover gate's
            // clusters have sizes, not one size
            double modMax = sizeChannel && ModTwoOctaves ? Math.Max(ModLambdaMaxM(lMax, mesoFactor), 4.0 * ModLambdaMinM(lMax, mesoFactor))
                : ModLambdaMaxM(lMax, mesoFactor);
            double[] cRaw = Gaussian(size, Slope, period / modMax, period / ModLambdaMinM(lMax, mesoFactor), seed, 0.0);
            double[] aRaw = Gaussian(size, Slope, period / (LumpLambdaMaxRefM * widthFactor), period / (LumpLambdaMinRefM * widthFactor), seed + 0x2fu,
                0.0);
            double[] g = NormalScores(gRaw), c = NormalScores(cRaw), a = NormalScores(aRaw);
            double texel = period / size;
            // FS14 phase C (1) THE SIZE CHANNEL PACKED INTO A (sizeChannel): the normalised sum of the box means of g at 2, 4, 8 short
            // wavelengths at the footprint's own texel (BakeSizeChannel) replaces the lump channel (the dome then takes the base lump from the
            // modulation, DensityFieldSlice.Dome): no extra fetch; its mips are the same box chain as every channel
            // FS17 (1): one value per connected set from the box channel's size line (BakeSizeComponents)
            double fitA = 0.0, fitB = 0.0, aMean = 0.0;
            int sets = 0;
            if (sizeChannel)
            {
                a = BakeSizeChannel(g, size, texel, lMin);
                if (SizeComponentsOn) a = BakeSizeComponents(g, a, size, texel, out fitA, out fitB, out sets);
                foreach (double v in a) aMean += v;
                aMean /= a.Length;
            }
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
                    g = Mean4(g, n);
                    c = Mean4(c, n);
                    a = Mean4(a, n);
                    n = Math.Max(1, n >> 1);
                    // the slope of THIS level's variance-normalised field (its own texel), smoothed as level 0: the distance to the edge of
                    // the sets {g_k / sqrt(V_k) < g_f} in metres
                    grad = SmoothedGradient(Normalised(g), n, period / n);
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
            // FS14 phase F (3) THE SMOOTH MODULATION: with the size channel the modulation m is read untiled from its own texture (no tiling
            // seams: the sharp tiling blend made straight creases and V-corners in m, which the gate's clearing side carried into the cover)
            if (sizeChannel && ModTextureOn) f.BakeModTexture(modMax, ModLambdaMinM(lMax, mesoFactor), period, seed, mesoFactor);
            f.SizeInA = sizeChannel;
            f.AMean = (float)aMean;            f.SizeFitA = fitA;
            f.SizeFitB = fitB;
            f.SizeSets = sets;
            f.SampledMoments(seed);
            f.GMean0 = (float)gmean0;
            f.SlopeVariance = (float)lambda2;
            f.ChordFactorM = (float)(2.0 * Math.PI / Math.Sqrt(Math.Max(lambda2, 1e-30)));
            f.LambdaMaxM = lMax;
            f.LambdaMinM = lMin;
            f.SizeInA = sizeChannel;
            f.BakeMs = watch.Elapsed.TotalMilliseconds;
            return f;
        }

        // ---------------------------------------------------------------- FS14 phase F (3) the smooth modulation texture
        //
        // The modulation m (normal scores of the same |k|^-8/3 band) on its own ModTexSize^2 tile of ModPeriodScale x the footprint's period
        // (117 km at W-v 3.5; texel 114 m, 16 texels per short wavelength 1.83 km), single channel (binary16 of EncodeSigned), box mips, read
        // ONCE per query, bilinear-mip, UNTILED at uv = field position / ModPeriodM (C1 between texels, no vertex seams); its lod is the
        // footprint's lod minus ModLodShift (the texel ratio). GPU twin CloudFieldDome.cginc FieldFootRead (_FsModTex, _FsModInfo). The
        // footprint texture's B channel is then unused. Cost: one bilinear fetch of a 2.7 MB texture per dome sample.
        // gf-pkg-5 item 2 [CLAUDE]: 2048^2 at 20 footprint periods (was 1024^2 at 8): the tile must hold the large band's longest wave
        // (400 km ref x the meso factor; 37.7 km at s_h 10.6) about 5 times or more (W-v 3.5: tile 293 km = 7.8 waves) while the short end
        // keeps >= 10 texels per wave (texel 143 m, short end 1.83 km = 12.8 texels); RHalf with mips 11.2 MB (accepted 12-19)
        internal const int ModTexSize = 2048;
        // MEASUREMENT (phase F (3)): false = the tiled B channel as before (the before maps; the GPU has no twin of it)
        internal static bool ModTextureOn = true;
        internal const double ModPeriodScale = 20.0;
        internal ushort[][] ModMips;
        internal float ModPeriodM, ModTexelM;
        // the large band's body wavelengths of the last bake (short, long; null without M)
        internal double[] ModLargeBandM;
        internal int ModLevels { get { return ModMips == null ? 0 : ModMips.Length; } }
        internal float ModLodShift { get { return (float)(Math.Log(ModTexelM / TexelM) / Math.Log(2.0)); } }

        // the last modulation bake's inputs (the twin proof rebakes the texture with and without M: GfPkg5ModulationTests)
        internal double ModBakeMaxM, ModBakeMinM, ModBakePeriodM, ModBakeMeso;
        internal uint ModBakeSeed;

        internal void BakeModTexture(double modMaxM, double modMinM, double period, uint seed, double mesoFactor)
        {
            ModBakeMaxM = modMaxM;
            ModBakeMinM = modMinM;
            ModBakePeriodM = period;
            ModBakeMeso = mesoFactor;
            ModBakeSeed = seed;
            double mp = period * ModPeriodScale;
            double[] m = NormalScores(Gaussian(ModTexSize, Slope, mp / modMaxM, mp / modMinM, seed + 0x5au, 0.0));
            // gf-pkg-5 item 2: + b M, M the large band (its short end never below m's long end), own seed (independent of m)
            if (ModLargeGain > 0f)
            {
                double lo = Math.Max(ModLargeMinRefM * mesoFactor, modMaxM), hi = Math.Max(ModLargeMaxRefM * mesoFactor, 2.0 * lo);
                double[] big = NormalScores(Gaussian(ModTexSize, Slope, Math.Max(mp / hi, 1.0), mp / lo, seed + 0x6bu, 0.0));
                for (int i = 0; i < m.Length; i++) m[i] += ModLargeGain * big[i];
            }
            ModLargeBandM = ModLargeGain > 0f ? new[] { Math.Max(ModLargeMinRefM * mesoFactor, modMaxM), Math.Max(ModLargeMaxRefM * mesoFactor, 2.0 * Math.Max(ModLargeMinRefM * mesoFactor, modMaxM)) } : null;
            int levels = 1;
            while ((ModTexSize >> (levels - 1)) > 1) levels++;
            var mips = new ushort[levels][];
            int n = ModTexSize;
            for (int k = 0; k < levels; k++)
            {
                if (k > 0)
                {
                    m = Mean4(m, n);
                    n = Math.Max(1, n >> 1);
                }
                var o = new ushort[n * n];
                for (int i = 0; i < n * n; i++) o[i] = EncodeSigned(m[i]);
                mips[k] = o;
            }
            ModMips = mips;
            ModPeriodM = (float)mp;
            ModTexelM = (float)(mp / ModTexSize);
        }

        private float SampleModLevel(int level, float u, float v)
        {
            int n = Math.Max(1, ModTexSize >> level);
            float gx = u * n - 0.5f, gy = v * n - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
            float tx = WaveletNoiseTile.Quantise(gx - x0, WeightBits, WeightRound), ty = WaveletNoiseTile.Quantise(gy - y0, WeightBits, WeightRound);
            ushort[] m = ModMips[level];
            float s = 0f;
            for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    float w = (dx == 0 ? 1f - tx : tx) * (dy == 0 ? 1f - ty : ty);
                    s += w * HalfTable[m[Wrap(y0 + dy, n) * n + Wrap(x0 + dx, n)]];
                }
            return s;
        }

        // The decoded m at the field position (x, y) at the footprint's lod (the trilinear read of the GPU's _FsModTex).
        internal float ReadMod(float x, float y, float lod, FieldAdvectPhase ph = null)
        {
            float l = Math.Max(0f, Math.Min(lod - ModLodShift, ModLevels - 1));
            int i = (int)Math.Floor(l);
            float f = WaveletNoiseTile.Quantise(l - i, WeightBits, WeightRound);
            // FS19 (1): the modulation's own phase (FieldAdvectPhase.ModU / ModV)
            float u = ph != null ? x / ModPeriodM - ph.ModU : x / ModPeriodM, v = ph != null ? y / ModPeriodM - ph.ModV : y / ModPeriodM;
            float s = SampleModLevel(i, u, v);
            if (f > 0f && i + 1 < ModLevels) s += f * (SampleModLevel(i + 1, u, v) - s);
            return DecodeSigned(s);
        }

        // ---------------------------------------------------------------- FS14 the size channel (channel A when SizeInA)
        //
        // THE SET'S SIZE IN SCALE SPACE, packed (phase C (1); phase B held three channels in a separate 256^2 texture, +2.7-3.0 fetches per
        // dome sample through the tiling): for j = 1, 2, 3 the box mean of the level-0 normal score g over a box of 2^j short wavelengths (the
        // box chain's level log2(2^j lambda_min / texel)), each at unit variance, upsampled (wrap; phase F: cubic B-spline) to the footprint's own texel; their
        // sum at unit variance is the channel (an N(0, 1)-like smooth field low inside large sets). DensityFieldSlice.Dome: S = Phi((g_f - A) /
        // SizeSoftness).
        internal bool SizeInA;

        // Phase F (review R2 / R9) bake switches: the smallest box index (1 = 2 lambda_min = 114 m at W-v 3.5; 2 drops it) and the upsampling
        // of the box levels (false bilinear: C0 with gradient kinks on the level's square grid, seen as straight creases in the S map; true the
        // cubic B-spline, C2: the product since phase F). Bake only (the GPU reads the baked A). SizeBoxJMin stays 1: dropping the 114 m box
        // (2) or keeping only the 457 m box (3) raised the plateau rise (FS14-REPORT phase F, F2).
        internal static int SizeBoxJMin = 1;
        internal static bool SizeUpsampleBSpline = true;

        // cubic B-spline weight of the tap at offset i - 1 (i = 0..3) for the fraction t
        private static double BSplineW(double t, int i)
        {
            double s = 1.0 - t;
            switch (i)
            {
                case 0: return s * s * s / 6.0;
                case 1: return (3.0 * t * t * t - 6.0 * t * t + 4.0) / 6.0;
                case 2: return (-3.0 * t * t * t + 3.0 * t * t + 3.0 * t + 1.0) / 6.0;
                default: return t * t * t / 6.0;
            }
        }

        private static double[] BakeSizeChannel(double[] g0, int size, double texel, double lambdaMinM)
        {
            int n = size;
            var sum = new double[n * n];
            for (int j = SizeBoxJMin; j <= 3; j++)
            {
                int level = Math.Max(0, (int)Math.Round(Math.Log(Math.Pow(2.0, j) * lambdaMinM / texel) / Math.Log(2.0)));
                double[] v = g0;
                int m = size;
                for (int k = 0; k < level && m > 1; k++)
                {
                    v = Mean4(v, m);
                    m = Math.Max(1, m >> 1);
                }
                v = Normalised(v);
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        // the centre of the footprint texel in the level's texel units
                        double gx = (x + 0.5) * m / n - 0.5, gy = (y + 0.5) * m / n - 0.5;
                        int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
                        double tx = gx - x0, ty = gy - y0;
                        if (SizeUpsampleBSpline)
                        {
                            double acc = 0;
                            for (int b = 0; b < 4; b++)
                            {
                                double wy = BSplineW(ty, b);
                                int row = Wrap(y0 + b - 1, m) * m;
                                for (int a = 0; a < 4; a++) acc += wy * BSplineW(tx, a) * v[row + Wrap(x0 + a - 1, m)];
                            }
                            sum[y * n + x] += acc;
                            continue;
                        }
                        sum[y * n + x] += (1 - tx) * (1 - ty) * v[Wrap(y0, m) * m + Wrap(x0, m)] + tx * (1 - ty) * v[Wrap(y0, m) * m + Wrap(x0 + 1, m)]
                                          + (1 - tx) * ty * v[Wrap(y0 + 1, m) * m + Wrap(x0, m)] + tx * ty * v[Wrap(y0 + 1, m) * m + Wrap(x0 + 1, m)];
                    }
            }
            return Normalised(sum);
        }

        // ---------------------------------------------------------------- FS17 (1) THE SIZE PER CONNECTED SET (S0-PLAN FS17 (1))
        //
        // The box-mean channel above is a smoothed copy of g, so g_f - A grows toward a set's g minimum and the height with it (review R2;
        // FS16b: peaks and tents once the lid no longer cuts them). Instead ONE VALUE PER CONNECTED SET:
        //   the sets {g < g_ref} of the level-0 field (g_ref = ModScale Phi^-1(SizeBakeCover), the S0 Cu map cover's threshold without the
        //   modulation), 4-connected, wrapped (the tile is periodic); per set its texel count n_c and equivalent diameter
        //   D_c = 2 sqrt(n_c texel^2 / pi);
        //   A_c = SizeFitA + SizeFitB log2(D_c), the line fitted (least squares weighted by n_c) to the box channel's set means: the same
        //   S per set SIZE as the FS14 channel on average, but constant over the set (no interior rise);
        //   outside the sets: the value of the NEAREST set (NearestFill), then a Gaussian of SizeRimBlendTexels (Blur): where two sets' fills
        //   meet (between the sets) the values pass smoothly into each other; a set's value is exact farther than 3 sigma from that border.
        // The runtime S = Phi((ModScale Phi^-1(f_T) - A) / SizeSoftness) (DensityFieldSlice.Dome: the map cover's threshold without the 1.8-3.8
        // km modulation, km-smooth) is then constant over a bake set: no maximum in the core. A set that grows at runtime (g_f > g_ref) keeps its own value in its added rim (toward a neighbour's
        // only where the two fills meet); one that splits (g_f < g_ref) keeps its parent's value for each part (lowered by g_f in S).
        // STOCHASTIC TILING: the texture's sets are whole in every vertex's copy (the tile wraps); where copies overlap (the blend band of the
        // sharp falloff) the cloud set is the blended g's, and A is the CONVEX blend sum wn_k A_k / sum wn_k there (Read / FieldFootRead), so
        // S stays between the copies' values (the variance-preserving sum would scale A by up to sqrt(3) in the band).
        // MEASUREMENT: false = the FS14 box channel (no GPU twin difference in the read; the convex blend and the centred renormalisation stay).
        internal static bool SizeComponentsOn = true;
        internal const double SizeBakeCover = 0.3;        // the blend's sigma in level-0 texels (own value: 4 x 7.14 m = 29 m at W-v 3.5, below the smallest sets' radius ~20-60 m x 1.5)
        internal const double SizeRimBlendTexels = 4.0;
        // the last bake's fit and set count (logged by the explores)
        internal double SizeFitA, SizeFitB;
        internal int SizeSets;

        private static int Find(int[] p, int i)
        {
            int r = i;
            while (p[r] != r) r = p[r];
            while (p[i] != r)
            {
                int nx = p[i];
                p[i] = r;
                i = nx;
            }
            return r;
        }

        private static void Union(int[] p, int a, int b)
        {
            int ra = Find(p, a), rb = Find(p, b);
            if (ra != rb) p[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }

        private static double[] BakeSizeComponents(double[] g, double[] box, int n, double texel, out double fitA, out double fitB, out int sets)
        {
            double gRef = ModScale * NormalQuantile((float)SizeBakeCover);
            int nn = n * n;
            var p = new int[nn];
            for (int i = 0; i < nn; i++) p[i] = g[i] < gRef ? i : -1;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int i = y * n + x;
                    if (p[i] < 0) continue;
                    int r = y * n + Wrap(x + 1, n), d = Wrap(y + 1, n) * n + x;
                    if (p[r] >= 0) Union(p, i, r);
                    if (p[d] >= 0) Union(p, i, d);
                }
            var count = new int[nn];
            var boxSum = new double[nn];
            for (int i = 0; i < nn; i++)
            {
                if (p[i] < 0) continue;
                int r = Find(p, i);
                count[r]++;
                boxSum[r] += box[i];
            }
            // the size line: A_c = a + b log2 D_c, least squares weighted by the set's texels
            double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
            sets = 0;
            for (int i = 0; i < nn; i++)
            {
                if (count[i] == 0) continue;
                sets++;
                double w = count[i], xl = Math.Log(2.0 * Math.Sqrt(count[i] * texel * texel / Math.PI)) / Math.Log(2.0), yv = boxSum[i] / count[i];
                sw += w;
                sx += w * xl;
                sy += w * yv;
                sxx += w * xl * xl;
                sxy += w * xl * yv;
            }
            double vx = sxx / Math.Max(sw, 1e-30) - (sx / Math.Max(sw, 1e-30)) * (sx / Math.Max(sw, 1e-30));
            fitB = vx > 1e-12 ? (sxy / sw - sx / sw * (sy / sw)) / vx : 0.0;
            fitA = sw > 0 ? sy / sw - fitB * sx / sw : 0.0;
            var val = new double[nn];
            var known = new bool[nn];
            double lim = 0.95 * GRange;
            for (int i = 0; i < nn; i++)
            {
                if (p[i] < 0) continue;
                int r = Find(p, i);
                double dc = 2.0 * Math.Sqrt(count[r] * texel * texel / Math.PI);
                val[i] = Math.Max(-lim, Math.Min(lim, fitA + fitB * Math.Log(dc) / Math.Log(2.0)));
                known[i] = true;
            }
            return Blur(NearestFill(val, known, n), n, SizeRimBlendTexels);
        }

        // Every texel takes the value of its nearest set (city-block distance; a breadth-first front from all sets at once, wrapped): a set
        // that grows at runtime keeps its own value in its added rim (FS17 (1): a smooth fill between sets lowered S toward a grown set's rim,
        // the plateau measure rose 0.02 -> 0.07).
        private static double[] NearestFill(double[] v, bool[] known, int n)
        {
            int nn = n * n;
            var o = new double[nn];
            var seen = new bool[nn];
            var queue = new int[nn];
            int head = 0, tail = 0;
            for (int i = 0; i < nn; i++)
                if (known[i])
                {
                    o[i] = v[i];
                    seen[i] = true;
                    queue[tail++] = i;
                }
            if (tail == 0) return o;
            while (head < tail)
            {
                int i = queue[head++], x = i % n, y = i / n;
                for (int k = 0; k < 4; k++)
                {
                    int nb = k == 0 ? y * n + Wrap(x - 1, n) : k == 1 ? y * n + Wrap(x + 1, n) : k == 2 ? Wrap(y - 1, n) * n + x : Wrap(y + 1, n) * n + x;
                    if (seen[nb]) continue;
                    seen[nb] = true;
                    o[nb] = o[i];
                    queue[tail++] = nb;
                }
            }
            return o;
        }

        // The separable Gaussian of sigma texels (radius 3 sigma, wrapped, normalised): the per-set values meet smoothly where two sets' fills
        // meet (between sets; inside a set farther than 3 sigma from its fill's border the value is the set's own exactly).
        private static double[] Blur(double[] v, int n, double sigma)
        {
            int r = (int)Math.Ceiling(3.0 * sigma);
            var k = new double[2 * r + 1];
            double ks = 0;
            for (int i = -r; i <= r; i++) ks += k[i + r] = Math.Exp(-0.5 * i * i / (sigma * sigma));
            for (int i = 0; i < k.Length; i++) k[i] /= ks;
            var t = new double[n * n];
            var o = new double[n * n];
            FieldParallel.For(0, n, y =>
            {
                for (int x = 0; x < n; x++)
                {
                    double s = 0;
                    for (int d = -r; d <= r; d++) s += k[d + r] * v[y * n + Wrap(x + d, n)];
                    t[y * n + x] = s;
                }
            });
            FieldParallel.For(0, n, y =>
            {
                for (int x = 0; x < n; x++)
                {
                    double s = 0;
                    for (int d = -r; d <= r; d++) s += k[d + r] * t[Wrap(y + d, n) * n + x];
                    o[y * n + x] = s;
                }
            });
            return o;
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

        // The [0, 1] encoding as a binary16 bit pattern (round to nearest even; HalfPrecision).
        private static ushort Encode(double u)
        {
            u = u < 0 ? 0 : (u > 1 ? 1 : u);
            return HalfPrecision.ToBits((float)u);
        }

        // binary16 bit pattern -> float, as a table (every pattern; the reads decode millions of texels per calibration)
        private static readonly float[] HalfTable = BuildHalfTable();

        private static float[] BuildHalfTable()
        {
            var t = new float[65536];
            for (int i = 0; i < t.Length; i++) t[i] = HalfPrecision.FromBits((ushort)i);
            return t;
        }

        // A stored value (binary16 bits) as the GPU reads it, in [0, 1].
        internal static float Decode(ushort bits)
        {
            return HalfTable[bits];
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
            FieldParallel.For(0, size, j =>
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
            FieldParallel.For(0, n, j =>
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
            FieldParallel.For(0, n, j =>
            {
                for (int i = 0; i < n; i++)
                {
                    double s = 0;
                    for (int k = -R; k <= R; k++) s += d[j * n + Wrap(i + k, n)];
                    h[j * n + i] = s / (2 * R + 1);
                }
            });
            var o = new double[n * n];
            FieldParallel.For(0, n, j =>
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
            FieldParallel.For(0, n, row =>
            {
                var r = new double[n];
                var i2 = new double[n];
                Array.Copy(re, row * n, r, 0, n);
                Array.Copy(im, row * n, i2, 0, n);
                Fft(r, i2);
                Array.Copy(r, 0, re, row * n, n);
                Array.Copy(i2, 0, im, row * n, n);
            });
            FieldParallel.For(0, n, col =>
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

        // Bilinear read (wrap) of one level's raw channels ([0, 1], the decoded binary16 values) at uv.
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
                    for (int c = 0; c < Channels; c++) s[c] += w * HalfTable[m[idx + c]];
                }
        }

        private readonly float[] tmp = new float[Channels];

        // Bilinear-mip read at a fractional lod (clamped to the chain), raw [0, 1] values.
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

        // ---------------------------------------------------------------- FS10 (4) world-space bounds of the blended read
        //
        // For the local dome ceiling (DensityFieldSlice.LocalCeilingM): how far the blended, decoded channel ch (2 the modulation m, 3 the lump
        // a) can move. Level 0 is bilinear between texels, so its gradient is at most sqrt(2) MaxDelta0 / TexelM (MaxDelta0 the largest
        // difference of two neighbouring texels, decoded); a box mip's neighbours differ by at most 2^L MaxDelta0 over 2^L texels (the same
        // slope), and a trilinear read blends two levels. The blend sum wn_k v_k (sum wn_k^2 = 1, so sum wn_k <= sqrt 3) adds the weights'
        // own slope: sum_k |grad wn_k| <= BlendSlopeMax per lattice unit (GridM), times MaxAbs0 (the largest |decoded value|). So
        //   ChannelSlope(ch) = sqrt(6) MaxDelta0 / TexelM + BlendSlopeMax MaxAbs0 / GridM   (per metre of the field frame),
        // and a read at lod differs from the level-0 blend at the same point by at most ChannelLodMargin = 2 sqrt(3) MaxDelta0 2^ceil(lod)
        // (the box's half diagonal at the level-0 slope, twice for the bilinear placement of the box means).
        internal readonly float[] MaxDelta0 = new float[Channels], MaxAbs0 = new float[Channels];
        private bool boundsDone;

        internal void EnsureChannelBounds()
        {
            if (boundsDone) return;
            ushort[] m = Mips[0];
            int n = Size;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int idx = (j * n + i) * Channels, ix = (j * n + Wrap(i + 1, n)) * Channels, iy = (Wrap(j + 1, n) * n + i) * Channels;
                    for (int c = 0; c < Channels; c++)
                    {
                        float v = DecodeSigned(HalfTable[m[idx + c]]);
                        MaxAbs0[c] = Math.Max(MaxAbs0[c], Math.Abs(v));
                        MaxDelta0[c] = Math.Max(MaxDelta0[c], Math.Max(Math.Abs(DecodeSigned(HalfTable[m[ix + c]]) - v), Math.Abs(DecodeSigned(HalfTable[m[iy + c]]) - v)));
                    }
                }
            // phase F (3): the modulation from its own untiled texture (ReadMod): its level-0 neighbour differences
            if (ModMips != null)
            {
                MaxDelta0[2] = MaxAbs0[2] = 0f;
                ushort[] q = ModMips[0];
                int nm = ModTexSize;
                for (int j = 0; j < nm; j++)
                    for (int i = 0; i < nm; i++)
                    {
                        float v = DecodeSigned(HalfTable[q[j * nm + i]]);
                        MaxAbs0[2] = Math.Max(MaxAbs0[2], Math.Abs(v));
                        MaxDelta0[2] = Math.Max(MaxDelta0[2], Math.Max(Math.Abs(DecodeSigned(HalfTable[q[j * nm + Wrap(i + 1, nm)]]) - v),
                            Math.Abs(DecodeSigned(HalfTable[q[Wrap(j + 1, nm) * nm + i]]) - v)));
                    }
            }
            boundsDone = true;
        }

        // phase F (3): with the modulation texture channel 2 is one untiled read (no blend term) at its own texel; its lod is the footprint's
        // minus ModLodShift (an integer, 4), so the lod margin's unit shrinks by 2^-ModLodShift
        private bool ModChannel(int ch) { return ch == 2 && ModMips != null; }

        internal float ChannelSlope(int ch)
        {
            EnsureChannelBounds();
            if (ModChannel(ch)) return (float)(Math.Sqrt(6.0) * MaxDelta0[ch] / ModTexelM);
            return (float)(Math.Sqrt(6.0) * MaxDelta0[ch] / TexelM + BlendSlopeMax * MaxAbs0[ch] / GridM);
        }

        internal float ChannelLodUnit(int ch)
        {
            EnsureChannelBounds();
            if (ModChannel(ch)) return (float)(2.0 * Math.Sqrt(3.0) * MaxDelta0[ch] * Math.Pow(2.0, -Math.Ceiling(ModLodShift - 1e-4)));
            return (float)(2.0 * Math.Sqrt(3.0) * MaxDelta0[ch]);
        }

        // max_u sum_k |grad_u wn_k(u)| of the tiling's normalised blend weights (per lattice unit): central differences on a dense grid of
        // one lattice cell (where all three weights come from one triangle), x 1.25 (own margin for the grid's spacing).
        internal static readonly float BlendSlopeMax = ComputeBlendSlopeMax();

        private static float ComputeBlendSlopeMax()
        {
            var vi = new int[3];
            var vj = new int[3];
            var w0 = new float[3];
            var wx = new float[3];
            var wy = new float[3];
            var vi2 = new int[3];
            var vj2 = new int[3];
            var vi3 = new int[3];
            var vj3 = new int[3];
            const float h = 1e-3f;
            const int g = 400;
            double best = 0;
            for (int b = 0; b < g; b++)
                for (int a = 0; a < g; a++)
                {
                    float x = 0.37f + (a + 0.5f) / g * 2f, y = 0.21f + (b + 0.5f) / g * 2f;
                    DensityFieldSlice.HeapVerticesOn(x, y, 1f, vi, vj, w0);
                    DensityFieldSlice.HeapVerticesOn(x + h, y, 1f, vi2, vj2, wx);
                    DensityFieldSlice.HeapVerticesOn(x, y + h, 1f, vi3, vj3, wy);
                    bool same = true;
                    for (int k = 0; k < 3; k++)
                        same &= vi[k] == vi2[k] && vj[k] == vj2[k] && vi[k] == vi3[k] && vj[k] == vj3[k];
                    if (!same) continue;
                    double s = 0;
                    for (int k = 0; k < 3; k++)
                    {
                        double dx = (wx[k] - w0[k]) / h, dy = (wy[k] - w0[k]) / h;
                        s += Math.Sqrt(dx * dx + dy * dy);
                    }
                    best = Math.Max(best, s);
                }
            return (float)(1.25 * best);
        }

        // ---------------------------------------------------------------- FS11 (D) local range pyramids (CPU measurement only)
        //
        // Per texture level L (only the levels the in-layer skip reads: 0 and 1) and block size 2^k (k >= 1), aligned blocks with their
        // decoded R (g) min / max, G (slope, x GradMax) max and B (m) min / max: a max-mip. RangeLevel answers a texel rectangle (wrapped)
        // from the 2 x 2 aligned blocks of the smallest k that covers it (at most twice the rectangle per axis: the bound a GPU max-mip
        // gives). DensityFieldSlice.InLayerBallClear uses it (FS11-REPORT 3).
        internal const int RangeLevels = 2;
        private float[][][] rangeMinR, rangeMaxR, rangeMaxG, rangeMinB, rangeMaxB;

        private void EnsureRanges()
        {
            if (rangeMinR != null) return;
            rangeMinR = new float[RangeLevels][][];
            rangeMaxR = new float[RangeLevels][][];
            rangeMaxG = new float[RangeLevels][][];
            rangeMinB = new float[RangeLevels][][];
            rangeMaxB = new float[RangeLevels][][];
            for (int l = 0; l < RangeLevels; l++)
            {
                int n = LevelSize(l), kMax = 0;
                while ((2 << kMax) <= n) kMax++;
                rangeMinR[l] = new float[kMax + 1][];
                rangeMaxR[l] = new float[kMax + 1][];
                rangeMaxG[l] = new float[kMax + 1][];
                rangeMinB[l] = new float[kMax + 1][];
                rangeMaxB[l] = new float[kMax + 1][];
                // k = 1 from the texels, then each k from k - 1
                ushort[] m = Mips[l];
                for (int k = 1; k <= kMax; k++)
                {
                    int nb = n >> k;
                    var a0 = new float[nb * nb];
                    var a1 = new float[nb * nb];
                    var a2 = new float[nb * nb];
                    var a3 = new float[nb * nb];
                    var a4 = new float[nb * nb];
                    for (int by = 0; by < nb; by++)
                        for (int bx = 0; bx < nb; bx++)
                        {
                            float r0 = float.MaxValue, r1 = float.MinValue, g1 = float.MinValue, b0 = float.MaxValue, b1 = float.MinValue;
                            for (int dy = 0; dy < 2; dy++)
                                for (int dx = 0; dx < 2; dx++)
                                {
                                    if (k == 1)
                                    {
                                        int idx = (((by << 1) + dy) * n + (bx << 1) + dx) * Channels;
                                        float r = DecodeSigned(HalfTable[m[idx]]), g = HalfTable[m[idx + 1]] * GradMax, b = DecodeSigned(HalfTable[m[idx + 2]]);
                                        r0 = Math.Min(r0, r);
                                        r1 = Math.Max(r1, r);
                                        g1 = Math.Max(g1, g);
                                        b0 = Math.Min(b0, b);
                                        b1 = Math.Max(b1, b);
                                    }
                                    else
                                    {
                                        int nc = nb << 1, ci = ((by << 1) + dy) * nc + (bx << 1) + dx;
                                        r0 = Math.Min(r0, rangeMinR[l][k - 1][ci]);
                                        r1 = Math.Max(r1, rangeMaxR[l][k - 1][ci]);
                                        g1 = Math.Max(g1, rangeMaxG[l][k - 1][ci]);
                                        b0 = Math.Min(b0, rangeMinB[l][k - 1][ci]);
                                        b1 = Math.Max(b1, rangeMaxB[l][k - 1][ci]);
                                    }
                                }
                            int o = by * nb + bx;
                            a0[o] = r0;
                            a1[o] = r1;
                            a2[o] = g1;
                            a3[o] = b0;
                            a4[o] = b1;
                        }
                    rangeMinR[l][k] = a0;
                    rangeMaxR[l][k] = a1;
                    rangeMaxG[l][k] = a2;
                    rangeMinB[l][k] = a3;
                    rangeMaxB[l][k] = a4;
                }
            }
        }

        // The ranges of level l over the texel rectangle [x0, x1] x [y0, y1] (inclusive, wrapped): out5 = (min g, max g, max G, min m, max m)
        // (decoded). False when the level is not held (l >= RangeLevels).
        internal bool RangeLevel(int l, int x0, int x1, int y0, int y1, float[] out5)
        {
            if (l < 0 || l >= RangeLevels) return false;
            EnsureRanges();
            int n = LevelSize(l), ext = Math.Max(x1 - x0, y1 - y0) + 1, k = 1;
            while ((1 << k) < ext && k + 1 < rangeMinR[l].Length) k++;
            int nb = n >> k;
            int bx0 = x0 >> k, bx1 = x1 >> k, by0 = y0 >> k, by1 = y1 >> k;
            out5[0] = out5[3] = float.MaxValue;
            out5[1] = out5[2] = out5[4] = float.MinValue;
            for (int by = by0; by <= by1; by++)
                for (int bx = bx0; bx <= bx1; bx++)
                {
                    int o = Wrap(by, nb) * nb + Wrap(bx, nb);
                    out5[0] = Math.Min(out5[0], rangeMinR[l][k][o]);
                    out5[1] = Math.Max(out5[1], rangeMaxR[l][k][o]);
                    out5[2] = Math.Max(out5[2], rangeMaxG[l][k][o]);
                    out5[3] = Math.Min(out5[3], rangeMinB[l][k][o]);
                    out5[4] = Math.Max(out5[4], rangeMaxB[l][k][o]);
                }
            return true;
        }

        // FS10 (2) the variance of the decoded B read (the modulation) at a fractional lod (the same blend; GPU twin FsModVariance).
        internal float ModVarianceAt(float lod)
        {
            if (!(lod > 0f)) return MVariance[0];
            int top = Levels - 1;
            if (lod >= top) return MVariance[top];
            int i = (int)Math.Floor(lod);
            float f = lod - i, g = 1f - f;
            return g * g * MVariance[i] + f * f * MVariance[i + 1] + 2f * f * g * MCovariance[i];
        }

        private void SampledMoments(uint seed)
        {
            SampledMoments(seed, 0, GVariance, GCovariance);
            if (ModMips != null) ModMoments(seed);
            else SampledMoments(seed, 2, MVariance, MCovariance);
            SampledMoments(seed, 3, AVariance, ACovariance);
            // FS17 (1): the size channel's moments about its mean AMean (the per-set field is not zero-mean), relative to level 0, so the
            // read's renormalisation AMean + (a - AMean) / sqrt(AVarianceAt(lod)) is the identity at lod 0 and keeps level 0's spread at
            // coarser lods (twin CloudFieldDome.cginc FieldFootRead, _FsSizeLaw.z = AMean)
            if (SizeInA)
            {
                SampledMoments(seed, 3, AVariance, ACovariance, AMean);
                float v0 = Math.Max(AVariance[0], 1e-6f);
                for (int k = 0; k < Levels; k++)
                {
                    AVariance[k] /= v0;
                    ACovariance[k] /= v0;
                }
            }
        }

        // FS17 (1) the size channel's mean (level 0, before encoding); 0 without the size channel
        internal float AMean;

        // FS14 phase F (3): the smooth modulation's variance and covariance per FOOTPRINT level (ReadMod at the footprint lod k, k + 1), so
        // ModVarianceAt / ModResidual keep their footprint-lod indexing
        private void ModMoments(uint seed)
        {
            for (int k = 0; k < Levels; k++)
            {
                double sum2 = 0, sumST = 0;
                bool next = k + 1 < Levels;
                for (int n = 0; n < VariancePoints; n++)
                {
                    float x = CellularNoise.Hash(seed ^ 0x2545f491u, n, 0, 0, 1u) * ModPeriodM, y = CellularNoise.Hash(seed ^ 0x2545f491u, n, 0, 0, 2u) * ModPeriodM;
                    double a = ReadMod(x, y, k);
                    sum2 += a * a;
                    if (next) sumST += a * ReadMod(x, y, k + 1);
                }
                MVariance[k] = (float)Math.Max(1e-6, sum2 / VariancePoints);
                MCovariance[k] = next ? (float)(sumST / VariancePoints) : 0f;
            }
        }

        // FS14 phase C (3) the A channel's variance per level (the size channel's box means shrink toward 0 at far lods; Read renormalises the
        // size channel by it, so S keeps its spread at every footprint; measured: without it S ~0.04 everywhere at orbit, the gate then acted on
        // every set and the far calibration lifted the threshold into an even speckle). GPU twin FsSizeVariance (_FsSizeVar).
        // Phase F (review R3): beyond SizeVarLodCap (the level of the 2 x 457 m box at the 7.14 m texel) floored at that level's variance, so
        // the renormalisation does not amplify the last few top texels at map and high-orbit lods (GPU FS_SIZE_VAR_LOD_CAP).
        internal const int SizeVarLodCap = 7;

        internal float AVarianceAt(float lod)
        {
            float r;
            int top = Levels - 1;
            if (!(lod > 0f)) r = AVariance[0];
            else if (lod >= top) r = AVariance[top];
            else
            {
                int i = (int)Math.Floor(lod);
                float f = lod - i, g = 1f - f;
                r = g * g * AVariance[i] + f * f * AVariance[i + 1] + 2f * f * g * ACovariance[i];
            }
            if (lod > SizeVarLodCap && SizeVarLodCap <= top) r = Math.Max(r, AVariance[SizeVarLodCap]);
            return r;
        }

        // channel ch's sampled variance per level and covariance of consecutive levels (the same points for every channel)
        private void SampledMoments(uint seed, int ch, float[] variance, float[] covariance)
        {
            SampledMoments(seed, ch, variance, covariance, float.NaN);
        }

        // centre NaN: about 0 (the N(0, 1) channels) with the degenerate-top rule; else about centre (FS17 (1) the size channel)
        private void SampledMoments(uint seed, int ch, float[] variance, float[] covariance, float centre)
        {
            bool centred = !float.IsNaN(centre);
            double c0 = centred ? centre : 0.0;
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
                    double a = DecodeSigned(s[ch]) - c0;
                    sum += a;
                    sum2 += a * a;
                    if (next)
                    {
                        SampleLevel(k + 1, u, v, t);
                        double b = DecodeSigned(t[ch]) - c0;
                        sumT += b;
                        sumST += a * b;
                    }
                }
                double mean = sum / VariancePoints;
                // about the true mean 0 (the field is N(0, 1) by construction; the sampled mean is noise)
                variance[k] = (float)Math.Max(1e-6, sum2 / VariancePoints);
                covariance[k] = next ? (float)(sumST / VariancePoints) : 0f;
                if (!centred && Math.Abs(mean) > 1.0) variance[k] = 1f;   // degenerate top levels (one texel)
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

        // FS14 (d) counter: the tiling's vertex fetches of Read (CPU measurement)
        internal long VertexFetches;
        private readonly int[] vi = new int[3], vj = new int[3];

        // FS14 phase C (1) THE SHARP FALLOFF (GPU twin CloudFieldDome.cginc FsFootFalloffSharp / FieldFootRead): the billow tiling's form
        // (BillowVolume: radius^2 FootFalloffR2 = 0.25, w = max(0, R2 - d^2)^2, normalised, then the soft threshold saturate((w - FootSoftE) /
        // (1 - FootSoftE)) renormalised) instead of the simplex falloff max(0, 0.5 - d^2)^4 (radius^2 0.5 > the circumradius^2 0.22: three live
        // vertices everywhere, measured 2.7-3.0 per read). u, v in lattice units.
        internal const float FootFalloffR2 = 0.25f, FootSoftE = 0.12f;
        // MEASUREMENT (phase C): false = the simplex falloff with the size dome (the GPU has no twin of it)
        internal static bool SharpOn = true;
        // MEASUREMENT (phase D): false = the size channel without its per-lod renormalisation (no GPU twin)
        internal static bool SizeRenormOn = true;
        // phase E (1): the modulation's two octaves with the size channel (true, phase C / D) or FS13's one octave (false, the product since
        // phase E: with two octaves a 12-14 km region kept a modulation mean of +-0.2 sd, the regions' cover left the map's by up to 3 %, and
        // low_above sat in a dense +m zone at alpha 0.99; with one octave the regions hold the map within 1.6 %, low_above broken at 0.875)
        internal static bool ModTwoOctaves;

        internal static void VerticesSharp(float u, float v, int[] vi, int[] vj, float[] wn)
        {
            float s = (u + v) * DensityFieldSlice.SimplexF2;
            float fi = (float)Math.Floor(u + s), fj = (float)Math.Floor(v + s);
            float t = (fi + fj) * DensityFieldSlice.SimplexG2;
            float x0 = u - (fi - t), y0 = v - (fj - t);
            int i1 = x0 > y0 ? 1 : 0, j1 = 1 - i1;
            float x1 = x0 - i1 + DensityFieldSlice.SimplexG2, y1 = y0 - j1 + DensityFieldSlice.SimplexG2;
            float x2 = x0 - 1f + 2f * DensityFieldSlice.SimplexG2, y2 = y0 - 1f + 2f * DensityFieldSlice.SimplexG2;
            int i = (int)fi, j = (int)fj;
            vi[0] = i;
            vj[0] = j;
            vi[1] = i + i1;
            vj[1] = j + j1;
            vi[2] = i + 1;
            vj[2] = j + 1;
            wn[0] = SharpFalloff(x0, y0);
            wn[1] = SharpFalloff(x1, y1);
            wn[2] = SharpFalloff(x2, y2);
            float n = (float)(1.0 / Math.Sqrt(Math.Max(wn[0] * wn[0] + wn[1] * wn[1] + wn[2] * wn[2], 1e-30f)));
            for (int k = 0; k < 3; k++) wn[k] = FieldType.Clamp01((wn[k] * n - FootSoftE) / (1f - FootSoftE));
            n = (float)(1.0 / Math.Sqrt(Math.Max(wn[0] * wn[0] + wn[1] * wn[1] + wn[2] * wn[2], 1e-30f)));
            for (int k = 0; k < 3; k++) wn[k] *= n;
        }

        private static float SharpFalloff(float x, float y)
        {
            float a = Math.Max(FootFalloffR2 - (x * x + y * y), 0f);
            return a * a;
        }
        private readonly float[] wn = new float[3], rs = new float[Channels];

        // The blended, decoded footprint channels at (x, y) metres (already rotated / scaled into the field's frame) at lod:
        // out4 = (g normalised by sqrt(VarianceAt(lod)), G per metre, cluster c, lump a). The raw box mean is out4[0] sqrt(VarianceAt(lod)).
        internal void Read(float x, float y, float lod, float[] out4)
        {
            Read(x, y, lod, out4, null);
        }

        // FS19 (1) ph: the type's reduced advection phases (null or zero: the static read, bitwise FS18's): the lattice at (x, y) - FootD with
        // the hash index (i, j) - FootK wrapped (FieldAdvectPhase.Cell), the texture at (x, y) / PeriodM - FootT, the modulation at (x, y) /
        // ModPeriodM - Mod (GPU twin CloudFieldDome.cginc FieldFootReadAdv).
        internal void Read(float x, float y, float lod, float[] out4, FieldAdvectPhase ph)
        {
            float grid = GridM;
            float lx = ph != null ? x - ph.FootDx : x, ly = ph != null ? y - ph.FootDy : y;
            // FS14 phase C (1): the sharp falloff when the size channel is packed (the size-dome product), else FS13's
            if (SizeInA && SharpOn) VerticesSharp(lx / grid, ly / grid, vi, vj, wn);
            else DensityFieldSlice.HeapVerticesOn(lx, ly, grid, vi, vj, wn);
            float g = 0f, g2 = 0f, c = 0f, a = 0f, ws = 0f;
            for (int k = 0; k < 3; k++)
            {
                if (!(wn[k] > 0f)) continue;
                VertexFetches++;
                ws += wn[k];
                int hi = ph != null ? FieldAdvectPhase.Cell(vi[k], ph.FootKi) : vi[k], hj = ph != null ? FieldAdvectPhase.Cell(vj[k], ph.FootKj) : vj[k];
                // FS19 review (1): x / P + (hash - phase), the shader's order (one mad there; hash - 0 is exact, so UT 0 is bitwise FS18's)
                float u = x / PeriodM + (ph != null ? VertexHash(hi, hj, 0u) - ph.FootTu : VertexHash(hi, hj, 0u));
                float v = y / PeriodM + (ph != null ? VertexHash(hi, hj, 1u) - ph.FootTv : VertexHash(hi, hj, 1u));
                Sample(u, v, lod, rs);
                float gk = rs[1] * GradMax;
                g += wn[k] * DecodeSigned(rs[0]);
                g2 += wn[k] * wn[k] * gk * gk;
                c += wn[k] * DecodeSigned(rs[2]);
                a += wn[k] * DecodeSigned(rs[3]);
            }
            out4[0] = g / (float)Math.Sqrt(Math.Max(VarianceAt(lod), VarianceMin));
            out4[1] = (float)Math.Sqrt(g2);
            // phase F (3): the modulation from its smooth untiled texture
            out4[2] = SizeInA && ModMips != null ? ReadMod(x, y, lod, ph) : c;
            // FS17 (1): the size channel's CONVEX blend (a per-set value, not a Gaussian: BakeSizeComponents) and its spread about AMean at
            // level 0's at every lod (AVarianceAt relative to level 0; phase C (3)'s renormalisation, centred)
            if (SizeInA)
            {
                a /= Math.Max(ws, 1e-30f);
                if (SizeRenormOn) a = AMean + (a - AMean) / (float)Math.Sqrt(Math.Max(AVarianceAt(lod), VarianceMin));
            }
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
