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
static float g_fsLh = 1e30;          // GF-V8b the body width of the last FieldSample (MARCH_OVERLAP_LH; 1e30 = no cap; twin
                                     // DensityFieldSlice.LastBodyWidthM)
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

// GPF-1 item 3 (b) THE WEATHER CHAIN READ (DESIGN-GPU-FIELD rev 3 3.1 / 3.3; D-GF-19; twin src/Atmospheres/DensityField/Chain/
// FieldChainRead.cs): the covers and the types' base offsets come from the chain (FieldChainGpu: levels l >= 0 of the L0Cube faces, one
// Texture2DArray pair with a gutter that halves per level, so one uv holds at every level) at the sample's body direction and the level
// lambda = clamp(log2(k wF / L0 texel), 0, Levels - 1) (k 2.6, 8 in the light fill: D-GF-58), one hardware trilinear read per texture. The chart point (a, e, pz along the
// place frame's Meridian / East / Pole) goes into the L0 frame by the rows _FsChainM0..2 (valid for the geographic and the anchor chart).
// Heights are premultiplied by their amounts: delta_t = height_t / amount_t - BaseM_t (0 where the amount is 0), a convex combination of
// the texels' own deltas, so the per-texel delta range bounds it. _FsChain.x 0 (no bake yet): no weather (covers 0).
Texture2DArray<float4> _FsChainCover;    // RGBAHalf: Cu amount, deck amount, total cover, precip rate
Texture2DArray<float4> _FsChainHeight;   // RGBAHalf: Cu amount x Cu base, deck amount x deck base, deck amount x deck top, 0 (body m)
float4 _FsChain;                         // x 1 = bound, y N (level-0 interior texels a side), z levels, w k / L0 texel (1/m; D-GF-58 A:
                                         // the far read's k = FieldChainRead.ReadK 2.6)
float4 _FsChainSize;                     // x level-0 texels a side (gutter included), y level-0 gutter, z the level-0 texel's lower-bound
                                         // length (m: R (pi / 2) / N x 0.7071), w R (m)
float4 _FsChainM0, _FsChainM1, _FsChainM2;   // xyz the L0 frame's rows over (a, e, pz); w: R cos lat0, R, lat0 (the chart's own numbers,
                                             // MarchConstants.PlaceLat's; the chain read does not depend on the march's uniforms)
float4 _FsChainBase;                     // x, y the types' BaseM (m), z 8 / L0 texel (1/m; the production rule lambda_8, read by
                                         // the light fill: D-GF-58 F1)
Texture2DArray<float2> _FsChainTerrain;  // GPF-1 item 4: RGHalf h_eff, Delta (the terrain chain, FieldVertAt)
float4 _FsTerrainInfo;                   // x on, y H_b (m), z the chart Jacobian on, w the largest lift (m)
SamplerState fs_trilinear_clamp_sampler;
#define FS_CHAIN_PROBE_M 100.0           // the ray's uv velocity from uv(p), uv(p + 100 m v) (twin FieldChainRead.ProbeM)
#define FS_CHAIN_COVER_MIN 0.00196078    // half of 1 / 255 (twin FieldChainRead.CoverMin)

// the L0-frame direction of chart point xy (the chart's inverse, twin PlaceFrame.Inverse, then the rows)
float3 FieldChainDir(float2 xy)
{
    float sl, cl, sp, cp;
    sincos(xy.x / max(_FsChainM0.w, 1.0), sl, cl);
    sincos(_FsChainM2.w + xy.y / max(_FsChainM1.w, 1.0), sp, cp);
    float3 aep = float3(cp * cl, cp * sl, sp);
    return float3(dot(_FsChainM0.xyz, aep), dot(_FsChainM1.xyz, aep), dot(_FsChainM2.xyz, aep));
}

// the face of an L0-frame direction and its equal-angle coordinates in [-1, 1] (twin L0CubeSampler.Locate; L0Cube's faces)
float2 FieldChainFace(float3 d, out float face)
{
    float3 ad = abs(d);
    float dn;
    float2 ab;
    if (ad.x >= ad.y && ad.x >= ad.z)
    {
        face = d.x >= 0.0 ? 0.0 : 1.0;
        dn = ad.x;
        ab = d.x >= 0.0 ? float2(-d.z, d.y) : float2(d.z, d.y);
    }
    else if (ad.y >= ad.z)
    {
        face = d.y >= 0.0 ? 2.0 : 3.0;
        dn = ad.y;
        ab = d.y >= 0.0 ? float2(d.x, -d.z) : float2(d.x, d.z);
    }
    else
    {
        face = d.z >= 0.0 ? 4.0 : 5.0;
        dn = ad.z;
        ab = d.z >= 0.0 ? float2(d.x, d.y) : float2(-d.x, d.y);
    }
    return atan(ab / max(dn, 1e-6)) * (4.0 / FS_PI);
}

// the chain's texture coordinates (u, v over the whole level, gutter included; the slice) of chart point xy (twin FieldChainBake.Uv)
float3 FieldChainUvw(float2 xy)
{
    float face;
    float2 u = FieldChainFace(FieldChainDir(xy), face);
    return float3((_FsChainSize.y + (u + 1.0) * 0.5 * _FsChain.y) / _FsChainSize.x, face);
}

// the level of footprint wF (m) (twin FieldChainRead.Lambda). D-GF-58 A: the read texel s = max(k w, min(8 w, L0)), k 2.6 (_FsChain.w);
// with no level < 0 that clamps to log2(k w / L0). The light volume's fill (g_fsLightQuery, FieldLightCK) keeps lambda_8 (_FsChainBase.z,
// check F1); GPF-3's production keys stay on lambda_8 (check F3, FieldChainRead.ProductionLambda).
float FieldChainLambda(float wF)
{
    return clamp(log2(max(wF * (g_fsLightQuery ? _FsChainBase.z : _FsChain.w), 1e-6)), 0.0, _FsChain.z - 1.0);
}

// D-GF-34 the BRILINEAR read level (twin FieldChainRead.ReadLevel): one level except in a band of FS_CHAIN_BRILINEAR_BAND levels
// around the half step, where the two levels blend; inside floor .. ceil of lambda (the bound's levels hold)
#define FS_CHAIN_BRILINEAR_BAND 0.25
float FieldChainReadLevel(float lam)
{
    float f = floor(lam);
    return f + saturate((lam - f - 0.5) / FS_CHAIN_BRILINEAR_BAND + 0.5);
}

// the weather at chart point xy and footprint wF: Cu cover, deck cover, delta_0, delta_1 (twin FieldChainRead.Sample)
float4 FieldWeatherAt(float3 uvw, float wF)
{
    float4 r = 0.0;
    [branch]
    if (_FsChain.x > 0.5)
    {
        float l = FieldChainReadLevel(FieldChainLambda(wF));
        float4 c = _FsChainCover.SampleLevel(fs_trilinear_clamp_sampler, uvw, l);
        // the heights only where a type has an amount (the deltas are 0 elsewhere: the same result without the second read)
        float4 h = 0.0;
        [branch]
        if (c.x > 0.0 || c.y > 0.0) h = _FsChainHeight.SampleLevel(fs_trilinear_clamp_sampler, uvw, l);
        // a cover below half the state's 8-bit step is the trilinear tail of an empty texel: 0 (FS_CHAIN_COVER_MIN)
        float2 a = saturate(c.xy);
        a = a < FS_CHAIN_COVER_MIN ? 0.0 : a;
        r = float4(a, c.x > 0.0 ? h.x / c.x - _FsChainBase.x : 0.0, c.y > 0.0 ? h.y / c.y - _FsChainBase.y : 0.0);
    }
    return r;
}

float4 FieldWeather(float2 xy, float wF)
{
    return FieldWeatherAt(FieldChainUvw(xy), wF);
}

// THE CHAIN CELL'S BOUNDS (empty-cell skip and slab ranges; twin FieldChainRead.Bound): every level a march sample within FS_EMPTY_CLEAR_MAX_M
// of the ray can read (floor(r(wF)) .. ceil(r(wF + dw/dt x the cap)), r the brilinear read level), at each the four texels of the bilinear cell around the
// sample (4 loads; SM5 Gather has no mip): the covers' min / max per type, the deltas' min / max over the texels with amount > 0 (lo 1e30,
// hi -1e30 where none), and the distance (m, a lower bound) the sample can move before it leaves any of those cells or its face.
struct FsChainBound
{
    float2 hi, lo;      // Cu, deck cover
    float2 dLo, dHi;    // delta_0, delta_1
    float edge;         // m
    float2 l;           // the first and last level
    float2 tLo, tHi;    // GPF-1 item 4: the terrain chain's h_eff, Delta over the same texels (twin FieldTerrainChain.Range)
};

FsChainBound FieldChainBound(float3 uvw, float wF, float wFar)
{
    FsChainBound b;
    b.hi = 0.0;
    b.lo = 0.0;
    b.dLo = 1e30;
    b.dHi = -1e30;
    b.edge = 1e4;   // no chain bound: no weather, the empty cell's clear cap (FS_EMPTY_CLEAR_MAX_M)
    b.l = 0.0;
    b.tLo = 1e30;
    b.tHi = -1e30;
    [branch]
    if (_FsChain.x > 0.5)
    {
        // gf-overcast: the levels the brilinear read touches (FieldChainReadLevel is monotonic in wF), not floor .. ceil of lambda: one
        // level instead of two wherever lambda's fraction lies outside the blend band (at grid L0 512 the footprints of 1/8 .. 1/4 L0 texel
        // left the level-0 clamp and paid level 1's twelve loads in every bound)
        int l0 = (int)floor(FieldChainReadLevel(FieldChainLambda(wF))), l1 = (int)ceil(FieldChainReadLevel(FieldChainLambda(wFar)));
        b.l = float2(l0, l1);
        b.lo = 1.0;
        // the face: the read leaves this face's texels where the direction changes face
        float2 pos0 = uvw.xy * _FsChainSize.x - _FsChainSize.y;
        float2 fd = min(pos0, _FsChain.y - pos0);
        b.edge = max(min(fd.x, fd.y), 0.0) * _FsChainSize.z;
        [loop]
        for (int l = l0; l <= l1; l++)
        {
            float s = _FsChainSize.x / (float)(1 << l);
            float2 g = uvw.xy * s - 0.5;
            int2 i0 = (int2)floor(g);
            float2 f = g - (float2)i0;
            b.edge = min(b.edge, min(min(f.x, 1.0 - f.x), min(f.y, 1.0 - f.y)) * _FsChainSize.z * (float)(1 << l));
            // level 0 (every flight view's samples nearer than ~430 km): the same four texels by four gathers instead of eight loads
            // (SM5 gathers read mip 0 only); the texel order is the same in every gather, so cover and height stay paired
            float4 g0x = 0.0, g0y = 0.0, g1x = 0.0, g1y = 0.0, g2x = 0.0, g2y = 0.0;
            [branch]
            if (l == 0)
            {
                float3 at0 = float3(((float2)i0 + 1.0) / _FsChainSize.x, uvw.z);
                g0x = _FsChainCover.GatherRed(fs_point_clamp_sampler, at0);
                g0y = _FsChainCover.GatherGreen(fs_point_clamp_sampler, at0);
                g1x = _FsChainHeight.GatherRed(fs_point_clamp_sampler, at0);
                g1y = _FsChainHeight.GatherGreen(fs_point_clamp_sampler, at0);
                g2x = _FsChainTerrain.GatherRed(fs_point_clamp_sampler, at0);
                g2y = _FsChainTerrain.GatherGreen(fs_point_clamp_sampler, at0);
            }
            [unroll]
            for (int k = 0; k < 4; k++)
            {
                float4 c, h;
                float2 tr;
                [branch]
                if (l == 0)
                {
                    c = float4(g0x[k], g0y[k], 0.0, 0.0);
                    h = float4(g1x[k], g1y[k], 0.0, 0.0);
                    tr = float2(g2x[k], g2y[k]);
                }
                else
                {
                    int4 at = int4(i0.x + (k & 1), i0.y + (k >> 1), (int)uvw.z, l);
                    c = _FsChainCover.Load(at);
                    h = _FsChainHeight.Load(at);
                    tr = _FsChainTerrain.Load(at);
                }
                b.tLo = min(b.tLo, tr);
                b.tHi = max(b.tHi, tr);
                float2 a = saturate(c.xy);
                b.hi = max(b.hi, a);
                b.lo = min(b.lo, a);
                if (c.x > 0.0)
                {
                    float d = h.x / c.x - _FsChainBase.x;
                    b.dLo.x = min(b.dLo.x, d);
                    b.dHi.x = max(b.dHi.x, d);
                }
                if (c.y > 0.0)
                {
                    float d = h.y / c.y - _FsChainBase.y;
                    b.dLo.y = min(b.dLo.y, d);
                    b.dHi.y = max(b.dHi.y, d);
                }
            }
        }
    }
    return b;
}

// GPF-1 item 4 THE TERRAIN CHAIN (twin Chain/FieldTerrainChain.cs; DESIGN-GPU-FIELD rev 3 3.1): h_eff and Delta = h_real - h_eff (RGHalf) on
// the weather chain's layout (the same uvw at every level), box mips, read like the weather (trilinear at lambda). _FsTerrainInfo: x 1 =
// on (0: the flat field of FS1-FS20, no read, ground _FqVertical.y), y the blend depth H_b (m), z 1 = the noise footprint's chart Jacobian
// beyond the chart's rect (the game host; FieldChartFoot), w the largest lift of the lift max chain (m; FieldShellLift's extended sphere).
// (_FsChainTerrain and _FsTerrainInfo are declared with the weather chain above: FieldChainBound reads the terrain's ranges.)
#define FS_CHART_RIM_M 32000.0           // the rim inside the chart's rect over which the Jacobian ramps in (GF3's coarse rim)

// GF3 (D-GF-1 F9) THE NOISE'S FOOTPRINT BEYOND THE CHART: the chart's x is compressed by cos(lat) / cos(lat0) away from its equator (the
// noise is read in chart metres), so beyond the chart's rect (ramped in over FS_CHART_RIM_M inside it) the footprint grows by that Jacobian.
// GPF-1: the weather and the terrain come from the chains everywhere; the noise stays in the chart until GPF-2.
float FieldChartFoot(float2 xy, float w)
{
    [branch]
    if (_FsTerrainInfo.z > 0.5)
    {
        float2 size = 1.0 / _FsMapRect.zw;
        float2 lo = xy - _FsMapRect.xy, hi = _FsMapRect.xy + size - xy;
        float wc = saturate(1.0 - min(min(lo.x, hi.x), min(lo.y, hi.y)) / FS_CHART_RIM_M);
        float j = _MarchPlaceLat.y / max(_MarchPlaceLat.z * cos(_MarchPlaceLat.x + xy.y / max(_MarchPlaceLat.z, 1.0)), 1e-3 * _MarchPlaceLat.z);
        w *= lerp(1.0, max(j, 1.0), wc);
    }
    return w;
}

// S0 P17 THE VERTICAL CHANNELS (twin FieldVerticalMap / FieldTerrainChain.Sample; S0-PLAN P17) at chain point uvw and footprint wF with the
// weather's deltas dl: (delta_0, delta_1, h_eff, Delta), the terrain chain read at lambda(wF) (GPF-1 item 4); off: (0, 0, ground, 0), the
// identity.
float4 FieldVertAt(float3 uvw, float wF, float2 dl)
{
    float4 v = float4(0.0, 0.0, _FqVertical.y, 0.0);
    [branch]
    if (_FsTerrainInfo.x > 0.5)
    {
        v.zw = _FsChainTerrain.SampleLevel(fs_trilinear_clamp_sampler, uvw, FieldChainReadLevel(FieldChainLambda(wF)));
        v.xy = dl;
    }
    return v;
}

// GPF-1 item 4 THE LIFT MAX CHAIN (twin FieldTerrainChain.LiftBlock; D-GF-20 (2)): per texel of every level the largest lift of a type's
// cloud material above its flat slab top that a read at that level or finer can give in the texel's area (R16F, written by the chain's
// lift pass after every bake). The 2 x 2 texels at level l around uvw bound the lift of every point within marginM (m at R, a lower bound:
// the point's distance to the block's edge, at least half a level-l texel, x the face-and-gutter metric FS_LIFT_METRIC).
Texture2DArray<float> _FsChainLift;
#define FS_LIFT_WALK 32                  // twin FieldRayMarch.LiftWalk
#define FS_LIFT_STEP_LEVEL 2             // the in-march lift step's coarsest-of level (twin DensityFieldSlice.LiftStepLevel)
#define FS_LIFT_METRIC 0.785642          // twin FieldTerrainChain.WalkMetric: 0.5555 / 0.7071 on _FsChainSize.z

float FieldLiftBlock(float3 uvw, int l, out float marginM)
{
    int s = (int)_FsChainSize.x >> l;
    float2 g = uvw.xy * (float)s - 0.5;
    int2 i0 = (int2)floor(g);
    float2 f = g - (float2)i0;
    float m = 0.0;
    [unroll]
    for (int k = 0; k < 4; k++)
        m = max(m, _FsChainLift.Load(int4(clamp(i0 + int2(k & 1, k >> 1), int2(0, 0), int2(s - 1, s - 1)), (int)uvw.z, l)));
    float2 t = min(f + 0.5, 1.5 - f);
    marginM = min(t.x, t.y) * (float)(1 << l) * (_FsChainSize.z * FS_LIFT_METRIC);
    return m;
}

// the largest lift anywhere (0: none, or no chain / terrain)
float FieldLiftMax()
{
    return _FsTerrainInfo.x > 0.5 && _FsChain.x > 0.5 ? _FsTerrainInfo.w : 0.0;
}

// the walk's level (twin FieldRayMarch.LiftLevel): the coarsest of the level whose half texel covers remM in the walk's remaining stretches
// and ceil(lambda) at the walk's far end (a level-L texel bounds the reads at every level <= L)
int FieldLiftLevel(float remM, int left, float lamFar)
{
    float need = remM / (max((float)left, 1.0) * 0.5 * _FsChainSize.z * FS_LIFT_METRIC);
    int l = need > 1.0 ? (int)ceil(log2(need)) : 0;
    return clamp(max(l, (int)ceil(lamFar)), 0, (int)_FsChain.z - 1);
}

// THE MARCH SEGMENT OVER LIFTED TILES (twin FieldRayMarch.ShellLift): the march shell stays the flat layer's (a0, a1 its top sphere's
// roots; hitFlat whether the ray meets it). With the map on and a lift somewhere, the ray's first entry is searched from the extended top
// sphere (flat top + the largest lift) forward to the flat entry, in stretches (GPF-1 item 4: the lift max chain's 2 x 2 block at the walk's
// level, FieldLiftLevel; a stretch of marginM ray metres moves the point by at most marginM at R), each against the top sphere raised by
// the block's lift; the last exit backward from the extended exit to the flat exit the same way. A ray that meets no lift keeps a0 / a1 bit
// for bit (sea views march as before); the walk's cap takes the extended sphere's roots (conservative). Returns whether the ray has a segment.
bool FieldShellLift(float3 d, float b, bool hitFlat, float a0, float a1, out float e0, out float e1)
{
    e0 = a0;
    e1 = a1;
    [branch]
    if (!(FieldLiftMax() > 0.0)) return hitFlat;
    float r = _MarchShellR.x, c = _MarchShellC.x, lm = FieldLiftMax();
    float x0, x1;
    if (!MarchSphere(d, b, r + lm, c - lm * (2.0 * r + lm), x0, x1) || x1 < 0.0) return hitFlat;
    bool flatOk = hitFlat && a1 >= 0.0;
    // entry
    float stop = flatOk ? max(a0, 0.0) : x1;
    float t = max(x0, 0.0), ent = stop;
    bool done = false, any = flatOk;
    float lamFar = FieldChainLambda(FieldChartFoot(FieldChart(stop, d, b).xy, MarchFootprint(stop)));
    [loop]
    for (int i = 0; i < FS_LIFT_WALK; i++)
    {
        if (!(t < stop))
        {
            done = true;
            break;
        }
        float mg;
        float l = FieldLiftBlock(FieldChainUvw(FieldChart(t, d, b).xy), FieldLiftLevel(stop - t, FS_LIFT_WALK - i, lamFar), mg);
        float tn = min(t + mg, stop);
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
    lamFar = FieldChainLambda(FieldChartFoot(FieldChart(x1, d, b).xy, MarchFootprint(x1)));
    [loop]
    for (int j = 0; j < FS_LIFT_WALK; j++)
    {
        if (!(t > stopB))
        {
            done = true;
            break;
        }
        float mg;
        float l = FieldLiftBlock(FieldChainUvw(FieldChart(t, d, b).xy), FieldLiftLevel(t - stopB, FS_LIFT_WALK - j, lamFar), mg);
        float tp = max(t - mg, stopB);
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
// (c_0 + c_1) with the weather's covers and deltas wx (the chain at level 0, GPF-1), delta_0 where both are 0 (twin
// FieldVerticalMap.FrameOffset). Type 0's delta_0 alone made the deck slide through the slices where only the deck holds cloud.
float FieldFrameOffset(float4 wx)
{
    float sum = wx.x + wx.y;
    return sum > 0.0 ? (wx.x * wx.z + wx.y * wx.w) / sum : wx.z;
}

// The light volume's frame (twin FieldVerticalMap.FrameZ / RealZ): z_v = TtInverse(z) - the frame offset, and back. Off: z.
// GPF-1: the frame at a chart point (h_eff, Delta, the offset) costs one chain read (FieldWeather) and one terrain read; a caller that
// carries several heights at ONE point takes it once (FieldFrameAt) and converts with FieldFrameZOf / FieldRealZOf (same results).
struct FsFrame
{
    float hEff, dReal, off;
};

// GF-BLOCKS (D-GF-51; twin FieldVerticalMap.Frame with footM): the frame read at footprint w (m) on the chains; the light volume's
// cascade c lays its columns in the frame at its fill footprint (CloudFieldLight.cginc FieldLvFillFoot) and stores it per column
// (_FsLvFrame, read by FieldLvSample). w 0: the level-0 frame (the near tap's paths).
FsFrame FieldFrameAtFoot(float2 xy, float w)
{
    FsFrame f;
    f.hEff = 0.0;
    f.dReal = 0.0;
    f.off = 0.0;
    [branch]
    if (_FsTerrainInfo.x > 0.5)
    {
        float3 uvw = FieldChainUvw(xy);
        float4 wx = FieldWeatherAt(uvw, w);
        float4 vm = FieldVertAt(uvw, w, wx.zw);
        f.hEff = vm.z;
        f.dReal = vm.w;
        f.off = FieldFrameOffset(wx);
    }
    return f;
}

FsFrame FieldFrameAt(float2 xy)
{
    return FieldFrameAtFoot(xy, 0.0);
}

float FieldFrameZOf(FsFrame f, float z)
{
    return _FsTerrainInfo.x > 0.5 ? TtInverse(z, f.hEff, f.dReal, _FsTerrainInfo.y) - f.off : z;
}

float FieldRealZOf(FsFrame f, float zv)
{
    return _FsTerrainInfo.x > 0.5 ? TtForward(zv + f.off, f.hEff, f.dReal, _FsTerrainInfo.y) : zv;
}

float FieldFrameZ(float2 xy, float z)
{
    return FieldFrameZOf(FieldFrameAt(xy), z);
}

float FieldRealZ(float2 xy, float zv)
{
    return FieldRealZOf(FieldFrameAt(xy), zv);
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
    float keepLv = g_fsLv, keepLh = g_fsLh;
    float clearM;
    // (FS15 (1): the near tap reads at the view's footprint wF, with the far soft mean as the view sample)
    float4 s = FieldSample(p, wF, tap ? 0.0 : delta, v, !tap, clearM);
    if (tap)
    {
        g_fsLv = keepLv;
        g_fsLh = keepLh;
    }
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
    g_fsLh = 1e30;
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
#define MARCH_OVERLAP_LH (g_fsLh)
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
