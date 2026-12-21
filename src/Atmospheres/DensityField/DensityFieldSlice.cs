using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.DensityField
{
    // The FS5 N's Cu heap channel recipe (the frozen FS2-FS4 scenes name it too).
    internal enum CuRecipe
    {
        Heaps = 0,
    }

    // One cloud type of the field (one code path for every type; the types differ by these numbers only). Heights and extinction come from
    // the stub weather input (P03's StubI1 records: scale sheet heights, E-a extinction); the shape numbers are own values.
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
        // FS19 (1): the band displacement reduced per read (DensityFieldSlice.SetAdvection; zero = the static field)
        internal readonly FieldAdvectPhase Phase = new FieldAdvectPhase();
        // FS19 (2) MEASUREMENT ONLY: the second evolution phase's reduced phases (read only when DensityFieldSlice.EvolveW > 0; the same tile
        // at D + EvolveOrigin)
        internal readonly FieldAdvectPhase PhaseB = new FieldAdvectPhase();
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
        // contour nor the top is a plane. Own values.
        internal float BaseP0 = 1f, Rise, TopExponent = 2f, ZJitter;

        // THE DOME FORM (S0-PLAN FS7 "Form", FS8 (2); LOOK-1121-STUDY 2-4; parameters, the same code for every type; GPU _FsDome*):
        //   FootScale     the footprint field's features are 1 / FootScale of its own size for this type; FootOffsetX/Y (m in the field's
        //                 frame) decorrelate the types' footprints
        //   TopMid, TopCoverGain, TopLo, TopGain
        //                 the top share from the map cover f and the cluster channel c only (one top per region, as the 11-19 body):
        //                 topF = clamp((TopMid + TopCoverGain (f - 1/2)) (1 + TopGain clamp(-c / 2, -1, 1)), TopLo, 1) (c low = a cluster
        //                 core: taller clouds)
        //   TopFill       semiH as a share of the region's layer (TopM - base), so that the body's highest point stays in the layer: the
        //                 product's hull reaches base + semiH (1 + 2 BillowAmp ErosionUnit): 1 / (1 + 2 BillowAmp ErosionUnit) (Build); the knob
        //                 fs7form's additive billows: 1 / (1 + BillowBoundUnit BillowAmp)
        //   LowerShare    FS8 (2) ROUNDED UNDERSIDE: the dome's lower semi-axis semiL = LowerShare semiH below its widest section at
        //                 base + semiL (the upper semi-axis semiU = semiH - semiL); the fs5form's Rise (its profile reached the full section at
        //                 Rise of a full-height heap)
        //   RimKnee       FS8 (2) TRANSLUCENT RIM: the density ramps from 0 at the surface to 1 at the depth RimKnee semiU along the normal (a
        //                 share of the dome's height, S0-PLAN FS8 (2) / FS7-CHECK 6.2c); the fs5form's KneeWidth (its density knee in units of
        //                 N's spread)
        //   SetChordM, RimMaxM
        //                 the rim width rC = clamp(RimChordShare SetChordM f exp(g_f^2 / 2), BandM, RimMaxM): half the mean chord of the
        //                 footprint set at the local cover (FootprintField.MeanChordM, body metres), the set's own horizontal scale; set by
        //                 Build from the baked field
        //   BaseLumpM     the region's base offset per unit of the lump channel (clamped to +-2.5)
        //   BillowAmp     the erosion depth scale in units of semiH (11-19: 0.5 of the dome axis); BillowPeriodM the billow volume's period
        //                 for this type: BillowAmp semiH_mid / LobeRatio, semiH_mid = TopMid TopFill (TopM - BaseM) (the size class's dome at
        //                 cover 1/2)
        //   BandM         the surface band (10 reference m); EdgePower share^p at footprints <= BandM, p -> 1 by 2 BandM (knob fs7form only)
        //   CurlM         the base distortion of the fine billow reads (m), x (1 - z_rel); WispHeight: below it (z_rel) the fine reads erode
        //                 wispy (inverted)
        internal float FootScale = 1f, FootOffsetX, FootOffsetY;
        internal float TopLo = 0.15f, TopGain, TopFill = 1f, TopMid = 0.7f, TopCoverGain = 1f, LowerShare, RimKnee;
        internal float SetChordM, RimMaxM, BillowPeriodM;
        // FS17 (2) the layer depth of the billow period (SetBillowPeriod); 0 = TopM - BaseM
        internal float BillowLayerM;
        //   ThresholdCover the excursion threshold's cover per map cover and footprint level: ThresholdCoverLevels x ThresholdCoverNodes values
        //                 (level-major) at f = i / (nodes - 1) and w = ThresholdLevelW0 2^k (half octaves of the former 4^k levels since FS8
        //                 (3): the twin's alpha is not linear in the threshold between whole-octave levels), linear in f and in log2 w between, held outside
        //                 (null = identity; DensityFieldSlice.CalibrateThreshold): g_f = Phi^-1(ThresholdCover(f, w)), so that the IMAGE is the
        //                 same at every footprint (level 0: the geometric union over heights is the map's f; levels >= 1: the march's
        //                 optical alpha is the near image's; the billows fade with w, the union shrinks). rC follows the threshold's set, topF the
        //                 map cover.
        internal float[] ThresholdCover;
        internal const int ThresholdCoverNodes = 16, ThresholdCoverLevels = 13;
        internal const float ThresholdLevelW0 = 0.5f;
        // MEASUREMENT / FIT: a fixed threshold cover instead of the table (NaN = the table)
        internal float ThresholdCoverOverride = float.NaN;

        // The footprint of table level k: ThresholdLevelW0 2^k.
        internal static float ThresholdLevelW(int level)
        {
            return ThresholdLevelW0 * (float)Math.Pow(2.0, level);
        }

        // The table's level coordinate at footprint w: log2(w / ThresholdLevelW0), clamped to the levels.
        internal static float ThresholdLevel(float w)
        {
            float l = (float)(Math.Log(Math.Max(w, 1e-6f) / ThresholdLevelW0) / Math.Log(2.0));
            return Math.Max(0f, Math.Min(ThresholdCoverLevels - 1, l));
        }

        private float NodeRow(int level, float cover)
        {
            float x = Clamp01(cover) * (ThresholdCoverNodes - 1);
            int i = Math.Min((int)x, ThresholdCoverNodes - 2), o = level * ThresholdCoverNodes;
            return ThresholdCover[o + i] + (x - i) * (ThresholdCover[o + i + 1] - ThresholdCover[o + i]);
        }

        // The threshold cover at map cover f and footprint w. (FS14 phase D's per-ray row cache on the GPU and its CPU miss counter were
        // removed in phase F4: the GPU run measured the cache slower in every view.)
        internal float ThresholdCoverOf(float cover, float w)
        {
            if (!float.IsNaN(ThresholdCoverOverride)) return ThresholdCoverOverride;
            if (ThresholdCover == null) return cover;
            float l = ThresholdLevel(w);
            int k = Math.Min((int)l, ThresholdCoverLevels - 2);
            float a = NodeRow(k, cover);
            return a + (l - k) * (NodeRow(k + 1, cover) - a);
        }

        // The smallest threshold cover over all footprint levels at map cover f (a lower bound for any footprint).
        internal float ThresholdCoverOf(float cover)
        {
            if (!float.IsNaN(ThresholdCoverOverride)) return ThresholdCoverOverride;
            if (ThresholdCover == null) return cover;
            float m = float.MaxValue;
            for (int k = 0; k < ThresholdCoverLevels; k++) m = Math.Min(m, NodeRow(k, cover));
            return m;
        }        internal float BaseLumpM, BillowAmp = 0.5f, BandM = 10f, EdgePower = 0.5f, CurlM, WispHeight = 0.1f;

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
        // Domain rotations per channel group (own values: irrational-looking angles, so the channels' tile axes do not align).
        internal const float RotHDeg = 23.7f, RotADeg = 61.9f, RotBDeg = 37.3f;
        internal const uint TileSeed = 0x46533154u; // "FS1T"
        internal const int QuantileSamples = 40000;
        // Clear-distance bound: margin on the map cover, cap (m) (own values).
        internal const float ClearCoverMargin = 0.05f, ClearMaxM = 200f;
        // Along-ray footprint factor of the heap lod (own value): the sample stands for half its step's horizontal extent.
        internal const float HeapStepFactor = 0.5f;

        // The FS5 N's tiles (knob fs5form only; null in the product field, which reads FootprintField and BillowVolume)
        internal WaveletNoiseTile A, B;
        internal readonly FieldType[] Types;
        internal readonly FieldWeatherMap Map;
        internal readonly float GroundM, VerticalFilterMaxM;
        // Test switches (the CPU tests and the scene's measurements; the product never sets them): the warp, a forced cover per type (NaN =
        // the map's), the FS5 N's g(C).
        internal bool Warp = true;
        internal float[] ForcedCover;
        internal bool UseCoverMap = true;
        // the dome N's textures (FootprintField, BillowVolume)
        internal FootprintField Foot;
        internal BillowVolume Billow;
        // KNOB fs5form (set through Build's configure hook): the FS5 N (2D heap cut by the profile, span, eroding detail, keyed cover
        // table, g(C), union per cover) instead of the dome N, for pictures and timing beside it. GPU: kernels MarchFs5, LightFillFs5.
        // FS8 (2) SAME FIELD: the FS5 N's heap channel c is the PRODUCT'S footprint read of type c (HeapCentred: -g_w, the box mean of the
        // same footprint field at the same rotation, FootScale, offset, tiling, warp and wind as the dome N), so its clouds stand where the
        // product's do; the FS5 heap texture (HeapRecipe heaps, Sc domes, its own 49 km tiling) is no longer baked. Shared with the product:
        // the map (cover, warp, deck cells), the winds, the footprint field (seed, bake, set {g < g_f} positions). The knob's own: the heap /
        // profile N (profile, span, tiles A and B with the eroding detail, threshold rows, keyed cover table, g(C), union lengths).
        internal bool HeapProfileForm;
        // the footprint lod of the FS5 heap lod: lod_F = lod_H + FootHeapLodOffset, round(log2(TexelHM / footprint texel)) (an integer, so
        // the heap's moment arrays are the footprint field's levels shifted; FS5's 12 m heap texel against the footprint's 4.7 m: 1)
        internal int FootHeapLodOffset;
        // KNOB fs7form (set through Build's configure hook): the FS7 dome N (the half ellipsoid over the flat region base cut by the base
        // plane, additive two-signed billows at three scales, the share saturate(D + 1/2)^p over one band; TopFill 1 / (1 + BillowBoundUnit
        // BillowAmp) and its billow period) on the same footprint field, billow volume and map, for comparison with the product dome.
        // Twin of the knob's CloudFieldDomeFs7Form.cginc; GPU: kernels MarchFs7Form, LightFillFs7Form (FS_DOME_FS7FORM).
        internal bool Fs7DomeForm;
        // S0 P17 THE VERTICAL MAP (Terrain.FieldVerticalMap: the per-type base offset read per sample and the terrain transform on P11's
        // raster; null = the flat field of FS1-FS20, bit for bit). Read by SampleDome only (the product dome N; the knobs fs5form / fs7form and
        // the FS5 heap profile keep the flat frame). GPU twin: CloudFieldDome.cginc FieldSampleDome (since GPF-1 on the terrain chain and the
        // weather chain's base offsets).
        internal Terrain.FieldVerticalMap Vertical;

        // GPF-1 item 3 (e) THE WEATHER SOURCE (Chain.FieldChainRead; GPU twin CloudDensityField.cginc FieldWeather / FieldChainBound): the
        // covers, the types' base offsets (replacing the vertical map's delta channels) and the cell bounds come from the chain at the sample's
        // level; null = the chart map's covers (Map; the CPU-only tests and the knobs). Read by SampleDome; the vertical map's light-volume
        // frame follows it (FieldVerticalMap.Weather, set with it by SetWeather).
        internal Chain.FieldChainRead Weather { get; private set; }

        internal void SetWeather(Chain.FieldChainRead weather)
        {
            Weather = weather;
            if (Vertical != null) Vertical.Weather = weather;
            if (weather != null)
            {
                weather.WeightBits = Map.WeightBits;
                weather.WeightRound = Map.WeightRound;
            }
        }

        // the FS5 N's sample domain scale (4 x this square for its quantile rows and tables) and the tiles' texels from the build sizes
        internal float PeriodHM { get { return heapSize * TexelHM; } }

        internal void SetFilterEmulation(int bits, bool round)
        {
            Map.WeightBits = bits;
            Map.WeightRound = round;
            if (Weather != null)
            {
                Weather.WeightBits = bits;
                Weather.WeightRound = round;
            }
            if (Vertical != null)
            {
                Vertical.WeightBits = bits;
                Vertical.WeightRound = round;
            }
            foreach (WaveletNoiseTile tile in new[] { A, B })
            {
                if (tile == null) continue;
                tile.WeightBits = bits;
                tile.WeightRound = round;
            }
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
        // GF-V8b: the body width of the last Sample (m; the genera's 2 r_C with L_par's cover weights; GPU twin g_fsLh): the cap of the march's
        // horizontal overlap length (FieldRayMarch.HorizontalOverlapM). NoBodyWidthM (no cap) for a clear sample and the knob forms.
        internal float LastBodyWidthM = NoBodyWidthM;
        internal const float NoBodyWidthM = 1e30f;
        // MEASUREMENT (the scene's parity gate): Sample uses this warped position instead of its own (the map warp's GPU filter differs by up
        // to one UNorm8 step, 2.35 m)
        internal bool UseForcedQ;
        internal float ForcedQx, ForcedQy;

        private readonly float[] map4 = new float[4], warp4 = new float[4], sa = new float[4], sb = new float[4], fh = new float[4];
        // P17: the vertical map's read at the sample and its cell ranges
        private readonly float[] vert4 = new float[4], vLo4 = new float[4], vHi4 = new float[4], vDh2 = new float[2], tLo2 = new float[2], tHi2 = new float[2];
        // GPF-1: the chain read's scratch (Weather)
        private readonly float[] wx4 = new float[4], bHi2 = new float[2], bLo2 = new float[2], bDLo2 = new float[2], bDHi2 = new float[2];

        private readonly int heapSize, tileSize;

        private DensityFieldSlice(int heapSize, int tileSize, FieldType[] types, FieldWeatherMap map, float groundM, float verticalMaxM)
        {
            this.heapSize = heapSize;
            this.tileSize = tileSize;
            Types = types;
            Map = map;
            GroundM = groundM;
            VerticalFilterMaxM = verticalMaxM;
        }

        internal float TexelAM { get { return PeriodAM / tileSize; } }

        internal float TexelBM { get { return PeriodBM / tileSize; } }

        // ---------------------------------------------------------------- build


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
                // the FS5 N's form (own values, look delegated): rounded underside (0.3 at the base, full at 0.15), linear decline to the
                // top, z jitter 0.08 of the depth; tile A's billow (48 m cells) and Perlin carry about 40 % of N's variance at the top; tile A
                // erodes within -0.5 .. +0.5 sigma of the heap part (no detail-only fragments in the gaps); tile A 1.1 x flatter; the element
                // span: weak heaps top out up to half the layer lower (humilis beside mediocris) and start up to 0.08 of the layer higher
                // (Cu bases stay near one level); strength from the heap at lod 5 (384 m box, below the heaps' ~700 m spectral peak)
                KneeWidth = 0.12f, Plateau = 0.15f, BaseP0 = 0.3f, Rise = 0.15f, TopExponent = 1f, ZJitter = 0.08f,
                ErodeLo = -0.5f, ErodeHi = 0.5f, AZScale = 1.1f, SpanTopDrop = 0.5f, SpanBaseRise = 0.08f, SpanLod = 5f,
                AmpBottom = new[] { 1.0f, 0f, 0.60f, 0.35f, 0.04f, 0f, 0.12f, 0.09f },
                AmpTop = new[] { 1.0f, 0f, 0.75f, 0.40f, 0.13f, 0.07f, 0.04f, 0f },
                WidthM = (float)sheet.SingleCellWidthM(CumulusPopulation.TypicalDiameterRefM),
                DepthM = (float)sheet.SingleCellHeightM(CumulusPopulation.TypicalDepthRefM),
            };
            var sc = new FieldType
            {
                Name = "Sc", Index = 1, BaseM = stub.Sc.BaseM, TopM = stub.Sc.TopM,
                // FS9 (0c) (coordinator 12-07): the in-cloud extinction x ScOpticalDepthGain so that the deck's column optical depth is ~10
                // (Wood 2012, MWR 140: climatological marine Sc LWP 40-150 g m-2 -> tau ~6-22.5 with r_e 10 um; FS9-SOURCES 3; rule E-a keeps
                // optical depth on Kerbin)
                KappaPerM = ScOpticalDepthGain * (float)sheet.ExtinctionPerM(CloudMaterial.StratocumulusRefPerM, ExtinctionMedium.CloudMaterial),
                // the FS5 N's form (own values): a rounded layer base (0.3 at the base, full at 0.25): the domes reach further down where
                // they are strong, so cells are thicker in their centres; z jitter 0.06; detail erodes within -1 .. 0 sigma; tile A 1.1 x
                // flatter; the span: thin parts top out up to 0.25 of the layer lower and start up to 0.25 higher, thick cells keep the whole
                // layer; strength from the dome channel at lod 4 (192 m box, the larger dome cells)
                KneeWidth = 0.25f, Plateau = 0.5f, BaseP0 = 0.3f, Rise = 0.25f, TopExponent = 2f, ZJitter = 0.06f,
                ErodeLo = -1f, ErodeHi = 0f, AZScale = 1.1f, SpanTopDrop = 0.25f, SpanBaseRise = 0.25f, SpanLod = 4f,
                AmpBottom = new[] { 0f, 1.0f, 0.40f, 0.30f, 0.03f, 0f, 0.12f, 0.08f },
                AmpTop = new[] { 0f, 1.0f, 0.45f, 0.30f, 0.12f, 0.08f, 0.03f, 0f },
                WidthM = (float)sheet.OrganisedLengthM(1500.0),
                DepthM = stub.Sc.TopM - stub.Sc.BaseM,
            };
            SetWind(cu, (float)sheet.SystemSpeedMs(7.0), 70f);
            SetWind(sc, (float)sheet.SystemSpeedMs(5.0), 330f);
            SetDome(cu, sheet, 0.15f, 0.35f, 0.03f, 0.5f, 1f, 0f, 0f);
            // FS17 (2) THE CU LID: the field's Cu layer top at base + CuLayerDepthRefM reference metres (the stub's layer, the population's
            // tallest site 568 m, capped 68 % of the cover, FS16b); set after SetDome, so the base lump keeps the stub layer's share, and the
            // billow period keeps the stub layer's (BillowLayerM: the lobe size of the size classes, not of the lid)
            cu.BillowLayerM = cu.TopM - cu.BaseM;
            cu.TopM = cu.BaseM + (float.IsNaN(CuLidOverrideM) ? (float)sheet.BodyHeightM(CuLayerDepthRefM) : CuLidOverrideM);
            // Sc: 11-19's stratocumulus class (top gain 0.15, features 1 / 0.8 larger), a thicker minimum (a layer, not a field of humilis),
            // flatter lobes (0.35)
            SetDome(sc, sheet, 0.3f, 0.15f, 0.05f, 0.35f, 0.8f, 0.37f, 0.61f);
            return new[] { cu, sc };
        }

        // FS9 (0c) the Sc deck's extinction gain: 10 / 3.25, 3.25 the deck's region-mean vertical column optical depth at the 1 m footprint
        // measured after FS9 (1) / (2) with the FS8 extinction (FieldLightTests.TheColumnMassIsEqualAcrossHorizontalFootprints, sc_deck,
        // 2026-12-07; FS8 2.75). The 1 m column is the level-0 (geometric) image, so its optical depth is linear in the extinction.
        internal const float ScOpticalDepthGain = 10f / 3.25f;

        // FS17 (2): the Cu layer depth (reference m): top 466 + 875 = 1341 m, inside the sourced fair-weather Cu tops 650-1500 m over a 466 m
        // base (FS14-SOURCES 3: De Vera 2024, Zhao and Di Girolamo 2007, Genkova 2007); 250 m body at s_v 3.5 (FS16b lid study: 250 m the
        // mediocris look, 162 m tables, 350 m beyond the deep mode's top)
        internal const double CuLayerDepthRefM = 875.0;
        // MEASUREMENT (FS17 side views at other lids): the Cu lid in body m (NaN = CuLayerDepthRefM; no GPU twin, the host reads the types)
        internal static float CuLidOverrideM = float.NaN;

        // The reference band 10 m and the curl distortion 0.1 billow period on the body by the sheet's width factor.
        internal const float BandRefM = 10f, CurlShareOfPeriod = 0.1f;
        // The billow displacement's half range over the lobe size of each octave (period / 2 per octave) at semiH_mid: 0.375, the middle of
        // the 11-19 body's 0.25-0.5 (LOOK-1121-STUDY 2.3).
        internal const float LobeRatio = 0.375f;
        // The rim width rC as a share of the footprint set's mean chord: the dome's horizontal semi-axis is half the set's mean width.
        internal const float RimChordShare = 0.5f;

        private static void SetDome(FieldType t, ScaleSheet sheet, float topLo, float topGain, float baseLumpShare, float billowAmp, float footScale,
            float offX, float offY)
        {
            float wf = (float)sheet.SingleCellWidthM(1.0);
            t.TopLo = topLo;
            t.TopGain = topGain;
            t.BaseLumpM = baseLumpShare * (t.TopM - t.BaseM);
            t.BillowAmp = billowAmp;
            // FS8 (2), the fs5form terms with the fs5form's constants (FieldType Rise, KneeWidth): the lower semi-axis share (the rounded
            // underside) and the rim ramp's share of the axis
            t.LowerShare = t.Rise;
            t.RimKnee = t.KneeWidth;
            t.BandM = BandRefM * wf;
            t.FootScale = footScale;
            float period = (float)(FootprintField.PeriodRefM * wf);
            t.FootOffsetX = offX * period;
            t.FootOffsetY = offY * period;
            // the widest set of the band-limited field: half its longest wavelength (body metres in the type's frame)
            t.RimMaxM = (float)(0.5 * FootprintField.LambdaMaxRefM * wf) / footScale;
        }

        // The billow period of type t from its dome at cover 1/2 (semiH_mid = TopMid TopFill (TopM - BaseM)): BillowAmp semiH_mid / LobeRatio,
        // and the curl distortion CurlShareOfPeriod of it.
        private static void SetBillowPeriod(FieldType t)
        {
            t.BillowPeriodM = t.BillowAmp * t.TopMid * t.TopFill * (t.BillowLayerM > 0f ? t.BillowLayerM : t.TopM - t.BaseM) / LobeRatio;
            t.CurlM = CurlShareOfPeriod * t.BillowPeriodM;
        }

        private static void SetWind(FieldType t, float speed, float towardDeg)
        {
            double a = towardDeg * Math.PI / 180.0;
            t.WindEastMs = (float)(speed * Math.Sin(a));
            t.WindNorthMs = (float)(speed * Math.Cos(a));
        }

        // MEASUREMENT (FS13 review 2): false bakes the FS13 phase-A band (the reference band x the width factor) for the before pictures.
        internal static bool BandFromDepth = true;

        // FS14 (S0-PLAN FS14; FS14-STUDY candidate (3), the coordinator's decision 12-07; GPU twin CloudFieldDome.cginc FieldSizeShare,
        // FieldDomeShare): THE WIDE BAND + THE SIZE DOME. One normal-scored |k|^-8/3 field over SizeBandMinRefM wf .. x 2^SizeOctaves (57-1829 m
        // at W-v 3.5; the study's n(D) slope 2.25-2.42 above 100 m against the sourced 2.2-2.9, FS14-SOURCES 1) on a 2048^2 tile of
        // SizePeriodScale x the reference period (14.6 km, texel 7.14 m); the SIZE CHANNELS (FootprintField.BakeSize) hold the field's box
        // means at 2, 4, 8 short wavelengths, packed as ONE normalised sum into channel A (phase C (1), FootprintField.BakeSizeChannel). Per
        // sample:
        //   S = Phi((g_0 - A) / SizeSoftness), g_0 = ModScale Phi^-1(f_T)  the set's size in scale space (0 small .. 1 large). FS17 (1): A is ONE value per connected
        //     set of the bake (FootprintField.BakeSizeComponents, from the set's equivalent diameter) and S is taken at the map cover's
        //     threshold g_0 (no modulation m) instead of g_f, so S is constant over the set (no rise toward the core; the FS14 box channel was a smoothed edge distance,
        //     review R2);
        //   ErosionUnit(S) = g_e ScaleSumAt(S) max(B(0), W(0)) (the lobe gains and the turret weight TurretScale saturate((S - TurretS0) /
        //     (1 - TurretS0))), TopFill(S) = 1 / (1 + 2 BillowAmp ErosionUnit(S)) (the hull's top stays at the TopShare height for every S);
        //   semiH = max(min(TopShare TopFill(S) (TopM - base), SizeAspectK lambda_min 2^(SizeOctaves S)), DomeMinM): small sets height ~ width
        //     (humilis / mediocris aspect ~1), large sets capped by the layer (inversion-capped);
        //   rC = clamp(RimCapK semiU, BandM, RimMaxM): the shoulder's width from the body's own height (the chord law dropped);
        //   TURRETS: one more erosion octave at TurretPeriodScale x the billow period, weight TurretScale saturate((S - TurretS0) / (1 -
        //     TurretS0)) (large sets: lobes and valleys under the layer top instead of a table); it replaces octave 0 over S 0.6 .. 0.8.
        // SizeLaw Fs13Band: the FS13 product (band 114-422 m, chord rim, no size channels) for the before pictures (CPU only).
        internal enum SizeLawKind
        {
            SizeDome = 0,
            Fs13Band = 1,
        }

        internal static SizeLawKind SizeLaw = SizeLawKind.SizeDome;
        internal const int SizeOctaves = 5;
        internal const double SizeBandMinRefM = 200.0, SizePeriodScale = 0.5;
        internal const float SizeSoftness = 0.35f, TurretScale = 1.5f, TurretPeriodScale = 3f, TurretRotDeg = 47.3f, TurretOffset = 0.19f;
        // the small sets' height per size (semiH = SizeAspectK lambda_min 2^(SizeOctaves S)): 0.75 (FS14-REPORT: 0.5 / 0.75 / 1.0 gave the
        // same study-line H/W, which counts section fragments; chosen by the side views: no lenses)
        internal const float SizeAspectK = 0.75f;
        internal bool SizeDomeOn { get { return SizeLaw == SizeLawKind.SizeDome && Foot != null && Foot.SizeInA && !Fs7DomeForm; } }
        // the last Dome's S, ErosionUnit(S) and octave gains (phase C (2))
        internal float LastSizeS, LastErosionUnit, LastGain0 = 1f, LastGain1 = 1f;
        // FS14 phase C (2): the Cu region cap's TopMid with the size dome (FS13 0.7), the small sets' lobe gains (octave 0 x (1 - LobeCut sm),
        // octave 1 x (1 + LobeGain sm), sm = 1 - saturate(S / LobeS)): several low sub-domes on a small set instead of one smooth dome
        internal const float SizeTopMid = 1.0f, LobeS = 0.4f, LobeCut = 0.5f, LobeGain = 2.0f;
        // FS14 phase C (3) THE SMALL-SCALE COVER GATE: g_f + SmallGateK (1 - S) m (m the modulation, N(0, 1)): the meso modulation acts
        // more strongly on the small sets (clear zones clear out, dense zones merge); mean-preserving over m; S from the ungated g_f
        // 0.7 (1.0 measured: one-size 1-2 km blobs from orbit, the one-octave modulation band's excursions; with the two-octave band of
        // FootprintField's size bake and 0.7 the clusters spread over sizes)
        internal const float SmallGateK = 0.7f;
        // 1 / sqrt(2 pi) (phase E (1); GPU FS_GATE_MEAN_COMP)
        internal const float GateMeanComp = 0.39894228f;
        // MEASUREMENT (phase C): a factor on the gate (1 = the product; the GPU has no twin of it)
        internal static float SmallGateScale = 1f;
        // MEASUREMENT (phase D): the Cu TopMid with the size dome (NaN = SizeTopMid) and the footprint bake's seed (0 = FootprintField.Seed)
        internal static float TopMidOverride = float.NaN;
        internal static bool ModZero;
        internal static uint FootSeedOverride;

        internal static void LobeGains(float s, out float g0, out float g1)
        {
            float sm = 1f - FieldType.Clamp01(s / LobeS);
            // phase C (1) THE TURRET REPLACES OCTAVE 0 on the largest sets: octave 0 x (1 - saturate((S - TurretS0) / TurretSwapW)), 0 from
            // S = TurretS0 + TurretSwapW on (its read skipped there; the curl then from the turret read): one billow read less on the large
            // sets and the deck, where the turret octave carries their lobes
            g0 = (1f - LobeCut * sm) * (1f - FieldType.Clamp01((s - TurretS0) / TurretSwapW));
            g1 = 1f + LobeGain * sm;
        }

        internal const float TurretSwapW = 0.2f;

        internal static DensityFieldSlice Build(StubI1 stub, int tileSize = TileSize, int mapSize = FieldWeatherMap.DefaultSize,
            int heapSize = HeapSize, bool calibrateCover = true, Action<DensityFieldSlice> configure = null, bool calibrateUnion = true,
            int footSize = FootprintField.DefaultSize, int billowSize = BillowVolume.DefaultSize, double footPeriodScale = 1.0)
        {
            FieldType[] types = S0Types(stub);
            // the stub map with the stratocumulus layer's closed cells (FieldWeatherMap.DeckCells)
            FieldWeatherMap map = FieldWeatherMap.Build(mapSize, FieldWeatherMap.DefaultTexelM, true, true);
            float shell = Math.Max(types[0].TopM, types[1].TopM) - Math.Min(types[0].BaseM, types[1].BaseM);
            var f = new DensityFieldSlice(heapSize, tileSize, types, map, stub.HEffM, shell / ProceduralQuery.ShellVerticalCells);
            // the footprint field and the billow volume of the dome N (the knob fs5form reads the same footprint field as its heap)
            double wf = stub.Sheet.SingleCellWidthM(1.0);
            f.Billow = BillowVolume.Bake(billowSize);
            // FS13 review 2: the cloud band's long end from the Cu dome's depth (FootprintField.DepthWidthRatio x 2 semiH_mid; semiH_mid =
            // TopMid x the product hull's TopFill x the Cu layer depth, the H-geo heights of the sheet), the same rule for every sheet
            FieldType cu0 = types[0];
            double semiHMid = cu0.TopMid * (1.0 / (1.0 + 2.0 * cu0.BillowAmp * f.ErosionUnit)) * (cu0.TopM - cu0.BaseM);
            double sizeMin = SizeBandMinRefM * wf, sizeMax = sizeMin * Math.Pow(2.0, SizeOctaves);
            if (SizeLaw == SizeLawKind.SizeDome)
                // FS14: the wide band on the half-period tile (the same 8 texels per short wavelength as FS13's product), with its size channels
                f.Foot = FootprintField.Bake(wf, footSize, FootSeedOverride != 0 ? FootSeedOverride : FootprintField.Seed, stub.Sheet.OrganisedLengthM(1.0),
                    footPeriodScale * SizePeriodScale,
                    sizeMax, sizeMin, true);
            else
                f.Foot = FootprintField.Bake(wf, footSize, FootprintField.Seed, stub.Sheet.OrganisedLengthM(1.0), footPeriodScale,
                    BandFromDepth ? FootprintField.DepthWidthRatio * 2.0 * semiHMid : double.NaN);
            // FS14 phase C (2) THE TOPS: the size dome's region cap TopMid SizeTopMid for the Cu (the sourced cloud-top mode ~0.5 of the layer,
            // FS14-REPORT phase C; the small sets stay lower by S)
            if (SizeLaw == SizeLawKind.SizeDome) types[0].TopMid = float.IsNaN(TopMidOverride) ? SizeTopMid : TopMidOverride;
            // the widest set of the band: half its longest wavelength (SetDome's rule on the baked band)
            foreach (FieldType t in types)
                t.RimMaxM = (float)(0.5 * f.Foot.LambdaMaxM) / t.FootScale;
            // the knobs and measurement switches (fs5form, fs7form, the far lod rule) before the tables are built
            configure?.Invoke(f);
            // the dome's height share and the billow scale: TopFill keeps the highest point of the body in the layer: the product's hull top
            // base + semiH + 2 M_U (the bare dome lifted by M_U and inflated by M_U, Dome), M_U = BillowAmp ErosionUnit semiH; the knob
            // fs7form's highest additive billow BillowAmp BillowBoundUnit semiH
            foreach (FieldType t in types)
            {
                t.TopFill = f.Fs7DomeForm ? 1f / (1f + BillowBoundUnit * t.BillowAmp) : 1f / (1f + 2f * t.BillowAmp * f.ErosionUnit);
                SetBillowPeriod(t);
            }
            // the rim width's chord scale from the baked field (body metres per unit f exp(g_f^2 / 2))
            foreach (FieldType t in types)
                t.SetChordM = f.Foot.ChordFactorM / t.FootScale;
            // the excursion threshold per map cover so that the projected cover of the body is the map's (the product dome N and the knob
            // fs7form's FS7 dome N, each on its own form)
            if (!f.HeapProfileForm && calibrateCover)
                f.CalibrateThresholds(stub);
            if (!f.HeapProfileForm)
                return f;
            // THE FS5 N (knob fs5form only): the heap channels from the product's footprint field (HeapCentred), tiles A and B, the eroding
            // detail's gains, the threshold rows, the clear-distance bounds, the keyed cover tables, g(C) and the union lengths
            f.FootHeapLodOffset = Math.Max(0, (int)Math.Round(Math.Log(TexelHM / f.Foot.TexelM) / Math.Log(2.0)));
            f.A = BuildTileA(tileSize, TileSeed);
            f.B = BuildTileB(tileSize, TileSeed + 100u);
            f.SetErosionGains();
            foreach (FieldType t in types)
            {
                t.Thresholds = new float[3][];
                t.HeapSigma = (float)Math.Sqrt(Math.Max(t.AmpTop[0] * t.AmpTop[0] * f.HeapVarianceAt(0, 0f) + t.AmpTop[1] * t.AmpTop[1] * f.HeapVarianceAt(1, 0f), 1e-12f));
                // the spread of the element-strength read (top amplitudes, heap at SpanLod)
                t.SpanSigma = (float)Math.Sqrt(Math.Max(t.AmpTop[0] * t.AmpTop[0] * f.HeapVarianceAt(0, t.SpanLod)
                    + t.AmpTop[1] * t.AmpTop[1] * f.HeapVarianceAt(1, t.SpanLod), 1e-12f));
                t.Thresholds[0] = f.QuantileRow(t.AmpBottom, 0x51u + (uint)t.Index, t);
                t.Thresholds[1] = f.QuantileRow(t.AmpTop, 0x61u + (uint)t.Index, t);
                t.Thresholds[2] = new float[FieldType.QuantileSteps + 1];
                for (int i = 0; i <= FieldType.QuantileSteps; i++)
                    t.Thresholds[2][i] = Math.Min(t.Thresholds[0][i], t.Thresholds[1][i]);
                f.Bounds(t, f.Map);
                t.Cover = CoverTable.Build(f, t, 0x6b6e6531u + 977u * (uint)t.Index);
            }
            if (calibrateCover)
                foreach (FieldType t in types)
                    f.CalibrateCover(t);
            // the vertical union per footprint slice and map cover level against the geometric cover (after g(C), which it reads through
            // MapCover), with the closed-form re-query rule (Rule defaults)
            if (calibrateUnion)
            {
                FieldColumnUnion.Rule rule = MarchRule(stub, shell);
                foreach (FieldType t in types)
                    FieldColumnUnion.Calibrate(f, t, FieldColumnUnion.Covers, rule, UnionCalibrationColumns, s => f.UnionLog.Add(s));
            }
            return f;
        }

        // The threshold calibration of every type (Build's step after the bakes; S0 P07 FieldTables runs it on a cache miss): the march rule
        // of the stub and the types' shell, CalibrateThreshold per type, one log line. The shell is Build's (the types' [BaseM, TopM]).
        internal void CalibrateThresholds(StubI1 stub)
        {
            float shell = Math.Max(Types[0].TopM, Types[1].TopM) - Math.Min(Types[0].BaseM, Types[1].BaseM);
            var watchCal = Stopwatch.StartNew();
            FieldColumnUnion.Rule marchRule = MarchRule(stub, shell);
            foreach (FieldType t in Types)
                CalibrateThreshold(t, marchRule);
            UnionLog.Add("threshold calibration " + watchCal.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s; "
                         + string.Join("; ", Array.ConvertAll(Types, t => t.Name + " " + string.Join(" ", Array.ConvertAll(t.ThresholdCover,
                             v => v.ToString("0.0000", CultureInfo.InvariantCulture))))));
        }

        // The march's settings for its CPU twin (FieldColumnUnion.Rule defaults = the field scene's MarchSettings): the global overlap length
        // of the sheet and h_cell = shell / 4 (MarchSettings.VerticalCells; the scene's region spans the types' [BaseM, TopM]).
        internal static FieldColumnUnion.Rule MarchRule(StubI1 stub, float shellM)
        {
            return new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(stub.Sheet),
                HCellM = shellM / 4f,
            };
        }

        // ---------------------------------------------------------------- projected-cover calibration (FS2 rank 4)

        // Columns and heights of the projected-cover estimate (own values): a column is covered when c > 0.5 at any of the heights (fine footprint).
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
            float c, s;
            RotCosSin(deg, out c, out s);
            rx = c * x - s * y;
            ry = s * x + c * y;
        }

        // The cos / sin floats of a rotation by deg (angle in double). FS19 review (3): the ONE source of the footprint frame's cos / sin for
        // the twin (Rotate), the reduction (FieldAdvectPhase.Reduce) and the GPU upload (_FsFootLevelRot.zw, FieldScene), so the footprint
        // pattern moves exactly with the reduced displacement (no rotation drift against the wind).
        internal static void RotCosSin(float deg, out float c, out float s)
        {
            double a = deg * Math.PI / 180.0;
            c = (float)Math.Cos(a);
            s = (float)Math.Sin(a);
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
        // FS8 (2): the heap texture is no longer baked (the knob fs5form reads the footprint field, FootprintField.Read on its own grid); the
        // tiling helpers below serve the footprint field, HeapGridM the weights' gradient bound (HeapWeightGradient, scaled per grid).
        internal const float HeapGridM = 16000f;
        internal const float SimplexF2 = 0.36602540378f, SimplexG2 = 0.21132486540f;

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

        private readonly float[] hc = new float[2];

        // The FS5 N's centred heap channels (out2[0] Cu, out2[1] Sc) at the heap-frame position (hx, hy) metres (GPU twin CloudFieldFs5.cginc
        // FieldHeapFoot), FS8 (2) SAME FIELD: channel c = -g_w of type c's footprint read (FootAtLod; the product's rotation, FootScale, offset
        // and stochastic tiling) at the warped position q = R(-RotH) (hx, hy) and the footprint lod lodH + FootHeapLodOffset; g_w = the
        // normalised read x sqrt(V(lod)), the box mean (mean 0, variance V: HeapVarianceAt). The sign: the heap is high where the footprint
        // set {g < g_f} is (cloud where N > t).
        internal void HeapCentred(float hx, float hy, float lodH, float[] out2)
        {
            float qx, qy;
            Rotate(hx, hy, -RotHDeg, out qx, out qy);
            float lod = lodH + FootHeapLodOffset;
            float sv = (float)Math.Sqrt(Math.Max(Foot.VarianceAt(lod), FootprintField.VarianceMin));
            for (int c = 0; c < 2; c++)
            {
                FootAtLod(Types[c], qx, qy, lod, fh);
                out2[c] = -fh[0] * sv;
            }
        }

        // The heap channels' read variance at a lod: the footprint field's sampled moments at lod + FootHeapLodOffset (the variance-preserving
        // blend keeps them; BoxSigma, HeapSigma, the GPU's _FqVarC / _FqCovC xy).
        internal float HeapVarianceAt(int c, float lod)
        {
            return Foot.VarianceAt(lod + FootHeapLodOffset);
        }

        // The heap's levels (the footprint field's from FootHeapLodOffset on) and its per-level moments for the GPU's packed arrays: the
        // footprint field's variance and covariance shifted by the offset (both channels), mean offsets 0 (the box chain of a centred field).
        internal int HeapLevels { get { return Foot.Levels - FootHeapLodOffset; } }

        internal float[][] HeapMipVariance { get { return ShiftedFoot(Foot.GVariance); } }

        internal float[][] HeapMipCovariance { get { return ShiftedFoot(Foot.GCovariance); } }

        internal float[][] HeapMeanOffset { get { return new[] { new float[HeapLevels], new float[HeapLevels] }; } }

        private float[][] ShiftedFoot(float[] v)
        {
            var o = new float[HeapLevels];
            Array.Copy(v, FootHeapLodOffset, o, 0, HeapLevels);
            return new[] { o, (float[])o.Clone() };
        }

        // The footprint channels of type t at the warped position (qx, qy) at the footprint lod `lod` (FootAt at a given lod).
        internal void FootAtLod(FieldType t, float qx, float qy, float lod, float[] out4)
        {
            float fx, fy;
            Rotate(qx, qy, RotFDeg, out fx, out fy);
            // FS14 phase C: channel A holds the size channel when the size dome is on (Dome reads it); FS19 (1) the type's advection phases
            Foot.Read(fx * t.FootScale + t.FootOffsetX, fy * t.FootScale + t.FootOffsetY, lod, out4, t.Phase);
            // FS19 (2) MEASUREMENT ONLY (EvolveW 0 in the product)
            if (EvolveW > 0f) FootEvolve(t, fx * t.FootScale + t.FootOffsetX, fy * t.FootScale + t.FootOffsetY, lod, out4);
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

        // ERODING DETAIL of the FS5 N (the detail erodes the heap shape, it does not create cloud): each detail channel's centred value v
        // (tile A channels 2, 3; tile B channels 4..7 = B 0..3) enters N as -g_o max(0, -v) <= 0: only its low excursions (the gaps
        // between billows, the hollows) cut into the heap part. g_o restores the channel's lod-0 variance (the one-sided part of a zero-mean
        // value keeps about a third of it; own choice). The heap part (with gate, profile, span and cover) is then an UPPER bound of N at
        // every footprint.
        internal readonly float[] DetailGain = { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f };

        internal float Detail(int o, float v)
        {
            return -DetailGain[o] * Math.Max(0f, -v);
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

        // The FS5 N's layer coordinate z_rel of type t at the warped position (qx, qy) remapped to the element's span (FieldType.SpanZ);
        // the strength reads the heap channels with the TOP amplitudes at max(SpanLod, lodH) (one isotropic read, also where the heap read
        // has two taps). Twin of the shader's FieldZp. z_rel itself when the span is off.

        // The FS5 cover table's third key (CoverTable.AccumulateLearned): the table learns the fine cover per (x, t, key) with key = the layer
        // height z_rel (Height) or the span strength u at the footprint's read (Strength); CoverKeyBins key bins, read linearly between two.
        internal CoverKey CoverKeyMode = CoverKey.Height;
        internal int CoverKeyBins = CoverTable.KeyBinsDefault;
        // The cover table's samples (positions) per type (CoverTable.Build).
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
            float lodS = Math.Min(HeapTopLod, Math.Max(t.SpanLod, lodH));
            HeapCentred(hx, hy, lodS, hsp);
            float hs = t.AmpTop[0] * hsp[0] + t.AmpTop[1] * hsp[1];
            LastSpanU = t.SpanStrength(hs);
            // SPAN ENVELOPE: where the read is coarser than SpanLod the strength varies inside the footprint and strong sub-footprint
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

        // The span envelope's width in sub-footprint spreads (GPU twin _FsCoverKey.z; own value: the gate covers were the same at 1.5, 2
        // and 3, the table learns the share inside the envelope; 2 keeps the envelope near the strong sub-footprint elements).
        internal const float SpanEnvelopeK = 2f;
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
            // the blended heap part -sum_k (w_k / s) g_k (FS8 (2): type c's footprint read, HeapCentred): |grad| <= (sum_k w_k / s) L_g +
            // sum_k |grad (w_k / s)| max |g_k|, with sum_k w_k / s <= sqrt 3 (three weights), L_g the footprint level's largest bilinear slope
            // (FootGradientMax at FootHeapLodOffset, the finest level the heap reads; a box mean's slope per metre is at most its finer
            // level's), the weights' gradient bound HeapWeightGradient scaled to the footprint grid (the weights are functions of x / grid),
            // max |g_k| <= GRange; per metre of q times FootScale (the field frame is q x FootScale)
            float wg = HeapWeightGradient() * HeapGridM / Foot.GridM, gMax = FootGradientMax(FootHeapLodOffset);
            for (int c = 0; c < 2; c++)
            {
                float amp = Math.Max(Math.Abs(t.AmpBottom[c]), Math.Abs(t.AmpTop[c]));
                l += amp * Types[c].FootScale * ((float)Math.Sqrt(3.0) * gMax + 3f * wg * FootprintField.GRange);
            }
            // FS4 (7): tile A's z frequency scales its gradient by at most AZScale; the detail gate g(H) adds |A| max |g'| |grad H| (product rule)
            float lHeap = l;
            for (int c = 2; c < 4; c++)
            {
                // the eroding form -g max(0, -v) has |grad| <= g |grad v| and |value| <= g |v|
                float ampA = Math.Max(Math.Abs(t.AmpBottom[c]), Math.Abs(t.AmpTop[c])) * DetailGain[c];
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
            // the bound on the tile-B part from above: the eroding form is <= 0 (dB is the bound of the two-signed form, logged only)
            t.DetailBound = 0f;
            UnionLog.Add(t.Name + " two-signed tile-B bound " + dB.ToString("0.000", CultureInfo.InvariantCulture) + " (the eroding form's is 0)");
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

        // The largest bilinear slope of the footprint field's decoded g at a level (per field metre): the largest neighbour difference per
        // axis over the level's texel, combined over both axes.
        private float FootGradientMax(int level)
        {
            int n = Foot.LevelSize(level);
            ushort[] m = Foot.Mips[level];
            float mx = 0f, my = 0f;
            Func<int, float> g = i => FootprintField.DecodeSigned(FootprintField.Decode(m[i * FootprintField.Channels]));
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float v = g(y * n + x);
                    mx = Math.Max(mx, Math.Abs(g(y * n + (x + 1) % n) - v));
                    my = Math.Max(my, Math.Abs(g(((y + 1) % n) * n + x) - v));
                }
            return (float)Math.Sqrt(mx * mx + my * my) / (Foot.PeriodM / n);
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

        // THE FS5 N's FOOTPRINT-LOD RULE: every noise channel is read at lod(w) + FarLodBias(w): the heap, tile A (FarTileABias) and the
        // profile's z jitter at max(JitterLod, tile A's lod) (FarJitterFootprint); FarBiasMax caps the bias. The cover tables are built with
        // the same rule per slice (CoverTable.Build).
        internal bool FarTileABias = true, FarJitterFootprint = true;
        // FarLodK: lod = log2(k w / texel); the bias gains the Nyquist factor log2 k (FarLodBias).
        internal float FarBiasMax = 3f, FarLodK = 1.5f;

        // The FS5 union calibration's columns per slice (per-column alpha - reference spreads ~0.3; two sets of 600 columns differed by up
        // to 0.026) and the build log (calibration lines).
        internal const int UnionCalibrationColumns = 1500;
        internal readonly List<string> UnionLog = new List<string>();

        // The far lod bias of footprint w: max(0, log2(w / HeapBiasStartM)) plus the NYQUIST FACTOR, continuous from the texel scale:
        // nyq = max(0, log2(k w / texel)) - max(0, log2(w / texel)), texel = TexelHM (12 m; tile A's texel is the same 1536 m / 128): the
        // bias that turns the clamped lod max(0, log2(w / texel)) into the Nyquist-filtered max(0, log2(k w / texel)); 0 for w <= texel / k
        // (the read is magnified there), log2 k from w = texel on; capped at FarBiasMax.
        internal float FarLodBias(float w)
        {
            float ww = Math.Max(w, 1e-6f);
            float o = (float)(Math.Log(ww / HeapBiasStartM) / Math.Log(2.0));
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
            return Math.Max(0f, Math.Min(Math.Min(HeapLevels - 1, HeapTopLod), (float)(Math.Log(Math.Max(wH, 1e-6f) / TexelHM) / Math.Log(2.0))));
        }

        // The footprint from which the far lod bias grows (FarLodBias): 1-3 px heaps at orbit become sub-pixel cover instead of resolved
        // grains.
        internal const float HeapBiasStartM = 30f;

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
            return HeapProfileForm ? SampleHeapProfile(px, py, pz, wF, delta, vx, vy, vz, timeS, out clearM) : SampleDome(px, py, pz, wF, delta, vx, vy, vz, timeS, out clearM);
        }

        // ---------------------------------------------------------------- THE PRODUCT N (twin of the shader's FieldSampleN6)
        //
        // Per type with cover f > 0 in the map cell, at the advected, warped position q, height z, footprint w = max(w_F, delta / 4), unit
        // ray v (h_z = |v_xy|):
        //   bands bh = max(BandM, w), bv = max(BandM, 0.5 delta |v_z|); the layer test before any fetch: z outside
        //   [BaseM - 2.5 BaseLumpM - bv / 2, TopM + bv / 2] -> 0;
        //   footprint read (FootprintField.Read, field frame p_f = R(RotF) q x FootScale + offset, lod log2(1 + w FootScale / texel)): the box
        //     mean g_w (variance V = VarianceAt(lod)), G the slope of the level's normalised field (per field m), cluster c, lump a;
        //   base = BaseM + BaseLumpM clamp(a, -2.5, 2.5);  g_f = Phi^-1(f);  semiH = topF TopFill (TopM - base), topF from f and c only
        //     (FieldType);  rC = RimChordShare x the set's mean chord at f (RimM);
        //   NEAR (the dome, Dome): e = g_f - g_w / sqrt(V); dm = clamp(e / (G FootScale), -2 rC, rC) the metric distance to the set's edge
        //     with the plateau at rC (11-19: dm = (f - u) / |grad u|, clamp(dm / rC, -2, 1)); xv = 1 - dm / rC;
        //     FS8 (2) ROUNDED UNDERSIDE: a full ellipsoid whose widest section is at z_c = base + M_U + semiL (semiL = LowerShare semiH),
        //     upper semi-axis semiU = semiH - semiL, hv = (z - z_c) / semiU above z_c, (z - z_c) / semiL below, inflated by M_U into the HULL
        //     (ErosionUnit; the hull's lowest point base, the rims lifted to z_c; no base plane: the underside is the same surface as the top and
        //     the sides, and the erosion acts on it);
        //     F = sqrt(xv^2 + hv^2), q = (1 - F) / |grad F| (|grad_h xv| = 1 / rC below the plateau, 0 on it; |d hv / dz| = 1 / semiU or 1 / semiL),
        //     (nh, nv) the unit normal (nv < 0 below z_c);
        //     FS8 (2) EROSION ONLY (BillowDisp): d = -BillowAmp semiH g_e sum_k s_k e_k <= 0 at four scales s_k = 1, 0.37, 0.137, 0.0507 of the
        //     type's period (the fourth the finer eroding octave, faded by footprint as the others), e_k = max(0, 1/2 - b_k) (billowy) blended
        //     to max(0, b_k - 1/2) (wispy, inverted) below WispHeight for k >= 1, plus the lod's lost mean (the read's mean erosion is kept at
        //     every footprint); the erosion lowers q, it never moves the surface outward: no density outside the bare dome's band;
        //     the band on the normal: the footprint box (horizontal bh, vertical bvDome = max(bv, w h_z): the pixel disc's vertical extent at
        //     grazing rays) projected on the normal, bn = nh bh + |nv| bvDome;
        //     FS8 (2) TRANSLUCENT RIM: the density ramps over R = RimKnee semiU along the normal, box-filtered over bn (RimShare):
        //     c_near = (G(q + d + bn / 2) - G(q + d - bn / 2)) / bn, G the ramp's integral;
        //     CHEAP TEST: q < -bn / 2 -> c_near = 0 without a billow fetch (d <= 0);
        //   FAR (the footprint's share, FarShare): the sub-footprint residual g - g_w ~ N(0, 1 - V): the share of the footprint inside the
        //     dome's section at z, the dome moved by M_U + d - R / 2 (the ramp's middle), Phi((g_f - inset - g_w) / sqrt(1 - V)); over g_w ~
        //     N(0, V) its mean is Phi(g_f - inset): the near dome's section share; averaged over the step's vertical slab (FS8 (3), FarShare);
        //   blend: c = lerp(c_near, c_far, beta), beta = FarWeight(w, texel / FootScale) (0 at half a footprint texel, 1 from one texel on);
        //   CoverageSample: c_vol = c, k_in = kappa x the D3-P05 vertical fraction of [base - bv / 2, TopM + bv / 2] over w_v, r = 0, L_par
        //   the genus's chord; the vertical overlap length OverlapLengthM (nested sections). The genera combined as P04's Combine.
        // Layer test before any fetch: z outside [BaseM - 2.5 BaseLumpM - bvDome / 2, TopM + bvDome / 2] -> 0.
        // Clear distance: per genus the vertical distance to [BaseM - 2.5 BaseLumpM - bvDome / 2, min(TopM + bvDome / 2, the dome ceiling of
        // the cell's covers)] (CeilingM, DomeCeiling), capped at the map cell edge; no genus in the cell: the map cell edge.
        // The knob fs7form's FS7 dome: DomeShareFs7 and the *Fs7 methods (Fs7DomeForm).
        internal const float RotFDeg = 41.3f;
        // billow read rotations (deg) and offsets (periods) per scale (own values: irrational-looking, so the reads decorrelate); the fourth
        // scale 0.137 x 0.37 continues the octave ratio (FS8 (2): the finer eroding octave)
        internal static readonly float[] BillowScale = { 1f, 0.37f, 0.137f, 0.0507f };
        internal static readonly float[] BillowRotDeg = { 17.9f, 73.1f, 131.7f, 199.3f };
        internal static readonly float[] BillowOffset = { 0f, 0.31f, 0.71f, 0.53f };
        internal const int BillowOctaves = 4;
        // FS7 (knob fs7form): the largest |displacement| per unit BillowAmp axis: 0.5 + 0.5 (0.37 + 0.137) (rank 0..1 centred)
        internal const float BillowBoundUnit = 0.7535f;
        internal const float LumpClamp = 2.5f;

        // Stages of the last SampleDome's first genus with cover (parity / stage export): q / B, e, the field position, the footprint read
        internal float LastQOverB, LastExcess, LastDomeQ, LastDisp, LastFootLod;
        internal readonly float[] LastFoot = new float[4];
        private readonly float[] foot4 = new float[4], bill4 = new float[4], bill4b = new float[4];

        internal float FootLod(FieldType t, float w)
        {
            return (float)(Math.Log(1.0 + FootLodK * Math.Max(w, 0f) * t.FootScale / Foot.TexelM) / Math.Log(2.0));
        }

        // FS11 (a) THE DOME'S READ LOD: the footprint read at (1 + FarNyquist beta) w, beta the far weight (FarWeight; 0 near, 1 from one
        // footprint texel on). A pixel samples the field every footprint w; a box mean over one footprint passes the field's content between
        // the Nyquist wavelength 2 w and w (the box's transfer is still 0.64 at the Nyquist frequency), and the far share Phi((g_f - inset -
        // g_w) / sr) turns that per-pixel residue into a static salt texture (FS11-REPORT 1 (a): at orbit_nadir the box mean g_w at the 95 m
        // footprint is uncorrelated pixel noise, hp rms 0.263 = its sd). The box over 2 w (FarNyquist 1) has its first zero at the Nyquist
        // frequency; the removed variance goes into the sub-footprint residual sr (V(lod) falls), so the far share's mean is unchanged and only
        // the pixel-scale content leaves. The near rule (beta 0) reads at w as before; GPU twin CloudFieldDome.cginc FieldFootReadLod.
        // (the GPU's FS_FAR_NYQUIST; a field only so that the FS11 explores can render the FS10 state with 0)
        internal float FarNyquist = 1f;

        internal float FootReadLod(FieldType t, float w)
        {
            float beta = float.IsNaN(FarWeightOverride) ? FarWeight(w, Foot.TexelM / t.FootScale) : FarWeightOverride;
            return FootLod(t, (1f + FarNyquist * beta) * w * FarSoftFactor(t, w));
        }

        // FS15 (1) THE FAR SOFT MEAN (coordinator's decision 12-08, option A; the TWO SCALES rule: single clouds follow s_c, the map and the
        // meso s_h, so from orbit a Cu field's clouds are sub-pixel on the planet's scale): beyond a footprint of FarSoftK x the band's short
        // wavelength (body m; 64 m at W-v 3.5) the read's box grows smoothly to FarSoftN / 2 x the Nyquist box over one octave of w
        // (smoothstep in log2 w), so clouds below ~FarSoftN pixels enter the far share as the excursion probability over the larger box
        // (Phi((g_f - inset - g_W) / sqrt(1 - V_W + mRes)): cover x mean optical depth, the mean share kept). No distance threshold: a function
        // of w only; 0 below 64 m (every near view; flight_3km's cloudy samples p99 72 m), ~0.75-0.9 at orbit (w 100-111 m). It also acts on
        // the light's coarse cascades (voxels >= 67 m). GPU twin CloudFieldDome.cginc FieldFarSoftFactor. Cost: a few ALU, no fetch.
        // FS15 (1a) coordinator 12-08: N = 4 (8 over-blurred: slant read as a defocused photo)
        internal const float FarSoftK = 1.125f, FarSoftN = 4f;

        internal float FarSoftFactor(FieldType t, float w)
        {
            if (!SizeDomeOn || !FarSoftOn || FillQuery) return 1f;
            // FS15 R4 (2): w0 in body metres of the FIRST genus for every genus (Sc's own FootScale 0.8 put its w0 at 80 m against the Cu's
            // 64 m, so at orbit_slant's w ~105 m the Sc box grew x1.27 while the Cu box grew x1.75)
            float w0 = FarSoftK * (float)Foot.LambdaMinM / (FarSoftPerGenus ? t.FootScale : Types[0].FootScale);
            float x = FieldType.Clamp01((float)(Math.Log(Math.Max(w, 1e-6f) / w0) / Math.Log(2.0)));
            float s = x * x * (3f - 2f * x);
            // D-GF-58 B (ORBIT-FINER-DESIGN 2, check F8 / F14 fallback): the soft mean ramps back to the Nyquist box over the octave from
            // w1 = FarSoftDownK / FarSoftK x w0 (300 m at W-v 3.5, above flight_20km's horizon 294 m: no flight pose changes; 300 km nadir
            // keeps today's box; the limb, the map and 5 000 km read the 2 w box). The billow displacement's footprint follows (FS15 (1b)).
            float xd = FieldType.Clamp01((float)(Math.Log(Math.Max(w, 1e-6f) / (w0 * (FarSoftDownK / FarSoftK))) / Math.Log(2.0)));
            float sd = xd * xd * (3f - 2f * xd);
            return (float)Math.Pow(0.5f * FarSoftN, s * (1f - sd));
        }

        // D-GF-58 B: w1 in units of the band's short wavelength (body m) like FarSoftK: 1.125 x 300 / 64 (w1 300 m where w0 is 64 m)
        internal const float FarSoftDownK = 1.0e9f; // ISOLATION RUN (B off) - was 5.2734375f

        // MEASUREMENT (FS15): false = the FS14 read (no GPU twin)
        internal static bool FarSoftOn = true;
        // MEASUREMENT (FS15 R4 (2)): true = round 2's per-genus w0 (no GPU twin)
        internal static bool FarSoftPerGenus;
        // FS15 (1): set during the light volume's fill (FieldLightVolume.DirectTau): the fill reads the field without the far soft mean
        // (measured with it: flight_3km's luminance changed in 46 % of the pixels through the coarse cascades); the near tap reads as the
        // view sample (with the volume also sharp, the soft view samples over sharp near taps made dark specks: 349 at orbit_nadir).
        // GPU twin g_fsLightQuery (CloudFieldLight.cginc FieldLightCK). It also steers the chain read's lambda (FieldChainRead.Lambda, D-GF-58:
        // the fill keeps lambda_8). Per thread (GF-ORBIT2 check F8): a CPU chain read or march on another thread during a twin fill keeps its
        // own mode.
        [ThreadStatic] internal static bool FillQuery;

        // The billow read k's lod at footprint w for the volume period periodM (the type's BillowPeriodM).
        internal float BillowLod(int k, float w, float periodM)
        {
            float voxel = periodM * BillowScale[k] / Billow.Size;
            return (float)(Math.Log(1.0 + Math.Max(w, 0f) / voxel) / Math.Log(2.0));
        }

        // FS7 (knob fs7form): the largest |billow displacement| of type t per metre of amplitude at footprint w (the faded reads drop out).
        internal float BillowBoundFs7(FieldType t, float w)
        {
            float p = t.BillowPeriodM;
            return 0.5f * BillowWeight(BillowLod(0, w, p)) + 0.5f * BillowScale[1] * BillowWeight(BillowLod(1, w, p))
                   + 0.5f * BillowScale[2] * BillowWeight(BillowLod(2, w, p));
        }

        // The rim width rC of type t at cover f (body metres): RimChordShare x the footprint set's mean chord, clamped to [BandM, RimMaxM].
        internal static float RimM(FieldType t, float cover)
        {
            float gf = FootprintField.NormalQuantile(cover);
            float c = Math.Min(Math.Max(cover, FootprintField.CoverMin), FootprintField.CoverMax);
            float r = RimChordShare * t.SetChordM * c * (float)Math.Exp(0.5f * gf * gf);
            return Math.Max(t.BandM, Math.Min(t.RimMaxM, r));
        }

        // THE THRESHOLD CALIBRATION (S0-PLAN FS8 (3); coordinator decision 2026-12-06: the far image is the footprint mean of the NEAR image,
        // FEATURE-PLAN F3: the same region seen from 1 / 30 / 300 km keeps its cover). Per map cover node f_i of type t (the other types
        // empty), over hashed columns (CalPoint):
        //   LEVEL 0 (footprint ThresholdLevelW0): the geometric projected cover is the map cover: a column covered when c > 0.5 at one of
        //     ThresholdCalHeights heights over [BaseM, TopM]; per column the smallest threshold cover at which it is covered (bisection, the
        //     test grows with the threshold), the node the f_i-quantile over ThresholdCalColumns columns.
        //   THE NEAR IMAGE: the mean optical alpha of the fine march (FieldColumnUnion.MarchAlpha at ThresholdLevelW0, the march's settings
        //     with N_max ThresholdCalFineNMax, the level-0 threshold cover) over ThresholdCalNearColumns columns, per node (gf-pkg-7: the
        //     population mean; one set of ThresholdCalFarColumns scatters ~0.018).
        //   LEVELS k >= 1 (footprint w_k = ThresholdLevelW0 2^k): the MARCH'S OWN OPTICAL ALPHA at w_k (MarchAlpha with `rule`: step allocator
        //     and floors, the slab-mean far share, the body's L_par, k_in, the overlap length, the closed-form re-query, early termination)
        //     over the first ThresholdCalFarColumns columns, corrected by their own near image as a control variate (mean(far) - b
        //     (nearCal - nearPop), b = cov/var in [0, 1]), has the near image's population mean: bisection in the threshold cover (the alpha grows with it). Not the largest
        //     zero-step share over the heights (FS7-CHECK 3f), and not the map cover: the near image's optical alpha is below the map cover
        //     where the bodies are optically thin at their rims (Sc 0.95 -> 0.86), and a far image held at the map cover would be denser
        //     than the near one (and saturate where the bodies' optical ceiling is below f).
        // Nodes non-decreasing in f; 0 and 1 fixed. The same code for every type.
        // gf-pkg-7 THE TARGET'S SAMPLING ERROR (KNOWN-RED TheMarchUnionMeetsTheGeometricCoverAtFarFootprints, CoverIsEqualAcrossFootprintLevels):
        // the near image of one set of 1000 columns scatters by ~0.018 between independent sets (Cu 0.7: 0.686 .. 0.737 over six sets; the
        // calibration's own set was the lowest at Cu 0.6 and 0.7, 0.03 under the population's 0.617 / 0.714), and the far march was fitted to
        // it on the same columns, so every far level inherited that offset (march - optical reference -0.02 .. -0.04 at Cu 0.6 / 0.7 on
        // independent columns, -0.005 on the calibration's own). Now the NEAR IMAGE is the mean over ThresholdCalNearColumns columns (the far
        // columns first), and the far fit's mean over its ThresholdCalFarColumns columns is corrected by the CONTROL VARIATE of their own
        // near image: E[far] ~ mean(far) - b (mean(near) - nearPop), b = cov(far, near) / var(near) over the far columns, clamped to [0, 1]
        // (b ~ 1 at small footprints, where far and near alpha go column by column; ~0 at kilometres, where the far alpha is nearly the same
        // in every column and needs no correction).
        internal const int ThresholdCalColumns = 3000, ThresholdCalFarColumns = 1000, ThresholdCalNearColumns = 8000, ThresholdCalHeights = 24,
            ThresholdCalSteps = 11, ThresholdCalFarSteps = 9;
        internal const float ThresholdCalFineNMax = 4096f;

        internal void CalibrateThreshold(FieldType t, FieldColumnUnion.Rule rule)
        {
            int n = FieldType.ThresholdCoverNodes;
            var table = new float[FieldType.ThresholdCoverLevels * n];
            float[] forcedBefore = ForcedCover;
            var crit = new float[ThresholdCalColumns];
            var nearImage = new double[n];
            // per node the near image of the far columns (the control variate) and their mean
            var nearCol = new float[n][];
            var nearCal = new double[n];
            var farCol = new float[ThresholdCalFarColumns];
            var fine = new FieldColumnUnion.Rule
            {
                AlphaMax = rule.AlphaMax, CStep = rule.CStep, MinStepM = rule.MinStepM, ClearFloorM = rule.ClearFloorM, NMax = ThresholdCalFineNMax,
                TMin = rule.TMin, Requeries = rule.Requeries, GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, ClosedFormRequery = rule.ClosedFormRequery,
                OvershootKappa = rule.OvershootKappa,
            };
            try
            {
                for (int k = 0; k < FieldType.ThresholdCoverLevels; k++)
                {
                    float wk = FieldType.ThresholdLevelW(k);
                    bool far = k > 0;
                    if (k == 1)
                    {
                        // the near image per node: the fine march at the level-0 threshold cover
                        for (int i = 1; i < n - 1; i++)
                        {
                            ForcedCover = new float[Types.Length];
                            ForcedCover[t.Index] = i / (float)(n - 1);
                            t.ThresholdCoverOverride = table[i];
                            nearCol[i] = new float[ThresholdCalFarColumns];
                            double sum = 0, sumCal = 0;
                            for (int c = 0; c < ThresholdCalNearColumns; c++)
                            {
                                float x, y;
                                int used;
                                CalPoint(t, c, out x, out y);
                                float a = FieldColumnUnion.MarchAlpha(this, x, y, FieldType.ThresholdLevelW0, fine, out used);
                                sum += a;
                                if (c < ThresholdCalFarColumns)
                                {
                                    nearCol[i][c] = a;
                                    sumCal += a;
                                }
                            }
                            nearImage[i] = sum / ThresholdCalNearColumns;
                            nearCal[i] = sumCal / ThresholdCalFarColumns;
                        }
                        UnionLog.Add(t.Name + " near image (fine march alpha at the level-0 threshold) per node: " + string.Join(" ",
                            Array.ConvertAll(nearImage, v => v.ToString("0.0000", CultureInfo.InvariantCulture))));
                    }
                    int o = k * n;
                    table[o + n - 1] = 1f;
                    for (int i = 1; i < n - 1; i++)
                    {
                        float f = i / (float)(n - 1);
                        ForcedCover = new float[Types.Length];
                        ForcedCover[t.Index] = f;
                        float node;
                        if (far)
                        {
                            // the mean optical alpha of the march's twin grows with the threshold cover: bisection to the near image
                            float lo = Math.Max(FootprintField.CoverMin, table[o + i - 1]), hi = FootprintField.CoverMax;
                            for (int s = 0; s < ThresholdCalFarSteps; s++)
                            {
                                float mid = 0.5f * (lo + hi);
                                t.ThresholdCoverOverride = mid;
                                for (int c = 0; c < ThresholdCalFarColumns; c++)
                                {
                                    float x, y;
                                    int used;
                                    CalPoint(t, c, out x, out y);
                                    farCol[c] = FieldColumnUnion.MarchAlpha(this, x, y, wk, rule, out used);
                                }
                                if (ControlledMean(farCol, nearCol[i], nearCal[i], nearImage[i]) >= nearImage[i]) hi = mid;
                                else lo = mid;
                            }
                            node = 0.5f * (lo + hi);
                        }
                        else
                        {
                            // per column the smallest threshold cover at which it holds cloud; the node is their f-quantile
                            for (int c = 0; c < ThresholdCalColumns; c++)
                            {
                                float x, y;
                                CalPoint(t, c, out x, out y);
                                float lo = FootprintField.CoverMin, hi = FootprintField.CoverMax;
                                t.ThresholdCoverOverride = hi;
                                if (!ColumnCovered(t, x, y, wk))
                                {
                                    crit[c] = 1f;
                                    continue;
                                }
                                for (int s = 0; s < ThresholdCalSteps; s++)
                                {
                                    float mid = 0.5f * (lo + hi);
                                    t.ThresholdCoverOverride = mid;
                                    if (ColumnCovered(t, x, y, wk)) hi = mid;
                                    else lo = mid;
                                }
                                crit[c] = hi;
                            }
                            Array.Sort(crit);
                            node = crit[Math.Min(ThresholdCalColumns - 1, (int)(f * ThresholdCalColumns))];
                        }
                        table[o + i] = Math.Max(table[o + i - 1], node);
                    }
                }
            }
            finally
            {
                t.ThresholdCoverOverride = float.NaN;
                ForcedCover = forcedBefore;
            }
            t.ThresholdCover = table;
        }

        // The far columns' mean alpha corrected by their own near image (the control variate, CalibrateThreshold): mean(far) - b (nearCal -
        // nearPop), b = cov(far, near) / var(near) clamped to [0, 1] (0 where the near image does not vary over the columns).
        internal static double ControlledMean(float[] far, float[] near, double nearCal, double nearPop)
        {
            int m = far.Length;
            double mf = 0;
            for (int c = 0; c < m; c++) mf += far[c];
            mf /= m;
            double cov = 0, var = 0;
            for (int c = 0; c < m; c++)
            {
                double dn = near[c] - nearCal;
                cov += (far[c] - mf) * dn;
                var += dn * dn;
            }
            double b = var > 1e-12 ? Math.Max(0.0, Math.Min(1.0, cov / var)) : 0.0;
            return mf - b * (nearCal - nearPop);
        }

        // The calibration's column c of type t: a hashed point over 8 footprint-field periods.
        private void CalPoint(FieldType t, int c, out float x, out float y)
        {
            x = CellularNoise.Hash(0x54484331u + (uint)t.Index, c, 0, 0, 1u) * 8f * Foot.PeriodM;
            y = CellularNoise.Hash(0x54484331u + (uint)t.Index, c, 0, 0, 2u) * 8f * Foot.PeriodM;
        }

        // Whether the vertical column holds cloud of type t (c > 0.5 at one of ThresholdCalHeights heights over [BaseM, TopM]) at footprint w.
        private bool ColumnCovered(FieldType t, float x, float y, float w)
        {
            float clear;
            for (int k = 0; k < ThresholdCalHeights; k++)
            {
                float z = t.BaseM + (k + 0.5f) / ThresholdCalHeights * (t.TopM - t.BaseM);
                if (Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                    return true;
            }
            return false;
        }

        // The top share of type t from the map cover f and the cluster channel c (one top per region).
        internal static float TopShare(FieldType t, float cover, float cluster)
        {
            float lift = 1f + t.TopGain * Math.Max(-1f, Math.Min(1f, -0.5f * cluster));
            return Math.Max(t.TopLo, Math.Min(1f, (t.TopMid + t.TopCoverGain * (cover - 0.5f)) * lift));
        }

        // The far / near blend at the footprint w over the scale s (the footprint field's level-0 texel on the body, TexelM / FootScale):
        // 0 at w <= s / 2, 1 at w >= s. From one texel on the read is a box mean of the field: thresholding it as a set inflates the dome
        // volume (Fs7FieldTests.ExploreCoverByRuleAndTerm: near rule +12 % layer cover at 16 m, +41 % at 64 m on the Sc deck), the far share
        // keeps it.
        internal static float FarWeight(float w, float scaleM)
        {
            return FieldType.Clamp01((float)(Math.Log(Math.Max(w, 1e-6f) / scaleM) / Math.Log(2.0)) + 1f);
        }

        internal float BillowWeight(float lod)
        {
            return FieldType.Clamp01(Billow.Levels - 2 - lod);
        }

        // FS18 (3) the product erosion's read weight: the fade moved FieldCost.BillowLodCut lods finer (0 = BillowWeight). GPU
        // FieldBillowWeightCut (_FsCost.x). BillowWeight itself stays for the FS7 form knob (its frozen kernel reads the old fade).
        internal float BillowWeightCut(float lod)
        {
            return FieldType.Clamp01(Billow.Levels - 2 - FieldCost.BillowLodCut - lod);
        }

        // FS18 (3) the march ray's transmittance before the current march query (FieldRayMarch sets it around its Query; 1 for every other
        // query: the light taps, the light fill, the probes). GPU g_fsRayT (CloudMarchLoop.cginc MARCH_RAY_T).
        internal float RayT = 1f;

        // The footprint channels of type t at the warped position (qx, qy) and footprint w (field frame, tiling, variance-normalised).
        internal void FootAt(FieldType t, float qx, float qy, float w, float[] out4)
        {
            float fx, fy;
            Rotate(qx, qy, RotFDeg, out fx, out fy);
            Foot.Read(fx * t.FootScale + t.FootOffsetX, fy * t.FootScale + t.FootOffsetY, FootLod(t, w), out4, t.Phase);
            // FS19 (2) MEASUREMENT ONLY (EvolveW 0 in the product)
            if (EvolveW > 0f) FootEvolve(t, fx * t.FootScale + t.FootOffsetX, fy * t.FootScale + t.FootOffsetY, FootLod(t, w), out4);
        }

        // THE DOME of type t from the footprint channels fp (FootAt) at height z: the ellipsoid F = sqrt(xv^2 + hv^2) = 1 (the 11-19 body's
        // surface q = (1 - F) axis = 0) with the ROUNDED UNDERSIDE of FS8 (2):
        //   e = g_f - g (g = g_w / sqrt(V), the level's field at unit variance); dm = clamp(e / (G FootScale), -2 rC, rC): the metric
        //   distance to the set's edge (first order), with the plateau at rC where the excess peaks (small slope -> dm large -> clamped);
        //   semiH = topF TopFill (TopM - base) with topF from f and c only (TopShare); M_U = BillowAmp ErosionUnit semiH (the hull's lift);
        //   semiL = LowerShare semiH, semiU = semiH - semiL, the widest section at z_c = base + M_U + semiL; xv = 1 - dm / rC, hv = (z - z_c) /
        //   semiU above z_c, (z - z_c) / semiL below (signed); q = (1 - F) F / |(xv |grad_h xv|, hv / semi)| + M_U (metres, first order: the
        //   HULL, the bare dome inflated by M_U), |grad_h xv| = 1 / rC below the plateau, 0 on it; (nh, nv) the unit normal's horizontal and
        //   vertical parts (nv < 0 below z_c); rampM = RimKnee semiU, the translucent rim's depth along the normal.
        // The hull's lowest point is at or above base (q is first order) (xv = 0, the core); the rims sit at z_c. Returns semiH (the erosion's amplitude scale) and rC. w: the
        // footprint (the threshold table's level).
        internal void Dome(FieldType t, float cover, float[] fp, float z, out float baseM, out float semiH, out float rimM, out float excess,
            out float q, out float nh, out float nv, out float rampM, float w = FieldType.ThresholdLevelW0)
        {
            float capM, gf;
            Dome(t, cover, fp, z, out baseM, out semiH, out rimM, out excess, out q, out nh, out nv, out rampM, out capM, out gf, w);
        }

        // FS9 (1) THE LOCAL THRESHOLD: g_f(x) = ModScale Phi^-1(f_T) + ModAmp m(x) (m the modulation channel, FootprintField): the cover
        // varies over the 4-40 km reference band around f_T, and its mean over m ~ N(0, 1) stays Phi(Phi^-1(f_T)) = f_T (mean preserving; the
        // calibration (CalibrateThreshold) then solves f_T so that the mean projected cover over the modulation is the map's). GPU twin
        // CloudFieldDome.cginc FieldLocalThreshold.
        internal static float LocalThreshold(float fT, float m)
        {
            return FootprintField.ModScale * FootprintField.NormalQuantile(fT) + FootprintField.ModAmp * m;
        }

        // FS10 (2) the modulation's sub-footprint residual variance at the footprint lod, in threshold units: ModAmp^2 (V_m(0) - V_m(lod))+
        // (FarShare's mRes; GPU twin FieldModResidual). The read m at lod is a box mean; the points under the footprint scatter about it with
        // that variance, which FS9's far share left out: at coarse footprints its cover then followed the box mean alone (the mean over the
        // footprint's points shifted by the convexity of Phi, the column mass of the Cu field x0.79 at 1.25 km on 12-07).
        internal float ModResidual(float lod)
        {
            return FootprintField.ModAmp * FootprintField.ModAmp * Math.Max(Foot.MVariance[0] - Foot.ModVarianceAt(lod), 0f);
        }

        // (FS14 (b): a far residual for the octave below the read's box and a softness floor sr >= 0.7 were built and measured: orbit_nadir
        // alpha hp 0.061 -> 0.056 -> 0.055 (no effect on the orbit's granularity, which is the field's own 200-600 m clouds at 2-6 px), but
        // flight_3km's distant clouds went soft (hp 0.070 -> 0.052): both withdrawn, FS14-REPORT 3.)

        // The rim width rC at the local threshold g_f: RimChordShare x the set's mean chord at the local cover Phi(g_f), clamped to [BandM,
        // RimMaxM] (RimM's law; GPU FieldDomeShare's rC, the same operations).
        internal static float RimMOf(FieldType t, float gf)
        {
            float c = Math.Min(Math.Max(FootprintField.Phi(gf), FootprintField.CoverMin), FootprintField.CoverMax);
            float r = RimChordShare * t.SetChordM * c * (float)Math.Exp(0.5f * gf * gf);
            return Math.Max(t.BandM, Math.Min(t.RimMaxM, r));
        }

        // The full dome: capM the region's TopShare height (= semiH; kept as an output for the callers), gf the local threshold (FS9 (1)).
        // FS10 (1): THE FS8 HEIGHT LAW on the FS9 field: semiH = the region's TopShare height (map cover and the cluster channel), the plateau
        // at rC (dm's clamp). The FS9 relief law (semiH = min(2 A_body d_in, cap), d_in the unclamped interior distance) is withdrawn: any
        // height rising with the interior distance peaks along the set's medial axis (cones, ridges; FS9-CHECK 4.1, my FS6 mistake repeated).
        internal void Dome(FieldType t, float cover, float[] fp, float z, out float baseM, out float semiH, out float rimM, out float excess,
            out float q, out float nh, out float nv, out float rampM, out float capM, out float gf, float w)
        {
            bool sized = SizeDomeOn;
            // MEASUREMENT (phase D (4)): the modulation set to 0 (ModZero; no GPU twin)
            float mod = ModZero ? 0f : fp[2];
            // FS14 phase C (1): with the size channel in A the base lump is the modulation's (-m: a cluster core's base lower); FS13: channel A
            baseM = t.BaseM + t.BaseLumpM * Math.Max(-LumpClamp, Math.Min(LumpClamp, sized ? -mod : fp[3]));
            float fT = t.ThresholdCoverOf(cover, w);
            gf = LocalThreshold(fT, mod);
            // FS14: the set's size S from the size channel of the same read at the ungated threshold
            // FS17 (1): at the threshold WITHOUT the modulation, ModScale Phi^-1(f_T) (the map cover's, km-smooth), not the local g_f: S is
            // the bake set's own (with g_f the modulation tilted S across a set and correlated it with the set's depth: plateau rise median
            // 0.07 at lid 350; with the bake's fixed g_ref the closed Sc deck got the small sets' S: a thin deck with pin holes); S no longer
            // depends on m, so the gate below has mean 0 over m at every S (review R4's shift is gone)
            float s = sized ? SizeShare(gf - FootprintField.ModAmp * mod, fp[3]) : 0f;
            // FS19 (2) MEASUREMENT ONLY (EvolveW 0 in the product): S per evolution phase, blended convexly (EvolveSize BlendS)
            if (sized && EvolveW > 0f && EvolveSize == EvolveSizeKind.BlendS)
                s = (1f - EvolveW) * s + EvolveW * SizeShare(gf - FootprintField.ModAmp * mod, evoSizeB);
            // FS14 phase C (3): the small-scale cover gate
            // phase D (1): the clearing side min(m, 0) (no forced fill: phase C's flat sheets); phase E (1): plus 1 / sqrt(2 pi) = -E[min(m, 0)]
            // over m ~ N(0, 1), so the bracket alone has mean 0. The gate is NOT mean-preserving (review R4): S depends on m through g_f, so
            // E[(1 - S)(min(m, 0) + 1 / sqrt(2 pi))] != 0 (the cover before calibration moves 0.10 -> 0.13, 0.30 -> 0.32, 0.50 -> 0.50, 0.70 ->
            // 0.68); the per-level threshold calibration absorbs it (the region covers hold the map through it and the small window mean of m)
            if (sized) gf += SmallGateScale * SmallGateK * (1f - s) * (Math.Min(mod, 0f) + GateMeanComp);
            excess = gf - fp[0];
            float eu = ErosionUnitAt(s);
            float lg0, lg1;
            if (sized) LobeGains(s, out lg0, out lg1);
            else lg0 = lg1 = 1f;
            LastGain0 = lg0;
            LastGain1 = lg1;
            float topFill = sized ? 1f / (1f + 2f * t.BillowAmp * eu) : t.TopFill;
            // the cluster channel is derived from the modulation (cluster = -m: high m, a cluster core, taller clouds)
            semiH = Math.Max(TopShare(t, cover, -fp[2]) * topFill * (t.TopM - baseM), DomeMinM);
            // FS14: the size dome's height, the layer's TopShare height its cap (no term on the edge distance or the excess)
            if (sized) semiH = Math.Max(Math.Min(semiH, SizeHeightM(t, s)), DomeMinM);
            LastSizeS = s;
            LastErosionUnit = eu;
            // (FS13 review: an inner relief semiH x h(e) made cones; withdrawn. No height term rises with the excess.)
            capM = semiH;
            float liftM = t.BillowAmp * eu * semiH;
            float semiL = t.LowerShare * semiH, semiU = semiH - semiL, zc = baseM + liftM + semiL;
            // FS13 B2 THE SHOULDER CAP: rC <= RimCapK semiU (round, steep sides; RimCapK >= 1 keeps the ceiling table's bound, DomeCeiling);
            // FS14: the rim IS the shoulder RimCapK semiU (the chord law dropped)
            rimM = sized ? Math.Max(t.BandM, Math.Min(RimCapK * semiU, t.RimMaxM)) : Math.Max(t.BandM, Math.Min(RimMOf(t, gf), RimCapK * semiU));
            float dm = Math.Max(-2f * rimM, Math.Min(rimM, excess / Math.Max(fp[1] * t.FootScale, 1e-9f)));
            float semiV = z >= zc ? semiU : semiL;
            float xv = 1f - dm / rimM, hv = (z - zc) / semiV;
            float fr = (float)Math.Sqrt(xv * xv + hv * hv);
            float gx = dm < rimM ? xv / rimM : 0f, gz = hv / semiV;
            float gn = (float)Math.Sqrt(gx * gx + gz * gz);
            if (gn > 1e-12f)
            {
                q = (1f - fr) * fr / gn;
                nh = gx / gn;
                nv = gz / gn;
                rampM = t.RimKnee * semiU;
            }
            else
            {
                // F's centre (the plateau at the widest section): deep inside
                q = semiH;
                nh = 0f;
                nv = 1f;
                rampM = t.RimKnee * semiU;
            }
            // the hull: the bare dome inflated by M_U along its normal (first order)
            q += liftM;
        }

        // The smallest dome height (m): a region whose base lump reaches the layer top keeps a positive semiH.
        internal const float DomeMinM = 1f;
        // FS13 B2 (own value): the shoulder cap in units of semiU (GPU twin CloudFieldDome.cginc FS_RIM_CAP_K).
        internal const float RimCapK = 1.25f;

        // FS8 (2) TRANSLUCENT RIM: the share of a footprint band of width bn across the surface whose density ramps from 0 at the surface (x = 0,
        // x = q + d > 0 inside) to 1 at depth rampM: the box filter of saturate(x / rampM) over [x - bn / 2, x + bn / 2], (G(x + bn / 2) -
        // G(x - bn / 2)) / bn with G the ramp's integral (0 for x <= 0, x^2 / (2 R) below R, x - R / 2 above). rampM -> 0 gives the FS7 band
        // saturate(x / bn + 1/2). > 0 exactly where x > -bn / 2.
        internal static float RimShare(float x, float rampM, float bn)
        {
            float r = Math.Max(rampM, 1e-6f), h = 0.5f * bn;
            return FieldType.Clamp01((RampIntegral(x + h, r) - RampIntegral(x - h, r)) / bn);
        }

        private static float RampIntegral(float x, float r)
        {
            return x <= 0f ? 0f : (x < r ? 0.5f * x * x / r : x - 0.5f * r);
        }

        // FS7 (knob fs7form): the half ellipsoid over the region's flat base (hv = max(z - base, 0) / semiH), as DensityFieldSlice.Dome was
        // on 2026-12-06.
        internal void DomeFs7(FieldType t, float cover, float[] fp, float z, out float baseM, out float semiH, out float rimM, out float excess,
            out float q, out float nh, out float nv, float w)
        {
            baseM = t.BaseM + t.BaseLumpM * Math.Max(-LumpClamp, Math.Min(LumpClamp, fp[3]));
            float fT = t.ThresholdCoverOf(cover, w);
            excess = FootprintField.NormalQuantile(fT) - fp[0];
            semiH = Math.Max(TopShare(t, cover, fp[2]) * t.TopFill * (t.TopM - baseM), DomeMinM);
            rimM = RimM(t, fT);
            float dm = Math.Max(-2f * rimM, Math.Min(rimM, excess / Math.Max(fp[1] * t.FootScale, 1e-9f)));
            float xv = 1f - dm / rimM, hv = Math.Max(z - baseM, 0f) / semiH;
            float fr = (float)Math.Sqrt(xv * xv + hv * hv);
            float gx = dm < rimM ? xv / rimM : 0f, gz = hv / semiH;
            float gn = (float)Math.Sqrt(gx * gx + gz * gz);
            if (gn > 1e-12f)
            {
                q = (1f - fr) * fr / gn;
                nh = gx / gn;
                nv = gz / gn;
            }
            else
            {
                q = semiH;
                nh = 0f;
                nv = 1f;
            }
        }

        // MEASUREMENT (Fs6FieldTests): the footprint lod's Nyquist factor, lod = log2(1 + k w FootScale / texel).
        internal float FootLodK = 1f;
        // the region's base of the last ShareN6 (its k_in's vertical fraction)
        private float shareBaseM;

        // FS8 (2) THE EROSION of type t at q, z (metres, <= 0; the curl and the wisps at the base), footprint w, amplitude amp (m), at the
        // type's period: d = -amp g_e sum_k s_k e_k over BillowOctaves scales s_k (Nubis 2015 / 2017: detail erodes the base shape, inverted
        // to wisps toward the base, curl-distorted there; reimplemented, see the credits; the variance gain g_e as the fs5form's eroding
        // detail, BillowVolume.ErosionGain). Per read k at lod l_k, weight w_k = BillowWeight(l_k), a_k = 1 (k = 0) or saturate(z_rel /
        // WispHeight) (k >= 1, 0 = wispy at the base):
        //   e_k = w_k (lerp(max(0, b - 1/2), max(0, 1/2 - b), a_k) + max(m0 - m(l_k), 0)) + (1 - w_k) m0,  m(l) = lerp(W(l), B(l), a_k) the
        //   read's mean erosion at lod l (BillowVolume.ErodeMeanAt), m0 = m(0):
        // the faded part and the box mip's lost mean (Jensen: the mean of max(0, .) of a box mean is below the mean at lod 0) are added as the
        // lod-0 mean, so the mean erosion is the same at every footprint (the body does not grow with distance) and e_k >= 0 always.
        // THE HULL'S LIFT per metre of amplitude, ErosionUnit = g_e sum_k s_k max(B(0), W(0)): the largest mean erosion of the four reads (the
        // value every faded read takes). The base shape the erosion carves is the HULL, the bare dome inflated by M_U = BillowAmp semiH
        // ErosionUnit along its normal and lifted by M_U (its lowest point stays the region base): the mean eroded surface is then the bare
        // dome (Nubis's base shape is inflated by the coverage for the erosion it will suffer, 2015 p. 40-44), the far share at full fade (every
        // read at its mean) is the bare dome's, and nothing lies outside the smooth hull. Measured without it (FS8 phase 1, 2026-12-06): the
        // eroded bare dome kept too little body: the threshold-cover table saturated at f >= 0.67 (Cu nodes 0.9945 .. 1), the Cu volume cover
        // above z_rel 0.35 fell to 0.012, the far image cover rose +300 % (cu_field, w 128 m) through the saturated thresholds.
        internal float ErosionUnit
        {
            get
            {
                float s = 0f;
                for (int k = 0; k < BillowOctaves; k++) s += BillowScale[k];
                return Billow.ErosionGain * s * Math.Max(Billow.ErodeMeanB[0], Billow.ErodeMeanW[0]);
            }
        }

        // FS13 (d): the largest |erosion| per metre of amplitude: g_e sum_k s_k (e_k max), e_k <= max blended b-deviation (1/2 sqrt 3, three
        // tiled reads) + the lod-0 mean correction max(B(0), W(0)) (BillowDisp's e_k form).
        internal float DispMaxUnit
        {
            get
            {
                float s = 0f;
                for (int k = 0; k < BillowOctaves; k++) s += BillowScale[k];
                return Billow.ErosionGain * s * (0.8660254f + Math.Max(Billow.ErodeMeanB[0], Billow.ErodeMeanW[0]));
            }
        }

        // FS14 (d) THE TURRET'S WEIGHT: TurretScale x saturate((S - TurretS0) / (1 - TurretS0)): only the large sets (S > TurretS0) carry the
        // turret octave, so its read runs only there (CPU twin measured 0.66-0.99 turret reads per dome call with the plain TurretScale S);
        // GPU twin FieldTurretWeight. Phase C (1): S0 0.6 (0.4 still read the turret at 0.6-0.95 of the near views' dome calls).
        internal const float TurretS0 = 0.6f;

        internal static float TurretWeight(float s)
        {
            return TurretScale * FieldType.Clamp01((s - TurretS0) / (1f - TurretS0));
        }

        // FS14: ErosionUnit with the turret octave's weight (the turret read's lod-0 mean is the octave-0 mean); s = 0 = ErosionUnit.
        // Phase C (2): with the size dome the octaves 0 / 1 carry the lobe gains (LobeGains): the scale sum is s_0 g0 + s_1 g1 + s_2 + s_3 + the
        // turret's weight (GPU twin FieldScaleSumAt).
        internal float ScaleSumAt(float s)
        {
            float sum = 0f;
            for (int k = 0; k < BillowOctaves; k++) sum += BillowScale[k];
            if (!SizeDomeOn) return sum;
            float g0, g1;
            LobeGains(s, out g0, out g1);
            return sum + BillowScale[0] * (g0 - 1f) + BillowScale[1] * (g1 - 1f) + TurretWeight(s);
        }

        internal float ErosionUnitAt(float s)
        {
            return Billow.ErosionGain * ScaleSumAt(s) * Math.Max(Billow.ErodeMeanB[0], Billow.ErodeMeanW[0]);
        }

        internal float DispMaxUnitAt(float s)
        {
            return Billow.ErosionGain * ScaleSumAt(s) * (0.8660254f + Math.Max(Billow.ErodeMeanB[0], Billow.ErodeMeanW[0]));
        }

        // FS14 the set's size S (GPU twin FieldSizeShare): Phi((g_f - size channel) / SizeSoftness).
        internal static float SizeShare(float gf, float size)
        {
            return FootprintField.Phi((gf - size) / SizeSoftness);
        }

        // FS14 the size dome's height at S (body m, type frame): SizeAspectK lambda_min 2^(SizeOctaves S) (GPU _FsSizeLaw).
        internal float SizeHeightM(FieldType t, float s)
        {
            return SizeAspectK * (float)Foot.LambdaMinM / t.FootScale * (float)Math.Pow(2.0, SizeOctaves * s);
        }

        // FS17 (3) THE EXACT EARLY OUT (stopDisp): every term of the sum is >= 0 (the erosion e >= 0, the scales, gains and the turret weight
        // >= 0), so the displacement only falls as more terms are read; once the partial displacement is <= stopDisp the rest is not read and
        // the partial value is returned. DomeShare passes stopDisp = -(q + bn / 2) for the near rule alone (beta 0): q + disp <= -bn / 2 gives
        // the near share 0 for the partial and the full sum alike (RimShare > 0 only where x > -bn / 2). Default: no stop. GPU twin
        // FieldBillowDisp's stopDisp.
        // MEASUREMENT: false = no early out (the direct march for the comparison); EarlyOuts counts the stops
        internal static bool EarlyOutOn = true;
        internal long EarlyOuts;

        internal float BillowDisp(FieldType t, float qx, float qy, float z, float baseM, float amp, float w, float turret = 0f, float gain0 = 1f,
            float gain1 = 1f, float stopDisp = float.NegativeInfinity)
        {
            if (ErosionReadsOff) return 0f;
            // FS19 (2) MEASUREMENT ONLY (off in the product: EvolveW 0): both evolution phases' erosion, blended convexly (EvolveBillows;
            // the early out off)
            if (EvolveBillows && EvolveW > 0f && !evoInBillow)
            {
                evoInBillow = true;
                evoBillowB = false;
                float dA = BillowDisp(t, qx, qy, z, baseM, amp, w, turret, gain0, gain1);
                evoBillowB = true;
                float dB = BillowDisp(t, qx, qy, z, baseM, amp, w, turret, gain0, gain1);
                evoBillowB = false;
                evoInBillow = false;
                return (1f - EvolveW) * dA + EvolveW * dB;
            }
            FieldAdvectPhase ph = evoBillowB ? t.PhaseB : t.Phase;
            float zr = FieldType.Clamp01((z - baseM) / (t.TopM - t.BaseM));
            float a = FieldType.Clamp01(zr / Math.Max(t.WispHeight, 1e-4f));
            float sum = 0f, cx = 0f, cy = 0f;
            bool reading = true;
            // FS18 (3) the ray-transmittance cut: below FieldCost.BillowTCut the octaves from BillowTCutFirst on are their level mean (the
            // turret with them when BillowTCutFirst is 0)
            bool tCut = RayT < FieldCost.BillowTCut;
            // FS14 THE TURRET OCTAVE (large sets), read FIRST (phase C (1): where octave 0's gain is 0 its curl serves the finer reads):
            // TurretPeriodScale x the type's period, weight turret, the billowy branch (a = 1), tiled (octave index BillowOctaves), its own
            // rotation and offset; the faded part at its lod-0 mean as every read
            float turretE = 0f, tcx = 0f, tcy = 0f;
            // phase F (review R1): the finer reads' curl blends from octave 0's to the turret's over the swap band, sw = 1 - saturate((S -
            // TurretS0) / TurretSwapW), from the turret weight (TurretScale saturate((S - TurretS0) / (1 - TurretS0))): no source switch at
            // S = 0.8 (it moved the finer reads by up to 2 CurlM there: a step in the surface along the contour). GPU twin FieldBillowDisp.
            float sw = 1f - FieldType.Clamp01(turret * ((1f - TurretS0) / (TurretScale * TurretSwapW)));
            if (turret > 0f)
            {
                float m0 = Billow.ErodeMeanB[0];
                turretE = m0;
                float per = t.BillowPeriodM * TurretPeriodScale;
                float lod = BillowLod(0, w, per), wk = !BillowNeutral && !(tCut && FieldCost.BillowTCutFirst <= 0) ? BillowWeightCut(lod) : 0f;
                if (wk > 0f)
                {
                    float rx, ry;
                    Rotate(qx, qy, TurretRotDeg, out rx, out ry);
                    Billow.SampleTiled(rx / per + TurretOffset, ry / per + TurretOffset, z / per + TurretOffset, lod, BillowOctaves, bill4b, ph);
                    float eb = Math.Max(0f, 0.5f - bill4b[0]);
                    float mB, mW;
                    Billow.ErodeMeanAt(lod, out mB, out mW);
                    turretE = wk * (eb + Math.Max(m0 - mB, 0f)) + (1f - wk) * m0;
                    tcx = 2f * bill4b[2] - 1f;
                    tcy = 2f * bill4b[3] - 1f;
                }
                float part = -amp * Billow.ErosionGain * (turret * turretE);
                if (part <= stopDisp)
                {
                    EarlyOuts++;
                    return part;
                }
            }
            for (int k = 0; k < BillowOctaves; k++)
            {
                float ak = k == 0 ? 1f : a;
                float m0 = Billow.ErodeMeanW[0] + ak * (Billow.ErodeMeanB[0] - Billow.ErodeMeanW[0]);
                float e = m0;
                float lod = BillowLod(k, w, t.BillowPeriodM), wk = reading && !BillowNeutral ? BillowWeightCut(lod) : 0f;
                // the coarsest read faded: the finer ones are too (their lods are larger)
                if (k == 0 && !(wk > 0f)) reading = false;
                if (tCut && k >= FieldCost.BillowTCutFirst) wk = 0f;
                // phase C (1): octave 0 at gain 0 (the largest sets) is not read; the curl from the turret read
                if (k == 0 && !(gain0 > 0f))
                {
                    cx = tcx;
                    cy = tcy;
                    continue;
                }
                if (wk > 0f)
                {
                    float rx, ry;
                    Rotate(qx, qy, BillowRotDeg[k], out rx, out ry);
                    float per = t.BillowPeriodM * BillowScale[k];
                    if (k > 0)
                    {
                        float bend = t.CurlM * (1f - zr);
                        rx += cx * bend;
                        ry += cy * bend;
                    }
                    // FS13 (0): the stochastically tiled read (BillowVolume.SampleTiled; no lobe lattice)
                    // FS19 (1) the type's advection phases of read k (the plain read's phase BP, the lattice's BD / BK)
                    if (k < BillowTiledOctaves)
                        Billow.SampleTiled(rx / per + BillowOffset[k], ry / per + BillowOffset[k], z / per + BillowOffset[k], lod, k, k == 0 ? bill4 : bill4b, ph);
                    else
                        Billow.Sample(rx / per + BillowOffset[k] - ph.BPu[k], ry / per + BillowOffset[k] - ph.BPv[k], z / per + BillowOffset[k], lod, k == 0 ? bill4 : bill4b);
                    float[] s = k == 0 ? bill4 : bill4b;
                    if (k == 0)
                    {
                        cx = tcx + sw * (2f * s[2] - 1f - tcx);
                        cy = tcy + sw * (2f * s[3] - 1f - tcy);
                    }
                    float eb = Math.Max(0f, 0.5f - s[0]), ew = Math.Max(0f, s[0] - 0.5f);
                    float mB, mW;
                    Billow.ErodeMeanAt(lod, out mB, out mW);
                    float corr = Math.Max(m0 - (mW + ak * (mB - mW)), 0f);
                    e = wk * (ew + ak * (eb - ew) + corr) + (1f - wk) * m0;
                }
                // phase C (2): the lobe gains of octaves 0 and 1 (1 outside the size dome)
                sum += BillowScale[k] * (k == 0 ? gain0 : (k == 1 ? gain1 : 1f)) * e;
                if (k + 1 < BillowOctaves)
                {
                    float part = -amp * Billow.ErosionGain * (sum + turret * turretE);
                    if (part <= stopDisp)
                    {
                        EarlyOuts++;
                        return part;
                    }
                }
            }
            sum += turret * turretE;
            return -amp * Billow.ErosionGain * sum;
        }

        // FS7 (knob fs7form): the additive two-signed billow displacement at three scales, as BillowDisp was on 2026-12-06.
        internal float BillowDispFs7(FieldType t, float qx, float qy, float z, float baseM, float amp, float w)
        {
            float zr = FieldType.Clamp01((z - baseM) / (t.TopM - t.BaseM));
            float sum = 0f, cx = 0f, cy = 0f;
            for (int k = 0; k < 3; k++)
            {
                float lod = BillowLod(k, w, t.BillowPeriodM), wk = BillowWeight(lod);
                if (k == 0 && !(wk > 0f)) break;   // the coarsest read faded: the finer ones are too
                if (!(wk > 0f)) continue;
                float rx, ry;
                Rotate(qx, qy, BillowRotDeg[k], out rx, out ry);
                float per = t.BillowPeriodM * BillowScale[k];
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
            return amp * sum;
        }

        // FS7 (knob fs7form): share^p at footprints <= BandM, p -> 1 by 2 BandM.
        internal float EdgePowerAt(FieldType t, float w)
        {
            float x = FieldType.Clamp01((float)(Math.Log(Math.Max(w, 1e-6f) / t.BandM) / Math.Log(2.0)));
            return t.EdgePower + (1f - t.EdgePower) * x;
        }

        // FS7 (knob fs7form): the normalised signed distance D (> 0 inside; share = saturate(D + 1/2)): the dome's q moved by the billows over
        // the band nh bh + nv bvDome; the region's base plane and the layer top over bv (separate half-spaces, min).
        internal static float SurfaceDistanceFs7(float q, float nh, float nv, float z, float baseM, float layerTop, float disp, float bh, float bvDome, float bv)
        {
            float dome = (q + disp) / Math.Max(nh * bh + nv * bvDome, 1e-6f);
            return Math.Min(dome, Math.Min(z - baseM, layerTop - z) / bv);
        }

        // The share c of genus t at the warped position (qx, qy), height z, cover f, horizontal footprint w (the per-genus core of
        // SampleDome); stepV: the vertical extent of the march step the sample stands for (delta |v_z|).
        // The vertical band is max(BandM, VStepFactor stepV): NOT the pixel footprint (the D3-P05 vertical filter w_v dilutes extinction,
        // it never becomes cover: with bv = w_v the layer-mean cover lost 8-9 % at 64-512 m through the ramp below the base), but the step's
        // own vertical extent, so a step cannot pass a dome top or a thin rim thinner than the step without seeing it.
        internal float VStepFactor = 0.5f;
        // The horizontal band in footprints: bh = max(BandM, BandFootFactor w) (max(10 m, footprint) at 1).
        internal float BandFootFactor = 1f;
        // Test switch (Fs6FieldTests.TheCheapTestNeverDropsCloud): false evaluates the billows everywhere.
        internal bool CheapTestOn = true;
        // Test switch (Fs8FormTests.NoDensityOutsideTheHull): true leaves the hull uncarved (BillowDisp 0).
        internal bool ErosionReadsOff;
        // MEASUREMENT (FS13 (0), Fs13Explore): true fades every billow read out (w_k = 0): each read takes its lod-0 mean erosion m0, the
        // surface is the bare dome (the far limit of the erosion), no billow lattice. The product never sets it.
        internal bool BillowNeutral;
        // FS13 (0): the reads k < BillowTiledOctaves are stochastically tiled (BillowVolume.SampleTiled), the finer ones plain (GPU
        // FS_BILLOW_TILED_OCTAVES); a field so the CPU can measure the choice. FS14 (d): 3 (the 5.6 m octave plain: FS13-REPORT 8.4 measured
        // the k = 3 plain read's column-map ACF identical at the 1 m footprint; re-checked in FS14-REPORT)
        internal int BillowTiledOctaves = 3;

        // Test switch (Fs7FieldTests): a fixed far weight instead of FarWeight (NaN = the rule).
        internal float FarWeightOverride = float.NaN;

        // The smallest residual variance 1 - V the far rule divides by (lod 0: V ~ 1, where the far weight is 0).
        internal const float ResidualMin = 1e-6f;

        // THE FAR SHARE of type t at height z (the footprint's share inside the body, erosion included; FS8 (2)): the bare dome about the widest
        // section z_c = base + M_U + semiL moved by d_F = M_U + d - R / 2 (the hull's lift, the erosion d <= 0, and the rim ramp's middle R / 2,
        // R = RimKnee semiU: where the ramp's share is 1/2), sU = max(semiU + d_F, 0), sL = max(semiL + d_F, 0), hv = min(|z - z_c| / s, 1);
        // the section at z is the set whose excess exceeds the inset Gm (rC (1 - sqrt(1 - hv^2)) - d_F) (the near dome's distance threshold
        // moved by d_F, in excess units at the mean slope Gm = GMean0 FootScale); its share over the sub-footprint residual g - g_w ~ N(0, 1 - V)
        // is Phi((g_f - inset - g_w) / sqrt(1 - V)). Every offset is in metres along the normal, none scales with rC (the share stays monotone
        // in the threshold, which sets rC).
        // FS8 (3) THE STEP'S SLAB: the sample stands for the vertical slab [z - h, z + h] of its step, h = max(stepV, bvDome) / 2 (stepV the
        // step's vertical extent; bvDome the surface band, the pixel disc's vertical extent included), and returns the slab's MEAN share:
        // the body's vertical overlap [lo, hi] = [z - h, z + h] cut to [z_c - sL, z_c + sU], times the section share's mean over the overlap
        // (two-point Gauss-Legendre at mid +- (hi - lo) / (2 sqrt 3)), over 2 h. At a vanishing step (h = bvDome / 2) the overlap fraction is
        // the former top / bottom band (a ramp over bvDome) at a single edge. Before (FS8 phase 1) the share was read at z itself: a sample
        // above or below a body thinner than its step read the apex section (hv = 1, inset rC) and the bands only extended that zero-width
        // section, so the march's twin missed bodies between its samples (Sc 0.95, w 128 m, h_cell 47 m steps: twin alpha 0.049 for an image
        // share of 0.94; ExploreFarAgainstNearMean, ExploreFarColumnTrace).
        // cUnion: the slab's UNION share, the section share at the overlap's height nearest z_c (the widest section the slab holds; the
        // sections are nested): with the mean it gives the slab's chord for the march's within-step projection (SlabChordM).
        // FS10 (2) mRes: the modulation's sub-footprint residual variance in threshold units, ModAmp^2 (V_m(0) - V_m(lod))+ (ModResidual): the
        // local threshold g_f holds the box mean of m, the footprint's points scatter about it, so the excursion probability is over both
        // residuals, Phi((g_f - inset - g_w) / sqrt((1 - V) + mRes)) (the mean of the point cover over the footprint; 0 at lod 0).
        internal float FarShare(FieldType t, float gf, float gw, float v, float z, float baseM, float semiH, float rimM, float disp, float bvDome, float stepV,
            out float cUnion, float mRes = 0f, float erosionUnit = float.NaN)
        {
            cUnion = 0f;
            // FS14: the sample's ErosionUnit(S) (NaN = the S = 0 unit)
            float liftM = t.BillowAmp * (float.IsNaN(erosionUnit) ? ErosionUnit : erosionUnit) * semiH;
            float semiL = t.LowerShare * semiH, semiU = semiH - semiL, zc = baseM + liftM + semiL;
            disp += liftM - 0.5f * t.RimKnee * semiU;   // GPU: disp + (liftM - 0.5 RimKnee semiU), the same order
            float sU = Math.Max(semiU + disp, 0f), sL = Math.Max(semiL + disp, 0f);
            float h =0.5f * Math.Max(stepV, bvDome);
            float lo = Math.Max(z - h, zc - sL), hi = Math.Min(z + h, zc + sU);
            if (!(hi > lo)) return 0f;
            float mid = 0.5f * (lo + hi), half = 0.28867513f * (hi - lo);   // (hi - lo) / (2 sqrt 3)
            float sr = (float)Math.Sqrt(Math.Max(1f - v + mRes, ResidualMin));
            float gm = Foot.GMean0 * t.FootScale;
            float s = SectionShare(gf, gw, sr, gm, mid - half, zc, sU, sL, rimM, disp)
                      + SectionShare(gf, gw, sr, gm, mid + half, zc, sU, sL, rimM, disp);
            cUnion = SectionShare(gf, gw, sr, gm, Math.Max(lo, Math.Min(hi, zc)), zc, sU, sL, rimM, disp);
            // Rounding z +/- h can make the clipped span slightly wider than the full slab (D-FARBAND-231): the span is limited at its source.
            return 0.5f * s * Math.Min(hi - lo, 2f * h) / (2f * h);
        }

        // FS8 (3) THE SLAB'S CHORD for the march's within-step projection c_i = 1 - (1 - c)^(1 + delta / L) (CoverageMarch.ProjectedCover):
        // the L at which a step of length delta with the slab-mean share c projects to the slab's union share u, L = delta / (ln(1 - u) /
        // ln(1 - c) - 1) (u, c clamped to SlabShareMax; u <= c (one section fills the slab) gives no limit). The nested sections of one
        // body per column are not random elements: with the body's own chord a thin body cut by two slabs projected to its slab means only
        // (Sc 0.95, w 128 m: twin alpha 0.59 for an image share of 0.94).
        internal const float SlabShareMax = 0.999999f, SlabChordMaxM = 1e9f;

        internal static float SlabChordM(float c, float u, float delta)
        {
            float cc = Math.Min(c, SlabShareMax), uu = Math.Min(u, SlabShareMax);
            if (!(cc > 0f) || !(uu > cc)) return SlabChordMaxM;
            float r = (float)Math.Log(1f - uu) / (float)Math.Log(1f - cc) - 1f;
            return r > 0f ? Math.Min(delta / r, SlabChordMaxM) : SlabChordMaxM;
        }

        // The far body's section share at height z (inside [z_c - sL, z_c + sU]): Phi((g_f - inset - g_w) / sr), inset = gm (rC (1 -
        // sqrt(1 - hv^2)) - d_F) (FS8's; FS10 (1): the FS9 relief inset is withdrawn with the relief law).
        private static float SectionShare(float gf, float gw, float sr, float gm, float z, float zc, float sU, float sL, float rimM, float dispF)
        {
            float hv = z >= zc ? (sU > 0f ? Math.Min((z - zc) / sU, 1f) : 1f) : (sL > 0f ? Math.Min((zc - z) / sL, 1f) : 1f);
            float inset = gm * (rimM * (1f - (float)Math.Sqrt(1f - hv * hv)) - dispF);
            return FootprintField.Phi((gf - inset - gw) / sr);
        }

        // FS7 (knob fs7form): the far share of the half ellipsoid over the flat base, as FarShare was on 2026-12-06.
        internal float FarShareFs7(FieldType t, float gf, float gw, float v, float z, float baseM, float semiH, float rimM, float disp, float bv, float bvDome)
        {
            float sD = Math.Max(semiH + disp, DomeMinM);
            float hv = Math.Min(Math.Max(z - baseM, 0f) / sD, 1f);
            float inset = Foot.GMean0 * t.FootScale * (rimM * (1f - (float)Math.Sqrt(1f - hv * hv)) - disp);
            float sr = (float)Math.Sqrt(Math.Max(1f - v, ResidualMin));
            float band = FieldType.Clamp01(Math.Min(z - baseM, t.TopM - z) / bv + 0.5f) * FieldType.Clamp01((baseM + sD - z) / bvDome + 0.5f);
            return band > 0f ? FootprintField.Phi((gf - inset - gw) / sr) * band : 0f;
        }

        // The layer test's vertical band of the form (before any fetch, and the clear distance's slab): the product's bvDome = max(bv,
        // BandFootFactor w hz) (the dome's band on its underside and top: no base plane any more), the knob fs7form's bv.
        internal float LayerBandM(float bv, float w, float hz)
        {
            return Fs7DomeForm ? bv : Math.Max(bv, BandFootFactor * w * hz);
        }

        // hz: |v_xy| of the unit ray (the pixel disc's vertical extent w hz on the normal band).
        // FS14 counters (CPU measurement): dome evaluations, turret reads.
        internal long DomeCalls, TurretCalls;
        internal static System.Collections.Generic.List<float> WTrace;

        internal float DomeShare(FieldType t, float cover, float qx, float qy, float z, float w, float stepV, float hz, bool stage)
        {
            if (Fs7DomeForm)
                return DomeShareFs7(t, cover, qx, qy, z, w, stepV, hz, stage);
            float bh = Math.Max(t.BandM, BandFootFactor * w), bv = Math.Max(t.BandM, VStepFactor * stepV);
            float bvDome = Math.Max(bv, BandFootFactor * w * hz);
            if (z < t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bvDome || z > t.TopM + 0.5f * bvDome)
                return 0f;
            DomeCalls++;
            // FS11 (a): the read at the Nyquist-prefiltered footprint (FootReadLod); FS14: with the size channels at the same vertices
            float lod = FootReadLod(t, w);
            FootAtLod(t, qx, qy, lod, foot4);
            // FS10 (4): the sample's own modulation and lump for the local ceiling of its clear distance (SampleDome)
            localM[t.Index] = foot4[2];
            localA[t.Index] = foot4[3];
            localLod[t.Index] = lod;
            localOk[t.Index] = true;
            float baseM, semiH, rimM, excess, qd, nh, nv, rampM, capM, gfLoc;
            Dome(t, cover, foot4, z, out baseM, out semiH, out rimM, out excess, out qd, out nh, out nv, out rampM, out capM, out gfLoc, w);
            shareBaseM = baseM;
            float beta = float.IsNaN(FarWeightOverride) ? FarWeight(w, Foot.TexelM / t.FootScale) : FarWeightOverride;
            float cNear = 0f, cFar = 0f, disp = 0f, d = 0f, uFar = 0f;
            float amp = t.BillowAmp * semiH;
            float bn = Math.Max(nh * bh + Math.Abs(nv) * bvDome, 1e-6f);
            bool fetched = false;
            // FS14: the set's size (Dome's S), its erosion unit and the turret octave's weight
            float sizeS = LastSizeS, eu = LastErosionUnit, turret = TurretWeight(sizeS);
            // FS15 (1b): the erosion read over the same soft box (its pixel-scale valleys made static 1-2 px alpha holes in the soft cover)
            float wB = w * FarSoftFactor(t, w);
            if (beta < 1f)
            {
                d = qd / bn;
                // CHEAP TEST: the erosion only lowers q (d <= 0): q < -bn / 2 gives share 0 without a billow fetch
                // FS13 (d) INTERIOR TEST (its mirror): q - amp DispMaxUnit > bn / 2 + rampM gives share 1 for every erosion; with beta 0 no
                // fetch, disp = the mean erosion -amp ErosionUnit (the share is 1 with it too; the body chord's dB takes the mean)
                if (CheapTestOn && !(beta > 0f) && qd - amp * DispMaxUnitAt(sizeS) > 0.5f * bn + rampM)
                {
                    disp = -amp * eu;
                    d = (qd + disp) / bn;
                    cNear = RimShare(qd + disp, rampM, bn);
                }
                else if (!(CheapTestOn && d < -0.5f))
                {
                    // FS17 (3) the exact early out for the near rule alone (the far share reuses disp)
                    disp = BillowDisp(t, qx, qy, z, baseM, amp, wB, turret, LastGain0, LastGain1,
                        EarlyOutOn && !(beta > 0f) ? -(qd + 0.5f * bn) : float.NegativeInfinity);
                    fetched = true;
                    d = (qd + disp) / bn;
                    cNear = RimShare(qd + disp, rampM, bn);
                }
            }
            if (beta > 0f)
            {
                if (!fetched) disp = BillowDisp(t, qx, qy, z, baseM, amp, wB, turret, LastGain0, LastGain1);
                float v = Math.Max(Foot.VarianceAt(lod), FootprintField.VarianceMin);
                // FS9 (1): the local threshold (modulation); the body's semi-height (FS10 (1): the region's TopShare height, capM = semiH);
                // FS10 (2): the modulation's sub-footprint residual
                cFar = FarShare(t, gfLoc, foot4[0] * (float)Math.Sqrt(v), v, z, baseM, capM, rimM, disp, bvDome, stepV, out uFar, ModResidual(lod), eu);
                if (!(beta < 1f)) d = cFar - 0.5f;
            }
            if (turret > 0f && (fetched || beta > 0f)) TurretCalls++;
            float c = cNear + beta * (cFar - cNear);
            // MEASUREMENT (FS15 (1)): the footprints of the cloudy samples (null = off)
            if (WTrace != null && c > 0.01f) WTrace.Add(w);
            // FS8 (3) the slab's union share (near: the share itself)
            SlabUnion = cNear + beta * (uFar - cNear);
            // FS8 (3) the body's own chord for L_par (the within-step projection of the march): the moved body's vertical extent sU + sL
            // (FarShare's) and its width 2 rC (the set's mean chord), not the type's sheet constants; SampleDome takes the smaller of it and
            // the slab's chord (SlabChordM)
            float liftB = t.BillowAmp * eu * semiH;
            float semiLB = t.LowerShare * semiH, semiUB = semiH - semiLB;
            float dB = disp + (liftB - 0.5f * t.RimKnee * semiUB);
            BodyHeightM = Math.Max(Math.Max(semiUB + dB, 0f) + Math.Max(semiLB + dB, 0f), DomeMinM);
            BodyWidthM = 2f * rimM;
            if (stage)
            {
                LastQOverB = d;
                LastExcess = excess;
                LastDomeQ = qd;
                LastDisp = disp;
                LastFootLod = lod;
                Array.Copy(foot4, LastFoot, 4);
            }
            return c;
        }

        // The last product DomeShare's body (FS8 (3)): vertical extent and width (m), and its slab's union share, the genus's L_par in
        // SampleDome.
        internal float BodyHeightM, BodyWidthM, SlabUnion;
        // FS10 (4) per genus of the current SampleDome: the footprint read's modulation, lump and lod where the dome ran (else localOk false)
        private readonly float[] localM = new float[4], localA = new float[4], localLod = new float[4];
        private readonly bool[] localOk = new bool[4];

        // The body's chord along the unit ray (vx, vy, vz) (FieldType.ChordM's form with the body's own width and height).
        internal static float BodyChordM(float widthM, float heightM, float vx, float vy, float vz)
        {
            float h = (float)Math.Sqrt(vx * vx + vy * vy);
            float a = h / widthM, b = vz / heightM;
            return 1f / (float)Math.Sqrt(Math.Max(a * a + b * b, 1e-12f));
        }

        // FS7 (knob fs7form): the share of the FS7 dome, as DomeShare was on 2026-12-06 (twin of CloudFieldDomeFs7Form.cginc FieldDomeShareFs7F).
        internal float DomeShareFs7(FieldType t, float cover, float qx, float qy, float z, float w, float stepV, float hz, bool stage)
        {
            float bh = Math.Max(t.BandM, BandFootFactor * w), bv = Math.Max(t.BandM, VStepFactor * stepV);
            if (z < t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bv || z > t.TopM + 0.5f * bv)
                return 0f;
            float lod = FootLod(t, w);
            FootAt(t, qx, qy, w, foot4);
            float baseM, semiH, rimM, excess, qd, nh, nv;
            DomeFs7(t, cover, foot4, z, out baseM, out semiH, out rimM, out excess, out qd, out nh, out nv, w);
            shareBaseM = baseM;
            float beta = float.IsNaN(FarWeightOverride) ? FarWeight(w, Foot.TexelM / t.FootScale) : FarWeightOverride;
            float cNear = 0f, cFar = 0f, disp = 0f, d = 0f;
            float amp = t.BillowAmp * semiH, bound = amp * BillowBoundFs7(t, w);
            float bvDome = Math.Max(bv, BandFootFactor * w * hz);
            bool nearCheap = false;
            if (beta < 1f)
            {
                d = SurfaceDistanceFs7(qd, nh, nv, z, baseM, t.TopM, bound, bh, bvDome, bv);
                nearCheap = CheapTestOn && d < -0.5f;
            }
            if ((beta > 0f && bound > 0f) || (beta < 1f && !nearCheap))
                disp = BillowDispFs7(t, qx, qy, z, baseM, amp, w);
            if (beta < 1f)
            {
                if (!nearCheap)
                    d = SurfaceDistanceFs7(qd, nh, nv, z, baseM, t.TopM, disp, bh, bvDome, bv);
                float share = FieldType.Clamp01(d + 0.5f);
                cNear = share > 0f ? (float)Math.Pow(share, EdgePowerAt(t, w)) : 0f;
            }
            if (beta > 0f)
            {
                float v = Math.Max(Foot.VarianceAt(lod), FootprintField.VarianceMin);
                cFar = FarShareFs7(t, FootprintField.NormalQuantile(t.ThresholdCoverOf(cover, w)), foot4[0] * (float)Math.Sqrt(v), v, z, baseM, semiH, rimM, disp, bv, bvDome);
                if (!(beta < 1f)) d = cFar - 0.5f;
            }
            float c = cNear + beta * (cFar - cNear);
            if (stage)
            {
                LastQOverB = d;
                LastExcess = excess;
                LastDomeQ = qd;
                LastDisp = disp;
                LastFootLod = lod;
                Array.Copy(foot4, LastFoot, 4);
            }
            return c;
        }

        // The dome N's vertical overlap length. Its sections are NESTED within a footprint (the section at a higher z lies inside the one
        // below: the dome narrows upward, and the billows fade where shares are fractional), so steps of one column overlap maximally; a
        // long L_v (FieldColumnUnion.LvMaxM) gives that. 0 = the march's global L_v (a test switch).
        internal float OverlapLengthM = FieldColumnUnion.LvMaxM;

        // dw / dt of the march's footprint (m per m along the ray): the clear distance's bands are taken at w + ClearFootSlope ClearMaxM, the
        // largest footprint a march sample inside the clear distance can have (GPU: MarchFootprint(1)); 0 = the sample's own w.
        internal float ClearFootSlope;

        // THE DOME CEILING of type t (body metres above sea; DomeCeiling; re-derived for FS8 (2)): above it neither the near nor the far share
        // of t can be > 0 anywhere in a map cell whose cover lies in [fMin, fMax], at footprints <= w, steps of vertical extent stepV, rays
        // with |v_xy| = hz.
        //   Near: the erosion d <= 0 (BillowDisp) and RimShare(q_h + d, R, bn_n) > 0 only where q_h + d > -bn_n / 2, so only where the hull
        //     q_h = q + M_U > -bn / 2 (bn = sqrt(bh^2 + bvDome^2) >= nh bh + |nv| bvDome), i.e. q > -(M_U + bn / 2), M_U = BillowAmp
        //     ErosionUnit semiH. Above the widest section z_c the bare dome is DomeCeiling's ellipsoid in units of semiU (hv = (z - z_c) /
        //     semiU, rho = rC / semiU), so the share is 0 above z_c + semiU hv*(rho, beta), beta = M_U / semiU + bn / (2 semiU), M_U / semiU =
        //     BillowAmp ErosionUnit / (1 - LowerShare).
        //   Far: 0 above z_c + max(semiU + M_U + d - R / 2, 0) + bvDome / 2 <= z_c + semiU (1 + beta) <= z_c + semiU hv* (hv* >= 1 + beta).
        //   Bounds over the cell: base <= BaseM + 2.5 BaseLumpM; semiH <= sHi (topF at fMax and the largest lift, base at its lowest); semiH >=
        //   sLo (fMin, the smallest lift, base at its highest); semiU = (1 - LowerShare) semiH, z_c = base + (BillowAmp ErosionUnit +
        //   LowerShare) semiH; rC >= RimM(ThresholdCoverOf(fMin)) (RimM grows with f, the threshold cover is non-decreasing in f). Then
        //   z_top <= baseHi + (au + LowerShare) sHi + uHi B(rC_lo / uHi, au / (1 - LowerShare) + bn / (2 uLo)), au = BillowAmp ErosionUnit,
        //   uHi = (1 - LowerShare) sHi, uLo = (1 - LowerShare) sLo (B grows as rho falls and as beta grows). float.PositiveInfinity: no bound.
        //   FS9 (1): the modulation's local threshold lowers the rim's bound to rC >= BandM (CeilingCellOf); FS10 (1) restores uLo = (1 -
        //   LowerShare) sLo with the FS8 height law.
        internal float CeilingM(FieldType t, float fMin, float fMax, float w, float stepV, float hz)
        {
            if (Fs7DomeForm)
                return CeilingMFs7(t, fMin, fMax, w, stepV, hz);
            return CeilingFrom(t, CeilingCellOf(t, fMin, fMax), w, stepV, hz);
        }

        // FS9 (5b) THE CEILING'S PER-CELL PART: every term of CeilingM that depends on the map cell's covers [fMin, fMax] alone (the 13-level
        // ThresholdCoverOf(fMin), its quantile, RimM, the semi-axes), so that z_top = ZBase + UHi B(Rho, BetaC + bn / (2 ULo)) with only bn
        // per sample (the same float operations in the same order as CeilingM before the split: bit-identical).
        internal struct CeilingCell
        {
            internal float Rho, BetaC, ULo, ZBase, UHi, GQMin;
        }

        internal CeilingCell CeilingCellOf(FieldType t, float fMin, float fMax)
        {
            float baseLo = t.BaseM - LumpClamp * t.BaseLumpM, baseHi = t.BaseM + LumpClamp * t.BaseLumpM;
            float liftLo = 1f - t.TopGain, liftHi = 1f + t.TopGain;
            float inLo = t.TopMid + t.TopCoverGain * (fMin - 0.5f), inHi = t.TopMid + t.TopCoverGain * (fMax - 0.5f);
            float topHi = Math.Max(Math.Max(inLo * liftLo, inLo * liftHi), Math.Max(inHi * liftLo, inHi * liftHi));
            float topLo = Math.Min(Math.Min(inLo * liftLo, inLo * liftHi), Math.Min(inHi * liftLo, inHi * liftHi));
            topHi = Math.Max(t.TopLo, Math.Min(1f, topHi));
            topLo = Math.Max(t.TopLo, Math.Min(1f, topLo));
            float sHi = Math.Max(topHi * t.TopFill * (t.TopM - baseLo), DomeMinM);
            float sLo = Math.Max(topLo * t.TopFill * (t.TopM - baseHi), DomeMinM);
            // FS14: the size dome's bounds over S: the hull's lift at most at S = 1 (au = BillowAmp ErosionUnitAt(1), the largest scale sum),
            // the height down to the smallest set's (sLo). sHi keeps t.TopFill, which is NOT the largest TopFill(S) (review R6: ScaleSumAt is
            // smallest at S = 0.8, 1.308, so TopFill(0.8) > t.TopFill, ~+4 % semiH); the bound holds anyway: with the size dome rho_true = rC /
            // semiU = RimCapK = 1.25 >= 1, so B = 1 + beta and the true top is <= base + topF (TopM - base) + bn / 2 (TopFill(S) (1 + 2 BillowAmp
            // ErosionUnit(S)) = 1, free of S); the bound baseHi + sHi (1 + 2 au) + bn / 2 is >= that because (1 + 2 au) t.TopFill >= 1
            bool sized = SizeDomeOn;
            if (sized) sLo = Math.Max(Math.Min(sLo, SizeHeightM(t, 0f)), DomeMinM);
            float uHi = (1f - t.LowerShare) * sHi, au = t.BillowAmp * (sized ? ErosionUnitAt(1f) : ErosionUnit);
            // FS9 (1): the local threshold's modulation can lower the local cover anywhere in the cell (the blended modulation reaches
            // sqrt(3) GRange ModAmp; the rim's law is smallest near Phi^-1(CoverMin), below which its clamp CoverMin makes it grow again), so the
            // rim's lower bound is RimM's clamp BandM. FS10 (1): semiH is the TopShare height again (the FS9 relief law is withdrawn), so semiU
            // >= (1 - LowerShare) sLo as in FS8 (sLo at fMin, the smallest cluster lift, the base at its highest).
            float rLo = t.BandM;
            float uLo = Math.Min((1f - t.LowerShare) * sLo, uHi);
            return new CeilingCell
            {
                Rho = rLo / uHi, BetaC = au / (1f - t.LowerShare), ULo = uLo, ZBase = baseHi + (au + t.LowerShare) * sHi, UHi = uHi,
                // FS10 (4) the local ceiling's threshold part at fMin: ModScale Phi^-1(the smallest threshold cover over the levels)
                GQMin = FootprintField.ModScale * FootprintField.NormalQuantile(t.ThresholdCoverOf(fMin)),
            };
        }

        // The ceiling from a cell's part at footprint w, step extent stepV, ray |v_xy| = hz (twin CloudFieldDome.cginc FieldDomeCeiling).
        internal float CeilingFrom(FieldType t, CeilingCell cell, float w, float stepV, float hz)
        {
            float bh = Math.Max(t.BandM, BandFootFactor * w), bv = Math.Max(t.BandM, VStepFactor * stepV);
            float bvDome = Math.Max(bv, BandFootFactor * w * hz);
            float bn = (float)Math.Sqrt(bh * bh + bvDome * bvDome);
            float b = DomeCeiling.B(cell.Rho, cell.BetaC + 0.5f * bn / cell.ULo);
            return b >= DomeCeiling.None ? float.PositiveInfinity : cell.ZBase + cell.UHi * b;
        }

        // FS9 (5b) THE BAKED CEILING TABLE: the per-cell part for every pair of the map's 8-bit covers (fMin, fMax) = (i / 255, j / 255) per
        // type, CeilingCellOf at those covers (the GPU reads the same floats from _FsCeil, CeilingTexels; one Load pair replaces the 13-level
        // loop, the quantile and the exp per clear sample). The CPU clear distance reads the table the same way (CeilingCellBaked). Filled on
        // demand and refilled when an input of CeilingCellOf changed (tests change type parameters after Build).
        internal const int CeilingCoverSteps = 256;
        private CeilingCell[][] ceilingCells;
        private bool[][] ceilingFilled;
        private float[][] ceilingKey;
        private float[][] ceilingThreshold;
        private readonly float[] ceilingKeyNow = new float[16];

        private void CeilingKeyOf(FieldType t, float[] k)
        {
            k[0] = t.BaseM;
            k[1] = t.BaseLumpM;
            k[2] = t.TopGain;
            k[3] = t.TopMid;
            k[4] = t.TopCoverGain;
            k[5] = t.TopLo;
            k[6] = t.TopFill;
            k[7] = t.TopM;
            k[8] = t.LowerShare;
            k[9] = t.BillowAmp;
            k[10] = ErosionUnit;
            k[11] = t.SetChordM;
            k[12] = t.BandM;
            k[13] = t.RimMaxM;
            k[14] = t.ThresholdCoverOverride;
            k[15] = 0f;
        }

        private void EnsureCeilingTable(int ti)
        {
            if (ceilingCells == null)
            {
                ceilingCells = new CeilingCell[Types.Length][];
                ceilingFilled = new bool[Types.Length][];
                ceilingKey = new float[Types.Length][];
                ceilingThreshold = new float[Types.Length][];
            }
            FieldType t = Types[ti];
            CeilingKeyOf(t, ceilingKeyNow);
            bool same = ceilingCells[ti] != null && ReferenceEquals(ceilingThreshold[ti], t.ThresholdCover);
            for (int i = 0; same && i < ceilingKeyNow.Length; i++)
                same = ceilingKey[ti][i].Equals(ceilingKeyNow[i]);
            if (same) return;
            ceilingCells[ti] = new CeilingCell[CeilingCoverSteps * CeilingCoverSteps];
            ceilingFilled[ti] = new bool[CeilingCoverSteps * CeilingCoverSteps];
            ceilingKey[ti] = (float[])ceilingKeyNow.Clone();
            ceilingThreshold[ti] = t.ThresholdCover;
        }

        // The baked cell of type ti at the 8-bit covers (fMinB, fMaxB) (0 .. 255).
        internal CeilingCell CeilingCellBaked(int ti, int fMinB, int fMaxB)
        {
            EnsureCeilingTable(ti);
            int i = fMinB * CeilingCoverSteps + fMaxB;
            if (!ceilingFilled[ti][i])
            {
                ceilingCells[ti][i] = CeilingCellOf(Types[ti], fMinB / 255f, fMaxB / 255f);
                ceilingFilled[ti][i] = true;
            }
            return ceilingCells[ti][i];
        }

        // The map's 8-bit cover index of a decoded cover (b / 255 -> b).
        internal static int CoverByte(float f)
        {
            return Math.Max(0, Math.Min(CeilingCoverSteps - 1, (int)(f * 255f + 0.5f)));
        }

        // The whole table of every type as the GPU texture's texels (RGBAFloat, width 2 x 256, height 256 x types; row type x 256 + fMinB,
        // texel 2 fMaxB = (Rho, BetaC, ULo, ZBase), 2 fMaxB + 1 = (UHi, GQMin, 0, 0)).
        internal float[] CeilingTexels()
        {
            int n = CeilingCoverSteps, w = 2 * n;
            var texels = new float[4 * w * n * Types.Length];
            for (int ti = 0; ti < Types.Length; ti++)
                for (int a = 0; a < n; a++)
                    for (int b = 0; b < n; b++)
                    {
                        CeilingCell c = CeilingCellBaked(ti, a, b);
                        int o = 4 * ((ti * n + a) * w + 2 * b);
                        texels[o] = c.Rho;
                        texels[o + 1] = c.BetaC;
                        texels[o + 2] = c.ULo;
                        texels[o + 3] = c.ZBase;
                        texels[o + 4] = c.UHi;
                        texels[o + 5] = c.GQMin;
                    }
            return texels;
        }

        // ---------------------------------------------------------------- FS10 (4) THE LOCAL DOME CEILING
        //
        // The cell ceiling (CeilingCellOf) bounds the dome over a whole map cell for any modulation and lump (|m| up to sqrt(3) GRange): with
        // the FS9 modulation its rim bound is BandM and the bound lies above the layer for Cu (FS9 / FS10 runs: 0 finite bounds in 6000).
        // At a clear sample whose own footprint read is at hand (the dome ran for the genus: m = channel B, a = channel A at the sample's lod
        // lodS), the same bound is taken over a BALL of radius rM about the sample with the channels' world-space bounds
        // (FootprintField.ChannelSlope / ChannelLodUnit, the warp's gain LocalWarpGain): every point of the ball reads
        //   m in [m - dm, m + dm], dm = SlopeM rM LocalWarpGain + LodUnitM (2^ceil(lodS) + 2^ceil(lodHi)) (SlopeM = FootScale ChannelSlope(2))
        //   (a likewise), at any footprint up to wHi (lods <= lodHi), and its map cover in [fMin, fMax] (rM <= the cell edge distance). Then
        //   topF in [TopShare at (fMin, mLo), at (fMax, mHi)] (the cluster lift 1 + TopGain clamp(m / 2) is monotone in m), base in
        //   [BaseM + BaseLumpM clamp(aLo), .. clamp(aHi)], so sHi / sLo as in CeilingCellOf, and the rim rC = RimMOf(g_f) >= RimMOf(max(gLo,
        //   g(CoverMin))) with gLo = ModScale Phi^-1(f_T min at fMin) + ModAmp mLo (RimMOf grows with g_f above Phi^-1(CoverMin) and is
        //   smallest there): z_top <= ZBase + uHi B(rLo / uHi, au / (1 - LowerShare) + bn / (2 uLo)) as CeilingFrom. Above it neither share of
        //   the genus is > 0 in the ball (the far body lies inside the same hull, FS8 derivation above), so the ball of radius min(rM, z - z_top)
        //   is clear of it (an EXACT bound: no share skipped, stricter than the 1 / 255 tolerance). float.PositiveInfinity: no bound.
        // MEASURED 2026-12-07 (Fs10SkipTests): sound (TheClearDistanceHolds..., 227 304 checks, 0 violations) but NOT USABLE: the global
        // bounds are too loose (channel B: largest neighbouring texel step 0.47 over 4.7 m, blend-weight slope 29 per lattice unit: SlopeM
        // 0.29 per m, so over the 32 m ball m moves by about +-12 against its unit sd; finite bounds 1585 of 2000 at w 2 m, mean 39 m ABOVE
        // TopM against the samples' own tops 131 m below it); samples per ray ground_up 90.5 vs 91.9, others unchanged. So it is a CPU
        // MEASUREMENT SWITCH, off (default false), not in the product and not on the GPU; a usable bound needs local slope bounds (a max-mip
        // of the per-texel steps) or a world-space bake (FS10-REPORT 3).
        internal bool LocalCeilingOn;
        // the ball's largest radius (m; own value: the margins grow with it, a larger ball raises the bound). FS13 (1): a single-cloud length,
        // LocalCeilingRadiusRefM reference metres x the sheet's width factor (the footprint tile's PeriodM / PeriodRefM): 32 m at W-h.
        internal const float LocalCeilingRadiusRefM = 32f * 6371000f / 600000f;

        internal float LocalCeilingRadiusM { get { return LocalCeilingRadiusRefM * Foot.PeriodM / (float)FootprintField.PeriodRefM; } }

        // the warp's Lipschitz gain on q (1 + |grad of the warp displacement|): bilinear 1 km texels of the BA bytes, 2 WarpAmplitudeM x
        // sqrt(2) x the largest neighbouring byte difference / 255 / texel
        private float localWarpGain = float.NaN;

        internal float LocalWarpGain
        {
            get
            {
                if (float.IsNaN(localWarpGain))
                {
                    int maxD = 0;
                    for (int j = 0; j < Map.Ny; j++)
                        for (int i = 0; i < Map.Nx; i++)
                        {
                            int k = (j * Map.Nx + i) * 4;
                            for (int c = 2; c < 4; c++)
                            {
                                if (i + 1 < Map.Nx) maxD = Math.Max(maxD, Math.Abs(Map.Rgba[k + c] - Map.Rgba[k + 4 + c]));
                                if (j + 1 < Map.Ny) maxD = Math.Max(maxD, Math.Abs(Map.Rgba[k + c] - Map.Rgba[k + 4 * Map.Nx + c]));
                            }
                        }
                    float wa = Warp ? FieldWeatherMap.WarpAmplitudeM : 0f;
                    localWarpGain = 1f + 2f * wa * (float)Math.Sqrt(2.0) * maxD / 255f / Map.TexelM;
                }
                return localWarpGain;
            }
        }

        // The genus's constants of the local ceiling (the GPU's _FsLocalCeil[type]): x SlopeM, y SlopeA (per body metre: FootScale x the field
        // frame's slope), z LodUnitM, w LodUnitA.
        internal void LocalCeilingConstants(FieldType t, float[] out4)
        {
            out4[0] = t.FootScale * Foot.ChannelSlope(2);
            out4[1] = t.FootScale * Foot.ChannelSlope(3);
            out4[2] = Foot.ChannelLodUnit(2);
            out4[3] = Foot.ChannelLodUnit(3);
        }

        private readonly float[] localConst = new float[4];

        internal float LocalCeilingM(FieldType t, CeilingCell cell, float fMin, float fMax, float m, float a, float lodS, float rM, float wHi, float stepV, float hz)
        {
            LocalCeilingConstants(t, localConst);
            float lodHi = FootLod(t, wHi);
            float gain = rM * LocalWarpGain;
            float dm = localConst[0] * gain + localConst[2] * ((float)Math.Pow(2.0, Math.Ceiling(Math.Max(lodS, 0f))) + (float)Math.Pow(2.0, Math.Ceiling(Math.Max(lodHi, 0f))));
            float da = localConst[1] * gain + localConst[3] * ((float)Math.Pow(2.0, Math.Ceiling(Math.Max(lodS, 0f))) + (float)Math.Pow(2.0, Math.Ceiling(Math.Max(lodHi, 0f))));
            float mLo = m - dm, mHi = m + dm, aLo = a - da, aHi = a + da;
            float l0 = 1f + t.TopGain * Math.Max(-1f, Math.Min(1f, 0.5f * mLo)), l1 = 1f + t.TopGain * Math.Max(-1f, Math.Min(1f, 0.5f * mHi));
            float liftLo = Math.Min(l0, l1), liftHi = Math.Max(l0, l1);
            float inLo = t.TopMid + t.TopCoverGain * (fMin - 0.5f), inHi = t.TopMid + t.TopCoverGain * (fMax - 0.5f);
            float topHi = Math.Max(Math.Max(inLo * liftLo, inLo * liftHi), Math.Max(inHi * liftLo, inHi * liftHi));
            float topLo = Math.Min(Math.Min(inLo * liftLo, inLo * liftHi), Math.Min(inHi * liftLo, inHi * liftHi));
            topHi = Math.Max(t.TopLo, Math.Min(1f, topHi));
            topLo = Math.Max(t.TopLo, Math.Min(1f, topLo));
            float b0 = t.BaseM + t.BaseLumpM * Math.Max(-LumpClamp, Math.Min(LumpClamp, aLo)), b1 = t.BaseM + t.BaseLumpM * Math.Max(-LumpClamp, Math.Min(LumpClamp, aHi));
            float baseLo = Math.Min(b0, b1), baseHi = Math.Max(b0, b1);
            float sHi = Math.Max(topHi * t.TopFill * (t.TopM - baseLo), DomeMinM);
            float sLo = Math.Max(topLo * t.TopFill * (t.TopM - baseHi), DomeMinM);
            float uHi = (1f - t.LowerShare) * sHi, au = t.BillowAmp * ErosionUnit;
            float uLo = Math.Min((1f - t.LowerShare) * sLo, uHi);
            float gLo = Math.Max(cell.GQMin + FootprintField.ModAmp * mLo, LocalRimFloorG);
            float rLo = RimMOf(t, gLo);
            float bh = Math.Max(t.BandM, BandFootFactor * wHi), bv = Math.Max(t.BandM, VStepFactor * stepV);
            float bvDome = Math.Max(bv, BandFootFactor * wHi * hz);
            float bn = (float)Math.Sqrt(bh * bh + bvDome * bvDome);
            float b = DomeCeiling.B(rLo / uHi, au / (1f - t.LowerShare) + 0.5f * bn / uLo);
            return b >= DomeCeiling.None ? float.PositiveInfinity : baseHi + (au + t.LowerShare) * sHi + uHi * b;
        }

        // ---------------------------------------------------------------- FS11 (D) THE IN-LAYER SKIP FROM LOCAL RANGES (CPU measurement)
        //
        // At a clear sample, a ball of radius rM about the chart point p (inside the map cell: rM <= the edge distance) is clear of genus t's
        // NEAR share (the far weight 0 over the ball: wHi <= texel / (2 FootScale)) when
        //   (i) 2 rLo >= Dn and (ii) g_lo - gf_hi >= Dn FootScale G_hi,   Dn = (M_U,hi + bn_hi / 2) max(1, rHi / s_lo),
        // because outside the set (dm < 0) the dome's q = (1 - F) F / |grad F| + M_U <= M_U + dm min(1, s / rC) (F / |grad F| >= min(rC, s), F - 1
        // >= -dm / rC), the share is > 0 only where q + d > -bn / 2 with the erosion d <= 0, and dm = clamp(e / (G FootScale), -2 rC, rC) with e
        // = g_f - g; so e <= -Dn FootScale G_hi (G <= G_hi) and -2 rC <= -Dn give dm <= -Dn and no share. The ranges over the ball: the warp's
        // gain (LocalWarpGain) and FootScale map rM into the field frame; per tiling vertex within the ball's reach the texture rectangle at
        // levels 0 and 1 (the lods <= 0.58 of the near rule) from the max-mips (FootprintField.RangeLevel); the blend sum wn_k v_k with
        // sum wn_k^2 = 1 and wn_k >= 0 lies in [min_k lo_k, max_k hi_k] where all lo_k >= 0 (hi_k <= 0), else in [-|lo^-|_2, |hi^+|_2]; g =
        // g_raw / sqrt(V(lod)) at V's ends; G <= max_k G_k; g_f = ModScale Phi^-1(f_T) + ModAmp m at the cell's covers over every threshold level;
        // rC = RimMOf over [gf_lo, gf_hi] (smallest at LocalRimFloorG); the semi-heights from the cell (CeilingCellOf). Off by default (not in
        // the product, not on the GPU; FS11-REPORT 3 decides on the measured saving).
        internal bool InLayerSkipOn;
        internal static readonly float[] InLayerSkipRadiiM = { 200f, 128f, 64f, 32f, 16f, 8f };
        private readonly float[] range5 = new float[5];

        internal bool InLayerBallClear(FieldType t, float fMin, float fMax, CeilingCell cell, float px, float py, float rM, float wHi, float stepVHi, float hz)
        {
            // the near rule over the whole ball
            if (!(wHi * t.FootScale <= 0.5f * Foot.TexelM)) return false;
            float wa = Warp ? FieldWeatherMap.WarpAmplitudeM : 0f;
            Map.Sample(px, py, warp4);
            float qx = px + (2f * warp4[2] - 1f) * wa, qy = py + (2f * warp4[3] - 1f) * wa;
            float fx, fy;
            Rotate(qx, qy, RotFDeg, out fx, out fy);
            fx = fx * t.FootScale + t.FootOffsetX;
            fy = fy * t.FootScale + t.FootOffsetY;
            float rf = rM * LocalWarpGain * t.FootScale;
            float grid = Foot.GridM, u = fx / grid, v = fy / grid, ru = rf / grid;
            float s0 = (u + v) * SimplexF2;
            int ci = (int)Math.Floor(u + s0), cj = (int)Math.Floor(v + s0);
            float lowAll = float.MaxValue, highAll = float.MinValue, negSq = 0f, posSq = 0f, gHi = 0f;
            float mLowAll = float.MaxValue, mHighAll = float.MinValue, mNegSq = 0f, mPosSq = 0f;
            bool anyNeg = false, anyPos = false, mAnyNeg = false, mAnyPos = false;
            float reach = 0.70710678f + ru;
            int found = 0;
            for (int j = cj - 3; j <= cj + 3; j++)
                for (int i = ci - 3; i <= ci + 3; i++)
                {
                    float tt = (i + j) * SimplexG2, vx = i - tt, vy = j - tt;
                    float dx = u - vx, dy = v - vy;
                    if (dx * dx + dy * dy >= reach * reach) continue;
                    found++;
                    float lo = float.MaxValue, hi = float.MinValue, glo = float.MaxValue, mlo = float.MaxValue, mhi = float.MinValue;
                    float ox = FootprintField.VertexHash(i, j, 0u), oy = FootprintField.VertexHash(i, j, 1u);
                    for (int l = 0; l < FootprintField.RangeLevels; l++)
                    {
                        int n = Foot.LevelSize(l);
                        float cu = (fx / Foot.PeriodM + ox) * n - 0.5f, cv = (fy / Foot.PeriodM + oy) * n - 0.5f, rt = rf / Foot.PeriodM * n;
                        int x0 = (int)Math.Floor(cu - rt), x1 = (int)Math.Floor(cu + rt) + 1, y0 = (int)Math.Floor(cv - rt), y1 = (int)Math.Floor(cv + rt) + 1;
                        if (!Foot.RangeLevel(l, x0, x1, y0, y1, range5)) return false;
                        lo = Math.Min(lo, range5[0]);
                        hi = Math.Max(hi, range5[1]);
                        glo = Math.Min(glo, -range5[2]);
                        mlo = Math.Min(mlo, range5[3]);
                        mhi = Math.Max(mhi, range5[4]);
                    }
                    lowAll = Math.Min(lowAll, lo);
                    highAll = Math.Max(highAll, hi);
                    if (lo < 0f)
                    {
                        anyNeg = true;
                        negSq += lo * lo;
                    }
                    if (hi > 0f)
                    {
                        anyPos = true;
                        posSq += hi * hi;
                    }
                    gHi = Math.Max(gHi, -glo);
                    mLowAll = Math.Min(mLowAll, mlo);
                    mHighAll = Math.Max(mHighAll, mhi);
                    if (mlo < 0f)
                    {
                        mAnyNeg = true;
                        mNegSq += mlo * mlo;
                    }
                    if (mhi > 0f)
                    {
                        mAnyPos = true;
                        mPosSq += mhi * mhi;
                    }
                }
            if (found == 0) return false;
            float gRawLo = anyNeg ? -(float)Math.Sqrt(negSq) : lowAll;
            float mHi = mAnyPos ? (float)Math.Sqrt(mPosSq) : mHighAll, mLo = mAnyNeg ? -(float)Math.Sqrt(mNegSq) : mLowAll;
            // FS14 phase F (3): the modulation from its untiled texture (FootprintField.ReadMod; the near rule's lods read its level 0): its
            // value at the centre +- its slope bound over the ball
            if (Foot.ModMips != null)
            {
                float mc = Foot.ReadMod(fx, fy, 0f), md = Foot.ChannelSlope(2) * rf;
                mLo = mc - md;
                mHi = mc + md;
            }
            // g = g_raw / sqrt(V(lod)) over the near rule's lods [FootLod(w = 0), FootLod(wHi)] (V falls with the lod)
            float vHi = Math.Max(Foot.VarianceAt(0f), VarianceFloor), vLo = Math.Max(Foot.VarianceAt(FootReadLod(t, wHi)), VarianceFloor);
            float gLo = gRawLo >= 0f ? gRawLo / (float)Math.Sqrt(Math.Max(vHi, vLo)) : gRawLo / (float)Math.Sqrt(Math.Min(vHi, vLo));
            // the local threshold's range over the cell's covers and every threshold level
            float fTHi = 0f, fTLo = 1f;
            for (int lv = 0; lv < FieldType.ThresholdCoverLevels; lv++)
            {
                fTHi = Math.Max(fTHi, Math.Max(t.ThresholdCoverOf(fMax, FieldType.ThresholdLevelW(lv)), t.ThresholdCoverOf(fMin, FieldType.ThresholdLevelW(lv))));
                fTLo = Math.Min(fTLo, Math.Min(t.ThresholdCoverOf(fMax, FieldType.ThresholdLevelW(lv)), t.ThresholdCoverOf(fMin, FieldType.ThresholdLevelW(lv))));
            }
            float gfHi = LocalThreshold(fTHi, mHi), gfLo = LocalThreshold(fTLo, mLo);
            float rHi = Math.Max(RimMOf(t, gfLo), RimMOf(t, gfHi));
            float rLo = Math.Min(RimMOf(t, gfLo), RimMOf(t, gfHi));
            if (gfLo <= LocalRimFloorG && LocalRimFloorG <= gfHi) rLo = Math.Min(rLo, RimMOf(t, LocalRimFloorG));
            float sHi = cell.UHi / (1f - t.LowerShare), sLo = cell.ULo / (1f - t.LowerShare);
            float sMin = Math.Min(t.LowerShare, 1f - t.LowerShare) * sLo;
            float liftHi = t.BillowAmp * ErosionUnit * sHi;
            float bh = Math.Max(t.BandM, BandFootFactor * wHi), bv = Math.Max(t.BandM, VStepFactor * stepVHi);
            float bvDome = Math.Max(bv, BandFootFactor * wHi * hz);
            float bn = (float)Math.Sqrt(bh * bh + bvDome * bvDome);
            float dn = (liftHi + 0.5f * bn) * Math.Max(1f, rHi / Math.Max(sMin, 1e-3f));
            if (InLayerTerms != null)
            {
                InLayerTerms[0] = gLo;
                InLayerTerms[1] = gfHi;
                InLayerTerms[2] = gHi;
                InLayerTerms[3] = dn;
                InLayerTerms[4] = rLo;
                InLayerTerms[5] = rHi;
                InLayerTerms[6] = sMin;
                InLayerTerms[7] = liftHi;
                InLayerTerms[8] = bn;
                InLayerTerms[9] = found;
            }
            return 2f * rLo >= dn && gLo - gfHi >= dn * t.FootScale * gHi;
        }

        // FS11 (D) measurement: the last InLayerBallClear's terms (g_lo, gf_hi, G_hi, Dn, rLo, rHi, s_lo, M_U,hi, bn, vertices) when set
        internal float[] InLayerTerms;

        private const float VarianceFloor = FootprintField.VarianceMin;

        // Phi^-1(CoverMin): RimMOf's smallest value is at this local threshold (below it the cover clamp holds and exp(g^2 / 2) grows)
        internal static readonly float LocalRimFloorG = FootprintField.NormalQuantile(FootprintField.CoverMin);

        // FS7 (knob fs7form): the ceiling of the half ellipsoid with the additive billows |d| <= BillowAmp BillowBoundUnit semiH, as CeilingM
        // was on 2026-12-06: z_top <= baseHi + sHi B(rC_lo / sHi, A + bn / (2 sLo)).
        internal float CeilingMFs7(FieldType t, float fMin, float fMax, float w, float stepV, float hz)
        {
            float baseLo = t.BaseM - LumpClamp * t.BaseLumpM, baseHi = t.BaseM + LumpClamp * t.BaseLumpM;
            float liftLo = 1f - t.TopGain, liftHi = 1f + t.TopGain;
            float inLo = t.TopMid + t.TopCoverGain * (fMin - 0.5f), inHi = t.TopMid + t.TopCoverGain * (fMax - 0.5f);
            float topHi = Math.Max(Math.Max(inLo * liftLo, inLo * liftHi), Math.Max(inHi * liftLo, inHi * liftHi));
            float topLo = Math.Min(Math.Min(inLo * liftLo, inLo * liftHi), Math.Min(inHi * liftLo, inHi * liftHi));
            topHi = Math.Max(t.TopLo, Math.Min(1f, topHi));
            topLo = Math.Max(t.TopLo, Math.Min(1f, topLo));
            float sHi = Math.Max(topHi * t.TopFill * (t.TopM - baseLo), DomeMinM), sLo = Math.Max(topLo * t.TopFill * (t.TopM - baseHi), DomeMinM);
            float rLo = RimM(t, t.ThresholdCoverOf(fMin));
            float bh = Math.Max(t.BandM, BandFootFactor * w), bv = Math.Max(t.BandM, VStepFactor * stepV);
            float bvDome = Math.Max(bv, BandFootFactor * w * hz);
            float bn = (float)Math.Sqrt(bh * bh + bvDome * bvDome);
            float b = DomeCeiling.B(rLo / sHi, t.BillowAmp * BillowBoundUnit + 0.5f * bn / sLo);
            return b >= DomeCeiling.None ? float.PositiveInfinity : baseHi + sHi * b;
        }

        // FS11 (d) THE EMPTY CELL'S CLEAR DISTANCE: in a map cell without any cover (all four texels of every genus 0) the bilinear cover is 0
        // everywhere in the cell, at every height, so the ray is clear until it leaves the cell: FieldWeatherMap.CellExit along the ray's
        // horizontal chart velocity, the place frame's (vx, vy), within EmptyExitEps (the local frame's rotation against the place frame over
        // the chart distance from the place plus the skip itself, |p| + EmptyClearMaxM over the body radius, and the chart's scale 1 %),
        // capped at EmptyClearMaxM (FS10: the nearest edge over |v_xy|, capped at ClearMaxM 200 m: about 167 m per sample at grazing).
        // GPU twin CloudFieldDome.cginc FieldSampleDome's early-out. EmptyCellExitOn false: the FS10 rule (measurement).
        internal bool EmptyCellExitOn = true;
        internal const float EmptyClearMaxM = 10000f, EmptyExitScaleTol = 0.01f;
        // the empty-field measurement (the GPU's _FsMeasure.y = 1)
        internal bool MeasureEmpty;

        // GF1: the radius of the body the field is drawn on (the GPU's _MarchPlaceLat.z); the host sets its body's, the player and the tests
        // keep the home body's (StubPlace.HomeRadiusM, the stub's)
        internal double BodyRadiusM = StubPlace.HomeRadiusM;

        internal float EmptyExitEps(float px, float py)
        {
            return ((float)Math.Sqrt(px * px + py * py) + EmptyClearMaxM) / (float)BodyRadiusM + EmptyExitScaleTol;
        }

        internal float EmptyCellExitM(float px, float py, float vx, float vy)
        {
            return Map.CellExit(px, py, vx, vy, EmptyExitEps(px, py));
        }

        // FS19 (1) THE BAND DISPLACEMENT (the stand-in for P16's Advect(): wind x UT per type, in DOUBLE, reduced per read by
        // FieldAdvectPhase; the GPU gets the same floats, FieldScene.SetTime). ut 0: every phase 0, the static field.
        internal double AdvectionUt { get; private set; }

        // FS19 review (4) THE INPUT GUARD: a UT or displacement that is not finite or not below MaxAdvectAbs (m or s; the remainders are exact
        // to ~0.1 m up to it) is REJECTED: the phases keep the last finite state, the rejection is counted and logged (AdvectWarn, the first
        // AdvectWarnMax lines). A NaN in _FsAdv would reach FsAdvCell's (int2) cast and the march's texture coordinates (a recorded GPU
        // driver-reset cause, 11-17).
        internal const double MaxAdvectAbs = 1e15;
        internal const int AdvectWarnMax = 8;
        // the host's log line sink (FieldScene: the player's log; null: counted only)
        internal static Action<string> AdvectWarn;
        internal int AdvectRejects { get; private set; }

        private void RejectAdvection(string what)
        {
            AdvectRejects++;
            if (AdvectRejects <= AdvectWarnMax && AdvectWarn != null)
                AdvectWarn("DensityFieldSlice: " + what + " rejected (not finite or |value| >= " + MaxAdvectAbs.ToString("0e0", CultureInfo.InvariantCulture) + "); the last finite advection phases are kept");
        }

        private static bool AdvectFinite(double a)
        {
            return Math.Abs(a) < MaxAdvectAbs;
        }

        internal void SetAdvectionUt(double ut)
        {
            if (!ReduceAllAt(ut, "advection UT " + ut.ToString("R", CultureInfo.InvariantCulture)))
                return;
            AdvectionUt = ut;
            lastTimeS = 0f;
        }

        // Displacement per type directly (m; a measurement may set any D, e.g. a wrap test).
        internal void SetDisplacement(int type, double eastM, double northM)
        {
            if (!AdvectFinite(eastM) || !AdvectFinite(northM))
            {
                RejectAdvection("displacement (" + eastM.ToString("R", CultureInfo.InvariantCulture) + ", " + northM.ToString("R", CultureInfo.InvariantCulture) + ") m of type " + type);
                return;
            }
            lastTimeS = 0f;
            ReducePhases(Types[type], eastM, northM);
        }

        // Every type at ut: all displacements are checked before any phase changes (all or none).
        private bool ReduceAllAt(double ut, string what)
        {
            bool ok = AdvectFinite(ut);
            foreach (FieldType t in Types)
            {
                double de, dn;
                ChartDisplacement(t, ut, out de, out dn);
                ok &= AdvectFinite(de) && AdvectFinite(dn);
            }
            if (!ok)
            {
                RejectAdvection(what);
                return false;
            }
            foreach (FieldType t in Types)
            {
                double de, dn;
                ChartDisplacement(t, ut, out de, out dn);
                ReducePhases(t, de, dn);
            }
            return true;
        }

        // GF1 THE CHART'S ADVECTION (D-GF-1 F1 / F4; FieldChart): the band displacement in the chart's axes, D = R(chart) wind x UT + offset
        // per type. The host's follow sets the turn (the chart's axes against the geography at the anchor: x = c east + s north,
        // y = -s east + c north) and the offsets (the noise kept on the body at every chart move, the wind's turn kept continuous). Default:
        // no turn, no offset (D = wind x UT, bit for bit as before).
        internal double AdvectCos = 1.0, AdvectSin;
        internal double[] AdvectOffsetX, AdvectOffsetY;

        internal void ChartDisplacement(FieldType t, double ut, out double de, out double dn)
        {
            double we = t.WindEastMs * ut, wn = t.WindNorthMs * ut;
            if (AdvectSin == 0.0 && AdvectCos == 1.0)
            {
                de = we;
                dn = wn;
            }
            else
            {
                de = AdvectCos * we + AdvectSin * wn;
                dn = -AdvectSin * we + AdvectCos * wn;
            }
            if (AdvectOffsetX != null && t.Index < AdvectOffsetX.Length)
            {
                de += AdvectOffsetX[t.Index];
                dn += AdvectOffsetY[t.Index];
            }
        }

        private bool warpStillWarned;

        private void ReducePhases(FieldType t, double de, double dn)
        {
            double mp = Map != null ? Map.WarpPeriodM : 0.0;
            // FS19 review (5): a displaced field whose map warp is not periodic reads the warp undisplaced (WarpX / WarpY 0) while every other
            // read moves: the warp then stands still and the clouds flow through it. Logged once.
            if (Map != null && Warp && mp == 0.0 && (de != 0.0 || dn != 0.0) && !warpStillWarned)
            {
                warpStillWarned = true;
                if (AdvectWarn != null)
                    AdvectWarn("DensityFieldSlice: the map's warp is not periodic (WarpPeriodM 0); the warp read stays undisplaced while the field moves");
            }
            t.Phase.Reduce(this, t, de, dn, mp);
            t.PhaseB.Reduce(this, t, de + EvolveOriginE * (t.Index + 1), dn + EvolveOriginN * (t.Index + 1), mp);
        }

        // ---------------------------------------------------------------- FS19 (2) MEASUREMENT: THE TWO-PHASE EVOLUTION BLEND (P3-v4 2.6)
        //
        // Not in the product and not on the GPU (the evolution belongs to its package; this checks that the field's design does not block
        // it). Phase B is the same tile read at the band displacement + EvolveOrigin x (type + 1) (its own reduced phases, PhaseB), phase A
        // the product read; EvolveW is phase B's weight (w_A = 1 - EvolveW; P10's triangular weights over a phase). The heap-scale channels
        // blend as P3-v4 2.6 prescribes: g variance-preserving (w_A g_A + w_B g_B) / sqrt(w_A^2 + w_B^2) (stays N(0, 1), so the threshold
        // tables stay exact for g), the slope as the magnitude sqrt(w_A^2 G_A^2 + w_B^2 G_B^2) / sqrt(w_A^2 + w_B^2); the modulation m
        // (4-40 km, mesoscale, the base lump and local threshold) from phase A only. The size: EvolveSize. EvolveBillows: the erosion e of both
        // phases blended convexly (the far mean-erosion table stays exact), the early out off.
        internal enum EvolveSizeKind
        {
            ConvexA = 0,     // A = w_A A_A + w_B A_B (the tiling's convex rule)
            BlendS = 1,      // S_p = SizeShare(g_T, A_p) per phase, S = w_A S_A + w_B S_B
            VarianceA = 2,   // A about its mean, variance-preserving: AMean + (w_A (A_A - AMean) + w_B (A_B - AMean)) / sqrt(w_A^2 + w_B^2)
        }

        // MEASUREMENT-ONLY SWITCHES (FS19 review (6): kept for the evolution package's measurements; default OFF = the product; twin only,
        // no GPU twin; never set by a product path): EvolveW 0 disables FootEvolve, the BlendS size term and the BillowDisp recursion; PhaseB
        // is reduced on every advection update but read only when EvolveW > 0.
        internal static float EvolveW;
        internal static EvolveSizeKind EvolveSize = EvolveSizeKind.ConvexA;
        internal static bool EvolveBillows;
        internal const double EvolveOriginE = 52717.25, EvolveOriginN = -31049.75;
        // the last footprint read's phase-B size channel (EvolveSize BlendS)
        private float evoSizeB;
        private readonly float[] evoB = new float[4];
        private bool evoInBillow, evoBillowB;

        private void FootEvolve(FieldType t, float fx, float fy, float lod, float[] out4)
        {
            float wB = EvolveW, wA = 1f - wB;
            Foot.Read(fx, fy, lod, evoB, t.PhaseB);
            float n = 1f / (float)Math.Sqrt(wA * wA + wB * wB);
            out4[0] = (wA * out4[0] + wB * evoB[0]) * n;
            out4[1] = (float)Math.Sqrt(wA * wA * out4[1] * out4[1] + wB * wB * evoB[1] * evoB[1]) * n;
            evoSizeB = evoB[3];
            if (EvolveSize == EvolveSizeKind.ConvexA) out4[3] = wA * out4[3] + wB * evoB[3];
            else if (EvolveSize == EvolveSizeKind.VarianceA) out4[3] = Foot.AMean + (wA * (out4[3] - Foot.AMean) + wB * (evoB[3] - Foot.AMean)) * n;
        }

        // the legacy timeS argument of Sample (0 everywhere in the product paths): an extra time on top of AdvectionUt, reduced once per value
        private float lastTimeS;

        private void AdvectionTime(float timeS)
        {
            if (timeS == lastTimeS || (float.IsNaN(timeS) && float.IsNaN(lastTimeS))) return;
            // FS19 review (4): a non-finite extra time is rejected (counted once per value change)
            lastTimeS = timeS;
            ReduceAllAt(AdvectionUt + timeS, "advection time " + timeS.ToString("R", CultureInfo.InvariantCulture));
        }

        internal CoverageSample SampleDome(float px, float py, float pz, float wF, float delta, float vx, float vy, float vz, float timeS,
            out float clearM)
        {
            clearM = 0f;
            LastType = -1;
            LastUnionLvM = OverlapLengthM;
            LastBodyWidthM = NoBodyWidthM;
            float bodyC = 0f, bodyCW = 0f;
            for (int li = 0; li < localOk.Length; li++) localOk[li] = false;
            Map.Sample(px, py, map4);
            // GPF-1: the chain's covers, deltas and cell bounds (Weather), else the chart map's (also the knob fs7form: its GPU dome keeps the
            // chart map, CloudFieldDomeFs7Form.cginc)
            Chain.FieldChainRead src = Fs7DomeForm ? null : Weather;
            if (src != null)
            {
                src.Sample(px, py, wF, wx4);
                map4[0] = wx4[0];
                map4[1] = wx4[1];
            }
            float wa = Warp ? FieldWeatherMap.WarpAmplitudeM : 0f;
            float w = Math.Max(Math.Max(wF, 0.25f * delta), 1e-6f);
            float hz = (float)Math.Sqrt(vx * vx + vy * vy);
            float wv = Math.Min(wF, VerticalFilterMaxM);
            var q = new QueryResult();
            float cuMin, cuMax, scMin, scMax, edgeM;
            int bL0 = 0, bL1 = 0;
            if (src != null)
            {
                src.Bound(px, py, wF, wF + ClearFootSlope * EmptyClearMaxM, bHi2, bLo2, bDLo2, bDHi2, out edgeM, out bL0, out bL1);
                cuMin = bLo2[0];
                cuMax = bHi2[0];
                scMin = bLo2[1];
                scMax = bHi2[1];
            }
            else Map.CellBound(px, py, out cuMin, out cuMax, out scMin, out scMax, out edgeM);
            // the empty-field measurement (the GPU's _FsMeasure.y = 1: every map cover 0)
            if (MeasureEmpty)
            {
                cuMin = cuMax = scMin = scMax = 0f;
                map4[0] = map4[1] = 0f;
            }
            // FS10 (3) EARLY-OUT (twin of CloudFieldDome.cginc FieldSampleDome's): no genus in the cell, no cloud. FS11 (d): the clear distance
            // is the ray's EXIT from the empty cell (EmptyCellExitM), not the nearest edge over |v_xy| capped at ClearMaxM
            if (ForcedCover == null && !(Math.Max(cuMax, scMax) > 0f))
            {
                // (the knob fs7form's GPU dome keeps the FS10 rule)
                bool exit = EmptyCellExitOn && !Fs7DomeForm;
                float r0 = !exit ? edgeM / Math.Max(hz, 1e-3f)
                    : src != null ? src.CellExit(px, py, vx, vy, EmptyExitEps(px, py), edgeM, bL0, bL1) : EmptyCellExitM(px, py, vx, vy);
                clearM = r0 >= 0f && r0 < float.PositiveInfinity ? Math.Min(r0, exit ? EmptyClearMaxM : ClearMaxM) : 0f;
                clearM = Math.Max(clearM, LiftStepM(px, py, pz, vz, hz, w, bL1));
                return ProceduralQuery.Combine(new QueryResult(), 0f, 0f);
            }
            bool anyBound = false;
            // P17 THE VERTICAL MAP (Terrain.FieldVerticalMap; twin of FieldSampleDome's terrain read): the type frame height z_t = the terrain
            // transform's inverse of pz minus the type's base offset, both read bilinearly at the sample; below the real ground no density
            Terrain.FieldVerticalMap vm = Vertical;
            bool rock = false;
            float zEff = pz;
            if (vm != null)
            {
                vm.Sample(px, py, vert4);
                if (src != null)
                {
                    vert4[0] = wx4[2];
                    vert4[1] = wx4[3];
                    // GPF-1 item 4: h_eff and Delta from the terrain chain at the sample's level (twin FieldVertAt)
                    if (src.Ground != null)
                        src.Ground.Sample(src, px, py, wF, out vert4[Terrain.FieldVerticalMap.ChH], out vert4[Terrain.FieldVerticalMap.ChD]);
                }
                rock = WeatherState.TerrainTransform.Rock(pz, vert4[Terrain.FieldVerticalMap.ChH], vert4[Terrain.FieldVerticalMap.ChD]);
                zEff = WeatherState.TerrainTransform.Inverse(pz, vert4[Terrain.FieldVerticalMap.ChH], vert4[Terrain.FieldVerticalMap.ChD], vm.BlendDepthM);
            }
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
                // P17: the type frame's height and ground (pz and GroundM without the vertical map)
                float pzT = vm != null ? zEff - vert4[ti] : pz;
                float groundT = vm != null ? vert4[Terrain.FieldVerticalMap.ChH] - vert4[ti] : GroundM;
                float bv = Math.Max(t.BandM, VStepFactor * delta * Math.Abs(vz)), bl = LayerBandM(bv, w, hz);
                float lo = t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bl, hi = t.TopM + 0.5f * bl;
                if (!(cover > 0f) || rock)
                    continue;
                // FS19 (1) THE ADVECTED POSITION without the displacement: q = p + warp(p - D_warp); D enters every read as its reduced
                // phase (t.Phase, FieldAdvectPhase), never as a float wind x time (GPU twin CloudFieldDome.cginc FieldSampleDome)
                AdvectionTime(timeS);
                FieldAdvectPhase ph = t.Phase;
                Map.SampleWrap(px - ph.WarpX, py - ph.WarpY, warp4);
                float qx = px + (2f * warp4[2] - 1f) * wa, qy = py + (2f * warp4[3] - 1f) * wa;
                if (UseForcedQ)
                {
                    qx = ForcedQx;
                    qy = ForcedQy;
                }
                bool stage = LastType < 0;
                float c = DomeShare(t, cover, qx, qy, pzT, w, delta * Math.Abs(vz), hz, stage);
                if (stage && pzT >= lo && pzT <= hi)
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
                float fv = ProceduralQuery.VerticalFraction(pzT, shareBaseM - 0.5f * bv, t.TopM + 0.5f * bv, wv, groundT);
                var g = new GenusPart { Genus = ti, Kind = GenusKind.Sheet, Kappa = t.KappaPerM, CObj = 1f, CTex = c, R = 0f };
                g.KIn = t.KappaPerM * fv;
                // FS8 (3): the product dome's own body chord; the knob fs7form keeps the type's sheet chord
                g.LPar = Fs7DomeForm ? t.ChordM(vx, vy, vz) : Math.Min(BodyChordM(BodyWidthM, BodyHeightM, vx, vy, vz), SlabChordM(c, SlabUnion, delta));
                // GF-V8b: the body width with L_par's cover weights (ProceduralQuery.Combine); the knob fs7form keeps no cap (its GPU dome
                // sets none)
                if (!Fs7DomeForm)
                {
                    bodyC += c;
                    bodyCW += c * BodyWidthM;
                }
                if (q.Count == 0) q.P0 = g;
                else q.P1 = g;
                q.Count++;
            }
            if (bodyC > 0f) LastBodyWidthM = bodyCW / bodyC;
            CoverageSample x = ProceduralQuery.Combine(q, 0f, 0f);
            if (!(x.CVol > 0f))
            {
                // per type in the cell: the vertical distance to its slab [lo, top], top = min(TopM + band / 2, the dome ceiling of the cell's
                // covers at the largest footprint of the clear distance), band the layer test's (LayerBandM at that footprint); the ball is
                // clear of the type outside the slab
                float clear = float.PositiveInfinity;
                float wHi = w + ClearFootSlope * ClearMaxM;
                // P17: with the vertical map the type-frame slab [lo, hi] is carried to the real interval that holds it anywhere in the map
                // cell (TerrainTransform.SlabBound over the cell's four texels; twin TtSlabBound)
                if (vm != null) vm.CellRange(px, py, vLo4, vHi4, vDh2);
                // GPF-1 (twin FieldSampleDome): the deltas' ranges from the chain's cells, vDh = min(delta_t) - max(h_eff), the chart cell's
                // edge (where the terrain channels' ranges hold) bounds the ball
                if (vm != null && src != null)
                {
                    // GPF-1 item 4: with the terrain chain its ranges over the bound's chain cells (FieldChainBound's terrain; the chain
                    // cells' edge already in edgeM); else the chart cell's, whose edge then bounds the ball
                    if (src.Ground != null)
                    {
                        src.Ground.Range(src, px, py, bL0, bL1, tLo2, tHi2);
                        vLo4[Terrain.FieldVerticalMap.ChH] = tLo2[0];
                        vHi4[Terrain.FieldVerticalMap.ChH] = tHi2[0];
                        vLo4[Terrain.FieldVerticalMap.ChD] = tLo2[1];
                        vHi4[Terrain.FieldVerticalMap.ChD] = tHi2[1];
                    }
                    for (int ti = 0; ti < 2; ti++)
                    {
                        vLo4[ti] = Math.Min(bDLo2[ti], bDHi2[ti]);
                        vHi4[ti] = Math.Max(bDLo2[ti], bDHi2[ti]);
                        vDh2[ti] = bDLo2[ti] - vHi4[Terrain.FieldVerticalMap.ChH];
                    }
                    if (src.Ground == null)
                    {
                        float c0, c1, c2, c3, chartEdgeM;
                        Map.CellBound(px, py, out c0, out c1, out c2, out c3, out chartEdgeM);
                        edgeM = Math.Min(edgeM, chartEdgeM);
                    }
                }
                float topMax = float.MinValue, liftCell = 0f;
                for (int ti = 0; ti < Types.Length; ti++)
                {
                    FieldType t = Types[ti];
                    float fMin = ti == 0 ? cuMin : scMin, fMax = ti == 0 ? cuMax : scMax;
                    if (ForcedCover != null) fMin = fMax = ForcedCover[ti];
                    if (!(fMax > 0f))
                        continue;
                    float bv = Math.Max(t.BandM, VStepFactor * delta * Math.Abs(vz)), bl = LayerBandM(bv, wHi, hz);
                    float lo = t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bl, hi = t.TopM + 0.5f * bl;
                    // P17 fix round: the lifted cell step's top: the layer top without the dome ceiling (which holds at wHi only), its band at
                    // the footprint after EmptyClearMaxM, carried to the cell's real material top
                    if (vm != null) topMax = Math.Max(topMax, TypeMaterialTopM(ti, t, bv, lo, w, hz, vm));
                    // FS9 (5b): the map cell's ceiling part from the baked table (as the GPU's _FsCeil); a forced cover (tests) computes it
                    bool baked = !(Fs7DomeForm || ForcedCover != null);
                    CeilingCell cell = baked ? CeilingCellBaked(ti, CoverByte(fMin), CoverByte(fMax)) : CeilingCellOf(t, fMin, fMax);
                    float ceil = Fs7DomeForm ? CeilingM(t, fMin, fMax, wHi, delta * Math.Abs(vz), hz) : CeilingFrom(t, cell, wHi, delta * Math.Abs(vz), hz);
                    hi = Math.Min(hi, ceil);
                    // FS10 (4) the local ceiling over a ball of radius rL (inside the map cell) from the sample's own read
                    float hiL = float.PositiveInfinity, rL = 0f;
                    if (LocalCeilingOn && !Fs7DomeForm && localOk[ti])
                    {
                        rL = Math.Min(edgeM, LocalCeilingRadiusM);
                        hiL = LocalCeilingM(t, cell, fMin, fMax, localM[ti], localA[ti], localLod[ti], rL, wHi, delta * Math.Abs(vz), hz);
                    }
                    if (vm != null)
                    {
                        float rLo, rHi, dummy, rHiL;
                        vm.MaterialSlab(ti, vLo4, vHi4, vDh2, lo, hi, out rLo, out rHi);
                        if (!float.IsPositiveInfinity(hiL))
                        {
                            vm.MaterialSlab(ti, vLo4, vHi4, vDh2, lo, hiL, out dummy, out rHiL);
                            hiL = rHiL;
                        }
                        lo = rLo;
                        hi = rHi;
                    }
                    float ct = pz < lo ? lo - pz : (pz > hi ? pz - hi : (pz > hiL ? Math.Min(pz - hiL, rL) : 0f));
                    clear = Math.Min(clear, Math.Max(ct, 0f));
                }
                float r = anyBound ? Math.Min(clear, edgeM) : edgeM / Math.Max(hz, 1e-3f);
                // P17 fix round (P17-CHECK C1) ABOVE THE CELL'S MATERIAL in a lifted segment (above the flat shell top, so never on a sea
                // ray): along the ray down to the cell's highest material top (no dome ceiling, the band at the footprint after
                // EmptyClearMaxM) or to the
                // ray's exit from the map cell, at most EmptyClearMaxM (twin CloudFieldDome.cginc's lifted cell step)
                if (vm != null && LiftOn(vm) && anyBound && pz > LiftShellTopM && LiftCellStepOn)
                {
                    // a BALL (direction-free: the ray's v is the place frame's, not the local vertical far from the place): the height
                    // above the cell's material top and the distance to the cell's nearest edge
                    float rc = Math.Min(Math.Min(pz - topMax, edgeM), EmptyClearMaxM);
                    if (rc > ClearMaxM) liftCell = rc;
                }
                // FS11 (D) measurement: the largest clear ball from the local ranges (InLayerBallClear), every genus in the cell
                if (InLayerSkipOn && anyBound && ForcedCover == null && !Fs7DomeForm && vm == null)
                {
                    foreach (float rb in InLayerSkipRadiiM)
                    {
                        if (rb > Math.Min(edgeM, ClearMaxM) || !(rb > r)) continue;
                        float wHiB = w + ClearFootSlope * rb;
                        float stepVHi = Math.Max(Math.Max(delta, 4f * wHiB), 8f) * Math.Abs(vz);
                        bool ok = true;
                        for (int ti = 0; ok && ti < Types.Length; ti++)
                        {
                            float fMin = ti == 0 ? cuMin : scMin, fMax = ti == 0 ? cuMax : scMax;
                            if (!(fMax > 0f)) continue;
                            ok = InLayerBallClear(Types[ti], fMin, fMax, CeilingCellBaked(ti, CoverByte(fMin), CoverByte(fMax)), px, py, rb, wHiB, stepVHi, hz);
                        }
                        if (ok)
                        {
                            r = rb;
                            break;
                        }
                    }
                }
                clearM = r >= 0f && r < float.PositiveInfinity ? Math.Min(r, ClearMaxM) : 0f;
                clearM = Math.Max(clearM, Math.Max(liftCell, LiftStepM(px, py, pz, vz, hz, w, bL1)));
            }
            return x;
        }

        // S0 P17 fix round (P17-CHECK C1) THE STEP ABOVE THE LIFTED LAYER (twin CloudFieldDome.cginc FieldLiftStep): only where the march's
        // segment was extended above the flat shell (LiftShellTopM: the flat shell top the march sets; +infinity = never, every caller but the
        // march) and above the flat shell top + the lift max chain's block at the sample (no material of any type within the block's margin
        // of it below that height, FieldTerrainChain.BakeLift): the ray goes on until it can reach that height (descending) or has moved one lift tile
        // horizontally (|v_xy| + the chart's scale tolerance, as the empty cell's exit), at most EmptyClearMaxM. 0 otherwise. Along the ray,
        // as the empty cell's exit. Inside the flat shell (every sea ray) it is 0, so sea views march as before.
        internal float LiftShellTopM = float.PositiveInfinity;
        // MEASUREMENT (tests; the product leaves both on): the two lifted steps, the tile step (LiftStepM) and the cell step
        internal bool LiftTileStepOn = true, LiftCellStepOn = true;

        // GPF-1 item 4: with the terrain chain (Weather.Ground) the lift max chain's block at max(l1, LiftStepLevel), l1 the bound's last level
        // (twin FS_LIFT_STEP_LEVEL); the ball's horizontal part is the block's margin
        internal const int LiftStepLevel = 2;

        // whether a lift exists (GPF-1: only the lift max chain's; the vertical map's lift tiles are gone)
        private bool LiftOn(Terrain.FieldVerticalMap vm)
        {
            Chain.FieldTerrainChain g = Weather != null ? Weather.Ground : null;
            return vm != null && g != null && g.LiftMaxM > 0f;
        }

        // the lift holds the band at BandM; the footprint's band (at the footprint after EmptyClearMaxM) on top; a BALL (direction-free):
        // the height above that top and the block's margin
        internal float LiftStepM(float px, float py, float pz, float vz, float hz, float w, int l1 = 0)
        {
            Terrain.FieldVerticalMap vm = Vertical;
            Chain.FieldTerrainChain g = Weather != null ? Weather.Ground : null;
            if (vm == null || g == null || !(g.LiftMaxM > 0f) || !(pz > LiftShellTopM) || !LiftTileStepOn) return 0f;
            float mg;
            float lift = g.LiftBlock(Weather, px, py, Math.Max(l1, LiftStepLevel), out mg);
            float topC = LiftShellTopM + lift + 0.5f * BandFootFactor * (w + ClearFootSlope * EmptyClearMaxM) * hz;
            if (!(pz > topC)) return 0f;
            return Math.Min(Math.Min(pz - topC, mg), EmptyClearMaxM);
        }

        // P17 fix round THE LIFTED CELL STEP'S TOP of type ti (SampleDome; twin CloudFieldDome.cginc's topMax): the layer top without the dome
        // ceiling, its band at the footprint after EmptyClearMaxM, carried through the vertical map's cell ranges (vLo4 / vHi4 / vDh2, filled
        // by vm.CellRange for the sample's cell) to the cell's real material top. bv the sample's vertical band, lo the type's slab bottom.
        private float TypeMaterialTopM(int ti, FieldType t, float bv, float lo, float w, float hz, Terrain.FieldVerticalMap vm)
        {
            float hiLong = t.TopM + 0.5f * LayerBandM(bv, w + ClearFootSlope * EmptyClearMaxM, hz), mLo, mHi;
            vm.MaterialSlab(ti, vLo4, vHi4, vDh2, lo, hiLong, out mLo, out mHi);
            return mHi;
        }

        // TESTS (S0 P20 R3 descent fix, DESCENT-FIX-REPORT): the lifted cell step's topMax for a march sample at (px, py) with footprint wF, step
        // delta and local ray (vx, vy, vz), computed as SampleDome computes it (the map cell's covers, the vertical map's cell ranges, the
        // footprint after ClearMaxM for the slab bottom); float.MinValue where no type has cover in the cell; NaN without a vertical map.
        internal float CellMaterialTopM(float px, float py, float wF, float delta, float vx, float vy, float vz)
        {
            Terrain.FieldVerticalMap vm = Vertical;
            if (vm == null) return float.NaN;
            float w = Math.Max(Math.Max(wF, 0.25f * delta), 1e-6f);
            float hz = (float)Math.Sqrt(vx * vx + vy * vy);
            float cuMin, cuMax, scMin, scMax, edgeM;
            Map.CellBound(px, py, out cuMin, out cuMax, out scMin, out scMax, out edgeM);
            vm.CellRange(px, py, vLo4, vHi4, vDh2);
            float wHi = w + ClearFootSlope * ClearMaxM, topMax = float.MinValue;
            for (int ti = 0; ti < Types.Length; ti++)
            {
                FieldType t = Types[ti];
                if (!((ti == 0 ? cuMax : scMax) > 0f)) continue;
                float bv = Math.Max(t.BandM, VStepFactor * delta * Math.Abs(vz)), bl = LayerBandM(bv, wHi, hz);
                float lo = t.BaseM - LumpClamp * t.BaseLumpM - 0.5f * bl;
                topMax = Math.Max(topMax, TypeMaterialTopM(ti, t, bv, lo, w, hz, vm));
            }
            return topMax;
        }

        // ---------------------------------------------------------------- the FS5 N (knob fs5form; twin of the shader's FieldSample in MarchFs5)

        internal CoverageSample SampleHeapProfile(float px, float py, float pz, float wF, float delta, float vx, float vy, float vz, float timeS,
            out float clearM)
        {
            clearM = 0f;
            LastType = -1;
            LastUnionLvM = 0f;
            LastBodyWidthM = NoBodyWidthM;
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
                float rT = (budget - nA) / t.LipschitzA;
                // FS3 CLEAR-AIR GATE (S0-PLAN FS3 (3)): where the coarse part plus every bound stays below the lowest threshold the cell can ask
                // for (rT > 0), no fine value can reach t: c = 0 without the table (the GPU skips tile B and the table there)
                float c = 0f, er = 0f, er2 = 0f;
                if (cover > 0f && fv > 0f && f > 0f && !(rT > 0f))
                {
                    float xs = nBox / BoxSigma(amp, sigmaLodH, lodA, lodB);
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
