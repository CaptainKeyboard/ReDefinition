// FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudDensityField.cginc
// as of 2026-12-06 (the FS7 product state at the FS7 freeze, before FS8 changes the product); changed: the include guard, this header and
// the include paths (the shared march includes CloudMarchCore (with CoverageMarch) and FieldQueryProcedural are read from the player's
// Linked copies, FS8 additions there must default to FS7's behaviour; the dome, light and march-loop includes are the frozen
// CloudFieldDomeFs7.cginc, CloudFieldLightFs7.cginc and CloudMarchLoopFs7.cginc beside this file: FS8 changes the MARCH_ONE_SITE loop).
// CPU twin: Runner/FS7/Fs7DensityFieldSlice.cs. The frozen compute (ReDefinitionFS7FieldMarch.compute) does not define FS_FIELD_FS5; the
// FS5 branch stays in the text unused. FS8 changes the product code; the product shader is the unity file.
//
// CLOUD DENSITY FIELD (DECISIONS D-FIELD-1: ONE 3D density field, no cloud objects). The field query, its clear distance and the field
// light, plugged into the shared coverage march (CloudMarchCore.cginc + CloudMarchLoop.cginc). CPU twin
// src/Atmospheres/DensityField/DensityFieldSlice.cs (same arithmetic in float).
// The density N is the dome N of CloudFieldDome.cginc; the light is CloudFieldLight.cginc. A kernel that defines FS_FIELD_FS5 (the form
// knob fs5form, a test asset of the weather player) evaluates the FS5 N of CloudFieldFs5.cginc instead; that include is not part of
// the product shaders.
// Chart: the equirectangular chart about the stub place, with the intrinsic atan2.

#ifndef REDEFINITION_CLOUD_DENSITY_FIELD_FS7_INCLUDED
#define REDEFINITION_CLOUD_DENSITY_FIELD_FS7_INCLUDED

#include "Assets/Linked/Resources/CloudMarchCore.cginc"
#include "Assets/Linked/Resources/FieldQueryProcedural.cginc"   // FqPart, FieldQueryCombine, the vertical box fraction (and the tiles' bindings the FS5 N reads)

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
float4 _FsWind[FS_TYPES];            // xy the band's advection offset (m) = wind x time (stand-in for P16's Advect()), zw 0
float4 _FsClear;                     // x cover margin, y cap (m), zw 0
float4 _FsSun;                       // xyz sun direction in the place's local frame (east, north, up), w 0 = flat J (the flat_light cell)
float4 _FsSunColour;                 // rgb sun irradiance (E_sun), w exposure of the display conversion
float4 _FsAmbient;                   // rgb sky radiance at the layer top
float4 _FsPhase;                     // x HG g
float4 _FsLightReuse;                // x J reuse distance along the ray (m; 0 = every cloudy sample)
float4 _FsMeasure;                   // measurement switches (0 in the product): y = 1 empties the field, z = 1 writes the step split

static float g_fsClear;              // the clear distance of the last MarchQuery (MARCH_CLEAR_DISTANCE)
static float g_fsLv;                 // the vertical union length of the last FieldSample (MARCH_OVERLAP_LV)
static float4 g_fsStage;             // stages of the first type with cover (Probe export)
static float g_lightT = -1e30;       // light reuse: where J was last computed along the ray, and that J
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

// The map read: one hardware bilinear read; the twin emulates the hardware's 8-bit filter weights for parity
// (DensityFieldSlice.SetFilterEmulation(8)).
float4 FieldMap(float2 xy)
{
    return _FsMap.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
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

#include "CloudFieldDomeFs7.cginc"

#if defined(FS_FIELD_FS5)
// the FS5 N of the form knob fs5form (CloudFieldFs5.cginc, included by the knob asset after this file)
float4 FieldSampleFs5(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM);
#endif

// THE DENSITY ENTRY POINT (the march query, the probes, the light). Returns (c_vol, k_in, r, L_par) as FieldQueryCombine.
float4 FieldSample(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
#if defined(FS_FIELD_FS5)
    return FieldSampleFs5(p, wF, delta, v, clearWanted, clearM);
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

#include "CloudFieldLightFs7.cginc"
#define MARCH_J(x, ts, d, b) FieldLightJ(x, ts, d, b)
#define MARCH_CLEAR_DISTANCE(ts, d, b) (g_fsClear)
#define MARCH_OVERLAP_LV (g_fsLv)
// one field-query site and one light site in the march kernels (CloudMarchLoop.cginc)
#define MARCH_ONE_SITE

#include "CloudMarchLoopFs7.cginc"

#endif // REDEFINITION_CLOUD_DENSITY_FIELD_FS7_INCLUDED
