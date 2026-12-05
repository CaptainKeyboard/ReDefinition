// F4's minimal march (S0 package P05; P4-v4 2.0, R4, R11-R13, "Step allocator and the entry regime", 3.1 (a), 3.3 P1, WP1/WP3 cut to
// S0's poses; DECISIONS D2, D3, D3-P02, D4, D12; INTEGRATION C1, C22, C23). ONE march at the internal resolution, ONE integrator state per
// pixel (P02's CoverageMarchStep), the field of variant (i) (P04's FieldQueryProcedural + P04c's CloudSitesListSample), in the
// BODY-CENTRED frame (origin body centre, body-fixed axes, metres). Every camera (flight, map view, tracking station) uses this code: the
// host converts the scaled-space pose x 6000 in double before it fills the constants (R4).
//
// NOT in P05 (named so nobody mistakes the stand-ins for the plan's parts): light (P06: CloudLight before Step(), nodes 0 / 0.5 / 1.5 / 3,
// the entry regime's piecewise-linear J integral; here a FLAT STAND-IN J, constant RGB, so the node integral equals the constant), media
// (fog / precipitation: CoverageMediaNone), per-step aerial perspective (P33), IC-6 and tau_px50 / S_px50 (P29), the L-tile read, the
// upscaler helpers (I5-1 / I5-2, step 6). The field is P03's PAINTED STUB I1 ("stub"); its local chart (MarchStubChart) is P03's frame
// and is replaced with the generator's cubed sphere (P17 / P20).
//
// Precision (P4-v4 "Floating origin and precision"): the camera position o arrives as two floats (hi + lo, split in double on the CPU);
// c = |o|^2 - r^2 of every sphere comes from the CPU in double; ray / sphere by the perpendicular form disc = r^2 - |o - b d|^2 (Haines et
// al., Ray Tracing Gems 2019, ch. 7) with the stable root pair t1 = q, t2 = c / q; the sample altitude from c_R + t (2 b + t) (no |p| of a
// 6e5 m vector minus R); the chart from camera-to-place offsets computed in double. Sample points stay camera-relative floats.
//
// CPU twins: src/Atmospheres/CloudRender/ (MarchFrame: constants and the shell intersection in float and double; StepAllocator: the
// opacity bound and the step rule; MotionVectorRule: D12's per-pixel vector choice and the reprojection). Tests:
// tests/ReDefinition.Tests/Atmospheres/CloudRender/MarchTests.cs.

#ifndef REDEFINITION_CLOUD_MARCH_INCLUDED
#define REDEFINITION_CLOUD_MARCH_INCLUDED

#include "CoverageMarch.cginc"
#include "FieldQueryProcedural.cginc"
#include "CloudSites.cginc"

#define MARCH_FAR 1e30
// P5's asymmetry for the exit rule's transport mean free path l* = 1 / ((1 - g) k) (P4-v4 "LOOP VARIABLES m AND entry index").
#define MARCH_G 0.85
#define MARCH_ENTRY_M 0.3
#define MARCH_EXIT_MD 0.01

// ---------------------------------------------------------------- constants (host: MarchFrame.Constants)
float4 _MarchCamHi;       // xyz camera position in the body frame, float hi part
float4 _MarchCamLo;       // xyz lo part (o = hi + lo, split in double)
float4 _MarchCamFwd;      // xyz unjittered forward (body frame)
float4 _MarchCamRight;    // xyz right, w tan(half fov x)
float4 _MarchCamUp;       // xyz up, w tan(half fov y)
float4 _MarchTarget;      // internal width, height, jitter x, y (internal px; the rays follow the jittered projection)
float4 _MarchShellC;      // c = |o|^2 - r^2 in double -> float: x top of the shell, y bottom of the shell, z ground (body radius), w 0
float4 _MarchShellR;      // x r_top, y r_bottom, z body radius R, w 0
float4 _MarchPlaceE;      // xyz unit east at the stub place, w dot(o, E) (double -> float)
float4 _MarchPlaceN;      // xyz unit north at the place (local ray direction), w 0
float4 _MarchPlaceU;      // xyz unit up at the place (local ray direction), w 0
float4 _MarchPlaceA;      // xyz the equator point of the place's meridian, w dot(o, A)
float4 _MarchPlaceP;      // xyz the body's north pole, w dot(o, P)
float4 _MarchPlaceLat;    // x latitude of the place (rad), y R cos(lat0), z R, w 0
float4 _MarchBounds;      // xyz centre of the occupied region's bounding sphere minus o (double -> float), w its radius (ColumnBounds stand-in)
float4 _MarchFootprint;   // x theta_disp (rad/px), y theta_int, z k_lod, w blend to w_int (0 = w_lvl; frame cut / warp / mask, P4-v4 2.0)
float4 _MarchStep;        // x alpha_max, y c_step, z h_cell (m), w minimum step (m)
float4 _MarchLimits;      // x N_max, y T_min, z re-queries per step, w STBN slice (frame index mod slices)
float4 _MarchLight;       // xyz the flat stand-in J (P06 replaces it with CloudLight), w omega0 of the liquid cloud material
float4 _MarchOverlap;     // x L_v (body metres), y 0, z 0, w 0
float4 _MarchSites;       // xy 0, z site spacing (m), w 0
float4 _MarchSiteGrid;    // the site lists' grid (SiteListLayout.Grid)
float4 _MarchMeasure;     // MEASUREMENT ONLY (R30): x = 1 skips the Cu site query (cost split); y = 1 the withdrawn h_cell = max(h, w); 0 in product

Texture3D<float> _MarchStbn;   // spatio-temporal blue noise, point-loaded
float4 _MarchStbnSize;         // size x, y, slices, 0
StructuredBuffer<CloudSiteEntry> _SiteEntries;
ByteAddressBuffer _SiteHeads;

// ---------------------------------------------------------------- rays and spheres

// The unit ray of internal pixel (px, py) (pixel centres at +0.5) through the jittered projection, body frame.
float3 MarchRay(float2 pixel)
{
    float2 s = (pixel + _MarchTarget.zw) / _MarchTarget.xy * 2.0 - 1.0;
    return normalize(_MarchCamFwd.xyz + s.x * _MarchCamRight.w * _MarchCamRight.xyz + s.y * _MarchCamUp.w * _MarchCamUp.xyz);
}

// b = dot(o, d) with o = hi + lo.
float MarchB(float3 d)
{
    return dot(_MarchCamHi.xyz, d) + dot(_MarchCamLo.xyz, d);
}

// Perpendicular form: disc = r^2 - |o - b d|^2, (o - b d) = (hi - b d) + lo.
float MarchDisc(float3 d, float b, float r)
{
    float3 q = (_MarchCamHi.xyz - b * d) + _MarchCamLo.xyz;
    return r * r - dot(q, q);
}

// The ray's interval inside a sphere (t0 <= t1, may be negative); false when it misses. c = |o|^2 - r^2 from the CPU in double.
bool MarchSphere(float3 d, float b, float r, float c, out float t0, out float t1)
{
    float disc = MarchDisc(d, b, r);
    t0 = MARCH_FAR;
    t1 = -MARCH_FAR;
    if (disc < 0.0) return false;
    float s = sqrt(disc);
    float q = -(b + (b >= 0.0 ? s : -s));
    float ta = q;
    float tb = q != 0.0 ? c / q : 0.0;
    t0 = min(ta, tb);
    t1 = max(ta, tb);
    return true;
}

// Altitude above R of the point o + t d: (c_R + t (2 b + t)) / (|p| + R) (P4-v4 precision line; c_R in double).
float MarchAltitude(float t, float b)
{
    float num = _MarchShellC.z + t * (2.0 * b + t);
    float p2 = _MarchShellR.z * _MarchShellR.z + num;
    return num / (sqrt(max(p2, 0.0)) + _MarchShellR.z);
}

// P03's local chart of the stub = StubPlace.ToLocal (equirectangular about the place): x = R cos(lat0) atan2(p.E, p.A), y = R (atan2(p.P,
// sqrt(p.A^2 + p.E^2)) - lat0), z = altitude; p.axis = dot(o, axis) (double) + t dot(d, axis). CloudSitesAtan2 (accurate, P04c), not the
// intrinsic. Twin: MarchConstants.StubChart; reference PlaceFrame.Chart (MarchTests).
float3 MarchStubChart(float t, float3 d, float b)
{
    float e = _MarchPlaceE.w + t * dot(d, _MarchPlaceE.xyz);
    float a = _MarchPlaceA.w + t * dot(d, _MarchPlaceA.xyz);
    float pz = _MarchPlaceP.w + t * dot(d, _MarchPlaceP.xyz);
    return float3(_MarchPlaceLat.y * CloudSitesAtan2(e, a), _MarchPlaceLat.z * (CloudSitesAtan2(pz, sqrt(a * a + e * e)) - _MarchPlaceLat.x),
        MarchAltitude(t, b));
}

// ---------------------------------------------------------------- footprint and step rule

// w(t) = lerp(k_lod theta_disp t, theta_int t, blend) (P4-v4 2.0, D2).
float MarchFootprint(float t)
{
    return lerp(_MarchFootprint.z * _MarchFootprint.x, _MarchFootprint.y, _MarchFootprint.w) * max(t, 0.0);
}

// Expected relative opacity of a step of length delta for one sample, with Step()'s own forms (media none in S0).
float MarchStepOpacity(CoverageSample x, float delta)
{
    float ci = CoverageMarchProjectedCover(x.cVol, delta, x.lPar);
    float d = CoverageMarchStepDepth(x.cVol, ci, x.k, delta, x.lPar);
    return ci * (1.0 - CoverageMarchStepFactor(d, x.r));
}

// (a) the largest delta in [lo, hi] with opacity <= alpha_max (6 halvings in log delta, the lower end kept: within (hi / lo)^(1/64) of the
// bound, never above it); hi when hi already satisfies it; lo when even lo does not.
float MarchOpacityBound(CoverageSample x, float lo, float hi)
{
    float r = hi;
    if (MarchStepOpacity(x, hi) > _MarchStep.x)
    {
        float a = log(max(lo, 1e-6));
        float bh = log(max(hi, 1e-6));
        [unroll]
        for (int i = 0; i < 6; i++)
        {
            float mid = 0.5 * (a + bh);
            if (MarchStepOpacity(x, exp(mid)) > _MarchStep.x) bh = mid;
            else a = mid;
        }
        r = exp(a);
    }
    return r;
}

// (b) c_step w(t) and (c) h_cell / |cos zenith| (zenith from the local up at the sample). h_cell = the shell's vertical cell, >= 4
// cells across the cloud shell at every footprint, never grown with the lateral footprint (DECISIONS D3-P05; P4-v4 R4, R14 "map nadir
// >= 4 steps"). _MarchMeasure.y = 1 (MEASUREMENT ONLY) restores P05 run 2's withdrawn h_cell = max(shell / 4, w) to separate its cost.
void MarchGeometricBounds(float t, float cosZenith, out float bB, out float bC)
{
    float w = MarchFootprint(t);
    float hc = _MarchMeasure.y > 0.5 ? max(_MarchStep.z, w) : _MarchStep.z;
    bB = _MarchStep.y * w;
    bC = hc / max(abs(cosZenith), 1e-3);
}

float MarchGeometricBound(float t, float cosZenith)
{
    float bB, bC;
    MarchGeometricBounds(t, cosZenith, bB, bC);
    return min(bB, bC);
}

// The floor max(min step, w / 4), yielded to (a) while m < 1 (entry regime).
float MarchFloor(float t, float m)
{
    return m < 1.0 ? _MarchStep.w : max(_MarchStep.w, 0.25 * MarchFootprint(t));
}

// ---------------------------------------------------------------- the I2 sample of the stub (variant (i))

CoverageSample MarchQuery(float t, float3 d, float b, float delta, out bool any)
{
    float3 p = MarchStubChart(t, d, b);
    float wF = MarchFootprint(t);
    // the ray direction in the chart's frame (for L_par and the site chord): local east / north / up components.
    float3 v = float3(dot(d, _MarchPlaceE.xyz), dot(d, _MarchPlaceN.xyz), dot(d, _MarchPlaceU.xyz));
    FqResult q = FieldQueryProcedural(p, wF, delta, v);
    float4 site = 0.0;
    if (_MarchMeasure.x < 0.5 && ((q.count > 0 && q.p0.kind == FQ_KIND_SITES) || (q.count > 1 && q.p1.kind == FQ_KIND_SITES)))
        site = CloudSitesListSample(_SiteEntries, _SiteHeads, _MarchSiteGrid, _MarchSites.z, p, wF, v);
    float4 s = FieldQueryCombine(q, site.x, site.w);
    CoverageSample x;
    x.cVol = s.x;
    x.k = s.y;
    x.r = s.z;
    x.lPar = max(s.w, COVERAGE_MARCH_TINY_LENGTH);
    x.omega0 = _MarchLight.w;
    any = s.x > 0.0;
    return x;
}

// ---------------------------------------------------------------- the march

struct MarchOut
{
    float4 colour;   // C_fog (rgb, the background's display law: Gamma, G0R C05), a = 1 - T
    float dc;        // transmittance-weighted mean depth (m along the ray; P6's definition; MV, depth writes)
    float samples;   // field queries of the pixel (re-queries included)
    float capHit;    // 1 when N_max ended the loop and the remainder was integrated in one step
    float entries;   // entry index at the end (m passed 0.3)
    float4 steps;    // debug (R30): re-queries, steps bound by (a), by (b), by (c); floor / segment end = the rest of the steps
};

struct MarchLoop
{
    CoverageMarchState s;
    float m, quiet, lStar, entries, n, dSum, wSum, tLast, hLast;
    float4 bound;    // re-queries, (a), (b), (c) counts
    bool cloudBefore;
};

void MarchApply(inout MarchLoop L, CoverageSample x, bool any, float ts, float h, float delta, float3 d, float cosZenith)
{
    if (!any) return;
    // Exponential-random overlap with the last cloudy sample (P3-v4 2.2; L_h(phi) stand-in = the sample's L_par, I2 delivers no L_h yet).
    float alpha = 1.0;
    if (L.cloudBefore)
    {
        float dt = ts - L.tLast;
        float dz = h - L.hLast;
        float dxPerp = sqrt(max(dt * dt - dz * dz, 0.0));
        alpha = CoverageMarchOverlapAlpha(dz, _MarchOverlap.x, dxPerp, x.lPar);
    }
    float tBefore = CoverageMarchExpectedTransmittance(L.s);
    CoverageStepResult r = CoverageMarchStep(L.s, x, delta, alpha, _MarchLight.xyz, CoverageMediaNone());
    float drop = max(tBefore - r.T, 0.0);
    L.dSum += drop * ts;
    L.wSum += drop;
    float md = r.ci * r.d;
    float mOld = L.m;
    L.m += md;
    if (mOld < MARCH_ENTRY_M && L.m >= MARCH_ENTRY_M) L.entries += 1.0;
    if (x.k > 0.0) L.lStar = 1.0 / ((1.0 - MARCH_G) * x.k);
    L.tLast = ts;
    L.hLast = h;
    L.cloudBefore = true;
}

void MarchQuietUpdate(inout MarchLoop L, float md, float delta)
{
    if (md < MARCH_EXIT_MD)
    {
        L.quiet += delta;
        if (L.quiet >= 0.5 * L.lStar)
        {
            L.m = 0.0;
            L.quiet = 0.0;
        }
    }
    else
    {
        L.quiet = 0.0;
    }
}

// One segment [tA, tB] of the ray. xi: the pixel's STBN start offset (the sample sits at xi of every step).
void MarchSegment(inout MarchLoop L, float3 d, float b, float tA, float tB, float xi, out bool capped)
{
    capped = false;
    float t = tA;
    float pred = MARCH_FAR;
    [loop]
    while (t < tB && L.n < _MarchLimits.x)
    {
        // Local up at t for the vertical bound (c).
        float3 pc = (_MarchCamHi.xyz + t * d) + _MarchCamLo.xyz;
        float cosZ = dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0));
        float bB, bC;
        MarchGeometricBounds(t, cosZ, bB, bC);
        float geo = min(bB, bC);
        float dl0 = min(min(geo, pred), tB - t);
        float fl = min(MarchFloor(t, L.m), tB - t);
        float dl = max(dl0, fl);
        // Which bound set the step (debug counts): floor and segment end are left uncounted.
        int which = 0;
        if (!(fl > dl0) && min(geo, pred) <= tB - t)
            which = pred < geo ? 1 : (bB <= bC ? 2 : 3);
        float ts = t + xi * dl;
        bool any;
        CoverageSample x = MarchQuery(ts, d, b, dl, any);
        L.n += 1.0;
        if (any)
        {
            // (a) with this sample; a step that overshoots alpha_max is shortened and re-queried (at most _MarchLimits.z times).
            for (int k = 0; k < (int)_MarchLimits.z; k++)
            {
                float lo = min(MarchFloor(t, L.m), dl);
                float bound = max(MarchOpacityBound(x, lo, dl), lo);
                if (bound >= 0.999 * dl || L.n >= _MarchLimits.x) break;
                dl = bound;
                which = 1;
                ts = t + xi * dl;
                x = MarchQuery(ts, d, b, dl, any);
                L.n += 1.0;
                L.bound.x += 1.0;
                if (!any) break;
            }
        }
        if (which == 1) L.bound.y += 1.0;
        else if (which == 2) L.bound.z += 1.0;
        else if (which == 3) L.bound.w += 1.0;
        float h = MarchAltitude(ts, b);
        float mBefore = L.m;
        MarchApply(L, x, any, ts, h, dl, d, cosZ);
        MarchQuietUpdate(L, L.m - mBefore, dl);
        t += dl;
        // Prediction for the next step: the bound of this sample (cloud persists), else the geometric bound alone.
        pred = any ? max(MarchOpacityBound(x, min(MarchFloor(t, L.m), geo), geo), MarchFloor(t, L.m)) : MARCH_FAR;
        if (CoverageMarchExpectedTransmittance(L.s) < _MarchLimits.y) return;
    }
    if (t < tB && CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)
    {
        // Cap: the remainder in one step at its footprint's level.
        capped = true;
        float dl = tB - t;
        float ts = t + xi * dl;
        bool any;
        CoverageSample x = MarchQuery(ts, d, b, dl, any);
        L.n += 1.0;
        float3 pc = (_MarchCamHi.xyz + ts * d) + _MarchCamLo.xyz;
        MarchApply(L, x, any, ts, MarchAltitude(ts, b), dl, d, dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0)));
    }
}

// The pixel's march: shell [r_bottom, r_top] minus nothing below (segments before and after the bottom sphere), clipped by the occupied
// region's bounding sphere (ColumnBounds stand-in for the stub) and by the merged distance.
MarchOut MarchPixel(uint2 pixel, float mergedDistance)
{
    MarchOut o;
    o.colour = float4(0.0, 0.0, 0.0, 0.0);
    o.dc = MARCH_FAR;
    o.samples = 0.0;
    o.capHit = 0.0;
    o.entries = 0.0;
    o.steps = float4(0.0, 0.0, 0.0, 0.0);

    float3 d = MarchRay(float2(pixel) + 0.5);
    float b = MarchB(d);
    float a0, a1;
    if (!MarchSphere(d, b, _MarchShellR.x, _MarchShellC.x, a0, a1)) return o;
    float g0, g1;
    bool below = MarchSphere(d, b, _MarchShellR.y, _MarchShellC.y, g0, g1);
    float3 bc = _MarchBounds.xyz;
    float bb = dot(bc, d);
    float bd = _MarchBounds.w * _MarchBounds.w - (dot(bc, bc) - bb * bb);
    if (bd < 0.0) return o;
    float bs = sqrt(bd);
    float lo = max(max(bb - bs, 0.0), 0.0);
    float hi = min(bb + bs, mergedDistance);

    float xi = _MarchStbn.Load(int4(pixel.x % (uint)_MarchStbnSize.x, pixel.y % (uint)_MarchStbnSize.y, (uint)_MarchLimits.w, 0));

    MarchLoop L;
    L.s = CoverageMarchStart();
    L.m = 0.0;
    L.quiet = 0.0;
    L.lStar = MARCH_FAR;
    L.entries = 0.0;
    L.n = 0.0;
    L.dSum = 0.0;
    L.wSum = 0.0;
    L.bound = float4(0.0, 0.0, 0.0, 0.0);
    L.tLast = 0.0;
    L.hLast = 0.0;
    L.cloudBefore = false;

    bool capA = false, capB = false;
    // Segment 1: from the shell entry to the bottom sphere (or the shell exit).
    float sA = max(max(a0, 0.0), lo);
    float sB = min(below ? g0 : a1, hi);
    if (below && g1 < 0.0) sB = min(a1, hi);     // the bottom sphere lies behind the camera
    if (below && g0 < 0.0 && g1 >= 0.0) sB = sA; // the camera is below the shell bottom: segment 1 is empty
    if (sB > sA) MarchSegment(L, d, b, sA, sB, xi, capA);
    // Segment 2: after the bottom sphere to the shell exit (behind the ground in S0's poses; the merged distance clips it).
    if (below && g1 >= 0.0 && CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)
    {
        float s2A = max(max(g1, 0.0), lo);
        float s2B = min(a1, hi);
        if (s2B > s2A) MarchSegment(L, d, b, s2A, s2B, xi, capB);
    }

    float T = CoverageMarchExpectedTransmittance(L.s);
    o.colour = float4(L.s.L, 1.0 - T);
    o.dc = L.wSum > 0.0 ? L.dSum / L.wSum : MARCH_FAR;
    o.samples = L.n;
    o.capHit = (capA || capB) ? 1.0 : 0.0;
    o.entries = L.entries;
    o.steps = L.bound;
    return o;
}

#endif // REDEFINITION_CLOUD_MARCH_INCLUDED
