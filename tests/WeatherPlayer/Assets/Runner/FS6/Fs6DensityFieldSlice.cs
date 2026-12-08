using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/DensityFieldSlice.cs (CuRecipe,
    // FieldType and DensityFieldSlice) as of 2026-12-06 (the FS6 product state at the FS6 freeze); changed: the namespace and the added
    // using of ReDefinition.Atmospheres.DensityField (CellularNoise). CPU twin of the frozen FS6Resources/Resources/CloudDensityFieldFs6.cginc
    // and CloudFieldDomeFs6.cginc. FS7 changes the product code; the product file is the source.

    // The Cu heap channel's recipe (FS1 phase 2): Heaps is the primary, DomeLattice the comparison cell.
    internal enum CuRecipe
    {
        Heaps = 0,
        DomeLattice = 1,
    }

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

        // FS4 (2) VERTICAL UNION per footprint slice (FS3-CHECK 3): the march unions its steps with exponential-random overlap of length
        // L_v; with the global L_v (~0.67 km in reference-equivalent units) a few-hundred-metre layer is near MAXIMUM overlap, so once the
        // heaps are sub-pixel the column alpha stays near the largest step cover and falls short of the geometric union (GPU - sub-ray
        // -0.064 / -0.188 at orbit_nadir). UnionLvM[k] is the overlap length the march uses for this type at slice k, fitted on the CPU
        // column twin (FieldColumnUnion.Calibrate) so the column alpha equals the sub-ray geometric cover; null or 0 = the global L_v.
        // FS5 (7): per map cover level too, UnionLvM[c][k] at the map cover UnionCovers[c] (FieldColumnUnion.Covers).
        internal float[][] UnionLvM;
        internal float[] UnionCovers;

        // FS4 (7) NEAR FORM (S0-PLAN FS4 (7); FS3 pictures: round heaps, many 1-3 px fragments, popcorn from above). Parameters, the same
        // code for every type:
        //   ErodeLo / ErodeHi: tile A's detail is scaled by smoothstep(ErodeLo, ErodeHi, heap part / HeapSigma): the detail ERODES the heap
        //     shape and no longer creates cloud in the gaps between heaps (Nubis: detail erodes the base shape); Hi <= Lo = off (FS3).
        //   AZScale: tile A's vertical frequency factor (>= 1): its billows become wider than tall (flatter, merged lumps); 1 = FS3.
        // HeapSigma: the heap part's lod-0 spread (set in Build).
        internal float ErodeLo, ErodeHi, AZScale = 1f, HeapSigma = 1f;

        internal float DetailGate(float heapPart)
        {
            if (!(ErodeHi > ErodeLo)) return 1f;
            float s = Clamp01((heapPart / HeapSigma - ErodeLo) / (ErodeHi - ErodeLo));
            return s * s * (3f - 2f * s);
        }

        // FS5 (8a) VERTICAL SPAN PER ELEMENT (FS4-CHECK 3: mid-distance Cu were stacks of flat discs, "pancakes", from tile A's z squeeze
        // AZScale 1.6, and the elements extruded 2D blobs of the 2D heap channel). Parameters, the same code for every type: an element
        // strength u = smoothstep(-1, 1, h_S / SpanSigma) from the heap channels read at the coarse lod SpanLod (the heap averaged over
        // 2^SpanLod texels: large / strong heaps high, small ones low; it varies from element to element, not within one), and the layer
        // coordinate remapped to the element's own span [b, h] = [SpanBaseRise (1 - u), 1 - SpanTopDrop (1 - u)]:
        // z_s = (z_rel - b) / (h - b); outside [0, 1] there is no cloud (the profile is 0). Strong elements keep the whole layer, weak ones
        // top out lower and start a little higher, so neighbouring heaps get different heights and bases and their widest parts sit at
        // different heights (no common ledge planes). SpanTopDrop = SpanBaseRise = 0: off (FS4's form). SpanSigma: set in Build.
        internal float SpanTopDrop, SpanBaseRise, SpanLod = 5f, SpanSigma = 1f;

        internal bool SpanOn { get { return SpanTopDrop > 0f || SpanBaseRise > 0f; } }

        internal float SpanStrength(float heapCoarse)
        {
            float s = Clamp01((heapCoarse / SpanSigma + 1f) * 0.5f);
            return s * s * (3f - 2f * s);
        }

        internal float SpanZ(float zRel, float u)
        {
            if (!SpanOn) return zRel;
            float v = 1f - u;
            float b = SpanBaseRise * v, h = 1f - SpanTopDrop * v;
            return (zRel - b) / Math.Max(h - b, 0.05f);
        }

        // The union length at a slice and map cover (twin of the shader's FieldUnionLv): log-linear in slice per cover level, then
        // log-linear in cover between the two levels around it (end levels held outside); 0 = the global L_v.
        internal float UnionLvAt(float slice, float cover)
        {
            if (UnionLvM == null || UnionCovers == null || UnionLvM.Length == 0) return 0f;
            int n = UnionCovers.Length;
            float c = Math.Max(UnionCovers[0], Math.Min(UnionCovers[n - 1], cover));
            int c0 = 0;
            while (c0 < n - 2 && c > UnionCovers[c0 + 1]) c0++;
            int c1 = Math.Min(c0 + 1, n - 1);
            float a = UnionLvAtLevel(c0, slice), b = UnionLvAtLevel(c1, slice);
            if (!(a > 0f) || !(b > 0f)) return a > 0f ? a : b;
            float wc = c1 > c0 ? (c - UnionCovers[c0]) / (UnionCovers[c1] - UnionCovers[c0]) : 0f;
            return (float)Math.Exp(Math.Log(a) + wc * (Math.Log(b) - Math.Log(a)));
        }

        private float UnionLvAtLevel(int ci, float slice)
        {
            float[] lv = UnionLvM[ci];
            float l = Math.Max(0f, Math.Min(lv.Length - 1, slice));
            int k0 = (int)Math.Floor(l), k1 = Math.Min(k0 + 1, lv.Length - 1);
            float a = lv[k0], b = lv[k1];
            if (!(a > 0f) || !(b > 0f)) return a > 0f ? a : b;
            // log-linear between slices (the length spans decades)
            return (float)Math.Exp(Math.Log(a) + (l - k0) * (Math.Log(b) - Math.Log(a)));
        }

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

        // FS6 (8) THE DOME FORM (S0-PLAN FS6 items 8a-8d; LOOK-1121-STUDY 2-4; parameters, the same code for every type; GPU _FsDome*):
        //   FootScale     the footprint field's features are 1 / FootScale of its own size for this type; FootOffsetX/Y (m in the field's
        //                 frame) decorrelate the types' footprints
        //   Aspect        the dome's horizontal semi-axis over its height on the BODY (the reference aspect times width / height factor of
        //                 the sheet: Kerbin clouds are narrower than tall at s_h 10.6 / s_v 3)
        //   TopLo, TopE0  the core strength: top share topF = TopLo + (1 - TopLo)(1 - exp(-e / TopE0)), e = g_f - g the excess in the
        //                 footprint field's normal units (0 at the set's edge, large in the merged cores), times the cluster lift
        //                 1 + TopGain clamp(-c / 2, -1, 1) (c the cluster channel; low = a cluster core), clamped to [TopLo, 1]
        //   TopFill       the dome's full height as a share of the layer: 1 / (1 + 0.7535 BillowAmp), so the highest billow stays in the layer
        //   BaseLumpM     the region's base offset per unit of the lump channel (clamped to +-2.5)
        //   BillowAmp     the lobes' displacement in units of the dome axis (11-19: 0.5); BandM the crisp surface band (10 reference m);
        //   EdgePower     share^p at footprints <= BandM, p -> 1 by 2 BandM (cover-preserving far)
        //   CurlM         the base distortion of the fine billow reads (m), x (1 - z_rel); WispHeight: below it (z_rel) the fine reads invert
        internal float FootScale = 1f, FootOffsetX, FootOffsetY;
        internal float Aspect = 1f, TopLo = 0.15f, TopE0 = 0.8f, TopGain, TopFill = 0.726f;
        internal float BaseLumpM, BillowAmp = 0.5f, BandM = 10f, EdgePower = 0.5f, CurlM, WispHeight = 0.1f;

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
        // not readonly since FS5 (8b): a configure hook may repaint it (UseStubMap, the formoff knob field without the deck cells)
        internal FieldWeatherMap Map;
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
        // FS6 (8): the product N's textures (FootprintField, BillowVolume) and the billow period on the body (m)
        internal FootprintField Foot;
        internal BillowVolume Billow;
        internal float BillowPeriodM;
        // FS6 KNOB fs5form (set through Build's configure hook): the FS5 N (2D heap cut by the profile, span, eroding detail, keyed cover
        // table, g(C), union per cover) instead of the FS6 N, for pictures and timing beside the new form. GPU: kernel MarchFs5.
        internal bool Fs5Form;

        internal float PeriodHM { get { return H.Size * TexelHM; } }

        internal void SetFilterEmulation(int bits, bool round)
        {
            H.WeightBits = A.WeightBits = B.WeightBits = Map.WeightBits = bits;
            H.WeightRound = A.WeightRound = B.WeightRound = Map.WeightRound = round;
            if (Foot != null)
            {
                Foot.WeightBits = bits;
                Foot.WeightRound = round;
            }
            if (Billow != null)
            {
                Billow.WeightBits = bits;
                Billow.WeightRound = round;
            }
            foreach (FieldType t in Types)
            {
                t.WeightBits = bits;
                t.WeightRound = round;
                if (t.Cover != null)
                {
                    t.Cover.WeightBits = bits;
                    t.Cover.WeightRound = round;
                }
            }
        }

        // Stages of the last Sample's first type with cover (parity export).
        internal float LastX, LastTh, LastQx, LastQy, LastSlice;
        internal int LastType = -1;
        // FS4 (2): the vertical union length of the last Sample (m; 0 = the march's global L_v)
        internal float LastUnionLvM;
        // MEASUREMENT (the scene's parity gate): Sample uses this warped position instead of its own (the map warp's GPU filter differs by up
        // to one UNorm8 step, 2.35 m)
        internal bool UseForcedQ;
        internal float ForcedQx, ForcedQy;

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
                // FS4 (7) near form (Claude's values, look delegated): tile A erodes within -0.5 .. +0.5 sigma of the heap part (no detail-only
                // fragments in the gaps); FS5 (8a): tile A's billows back to 1.1 x flatter (FS4 1.6 made the ledges), the vertical variety from
                // the element span instead: weak heaps top out up to half the layer lower (humilis beside mediocris) and start up to 0.08
                // of the layer higher (Cu bases stay near one level); strength from the heap at lod 5 (384 m box, the heaps' ~700 m
                // spectral peak, FS4-REPORT 3d)
                ErodeLo = -0.5f, ErodeHi = 0.5f, AZScale = 1.1f, SpanTopDrop = 0.5f, SpanBaseRise = 0.08f, SpanLod = 5f,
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
                KneeWidth = 0.25f, Plateau = 0.5f, BaseP0 = 0.3f, Rise = 0.25f, TopExponent = 2f, ZJitter = 0.06f,
                // FS4 (7): a deeper rounded deck base (0.3 at the base, full at 0.25; FS3 0.6 / 0.1): the domes reach further down where they
                // are strong, so cells are thicker in their centres (darker cell undersides with the light); detail erodes within -1 .. 0 sigma;
                // billows 1.3 x flatter; FS5 (8a): billows 1.1 x, the span instead: thin deck parts top out up to 0.25 of the deck lower and
                // start up to 0.25 higher, thick cells keep the whole deck (thicker cells, lower and darker bases); strength from the dome
                // channel at lod 4 (192 m box, the larger dome cells)
                ErodeLo = -1f, ErodeHi = 0f, AZScale = 1.1f, SpanTopDrop = 0.25f, SpanBaseRise = 0.25f, SpanLod = 4f,
                AmpBottom = new[] { 0f, 1.0f, 0.40f, 0.30f, 0.03f, 0f, 0.12f, 0.08f },
                AmpTop = new[] { 0f, 1.0f, 0.45f, 0.30f, 0.12f, 0.08f, 0.03f, 0f },
                WidthM = (float)sheet.OrganisedLengthM(1500.0),
                DepthM = stub.Sc.TopM - stub.Sc.BaseM,
            };
            SetWind(cu, (float)sheet.SystemSpeedMs(7.0), 70f);
            SetWind(sc, (float)sheet.SystemSpeedMs(5.0), 330f);
            SetDome(cu, sheet, 1.0f, 0.15f, 0.8f, 0.35f, 0.03f, 0.5f, 1f, 0f, 0f);
            // Sc: 11-19's stratocumulus class (aspect 4, top gain 0.15, features 1 / 0.8 larger), a thicker minimum (a deck, not a field
            // of humilis), flatter lobes (0.35)
            SetDome(sc, sheet, 4.0f, 0.3f, 0.8f, 0.15f, 0.05f, 0.35f, 0.8f, 0.37f, 0.61f);
            return new[] { cu, sc };
        }

        // FS6 (8): the reference band 10 m, the billow period 2 km (11-19, LOOK-1121-STUDY 2.4) and the curl distortion 0.1 period, all on
        // the body by the sheet's width factor (the lobes scale with the cloud's horizontal size: on the body the dome axis is its horizontal
        // semi-axis).
        internal const float BandRefM = 10f, BillowPeriodRefM = 2000f, CurlShareOfPeriod = 0.1f;

        private static void SetDome(FieldType t, ScaleSheet sheet, float aspectRef, float topLo, float topE0, float topGain, float baseLumpShare,
            float billowAmp, float footScale, float offX, float offY)
        {
            float wf = (float)sheet.SingleCellWidthM(1.0), hf = (float)sheet.SingleCellHeightM(1.0);
            t.Aspect = aspectRef * wf / hf;
            t.TopLo = topLo;
            t.TopE0 = topE0;
            t.TopGain = topGain;
            t.BaseLumpM = baseLumpShare * (t.TopM - t.BaseM);
            t.BillowAmp = billowAmp;
            t.TopFill = 1f / (1f + 0.7535f * billowAmp);
            t.BandM = BandRefM * wf;
            t.CurlM = CurlShareOfPeriod * BillowPeriodRefM * wf;
            t.FootScale = footScale;
            float period = (float)(FootprintField.PeriodRefM * wf);
            t.FootOffsetX = offX * period;
            t.FootOffsetY = offY * period;
        }

        private static void SetWind(FieldType t, float speed, float towardDeg)
        {
            double a = towardDeg * Math.PI / 180.0;
            t.WindEastMs = (float)(speed * Math.Sin(a));
            t.WindNorthMs = (float)(speed * Math.Cos(a));
        }

        internal static DensityFieldSlice Build(StubI1 stub, int tileSize = TileSize, int mapSize = FieldWeatherMap.DefaultSize,
            CuRecipe recipe = CuRecipe.Heaps, int heapSize = HeapSize, bool calibrateCover = true, bool stochasticTiling = true,
            Action<DensityFieldSlice> configure = null, bool calibrateUnion = true, int footSize = FootprintField.DefaultSize,
            int billowSize = BillowVolume.DefaultSize)
        {
            double widthDivisor = 1.0 / stub.Sheet.SingleCellWidthM(1.0);
            HeapRecipe heaps = HeapRecipe.Standard(widthDivisor);
            HeapTexture2D h = BuildHeapTexture(heapSize, TileSeed + 200u, recipe, heaps, widthDivisor);
            WaveletNoiseTile a = BuildTileA(tileSize, TileSeed);
            WaveletNoiseTile b = BuildTileB(tileSize, TileSeed + 100u);
            FieldType[] types = S0Types(stub);
            // FS5 (8b): the deck with closed cells (FieldWeatherMap.DeckCells)
            FieldWeatherMap map = FieldWeatherMap.Build(mapSize, FieldWeatherMap.DefaultTexelM, true, true);
            float shell = Math.Max(types[0].TopM, types[1].TopM) - Math.Min(types[0].BaseM, types[1].BaseM);
            var f = new DensityFieldSlice(h, a, b, types, map, stub.HEffM, shell / ProceduralQuery.ShellVerticalCells);
            f.Recipe = recipe;
            f.Heaps = heaps;
            f.StochasticTiling = stochasticTiling;
            // FS6 (8): the footprint field and the billow volume of the product N
            double wf = stub.Sheet.SingleCellWidthM(1.0);
            f.Foot = FootprintField.Bake(wf, footSize);
            f.Billow = BillowVolume.Bake(billowSize);
            f.BillowPeriodM = (float)(BillowPeriodRefM * wf);
            // FS5 (1c): the eroding detail's variance gains (before the knobs: "additive" switches the form, not the gains)
            f.SetErosionGains();
            // FS4: measurement knobs (the far lod rule, the union calibration) before the tables are built; FS6: the fs5form knob
            configure?.Invoke(f);
            map = f.Map;
            foreach (FieldType t in types)
            {
                t.Thresholds = new float[3][];
                t.HeapSigma = (float)Math.Sqrt(Math.Max(t.AmpTop[0] * t.AmpTop[0] * f.HeapVarianceAt(0, 0f) + t.AmpTop[1] * t.AmpTop[1] * f.HeapVarianceAt(1, 0f), 1e-12f));
                // FS5 (8a): the spread of the element-strength read (top amplitudes, heap at SpanLod)
                t.SpanSigma = (float)Math.Sqrt(Math.Max(t.AmpTop[0] * t.AmpTop[0] * f.HeapVarianceAt(0, t.SpanLod)
                    + t.AmpTop[1] * t.AmpTop[1] * f.HeapVarianceAt(1, t.SpanLod), 1e-12f));
                // the FS5 quantile rows stay in the product build: the stand-in light's density-only query (FieldLightExtinction, item 7's
                // agent) still reads the FS5 coarse form until it is moved onto the FS6 N
                t.Thresholds[0] = f.QuantileRow(t.AmpBottom, 0x51u + (uint)t.Index, t);
                t.Thresholds[1] = f.QuantileRow(t.AmpTop, 0x61u + (uint)t.Index, t);
                t.Thresholds[2] = new float[FieldType.QuantileSteps + 1];
                for (int i = 0; i <= FieldType.QuantileSteps; i++)
                    t.Thresholds[2][i] = Math.Min(t.Thresholds[0][i], t.Thresholds[1][i]);
                f.Bounds(t, map);
                // FS6 far re-derivation: the keyed cover table, g(C), the vertical chord and the union calibration belong to the FS5 N only
                // (fs5form knob); the FS6 N reads none of them (cover = map share by construction; FS6-FAR measurements in the tests)
                if (f.Fs5Form)
                    t.Cover = CoverTable.Build(f, t, 0x6b6e6531u + 977u * (uint)t.Index);
            }
            if (!f.Fs5Form)
                return f;
            if (calibrateCover)
                foreach (FieldType t in types)
                    f.CalibrateCover(t);
            // FS4 phase 1d (c): each type's vertical L_par from its form (the measured vertical chords of its elements), before the union
            // calibration that uses it
            // FS4 pre-run: REVERTED (phase 1d (c) made the far march over-cover at every slice, FS4-REPORT 3d); L_par keeps the sheet depth.
            // The measured chord is logged for information; fitting L_par on the far column against the sub-ray reference is open.
            if (calibrateCover)
                foreach (FieldType t in types)
                    f.MeasureVerticalChordM(t, t.Index == 0 ? UnionCalibrationCoverCu : UnionCalibrationCoverSc, f.UnionLog);
            // FS4 (2): the vertical union per footprint slice against the geometric cover (after g(C), which it reads through MapCover);
            // FS5 (7) per map cover level (FieldColumnUnion.Covers) with the fs5 re-query rule (Rule defaults, FS5 (6))
            if (calibrateUnion)
            {
                var rule = new FieldColumnUnion.Rule
                {
                    GlobalLvM = (float)CoverUnion.DecorrelationLengthM(stub.Sheet),
                    HCellM = shell / 4f,
                };
                foreach (FieldType t in types)
                    FieldColumnUnion.Calibrate(f, t, FieldColumnUnion.Covers, rule, UnionCalibrationColumns, s => f.UnionLog.Add(s));
            }
            return f;
        }

        // FS5 (8b): repaint the stub map (a configure hook; the formoff knob field: deckCells false = FS4's flat deck).
        internal void UseStubMap(bool deckCells, bool fs4Streets = false)
        {
            Map = FieldWeatherMap.Build(Map.Nx, Map.TexelM, true, deckCells, fs4Streets);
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

        // FS4 phase 1d (c): the MEAN VERTICAL CHORD of a type's elements under its current form: columns over the heap texture's sample
        // domain at the type's calibration cover (other types empty), 96 heights through the layer at the fine footprint, cloudy where
        // c > 0.5; the mean length of the cloudy runs (a run cut by the layer's bottom or top counts with its inside length). It replaces the
        // sheet's typical depth as L_par along a vertical ray (FieldType.ChordM), so the march's projected step cover follows the elements'
        // real vertical extent (the Sc form over-covered with the sheet depth: ExploreScDeckFarOverCover).
        internal const int ChordColumns = 2000, ChordHeights = 96;

        internal float MeasureVerticalChordM(FieldType t, float cover, List<string> log = null)
        {
            float[] forcedBefore = ForcedCover;
            ForcedCover = new float[Types.Length];
            ForcedCover[t.Index] = cover;
            float dz = (t.TopM - t.BaseM) / ChordHeights;
            double sum = 0;
            int runs = 0;
            float clear;
            var lengths = new List<float>();
            for (int i = 0; i < ChordColumns; i++)
            {
                float x = CellularNoise.Hash(0x43484f52u, i, 0, 0, 1u) * SampleDomainM, y = CellularNoise.Hash(0x43484f52u, i, 0, 0, 2u) * SampleDomainM;
                int run = 0;
                for (int k = 0; k <= ChordHeights; k++)
                {
                    bool cloudy = k < ChordHeights && Sample(x, y, t.BaseM + (k + 0.5f) * dz, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f;
                    if (cloudy) run++;
                    else if (run > 0)
                    {
                        sum += run * dz;
                        lengths.Add(run * dz);
                        runs++;
                        run = 0;
                    }
                }
            }
            ForcedCover = forcedBefore;
            float mean = runs > 0 ? (float)(sum / runs) : t.DepthM;
            lengths.Sort();
            if (log != null && lengths.Count > 0)
                log.Add(t.Name + " vertical chord: " + runs + " runs, mean " + mean.ToString("0.0") + " m, median " + lengths[lengths.Count / 2].ToString("0.0")
                    + " m, p90 " + lengths[(int)(0.9 * (lengths.Count - 1))].ToString("0.0") + " m (sheet depth " + t.DepthM.ToString("0.0") + " m, layer "
                    + (t.TopM - t.BaseM).ToString("0.0") + " m)");
            return Math.Max(mean, dz);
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
        // Still ONE field (D-FIELD-1): no object, a texture-coordinate rule. The thresholds and the cover table are built from N as blended.
        // FS5 (2): the FS4 1d (b) histogram-preserving blend is REVERTED (FS4-CHECK 2a / 5 (2): no visible gain, +13 % of recon_9 on the GPU,
        // a two-level read with LUTs, 89 MB, 462 s kernel compile, its own red test); the read is FS3's single-level variance-preserving one.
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
            HeapVerticesOn(x, y, HeapGridM, vi, vj, wn);
        }

        // The same on a grid of gridM (FS6 (8a): the footprint field's grid, FootprintField.Read).
        internal static void HeapVerticesOn(float x, float y, float gridM, int[] vi, int[] vj, float[] wn)
        {
            float u = x / gridM, v = y / gridM;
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

        // The blended, centred heap channels (out2[0] Cu, out2[1] Sc) at the heap-frame position (hx, hy) metres (GPU twin FieldHeap): FS5
        // (2) per vertex ONE trilinear read of the texture at lodH, decoded and centred, sum wn_k h_k (FS3's variance-preserving read).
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
                H.Sample(hx / PeriodHM + HeapVertexHash(hvi[k], hvj[k], 0u), hy / PeriodHM + HeapVertexHash(hvi[k], hvj[k], 1u), lodH, sh);
                for (int c = 0; c < 2; c++)
                    out2[c] += hw[k] * (sh[c] * H.Scale[c] + H.Bias[c] - H.MeanOffsetAt(c, lodH));
            }
        }

        // The heap channels' read variance at a lod: the texture's sampled moments (the variance-preserving blend keeps them; BoxSigma,
        // HeapSigma, the GPU's _FqVarC / _FqCovC xy).
        internal float HeapVarianceAt(int c, float lod)
        {
            return H.VarianceAt(c, lod);
        }

        internal float[][] HeapMipVariance { get { return H.MipVariance; } }

        internal float[][] HeapMipCovariance { get { return H.MipCovariance; } }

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
            float dirY = 0f, float tapM = 0f, FieldType form = null)
        {
            // FS4 (7): tile A's vertical frequency factor and the detail gate of the type (null = FS3's form)
            float za = form != null ? z * form.AZScale : z;
            float hx, hy, ax, ay, bx, by;
            Rotate(qx, qy, RotHDeg, out hx, out hy);
            Rotate(qx, qy, RotADeg, out ax, out ay);
            Rotate(qx, qy, RotBDeg, out bx, out by);
            float r = HeapPartAt(amp, hx, hy, lodH, dirX, dirY, tapM);
            float gate = form != null ? form.DetailGate(r) : 1f;
            A.Sample(ax / PeriodAM, ay / PeriodAM, za / PeriodAM, lodA, sa);
            for (int c = 2; c < 4; c++)
                r += gate * amp[c] * Detail(c, sa[c] * A.Scale[c] + A.Bias[c] - A.MeanOffsetAt(c, lodA));
            // the z jitter reads tile A's Perlin channel at a FIXED lod (JitterLod), the same at every footprint: a footprint-dependent read
            // gave the coarse levels a different threshold than the fine ones and biased the table cover +4..8 % at w >= 64 m (FS3 CPU check)
            float lodJ = JitterLodOf(lodA);
            A.Sample(ax / PeriodAM, ay / PeriodAM, za / PeriodAM, lodJ, sj);
            LastPerlinA = sj[3] * A.Scale[3] + A.Bias[3] - A.MeanOffsetAt(3, lodJ);
            // FS4 phase 1d: NO variance gain on the footprint-lod jitter (phase 1b had one; it added +2.7 points of coarse cover at 128 m,
            // because the jitter reads the same Perlin channel that is part of N, ExploreCoverBiasByFs4Part)
            nA = r;
            if (lodB < B.Levels - 1)
            {
                B.Sample(bx / PeriodBM, by / PeriodBM, z / PeriodBM, lodB, sb);
                float nb = 0f;
                for (int c = 0; c < 4; c++)
                    nb += amp[c + 4] * Detail(c + 4, sb[c] * B.Scale[c] + B.Bias[c] - B.MeanOffsetAt(c, lodB));
                r += nb;
            }
            return r;
        }

        // The heap part of N at the heap-frame position (hx, hy): one read, or the two-tap anisotropic read (N's first stage).
        private float HeapPartAt(float[] amp, float hx, float hy, float lodH, float dirX, float dirY, float tapM)
        {
            if (!(tapM > 0f)) return HeapPart(amp, hx, hy, lodH);
            float ox, oy;
            Rotate(dirX * tapM, dirY * tapM, RotHDeg, out ox, out oy);
            return 0.5f * (HeapPart(amp, hx + ox, hy + oy, lodH) + HeapPart(amp, hx - ox, hy - oy, lodH));
        }

        // FS5 (1c) ERODING DETAIL (FS4 (7)'s rule "the detail erodes the heap shape, it does not create cloud", made strict): each detail
        // channel's centred value v (tile A channels 2, 3; tile B channels 4..7 = B 0..3) enters N as -g_o max(0, -v) <= 0: only its low
        // excursions (the gaps between billows, the hollows) cut into the heap part; its high excursions add nothing. g_o restores the
        // channel's lod-0 variance (the one-sided part of a zero-mean value keeps about a third of it), so the detail strength of the near
        // form stays FS5's (Claude). The heap part (with gate, profile, span and cover) is then an UPPER bound of N at every footprint: the
        // clear-air bound needs only the heap's local block maximum (FieldClearBound). AdditiveDetail = FS5's additive centred detail
        // (knob "additive"; GPU _FsDetail[0].z).
        internal bool AdditiveDetail;
        internal readonly float[] DetailGain = { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f };

        internal float Detail(int o, float v)
        {
            return AdditiveDetail ? v : -DetailGain[o] * Math.Max(0f, -v);
        }

        // g_o = sqrt(E[v^2] / Var(max(0, -v))) over the lod-0 texels of the channel (centred values; 1 where degenerate).
        private static float ErosionGain(WaveletNoiseTile tile, int c)
        {
            byte[] b = tile.Mips[0];
            double s2 = 0, sn = 0, sn2 = 0;
            int n = 0;
            for (int i = c; i < b.Length; i += 4)
            {
                double v = b[i] / 255.0 * tile.Scale[c] + tile.Bias[c];
                double e = Math.Max(0.0, -v);
                s2 += v * v;
                sn += e;
                sn2 += e * e;
                n++;
            }
            double ve = sn2 / n - (sn / n) * (sn / n);
            return ve > 1e-12 ? (float)Math.Sqrt((s2 / n) / ve) : 1f;
        }

        internal void SetErosionGains()
        {
            for (int c = 2; c < 4; c++) DetailGain[c] = ErosionGain(A, c);
            for (int c = 0; c < 4; c++) DetailGain[c + 4] = ErosionGain(B, c);
        }

        private readonly float[] hsp = new float[2];

        // FS5 (8a): the layer coordinate z_rel of type t at the warped position (qx, qy) remapped to the element's span (FieldType.SpanZ);
        // the strength reads the heap channels with the TOP amplitudes at max(SpanLod, lodH) (one isotropic read, also where the heap read
        // has two taps). Twin of the shader's FieldSpanStrength / FieldZp. z_rel itself when the span is off.
        // MEASUREMENT ONLY (ExploreCoverRegressionByFs5Change): 0 the product read above; 1 always at SpanLod (no footprint dependence);
        // 2 at max(SpanLod, lodH) but normalised by the heap spread at the read lod (the strength keeps its distribution).
        internal int SpanReadMode;
        // MEASUREMENT ONLY (parity diagnosis): added to the span strength's heap value (the GPU's heap read differs by up to ~0.011).
        internal float SpanHeapOffset;
        // MEASUREMENT ONLY (parity diagnosis): added to the table's x and to nA in the clear-air gate.
        internal float ParityXOffset, ParityNAOffset;

        // FS5 1c COVER TABLE THIRD KEY (CoverTable.AccumulateLearned; set through Build's configure hook before the tables): the table learns
        // the fine cover per (x, t, key) with key = the layer height z_rel (Height, the product) or the span strength u at the footprint's
        // read (Strength); None = the FS4 table (MEASUREMENT). CoverKeyBins key bins, read linearly between two. Choice
        // (ExploreCoverTableKey, gate regions, rel. cover w 64 / 128 / 512 m): FS4 table worst 6.4 % (sc_deck -6.0 / -6.1, cu_field -5.8 at
        // 512); keys alone did not help (height 9.4 %, strength 9.5 %: the lookups the box span skips lose their cloud); with the span
        // envelope (SpanEnvelopeK) the height key gives worst 4.8 % (cu_field +4.8 / +3.1 / +0.9, cu_high -2.2 / -2.2 / -1.6, sc_deck
        // -0.7 / -1.3 / -0.2), the strength key 8.7 % (sc_deck +8.7): the height key separates the heights the span acts on, the strength
        // key mixes them.
        internal CoverKey CoverKeyMode = CoverKey.Height;
        internal int CoverKeyBins = CoverTable.KeyBinsDefault;
        // The cover table's samples (positions) per type (CoverTable.Build); the keyed table's default (CoverTable.KeyedSamples).
        internal int CoverTableSamples = CoverTable.KeyedSamples;

        // The span strength u of the last SpanZ (0.5 when the span is off).
        internal float LastSpanU = 0.5f;

        // The table key of type t at layer height zRel after SpanZ (twin of the shader's FieldCoverKey).
        internal float CoverKeyOf(float zRel)
        {
            return CoverKeyMode == CoverKey.Strength ? LastSpanU : FieldType.Clamp01(zRel);
        }

        internal float SpanZ(FieldType t, float qx, float qy, float zRel, float lodH)
        {
            LastSpanU = 0.5f;
            if (!t.SpanOn) return zRel;
            float hx, hy;
            Rotate(qx, qy, RotHDeg, out hx, out hy);
            float lodS = SpanReadMode == 1 ? t.SpanLod : Math.Min(HeapTopLod, Math.Max(t.SpanLod, lodH));
            HeapCentred(hx, hy, lodS, hsp);
            float hs = t.AmpTop[0] * hsp[0] + t.AmpTop[1] * hsp[1] + SpanHeapOffset;
            if (SpanReadMode == 2)
                hs *= t.SpanSigma / (float)Math.Sqrt(Math.Max(t.AmpTop[0] * t.AmpTop[0] * HeapVarianceAt(0, lodS)
                    + t.AmpTop[1] * t.AmpTop[1] * HeapVarianceAt(1, lodS), 1e-12f));
            LastSpanU = t.SpanStrength(hs);
            // FS5 1c SPAN ENVELOPE: where the read is coarser than SpanLod the strength varies inside the footprint and strong sub-footprint
            // elements reach beyond the box value's span; with the box span the profile is 0 there and Sample makes no lookup, so their
            // cloud is lost (sc_deck's lowest heights empty at 128 m). The profile height takes the span of hs + SpanEnvelopeK x the
            // sub-footprint spread sqrt(sum amp^2 (V(SpanLod) - V(lodS))) (0 at fine footprints); the table, keyed by the box strength
            // (LastSpanU), learns how much of that envelope holds cloud.
            if (SpanEnvelopeK > 0f && lodS > t.SpanLod)
            {
                float vs = t.AmpTop[0] * t.AmpTop[0] * (HeapVarianceAt(0, t.SpanLod) - HeapVarianceAt(0, lodS))
                           + t.AmpTop[1] * t.AmpTop[1] * (HeapVarianceAt(1, t.SpanLod) - HeapVarianceAt(1, lodS));
                return t.SpanZ(zRel, t.SpanStrength(hs + SpanEnvelopeK * (float)Math.Sqrt(Math.Max(vs, 0f))));
            }
            return t.SpanZ(zRel, LastSpanU);
        }

        // The span envelope's width in sub-footprint spreads (GPU twin _FsCoverKey.z; MEASUREMENT knob through configure, 0 = the box span).
        // 2 (Claude): ExploreCoverTableKey with the height key gave the same gate covers at 1.5, 2 and 3 (the table learns the share inside
        // the envelope); 2 keeps the envelope near the strong sub-footprint elements.
        internal const float SpanEnvelopeKDefault = 2f;
        internal float SpanEnvelopeK = SpanEnvelopeKDefault;
        // Spread of N_box at the lods (independent channels).
        internal float BoxSigma(float[] amp, float lodH, float lodA, float lodB)
        {
            float v = 0f;
            for (int c = 0; c < 2; c++)
                v += amp[c] * amp[c] * HeapVarianceAt(c, lodH);
            for (int c = 2; c < 4; c++)
                v += amp[c] * amp[c] * A.VarianceAt(c, lodA);
            for (int c = 0; c < 4; c++)
                v += amp[c + 4] * amp[c + 4] * B.VarianceAt(c, lodB);
            return (float)Math.Sqrt(Math.Max(v, 1e-12f));
        }

        private float[] QuantileRow(float[] amp, uint seed, FieldType form)
        {
            var v = new float[QuantileSamples];
            float dummy;
            for (int n = 0; n < QuantileSamples; n++)
                v[n] = N(amp, U(seed, 3 * n) * SampleDomainM, U(seed, 3 * n + 1) * SampleDomainM, U(seed, 3 * n + 2) * PeriodAM, 0f, 0f, 0f, out dummy,
                    form: form);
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
            // FS4 (7): tile A's z frequency scales its gradient by at most AZScale; the detail gate g(H) adds |A| max |g'| |grad H| (product rule)
            float lHeap = l;
            for (int c = 2; c < 4; c++)
            {
                // FS5 (1c): the eroding form -g max(0, -v) has |grad| <= g |grad v| and |value| <= g |v|
                float ampA = Math.Max(Math.Abs(t.AmpBottom[c]), Math.Abs(t.AmpTop[c])) * (AdditiveDetail ? 1f : DetailGain[c]);
                l += ampA * MaxGradient(A, c) / TexelAM * Math.Max(1f, t.AZScale);
                if (t.ErodeHi > t.ErodeLo)
                    l += ampA * (MaxAbsDecoded(A, c) + MaxAbsMeanOffset(A, c)) * 1.5f / ((t.ErodeHi - t.ErodeLo) * t.HeapSigma) * lHeap;
            }
            for (int c = 0; c < 4; c++)
            {
                float ampB = Math.Max(Math.Abs(t.AmpBottom[c + 4]), Math.Abs(t.AmpTop[c + 4]));
                dB += ampB * (MaxAbsDecoded(B, c) + MaxAbsMeanOffset(B, c));
            }
            float warpGrad = 2f * FieldWeatherMap.WarpAmplitudeM / map.TexelM * (float)Math.Sqrt(2.0);
            t.LipschitzA = l * (1f + warpGrad);
            // FS5 (1c): the bound on the tile-B part from above; the eroding form is <= 0
            t.DetailBound = AdditiveDetail ? dB : 0f;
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

        // FS4 (1) ONE FOOTPRINT-LOD RULE (FS3-CHECK 3; S0-PLAN FS4 (1)): every noise channel is read at lod(w) + FarLodBias(w): the heap
        // (always, FS3), tile A (FarTileABias) and the profile's z jitter at max(JitterLod, tile A's lod) (FarJitterFootprint). FS3 left
        // tile A (raised amplitude) and the jitter (fixed 48 m) at pixel scale at orbit; the threshold turned them into 1-2 px grains
        // ("salt"). FarBiasMax caps the bias (FS3: 1). The cover tables are built with the same rule per slice (CoverTable.Build). Set
        // through Build's configure hook before the tables; MEASUREMENT knobs for the FS4 knob cells, the defaults are the product rule.
        // FarBiasMax 2 (FS3: 1): the FS4 CPU explore at w 95 m found the HEAP the main pixel-scale channel at cap 1 (high-pass variance 0.084
        // against tile A 0.002-0.019, jitter 0.002); cap 2 cut it to 0.018 and the column-cover grain share from 6.1 % to 3.2 %.
        internal bool FarTileABias = true, FarJitterFootprint = true;
        // FarLodK (FS3-CHECK 3: lod = log2(k w / texel), k 1.5-2): the bias gains the Nyquist factor log2 k (FarLodBias). At w 95 m the plain
        // bias reaches only 1.66 (so caps above 2 changed nothing in the explore). FS5 (5): k 1.5 (FS4: 2; FS4 run 3: k 2 over-blurred the
        // far field, 66-98 % of the covered orbit pixels semi-transparent; the k15 knob met the grain bar, orbit 0.04 %, limb 0.28 %).
        internal float FarBiasMax = 3f, FarLodK = 1.5f;

        // FS6 (1): the FS5 baked clear-air bound (FieldClearBound) is REMOVED (FS5-CHECK 2a / 5 rank 1: +40 % cost in the run, 1-2 % fewer
        // samples on the CPU); the clear distance is FS3's Lipschitz radius of the point gate (rT) and the map cell edge.
        // FS4 (2): the union calibration's covers per type (map cover, Claude: the stub's cu_field and deck), columns per slice, its log
        internal const float UnionCalibrationCoverCu = 0.3f, UnionCalibrationCoverSc = 0.7f;
        // 1500 columns: per-column alpha - reference spreads ~0.3; two sets of 160 differed by 0.06, of 600 by up to 0.026 (FS4 phase 1 CPU
        // runs)
        internal const int UnionCalibrationColumns = 1500;
        internal readonly List<string> UnionLog = new List<string>();

        // The far lod bias of footprint w: FS3's growth max(0, log2(w / HeapBiasStartM)) plus the NYQUIST FACTOR, capped at FarBiasMax.
        // FS5 (5): the Nyquist factor is CONTINUOUS FROM THE TEXEL SCALE: nyq = max(0, log2(k w / texel)) - max(0, log2(w / texel)), texel =
        // TexelHM (12 m; tile A's texel is the same 1536 m / 128): the bias that turns the clamped lod max(0, log2(w / texel)) into the
        // Nyquist-filtered max(0, log2(k w / texel)); 0 for w <= texel / k (the read is magnified there), log2 k from w = texel on. FS4
        // ramped log2 k in over 30-60 m and gave 0 below 30 m, so 15-30 m footprints (flight_20km) were read without it (FS4-CHECK 2c).
        // Continuous in w; equal to FS4's rule (with the same k) from 60 m on; k = 1 gives FS3's rule.
        // MEASUREMENT ONLY (ExploreCoverRegressionByFs5Change, set through Build's configure hook): true gives FS4's rule, 0 below 30 m and
        // log2 k ramped in over 30-60 m: bias = clamp(o + log2(k) clamp01(o), 0, cap), o = log2(w / 30).
        internal bool FarLodBiasFs4Rule;

        internal float FarLodBias(float w)
        {
            float ww = Math.Max(w, 1e-6f);
            float o = (float)(Math.Log(ww / HeapBiasStartM) / Math.Log(2.0));
            if (FarLodBiasFs4Rule)
                return Math.Max(0f, Math.Min(FarBiasMax, o + (float)(Math.Log(Math.Max(FarLodK, 1f)) / Math.Log(2.0)) * Math.Max(0f, Math.Min(1f, o))));
            float lt = (float)(Math.Log(ww / TexelHM) / Math.Log(2.0));
            float lk = (float)(Math.Log(Math.Max(FarLodK, 1f)) / Math.Log(2.0));
            float nyq = Math.Max(0f, lt + lk) - Math.Max(0f, lt);
            return Math.Max(0f, Math.Min(FarBiasMax, Math.Max(o, 0f) + nyq));
        }

        // The tile-A lod of a footprint under the rule (unclamped base lod + bias, clamped to the tile's levels).
        internal float LodA(float w)
        {
            float l = (float)(Math.Log(Math.Max(w, 1e-6f) / TexelAM) / Math.Log(2.0)) + (FarTileABias ? FarLodBias(w) : 0f);
            return Math.Max(0f, Math.Min(A.Levels - 1, l));
        }

        // The z jitter's lod: fixed JitterLod (FS3), or max(JitterLod, tile A's lod) under the rule.
        internal float JitterLodOf(float lodA)
        {
            return FarJitterFootprint ? Math.Max(JitterLod, lodA) : JitterLod;
        }

        internal void Lods(float w, out float lodA, out float lodB)
        {
            lodA = LodA(w);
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

        // FS3 form with the FS3 cap (kept for the frozen comparisons and the CPU tests); the field reads FarLodBias (FS4).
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
            float l = HeapStepFactor * delta * hz, bias = FarLodBias(w);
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
            return Fs5Form ? SampleFs5(px, py, pz, wF, delta, vx, vy, vz, timeS, out clearM) : SampleN6(px, py, pz, wF, delta, vx, vy, vz, timeS, out clearM);
        }

        // ---------------------------------------------------------------- FS6 (8) THE PRODUCT N (twin of the shader's FieldSampleN6)
        //
        // Per type with cover f > 0 in the map cell, at the advected, warped position q, height z, footprint w = max(w_F, delta / 4):
        //   band B = max(BandM, w); the layer test before any fetch: z outside [BaseM - 2.5 BaseLumpM - B / 2, TopM + B / 2] -> 0;
        //   footprint read (FootprintField.Read, field frame p_f = R(RotF) q x FootScale + offset, lod log2(1 + w FootScale / texel)):
        //     g (N(0, 1) at every lod), G = |grad g| (per field m), cluster c, lump a;
        //   base = BaseM + BaseLumpM clamp(a, -2.5, 2.5);  g_f = Phi^-1(f);  e = g_f - g;
        //   topF = clamp((TopLo + (1 - TopLo)(1 - exp(-max(e, 0) / TopE0))) (1 + TopGain clamp(-c / 2, -1, 1)), TopLo, 1);
        //   semiH = topF TopFill (TopM - BaseM);  rC = Aspect semiH;  axis = min(rC, semiH);
        //   THE DOME (Dome): u = e / (Gm rC), xv = 1 - min(u, 1), hv = max(z - base, 0) / semiH, F = sqrt(xv^2 + hv^2), q = (1 - F) / |grad F|
        //     (metres; the wall through the LOCAL slope G: metric), (nh, nv) the unit normal;
        //   bands: bh = max(BandM, w), bv = max(BandM, 0.5 delta |v_z|) (the step's vertical extent, never the pixel footprint);
        //   D = min((q + d) / (nh bh + nv bv), min(z - base, TopM - z) / bv)  (DistanceN6; the base plane and the layer top not displaced);
        //   CHEAP TEST (6+): D at d = the largest billow displacement < -1/2 -> 0 without a billow fetch;
        //   billows: d = BillowAmp axis (w0 (b0 - 0.5) + 0.37 w1 s F1 + 0.137 w2 s F2), b0 the volume's R read at the period P, F1 / F2
        //     the centred R reads at 0.37 P / 0.137 P offset by the curl (b0 read's BA) x CurlM (1 - z_rel), s = -1 below WispHeight
        //     rising to +1 above it (inverted wispy base), w_k = saturate(Levels - 2 - lod_k) and lod_k = log2(1 + w / voxel_k);
        //   share = saturate(D + 0.5);  c = share^p, p = EdgePower at w <= BandM rising to 1 at 2 BandM;
        //   CoverageSample: c_vol = c, k_in = kappa x the D3-P05 vertical fraction of [base - bv / 2, TopM + bv / 2] over w_v, r = 0, L_par
        //   the type's chord; the vertical overlap length UnionLvN6M (nested sections). Types combined as FS5.
        // Clear distance: outside the layer band the vertical distance; no type in the cell: the map cell edge (as FS5).
        internal const float RotFDeg = 41.3f;
        // billow read rotations (deg) and offsets (periods) per scale (Claude: irrational-looking, decorrelated)
        internal static readonly float[] BillowScale = { 1f, 0.37f, 0.137f };
        internal static readonly float[] BillowRotDeg = { 17.9f, 73.1f, 131.7f };
        internal static readonly float[] BillowOffset = { 0f, 0.31f, 0.71f };
        // the largest |displacement| per unit BillowAmp axis: 0.5 + 0.5 (0.37 + 0.137) (rank 0..1 centred)
        internal const float BillowBoundUnit = 0.7535f;
        internal const float LumpClamp = 2.5f;

        // Stages of the last SampleN6's first type with cover (parity / stage export): q / B, e, the field position, the footprint read
        internal float LastQOverB, LastExcess, LastDomeQ, LastDisp, LastFootLod;
        internal readonly float[] LastFoot = new float[4];
        private readonly float[] foot4 = new float[4], bill4 = new float[4], bill4b = new float[4];

        internal float FootLod(FieldType t, float w)
        {
            return (float)(Math.Log(1.0 + FootLodK * Math.Max(w, 0f) * t.FootScale / Foot.TexelM) / Math.Log(2.0));
        }

        internal float BillowLod(int k, float w)
        {
            float voxel = BillowPeriodM * BillowScale[k] / Billow.Size;
            return (float)(Math.Log(1.0 + Math.Max(w, 0f) / voxel) / Math.Log(2.0));
        }

        internal float BillowWeight(float lod)
        {
            return FieldType.Clamp01(Billow.Levels - 2 - lod);
        }

        // The footprint channels of type t at the warped position (qx, qy) and footprint w (field frame, tiling, variance-normalised).
        internal void FootAt(FieldType t, float qx, float qy, float w, float[] out4)
        {
            float fx, fy;
            Rotate(qx, qy, RotFDeg, out fx, out fy);
            Foot.Read(fx * t.FootScale + t.FootOffsetX, fy * t.FootScale + t.FootOffsetY, FootLod(t, w), out4);
        }

        // THE DOME of type t from the footprint channels at height z: the half ellipsoid F = sqrt(xv^2 + hv^2) = 1 over the region's flat
        // base (the 11-19 body's surface q = (1 - F) axis = 0):
        //   e = g_f - g (the excess, N(0, 1) units), u = e / (Gm rC) with Gm = GMean0 FootScale (the field's mean slope): u rC is the
        //   distance to the set's edge at the mean slope; xv = 1 - min(u, 1) (unbounded outside the set: > 1), hv = max(z - base, 0) / semiH;
        //   q = (1 - F) / |grad F| (metres, the first-order signed distance to the surface), grad F from d xv / dx = -G / (Gm rC) (G the
        //   LOCAL slope: the wall is metric, (f - u) / |grad u| of 8b in the field's normal units) and d hv / dz = 1 / semiH;
        //   (nh, nv) the unit normal's horizontal and vertical parts (the band: nh bh + nv bv).
        // FAR (Fs6FieldTests.ExploreFs6CoverAcrossLevelsByFarRule / ExploreFs6CoverLossByPart): the dome's coordinate u is the excess at the
        // MEAN slope, not dm = e / G: every section {F < 1} at height z is then a threshold of the N(0, 1) field value, with the same share at
        // every lod of the re-synthesised mips (with dm = e / G the coarse levels' merged sets gave +5.6 % layer-mean cover at 64 m; with dm
        // rescaled by the levels' mean slope, the blended slope's narrower spread gave -3.2 % at 128 m, -12 % at 512 m).
        internal void Dome(FieldType t, float cover, float[] fp, float z, out float baseM, out float axis, out float excess, out float q,
            out float nh, out float nv)
        {
            float H = t.TopM - t.BaseM;
            baseM = t.BaseM + t.BaseLumpM * Math.Max(-LumpClamp, Math.Min(LumpClamp, fp[3]));
            float gf = FootprintField.NormalQuantile(cover);
            excess = gf - fp[0];
            float gm = Foot.GMean0 * t.FootScale;
            float lift = 1f + t.TopGain * Math.Max(-1f, Math.Min(1f, -0.5f * fp[2]));
            float topF = (t.TopLo + (1f - t.TopLo) * (1f - (float)Math.Exp(-Math.Max(excess, 0f) / t.TopE0))) * lift;
            topF = Math.Max(t.TopLo, Math.Min(1f, topF));
            float semiH = topF * t.TopFill * H, rC = t.Aspect * semiH;
            axis = Math.Min(rC, semiH);
            float u = excess / (gm * rC);
            float xv = 1f - Math.Min(u, 1f), hv = Math.Max(z - baseM, 0f) / semiH;
            float fr = (float)Math.Sqrt(xv * xv + hv * hv);
            float gx = u < 1f ? xv * Math.Max(fp[1] * t.FootScale, 1e-9f) / (gm * rC) : 0f, gz = hv / semiH;
            float gn = (float)Math.Sqrt(gx * gx + gz * gz);
            if (gn > 1e-12f)
            {
                q = (1f - fr) * fr / gn;
                nh = gx / gn;
                nv = gz / gn;
            }
            else
            {
                // F's centre (the core at the base): deep inside
                q = axis;
                nh = 0f;
                nv = 1f;
            }
        }

        // MEASUREMENT (Fs6FieldTests): the footprint lod's Nyquist factor, lod = log2(1 + k w FootScale / texel).
        internal float FootLodK = 1f;
        // the region's base of the last ShareN6 (its k_in's vertical fraction)
        private float shareBaseM;

        // The billow displacement of type t at q, z (metres; the curl and wisp at the base), footprint w.
        internal float BillowDisp(FieldType t, float qx, float qy, float z, float baseM, float axis, float w)
        {
            float zr = FieldType.Clamp01((z - baseM) / (t.TopM - t.BaseM));
            float sum = 0f, cx = 0f, cy = 0f;
            for (int k = 0; k < 3; k++)
            {
                float lod = BillowLod(k, w), wk = BillowWeight(lod);
                if (k == 0 && !(wk > 0f)) break;   // the coarsest read faded: the finer ones are too
                if (!(wk > 0f)) continue;
                float rx, ry;
                Rotate(qx, qy, BillowRotDeg[k], out rx, out ry);
                float per = BillowPeriodM * BillowScale[k];
                if (k > 0)
                {
                    float bend = t.CurlM * (1f - zr);
                    rx += cx * bend;
                    ry += cy * bend;
                }
                Billow.Sample(rx / per + BillowOffset[k], ry / per + BillowOffset[k], z / per + BillowOffset[k], lod, k == 0 ? bill4 : bill4b);
                float[] s = k == 0 ? bill4 : bill4b;
                if (k == 0)
                {
                    sum += wk * (s[0] - 0.5f);
                    cx = 2f * s[2] - 1f;
                    cy = 2f * s[3] - 1f;
                }
                else
                {
                    float wisp = 2f * FieldType.Clamp01(zr / Math.Max(t.WispHeight, 1e-4f)) - 1f;
                    sum += wk * BillowScale[k] * wisp * (s[0] - 0.5f);
                }
            }
            return t.BillowAmp * axis * sum;
        }

        internal float EdgePowerAt(FieldType t, float w)
        {
            float x = FieldType.Clamp01((float)(Math.Log(Math.Max(w, 1e-6f) / t.BandM) / Math.Log(2.0)));
            return t.EdgePower + (1f - t.EdgePower) * x;
        }

        // The normalised signed distance D of type t (> 0 inside; the share is saturate(D + 1/2)): the dome's horizontal distance over the
        // horizontal band bh, its vertical distance and the region's base / the layer top over the vertical band bv, each moved by the billow
        // displacement disp (the base plane is not moved: the billows move the base OUTLINE, not the base plane).
        // The normalised signed distance D (> 0 inside; share = saturate(D + 1/2)): the dome's q moved by the billows over the band of the
        // anisotropic footprint box projected on the surface normal, nh bh + nv bv; the region's base plane and the layer top over bv (separate
        // half-spaces, min). One surface, one distance: with separate horizontal / vertical distances of the same surface (min of both) the
        // vertical one cut the horizontal band's outer half (far layer-mean cover -2.8 % at 128 m, -10 % at 512 m over 8 periods); with the
        // nearer of both outside, the clamped vertical inset gave ~1/2 above the rims (+34 % at 128 m) (Fs6FieldTests).
        internal static float DistanceN6(float q, float nh, float nv, float z, float baseM, float layerTop, float disp, float bh, float bv)
        {
            float dome = (q + disp) / Math.Max(nh * bh + nv * bv, 1e-6f);
            return Math.Min(dome, Math.Min(z - baseM, layerTop - z) / bv);
        }

        // The share c of type t at the warped position (qx, qy), height z, cover f, horizontal footprint w (the per-type core of SampleN6);
        // stepV: the vertical extent of the march step the sample stands for (delta |v_z|).
        // The vertical band is max(BandM, VStepFactor stepV): NOT the pixel footprint (the D3-P05 vertical filter w_v dilutes extinction,
        // it never becomes cover: with bv = w_v the layer-mean cover lost 8-9 % at 64-512 m through the ramp below the base), but the step's
        // own vertical extent, so a step cannot pass a dome top or a thin rim thinner than the step without seeing it (with BandM alone the
        // opaque march twin missed 0.03-0.10 of the column cover at 24-1536 m, Fs6FieldTests.ExploreFs6FarUnionWithoutCalibration).
        internal float VStepFactor = 0.5f;
        // The horizontal band in footprints: bh = max(BandM, BandFootFactor w) (8d: max(10 m, footprint) at 1).
        internal float BandFootFactor = 1f;
        // MEASUREMENT (Fs6FieldTests): false evaluates the billows everywhere (the cheap test's exactness check)
        internal bool CheapTestOn = true;

        internal float ShareN6(FieldType t, float cover, float qx, float qy, float z, float w, float stepV, bool stage)
        {
            float bh = Math.Max(t.BandM, BandFootFactor * w), bv = Math.Max(t.BandM, VStepFactor * stepV);
            if (z < t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bv || z > t.TopM + 0.5f * bv)
                return 0f;
            FootAt(t, qx, qy, w, foot4);
            float baseM, axis, excess, qd, nh, nv;
            Dome(t, cover, foot4, z, out baseM, out axis, out excess, out qd, out nh, out nv);
            shareBaseM = baseM;
            float bound = t.BillowAmp * axis * (0.5f * BillowWeight(BillowLod(0, w)) + 0.5f * BillowScale[1] * BillowWeight(BillowLod(1, w))
                                                + 0.5f * BillowScale[2] * BillowWeight(BillowLod(2, w)));
            float disp = 0f, d;
            float dMax = DistanceN6(qd, nh, nv, z, baseM, t.TopM, bound, bh, bv);
            if (CheapTestOn && dMax < -0.5f)
                d = dMax;   // CHEAP TEST (6+): even the largest billow cannot reach the band: share 0 without a billow fetch
            else
            {
                disp = BillowDisp(t, qx, qy, z, baseM, axis, w);
                d = DistanceN6(qd, nh, nv, z, baseM, t.TopM, disp, bh, bv);
            }
            if (stage)
            {
                LastQOverB = d;
                LastExcess = excess;
                LastDomeQ = qd;
                LastDisp = disp;
                LastFootLod = FootLod(t, w);
                Array.Copy(foot4, LastFoot, 4);
            }
            float share = FieldType.Clamp01(d + 0.5f);
            if (!(share > 0f)) return 0f;
            return (float)Math.Pow(share, EdgePowerAt(t, w));
        }

        // FS6 FAR: the dome N's vertical overlap length. Its sections are NESTED within a footprint (the section at a higher z lies inside
        // the one below: the dome narrows upward, and the billows fade where shares are fractional), so steps of one column overlap
        // maximally; a long L_v (LvMaxM of the FS5 fit range) gives that, replacing the per-slice, per-cover union calibration of FS5 (the
        // measurement: Fs6FieldTests.ExploreFs6FarUnionWithoutCalibration). 0 = the march's global L_v (measurement).
        internal float UnionLvN6M = FieldColumnUnion.LvMaxM;

        internal CoverageSample SampleN6(float px, float py, float pz, float wF, float delta, float vx, float vy, float vz, float timeS,
            out float clearM)
        {
            clearM = 0f;
            LastType = -1;
            LastUnionLvM = UnionLvN6M;
            Map.Sample(px, py, map4);
            float wa = Warp ? FieldWeatherMap.WarpAmplitudeM : 0f;
            float w = Math.Max(Math.Max(wF, 0.25f * delta), 1e-6f);
            float hz = (float)Math.Sqrt(vx * vx + vy * vy);
            float wv = Math.Min(wF, VerticalFilterMaxM);
            var q = new QueryResult();
            float clear = float.PositiveInfinity;
            float cuMax, scMax, edgeM;
            Map.CellBound(px, py, out cuMax, out scMax, out edgeM);
            bool anyBound = false;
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
                float bv = Math.Max(t.BandM, VStepFactor * delta * Math.Abs(vz));
                float lo = t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bv, hi = t.TopM + 0.5f * bv;
                clear = Math.Min(clear, Math.Max(pz < lo ? lo - pz : (pz > hi ? pz - hi : 0f), 0f));
                if (!(cover > 0f))
                    continue;
                float ax = px - t.WindEastMs * timeS, ay = py - t.WindNorthMs * timeS;
                Map.Sample(ax, ay, warp4);
                float qx = ax + (2f * warp4[2] - 1f) * wa, qy = ay + (2f * warp4[3] - 1f) * wa;
                if (UseForcedQ)
                {
                    qx = ForcedQx;
                    qy = ForcedQy;
                }
                bool stage = LastType < 0;
                float c = ShareN6(t, cover, qx, qy, pz, w, delta * Math.Abs(vz), stage);
                if (stage && pz >= lo && pz <= hi)
                {
                    LastType = ti;
                    LastQx = qx;
                    LastQy = qy;
                    LastX = LastQOverB;
                    LastTh = LastExcess;
                }
                if (!(c > 0f))
                    continue;
                // k_in = kappa x the D3-P05 vertical box fraction of the region's slab [base - BandM / 2, TopM + BandM / 2] (FS5's rule with
                // the region's base: the vertical filter dilutes extinction, never cover)
                float fv = ProceduralQuery.VerticalFraction(pz, shareBaseM - 0.5f * bv, t.TopM + 0.5f * bv, wv, GroundM);
                var g = new GenusPart { Genus = ti, Kind = GenusKind.Sheet, Kappa = t.KappaPerM, CObj = 1f, CTex = c, R = 0f };
                g.KIn = t.KappaPerM * fv;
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

        // ---------------------------------------------------------------- the FS5 N (knob fs5form; twin of the shader's FieldSample in MarchFs5)

        internal CoverageSample SampleFs5(float px, float py, float pz, float wF, float delta, float vx, float vy, float vz, float timeS,
            out float clearM)
        {
            clearM = 0f;
            LastType = -1;
            LastUnionLvM = 0f;
            float lvCover = 0f;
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
                // MEASUREMENT (parity gate, FS4 run): evaluate at a given warped position (the GPU's measured stage q)
                if (UseForcedQ)
                {
                    qx = ForcedQx;
                    qy = ForcedQy;
                }
                // FS3: the profile and the threshold at the jittered height (no planar base contour or top); FS5 (8a): in the element's own
                // span (outside it the profile is 0)
                float zs = SpanZ(t, qx, qy, zr, lodH);
                float key = CoverKeyOf(zr);   // FS5 1c: the cover table's third key
                float cg = UseCoverMap ? t.MapCover(cover) : cover;
                float cbg = UseCoverMap ? t.MapCover(Math.Min(1f, coverBound + ClearCoverMargin)) : Math.Min(1f, coverBound + ClearCoverMargin);
                float tMin = t.Threshold(2, cbg);
                float budget = tMin - (t.DetailBound + t.Cover.ResidualAt(slice));
                // FS6 (2): the FS5 per-sample heap early-out and its stage split are removed (FS5-CHECK 2b: -4.5 % at best, a second
                // threshold read and sigma_box before the branch); N is read whole, as in FS3, and sigma_box only where the gate does not fire
                float nA;
                float nBox = N(amp, qx, qy, pz, lodH, lodA, lodB, out nA, dirX, dirY, tapM, t);
                float zp = zs < 0f || zs > 1f ? zs : FieldType.Clamp01(zs + t.ZJitter * LastPerlinA);
                float f = cg * t.Profile(zp);
                float th = t.Threshold(zp, f);
                float rT = (budget - nA - ParityNAOffset) / t.LipschitzA;
                // FS3 CLEAR-AIR GATE (S0-PLAN FS3 (3)): where the coarse part plus every bound stays below the lowest threshold the cell can ask
                // for (rT > 0), no fine value can reach t: c = 0 without the table (the GPU skips tile B and the table there)
                float c = 0f, er = 0f, er2 = 0f;
                if (cover > 0f && fv > 0f && f > 0f && !(rT > 0f))
                {
                    float xs = nBox / BoxSigma(amp, sigmaLodH, lodA, lodB) + ParityXOffset;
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
                    t.Cover.Lookup(xs, th, slice, out c, out er, out er2, key);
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
                // FS4 (2): the union length of the type with the larger cover at this footprint (twin of the shader's g_fsLv)
                if (c > lvCover)
                {
                    lvCover = c;
                    LastUnionLvM = t.UnionLvAt(slice, cover);   // FS5 (7): at the sample's map cover
                }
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
