// F4's march, LOOP PART (S0 P05, with the hooks below and D3-P05's floor cap). ONE march at the internal resolution, ONE integrator
// state per pixel (P02's CoverageMarchStep). Shared with the frozen FS1-FS6 field includes of the weather player.
//
// The includer defines BEFORE including this file (after CloudMarchCore.cginc):
//   CoverageSample MarchQuery(float t, float3 d, float b, float delta, out bool any)   the field sample at o + t d for a step of length delta
// and optionally:
//   MARCH_J(x, ts, d, b)              the light J (per unit sigma_s of cloud material) of a cloudy sample, computed BEFORE Step() (C23);
//                                     default: P05's flat stand-in _MarchLight.xyz
//   MARCH_CLEAR_DISTANCE(ts, d, b)    a proven cloud-free distance (m along the ray) around a CLEAR sample at ts (empty-space skipping);
//                                     the next step starts at max(t + delta, ts + clear). Undefined: no skipping (P05 as committed).
//   MARCH_ONE_SITE                    the march as one loop with one field-query site (see MarchPixel below); undefined: MarchSegment.

#ifndef REDEFINITION_CLOUD_MARCH_LOOP_INCLUDED
#define REDEFINITION_CLOUD_MARCH_LOOP_INCLUDED

#ifndef MARCH_J
#define MARCH_J(x, ts, d, b) (_MarchLight.xyz)
#endif
// The vertical overlap length of the last query (the field sets its own value); default the global L_v.
#ifndef MARCH_OVERLAP_LV
#define MARCH_OVERLAP_LV (_MarchOverlap.x)
#endif
// GF-V8b the body width of the last query, the cap of the horizontal overlap length (the field sets its own value). Default 0: a march
// without the field's body width (the unbundled P05 march, no CPU twin) keeps L_par alone, its behaviour before V8 (check finding 4)
#ifndef MARCH_OVERLAP_LH
#define MARCH_OVERLAP_LH (0.0)
#endif

struct MarchOut
{
    float4 colour;   // C_fog (rgb, the background's display law: Gamma, G0R C05), a = 1 - T
    float dc;        // transmittance-weighted mean depth (m along the ray; P6's definition; MV, depth writes)
    float samples;   // field queries of the pixel (re-queries included)
    float capHit;    // 1 when N_max ended the loop and the remainder was integrated in one step
    float entries;   // entry index at the end (m passed 0.3)
    float4 steps;    // debug (R30): re-queries, steps bound by (a), by (b), by (c); floor / segment end = the rest of the steps
    float4 steps2;   // debug split of the rest: steps set by the floor, by the segment end, steps lengthened by a clear skip, 0
    float iters;     // S0 P20 L4-2 the one-site loop's iterations, the ending one included (the work rows' g_workIters; 0 without a segment)
};

struct MarchLoop
{
    CoverageMarchState s;
    float m, quiet, lStar, entries, n, dSum, wSum, tLast, hLast;
    float4 bound;    // re-queries, (a), (b), (c) counts
    float4 bound2;   // floor, segment end, clear skip counts
    bool cloudBefore;
};

void MarchApply(inout MarchLoop L, CoverageSample x, bool any, float ts, float h, float delta, float3 d, float b, float cosZenith)
{
    if (!any) return;
    // Exponential-random overlap with the last cloudy sample (P3-v4 2.2; L_h(phi) stand-in = the sample's L_par, I2 delivers no L_h yet).
    float alpha = 1.0;
    if (L.cloudBefore)
    {
        float dt = ts - L.tLast;
        float dz = h - L.hLast;
        float dxPerp = sqrt(max(dt * dt - dz * dz, 0.0));
        // GF-V8: a far sample is a footprint box; two boxes decorrelate over max(L_par, w), not L_par alone; GF-V8b: the box's pencils
        // leave their body after a body width W, so over max(L_par, min(w, W)) (twin FieldRayMarch.HorizontalOverlapM)
        alpha = CoverageMarchOverlapAlpha(dz, MARCH_OVERLAP_LV, dxPerp, max(x.lPar, min(MarchFootprint(ts), MARCH_OVERLAP_LH)));
    }
    float tBefore = CoverageMarchExpectedTransmittance(L.s);
    float3 J = MARCH_J(x, ts, d, b);
    CoverageStepResult r = CoverageMarchStep(L.s, x, delta, alpha, J, CoverageMediaNone());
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

#if defined(MARCH_ONE_SITE)
// ONE QUERY SITE (the field slice's product march; includers that do not define MARCH_ONE_SITE keep MarchSegment below). The same steps,
// re-queries, clear skips and N_max cap as MarchSegment over both segments, in ONE [loop] whose iterations each make exactly one field
// query: a new step, the shortened re-query of the same step (t not advanced) or one sample of the cap's remainder. MarchQuery and
// MarchApply (with MARCH_J) each have one call site, so the kernel holds one inlined copy of the field query and one of the light
// instead of one per segment and per branch, and lanes in different phases (step, re-query, cap) run the same instructions. The order of
// the queries and of the steps' arithmetic is MarchSegment's. Literal guard: N_max (<= 4096) + two segment switches + two caps of 16,
// times 4 for the light-tap phase (FS12: up to 3 tap points per sample; MARCH_LIGHT_TAP_DONE(x, ts) returns true while more remain).
// FS9 (5c) MARCH_LIGHT_TAP (optional, with MARCH_QUERY_SITE, MARCH_LIGHT_PREPARE, MARCH_LIGHT_TAP_DONE): the light's near tap is a phase of
// this loop: a kept cloudy sample whose J needs a tap (MARCH_LIGHT_PREPARE true) waits one iteration; that iteration's one query is the tap
// (MARCH_QUERY_SITE with tap = true, not counted in N), then the sample is applied with MARCH_J as before. Without it MarchQuery is the
// site and MARCH_J makes its own queries.
// S0 P20 L4-2: the loop's body is CloudMarchLoopBody.cginc (MARCH_BODY_NEXT / MARCH_BODY_END), so the lane-compacted march (MarchQueue,
// ReDefinitionAtmospheresFieldMarchBody.cginc) runs the same body per ray, with MarchPixel's start and result as functions (MarchRayStart,
// MarchLoopStart, MarchRayOut below MarchPixel).
#define MARCH_ONE_SITE_ITERATIONS (4 * (4096 + 2 * 16) + 2)
#define MARCH_PHASE_STEP 0
#define MARCH_PHASE_REQUERY 1
#define MARCH_PHASE_CAP 2
#define MARCH_PHASE_LIGHT 3
#ifndef MARCH_QUERY_SITE
#define MARCH_QUERY_SITE(tap, t, d, b, delta, any) MarchQuery(t, d, b, delta, any)
#endif

// Sub-pixel ray offset of this frame in px (each component in [-0.5, 0.5); the host sets a low-discrepancy sequence per frame, 0 = the
// pixel centre). The temporal reconstruction reprojects the history at the pixel centre, so successive frames sample different points of
// the pixel and the accumulated colour is the pixel's area mean (the cause fix of the static far speckle, FS7-CHECK 4).
float4 _MarchJitter;

// gf-pkg-6 item 1 THE JITTERED RAY'S OWN SCENE DISTANCE. The merged distance (Composite pass 0) belongs to the pixel's CENTRE ray; the
// march's ray is jittered by up to half a pixel (_MarchJitter). Where the centre ray's scene point P lies at or below the shell's bottom
// (the ground under the layers: the body sphere, the scaled planet, terrain), the jittered ray ends at its own first crossing of the sphere
// through P (P's altitude carried; exact for the body sphere): before the crossing such a ray is above P's altitude, after it below the
// layers, so the layers' part of the ray is the jittered ray's own. A point inside or above the shell (a vessel, a peak in the cloud) keeps
// the merged distance; with no geometry the jittered ray still ends at the body sphere. Without this the jittered ray ended at the centre
// ray's ground distance: at 5 000 km half a pixel is ~2.4 km across the ground, so the half of the disc whose jitter pointed inward lost
// the layers' lower part (weather player V8: realised .18-.39 over the 32-frame jitter cycle at fixed inputs, .585 with the jitter off).
float MarchSceneDistance(uint2 pixel, float3 d, float b, float merged)
{
    float rB = _MarchShellR.z;
    float t0, t1;
    if (!(merged < 0.5 * MARCH_FAR))
    {
        if (MarchSphere(d, b, rB, _MarchShellC.z, t0, t1) && t1 > 0.0) return t0 > 0.0 ? t0 : t1;
        return merged;
    }
    float3 dc = MarchRay(float2(pixel) + 0.5);
    float bc = MarchB(dc);
    // |P|^2 - R^2 = (|o|^2 - R^2) + t (2 b + t) with c_R from the CPU in double; P's altitude in the stable form
    float e = _MarchShellC.z + merged * (2.0 * bc + merged);
    float hP = e / (sqrt(max(rB * rB + e, 0.0)) + rB);
    if (hP > _MarchShellR.y - rB) return merged;
    if (MarchSphere(d, b, rB + hP, _MarchShellC.z - hP * (2.0 * rB + hP), t0, t1) && t1 > 0.0) return t0 > 0.0 ? t0 : t1;
    // gf-pkg-6 code check F1: the jittered ray never comes down to P's altitude. Only a point ON the body sphere (a limb pixel whose
    // jittered ray passes over the limb) lets the ray go on to space; any raised point (a wing, a building near the horizon line) ends
    // the ray at its lowest point and no earlier than the merged distance, so no cloud is marched behind solid geometry.
    // [CLAUDE] 50 m: above the altitude error of the stable form at 5 000 km (~5-30 m, GF-PKG-6-CODE-CHECK), below KSC buildings
    if (hP < 50.0) return MARCH_FAR;
    return max(merged, -b);
}

MarchOut MarchPixel(uint2 pixel, float mergedDistance)
{
    MarchOut o;
    o.colour = float4(0.0, 0.0, 0.0, 0.0);
    o.dc = MARCH_FAR;
    o.samples = 0.0;
    o.capHit = 0.0;
    o.entries = 0.0;
    o.steps = float4(0.0, 0.0, 0.0, 0.0);
    o.steps2 = float4(0.0, 0.0, 0.0, 0.0);
    o.iters = 0.0;

    float3 d = MarchRay(float2(pixel) + 0.5 + _MarchJitter.xy);
    float b = MarchB(d);
    // gf-pkg-6 item 1: the scene distance of this (jittered) ray, not of the pixel's centre ray
    mergedDistance = MarchSceneDistance(pixel, d, b, mergedDistance);
    float a0, a1;
#if defined(MARCH_SHELL_LIFT)
    // an includer's lifted shell top (S0 P17: the field over lifted tiles, CloudDensityField.cginc FieldShellLift): the segment's start and
    // end through the shell top (a0, a1 when nothing is lifted, bit for bit)
    bool hitTop = MarchSphere(d, b, _MarchShellR.x, _MarchShellC.x, a0, a1);
    float e0, e1;
    if (!MARCH_SHELL_LIFT(d, b, hitTop, a0, a1, e0, e1)) return o;
    a0 = e0;
    a1 = e1;
#else
    if (!MarchSphere(d, b, _MarchShellR.x, _MarchShellC.x, a0, a1)) return o;
#endif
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
#ifdef MARCH_TAP_XI
    MARCH_TAP_XI(xi);
#endif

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
    L.bound2 = float4(0.0, 0.0, 0.0, 0.0);
    L.tLast = 0.0;
    L.hLast = 0.0;
    L.cloudBefore = false;

    // the two segments: before the bottom sphere (or to the shell exit) and after it (behind the ground in S0's poses)
    float sA = max(max(a0, 0.0), lo);
    float sB = min(below ? g0 : a1, hi);
    if (below && g1 < 0.0) sB = min(a1, hi);     // the bottom sphere lies behind the camera
    if (below && g0 < 0.0 && g1 >= 0.0) sB = sA; // the camera is below the shell bottom: segment 1 is empty
    bool second = below && g1 >= 0.0;
    float s2A = max(max(g1, 0.0), lo);
    float s2B = min(a1, hi);

    float nMax = min(_MarchLimits.x, 4096.0);
    int reqMax = min((int)_MarchLimits.z, 8);
    int seg = -1, phase = MARCH_PHASE_STEP, k = 0, which = 0, kc = 0, ks = 1;
    float t = 0.0, tB = 0.0, pred = MARCH_FAR, dl = 0.0, ts = 0.0, geo = 0.0, cosZ = 1.0, clear = 0.0;
    bool capped = false;
#if defined(MARCH_LIGHT_TAP)
    // the sample waiting for its light tap and the phase it came from
    CoverageSample xPend = (CoverageSample)0;
    int phasePend = MARCH_PHASE_STEP;
#endif
#define MARCH_BODY_NEXT continue
#define MARCH_BODY_END break
    int it = 0;
    [loop]
    for (it = 0; it < MARCH_ONE_SITE_ITERATIONS; it++)
    {
#include "CloudMarchLoopBody.cginc"
    }
#undef MARCH_BODY_NEXT
#undef MARCH_BODY_END
    // S0 P20 L4-2 the iterations run, the ending one included (the lane gate's count)
    o.iters = it < MARCH_ONE_SITE_ITERATIONS ? (float)(it + 1) : (float)MARCH_ONE_SITE_ITERATIONS;

    float T = CoverageMarchExpectedTransmittance(L.s);
    o.colour = float4(L.s.L, 1.0 - T);
    o.dc = L.wSum > 0.0 ? L.dSum / L.wSum : MARCH_FAR;
    o.samples = L.n;
    o.capHit = capped ? 1.0 : 0.0;
    o.entries = L.entries;
    o.steps = L.bound;
    o.steps2 = L.bound2;
    return o;
}

// ---------------------------------------------------------------- S0 P20 L4-2 the ray in parts for the lane-compacted march (MarchQueue)
// MarchPixel's start, loop state and result as functions, so a thread can run several rays in turn (ReDefinitionAtmospheresFieldMarchBody.cginc
// MarchQueueBody). THE SAME EXPRESSIONS AS MarchPixel above, which keeps its own text so the March kernel compiles as before: a change to one
// is made to both.

// The empty result (no segment).
MarchOut MarchNone()
{
    MarchOut o;
    o.colour = float4(0.0, 0.0, 0.0, 0.0);
    o.dc = MARCH_FAR;
    o.samples = 0.0;
    o.capHit = 0.0;
    o.entries = 0.0;
    o.steps = float4(0.0, 0.0, 0.0, 0.0);
    o.steps2 = float4(0.0, 0.0, 0.0, 0.0);
    o.iters = 0.0;
    return o;
}

// The ray's start: the direction, the two segments clipped by the occupied region's bounding sphere and the merged distance, the pixel's
// STBN offset. False: the ray has no segment (the empty result).
bool MarchRayStart(uint2 pixel, float mergedDistance, out float3 d, out float b, out float xi, out float sA, out float sB, out bool second,
                   out float s2A, out float s2B)
{
    xi = 0.0;
    sA = 0.0;
    sB = 0.0;
    second = false;
    s2A = 0.0;
    s2B = 0.0;
    d = MarchRay(float2(pixel) + 0.5 + _MarchJitter.xy);
    b = MarchB(d);
    // gf-pkg-6 item 1: the scene distance of this (jittered) ray, not of the pixel's centre ray
    mergedDistance = MarchSceneDistance(pixel, d, b, mergedDistance);
    float a0, a1;
#if defined(MARCH_SHELL_LIFT)
    // an includer's lifted shell top (S0 P17: the field over lifted tiles, CloudDensityField.cginc FieldShellLift): the segment's start and
    // end through the shell top (a0, a1 when nothing is lifted, bit for bit)
    bool hitTop = MarchSphere(d, b, _MarchShellR.x, _MarchShellC.x, a0, a1);
    float e0, e1;
    if (!MARCH_SHELL_LIFT(d, b, hitTop, a0, a1, e0, e1)) return false;
    a0 = e0;
    a1 = e1;
#else
    if (!MarchSphere(d, b, _MarchShellR.x, _MarchShellC.x, a0, a1)) return false;
#endif
    float g0, g1;
    bool below = MarchSphere(d, b, _MarchShellR.y, _MarchShellC.y, g0, g1);
    float3 bc = _MarchBounds.xyz;
    float bb = dot(bc, d);
    float bd = _MarchBounds.w * _MarchBounds.w - (dot(bc, bc) - bb * bb);
    if (bd < 0.0) return false;
    float bs = sqrt(bd);
    float lo = max(max(bb - bs, 0.0), 0.0);
    float hi = min(bb + bs, mergedDistance);

    xi = _MarchStbn.Load(int4(pixel.x % (uint)_MarchStbnSize.x, pixel.y % (uint)_MarchStbnSize.y, (uint)_MarchLimits.w, 0));
#ifdef MARCH_TAP_XI
    MARCH_TAP_XI(xi);
#endif

    sA = max(max(a0, 0.0), lo);
    sB = min(below ? g0 : a1, hi);
    if (below && g1 < 0.0) sB = min(a1, hi);     // the bottom sphere lies behind the camera
    if (below && g0 < 0.0 && g1 >= 0.0) sB = sA; // the camera is below the shell bottom: segment 1 is empty
    second = below && g1 >= 0.0;
    s2A = max(max(g1, 0.0), lo);
    s2B = min(a1, hi);
    return true;
}

MarchLoop MarchLoopStart()
{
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
    L.bound2 = float4(0.0, 0.0, 0.0, 0.0);
    L.tLast = 0.0;
    L.hLast = 0.0;
    L.cloudBefore = false;
    return L;
}

// The ray's result after its loop of iters iterations.
MarchOut MarchRayOut(MarchLoop L, bool capped, float iters)
{
    MarchOut o;
    o.iters = iters;
    float T = CoverageMarchExpectedTransmittance(L.s);
    o.colour = float4(L.s.L, 1.0 - T);
    o.dc = L.wSum > 0.0 ? L.dSum / L.wSum : MARCH_FAR;
    o.samples = L.n;
    o.capHit = capped ? 1.0 : 0.0;
    o.entries = L.entries;
    o.steps = L.bound;
    o.steps2 = L.bound2;
    return o;
}
#else
// One segment [tA, tB] of the ray. xi: the pixel's STBN start offset (the sample sits at xi of every step).
// FS5 (6) (_MarchRequery.x = 1; default 0 = the rule below unchanged): (a) and the prediction use the closed-form bound (no bisection), and a
// step is re-queried only when its own opacity exceeds _MarchRequery.y x alpha_max. CPU twin: StepAllocator.OpacityBoundClosed /
// KeepStep, FieldColumnUnion.MarchAlpha.
void MarchSegment(inout MarchLoop L, float3 d, float b, float tA, float tB, float xi, out bool capped)
{
    capped = false;
    float t = tA;
    float pred = MARCH_FAR;
    // literal caps beside the host's N_max and re-query count, so a bad upload cannot unbound a loop (4096: above the high-N_max
    // reference cell's 2048)
    float nMax = min(_MarchLimits.x, 4096.0);
    int reqMax = min((int)_MarchLimits.z, 8);
    [loop]
    while (t < tB && L.n < nMax)
    {
        // Local up at t for the vertical bound (c).
        float3 pc = (_MarchCamHi.xyz + t * d) + _MarchCamLo.xyz;
        float cosZ = dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0));
        float bB, bC;
        MarchGeometricBounds(t, cosZ, bB, bC);
        float geo = min(bB, bC);
        float dl0 = min(min(geo, pred), tB - t);
        float fl = min(MarchFloor(t, L.m, cosZ), tB - t);
        // FS2: after a clear sample (no prediction) the floor is the clear-air floor (0 in P05)
        if (pred >= 0.5 * MARCH_FAR) fl = min(max(fl, _MarchFloor2.x), tB - t);
        float dl = max(dl0, fl);
        // Which bound set the step (debug counts): floor and segment end are left uncounted.
        int which = 0;
        if (!(fl > dl0) && min(geo, pred) <= tB - t)
            which = pred < geo ? 1 : (bB <= bC ? 2 : 3);
        float ts = t + xi * dl;
        bool any;
        CoverageSample x = MarchQuery(ts, d, b, dl, any);
        L.n += 1.0;
#ifdef MARCH_CLEAR_DISTANCE
        // A clear first sample: the proven cloud-free distance around it (read before any re-query replaces the query's state).
        float clear = any ? 0.0 : MARCH_CLEAR_DISTANCE(ts, d, b);
#endif
        if (any)
        {
            // (a) with this sample; a step that overshoots alpha_max is shortened and re-queried (at most _MarchLimits.z times).
            for (int k = 0; k < reqMax; k++)
            {
                float lo = min(MarchFloor(t, L.m, cosZ), dl);
                float bound = max(MarchOpacityBound(x, lo, dl), lo);
                if (bound >= 0.999 * dl || L.n >= nMax) break;
                // FS5 (6): under the closed-form rule the step is kept unless its true opacity exceeds kappa alpha_max (a LARGE overshoot)
                if (_MarchRequery.x > 0.5 && MarchStepOpacity(x, dl) <= _MarchRequery.y * _MarchStep.x) break;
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
        else if (fl > dl0) L.bound2.x += 1.0;
        else L.bound2.y += 1.0;
        float h = MarchAltitude(ts, b);
        float mBefore = L.m;
        MarchApply(L, x, any, ts, h, dl, d, b, cosZ);
        MarchQuietUpdate(L, L.m - mBefore, dl);
#ifdef MARCH_CLEAR_DISTANCE
        if (ts + clear > t + dl) L.bound2.z += 1.0;
        t = max(t + dl, ts + clear);
#else
        t += dl;
#endif
        // Prediction for the next step: the bound of this sample (cloud persists), else the geometric bound alone.
        pred = any ? max(MarchOpacityBound(x, min(MarchFloor(t, L.m, cosZ), geo), geo), MarchFloor(t, L.m, cosZ)) : MARCH_FAR;
        // NaN-safe stop (FS4-PLAUSIBILITY): a NaN transmittance ends the march instead of running to N_max
        if (!(CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)) return;
    }
    if (t < tB && CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)
    {
        // Cap: the remainder in _MarchFloor2.y equal steps (one in P05; FS2: several filtered samples instead of one point sample of the
        // whole remainder, FS1-CHECK rank 2), each at its footprint's level; literal cap 16.
        capped = true;
        int ks = clamp((int)_MarchFloor2.y, 1, 16);
        float dl = (tB - t) / ks;
        [loop]
        for (int kc = 0; kc < ks; kc++)
        {
            float ts = t + xi * dl;
            bool any;
            CoverageSample x = MarchQuery(ts, d, b, dl, any);
            L.n += 1.0;
            float3 pc = (_MarchCamHi.xyz + ts * d) + _MarchCamLo.xyz;
            MarchApply(L, x, any, ts, MarchAltitude(ts, b), dl, d, b, dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0)));
            t += dl;
            if (!(CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)) break;
        }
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
    o.steps2 = float4(0.0, 0.0, 0.0, 0.0);
    o.iters = 0.0;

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
#ifdef MARCH_TAP_XI
    MARCH_TAP_XI(xi);
#endif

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
    L.bound2 = float4(0.0, 0.0, 0.0, 0.0);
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
    o.steps2 = L.bound2;
    return o;
}
#endif // MARCH_ONE_SITE

#endif // REDEFINITION_CLOUD_MARCH_LOOP_INCLUDED
