// CLOUD DENSITY FIELD (DECISIONS D-FIELD-1: ONE 3D density field, no cloud objects). The field query, its clear distance and the field
// light, plugged into the shared coverage march (CloudMarchCore.cginc + CloudMarchLoop.cginc). CPU twin
// src/Atmospheres/DensityField/DensityFieldSlice.cs (same arithmetic in float).
// The density N is the dome N of CloudFieldDome.cginc; the light is CloudFieldLight.cginc. A kernel that defines FS_FIELD_FS5 (the form
// knob fs5form, a test asset of the weather player) evaluates the FS5 N of CloudFieldFs5.cginc instead, one that defines FS_DOME_FS7FORM
// (the form knob fs7form) the FS7 dome N of CloudFieldDomeFs7Form.cginc; those includes are not part of the product shaders.
// Chart: the equirectangular chart about the stub place, with the intrinsic atan2.

#ifndef REDEFINITION_CLOUD_DENSITY_FIELD_INCLUDED
#define REDEFINITION_CLOUD_DENSITY_FIELD_INCLUDED

#include "CloudMarchCore.cginc"
#include "FieldQueryProcedural.cginc"   // FqPart, FieldQueryCombine, the vertical box fraction (and the tiles' bindings the FS5 N reads)
#include "I1Shared.cginc"               // S0 P17: the terrain transform (TtInverse, TtForward, TtRock, TtSlabBound)

#define FS_TYPES 2
#define FS_PI 3.14159265

Texture2D<float4> _FsMap;            // R cover Cu, G cover Sc, BA warp (UNorm, 2 x - 1)
SamplerState fs_linear_clamp_sampler;
SamplerState fs_point_clamp_sampler;
// TRILINEAR (mip blend): Unity's inline sampler "linear" is bilinear with the nearest mip.
SamplerState fs_trilinear_repeat_sampler;

float4 _FsMapRect;                   // x0, y0 (m), 1 / (nx texel), 1 / (ny texel)
float4 _FsMapInfo;                   // texel (m), nx, ny, warp amplitude (m)
float4 _FsLayer[FS_TYPES];           // base, top (m), kappa (1/m), w the FS5 N's profile plateau
float4 _FsShape[FS_TYPES];           // width, depth (m; L_par chord), z, w the FS5 N's Lipschitz constant and detail bound
// FS19 (1) THE REDUCED ADVECTION PHASES per type (twin FieldAdvectPhase; D8 / P10-v4 2.5: no UT x wind on the GPU): the band displacement D
// (P16's Advect() stand-in) reduced in double on the CPU modulo each read's period lattice; FS_ADV_ROWS rows per type:
// [0] footprint lattice remainder (m, field frame) xy, its skewed cell shift (0..65535) zw | [1] footprint texture phase (uv) xy, modulation
// texture phase (uv) zw | [2] warp read offset (m, map frame) xy, zw 0 | [3 + r] billow read r (octaves 0-3, 4 the turret): lattice
// remainder (read units) xy, cell shift zw | [8] plain phases of reads 0, 1 | [9] reads 2, 3 | [10] read 4, 0, 0
#define FS_ADV_ROWS 11
float4 _FsAdv[FS_TYPES * FS_ADV_ROWS];
float4 _FsClear;                     // x cover margin, y cap (m), zw 0
float4 _FsSun;                       // xyz sun direction in the place's local frame (east, north, up), w 0 = flat J (the flat_light cell)
float4 _FsSunColour;                 // rgb sun irradiance (E_sun), w exposure of the display conversion
float4 _FsAmbient;                   // rgb sky radiance at the layer top
float4 _FsPhase;                     // x HG g
float4 _FsLightReuse;                // x J reuse distance along the ray (m; 0 = every cloudy sample), y FS18 (1) the weight cutoff (0 = off),
                                     // z 1 = the summed weight (twin FieldCost.LightCutW / LightCutAccum)
float4 _FsCost;                      // FS18 (3) x the billow fade's lod cut (0 = FS17), y the ray-transmittance cut (0 = off), z the first
                                     // octave it cuts (0 = the turret and all), w 0 (twin FieldCost.BillowLodCut / BillowTCut / BillowTCutFirst)
float4 _FsMeasure;                   // measurement switches (0 in the product): y = 1 empties the field, z = 1 writes the step split, w = 1 the
                                     // dome ceiling off (FS9 diagnosis)

static float g_fsClear;              // the clear distance of the last MarchQuery (MARCH_CLEAR_DISTANCE)
static float g_fsLv;                 // the vertical union length of the last FieldSample (MARCH_OVERLAP_LV)
static float4 g_fsStage;             // stages of the first type with cover (Probe export)
static bool g_fsLightQuery = false;   // FS15 (1): the current field query is the light volume's fill (FieldLightCK: no far soft mean;
                                      // CloudFieldDome.cginc FieldFarSoftFactor; twin DensityFieldSlice.FillQuery)
static float3 g_fsSiteP;             // the march point of the last MarchQuerySite (before a tap's offset; the light's sample point, FS10 (3))
static float g_lightT = -1e30;       // light reuse: where J was last computed along the ray, and that J
static float3 g_lightJ = 0.0;
static float g_lightW = 0.0;         // FS18 (1) the kept sample's weight T_before x step opacity (MARCH_LIGHT_WEIGHT; twin FieldRayMarch.J)
static float g_lightWAcc = 0.0;      // FS18 (1) the summed weight of the samples the last J served
static float g_fsRayT = 1.0;         // FS18 (3) the ray's transmittance before the current march query (1: taps, fill, probes; MARCH_RAY_T)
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

// The map read: one hardware bilinear read; the twin emulates the hardware's 8-bit filter weights for parity
// (DensityFieldSlice.SetFilterEmulation(8)).
float4 FieldMap(float2 xy)
{
    return _FsMap.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
}

// S0 P17 THE VERTICAL MAP (twin src/Atmospheres/DensityField/FieldVerticalMap.cs; S0-PLAN P17): on the weather map's grid (_FsMapRect),
// RGBAHalf (delta_0, delta_1: the types' base offsets; h_eff; Delta = h_real - h_eff), bilinear; _FsVertInfo x = 1 on (0: the flat field
// of FS1-FS20, no read), y the blend depth H_b (m). Off: (0, 0, ground, 0), the identity.
Texture2D<float4> _FsVert;
float4 _FsVertInfo;

float4 FieldVert(float2 xy)
{
    [branch]
    if (_FsVertInfo.x > 0.5)
        return _FsVert.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
    return float4(0.0, 0.0, _FqVertical.y, 0.0);
}

// The light volume's frame (type 0's; twin FieldVerticalMap.FrameZ / RealZ): z_v = TtInverse(z) - delta_0, and back. Off: z.
float FieldFrameZ(float2 xy, float z)
{
    [branch]
    if (!(_FsVertInfo.x > 0.5)) return z;
    float4 vm = FieldVert(xy);
    return TtInverse(z, vm.z, vm.w, _FsVertInfo.y) - vm.x;
}

float FieldRealZ(float2 xy, float zv)
{
    [branch]
    if (!(_FsVertInfo.x > 0.5)) return zv;
    float4 vm = FieldVert(xy);
    return TtForward(zv + vm.x, vm.z, vm.w, _FsVertInfo.y);
}

float2 FieldRot(float2 q, float c, float s)
{
    return float2(c * q.x - s * q.y, s * q.x + c * q.y);
}

// lowbias32 (Wellons; see the credits)
uint FsLowBias32(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

// max(0, 0.5 - d^2)^4 (twin DensityFieldSlice.Falloff)
float FsFalloff(float2 d)
{
    float a = max(0.5 - dot(d, d), 0.0);
    a *= a;
    return a * a;
}

// ---------------------------------------------------------------- the sample

#include "CloudFieldDome.cginc"

#if defined(FS_FIELD_FS5)
// the FS5 N of the form knob fs5form (CloudFieldFs5.cginc, included by the knob asset after this file)
float4 FieldSampleFs5(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM);
#elif defined(FS_DOME_FS7FORM)
// the FS7 dome N of the form knob fs7form (CloudFieldDomeFs7Form.cginc, included by the knob asset after this file)
float4 FieldSampleDomeFs7Form(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM);
#endif

// THE DENSITY ENTRY POINT (the march query, the probes, the light). Returns (c_vol, k_in, r, L_par) as FieldQueryCombine.
float4 FieldSample(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
#if defined(FS_FIELD_FS5)
    return FieldSampleFs5(p, wF, delta, v, clearWanted, clearM);
#elif defined(FS_DOME_FS7FORM)
    return FieldSampleDomeFs7Form(p, wF, delta, v, clearWanted, clearM);
#else
    return FieldSampleDome(p, wF, delta, v, clearWanted, clearM);
#endif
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

// Henyey-Greenstein phase function (Henyey and Greenstein 1941)
float FieldHG(float cosTheta, float g)
{
    float dd = 1.0 + g * g - 2.0 * g * cosTheta;
    return (1.0 - g * g) / (4.0 * FS_PI * dd * sqrt(max(dd, 1e-8)));
}

#include "CloudFieldLight.cginc"

// THE ONE QUERY SITE of the march kernels (FS9 (5c)): the march query at o + ts d (tap = false: MarchQuery's arguments, the clear distance
// wanted) or one of the light's near tap points of the sample at the same ts (tap = true: at p + l FieldTapOffset (ln FieldLightPrepare's),
// footprint w_F, step 0,
// ray straight up, no clear distance, as FieldLightCK). The tap must not change the march's per-sample state (the union length, the clear
// distance). g_fsSiteP: the march point (FS10 (3): recomputed here instead of carried across the loop's iterations).
CoverageSample MarchQuerySite(bool tap, float t, float3 d, float b, float delta, out bool any)
{
    float3 p = FieldChart(t, d, b);
    g_fsSiteP = p;
    float wF = MarchFootprint(t);
    // the tap: FS12 (1) point g_lightTapI of FieldTapCount(ln) at p + l FieldTapOffset, at the pixel footprint w_F, step 0 (twin
    // FieldLight.SunTau's tap points)
    if (tap) p += FieldLightDir() * FieldTapOffset(g_lightLn, g_lightTapI, FieldTapCount(g_lightLn));
    float3 v = tap ? float3(0.0, 0.0, 1.0) : FieldLocalDir(d);
    float keepLv = g_fsLv;
    float clearM;
    // (FS15 (1): the near tap reads at the view's footprint wF, with the far soft mean as the view sample)
    float4 s = FieldSample(p, wF, tap ? 0.0 : delta, v, !tap, clearM);
    if (tap) g_fsLv = keepLv;
    else g_fsClear = clearM;
    CoverageSample x;
    x.cVol = s.x;
    x.k = s.y;
    x.r = s.z;
    x.lPar = tap ? s.w : max(s.w, COVERAGE_MARCH_TINY_LENGTH);
    x.omega0 = _MarchLight.w;
    any = s.x > 0.0;
    return x;
}

#define MARCH_CLEAR_DISTANCE(ts, d, b) (g_fsClear)
#define MARCH_OVERLAP_LV (g_fsLv)
// one field-query site and one light site in the march kernels (CloudMarchLoop.cginc); the light's near tap as a phase of that loop
#define MARCH_ONE_SITE
#define MARCH_J(x, ts, d, b) FieldLightJ(x, ts, d, b)
#define MARCH_LIGHT_TAP
#define MARCH_QUERY_SITE(tap, t, d, b, delta, any) MarchQuerySite(tap, t, d, b, delta, any)
#define MARCH_LIGHT_PREPARE(ts, d, b) FieldLightPrepare(ts, d, b)
#define MARCH_LIGHT_TAP_DONE(x, ts) FieldLightTapDone(x, ts)
// FS13 (5) the near tap's stratified jitter from the pixel's STBN value (twin FieldRayMarch.Pixel: frac(xi + 1/2) when FieldLight.TapJitterOn)
#define MARCH_TAP_XI(xi) FieldTapJitter(xi)
// FS18 (3) the ray's transmittance for the billow T cut (the light taps query at 1; twin FieldRayMarch.Query's rayT)
#define MARCH_RAY_T(tap, T) g_fsRayT = (tap) ? 1.0 : (T)
// FS18 (1) the kept cloudy sample's weight in the pixel for the light reuse (only when the cutoff is on; twin FieldRayMarch.J)
#define MARCH_LIGHT_WEIGHT(x, dl, T) FieldLightWeight(x, dl, T)

#include "CloudMarchLoop.cginc"

#endif // REDEFINITION_CLOUD_DENSITY_FIELD_INCLUDED
