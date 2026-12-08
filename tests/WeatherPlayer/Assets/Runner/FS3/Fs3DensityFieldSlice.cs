using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.WeatherPlayer.Fs3
{
    // FROZEN FS3 COPY (player-only, for the reproducible scene fs3-field): src/Atmospheres/DensityField/DensityFieldSlice.cs (FieldType and
    // DensityFieldSlice) as of the FS3 run (run 2, player build 2026-12-05 19:28, run 19:31-19:48), recovered from the session's edit
    // history; changed: the namespace (CuRecipe stays the product's enum). CPU twin of the frozen
    // FS3Resources/Resources/CloudDensityFieldFs3.cginc; the map is the frozen Fs3FieldWeatherMap.cs. FS4 changed the lods, the overlap
    // length and the map; the product code is the src file.

    // One cloud type of the field (one code path for every type; the types differ by these numbers only). Heights and extinction come from
    // the stub weather input (P03's StubI1 records: scale sheet heights, E-a extinction); the shape numbers are Claude's (FS1 / FS2).
    internal sealed class FieldType
    {
        // Channels: [0, 1] the heap texture (R Cu heaps, G Sc domes), [2, 3] tile A's b, a (3D billow, Perlin), [4..7] tile B.
        internal const int Channels = 8;
        internal const int QuantileSteps = 64;
        // Projected-cover map nodes (FS2 rank 4): g(C) at C = i / CoverMapSteps.
        internal const int CoverMapSteps = 16;

        internal string Name;
        internal int Index;
        internal float BaseM, TopM, KappaPerM;
        // Knee width w_e of the remap density = kappa saturate((N - t) / w_e), in N units (N has about unit spread).
        internal float KneeWidth;
        // Height profile P(z_rel) = 1 up to Plateau, then 1 - ((z_rel - Plateau) / (1 - Plateau))^2 to 0 at the top: the volume cover asked
        // for at z is g(cover) x P (flat base: P is 0 below the base; narrowing head: P falls to the top).
        internal float Plateau;
        // Channel amplitudes at the layer bottom (wispy detail) and top (billowy detail), variance-preserving blend by z_rel.
        internal float[] AmpBottom, AmpTop;
        // Typical element width and depth (m): L_par of the coverage march (chord along the ray).
        internal float WidthM, DepthM;
        // Wind of the type's height band (m/s, east and north): the stand-in for P16's Advect(), one offset per band.
        internal float WindEastMs, WindNorthMs;
        // Thresholds t(f) = Q(1 - f) of N at lod 0, f = i / QuantileSteps: [0] bottom amplitudes, [1] top, [2] the minimum of both.
        internal float[][] Thresholds;
        // Clear-distance bound: Lipschitz constant of the coarse part of N (heap texture + tile A; per metre, warp included) and the bound on
        // |N_B| + mean offsets.
        internal float LipschitzA, DetailBound;
        // The footprint table (c, ER, ER2 given N_box / sigma_box, t and the footprint slice) and the coarse-part residual bound per slice.
        internal CoverTable Cover;
        // FS2 rank 4: g(C) = the volume-cover parameter that gives the map's PROJECTED cover C (calibrated on the twin: the column union over
        // the layer exceeded the per-height cover, FS1-CHECK 3); identity until calibrated.
        internal float[] CoverMap = Identity();

        private static float[] Identity()
        {
            var g = new float[CoverMapSteps + 1];
            for (int i = 0; i <= CoverMapSteps; i++) g[i] = i / (float)CoverMapSteps;
            return g;
        }

        internal float MapCover(float c)
        {
            float x = Clamp01(c) * CoverMapSteps;
            int i = Math.Min((int)x, CoverMapSteps - 1);
            float w = x - i;
            return CoverMap[i] + w * (CoverMap[i + 1] - CoverMap[i]);
        }

        // FS3 SHAPE (FS2-CHECK 2a; S0-PLAN FS3 (1)): a ROUNDED UNDERSIDE and SPREAD TOPS instead of the widest-at-base profile.
        //   z < Rise:              P = BaseP0 + (1 - BaseP0) smoothstep(z / Rise)   (the cross-section grows from the base: no plate)
        //   Rise <= z <= Plateau:  P = 1
        //   z > Plateau:           P = 1 - ((z - Plateau) / (1 - Plateau))^TopExponent   (Cu linear: the tops of different heaps spread
        //                          over the height instead of meeting the layer top together: no mesas)
        // and z_rel is PERTURBED by ZJitter x tile A's centred Perlin channel before the profile and the threshold, so neither the base
        // contour nor the top is a plane. Claude's numbers (FS3).
        internal float BaseP0 = 1f, Rise, TopExponent = 2f, ZJitter;

        internal float Profile(float zRel)
        {
            if (zRel < 0f || zRel > 1f)
                return 0f;
            if (zRel < Rise)
            {
                float s = zRel / Rise;
                return BaseP0 + (1f - BaseP0) * s * s * (3f - 2f * s);
            }
            if (zRel <= Plateau)
                return 1f;
            float u = (zRel - Plateau) / (1f - Plateau);
            return Math.Max(0f, 1f - (float)Math.Pow(u, TopExponent));
        }

        // t(f) for row r (0 bottom, 1 top, 2 min) by linear interpolation in f (the GPU's bilinear row read at the row's centre).
        internal float Threshold(int row, float f)
        {
            float x = Clamp01(f) * QuantileSteps;
            int i = Math.Min((int)x, QuantileSteps - 1);
            float w = WaveletNoiseTile.Quantise(x - i, WeightBits, WeightRound);
            float[] q = Thresholds[row];
            return q[i] + w * (q[i + 1] - q[i]);
        }

        // Between the bottom and top rows at z_rel (the GPU reads the two rows bilinearly in one fetch).
        internal float Threshold(float zRel, float f)
        {
            float z = WaveletNoiseTile.Quantise(Clamp01(zRel), WeightBits, WeightRound);
            return Threshold(0, f) + z * (Threshold(1, f) - Threshold(0, f));
        }

        // GPU filter emulation of the threshold texture's bilinear read (WaveletNoiseTile.Quantise; 0 = exact, the default).
        internal int WeightBits;
        internal bool WeightRound = true;

        // Variance-preserving blend a_o(z) = sqrt((1 - z) a_bottom^2 + z a_top^2) (amplitudes are >= 0).
        internal float Amplitude(int o, float zRel)
        {
            float z = Clamp01(zRel);
            return (float)Math.Sqrt((1f - z) * AmpBottom[o] * AmpBottom[o] + z * AmpTop[o] * AmpTop[o]);
        }

        internal float ChordM(float vx, float vy, float vz)
        {
            float h = (float)Math.Sqrt(vx * vx + vy * vy);
            float a = h / WidthM, b = vz / DepthM;
            return 1f / (float)Math.Sqrt(Math.Max(a * a + b * b, 1e-12f));
        }

        internal static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }
    }

    // THE DENSITY FIELD (S0-PLAN FS1 / FS2, DECISIONS D-FIELD-1): ONE 3D density field, no cloud objects. CPU twin of
    // unity/Assets/ReDefinitionAtmospheres/Shaders/CloudDensityField.cginc (same arithmetic in float; the GPU's filter rounds its weights).
    //
    // Per sample p (local chart metres, z above sea), footprint w_f, step delta, ray v, per type present in the map cell:
    //   q = advected position (p.xy - band wind x time) + map warp read at it;  the HEAP TEXTURE (FS2: 4096^2 RG16 at 12 m = 49.2 km period,
    //   rotated by RotHDeg) at lod H from the ALONG-RAY footprint max(w, 0.5 delta |v_xy|) (FS1-CHECK fix E: the 2D heap channel is filtered
    //   over the step's horizontal extent, the twin-exact isotropic form of an anisotropic read), tile A (3D, 1536 m, rotated by RotADeg) and
    //   tile B (3D, 96 m, rotated by RotBDeg) at the footprint lods (w = max(w_f, delta / 4));  N_box = sum a_o(z_rel) n_o;
    //   f = g(cover) x P(z_rel) (g: the projected-cover calibration);  t = Q(1 - f);  CoverTable at (N_box / sigma_box, t, slice) -> c, ER,
    //   ER2;  k_in = kappa ER / c x the D3-P05 vertical box fraction;  the types combined as P04's Combine.
    internal sealed class DensityFieldSlice
    {
        internal const int TileSize = 128, HeapSize = 4096;
        internal const float PeriodAM = 1536f, PeriodBM = 96f, TexelHM = 12f;
        // Domain rotations per channel group (FS1-CHECK fix D; irrational-looking angles, Claude).
        internal const float RotHDeg = 23.7f, RotADeg = 61.9f, RotBDeg = 37.3f;
        internal const uint TileSeed = 0x46533154u; // "FS1T"
        internal const int QuantileSamples = 40000;
        // Clear-distance bound: margin on the map cover, cap (m) (Claude).
        internal const float ClearCoverMargin = 0.05f, ClearMaxM = 200f;
        // Along-ray footprint factor of the heap lod (Claude): the sample stands for half its step's horizontal extent.
        internal const float HeapStepFactor = 0.5f;

        internal readonly HeapTexture2D H;
        internal readonly WaveletNoiseTile A, B;
        internal readonly FieldType[] Types;
        internal readonly FieldWeatherMap Map;
        internal readonly float GroundM, VerticalFilterMaxM;
        // MEASUREMENT ONLY (tests): the warp switch and a forced cover per type (NaN = the map's).
        internal bool Warp = true;
        internal float[] ForcedCover;
        internal bool UseCoverMap = true;
        // MEASUREMENT ONLY (tests, set through Build): false reads the heap texture once, without the stochastic tiling (the periodic FS2
        // phase-1 field); always true in the product and on the GPU.
        internal bool StochasticTiling = true;
        internal CuRecipe Recipe;
        internal HeapRecipe Heaps;

        internal float PeriodHM { get { return H.Size * TexelHM; } }

        internal void SetFilterEmulation(int bits, bool round)
        {
            H.WeightBits = A.WeightBits = B.WeightBits = Map.WeightBits = bits;
            H.WeightRound = A.WeightRound = B.WeightRound = Map.WeightRound = round;
            foreach (FieldType t in Types)
            {
                t.WeightBits = t.Cover.WeightBits = bits;
                t.WeightRound = t.Cover.WeightRound = round;
            }
        }

        // Stages of the last Sample's first type with cover (parity export).
        internal float LastX, LastTh, LastQx, LastQy, LastSlice;
        internal int LastType = -1;

        private readonly float[] map4 = new float[4], warp4 = new float[4], sa = new float[4], sb = new float[4], sh = new float[2];

        private DensityFieldSlice(HeapTexture2D h, WaveletNoiseTile a, WaveletNoiseTile b, FieldType[] types, FieldWeatherMap map, float groundM,
            float verticalMaxM)
        {
            H = h;
            A = a;
            B = b;
            Types = types;
            Map = map;
            GroundM = groundM;
            VerticalFilterMaxM = verticalMaxM;
        }

        internal float TexelAM { get { return PeriodAM / A.Size; } }

        internal float TexelBM { get { return PeriodBM / B.Size; } }

        // ---------------------------------------------------------------- build

        // The heap texture: R the Cu heap channel by the recipe (Heaps: HeapRecipe; DomeLattice: the phase-1 lattice of 96 m cells), G the
        // Sc domes (192 + 96 m cells), both on the 49 km period.
        internal static HeapTexture2D BuildHeapTexture(int size, uint seed, CuRecipe recipe, HeapRecipe heaps, double widthDivisor)
        {
            float period = size * TexelHM;
            int c96 = (int)Math.Round(period / 96f), c192 = (int)Math.Round(period / 192f), c48 = 2 * c96;
            float[] cu = recipe == CuRecipe.Heaps
                ? heaps.Bake(size, period, widthDivisor, seed + 1u)
                : CellularNoise.Add(CellularNoise.Dome2D(size, c96, 0.5f, 1f, seed + 1u), CellularNoise.Dome2D(size, c48, 0.5f, 1f, seed + 2u), 0.5f);
            float[] sc = CellularNoise.Add(CellularNoise.Dome2D(size, c192, 0.75f, 1.1f, seed + 3u), CellularNoise.Dome2D(size, c96, 0.6f, 1f, seed + 4u), 0.5f);
            return HeapTexture2D.FromChannels(size, new[] { cu, sc }, seed);
        }

        // Tile A: b inverted Worley 3D (48 m), a Perlin 3D (96 m); r, g unused (0) since FS2 (the heap channels moved to the heap texture).
        internal static WaveletNoiseTile BuildTileA(int size, uint seed)
        {
            int s = size / 128;
            var zero = new float[size * size * size];
            var ch = new[]
            {
                zero, (float[])zero.Clone(), CellularNoise.InvertedWorley3D(size, 32 * s, seed + 5u), CellularNoise.Perlin3D(size, 16 * s, seed + 6u),
            };
            return WaveletNoiseTile.FromChannels(size, ch, seed);
        }

        internal static WaveletNoiseTile BuildTileB(int size, uint seed)
        {
            int s = size / 128;
            var ch = new[]
            {
                CellularNoise.InvertedWorley3D(size, 8 * s, seed + 11u), CellularNoise.InvertedWorley3D(size, 16 * s, seed + 12u),
                CellularNoise.Perlin3D(size, 16 * s, seed + 13u), CellularNoise.Perlin3D(size, 32 * s, seed + 14u),
            };
            return WaveletNoiseTile.FromChannels(size, ch, seed + 10u);
        }

        // The S0 types from the stub weather input (heights, extinction) and the sheet (sizes, winds).
        internal static FieldType[] S0Types(StubI1 stub)
        {
            ScaleSheet sheet = stub.Sheet;
            var cu = new FieldType
            {
                Name = "Cu", Index = 0, BaseM = stub.Cu.BaseM, TopM = stub.Cu.TopM,
                KappaPerM = (float)sheet.ExtinctionPerM(CloudMaterial.CumulusMaritimeRefPerM, ExtinctionMedium.CloudMaterial),
                // FS3 (FS2-CHECK 2a): rounded underside (0.3 at the base, full at 0.15), linear decline to the top, z jitter 0.08 of the depth;
                // a real 3D part at the heap scale: tile A's billow (48 m cells) and Perlin raised from 0.30 / 0.15 so the 2D heap channel no
                // longer carries ~90 % of N's variance (about 60 % at the top now)
                KneeWidth = 0.12f, Plateau = 0.15f, BaseP0 = 0.3f, Rise = 0.15f, TopExponent = 1f, ZJitter = 0.08f,
                AmpBottom = new[] { 1.0f, 0f, 0.60f, 0.35f, 0.04f, 0f, 0.12f, 0.09f },
                AmpTop = new[] { 1.0f, 0f, 0.75f, 0.40f, 0.13f, 0.07f, 0.04f, 0f },
                WidthM = (float)sheet.SingleCellWidthM(CumulusPopulation.TypicalDiameterRefM),
                DepthM = (float)sheet.SingleCellHeightM(CumulusPopulation.TypicalDepthRefM),
            };
            var sc = new FieldType
            {
                Name = "Sc", Index = 1, BaseM = stub.Sc.BaseM, TopM = stub.Sc.TopM,
                KappaPerM = (float)sheet.ExtinctionPerM(CloudMaterial.StratocumulusRefPerM, ExtinctionMedium.CloudMaterial),
                // FS3: a rounded deck base (0.6 at the base, full at 0.1), z jitter 0.06, tile A raised for 3D structure
                KneeWidth = 0.25f, Plateau = 0.5f, BaseP0 = 0.6f, Rise = 0.1f, TopExponent = 2f, ZJitter = 0.06f,
                AmpBottom = new[] { 0f, 1.0f, 0.40f, 0.30f, 0.03f, 0f, 0.12f, 0.08f },
                AmpTop = new[] { 0f, 1.0f, 0.45f, 0.30f, 0.12f, 0.08f, 0.03f, 0f },
                WidthM = (float)sheet.OrganisedLengthM(1500.0),
                DepthM = stub.Sc.TopM - stub.Sc.BaseM,
            };
            SetWind(cu, (float)sheet.SystemSpeedMs(7.0), 70f);
            SetWind(sc, (float)sheet.SystemSpeedMs(5.0), 330f);
            return new[] { cu, sc };
        }

        private static void SetWind(FieldType t, float speed, float towardDeg)
        {
            double a = towardDeg * Math.PI / 180.0;
            t.WindEastMs = (float)(speed * Math.Sin(a));
            t.WindNorthMs = (float)(speed * Math.Cos(a));
        }

        internal static DensityFieldSlice Build(StubI1 stub, int tileSize = TileSize, int mapSize = FieldWeatherMap.DefaultSize,
            CuRecipe recipe = CuRecipe.Heaps, int heapSize = HeapSize, bool calibrateCover = true, bool stochasticTiling = true)
        {
            double widthDivisor = 1.0 / stub.Sheet.SingleCellWidthM(1.0);
            HeapRecipe heaps = HeapRecipe.Standard(widthDivisor);
            HeapTexture2D h = BuildHeapTexture(heapSize, TileSeed + 200u, recipe, heaps, widthDivisor);
            WaveletNoiseTile a = BuildTileA(tileSize, TileSeed);
            WaveletNoiseTile b = BuildTileB(tileSize, TileSeed + 100u);
            FieldType[] types = S0Types(stub);
            FieldWeatherMap map = FieldWeatherMap.Build(mapSize, FieldWeatherMap.DefaultTexelM, true);
            float shell = Math.Max(types[0].TopM, types[1].TopM) - Math.Min(types[0].BaseM, types[1].BaseM);
            var f = new DensityFieldSlice(h, a, b, types, map, stub.HEffM, shell / ProceduralQuery.ShellVerticalCells);
            f.Recipe = recipe;
            f.Heaps = heaps;
            f.StochasticTiling = stochasticTiling;
            foreach (FieldType t in types)
            {
                t.Thresholds = new float[3][];
                t.Thresholds[0] = f.QuantileRow(t.AmpBottom, 0x51u + (uint)t.Index);
                t.Thresholds[1] = f.QuantileRow(t.AmpTop, 0x61u + (uint)t.Index);
                t.Thresholds[2] = new float[FieldType.QuantileSteps + 1];
                for (int i = 0; i <= FieldType.QuantileSteps; i++)
                    t.Thresholds[2][i] = Math.Min(t.Thresholds[0][i], t.Thresholds[1][i]);
                f.Bounds(t, map);
                t.Cover = CoverTable.Build(f, t, 0x6b6e6531u + 977u * (uint)t.Index);
            }
            if (calibrateCover)
                foreach (FieldType t in types)
                    f.CalibrateCover(t);
            return f;
        }

        // ---------------------------------------------------------------- projected-cover calibration (FS2 rank 4)

        // Columns and heights of the projected-cover estimate (Claude): a column is covered when c > 0.5 at any of the heights (fine footprint).
        internal const int CoverColumns = 5000, CoverHeights = 24;

        // The PROJECTED cover of a type at a forced (uncalibrated) volume-cover parameter s: the share of columns, over hashed points of the
        // heap texture's period, whose column holds cloud at any height. Fine footprint, no wind, vertical rays.
        internal double ProjectedCover(FieldType t, float s, int columns = CoverColumns, uint seed = 0x50524a43u)
        {
            float[] forcedBefore = ForcedCover;
            bool mapBefore = UseCoverMap;
            ForcedCover = new float[Types.Length];
            ForcedCover[t.Index] = s;
            UseCoverMap = false;
            int hit = 0;
            float clear;
            for (int i = 0; i < columns; i++)
            {
                float x = CellularNoise.Hash(seed, i, 0, 0, 1u) * SampleDomainM, y = CellularNoise.Hash(seed, i, 0, 0, 2u) * SampleDomainM;
                for (int k = 0; k < CoverHeights; k++)
                {
                    float z = t.BaseM + (k + 0.5f) / CoverHeights * (t.TopM - t.BaseM);
                    if (Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                    {
                        hit++;
                        break;
                    }
                }
            }
            ForcedCover = forcedBefore;
            UseCoverMap = mapBefore;
            return hit / (double)columns;
        }

        // g(C) by bisection on s for every node C = i / CoverMapSteps (g(0) = 0, g(1) = 1, monotone).
        internal void CalibrateCover(FieldType t)
        {
            var g = new float[FieldType.CoverMapSteps + 1];
            g[FieldType.CoverMapSteps] = 1f;
            float lo0 = 0f;
            for (int i = 1; i < FieldType.CoverMapSteps; i++)
            {
                float target = i / (float)FieldType.CoverMapSteps;
                float lo = lo0, hi = 1f;
                for (int it = 0; it < 9; it++)
                {
                    float mid = 0.5f * (lo + hi);
                    if (ProjectedCover(t, mid) < target) lo = mid;
                    else hi = mid;
                }
                g[i] = 0.5f * (lo + hi);
                lo0 = g[i];
            }
            t.CoverMap = g;
        }

        // ---------------------------------------------------------------- N and its moments

        private static void Rotate(float x, float y, float deg, out float rx, out float ry)
        {
            double a = deg * Math.PI / 180.0;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
            rx = c * x - s * y;
            ry = s * x + c * y;
        }

        // ---------------------------------------------------------------- stochastic tiling of the heap texture
        //
        // FS2 CPU RE-GATE (FS2-PLAUSIBILITY C5): the rotation-agnostic metric found the 49 km heap period at the orbit footprints (peak 0.34 at
        // 105 m, 0.50 at 200 m, at the heap rotation 23.7 deg, against baselines 0.011 / 0.019); the box search of phase 1 had missed it.
        // Fix (FS1-CHECK's "C", per-region offset): TILING AND BLENDING on a triangle grid (Heitz and Neyret 2018, "High-Performance
        // By-Example Noise using a Histogram-Preserving Blending Operator", Proc. ACM CGIT 1(2), Art. 31; the same tiling-and-blending in Deliot
        // and Heitz 2019, "Procedural Stochastic Textures by Tiling and Blending", GPU Zen 2): every vertex of a triangle grid of HeapGridM
        // (simplex skew, Perlin 2001) reads the heap texture at its own hashed offset; the three reads around a point are blended with the
        // VARIANCE-PRESERVING operator sum w_k n_k / sqrt(sum w_k^2) on the centred values (Heitz and Neyret Sect. 3), so mean and variance
        // (and with them sigma_box and the moments) stay those of the texture. Weights: the radial falloff max(0, 0.5 - d^2)^4 of simplex
        // noise (Gustavson 2005, "Simplex noise demystified"), d in unskewed grid units. A vertex's influence reaches 0.707 HeapGridM = 11.3
        // km, so one offset never spans the 49 km period: a shift by the period lands under other vertices with independent offsets.
        // Still ONE field (D-FIELD-1): no object, a texture-coordinate rule. The histogram transform of Heitz and Neyret (Sect. 4) is not
        // used: the thresholds and the cover table are built from N as blended, at world points over SampleDomainM.
        internal const float HeapGridM = 16000f;
        internal const uint HeapGridSeed = 0x48475244u;   // "HGRD"
        private const float SimplexF2 = 0.36602540378f, SimplexG2 = 0.21132486540f;

        // The domain over which thresholds, cover tables and the cover calibration sample N (m, square): several grid cells and periods.
        internal float SampleDomainM { get { return 4f * PeriodHM; } }

        // lowbias32 (Wellons; credits row "lowbias32"), the GPU twin FsLowBias32.
        internal static uint LowBias32(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        // A vertex's hash in [0, 1) (24 bits), k = 0 / 1 the offset's two axes.
        internal static float HeapVertexHash(int i, int j, uint k)
        {
            // multipliers: the MurmurHash3 finaliser constants (credits row "lowbias32 ... eleventh use")
            uint h = LowBias32(unchecked((uint)i * 0x85ebca6bu) ^ LowBias32(unchecked((uint)j * 0xc2b2ae35u) ^ k ^ HeapGridSeed));
            return (h >> 8) * (1f / 16777216f);
        }

        // The three triangle-grid vertices around (x, y) (metres in the heap's rotated frame) and their normalised weights w_k / sqrt(sum w^2).
        internal static void HeapVertices(float x, float y, int[] vi, int[] vj, float[] wn)
        {
            float u = x / HeapGridM, v = y / HeapGridM;
            float s = (u + v) * SimplexF2;
            float fi = (float)Math.Floor(u + s), fj = (float)Math.Floor(v + s);
            float t = (fi + fj) * SimplexG2;
            float x0 = u - (fi - t), y0 = v - (fj - t);
            int i1 = x0 > y0 ? 1 : 0, j1 = 1 - i1;
            float x1 = x0 - i1 + SimplexG2, y1 = y0 - j1 + SimplexG2;
            float x2 = x0 - 1f + 2f * SimplexG2, y2 = y0 - 1f + 2f * SimplexG2;
            int i = (int)fi, j = (int)fj;
            vi[0] = i;
            vj[0] = j;
            vi[1] = i + i1;
            vj[1] = j + j1;
            vi[2] = i + 1;
            vj[2] = j + 1;
            wn[0] = Falloff(x0, y0);
            wn[1] = Falloff(x1, y1);
            wn[2] = Falloff(x2, y2);
            float n = (float)(1.0 / Math.Sqrt(Math.Max(wn[0] * wn[0] + wn[1] * wn[1] + wn[2] * wn[2], 1e-30f)));
            wn[0] *= n;
            wn[1] *= n;
            wn[2] *= n;
        }

        // max(0, 0.5 - d^2)^4 (simplex noise's falloff, Gustavson 2005). Explored in the FS2 re-gate (FS2-REPORT 4b): ^16 (narrow blend
        // strips) and a 6 km grid did not bring the coarse-footprint cover of 20 km windows within 2 % either; ^4 on 16 km keeps smooth
        // blends and the clustering up to ~11 km.
        private static float Falloff(float x, float y)
        {
            float a = Math.Max(0.5f - (x * x + y * y), 0f);
            a *= a;
            return a * a;
        }

        private readonly int[] hvi = new int[3], hvj = new int[3];
        private readonly float[] hw = new float[3];

        private readonly float[] hc = new float[2];

        // The blended, centred heap channels (out2[0] Cu, out2[1] Sc) at the heap-frame position (hx, hy) metres (GPU twin FieldHeap).
        internal void HeapCentred(float hx, float hy, float lodH, float[] out2)
        {
            if (!StochasticTiling)
            {
                H.Sample(hx / PeriodHM, hy / PeriodHM, lodH, sh);
                for (int c = 0; c < 2; c++)
                    out2[c] = sh[c] * H.Scale[c] + H.Bias[c] - H.MeanOffsetAt(c, lodH);
                return;
            }
            HeapVertices(hx, hy, hvi, hvj, hw);
            out2[0] = out2[1] = 0f;
            for (int k = 0; k < 3; k++)
            {
                if (!(hw[k] > 0f)) continue;
                float ou = HeapVertexHash(hvi[k], hvj[k], 0u), ov = HeapVertexHash(hvi[k], hvj[k], 1u);
                H.Sample(hx / PeriodHM + ou, hy / PeriodHM + ov, lodH, sh);
                for (int c = 0; c < 2; c++)
                    out2[c] += hw[k] * (sh[c] * H.Scale[c] + H.Bias[c] - H.MeanOffsetAt(c, lodH));
            }
        }

        // The heap part of N at the heap-frame position (hx, hy) metres.
        private float HeapPart(float[] amp, float hx, float hy, float lodH)
        {
            HeapCentred(hx, hy, lodH, hc);
            return amp[0] * hc[0] + amp[1] * hc[1];
        }

        // N at the warped, advected position (qx, qy) and height z (metres) at the lods, decoded and mean-offset corrected; nA = the coarse
        // part (heap texture + tile A).
        // FS3: tile A's centred Perlin channel at the last N (the z_rel jitter of the profile), read at JitterLod (48 m texels).
        internal float LastPerlinA;
        internal const float JitterLod = 2f;
        private readonly float[] sj = new float[4];

        // FS3 ANISOTROPIC HEAP READ (FS2-CHECK 2c; S0-PLAN FS3 (1)): tapM > 0 reads the heap at two taps +-tapM along the unit horizontal
        // direction (dirX, dirY) (world chart frame) at lod lodH, averaged, instead of one isotropic read at the along-ray footprint.
        internal float N(float[] amp, float qx, float qy, float z, float lodH, float lodA, float lodB, out float nA, float dirX = 0f,
            float dirY = 0f, float tapM = 0f)
        {
            float hx, hy, ax, ay, bx, by;
            Rotate(qx, qy, RotHDeg, out hx, out hy);
            Rotate(qx, qy, RotADeg, out ax, out ay);
            Rotate(qx, qy, RotBDeg, out bx, out by);
            float r;
            if (tapM > 0f)
            {
                float ox, oy;
                Rotate(dirX * tapM, dirY * tapM, RotHDeg, out ox, out oy);
                r = 0.5f * (HeapPart(amp, hx + ox, hy + oy, lodH) + HeapPart(amp, hx - ox, hy - oy, lodH));
            }
            else r = HeapPart(amp, hx, hy, lodH);
            A.Sample(ax / PeriodAM, ay / PeriodAM, z / PeriodAM, lodA, sa);
            for (int c = 2; c < 4; c++)
                r += amp[c] * (sa[c] * A.Scale[c] + A.Bias[c] - A.MeanOffsetAt(c, lodA));
            // the z jitter reads tile A's Perlin channel at a FIXED lod (JitterLod), the same at every footprint: a footprint-dependent read
            // gave the coarse levels a different threshold than the fine ones and biased the table cover +4..8 % at w >= 64 m (FS3 CPU check)
            A.Sample(ax / PeriodAM, ay / PeriodAM, z / PeriodAM, JitterLod, sj);
            LastPerlinA = sj[3] * A.Scale[3] + A.Bias[3] - A.MeanOffsetAt(3, JitterLod);
            nA = r;
            if (lodB < B.Levels - 1)
            {
                B.Sample(bx / PeriodBM, by / PeriodBM, z / PeriodBM, lodB, sb);
                for (int c = 0; c < 4; c++)
                    r += amp[c + 4] * (sb[c] * B.Scale[c] + B.Bias[c] - B.MeanOffsetAt(c, lodB));
            }
            return r;
        }

        // Spread of N_box at the lods (independent channels).
        internal float BoxSigma(float[] amp, float lodH, float lodA, float lodB)
        {
            float v = 0f;
            for (int c = 0; c < 2; c++)
                v += amp[c] * amp[c] * H.VarianceAt(c, lodH);
            for (int c = 2; c < 4; c++)
                v += amp[c] * amp[c] * A.VarianceAt(c, lodA);
            for (int c = 0; c < 4; c++)
                v += amp[c + 4] * amp[c + 4] * B.VarianceAt(c, lodB);
            return (float)Math.Sqrt(Math.Max(v, 1e-12f));
        }

        private float[] QuantileRow(float[] amp, uint seed)
        {
            var v = new float[QuantileSamples];
            float dummy;
            for (int n = 0; n < QuantileSamples; n++)
                v[n] = N(amp, U(seed, 3 * n) * SampleDomainM, U(seed, 3 * n + 1) * SampleDomainM, U(seed, 3 * n + 2) * PeriodAM, 0f, 0f, 0f, out dummy);
            Array.Sort(v);
            var t = new float[FieldType.QuantileSteps + 1];
            for (int i = 0; i <= FieldType.QuantileSteps; i++)
            {
                double p = 1.0 - (double)i / FieldType.QuantileSteps;
                int k = (int)Math.Round(p * (QuantileSamples - 1));
                t[i] = v[k];
            }
            t[0] = v[QuantileSamples - 1] + 1f;
            return t;
        }

        // Lipschitz constant of the coarse part (heap texture: bilinear, largest neighbour difference per axis / texel; tile A likewise in 3D)
        // times the warp's stretch, and the bound on the tile-B part.
        private void Bounds(FieldType t, FieldWeatherMap map)
        {
            float l = 0f, dB = 0f;
            // the blended heap part sum_k (w_k / s) n_k: |grad| <= (sum_k w_k / s) L_h + sum_k |grad (w_k / s)| max |n_k|, with sum_k w_k / s
            // <= sqrt 3 (three weights) and the weights' gradient bound HeapWeightGradient (per metre)
            float wg = HeapWeightGradient();
            for (int c = 0; c < 2; c++)
            {
                float amp = Math.Max(Math.Abs(t.AmpBottom[c]), Math.Abs(t.AmpTop[c]));
                l += amp * ((float)Math.Sqrt(3.0) * MaxGradientH(H, c) / TexelHM + 3f * wg * MaxAbsCentredH(H, c));
            }
            for (int c = 2; c < 4; c++)
                l += Math.Max(Math.Abs(t.AmpBottom[c]), Math.Abs(t.AmpTop[c])) * MaxGradient(A, c) / TexelAM;
            for (int c = 0; c < 4; c++)
            {
                float ampB = Math.Max(Math.Abs(t.AmpBottom[c + 4]), Math.Abs(t.AmpTop[c + 4]));
                dB += ampB * (MaxAbsDecoded(B, c) + MaxAbsMeanOffset(B, c));
            }
            float warpGrad = 2f * FieldWeatherMap.WarpAmplitudeM / map.TexelM * (float)Math.Sqrt(2.0);
            t.LipschitzA = l * (1f + warpGrad);
            t.DetailBound = dB;
        }

        // The largest gradient magnitude of any normalised blend weight w_k / s (per metre): central differences of 1 m over 40 000 hashed
        // points of two grid cells' square, times 1.25 (the sampled maximum misses the true one by little: the weights are smooth).
        private static float heapWeightGradient = -1f;

        internal static float HeapWeightGradient()
        {
            if (heapWeightGradient >= 0f) return heapWeightGradient;
            var vi = new int[3];
            var vj = new int[3];
            var w0 = new float[3];
            var wx = new float[3];
            var wy = new float[3];
            float g = 0f;
            const float h = 1f;
            for (int n = 0; n < 40000; n++)
            {
                float x = CellularNoise.Hash(0x57475244u, n, 0, 0, 1u) * 2f * HeapGridM, y = CellularNoise.Hash(0x57475244u, n, 0, 0, 2u) * 2f * HeapGridM;
                HeapVertices(x, y, vi, vj, w0);
                int[] ui = (int[])vi.Clone(), uj = (int[])vj.Clone();
                HeapVertices(x + h, y, vi, vj, wx);
                bool sameX = vi[0] == ui[0] && vj[0] == uj[0] && vi[1] == ui[1] && vj[1] == uj[1];
                HeapVertices(x, y + h, vi, vj, wy);
                bool sameY = vi[0] == ui[0] && vj[0] == uj[0] && vi[1] == ui[1] && vj[1] == uj[1];
                if (!sameX || !sameY) continue;   // a triangle edge between the points (the weights are continuous there; skip the pair)
                for (int k = 0; k < 3; k++)
                {
                    float gx = (wx[k] - w0[k]) / h, gy = (wy[k] - w0[k]) / h;
                    g = Math.Max(g, (float)Math.Sqrt(gx * gx + gy * gy));
                }
            }
            heapWeightGradient = 1.25f * g;
            return heapWeightGradient;
        }

        // The largest |centred decoded value| of a heap channel at any level (mean offsets included).
        private static float MaxAbsCentredH(HeapTexture2D tile, int c)
        {
            ushort[] m = tile.Mips[0];
            float lo = float.MaxValue, hi = float.MinValue;
            for (int i = c; i < m.Length; i += 2)
            {
                float v = m[i] / 65535f * tile.Scale[c] + tile.Bias[c];
                lo = Math.Min(lo, v);
                hi = Math.Max(hi, v);
            }
            float off = 0f;
            foreach (float o in tile.MeanOffset[c])
                off = Math.Max(off, Math.Abs(o));
            return Math.Max(Math.Abs(lo), Math.Abs(hi)) + off;
        }

        private static float MaxGradientH(HeapTexture2D tile, int c)
        {
            int n = tile.Size;
            ushort[] m = tile.Mips[0];
            float mx = 0f, my = 0f;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int v = m[(y * n + x) * 2 + c];
                    mx = Math.Max(mx, Math.Abs(m[(y * n + (x + 1) % n) * 2 + c] - v));
                    my = Math.Max(my, Math.Abs(m[(((y + 1) % n) * n + x) * 2 + c] - v));
                }
            float s = tile.Scale[c] / 65535f;
            return (float)Math.Sqrt(mx * mx + my * my) * s;
        }

        private static float MaxGradient(WaveletNoiseTile tile, int c)
        {
            int n = tile.Size;
            float[] m = new float[3];
            for (int z = 0; z < n; z++)
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float v = tile.Texel(0, x, y, z, c);
                m[0] = Math.Max(m[0], Math.Abs(tile.Texel(0, x + 1, y, z, c) - v));
                m[1] = Math.Max(m[1], Math.Abs(tile.Texel(0, x, y + 1, z, c) - v));
                m[2] = Math.Max(m[2], Math.Abs(tile.Texel(0, x, y, z + 1, c) - v));
            }
            return (float)Math.Sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
        }

        private static float MaxAbsDecoded(WaveletNoiseTile tile, int c)
        {
            float m = 0f;
            byte[] b = tile.Mips[0];
            for (int i = c; i < b.Length; i += 4)
                m = Math.Max(m, Math.Abs(b[i] / 255f * tile.Scale[c] + tile.Bias[c]));
            return m;
        }

        private static float MaxAbsMeanOffset(WaveletNoiseTile tile, int c)
        {
            float m = 0f;
            foreach (float o in tile.MeanOffset[c])
                m = Math.Max(m, Math.Abs(o));
            return m;
        }

        private static float U(uint seed, int i)
        {
            return CellularNoise.Hash(seed, i, 0, 0, 0x55u);
        }

        // ---------------------------------------------------------------- the per-sample query (twin of FieldSample)

        internal void Lods(float w, out float lodA, out float lodB)
        {
            lodA = Math.Max(0f, Math.Min(A.Levels - 1, (float)(Math.Log(Math.Max(w, 1e-6f) / TexelAM) / Math.Log(2.0))));
            lodB = Math.Max(0f, Math.Min(B.Levels - 1, (float)(Math.Log(Math.Max(w, 1e-6f) / TexelBM) / Math.Log(2.0))));
        }

        // Heap lod, clamped to 7 (the GPU's moment arrays hold 8 levels, FieldQueryProcedural FQ_LEVELS; lod 7 = a 1.5 km footprint, beyond
        // every S0 view but the map view).
        internal const float HeapTopLod = 7f;

        internal float LodH(float wH)
        {
            return Math.Max(0f, Math.Min(Math.Min(H.Levels - 1, HeapTopLod), (float)(Math.Log(Math.Max(wH, 1e-6f) / TexelHM) / Math.Log(2.0))));
        }

        // FS3 FAR LOOK (FS2-CHECK 2b (i); S0-PLAN FS3 (4)): the heap channel's lod bias grows with the (isotropic) footprint w: 0 below
        // HeapBiasStartM, + log2(w / HeapBiasStartM) above, at most HeapBiasMax. 1-3 px heaps at orbit become sub-pixel cover (grey with
        // clumps) instead of resolved grains ("salt"). The cover tables are built with the same bias per slice (CoverTable.Build).
        internal const float HeapBiasStartM = 30f, HeapBiasMax = 1f;

        internal static float HeapLodBias(float w)
        {
            return Math.Max(0f, Math.Min(HeapBiasMax, (float)(Math.Log(Math.Max(w, 1e-6f) / HeapBiasStartM) / Math.Log(2.0))));
        }

        // The heap read of a sample: the along-ray extent L = HeapStepFactor delta |v_xy| against the CROSS-RAY footprint wF (the screen
        // footprint; w = max(wF, delta / 4) already holds the along-ray step, so a test against w could never fire: FS3 plausibility review,
        // R4). L <= 2 wF: one read at lod(max(w, L)) + bias; L > 2 wF: two taps at +-L / 4 along the ray at lod(max(wF, L / 2)) + bias (FS3
        // anisotropic read); sigmaLod = the lod whose sampled variance stands for the read (two taps: + 0.5, the average of two nearly
        // independent reads halves it). The bias follows w (the cover table's slice footprint).
        internal void HeapRead(float wF, float w, float delta, float hz, out float lodH, out float tapM, out float sigmaLod)
        {
            float l = HeapStepFactor * delta * hz, bias = HeapLodBias(w);
            if (l > 2f * wF)
            {
                lodH = Math.Min(HeapTopLod, LodH(Math.Max(wF, 0.5f * l)) + bias);
                tapM = 0.25f * l;
                sigmaLod = Math.Min(HeapTopLod, lodH + 0.5f);
            }
            else
            {
                lodH = Math.Min(HeapTopLod, LodH(Math.Max(w, l)) + bias);
                tapM = 0f;
                sigmaLod = lodH;
            }
        }

        internal float Slice(float w)
        {
            return CoverTable.SliceOf((float)(Math.Log(Math.Max(w, 1e-6f) / TexelBM) / Math.Log(2.0)));
        }

        internal CoverageSample Sample(float px, float py, float pz, float wF, float delta, float vx, float vy, float vz, float timeS,
            out float clearM)
        {
            clearM = 0f;
            LastType = -1;
            Map.Sample(px, py, map4);
            float wa = Warp ? FieldWeatherMap.WarpAmplitudeM : 0f;
            float w = Math.Max(wF, 0.25f * delta);
            float hz = (float)Math.Sqrt(vx * vx + vy * vy);
            float lodA, lodB;
            Lods(w, out lodA, out lodB);
            float lodH, tapM, sigmaLodH;
            HeapRead(wF, w, delta, hz, out lodH, out tapM, out sigmaLodH);
            float dirX = hz > 1e-6f ? vx / hz : 0f, dirY = hz > 1e-6f ? vy / hz : 0f;
            float slice = Slice(w);
            float wv = Math.Min(wF, VerticalFilterMaxM);
            var q = new QueryResult();
            float clear = float.PositiveInfinity;
            float cuMax, scMax, edgeM;
            Map.CellBound(px, py, out cuMax, out scMax, out edgeM);
            bool anyBound = false, staged = false;
            for (int ti = 0; ti < Types.Length; ti++)
            {
                FieldType t = Types[ti];
                float cover = map4[ti];
                float coverBound = ti == 0 ? cuMax : scMax;
                if (ForcedCover != null)
                {
                    cover = ForcedCover[ti];
                    coverBound = cover;
                }
                if (!(coverBound > 0f))
                    continue;
                anyBound = true;
                float zr = (Math.Max(t.BaseM, Math.Min(t.TopM, pz)) - t.BaseM) / (t.TopM - t.BaseM);
                float fv = ProceduralQuery.VerticalFraction(pz, t.BaseM, t.TopM, wv, GroundM);
                var amp = new float[FieldType.Channels];
                for (int o = 0; o < FieldType.Channels; o++)
                    amp[o] = t.Amplitude(o, zr);
                float ax = px - t.WindEastMs * timeS, ay = py - t.WindNorthMs * timeS;
                Map.Sample(ax, ay, warp4);
                float qx = ax + (2f * warp4[2] - 1f) * wa, qy = ay + (2f * warp4[3] - 1f) * wa;
                float nA;
                float nBox = N(amp, qx, qy, pz, lodH, lodA, lodB, out nA, dirX, dirY, tapM);
                // FS3: the profile and the threshold at the jittered height (no planar base contour or top)
                float zp = FieldType.Clamp01(zr + t.ZJitter * LastPerlinA);
                float cg = UseCoverMap ? t.MapCover(cover) : cover;
                float f = cg * t.Profile(zp);
                float th = t.Threshold(zp, f);
                float xs = nBox / BoxSigma(amp, sigmaLodH, lodA, lodB);
                float cbg = UseCoverMap ? t.MapCover(Math.Min(1f, coverBound + ClearCoverMargin)) : Math.Min(1f, coverBound + ClearCoverMargin);
                float tMin = t.Threshold(2, cbg);
                float rT = (tMin - (nA + t.DetailBound + t.Cover.ResidualAt(slice))) / t.LipschitzA;
                // FS3 CLEAR-AIR GATE (S0-PLAN FS3 (3)): where the coarse part plus every bound stays below the lowest threshold the cell can ask
                // for (rT > 0), no fine value can reach t: c = 0 without the table (the GPU skips tile B and the table there)
                float c = 0f, er = 0f, er2 = 0f;
                if (cover > 0f && fv > 0f && f > 0f && !(rT > 0f))
                {
                    if (!staged)
                    {
                        // the stages of the first type that reaches the table (parity export; the GPU stages there too)
                        LastX = xs;
                        LastTh = th;
                        LastType = ti;
                        LastSlice = slice;
                        LastQx = qx;
                        LastQy = qy;
                        staged = true;
                    }
                    t.Cover.Lookup(xs, th, slice, out c, out er, out er2);
                }
                float dzLayer = (pz < t.BaseM ? t.BaseM - pz : (pz > t.TopM ? pz - t.TopM : 0f)) - 0.5f * wv;
                clear = Math.Min(clear, Math.Max(Math.Max(rT, 0f), dzLayer));
                if (!(c > 0f))
                    continue;
                var g = new GenusPart { Genus = ti, Kind = GenusKind.Sheet, Kappa = t.KappaPerM, CObj = 1f, CTex = c };
                g.KIn = c > 1e-6f ? t.KappaPerM * er / c : t.KappaPerM;
                g.R = c > 1e-6f && er > 1e-6f ? Math.Max(0f, er2 * c / (er * er) - 1f) : 0f;
                g.KIn *= fv;
                g.LPar = t.ChordM(vx, vy, vz);
                if (q.Count == 0) q.P0 = g;
                else q.P1 = g;
                q.Count++;
            }
            CoverageSample x = ProceduralQuery.Combine(q, 0f, 0f);
            if (!(x.CVol > 0f))
            {
                float r = anyBound ? Math.Min(clear, edgeM) : edgeM / Math.Max(hz, 1e-3f);
                clearM = r >= 0f && r < float.PositiveInfinity ? Math.Min(r, ClearMaxM) : 0f;
            }
            return x;
        }
    }
}
