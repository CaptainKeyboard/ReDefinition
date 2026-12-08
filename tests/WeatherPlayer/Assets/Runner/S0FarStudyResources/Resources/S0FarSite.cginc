// S0 package P04g, PHASE 2 (player only; no production file changed): SR-K, the sub-ray site enumeration for mid / far footprints
// (.local/work/s0/P04g-STUDY.md sections 6 and 10, with P04g-CHECK.md part B). Per pixel and shell segment, K x K parallel sub-rays across
// the display footprint (a regular grid shifted by ONE per-pixel per-frame offset (u, v) from two decorrelated STBN slices), the sites of
// a world-tile site cache (tiles of 8 x 8 lattice cells, each site once) walked along the segment's chart track, per candidate site the
// exact chord of every sub-ray in the site's offset range (bounding-box or exact per-row prefilter of the projected uncut ellipsoid), and
// per sub-ray tau += kappa L (additive; the union variant SR8L keeps a running interval). alpha = mean(1 - exp(-tau)).
// The per-variant pixel function is S0FarSiteCore.cginc, included once per variant by ReDefinitionS0FarStudy.compute.
// Geometry: the sub-ray j at offset o_j (internal pixels) is the central ray (direction d) moved by t o_j . (dMarchRay / dpixel) in the body
// frame (view; a parallel bundle locally, as REF's sub-rays to first order) or by t_g o_j . (dMarchRay / dpixel) (sun pass from the
// ground point at t_g); the chart is linearised at one parameter t_s per site (the closest approach of the track for slant rays, the site
// centre's altitude for steep ones): P_j(tau) = P(t_s) + J o_j + D tau, J and D from the chart Jacobian (FarChartJV).

#ifndef S0_FAR_SITE_INCLUDED
#define S0_FAR_SITE_INCLUDED

#define SR_TILE_CELLS 8
#define SR_CAP 64

StructuredBuffer<CloudSiteEntry> _SrTiles;   // tile t's sites at [t * SR_CAP, t * SR_CAP + count); sx0 / sy0 = the site's lattice cell
StructuredBuffer<uint> _SrTileCount;
float4 _Sr;    // x tiles per period axis, y tile side (m), z largest horizontal site semi-axis + 1 m, w max track chunks per segment
float4 _Sr2;   // xyz the sun direction (body frame, unit), w 0
float4 _Sr3;   // x STBN slice offset of u, y of v; z, w 0

// ---------------------------------------------------------------- chart of a camera-relative body point (MarchStubChart generalised)

// v = point - camera (body frame). The same arithmetic as MarchStubChart / MarchAltitude for v = t d.
float3 FarChartV(float3 v)
{
    float e = _MarchPlaceE.w + dot(v, _MarchPlaceE.xyz);
    float a = _MarchPlaceA.w + dot(v, _MarchPlaceA.xyz);
    float pz = _MarchPlaceP.w + dot(v, _MarchPlaceP.xyz);
    float ov = dot(_MarchCamHi.xyz, v) + dot(_MarchCamLo.xyz, v);
    float num = _MarchShellC.z + 2.0 * ov + dot(v, v);
    float p2 = _MarchShellR.z * _MarchShellR.z + num;
    float alt = num / (sqrt(max(p2, 0.0)) + _MarchShellR.z);
    return float3(_MarchPlaceLat.y * CloudSitesAtan2(e, a), _MarchPlaceLat.z * (CloudSitesAtan2(pz, sqrt(a * a + e * e)) - _MarchPlaceLat.x),
        alt);
}

// The chart Jacobian at v applied to the body vector w (FarChartDerivative's form for an arbitrary direction).
float3 FarChartJV(float3 v, float3 w)
{
    float e = _MarchPlaceE.w + dot(v, _MarchPlaceE.xyz);
    float a = _MarchPlaceA.w + dot(v, _MarchPlaceA.xyz);
    float pz = _MarchPlaceP.w + dot(v, _MarchPlaceP.xyz);
    float de = dot(w, _MarchPlaceE.xyz), da = dot(w, _MarchPlaceA.xyz), dpz = dot(w, _MarchPlaceP.xyz);
    float ae2 = a * a + e * e;
    float q = sqrt(ae2);
    float dx = _MarchPlaceLat.y * (a * de - e * da) / ae2;
    float dq = (a * da + e * de) / q;
    float dy = _MarchPlaceLat.z * (q * dpz - pz * dq) / (ae2 + pz * pz);
    float ov = dot(_MarchCamHi.xyz, v) + dot(_MarchCamLo.xyz, v);
    float num = _MarchShellC.z + 2.0 * ov + dot(v, v);
    float rp = sqrt(max(_MarchShellR.z * _MarchShellR.z + num, 1.0));
    float pw = dot(_MarchCamHi.xyz, w) + dot(_MarchCamLo.xyz, w) + dot(v, w);
    return float3(dx, dy, pw / rp);
}

// One STBN value per pixel and frame for the grid offset: slice (frame + sliceOff) mod slices at the pixel shifted by pixOff (u and v use
// different slice and pixel offsets, so they are decorrelated from each other and from the march's start offset xi at offset 0).
float SrStbn(uint2 pixel, float sliceOff, uint2 pixOff)
{
    uint sl = ((uint)_MarchLimits.w + (uint)sliceOff) % (uint)_MarchStbnSize.z;
    return _MarchStbn.Load(int4((pixel.x + pixOff.x) % (uint)_MarchStbnSize.x, (pixel.y + pixOff.y) % (uint)_MarchStbnSize.y, sl, 0));
}

// ---------------------------------------------------------------- one site against the sub-ray bundle

struct SrSite
{
    float3 u0, ux, uy, u1;   // unit-sphere frame of the site: the central line's point at t_s, the per-offset vectors, the direction
    float qa, invQa;
    float z0, zx, zy, dz;    // chart altitude of the sub-ray point and its offset slopes; D.z
    float baseM;
    float lo, hi;            // the segment in tau (relative to t_s)
};

SrSite SrSiteSetup(CloudSite s, float3 rel, float3 D, float3 Jx, float3 Jy, float zc, float lo, float hi)
{
    // rel = (P(t_s) - site centre) in the chart (xy) and altitude minus the site's centre height (z); zc = P(t_s).z
    float A = max(s.semiMajor, CLOUD_SITES_TINY), B = max(s.semiMinor, CLOUD_SITES_TINY), V = max(s.semiVertical, CLOUD_SITES_TINY);
    float c = s.axis.x, sn = s.axis.y;
    SrSite q;
    q.u0 = float3((rel.x * c + rel.y * sn) / A, (-rel.x * sn + rel.y * c) / B, rel.z / V);
    q.ux = float3((Jx.x * c + Jx.y * sn) / A, (-Jx.x * sn + Jx.y * c) / B, Jx.z / V);
    q.uy = float3((Jy.x * c + Jy.y * sn) / A, (-Jy.x * sn + Jy.y * c) / B, Jy.z / V);
    q.u1 = float3((D.x * c + D.y * sn) / A, (-D.x * sn + D.y * c) / B, D.z / V);
    q.qa = max(dot(q.u1, q.u1), 1e-30);
    q.invQa = 1.0 / q.qa;
    q.z0 = zc;
    q.zx = Jx.z;
    q.zy = Jy.z;
    q.dz = D.z;
    q.baseM = s.baseM;
    q.lo = lo;
    q.hi = hi;
    return q;
}

// The (clipped) chord of the sub-ray at offset (ox, oy) and its entry tau (relative to t_s).
float SrChord(SrSite q, float ox, float oy, out float entry)
{
    entry = 0.0;
    float3 u0 = q.u0 + ox * q.ux + oy * q.uy;
    float qb = dot(u0, q.u1);
    // stable form of qb^2 - qa qc: qa (1 - |u0_perp|^2), u0_perp = u0 - u1 (u0 . u1) / qa (run 1's pre-flight: the plain form cancels in
    // float for grazing sub-rays, p99.99 |d alpha| 2.9e-4; float32 emulation diag_chord_f32.py: plain 3.0e-4, stable 3.7e-5)
    float3 up = u0 - q.u1 * (qb * q.invQa);
    float disc = q.qa * (1.0 - dot(up, up));
    float L = 0.0;
    if (disc > 0.0)
    {
        float sq = sqrt(disc);
        float ta = (-qb - sq) * q.invQa, tb = (-qb + sq) * q.invQa;
        float zj = q.z0 + ox * q.zx + oy * q.zy;
        if (abs(q.dz) > 1e-9)
        {
            float tz = (q.baseM - zj) / q.dz;
            if (q.dz > 0.0) ta = max(ta, tz);
            else tb = min(tb, tz);
        }
        else if (zj < q.baseM)
        {
            tb = ta;
        }
        ta = max(ta, q.lo);
        tb = min(tb, q.hi);
        L = max(tb - ta, 0.0);
        entry = ta;
    }
    return L;
}

// The bundle's offset plane: sub-ray o hits the (uncut) unit sphere iff |w0 + ox wx + oy wy|^2 < 1 (w = the parts perpendicular to u1).
struct SrPerp
{
    float3 w0, wx, wy;
};

SrPerp SrPerpOf(SrSite q)
{
    SrPerp p;
    p.w0 = q.u0 - q.u1 * (dot(q.u0, q.u1) * q.invQa);
    p.wx = q.ux - q.u1 * (dot(q.ux, q.u1) * q.invQa);
    p.wy = q.uy - q.u1 * (dot(q.uy, q.u1) * q.invQa);
    return p;
}

// Index of the first / last sub-ray with offset ax (i + u) - sc / 2 inside [o0, o1] (clamped to [0, k - 1] in float before the cast).
void SrIndexRange(float o0, float o1, float sc, float ax, float u, float k, out int i0, out int i1)
{
    float f0 = clamp(ceil((o0 + 0.5 * sc) / ax - u), -1.0, k);
    float f1 = clamp(floor((o1 + 0.5 * sc) / ax - u), -1.0, k);
    i0 = max((int)f0, 0);
    i1 = min((int)f1, (int)k - 1);
}

// Bounding-box prefilter: the ellipse of hitting offsets and its axis-aligned extent; false when no sub-ray can hit.
bool SrRangeBox(SrPerp p, float sc, float ax, float u, float v, float k, out int i0, out int i1, out int j0, out int j1)
{
    i0 = 0;
    i1 = (int)k - 1;
    j0 = 0;
    j1 = (int)k - 1;
    float qxx = dot(p.wx, p.wx), qxy = dot(p.wx, p.wy), qyy = dot(p.wy, p.wy);
    float gx = dot(p.w0, p.wx), gy = dot(p.w0, p.wy);
    float det = qxx * qyy - qxy * qxy;
    if (!(det > 1e-9 * qxx * qyy) || !(det > 0.0))
        return true;
    float ix = qyy / det, iy = qxx / det, ixy = -qxy / det;
    float ox = -(ix * gx + ixy * gy), oy = -(ixy * gx + iy * gy);
    float r2 = dot(p.w0, p.w0) + gx * ox + gy * oy;
    if (!(r2 < 1.0))
        return false;
    float hx = sqrt((1.0 - r2) * ix), hy = sqrt((1.0 - r2) * iy);
    SrIndexRange(ox - hx, ox + hx, sc, ax, u, k, i0, i1);
    SrIndexRange(oy - hy, oy + hy, sc, ax, v, k, j0, j1);
    return i0 <= i1 && j0 <= j1;
}

// Exact per-row interval (row offset oy fixed): a ox^2 + 2 b ox + c < 0.
bool SrRangeRow(SrPerp p, float oy, float sc, float ax, float u, float k, out int i0, out int i1)
{
    float3 c0 = p.w0 + oy * p.wy;
    float a = dot(p.wx, p.wx), b = dot(p.wx, c0), c = dot(c0, c0) - 1.0;
    i0 = 0;
    i1 = -1;
    if (!(a > 1e-30))
        return false;
    float disc = b * b - a * c;
    if (!(disc > 0.0))
        return false;
    float r = sqrt(disc);
    SrIndexRange((-b - r) / a, (-b + r) / a, sc, ax, u, k, i0, i1);
    return i0 <= i1;
}

#endif // S0_FAR_SITE_INCLUDED
