// FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudDensityField.cginc
// as of 2026-12-06 (the FS6 product state at the FS6 freeze, before FS7 changes the product); changed: the include guard, this header and
// the include paths (the shared march includes CloudMarchCore (with CoverageMarch), FieldQueryProcedural and CloudMarchLoop are read from
// the player's Linked copies, FS7 additions there must default to FS6's behaviour; the dome and light includes are the frozen
// CloudFieldDomeFs6.cginc and CloudFieldLightFs6.cginc beside this file). CPU twin: Runner/FS6/Fs6DensityFieldSlice.cs. FS7 changes the
// product code; the product shader is the unity file.
//
// S0 FS1 / FS2 CLOUD FIELD (S0-PLAN FS1, FS2; DECISIONS D-FIELD-1: ONE 3D density field, no cloud objects; FEATURE-PLAN F3 levers
// L-a / L-c). The field query, its empty-space bound and the STAND-IN LIGHT, plugged into P05's shared march (CloudMarchCore +
// CloudMarchLoop).
//
// FIELD (CPU twin src/Atmospheres/DensityField/DensityFieldSlice.cs, same arithmetic in float). Per sample p (chart metres), footprint w_f,
// step delta, ray v:
//   map (cover Cu, cover Sc, warp) at p;  per type present in the map cell: advected position a = p.xy - wind offset of the type's band,
//   warp read at a, q = a + warp;  FS2: the HEAP TEXTURE (2D RG16, 49.2 km period, rotated by H) at lod H from the along-ray footprint
//   max(w, 0.5 delta |v_xy|), tile A (3D, 1536 m, rotated by A; channels z, w) and tile B (3D, 96 m, rotated by B; skipped at its top lod)
//   at the footprint lods;  N_box = sum a_o(z_rel) n_o;  f = g(cover) x P(z_rel) (g: the projected-cover calibration, FS2);  t = Q(1 - f);
//   CoverTable at (N_box / sigma_box, t, slice);  k_in = kappa ER / c x the D3-P05 vertical box fraction;  FieldQueryCombine.
// EMPTY SPACE (MARCH_CLEAR_DISTANCE): per type in the map cell (t_min - (N_coarse + residual bound + B bound)) / L, capped at the map
//   cell's edge; no type in the cell: the distance to the cell edge along the ray. Capped (_FsClear.y), NaN-safe.
// STAND-IN LIGHT (labelled stand-in; F5 / P06 replace it): J = E_sun sum_{i < N} b^i HG(cos theta, c^i g) e^(-a^i tau_sun) x powder +
//   ambient; FS2 (FS1-CHECK rank 3): tau_sun from a DENSITY-ONLY light query (map, warp, heap texture and tile A at the light step's
//   footprint, threshold; no tile B, no cover table: density = kappa saturate(0.5 + (N_box - t) / (w_e + 2 sigma_res))), and J reused
//   along the ray within _FsLight2.x metres (light at a lower rate than the march). Octaves Wrenninge et al. 2013 (Oz), energy condition
//   Hillaire 2016; HG Henyey and Greenstein 1941; powder Schneider and Vos 2015 (blend law Claude's).
// FS3 (S0-PLAN FS3; FS2-CHECK 2a-2d): profile with a rounded underside and spread tops at a z_rel jittered by tile A's Perlin channel,
//   raised tile-A (3D) amplitudes, paraboloid heap domes (bake), an anisotropic two-tap heap read along the ray at grazing steps, a heap
//   lod bias growing with the footprint (far look), a clear-air gate before tile B and the cover table, a cheaper far light.
// Chart: P03's equirectangular chart about the stub place, with the intrinsic atan2.

#ifndef REDEFINITION_CLOUD_DENSITY_FIELD_FS6_INCLUDED
#define REDEFINITION_CLOUD_DENSITY_FIELD_FS6_INCLUDED

#include "Assets/Linked/Resources/CloudMarchCore.cginc"
#include "Assets/Linked/Resources/FieldQueryProcedural.cginc"   // the tiles' bindings (_FqTileCoarse = tile A, _FqTileFine = tile B), moments, Combine

#define FS_TYPES 2
#define FS_SLICES 24   // FS4 phase 1c: half-octave cover-table slices (twin CoverTable.Slices)
#define FS_QSTEPS 64
#define FS_COVERMAP 16
#define FS_LIGHT_MAX 8
#define FS_OCTAVES_MAX 8
#define FS_PI 3.14159265

Texture2D<float4> _FsMap;            // R cover Cu, G cover Sc, BA warp (UNorm, 2 x - 1)
Texture2D<float2> _FsHeap;           // FS2: R Cu heaps, G Sc domes (RG16 UNorm, mips)
Texture2D<float> _FsThreshold;       // (QSTEPS + 1) x (3 x types): rows type x 3 + {bottom, top, min}
Texture2DArray<float4> _FsCover;     // 64 x 64 x (types x slices x key bins): c, ER, ER2 (FS5 1c: the third key, _FsCoverKey)
SamplerState fs_linear_clamp_sampler;
SamplerState fs_point_clamp_sampler;
// TRILINEAR (mip blend): Unity's inline sampler "linear" is bilinear with the nearest mip (FS1 phase 2 parity finding).
SamplerState fs_trilinear_repeat_sampler;

float4 _FsMapRect;                   // x0, y0 (m), 1 / (nx texel), 1 / (ny texel)
float4 _FsMapInfo;                   // texel (m), nx, ny, warp amplitude (m)
float4 _FsTileInfo;                  // 1 / period A, 1 / period B, 1 / texel B, top lod B
float4 _FsHeapInfo;                  // 1 / period H, top lod H, 1 / texel H, along-ray footprint factor
float4 _FsRot;                       // cos H, sin H, cos A, sin A
float4 _FsRotB;                      // cos B, sin B, 0, 0
float4 _FsCoverT;                    // the t range of each type's table: x, y Cu min / max, z, w Sc min / max
float4 _FsCoverKey;                  // FS5 1c: x the table's key bins per (type, slice) (1 = no key), y key mode (1 z_rel, 2 span strength)
float4 _FsCoverRange[FS_TYPES * FS_SLICES];   // per type and slice: x N_box/sigma low, y high, z coarse residual bound, w 0
float4 _FsCoverMap[10];              // g(C) nodes: type t node i at t x 20 + i (17 nodes), packed in xyzw
float4 _FsLayer[FS_TYPES];           // base, top (m), kappa (1/m), profile plateau
float4 _FsAmpBot[FS_TYPES * 2];      // [type * 2] heap + tile A amplitudes (x, y heap; z, w tile A), [type * 2 + 1] tile B, layer bottom
float4 _FsAmpTop[FS_TYPES * 2];      // the same at the layer top
float4 _FsShape[FS_TYPES];           // width, depth (m; L_par chord), Lipschitz of the coarse part (1/m), B bound
float4 _FsKnee;                      // knee widths w_e of the types (x Cu, y Sc) for the density-only light query
float4 _FsWind[FS_TYPES];            // xy the band's advection offset (m) = wind x time (P16's Advect() stand-in), zw 0
float4 _FsClear;                     // x cover margin, y cap (m), z 1 = noise bound on, w 1 = map bound on
float4 _FsSun;                       // xyz sun direction in the place's local frame (east, north, up), w light-march steps (0 = flat J)
float4 _FsSunColour;                 // rgb sun irradiance (E_sun), w exposure of the display conversion
float4 _FsAmbient;                   // rgb ambient J at the layer top, w powder weight
float4 _FsMs;                        // octave a (extinction), b (contribution), c (eccentricity), octaves N
float4 _FsPhase;                     // x HG g, y first light step (m), z step growth factor, w 0
float4 _FsLight2;                    // FS2: x J reuse distance along the ray (m; 0 = every cloudy sample), y ambient bottom factor,
                                     // z diffuse multiple-scattering albedo A_ms, w its decay optical depth tau_ms
float4 _FsMeasure;                   // MEASUREMENT ONLY (R30): y = 1 empties the field; 0 in product
float4 _FsProfile[FS_TYPES];         // FS3: base value, rise (z_rel), top exponent, z jitter (x tile A's centred Perlin)
float4 _FsHeapBias;                  // FS3: x 1 / bias start footprint (m), y largest bias (lod), z far-light footprint (m), w 0
float4 _FsFar;                       // FS4 (1) one footprint-lod rule: x 1 = tile A carries the bias, y 1 = the z jitter at max(2, lod A)
float4 _FsForm[FS_TYPES];            // FS4 (7) near form: x ErodeLo, y ErodeHi (detail gate on heap / sigma; y <= x off), z tile A's z factor,
                                     // w 1 / HeapSigma (twin FieldType)
float4 _FsSpan[FS_TYPES];            // FS5 (8a) element span: x SpanTopDrop, y SpanBaseRise (both 0 = off, FS4's form), z 1 / SpanSigma, w SpanLod
#define FS_UNION_LEVELS 8            // FS5 1c: the union's map cover levels (twin FieldColumnUnion.CoverLevels; a multiple of 4)
float4 _FsUnionLv[FS_TYPES * FS_SLICES * FS_UNION_LEVELS / 4];   // FS5 (7): the union length per type, cover level and slice, float
                                     // i = (type x FS_UNION_LEVELS + c) x FS_SLICES + k packed in xyzw (twin FieldType.UnionLvM[c][k])
float4 _FsUnionCover[FS_UNION_LEVELS / 4 + 1];   // FS5 (7): the map cover levels of _FsUnionLv packed in xyzw (FieldColumnUnion.Covers);
                                     // [FS_UNION_LEVELS / 4].x 1 = per cover (0 = FS4's _FsCoverRange.w, one cover)
float4 _FsLight3;                    // FS5 (8c): x 1 = the sun march reaches the shell top (StandInLight.SunPathM), y the shell top (m), z the
                                     // longest sun path (m), w 1 = ambient through the cloud above (StandInLight.AmbientThrough); 0 = FS4's light

float4 _FsDetail[2];                 // FS5 (1c) eroding detail: [0] x, y tile A channels z, w gains, z 1 = additive (FS5's centred detail,
                                     // knob "additive"), w 0; [1] tile B's four gains (twin DensityFieldSlice.Detail / DetailGain)
                                     // FS6 (3): the heapshape knob and its edge band are removed

static float g_fsClear;              // the clear distance of the last MarchQuery (MARCH_CLEAR_DISTANCE)
static float g_fsLv;                 // FS4 (2): the vertical union length of the last FieldSample (MARCH_OVERLAP_LV)
static float g_fsSpanUZ = 0.5;       // FS5 1c: the span envelope's strength for FieldZp (g_fsSpanU stays the cover table's key)
static float g_fsSpanU = 0.5;        // FS5 (8a): the element strength u of the last FieldNoiseCoarse (FieldZp)
static float4 g_fsStage;             // stages of the first type with cover (Probe export): x = N_box / sigma, threshold, warped q.xy
static float g_lightT = -1e30;       // FS2 light reuse: where J was last computed along the ray, and that J
static float3 g_lightJ = 0.0;
// FS6 (8): which N FieldSample evaluates. A kernel sets g_fsForm to a LITERAL at its entry (March 0 = the FS6 dome N, MarchFs5 1 = the FS5 N
// of the knob fs5form), so the compiler keeps only that N in the kernel; -1 (kernels that do not set it, e.g. the light fill) reads
// _FsForm6.x at run time (1 = FS5 N).
float4 _FsForm6;                     // x 1 = the FS5 N (knob fs5form) for kernels without a literal form
static int g_fsForm = -1;

// ---------------------------------------------------------------- chart and helpers

float3 FieldChart(float t, float3 d, float b)
{
    float e = _MarchPlaceE.w + t * dot(d, _MarchPlaceE.xyz);
    float a = _MarchPlaceA.w + t * dot(d, _MarchPlaceA.xyz);
    float pz = _MarchPlaceP.w + t * dot(d, _MarchPlaceP.xyz);
    return float3(_MarchPlaceLat.y * atan2(e, a), _MarchPlaceLat.z * (atan2(pz, sqrt(a * a + e * e)) - _MarchPlaceLat.x), MarchAltitude(t, b));
}

float3 FieldLocalDir(float3 d)
{
    return float3(dot(d, _MarchPlaceE.xyz), dot(d, _MarchPlaceN.xyz), dot(d, _MarchPlaceU.xyz));
}

// The map read: ONE hardware bilinear read (FS3's FieldMap). FS6 (4): the FS5 (9) manual fp32 bilinear (4 Loads per read) is removed;
// parity emulates the hardware's 8-bit filter weights in the twin instead (DensityFieldSlice.SetFilterEmulation(8), FS5-CHECK 1).
float4 FieldMap(float2 xy)
{
    return _FsMap.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
}

// FS3 profile (twin FieldType.Profile): rounded underside BaseP0 -> 1 over [0, Rise] (smoothstep), 1 up to the plateau, then
// 1 - u^TopExponent to the top. _FsProfile[type] = (BaseP0, Rise, TopExponent, ZJitter); plateau = _FsLayer[type].w.
float FieldProfile(int type, float zRel)
{
    float4 pr = _FsProfile[type];
    float plateau = _FsLayer[type].w;
    if (zRel < 0.0 || zRel > 1.0) return 0.0;
    if (zRel < pr.y)
    {
        float s = zRel / pr.y;
        return pr.x + (1.0 - pr.x) * s * s * (3.0 - 2.0 * s);
    }
    if (zRel <= plateau) return 1.0;
    float u = (zRel - plateau) / max(1.0 - plateau, 1e-4);
    return max(0.0, 1.0 - pow(max(u, 0.0), pr.z));
}

float FieldCoverNode(int i)
{
    float4 v = _FsCoverMap[i >> 2];
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

// g(C): the projected-cover calibration (twin FieldType.MapCover).
float FieldMapCover(int type, float c)
{
    float x = saturate(c) * FS_COVERMAP;
    int i = min((int)x, FS_COVERMAP - 1);
    float w = x - i;
    float a = FieldCoverNode(type * 20 + i), b = FieldCoverNode(type * 20 + i + 1);
    return a + w * (b - a);
}

float FieldThreshold(int type, float zRel, float f)
{
    float2 uv = float2((saturate(f) * FS_QSTEPS + 0.5) / (FS_QSTEPS + 1), (type * 3.0 + saturate(zRel) + 0.5) / (3.0 * FS_TYPES));
    return _FsThreshold.SampleLevel(fs_linear_clamp_sampler, uv, 0);
}

float FieldThresholdMin(int type, float f)
{
    float2 uv = float2((saturate(f) * FS_QSTEPS + 0.5) / (FS_QSTEPS + 1), (type * 3.0 + 2.0 + 0.5) / (3.0 * FS_TYPES));
    return _FsThreshold.SampleLevel(fs_linear_clamp_sampler, uv, 0);
}

// FS5 1c: the table's third key of a sample (twin DensityFieldSlice.CoverKeyOf): z_rel (mode 1) or the span strength u of the last
// FieldNoiseCoarse (mode 2, g_fsSpanU); _FsCoverKey: x key bins (1 = no key, the FS4 layout), y mode.
float FieldCoverKey(float zr)
{
    return _FsCoverKey.y > 1.5 ? g_fsSpanU : saturate(zr);
}

// Array layer of (type, slice k, key bin b): (type x FS_SLICES + k) x key bins + b (twin CoverTable.Values[k][b]).
float3 FieldCoverRead(int type, int k, int b, float x, float v)
{
    float4 r = _FsCoverRange[type * FS_SLICES + k];
    float layer = (float)((type * FS_SLICES + k) * (int)_FsCoverKey.x + b);
    return _FsCover.SampleLevel(fs_linear_clamp_sampler, float3(saturate((x - r.x) / (r.y - r.x)), v, layer), 0).xyz;
}

// The read at (x, t, slice s, key): bilinear per array layer, the two slices around s mixed linearly, and (FS5 1c) the two key bins
// around the key (centres (b + 0.5) / bins; two more fetches) (twin CoverTable.Lookup).
float3 FieldCoverTable(int type, float x, float t, float s, float key)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    float2 tr = type == 0 ? _FsCoverT.xy : _FsCoverT.zw;
    float v = saturate((t - tr.x) / (tr.y - tr.x));
    int nb = max((int)_FsCoverKey.x, 1);
    float g = clamp(key * nb - 0.5, 0.0, nb - 1.0);
    int b0 = (int)floor(g);
    int b1 = min(b0 + 1, nb - 1);
    float3 a = FieldCoverRead(type, k0, b0, x, v);
    float3 b = FieldCoverRead(type, k1, b0, x, v);
    [branch]
    if (b1 != b0 && g - b0 > 0.0)
    {
        a = lerp(a, FieldCoverRead(type, k0, b1, x, v), g - b0);
        b = lerp(b, FieldCoverRead(type, k1, b1, x, v), g - b0);
    }
    return lerp(a, b, sl - k0);
}

// FS5 (7): one stored union length (float i of _FsUnionLv).
float FieldUnionNode(int i)
{
    float4 v = _FsUnionLv[i >> 2];
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

float FieldUnionCoverLevel(int c)
{
    float4 v = _FsUnionCover[c >> 2];
    int k = c & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

// The union length of cover level c at slice s (log-linear between slices; 0 where not set).
float FieldUnionLvLevel(int type, int c, float sl, int k0, int k1)
{
    int b0 = (type * FS_UNION_LEVELS + c) * FS_SLICES;
    float a = FieldUnionNode(b0 + k0), b = FieldUnionNode(b0 + k1);
    if (!(a > 0.0) || !(b > 0.0)) return a > 0.0 ? a : b;
    return exp(log(a) + (sl - k0) * (log(b) - log(a)));
}

// FS4 (2): the type's vertical union length at slice s (log-linear between slices; 0 = the global L_v). Twin FieldType.UnionLvAt.
// FS5 (7) (_FsUnionCover[FS_UNION_LEVELS / 4].x = 1): at the sample's map cover too, log-linear between the two cover levels around it
// (end levels held).
float FieldUnionLv(int type, float s, float cover)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    float a, b;
    if (_FsUnionCover[FS_UNION_LEVELS / 4].x > 0.5)
    {
        float c = clamp(cover, FieldUnionCoverLevel(0), FieldUnionCoverLevel(FS_UNION_LEVELS - 1));
        int c0 = 0;
        [unroll]
        for (int i = 1; i < FS_UNION_LEVELS - 1; i++)
            if (c > FieldUnionCoverLevel(i)) c0 = i;
        int c1 = c0 + 1;
        float l0 = FieldUnionCoverLevel(c0), l1 = FieldUnionCoverLevel(c1);
        a = FieldUnionLvLevel(type, c0, sl, k0, k1);
        b = FieldUnionLvLevel(type, c1, sl, k0, k1);
        if (!(a > 0.0) || !(b > 0.0)) return a > 0.0 ? a : (b > 0.0 ? b : _MarchOverlap.x);
        return exp(log(a) + saturate((c - l0) / max(l1 - l0, 1e-6)) * (log(b) - log(a)));
    }
    a = _FsCoverRange[type * FS_SLICES + k0].w;
    b = _FsCoverRange[type * FS_SLICES + k1].w;
    if (!(a > 0.0) || !(b > 0.0)) return a > 0.0 ? a : (b > 0.0 ? b : _MarchOverlap.x);
    return exp(log(a) + (sl - k0) * (log(b) - log(a)));
}

float FieldResidualBound(int type, float s)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    return max(_FsCoverRange[type * FS_SLICES + k0].z, _FsCoverRange[type * FS_SLICES + k1].z);
}

// FS5 (1c): tile A's two detail channels (centred) as they enter N: -g max(0, -v) <= 0 (the detail erodes), or v under the additive knob.
float2 FieldDetail2(float2 v)
{
    return _FsDetail[0].z > 0.5 ? v : -_FsDetail[0].xy * max(0.0, -v);
}

float2 FieldRot(float2 q, float c, float s)
{
    return float2(c * q.x - s * q.y, s * q.x + c * q.y);
}

// ---------------------------------------------------------------- one type

struct FieldLods
{
    float lodH, lodA, lodB, slice, wv;
    float tapM, sigmaH;   // FS3: anisotropic heap read (two taps +-tapM along dir; 0 = one read), the heap lod of sigma_box
    float2 dir;           // the ray's unit horizontal direction (local chart)
    float w;              // FS4: the footprint max(w_F, delta / 4)
};

// The far lod bias by footprint (twin DensityFieldSlice.FarLodBias): FS3's growth max(0, log2(w / 30 m)) plus the Nyquist factor.
float FieldHeapBias(float w)
{
    // FS5 (5): the Nyquist factor CONTINUOUS FROM THE TEXEL SCALE (FS4 ramped log2 k in over 30-60 m and gave 0 below 30 m):
    // nyq = max(0, log2(k w / texel)) - max(0, log2(w / texel)), texel = the heap's 12 m (= tile A's): 0 for w <= texel / k, log2 k from
    // w = texel on (_FsHeapBias.w = log2 k; 0 = FS3's rule; _FsHeapInfo.z = 1 / texel)
    float ww = max(w, 1e-6);
    float o = log2(ww * _FsHeapBias.x);
    float lt = log2(ww * _FsHeapInfo.z);
    float nyq = max(0.0, lt + _FsHeapBias.w) - max(0.0, lt);
    return clamp(max(o, 0.0) + nyq, 0.0, _FsHeapBias.y);
}

// v: the ray's local direction (east, north, up); its horizontal part sets the along-ray heap extent (twin DensityFieldSlice.HeapRead).
FieldLods FieldLodsOf(float wF, float delta, float3 v)
{
    FieldLods l;
    float w = max(max(wF, 0.25 * delta), 1e-6);
    l.w = w;
    float hz = length(v.xy);
    float bias = FieldHeapBias(w);
    // FS4 (1): tile A by the same footprint rule as the heap (twin DensityFieldSlice.LodA)
    l.lodA = clamp(log2(w * _FqTile.z) + (_FsFar.x > 0.5 ? bias : 0.0), 0.0, _FqTileLevels.x);
    float along = _FsHeapInfo.w * delta * hz;
    l.dir = hz > 1e-6 ? v.xy / max(hz, 1e-6) : float2(0.0, 0.0);
    float wC = max(wF, 1e-6);   // the cross-ray (screen) footprint; w already holds delta / 4
    if (along > 2.0 * wC)
    {
        l.lodH = min(_FsHeapInfo.y, clamp(log2(max(wC, 0.5 * along) * _FsHeapInfo.z), 0.0, _FsHeapInfo.y) + bias);
        l.tapM = 0.25 * along;
        l.sigmaH = min(_FsHeapInfo.y, l.lodH + 0.5);
    }
    else
    {
        l.lodH = min(_FsHeapInfo.y, clamp(log2(max(w, along) * _FsHeapInfo.z), 0.0, _FsHeapInfo.y) + bias);
        l.tapM = 0.0;
        l.sigmaH = l.lodH;
    }
    float lb = log2(w * _FsTileInfo.z);
    l.lodB = clamp(lb, 0.0, _FqTileLevels.y);
    l.slice = clamp(2.0 * lb, 0.0, FS_SLICES - 1.0);   // half-octave slices (twin CoverTable.SliceOf)
    l.wv = min(wF, _FqVertical.x);
    return l;
}

// ---------------------------------------------------------------- stochastic tiling of the heap texture (twin: DensityFieldSlice.HeapCentred)
// Triangle grid of FS_HEAP_GRID_M (simplex skew); each vertex reads the heap texture at its own hashed offset; the three reads are blended
// variance-preserving, sum w_k n_k / sqrt(sum w_k^2) (Heitz and Neyret 2018) on the centred values; w = max(0, 0.5 - d^2)^4. The FS2 CPU
// re-gate found the 49 km period at the orbit footprints without it (FS2-REPORT 4b).
#define FS_HEAP_GRID_M 16000.0
#define FS_HEAP_GRID_SEED 0x48475244u

uint FsLowBias32(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

float FsHeapVertexHash(int i, int j, uint k)
{
    uint h = FsLowBias32(((uint)i * 0x85ebca6bu) ^ FsLowBias32(((uint)j * 0xc2b2ae35u) ^ k ^ FS_HEAP_GRID_SEED));
    return (float)(h >> 8) * (1.0 / 16777216.0);
}

// max(0, 0.5 - d^2)^4 (twin: DensityFieldSlice.Falloff)
float FsFalloff(float2 d)
{
    float a = max(0.5 - dot(d, d), 0.0);
    a *= a;
    return a * a;
}

// FS5 (2) SINGLE-LEVEL VARIANCE-PRESERVING READ (FS3's FieldHeap; the FS4 histogram-preserving blend is reverted: no visible gain, +13 %
// of recon_9, a two-level split with LUTs, 89 MB, 462 s compile, FS4-CHECK 2a / 5 (2)): per vertex ONE trilinear SampleLevel of the raw
// heap texture (R16G16 UNorm since FS6 (4), box mips) at lodH, decoded and centred, sum w_k h_k (3 fetches per read).
float2 FieldHeap(float2 qh, float lodH)
{
    const float F2 = 0.36602540378, G2 = 0.21132486540;
    float2 u = qh / FS_HEAP_GRID_M;
    float s = (u.x + u.y) * F2;
    float2 ij = floor(u + s);
    float t = (ij.x + ij.y) * G2;
    float2 d0 = u - (ij - t);
    float2 o1 = d0.x > d0.y ? float2(1.0, 0.0) : float2(0.0, 1.0);
    float2 d1 = d0 - o1 + G2;
    float2 d2 = d0 - 1.0 + 2.0 * G2;
    float3 w = float3(FsFalloff(d0), FsFalloff(d1), FsFalloff(d2));
    w *= rsqrt(max(dot(w, w), 1e-30));
    float2 mean = FieldQueryMeanC(lodH).xy;
    float2 sum = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float wk = k == 0 ? w.x : (k == 1 ? w.y : w.z);
        if (wk > 0.0)
        {
            int2 iv = (int2)(ij + (k == 0 ? float2(0.0, 0.0) : (k == 1 ? o1 : float2(1.0, 1.0))));
            float2 off = float2(FsHeapVertexHash(iv.x, iv.y, 0u), FsHeapVertexHash(iv.x, iv.y, 1u));
            float2 hk = _FsHeap.SampleLevel(fs_trilinear_repeat_sampler, qh * _FsHeapInfo.x + off, lodH) * _FqScaleC.xy + _FqBiasC.xy - mean;
            sum += wk * hk;
        }
    }
    return sum;
}

// The COARSE part of N of a type at q, z (the march query and the light query): the heap texture (anisotropic two-tap read where
// l.tapM > 0), the element span's heap read, tile A through the detail gate and the z jitter's Perlin read pa (tile A's centred Perlin
// channel). FS6 (2): one stage again (the FS5 heap / detail stage split and its per-lane early-out are removed, FS5-CHECK 2b).
void FieldNoiseCoarse(int type, float2 q, float z, float zr, FieldLods l, out float nA, out float pa)
{
    float4 bA = _FsAmpBot[type * 2], tA = _FsAmpTop[type * 2];
    float4 ampA = sqrt(lerp(bA * bA, tA * tA, zr));
    float2 qh = FieldRot(q, _FsRot.x, _FsRot.y);
    float2 h;
    [branch]
    if (l.tapM > 0.0)
    {
        float2 o = FieldRot(l.dir * l.tapM, _FsRot.x, _FsRot.y);
        h = 0.5 * (FieldHeap(qh + o, l.lodH) + FieldHeap(qh - o, l.lodH));
    }
    else h = FieldHeap(qh, l.lodH);
    float hp = dot(ampA.xy, h);
    // FS5 (8a): the element strength u for FieldZp: the heap channels with the TOP amplitudes at max(SpanLod, lod H), one isotropic read
    // (twin DensityFieldSlice.SpanZ / FieldType.SpanStrength)
    g_fsSpanU = 0.5;
    g_fsSpanUZ = 0.5;
    float4 sp = _FsSpan[type];
    [branch]
    if (sp.x > 0.0 || sp.y > 0.0)
    {
        // the main read already is that read where it is isotropic at lod H >= SpanLod (far samples, the light query): no fetch
        float2 hs = (l.tapM > 0.0 || l.lodH < sp.w) ? FieldHeap(qh, min(_FsHeapInfo.y, max(sp.w, l.lodH))) : h;
        float hv = dot(tA.xy, hs);
        float su = saturate((hv * sp.z + 1.0) * 0.5);
        g_fsSpanU = su * su * (3.0 - 2.0 * su);
        // FS5 1c span envelope (twin DensityFieldSlice.SpanZ): coarser than SpanLod the profile height takes the span of hs + K x the
        // sub-footprint spread sqrt(sum amp^2 (V(SpanLod) - V(lodS))), V(l) = V(0) - residual(l); u above stays the table key
        float lodS = min(_FsHeapInfo.y, max(sp.w, l.lodH));
        g_fsSpanUZ = g_fsSpanU;
        if (_FsCoverKey.z > 0.0 && lodS > sp.w)
        {
            float2 dv = FieldQueryResidualC(lodS).xy - FieldQueryResidualC(sp.w).xy;
            float se = saturate(((hv + _FsCoverKey.z * sqrt(max(dot(tA.xy * tA.xy, dv), 0.0))) * sp.z + 1.0) * 0.5);
            g_fsSpanUZ = se * se * (3.0 - 2.0 * se);
        }
    }
    // FS4 (7): tile A's z factor and the detail gate on the heap part (twin DensityFieldSlice.N / FieldType.DetailGate)
    float4 form = _FsForm[type];
    float3 uvwA = float3(FieldRot(q, _FsRot.z, _FsRot.w), z * form.z) * _FsTileInfo.x;
    float2 a = FieldDetail2(_FqTileCoarse.SampleLevel(fs_trilinear_repeat_sampler, uvwA, l.lodA).zw * _FqScaleC.zw + _FqBiasC.zw
        - FieldQueryMeanC(l.lodA).zw);
    float gate = 1.0;
    if (form.y > form.x)
    {
        float s = saturate((hp * form.w - form.x) / (form.y - form.x));
        gate = s * s * (3.0 - 2.0 * s);
    }
    nA = hp + gate * dot(ampA.zw, a);
    // the z jitter at lod 2 (FS3), or at max(2, lod A) under the FS4 rule (twin DensityFieldSlice.JitterLodOf)
    float lodJ = _FsFar.y > 0.5 ? max(2.0, l.lodA) : 2.0;
    pa = _FqTileCoarse.SampleLevel(fs_trilinear_repeat_sampler, uvwA, lodJ).w * _FqScaleC.w + _FqBiasC.w - FieldQueryMeanC(lodJ).w;
    // FS4 phase 1d: no variance gain on the footprint-lod jitter (twin DensityFieldSlice.N)
}

// FS5 (8a): the element-span height z_s of type t: z_rel remapped to the element's span [b, h] (u = g_fsSpanUZ of the last heap stage);
// outside [0, 1] the profile is 0. Span off: z_rel. Twin DensityFieldSlice.SpanZ.
float FieldZs(int type, float zr)
{
    float4 sp = _FsSpan[type];
    float zs = zr;
    if (sp.x > 0.0 || sp.y > 0.0)
    {
        float v = 1.0 - g_fsSpanUZ;   // FS5 1c: the envelope strength (= g_fsSpanU at fine footprints)
        float b = sp.y * v, h = 1.0 - sp.x * v;
        zs = (zr - b) / max(h - b, 0.05);
    }
    return zs;
}

// The profile height: z_s with the FS3 jitter (outside the span it stays outside [0, 1]). Span off: saturate(z_rel + jitter) as FS3 / FS4.
float FieldZpOf(int type, float zs, float pa)
{
    return (zs < 0.0 || zs > 1.0) ? zs : saturate(zs + _FsProfile[type].w * pa);
}

float FieldZp(int type, float zr, float pa)
{
    return FieldZpOf(type, FieldZs(type, zr), pa);
}

// The FINE part (tile B; 0 at its top lod).
float FieldNoiseFine(int type, float2 q, float z, float zr, FieldLods l)
{
    if (!(l.lodB < _FsTileInfo.w)) return 0.0;
    float4 bB = _FsAmpBot[type * 2 + 1], tB = _FsAmpTop[type * 2 + 1];
    float4 ampB = sqrt(lerp(bB * bB, tB * tB, zr));
    float3 uvwB = float3(FieldRot(q, _FsRotB.x, _FsRotB.y), z) * _FsTileInfo.y;
    float4 nB4 = _FqTileFine.SampleLevel(fs_trilinear_repeat_sampler, uvwB, l.lodB) * _FqScaleF + _FqBiasF - FieldQueryMeanF(l.lodB);
    nB4 = _FsDetail[0].z > 0.5 ? nB4 : -_FsDetail[1] * max(0.0, -nB4);
    return dot(ampB, nB4);
}

// sigma_box (heap at l.sigmaH) and the residual std.
void FieldSigma(int type, float zr, FieldLods l, out float sg, out float sres)
{
    float4 bA = _FsAmpBot[type * 2], tA = _FsAmpTop[type * 2];
    float4 bB = _FsAmpBot[type * 2 + 1], tB = _FsAmpTop[type * 2 + 1];
    float4 ampA = sqrt(lerp(bA * bA, tA * tA, zr));
    float4 ampB = sqrt(lerp(bB * bB, tB * tB, zr));
    float4 resH = FieldQueryResidualC(l.sigmaH), resA = FieldQueryResidualC(l.lodA), resB = FieldQueryResidualF(l.lodB);
    float4 vC = float4(_FqVarC[0].xy - resH.xy, _FqVarC[0].zw - resA.zw);
    float var = dot(ampA * ampA, vC) + dot(ampB * ampB, _FqVarF[0] - resB);
    sg = sqrt(max(var, 1e-12));
    float res = dot(ampA * ampA, float4(resH.xy, resA.zw)) + dot(ampB * ampB, resB);
    sres = sqrt(max(res, 0.0));
}

// The type's part of the I2 sample and its clear distance (m, 3D).
FqPart FieldType(int type, float3 p, float3 v, float cover, float coverBound, FieldLods l, bool clearWanted, inout bool staged,
    out float rClear)
{
    float4 lay = _FsLayer[type];
    float4 shp = _FsShape[type];
    rClear = 0.0;
    float zr = saturate((clamp(p.z, lay.x, lay.y) - lay.x) / max(lay.y - lay.x, 1e-3));
    float fv = FieldQueryVerticalFraction(p.z, lay.x, lay.y, l.wv, _FqVertical.y);
    float2 adv = p.xy - _FsWind[type].xy;
    float4 wm = FieldMap(adv);
    float2 q = adv + (wm.zw * 2.0 - 1.0) * _FsMapInfo.w;
    float nA, pa;
    FieldNoiseCoarse(type, q, p.z, zr, l, nA, pa);
    float cg = FieldMapCover(type, cover);
    float gBound = FieldMapCover(type, saturate(coverBound + _FsClear.x));
    float tMin = FieldThresholdMin(type, gBound);
    float budget = tMin - (shp.w + FieldResidualBound(type, l.slice));
    float lip = max(shp.z, 1e-6);
    // FS3: profile and threshold at the jittered height; FS5 (8a) in the element's span
    float zp = FieldZp(type, zr, pa);
    float f = cg * FieldProfile(type, zp);
    // FS3 CLEAR-AIR GATE: the coarse part plus every bound below the cell's lowest threshold proves c = 0 at p; tile B and the cover
    // table are then skipped (twin DensityFieldSlice.Sample)
    float r = (budget - nA) / lip;
    if (clearWanted)
    {
        float dz = (p.z < lay.x ? lay.x - p.z : (p.z > lay.y ? p.z - lay.y : 0.0)) - 0.5 * l.wv;
        rClear = max(max(r, 0.0), dz);
    }
    float3 k = 0.0;
    [branch]
    if (cover > 0.0 && fv > 0.0 && f > 0.0 && !(r > 0.0))
    {
        // FS6 (2): sigma_box only where the gate does not fire (FS3's order)
        float sg, sres;
        FieldSigma(type, zr, l, sg, sres);
        float th = FieldThreshold(type, zp, f);
        float nFine = FieldNoiseFine(type, q, p.z, zr, l);
        float nBox = nA + nFine;
        if (!staged)
        {
            g_fsStage = float4(nBox / sg, th, q);
            staged = true;
        }
        k = FieldCoverTable(type, nBox / sg, th, l.slice, FieldCoverKey(zr));
    }
    FqPart part = (FqPart)0;
    part.kind = FQ_KIND_SHEET;
    part.kappa = lay.z;
    part.cObj = 1.0;
    part.cTex = k.x;
    part.kIn = (k.x > 1e-6 ? lay.z * k.y / k.x : lay.z) * fv;
    part.r = (k.x > 1e-6 && k.y > 1e-6) ? max(0.0, k.z * k.x / (k.y * k.y) - 1.0) : 0.0;
    float hh = length(v.xy);
    float2 ab = float2(hh / shp.x, v.z / shp.y);
    part.lPar = rsqrt(max(dot(ab, ab), 1e-12));
    return part;
}

// ---------------------------------------------------------------- the sample

// FS6: the FS5 N (knob fs5form; twin DensityFieldSlice.SampleFs5)
float4 FieldSampleFs5(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
    clearM = 0.0;
    float4 m = FieldMap(p.xy);
    float keep = _FsMeasure.y > 0.5 ? 0.0 : 1.0;
    m.xy *= keep;
    FieldLods l = FieldLodsOf(wF, delta, v);
    FqResult q;
    q.count = 0;
    q.p0 = (FqPart)0;
    q.p1 = (FqPart)0;
    float clear = 1e30;
    bool anyBound = false, staged = false;
    float2 bound = float2(m.x, m.y);
    float edge = 0.0;
    float lvCover = 0.0;
    g_fsLv = _MarchOverlap.x;
    if (clearWanted)
    {
        float2 g = (p.xy - _FsMapRect.xy) / _FsMapInfo.x - 0.5;
        float2 i0 = floor(g);
        float2 uv = (i0 + 1.0) / _FsMapInfo.yz;
        float4 cu = _FsMap.GatherRed(fs_point_clamp_sampler, uv);
        float4 sc = _FsMap.GatherGreen(fs_point_clamp_sampler, uv);
        bound = float2(max(max(cu.x, cu.y), max(cu.z, cu.w)), max(max(sc.x, sc.y), max(sc.z, sc.w))) * keep;
        float2 fr = g - i0;
        edge = _FsMapInfo.x * min(min(fr.x, 1.0 - fr.x), min(fr.y, 1.0 - fr.y));
    }
    [unroll]
    for (int type = 0; type < FS_TYPES; type++)
    {
        float cover = type == 0 ? m.x : m.y;
        float cb = type == 0 ? bound.x : bound.y;
        if (cb > 0.0)
        {
            anyBound = true;
            float r;
            FqPart part = FieldType(type, p, v, cover, cb, l, clearWanted, staged, r);
            clear = min(clear, r);
            if (part.cTex > 0.0)
            {
                if (q.count == 0) q.p0 = part;
                else q.p1 = part;
                q.count += 1;
                // FS4 (2): the union length of the type with the larger cover (twin DensityFieldSlice.LastUnionLvM)
                if (part.cTex > lvCover)
                {
                    lvCover = part.cTex;
                    g_fsLv = FieldUnionLv(type, l.slice, cover);   // FS5 (7): at the sample's map cover
                }
            }
        }
    }
    float4 s = FieldQueryCombine(q, 0.0, 0.0);
    if (clearWanted && !(s.x > 0.0))
    {
        float r = 0.0;
        if (anyBound) r = _FsClear.z > 0.5 ? min(clear, edge) : 0.0;
        else if (_FsClear.w > 0.5) r = edge / max(length(v.xy), 1e-3);
        clearM = (r >= 0.0 && r < 1e29) ? min(r, _FsClear.y) : 0.0;
    }
    return s;
}

// FS6 (8): the dome N (CloudFieldDome.cginc; frozen: CloudFieldDomeFs6.cginc)
#include "CloudFieldDomeFs6.cginc"

// THE DENSITY ENTRY POINT (the march query, the probes, the light): the FS6 dome N, or the FS5 N under the knob fs5form (g_fsForm, set
// per kernel; -1 = _FsForm6.x at run time). Returns (c_vol, k_in, r, L_par) as FieldQueryCombine; the signature is stable.
float4 FieldSample(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
    bool fs5 = g_fsForm < 0 ? (_FsForm6.x > 0.5) : (g_fsForm > 0);
    float4 s;
    [branch]
    if (fs5) s = FieldSampleFs5(p, wF, delta, v, clearWanted, clearM);
    else s = FieldSampleN6(p, wF, delta, v, clearWanted, clearM);
    return s;
}

// FS2 DENSITY-ONLY light query: mean extinction at p for a footprint w (no tile B, no cover table, no clear bound).
float FieldLightExtinction(float3 p, float w)
{
    float4 m = FieldMap(p.xy);
    float keep = _FsMeasure.y > 0.5 ? 0.0 : 1.0;
    FieldLods l = FieldLodsOf(w, 0.0, float3(0.0, 0.0, 1.0));
    float ext = 0.0;
    [unroll]
    for (int type = 0; type < FS_TYPES; type++)
    {
        float cover = (type == 0 ? m.x : m.y) * keep;
        float4 lay = _FsLayer[type];
        if (cover > 0.0 && p.z >= lay.x && p.z <= lay.y)
        {
            float zr = saturate((p.z - lay.x) / max(lay.y - lay.x, 1e-3));
            float2 adv = p.xy - _FsWind[type].xy;
            float4 wm = FieldMap(adv);
            float2 q = adv + (wm.zw * 2.0 - 1.0) * _FsMapInfo.w;
            float nA, pa, sg, sres;
            FieldNoiseCoarse(type, q, p.z, zr, l, nA, pa);
            FieldSigma(type, zr, l, sg, sres);
            float zp = FieldZp(type, zr, pa);
            float f = FieldMapCover(type, cover) * FieldProfile(type, zp);
            float th = FieldThreshold(type, zp, f);
            float we = type == 0 ? _FsKnee.x : _FsKnee.y;
            ext += lay.z * saturate(0.5 + (nA - th) / (we + 2.0 * sres));
        }
    }
    return ext;
}

// ---------------------------------------------------------------- the march hooks

CoverageSample MarchQuery(float t, float3 d, float b, float delta, out bool any)
{
    float3 p = FieldChart(t, d, b);
    float wF = MarchFootprint(t);
    float3 v = FieldLocalDir(d);
    float clearM;
    float4 s = FieldSample(p, wF, delta, v, true, clearM);
    g_fsClear = clearM;
    CoverageSample x;
    x.cVol = s.x;
    x.k = s.y;
    x.r = s.z;
    x.lPar = max(s.w, COVERAGE_MARCH_TINY_LENGTH);
    x.omega0 = _MarchLight.w;
    any = s.x > 0.0;
    return x;
}

float FieldHG(float cosTheta, float g)
{
    float dd = 1.0 + g * g - 2.0 * g * cosTheta;
    return (1.0 - g * g) / (4.0 * FS_PI * dd * sqrt(max(dd, 1e-8)));
}

// STAND-IN light J of a cloudy sample (twin StandInLight.Sun + ambient); FS2: density-only light march, J reused within _FsLight2.x.
float3 FieldStandInJ(CoverageSample x, float ts, float3 d, float b)
{
    int steps = (int)_FsSun.w;
    if (steps <= 0) return _MarchLight.xyz;
    float wF = MarchFootprint(ts);
    // FS3 CHEAPER FAR LIGHT (S0-PLAN FS3 (3); FS2-CHECK 4): J reused within max(reuse, 2 w) along the ray; beyond the far-light footprint
    // (_FsHeapBias.z) ONE light step covering the near steps' total length (or 2 w, if longer)
    if (abs(ts - g_lightT) <= max(_FsLight2.x, 2.0 * wF)) return g_lightJ;
    float3 p = FieldChart(ts, d, b);
    float3 v = FieldLocalDir(d);
    float3 sun = _FsSun.xyz;
    float tau = 0.0, s = 0.0, len = _FsPhase.y;
    float growth = max(_FsPhase.z, 1.0);
    float total = 0.0, li = _FsPhase.y;
    for (int k = 0; k < FS_LIGHT_MAX; k++)
    {
        if (k >= steps) break;
        total += li;
        li *= growth;
    }
    // FS5 (8c) SUN PATH THROUGH THE LAYER (_FsLight3.x = 1; twin StandInLight.SunPathM): the march reaches the shell top along the sun,
    // path = clamp((z_top - z) / max(mu0, 0.1), FS2's total, _FsLight3.z); the near march's LAST step is lengthened to the path's end, the
    // far one-step light covers it. FS2-FS4: 6 + 18 + 54 = 78 m, short of the 103 m deck.
    float path = total;
    if (_FsLight3.x > 0.5) path = clamp((_FsLight3.y - p.z) / max(_FsSun.z, 0.1), total, max(_FsLight3.z, total));
    if (wF > _FsHeapBias.z)
    {
        steps = 1;
        len = max(path, 2.0 * wF);
    }
    [loop]
    for (int i = 0; i < FS_LIGHT_MAX; i++)
    {
        if (i >= steps || tau > 20.0) break;
        if (i == steps - 1) len = max(len, path - s);
        float3 pl = p + sun * (s + 0.5 * len);
        float ext = FieldLightExtinction(pl, max(wF, 0.5 * len));
        if (ext == ext) tau += ext * len;   // NaN guard
        s += len;
        len *= growth;
    }
    float cosT = dot(v, sun);
    float sum = 0.0, bi = 1.0, ai = 1.0, ci = 1.0;
    int oct = (int)_FsMs.w;
    [unroll]
    for (int o = 0; o < FS_OCTAVES_MAX; o++)
    {
        if (o < oct) sum += bi * FieldHG(cosT, ci * _FsPhase.x) * exp(-ai * tau);
        bi *= _FsMs.y;
        ai *= _FsMs.x;
        ci *= _FsMs.z;
    }
    float powder = 1.0 - _FsAmbient.w * 0.5 * (1.0 - cosT) * exp(-2.0 * tau);
    float zr = saturate((p.z - _FsLayer[0].x) / max(max(_FsLayer[0].y, _FsLayer[1].y) - _FsLayer[0].x, 1e-3));
    // FS2 DIFFUSE MULTIPLE-SCATTERING TERM (stand-in, Claude): a thick cloud reflects about A_ms of E mu0 / pi isotropically (the octaves
    // alone gave ~0.14 linear in backscatter from above, FS1's "too grey"); it decays inward with tau_sun / tau_ms.
    float mu0 = max(_FsSun.z, 0.05);
    // FS5 (8c) AMBIENT THROUGH THE CLOUD ABOVE (_FsLight3.w = 1; twin StandInLight.AmbientThrough): instead of the height ramp, the sky
    // light reaching the sample falls with the cloud's vertical optical depth above it, tau_v = tau_sun max(mu0, 0.1), as
    // 1 / (1 + 0.75 (1 - g) tau_v) (stand-in, the two-stream form of a non-absorbing slab's diffuse transmission)
    float amb = lerp(_FsLight2.y, 1.0, zr);
    if (_FsLight3.w > 0.5) amb = 1.0 / (1.0 + 0.75 * (1.0 - _FsPhase.x) * tau * max(_FsSun.z, 0.1));
    float3 J = _FsSunColour.rgb * (sum * powder + _FsLight2.z * mu0 * exp(-tau / max(_FsLight2.w, 1e-3)) / FS_PI)
        + _FsAmbient.rgb * amb;
    g_lightT = ts;
    g_lightJ = J;
    return J;
}

// FS6 (7): the field light (CloudFieldLight.cginc; frozen: CloudFieldLightFs6.cginc); its mode 0 is FieldStandInJ above (the FS5 light,
// knob lightfs5)
#include "CloudFieldLightFs6.cginc"
#define MARCH_J(x, ts, d, b) FieldLightJ(x, ts, d, b)
#define MARCH_CLEAR_DISTANCE(ts, d, b) (g_fsClear)
#define MARCH_OVERLAP_LV (g_fsLv)

#include "Assets/Linked/Resources/CloudMarchLoop.cginc"

#endif // REDEFINITION_CLOUD_DENSITY_FIELD_FS6_INCLUDED
