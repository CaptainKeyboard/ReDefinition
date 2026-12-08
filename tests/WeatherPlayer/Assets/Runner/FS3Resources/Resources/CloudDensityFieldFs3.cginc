// FROZEN FS3 COPY (player-only, for the reproducible scene fs3-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudDensityField.cginc
// as of the FS3 run (run 2, player build 2026-12-05 19:28, run 19:31-19:48), recovered from the session's edit history; changed: the
// include guard and the include paths (the shared march includes are read from the player's Linked copies; FS4's additions there
// default to FS3's behaviour). CPU twin: Runner/FS3/Fs3DensityFieldSlice.cs.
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

#ifndef REDEFINITION_CLOUD_DENSITY_FIELD_FS3_INCLUDED
#define REDEFINITION_CLOUD_DENSITY_FIELD_FS3_INCLUDED

#include "Assets/Linked/Resources/CloudMarchCore.cginc"
#include "Assets/Linked/Resources/FieldQueryProcedural.cginc"   // the tiles' bindings (_FqTileCoarse = tile A, _FqTileFine = tile B), moments, Combine

#define FS_TYPES 2
#define FS_SLICES 12
#define FS_QSTEPS 64
#define FS_COVERMAP 16
#define FS_LIGHT_MAX 8
#define FS_OCTAVES_MAX 8
#define FS_PI 3.14159265

Texture2D<float4> _FsMap;            // R cover Cu, G cover Sc, BA warp (UNorm, 2 x - 1)
Texture2D<float2> _FsHeap;           // FS2: R Cu heaps, G Sc domes (RG16 UNorm, mips)
Texture2D<float> _FsThreshold;       // (QSTEPS + 1) x (3 x types): rows type x 3 + {bottom, top, min}
Texture2DArray<float4> _FsCover;     // 64 x 64 x (types x slices): c, ER, ER2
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

static float g_fsClear;              // the clear distance of the last MarchQuery (MARCH_CLEAR_DISTANCE)
static float4 g_fsStage;             // stages of the first type with cover (Probe export): x = N_box / sigma, threshold, warped q.xy
static float g_lightT = -1e30;       // FS2 light reuse: where J was last computed along the ray, and that J
static float3 g_lightJ = 0.0;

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

float3 FieldCoverTable(int type, float x, float t, float s)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    float2 tr = type == 0 ? _FsCoverT.xy : _FsCoverT.zw;
    float v = saturate((t - tr.x) / (tr.y - tr.x));
    float4 r0 = _FsCoverRange[type * FS_SLICES + k0];
    float4 r1 = _FsCoverRange[type * FS_SLICES + k1];
    float3 a = _FsCover.SampleLevel(fs_linear_clamp_sampler, float3(saturate((x - r0.x) / (r0.y - r0.x)), v, type * FS_SLICES + k0), 0).xyz;
    float3 b = _FsCover.SampleLevel(fs_linear_clamp_sampler, float3(saturate((x - r1.x) / (r1.y - r1.x)), v, type * FS_SLICES + k1), 0).xyz;
    return lerp(a, b, sl - k0);
}

float FieldResidualBound(int type, float s)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    return max(_FsCoverRange[type * FS_SLICES + k0].z, _FsCoverRange[type * FS_SLICES + k1].z);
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
};

// FS3 heap lod bias by footprint (twin DensityFieldSlice.HeapLodBias)
float FieldHeapBias(float w)
{
    return clamp(log2(max(w, 1e-6) * _FsHeapBias.x), 0.0, _FsHeapBias.y);
}

// v: the ray's local direction (east, north, up); its horizontal part sets the along-ray heap extent (twin DensityFieldSlice.HeapRead).
FieldLods FieldLodsOf(float wF, float delta, float3 v)
{
    FieldLods l;
    float w = max(max(wF, 0.25 * delta), 1e-6);
    float hz = length(v.xy);
    l.lodA = clamp(log2(w * _FqTile.z), 0.0, _FqTileLevels.x);
    float along = _FsHeapInfo.w * delta * hz, bias = FieldHeapBias(w);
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
    l.slice = clamp(lb, 0.0, FS_SLICES - 1.0);
    l.wv = min(wF, _FqVertical.x);
    return l;
}

// ---------------------------------------------------------------- stochastic tiling of the heap texture (twin: DensityFieldSlice.HeapCentred)
// Triangle grid of FS_HEAP_GRID_M (simplex skew); each vertex reads the heap texture at its own hashed offset; the three reads are blended
// variance-preserving, sum w_k n_k / sqrt(sum w_k^2) on the centred values (Heitz and Neyret 2018); w = max(0, 0.5 - d^2)^4. The FS2 CPU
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

// The blended, centred heap channels (x Cu, y Sc) at the heap-frame position qh (metres).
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

// The COARSE part of N (heap texture, anisotropic two-tap read where l.tapM > 0, + tile A) of a type at q, z; pa = tile A's centred
// Perlin channel (the FS3 z jitter).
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
    float3 uvwA = float3(FieldRot(q, _FsRot.z, _FsRot.w), z) * _FsTileInfo.x;
    float2 a = _FqTileCoarse.SampleLevel(fs_trilinear_repeat_sampler, uvwA, l.lodA).zw * _FqScaleC.zw + _FqBiasC.zw - FieldQueryMeanC(l.lodA).zw;
    nA = dot(ampA.xy, h) + dot(ampA.zw, a);
    // the z jitter at a FIXED lod (twin DensityFieldSlice.JitterLod = 2), the same at every footprint
    pa = _FqTileCoarse.SampleLevel(fs_trilinear_repeat_sampler, uvwA, 2.0).w * _FqScaleC.w + _FqBiasC.w - FieldQueryMeanC(2.0).w;
}

// The FINE part (tile B; 0 at its top lod).
float FieldNoiseFine(int type, float2 q, float z, float zr, FieldLods l)
{
    if (!(l.lodB < _FsTileInfo.w)) return 0.0;
    float4 bB = _FsAmpBot[type * 2 + 1], tB = _FsAmpTop[type * 2 + 1];
    float4 ampB = sqrt(lerp(bB * bB, tB * tB, zr));
    float3 uvwB = float3(FieldRot(q, _FsRotB.x, _FsRotB.y), z) * _FsTileInfo.y;
    float4 nB4 = _FqTileFine.SampleLevel(fs_trilinear_repeat_sampler, uvwB, l.lodB) * _FqScaleF + _FqBiasF - FieldQueryMeanF(l.lodB);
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
    // FS3: profile and threshold at the jittered height
    float zp = saturate(zr + _FsProfile[type].w * pa);
    float f = FieldMapCover(type, cover) * FieldProfile(type, zp);
    // FS3 CLEAR-AIR GATE: the coarse part plus every bound below the cell's lowest threshold proves c = 0 at p; tile B and the cover
    // table are then skipped (twin DensityFieldSlice.Sample)
    float tMin = FieldThresholdMin(type, FieldMapCover(type, saturate(coverBound + _FsClear.x)));
    float r = (tMin - (nA + shp.w + FieldResidualBound(type, l.slice))) / max(shp.z, 1e-6);
    if (clearWanted)
    {
        float dz = (p.z < lay.x ? lay.x - p.z : (p.z > lay.y ? p.z - lay.y : 0.0)) - 0.5 * l.wv;
        rClear = max(max(r, 0.0), dz);
    }
    float3 k = 0.0;
    [branch]
    if (cover > 0.0 && fv > 0.0 && f > 0.0 && !(r > 0.0))
    {
        float th = FieldThreshold(type, zp, f);
        float nBox = nA + FieldNoiseFine(type, q, p.z, zr, l);
        float sg, sres;
        FieldSigma(type, zr, l, sg, sres);
        if (!staged)
        {
            g_fsStage = float4(nBox / sg, th, q);
            staged = true;
        }
        k = FieldCoverTable(type, nBox / sg, th, l.slice);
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

float4 FieldSample(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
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
            float zp = saturate(zr + _FsProfile[type].w * pa);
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
    if (wF > _FsHeapBias.z)
    {
        float total = 0.0, li = _FsPhase.y;
        for (int k = 0; k < FS_LIGHT_MAX; k++)
        {
            if (k >= steps) break;
            total += li;
            li *= growth;
        }
        steps = 1;
        len = max(total, 2.0 * wF);
    }
    [loop]
    for (int i = 0; i < FS_LIGHT_MAX; i++)
    {
        if (i >= steps || tau > 20.0) break;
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
    float3 J = _FsSunColour.rgb * (sum * powder + _FsLight2.z * mu0 * exp(-tau / max(_FsLight2.w, 1e-3)) / FS_PI)
        + _FsAmbient.rgb * lerp(_FsLight2.y, 1.0, zr);
    g_lightT = ts;
    g_lightJ = J;
    return J;
}

#define MARCH_J(x, ts, d, b) FieldStandInJ(x, ts, d, b)
#define MARCH_CLEAR_DISTANCE(ts, d, b) (g_fsClear)

#include "Assets/Linked/Resources/CloudMarchLoop.cginc"

#endif // REDEFINITION_CLOUD_DENSITY_FIELD_FS3_INCLUDED
