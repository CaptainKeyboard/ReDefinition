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
float4 _FsSunPlace;                  // GF2: x 1 = the sun per place (FieldSunAt; the game host), 0 = one sun for the field (the player's
                                     // frozen scenes and their single-sun CPU twin); yzw 0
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
#if defined(MARCH_WORK_COUNT)
// S0 P20 R4 THE WORK COUNTERS (kernel MarchWork only; the product March kernel has none): per pixel the march queries that held cloud and
// the loop's iterations
static float g_workCloudy = 0.0;
static float g_workIters = 0.0;
#endif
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

// GF3 THE COARSE FAR LEVEL (global-feed DESIGN 2.4; twin src/Atmospheres/DensityField/I1Input/FieldCoarseCube.cs): the same blended I1
// on a cube of 6 equal-angle faces in the body frame, each face with a 1-texel gutter evaluated at its own direction (F9), so one bilinear
// read is seamless. The chart is read inside its rect less a rim of _FsCoarse.y m, the cube outside, linearly blended in the rim
// (FieldCoarseWeight); _FsCoarse.x 0: the chart alone (the clamped edge texels beyond it, as before GF3). The game host only; the CPU
// field twin (DensityFieldSlice) has no far level.
Texture2DArray<float4> _FsCoarseMap;     // RGBA8: Cu, deck, 128, 128
Texture2DArray<float4> _FsCoarseVert;    // RGBAHalf: delta_0, delta_1, h_eff, Delta
float4 _FsCoarse;                        // x 1 = on, y the rim (m), z N (face texels), w G = N + 2
// GF-PKG-2 item 3 THE W-STATE BLEND (FieldHostRenderer's coarse section): the cube shown before the last state change and the weight of the
// current field against it; y 1 = the old cube is drawn: covers and vertical channels are lerp(old cube, current field, x) everywhere
Texture2DArray<float4> _FsCoarseMapOld;
Texture2DArray<float4> _FsCoarseVertOld;
float4 _FsCoarseBlend;                   // x the current field's weight (1: no blend), y 1 = blending

bool FieldCoarseBlending()
{
    return _FsCoarse.x > 0.5 && _FsCoarseBlend.y > 0.5 && _FsCoarseBlend.x < 1.0;
}

// the cube's weight at chart point xy: 0 inside the rect less the rim, 1 outside the rect, linear in the distance to the rect's edge
float FieldCoarseWeight(float2 xy)
{
    float2 size = 1.0 / _FsMapRect.zw;
    float2 lo = xy - _FsMapRect.xy, hi = _FsMapRect.xy + size - xy;
    float edge = min(min(lo.x, hi.x), min(lo.y, hi.y));
    return saturate(1.0 - edge / max(_FsCoarse.y, 1.0));
}

// The body-frame direction of chart point xy (the chart's inverse: longitude x / (R cos lat0), latitude lat0 + y / R in the chart's
// own frame; twin PlaceFrame.Inverse).
float3 FieldChartDir(float2 xy)
{
    float sl, cl, sp, cp;
    sincos(xy.x / max(_MarchPlaceLat.y, 1.0), sl, cl);
    sincos(_MarchPlaceLat.x + xy.y / max(_MarchPlaceLat.z, 1.0), sp, cp);
    return cp * (cl * _MarchPlaceA.xyz + sl * _MarchPlaceE.xyz) + sp * _MarchPlaceP.xyz;
}

// The cube's texture coordinates (u, v over the G texels, the slice) of a body-frame direction (twin FieldCoarseCube.Uv).
float3 FieldCoarseUvw(float3 d)
{
    float3 ad = abs(d);
    float face, dn;
    float2 ab;
    if (ad.x >= ad.y && ad.x >= ad.z)
    {
        face = d.x >= 0.0 ? 0.0 : 1.0;
        dn = ad.x;
        ab = d.x >= 0.0 ? float2(d.y, d.z) : float2(-d.y, d.z);
    }
    else if (ad.y >= ad.z)
    {
        face = d.y >= 0.0 ? 2.0 : 3.0;
        dn = ad.y;
        ab = d.y >= 0.0 ? float2(-d.x, d.z) : float2(d.x, d.z);
    }
    else
    {
        face = d.z >= 0.0 ? 4.0 : 5.0;
        dn = ad.z;
        ab = d.z >= 0.0 ? float2(d.y, -d.x) : float2(d.y, d.x);
    }
    float2 u = atan(ab / max(dn, 1e-6)) * (4.0 / FS_PI);
    return float3(((u + 1.0) * 0.5 * _FsCoarse.z + 1.0) / _FsCoarse.w, face);
}

// The map read: one hardware bilinear read; the twin emulates the hardware's 8-bit filter weights for parity
// (DensityFieldSlice.SetFilterEmulation(8)). GF3: blended into the coarse level outside the chart.
float4 FieldMap(float2 xy)
{
    float4 m = _FsMap.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
    [branch]
    if (_FsCoarse.x > 0.5)
    {
        float wc = FieldCoarseWeight(xy);
        bool blend = FieldCoarseBlending();
        [branch]
        if (wc > 0.0 || blend)
        {
            float3 uvw = FieldCoarseUvw(FieldChartDir(xy));
            if (wc > 0.0) m = lerp(m, _FsCoarseMap.SampleLevel(fs_linear_clamp_sampler, uvw, 0), wc);
            // GF-PKG-2 item 3: the covers from the old cube toward the current field (the warp channels stay the current ones)
            if (blend) m.xy = lerp(_FsCoarseMapOld.SampleLevel(fs_linear_clamp_sampler, uvw, 0).xy, m.xy, _FsCoarseBlend.x);
        }
    }
    return m;
}

// GF3 (D-GF-1 F9) THE NOISE'S FOOTPRINT BEYOND THE CHART: the chart's x is compressed by cos(lat) / cos(lat0) away from its equator
// (the noise is read in chart metres), so where the coarse level draws the footprint grows by that Jacobian (weighted by the cube's
// weight: inside the chart as before).
float FieldCoarseFoot(float2 xy, float w)
{
    [branch]
    if (_FsCoarse.x > 0.5)
    {
        float wc = FieldCoarseWeight(xy);
        float j = _MarchPlaceLat.y / max(_MarchPlaceLat.z * cos(_MarchPlaceLat.x + xy.y / max(_MarchPlaceLat.z, 1.0)), 1e-3 * _MarchPlaceLat.z);
        w *= lerp(1.0, max(j, 1.0), wc);
    }
    return w;
}

// S0 P17 THE VERTICAL MAP (twin src/Atmospheres/DensityField/FieldVerticalMap.cs; S0-PLAN P17): on the weather map's grid (_FsMapRect),
// RGBAHalf (delta_0, delta_1: the types' base offsets; h_eff; Delta = h_real - h_eff), bilinear; _FsVertInfo x = 1 on (0: the flat field
// of FS1-FS20, no read), y the blend depth H_b (m). Off: (0, 0, ground, 0), the identity.
Texture2D<float4> _FsVert;
float4 _FsVertInfo;

float4 FieldVert(float2 xy)
{
    float4 v = float4(0.0, 0.0, _FqVertical.y, 0.0);
    [branch]
    if (_FsVertInfo.x > 0.5)
    {
        v = _FsVert.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
        // GF3: blended into the coarse level's vertical channels outside the chart
        [branch]
        if (_FsCoarse.x > 0.5)
        {
            float wc = FieldCoarseWeight(xy);
            bool blend = FieldCoarseBlending();
            [branch]
            if (wc > 0.0 || blend)
            {
                float3 uvw = FieldCoarseUvw(FieldChartDir(xy));
                if (wc > 0.0) v = lerp(v, _FsCoarseVert.SampleLevel(fs_linear_clamp_sampler, uvw, 0), wc);
                // GF-PKG-2 item 3: the W-state blend of the weather's vertical channels only (check F2: delta_0, delta_1; h_eff and Delta
                // are terrain, the same in both states, and keep the chart's own texels)
                if (blend) v.xy = lerp(_FsCoarseVertOld.SampleLevel(fs_linear_clamp_sampler, uvw, 0).xy, v.xy, _FsCoarseBlend.x);
            }
        }
    }
    return v;
}

// S0 P17 (P17-CHECK C1) THE LIFT TILES (twin FieldVerticalMap.PrepareLift / LiftAt; FieldRayMarch.ShellLift): _FsLift (RFloat, point
// Load) holds per tile of _FsLiftInfo.x m (from the map's origin) the largest lift of the layer above its flat slab, dilated over the 3 x 3
// neighbour tiles; _FsLiftInfo yz the tile counts, w the largest lift (0: no lift anywhere).
Texture2D<float> _FsLift;
float4 _FsLiftInfo;
#define FS_LIFT_WALK 32                  // twin FieldRayMarch.LiftWalk

// GF-PKG-2 item 1 THE FAR LEVEL'S LIFT (twin FieldCoarseCube.PrepareLift; D-GF-3's recorded defect): _FsCoarseLift.x the cube's largest
// lift (m), the lift of every point the cube draws (FieldCoarseWeight > 0; the chart's tiles clamp to its edge and say nothing there), so
// the march segment beyond the chart reaches the raised cloud's top instead of cutting it at the flat shell
float4 _FsCoarseLift;

float FieldLiftAt(float2 xy)
{
    int2 n = int2(_FsLiftInfo.yz + 0.5);
    int2 tc = clamp((int2)floor((xy - _FsMapRect.xy) / _FsLiftInfo.x), int2(0, 0), n - 1);
    float l = _FsLiftInfo.w > 0.0 ? _FsLift.Load(int3(tc, 0)) : 0.0;
    [branch]
    if (_FsCoarse.x > 0.5 && _FsCoarseLift.x > 0.0 && (FieldCoarseWeight(xy) > 0.0 || FieldCoarseBlending())) l = max(l, _FsCoarseLift.x);
    return l;
}

// the largest lift anywhere (the chart's tiles, the far level's)
float FieldLiftMax()
{
    return max(_FsLiftInfo.w, _FsCoarse.x > 0.5 ? _FsCoarseLift.x : 0.0);
}

// THE MARCH SEGMENT OVER LIFTED TILES (twin FieldRayMarch.ShellLift): the march shell stays the flat layer's (a0, a1 its top sphere's
// roots; hitFlat whether the ray meets it). With the map on and a lift somewhere, the ray's first entry is searched from the extended top
// sphere (flat top + the largest lift) forward to the flat entry, in stretches of half a lift tile (horizontal, the chart's rate at the
// stretch start), each against the top sphere raised by the dilated lift at the stretch start; the last exit backward from the extended
// exit to the flat exit the same way. A ray that meets no lifted tile keeps a0 / a1 bit for bit (sea views march as before); the walk's cap
// takes the extended sphere's roots (conservative). Returns whether the ray has a segment.
bool FieldShellLift(float3 d, float b, bool hitFlat, float a0, float a1, out float e0, out float e1)
{
    e0 = a0;
    e1 = a1;
    [branch]
    if (!(_FsVertInfo.x > 0.5) || !(FieldLiftMax() > 0.0)) return hitFlat;
    float r = _MarchShellR.x, c = _MarchShellC.x, lm = FieldLiftMax();
    float x0, x1;
    if (!MarchSphere(d, b, r + lm, c - lm * (2.0 * r + lm), x0, x1) || x1 < 0.0) return hitFlat;
    bool flatOk = hitFlat && a1 >= 0.0;
    float half = 0.5 * _FsLiftInfo.x;
    // entry
    float stop = flatOk ? max(a0, 0.0) : x1;
    float t = max(x0, 0.0), ent = stop;
    bool done = false, any = flatOk;
    [loop]
    for (int i = 0; i < FS_LIFT_WALK; i++)
    {
        if (!(t < stop))
        {
            done = true;
            break;
        }
        float2 p0 = FieldChart(t, d, b).xy, p1 = FieldChart(t + 100.0, d, b).xy;
        float tn = min(t + half / max(length(p1 - p0) * 0.01, 1e-4), stop);
        float l = FieldLiftAt(p0);
        float s0, s1;
        if (l > 0.0 && MarchSphere(d, b, r + l, c - l * (2.0 * r + l), s0, s1) && s1 >= t && s0 <= tn)
        {
            ent = max(s0, t);
            any = true;
            done = true;
            break;
        }
        t = tn;
    }
    if (!done)
    {
        ent = max(x0, 0.0);
        any = true;
    }
    if (!any) return false;
    e0 = (flatOk && ent >= stop) ? a0 : ent;
    // exit
    float stopB = flatOk ? a1 : e0;
    float ext = stopB;
    t = x1;
    done = false;
    [loop]
    for (int j = 0; j < FS_LIFT_WALK; j++)
    {
        if (!(t > stopB))
        {
            done = true;
            break;
        }
        float2 p0 = FieldChart(t, d, b).xy, p1 = FieldChart(t + 100.0, d, b).xy;
        float tp = max(t - half / max(length(p1 - p0) * 0.01, 1e-4), stopB);
        float l = FieldLiftAt(p0);
        float s0, s1;
        if (l > 0.0 && MarchSphere(d, b, r + l, c - l * (2.0 * r + l), s0, s1) && s1 >= tp && s0 <= t)
        {
            ext = min(s1, t);
            done = true;
            break;
        }
        t = tp;
    }
    if (!done) ext = x1;
    e1 = (flatOk && ext <= stopB) ? a1 : ext;
    return true;
}

// S0 P20 R3 the light volume's frame offset: the cover-weighted offset of the types that hold cloud, (c_0 delta_0 + c_1 delta_1) /
// (c_0 + c_1) with the map's bilinear covers, delta_0 where both are 0 (twin FieldVerticalMap.FrameOffset). Type 0's delta_0 alone made
// the deck slide through the slices where only the deck holds cloud (rings around the k20 Ns core).
float FieldFrameOffset(float2 xy, float4 vm)
{
    float2 c = FieldMap(xy).xy;
    float sum = c.x + c.y;
    return sum > 0.0 ? (c.x * vm.x + c.y * vm.y) / sum : vm.x;
}

// The light volume's frame (twin FieldVerticalMap.FrameZ / RealZ): z_v = TtInverse(z) - the frame offset, and back. Off: z.
float FieldFrameZ(float2 xy, float z)
{
    float r = z;
    [branch]
    if (_FsVertInfo.x > 0.5)
    {
        float4 vm = FieldVert(xy);
        r = TtInverse(z, vm.z, vm.w, _FsVertInfo.y) - FieldFrameOffset(xy, vm);
    }
    return r;
}

float FieldRealZ(float2 xy, float zv)
{
    float r = zv;
    [branch]
    if (_FsVertInfo.x > 0.5)
    {
        float4 vm = FieldVert(xy);
        r = TtForward(zv + FieldFrameOffset(xy, vm), vm.z, vm.w, _FsVertInfo.y);
    }
    return r;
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
    if (tap) p += FieldLightDir(p) * FieldTapOffset(g_lightLn, g_lightTapI, FieldTapCount(g_lightLn));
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

// S0 P20 L4-2 THE RAY'S FIELD STATE AS A FRESH THREAD HOLDS IT: the lane-compacted march (MarchQueue) runs several rays on one thread, so
// before each ray the per-thread statics that carry state from one query or sample of a ray to the next get their declared initial
// values (uninitialised statics 0): the clear distance, the union length, the site point, the ray transmittance, the light reuse (where J
// was computed, J, the weights), the light phase's mode, tap length, tap index and summed depth, and the tap jitter (MARCH_TAP_XI sets it
// again for a ray with a segment). The statics written before every read within a query (the dome's base, chord, union share, stages)
// need none.
// ---------------------------------------------------------------- THE BUDGET GATE'S STUBS (DECISIONS D-INTEG-1 (1), D-BATCH-1)
//
// MEASUREMENT ONLY, in its own kernel MarchStub (define MARCH_BUDGET_STUB; the product kernels compile none of it, so their registers stay;
// _FsStub.x 1, the S0 test DLL's switch, off by default): the cost of the planned P23-P38 work INSIDE the march loop, as
// the planners place it, without its look (the sums enter the colour times _FsStub.w = 0, so the compiler keeps the work and the
// picture stays the same):
//   MEDIA TERM per step (P5-v4 C22: Step()'s continuous-media term with k_fog, k_precip, w_ext, w_insc, J_fog): every applied sample reads
//     a weather-map-grid medium texture (k_fog, H_fog, k_precip, class) at its chart point and a per-class J_cont table, and integrates
//     the extinction and the in-scatter over the step;
//   AERIAL PERSPECTIVE per AP slice crossed while the ray has opacity (P6-v4 R26 fetch rule; volume 64 x 36 x 64 x two RGBA16F, slices
//     over _FsStub.y m): two fetches at the ray's screen point and the slice.
float4 _FsStub;                          // x 1 = on, y the AP volume's depth range (m), z AP slices, w the weight into the colour (0)
static float4 g_stubAcc = 0.0;
static float g_stubSlice = -1.0;
#if defined(MARCH_BUDGET_STUB)
Texture3D<float4> _FsStubAp0;
Texture3D<float4> _FsStubAp1;
Texture2D<float4> _FsStubMedia;
Texture2D<float4> _FsStubJ;

void FieldBudgetStub(float ts, float dl, float T, float3 d)
{
    [branch]
    if (_FsStub.x < 0.5) return;
    float3 p = g_fsSiteP;
    float4 md = _FsStubMedia.SampleLevel(fs_linear_clamp_sampler, (p.xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
    float k = md.x * exp(-max(p.z, 0.0) / max(md.y, 1.0)) + md.z;
    float tau = k * dl;
    float4 j = _FsStubJ.SampleLevel(fs_linear_clamp_sampler, float2(saturate(p.z * 5e-5), md.w), 0);
    g_stubAcc += float4(j.rgb * (1.0 - exp(-tau)) * T, tau);
    [branch]
    if (T < 0.999)
    {
        float slice = floor(saturate(ts / max(_FsStub.y, 1.0)) * _FsStub.z);
        if (slice != g_stubSlice)
        {
            g_stubSlice = slice;
            float f = dot(d, _MarchCamFwd.xyz);
            float2 uv = float2(dot(d, _MarchCamRight.xyz) / max(f * _MarchCamRight.w, 1e-6), dot(d, _MarchCamUp.xyz) / max(f * _MarchCamUp.w, 1e-6)) * 0.5 + 0.5;
            float3 w = float3(uv, (slice + 0.5) / max(_FsStub.z, 1.0));
            g_stubAcc += _FsStubAp0.SampleLevel(fs_linear_clamp_sampler, w, 0) * T + _FsStubAp1.SampleLevel(fs_linear_clamp_sampler, w, 0);
        }
    }
}

#define MARCH_STUB_STEP(ts, dl, T, d) FieldBudgetStub(ts, dl, T, d)
#endif

void FieldRayReset()
{
    g_stubAcc = 0.0;
    g_stubSlice = -1.0;
    g_fsClear = 0.0;
    g_fsLv = 0.0;
    g_fsSiteP = 0.0;
    g_fsRayT = 1.0;
    g_lightT = -1e30;
    g_lightJ = 0.0;
    g_lightW = 0.0;
    g_lightWAcc = 0.0;
    g_lightMode = 0;
    g_lightLn = 0.0;
    g_lightTapI = 0;
    g_lightTauN = 0.0;
    g_fsTapXi = 0.5;
}

#define MARCH_RAY_RESET FieldRayReset()
#define MARCH_SHELL_LIFT(d, b, hit, a0, a1, e0, e1) FieldShellLift(d, b, hit, a0, a1, e0, e1)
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
