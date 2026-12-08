// S0 package P04f, PHASE 2 STUDY (player only; no production file is changed): the clipped-shadow overlap law (CS) inside a study copy of
// the far-study march (S0FarStudy.cginc FarSegment), for the one player measurement of .local/work/s0/P04f-STUDY.md section 9 with the
// changes of P04f-CHECK.md part B.
//
// Law (P04f-STUDY 2.3-2.6): per step [t, t + Delta] the union factor q = prod_s (1 - S_s(t + Delta)) / (1 - S_s(t)), S_s(t) = the share
// of the footprint box at t (centred on the central ray, side w(t)) inside the horizontal shadow (along the local ray direction D(t)) of
// the part of site s the ray has passed (downward: the slab [max(z, base), top]; upward: [base, min(z, top)]); 1 - C' = (1 - C) q,
// c_i = min(1 - (1 - c) q, C'), O = C + c_i - C'. The E state: two populations (the last step's cloudy set A with Ea, the rest with Ei),
// the part leaving A at the uniform-age closure's oldest transmittance (A2F), or the single E (D3-P02's update with this O).
// Check changes applied: (1) the step's sites are enumerated over the SWEPT box (the bounding box of the boxes at both step ends); (2)
// a site whose widest section misses the swept box, or whose height range misses the step's, keeps S (factor 1, no evaluation; exact,
// see the derivation in the study); (3) S in SITE-RELATIVE coordinates, the boundary inputs (chart position, w(t), D(t), z(t)) functions of
// the boundary t alone, the count of S(end) < S(start) logged; (4) the opacity bound scales the step's ln q by the trial step; the c / k
// query is Ed3's (D3-P05 EXTENDED base rule).
// Clipped area of an ellipse inside (box n half-planes): Green's theorem over the boundary of the convex region, each boundary segment
// (box edges clipped by the half-planes, half-plane lines clipped by the box and the other half-plane; counter-clockwise) mapped to the
// ellipse's unit-disc frame and summed by P03's CloudSitesDiscTriangle: no polygon arrays, registers only.

#ifndef S0_OVERLAP_LAW_INCLUDED
#define S0_OVERLAP_LAW_INCLUDED

RWTexture2D<float4> _FarOut2;   // CS march: sites visited in swept boxes, re-queries of the hidden-site rule, steps with q < 1 at c = 0, 0
float4 _FarCs2;                 // x: the c / k query of the CS march: 1 = Ed3 (D3-P05 EXTENDED base rule), 0 = the production base step (E);
                                // the union (clipped shadows) uses the geometric site in both

int CsQueryMode()
{
    return _FarCs2.x > 0.5 ? 1 : 0;
}

// An affine map world (site-relative metres) -> unit disc: u = (dot(r0, x - c), dot(r1, x - c)); world area = unit area * inv; stretch
// = the map's largest singular value (1 / the ellipse's smallest semi-axis).
struct CsMap
{
    float2 c;
    float2 r0;
    float2 r1;
    float inv;
    float stretch;
};

float2 CsMapPoint(CsMap m, float2 x)
{
    float2 d = x - m.c;
    return float2(dot(m.r0, d), dot(m.r1, d));
}

// Sutherland-Hodgman clip of the convex polygon v (n vertices, CCW) by hp.x x + hp.y y + hp.z >= 0 (at most n + 1 <= 6 vertices).
int CsClipPoly(float2 v[6], int n, float3 hp, out float2 o[6])
{
    int m = 0;
    o = v;
    for (int i = 0; i < 6; i++)
    {
        if (i >= n) break;
        int j = i + 1 < n ? i + 1 : 0;
        float fi = hp.x * v[i].x + hp.y * v[i].y + hp.z;
        float fj = hp.x * v[j].x + hp.y * v[j].y + hp.z;
        if (fi >= 0.0)
        {
            o[m] = v[i];
            m++;
        }
        if ((fi >= 0.0) != (fj >= 0.0))
        {
            float t = fi / (fi - fj);
            o[m] = v[i] + t * (v[j] - v[i]);
            m++;
        }
    }
    return m;
}

// 1/2 (dphi - sin dphi): the circular segment of a unit-disc arc of angle dphi (series below 0.1).
float CsSegmentArea(float dphi)
{
    float d2 = dphi * dphi;
    return dphi < 0.1 ? dphi * d2 * (1.0 / 12.0 - d2 / 240.0) : 0.5 * (dphi - sin(dphi));
}

// The arc of the unit circle from a to b (counter-clockwise) about o: its chord's 1/2 cross plus its circular segment.
float CsArc(float2 a, float2 b, float2 o)
{
    float dphi = CloudSitesAtan2(a.x * b.y - a.y * b.x, a.x * b.x + a.y * b.y);
    if (dphi < 0.0) dphi += 2.0 * CLOUD_SITES_PI;
    return 0.5 * FarCross(a - o, b - o) + CsSegmentArea(dphi);
}

// Area (unit-disc frame) of the unit disc n polygon u (n vertices, CCW) by Green's theorem about o (the mapped box centre, so every term
// is of the box's size: no cancellation): the edges' parts inside the disc as 1/2 cross, each arc inside the polygon (from an exit point
// to the next entry point) as chord + circular segment; no crossing: the polygon inside the disc (its edges summed), the disc inside the
// polygon (pi) or disjoint (0).
float CsDiscPolygon(float2 u[6], int n, float2 o)
{
    float sum = 0.0;
    bool pending = false, haveFirst = false, any = false, vertexInside = false;
    float2 ex = float2(0.0, 0.0), first = float2(0.0, 0.0);
    for (int i = 0; i < 6; i++)
    {
        if (i >= n) break;
        int j = i + 1 < n ? i + 1 : 0;
        float2 a = u[i];
        float2 dd = u[j] - a;
        if (dot(a, a) <= 1.0) vertexInside = true;
        float a2 = dot(dd, dd);
        float b2 = dot(a, dd);
        float c2 = dot(a, a) - 1.0;
        float disc = b2 * b2 - a2 * c2;
        if (a2 > 1e-30 && disc > 0.0)
        {
            float sq = sqrt(disc);
            float t1 = (-b2 - sq) / a2, t2 = (-b2 + sq) / a2;
            if (t2 > 0.0 && t1 < 1.0)
            {
                float2 r1 = a + max(t1, 0.0) * dd;
                float2 r2 = a + min(t2, 1.0) * dd;
                sum += 0.5 * FarCross(r1 - o, r2 - o);
                any = true;
                if (t1 > 0.0)
                {
                    if (pending) sum += CsArc(ex, r1, o);
                    else if (!haveFirst)
                    {
                        haveFirst = true;
                        first = r1;
                    }
                    pending = false;
                }
                if (t2 < 1.0)
                {
                    pending = true;
                    ex = r2;
                }
            }
        }
    }
    if (pending && haveFirst) sum += CsArc(ex, first, o);
    if (!any && !vertexInside)
    {
        bool centreInside = true;
        for (int k = 0; k < 6; k++)
        {
            if (k >= n) break;
            int l = k + 1 < n ? k + 1 : 0;
            if (FarCross(u[l] - u[k], -u[k]) < 0.0) centreInside = false;
        }
        sum = centreInside && n >= 3 ? CLOUD_SITES_PI : 0.0;
    }
    return sum;
}

// World area of the ellipse (map m) inside the axis-aligned box (centre bc, half side h) n hpA n hpB (an unused half-plane is (0, 0, 1)).
// Exact shortcuts: the box maps within rho = sqrt(2) h stretch of its mapped centre: wholly outside -> 0; wholly inside -> the clipped
// polygon's own area (relative to the box centre); else the box-centred Green sum.
float CsClippedArea(CsMap m, float2 bc, float h, float3 hpA, float3 hpB)
{
    float r = 0.0;
    float2 mc = CsMapPoint(m, bc);
    float len = sqrt(dot(mc, mc));
    float rho = 1.41421356 * h * m.stretch;
    if (len < 1.0 + rho)
    {
        float2 v[6];
        v[0] = bc + float2(-h, -h);
        v[1] = bc + float2(h, -h);
        v[2] = bc + float2(h, h);
        v[3] = bc + float2(-h, h);
        v[4] = v[3];
        v[5] = v[3];
        float2 a[6], b[6];
        int na = CsClipPoly(v, 4, hpA, a);
        int nb = CsClipPoly(a, na, hpB, b);
        if (nb >= 3)
        {
            if (len + rho <= 1.0)
            {
                for (int i = 0; i < 6; i++)
                {
                    if (i >= nb) break;
                    int j = i + 1 < nb ? i + 1 : 0;
                    r += 0.5 * FarCross(b[i] - bc, b[j] - bc);
                }
            }
            else
            {
                float2 u[6];
                for (int i = 0; i < 6; i++)
                    u[i] = CsMapPoint(m, b[i]);
                r = CsDiscPolygon(u, nb, mc) * m.inv;
            }
        }
    }
    return r;
}

// The clipped shadow share S of one site (P04f-STUDY 2.4): rel = box centre - site centre (site-relative metres), w the box side, z the
// height of the box plane, D the unit ray direction (local east, north, up); the site's axis, semi-axes A, B (widest section), base, top,
// centre height, vertical semi-axis V.
float CsShadowShare(float2 rel, float w, float z, float3 D, float2 axis, float A, float B, float baseM, float topM, float centreM, float V)
{
    float zlo, zhi;
    if (D.z < 0.0)
    {
        zlo = max(z, baseM);
        zhi = topM;
    }
    else
    {
        zlo = baseM;
        zhi = min(z, topM);
    }
    float r = 0.0;
    if (zhi > zlo && abs(D.z) > 1e-6 && A > CLOUD_SITES_TINY && B > CLOUD_SITES_TINY && V > CLOUD_SITES_TINY && w > CLOUD_SITES_TINY)
    {
        float cs = axis.x, sn = axis.y;
        float iA2 = 1.0 / (A * A), iB2 = 1.0 / (B * B), iV2 = 1.0 / (V * V);
        float qxx = cs * cs * iA2 + sn * sn * iB2;
        float qyy = sn * sn * iA2 + cs * cs * iB2;
        float qxy = cs * sn * (iA2 - iB2);
        float nx = qxx * D.x + qxy * D.y;
        float ny = qxy * D.x + qyy * D.y;
        float dqd = D.x * nx + D.y * ny + D.z * D.z * iV2;
        float k = -D.z / dqd;
        float hz = k * ((z - centreM) * D.z * iV2) + z;
        float3 hpLo = float3(k * nx, k * ny, hz - zlo);          // h(x) >= zlo
        float3 hpHi = float3(-k * nx, -k * ny, zhi - hz);        // h(x) <= zhi
        float h = 0.5 * w;
        // Sigma: the full shadow ellipse x^T P x <= 1 about its centre (the ellipsoid centre moved along D to z), without cancellation by
        // Sherman-Morrison: P^-1 = Q_hh^-1 + D_h D_h^T V^2 / D_z^2 (positive terms); det P^-1 = A^2 B^2 + (V^2 / D_z^2)(B^2 (D.axis)^2 +
        // A^2 (D.perp)^2). Cholesky P = L L^T, u = L^T (x - c): l11 = sqrt(p_xx), l21 = p_xy / l11, l22 = 1 / sqrt(det P^-1 p_xx).
        float s2 = V * V / (D.z * D.z);
        float A2 = A * A, B2 = B * B;
        float ixx = cs * cs * A2 + sn * sn * B2 + s2 * D.x * D.x;
        float iyy = sn * sn * A2 + cs * cs * B2 + s2 * D.y * D.y;
        float ixy = cs * sn * (A2 - B2) + s2 * D.x * D.y;
        float da = D.x * cs + D.y * sn, dp = -D.x * sn + D.y * cs;
        float detI = A2 * B2 + s2 * (B2 * da * da + A2 * dp * dp);
        float pxx = iyy / detI, pxy = -ixy / detI;
        float2 sc = ((z - centreM) / D.z) * D.xy;
        float ex = sqrt(ixx), ey = sqrt(iyy);
        // shortcut (exact): the box misses Sigma's bounding box -> 0 (every piece lies inside Sigma)
        if (abs(rel.x - sc.x) < h + ex && abs(rel.y - sc.y) < h + ey)
        {
            float total = 0.0;
            float l11 = sqrt(pxx);
            float l21 = pxy / l11;
            float l22 = 1.0 / sqrt(detI * pxx);
            float tr = ixx + iyy, dd = sqrt(0.25 * (ixx - iyy) * (ixx - iyy) + ixy * ixy);
            float lmin = max(detI / (0.5 * tr + dd), 1e-30);
            // three pieces in one loop (one inlined copy of CsClippedArea): 0 Sigma n {zlo <= h <= zhi}; 1 the cut ellipse at zhi beyond the
            // top line; 2 the cut ellipse at zlo beyond the bottom line (both moved along D to z)
            [loop]
            for (int j = 0; j < 3; j++)
            {
                float zk = j == 1 ? zhi : zlo;
                float tk = (zk - centreM) / V;
                float kk = j == 0 ? 1.0 : sqrt(max(0.0, 1.0 - tk * tk));
                if (kk > 1e-6)
                {
                    CsMap e;
                    if (j == 0)
                    {
                        e.c = sc;
                        e.r0 = float2(l11, l21);
                        e.r1 = float2(0.0, l22);
                        e.inv = sqrt(detI);
                        e.stretch = 1.0 / sqrt(lmin);
                    }
                    else
                    {
                        e.c = ((z - zk) / D.z) * D.xy;
                        e.r0 = float2(cs, sn) / (A * kk);
                        e.r1 = float2(-sn, cs) / (B * kk);
                        e.inv = A * B * kk * kk;
                        e.stretch = 1.0 / (min(A, B) * kk);
                    }
                    float3 hpA = j == 0 ? hpLo : (j == 1 ? float3(k * nx, k * ny, hz - zhi) : -hpLo);
                    float3 hpB = j == 0 ? hpHi : float3(0.0, 0.0, 1.0);
                    total += CsClippedArea(e, rel, h, hpA, hpB);
                }
            }
            r = saturate(total / (w * w));
        }
    }
    return r;
}

// ---------------------------------------------------------------- the step's union over the swept box

struct CsUnionOut
{
    float lnq, visited, evals, ratchet, clamped;
};

// Boundary inputs as functions of t alone (check change 3): chart position (shifted by the step's period offset), w(t), z(t), D(t).
void CsBoundary(float t, float3 d, float b, float2 off, out float3 p, out float w, out float3 D)
{
    p = MarchStubChart(t, d, b);
    p.xy += off;
    w = MarchFootprint(t);
    D = normalize(FarChartDerivative(t, d, b));
}

CsUnionOut CsUnion(float tA, float tB, float3 d, float b)
{
    CsUnionOut o;
    o.lnq = 0.0;
    o.visited = 0.0;
    o.evals = 0.0;
    o.ratchet = 0.0;
    o.clamped = 0.0;
    float3 pa0 = MarchStubChart(tA, d, b);
    float2 off = -_FarPeriod.x * floor(pa0.xy * _FarPeriod.y);
    float3 pA, pB, DA, DB;
    float wA, wB;
    CsBoundary(tA, d, b, off, pA, wA, DA);
    CsBoundary(tB, d, b, off, pB, wB, DB);
    float2 lo = min(pA.xy - 0.5 * wA, pB.xy - 0.5 * wB);
    float2 hi = max(pA.xy + 0.5 * wA, pB.xy + 0.5 * wB);
    float zLo = min(pA.z, pB.z), zHi = max(pA.z, pB.z);
    float spacingM = _MarchSites.z;
    float4 grid = _MarchSiteGrid;
    int gx0 = (int)grid.x, gy0 = (int)grid.y, gnx = (int)grid.z, gny = (int)grid.w;
    int lx0 = (int)floor(lo.x / spacingM), lx1 = (int)floor(hi.x / spacingM);
    int ly0 = (int)floor(lo.y / spacingM), ly1 = (int)floor(hi.y / spacingM);
    int maxC = max((int)_FarCs.w, 1);
    if (lx1 - lx0 + 1 > maxC || ly1 - ly0 + 1 > maxC)
    {
        // safety (TDR): the swept range is limited to maxC cells per axis about the box at the step end; counted
        o.clamped = 1.0;
        int cx = (int)floor(pB.x / spacingM), cy = (int)floor(pB.y / spacingM);
        lx0 = max(lx0, cx - maxC / 2);
        lx1 = min(lx1, cx + maxC / 2);
        ly0 = max(ly0, cy - maxC / 2);
        ly1 = min(ly1, cy + maxC / 2);
    }
    lx0 = max(lx0, gx0);
    lx1 = min(lx1, gx0 + gnx - 1);
    ly0 = max(ly0, gy0);
    ly1 = min(ly1, gy0 + gny - 1);
    for (int iy = ly0; iy <= ly1; iy++)
    {
        for (int ix = lx0; ix <= lx1; ix++)
        {
            uint2 range = _SiteHeads.Load2((uint)((iy - gy0) * gnx + (ix - gx0)) * 4u);
            for (uint kk = range.x; kk < range.y; kk++)
            {
                CloudSiteEntry e = _SiteEntries[kk];
                if (max(lx0, e.sx0) != ix || max(ly0, e.sy0) != iy)
                    continue;
                o.visited += 1.0;
                // shortcut (check change 2, exact): S changes only where the passed slab grows inside the box, i.e. at slices of heights
                // within the step lying in a box of the step
                if (zHi < e.shape.z || zLo > e.shape.w)
                    continue;
                CloudSite s = CloudSitesFromEntry(e);
                float a = s.semiMajor, bb = s.semiMinor, c = s.axis.x, sn = s.axis.y;
                float ex = sqrt(a * c * (a * c) + bb * sn * (bb * sn));
                float ey = sqrt(a * sn * (a * sn) + bb * c * (bb * c));
                if (s.xy.x + ex < lo.x || s.xy.x - ex > hi.x || s.xy.y + ey < lo.y || s.xy.y - ey > hi.y)
                    continue;
                o.evals += 1.0;
                // both boundaries in one loop (one inlined copy of CsShadowShare)
                float sA = 0.0, sB = 0.0;
                [loop]
                for (int eb = 0; eb < 2; eb++)
                {
                    float3 pe = eb == 0 ? pA : pB;
                    float3 De = eb == 0 ? DA : DB;
                    float se = CsShadowShare(pe.xy - s.xy, eb == 0 ? wA : wB, pe.z, De, s.axis, a, bb, s.baseM, s.topM, s.centreM, s.semiVertical);
                    if (eb == 0) sA = se;
                    else sB = se;
                }
                if (sB < sA) o.ratchet += 1.0;
                float uA = 1.0 - min(sA, 1.0 - 1e-6);
                float uB = 1.0 - min(sB, 1.0 - 1e-6);
                o.lnq += max(log(uA / uB), 0.0);
            }
        }
    }
    return o;
}

// ---------------------------------------------------------------- Step() with the union factor; E state

struct CsState
{
    float C, A, Ea, Ei;
};

float CsTransmittance(CsState s)
{
    return (1.0 - s.C) + s.A * s.Ea + (s.C - s.A) * s.Ei;
}

// Uniform-age closure: Ea = (1 - e^-x) / x -> e^-x (Newton on 1 - e^-x - Ea x, 8 iterations from 1 / Ea or 2 (1 - Ea)).
float CsOldest(float ea)
{
    float e = clamp(ea, 1e-6, 1.0);
    float r = 1.0;
    if (e < 1.0 - 1e-6)
    {
        float x = e < 0.5 ? 1.0 / e : 2.0 * (1.0 - e);
        [unroll]
        for (int i = 0; i < 8; i++)
        {
            float ex = exp(-x);
            float g = (1.0 - ex) - e * x;
            float dg = ex - e;
            float xn = abs(dg) > 1e-12 ? x - g / dg : x;
            x = xn > 0.0 ? xn : 0.5 * x;
        }
        r = exp(-x);
    }
    return r;
}

void CsStep(inout CsState s, float c, float k, float lnq, float delta, bool a2f, out float ciOut, out float dOut)
{
    float cv = saturate(c);
    float q = exp(-lnq);
    float ci = cv >= 1.0 ? 1.0 : 1.0 - (1.0 - cv) * q;
    float cRaw = 1.0 - (1.0 - s.C) * q;
    ci = min(ci, cRaw);
    float d = ci > 0.0 ? k * delta * cv / ci : 0.0;
    float oMax = min(s.C, ci);
    float o = s.C + ci - cRaw;
    o = oMax == s.C * ci ? oMax : clamp(o, 0.0, oMax);
    float cNew = saturate(s.C + ci - o);
    float g = exp(-d);
    if (a2f)
    {
        float oa = min(min(s.A, ci), o);
        float oi = min(o - oa, max(s.C - s.A, 0.0));
        oa = o - oi;
        float xOut = max(s.A - oa, 0.0);
        float eOut = s.Ea, eCont = s.Ea;
        if (xOut > 0.0 && oa > 0.0)
        {
            float aea = s.A * s.Ea;
            float lo = max(0.0, (aea - oa) / xOut);
            float hi = min(1.0, aea / xOut);
            eOut = clamp(CsOldest(s.Ea), lo, hi);
            eCont = (aea - xOut * eOut) / oa;
        }
        float eaNew = ci > 0.0 ? (oa / ci) * eCont * g + (oi / ci) * s.Ei * g + ((ci - o) / ci) * g : 1.0;
        float rest = cNew - ci;
        float eiNew = rest > 0.0 ? (xOut / rest) * eOut + ((s.C - s.A - oi) / rest) * s.Ei : 1.0;
        s.A = ci;
        s.Ea = saturate(eaNew);
        s.Ei = saturate(eiNew);
    }
    else
    {
        // single E (D3-P02's update with this O), held in Ei with A = 0
        float e = s.C > 0.0 ? s.Ei : 1.0;
        float eNew = cNew > 0.0 ? ((s.C - o) / cNew) * e + (o / cNew) * e * g + ((ci - o) / cNew) * g : 1.0;
        s.A = 0.0;
        s.Ea = 1.0;
        s.Ei = saturate(eNew);
    }
    s.C = cNew;
    ciOut = ci;
    dOut = d;
}

// The step's expected opacity for a trial length dl: ln q scaled by dl / delta (check change 4), Step()'s c_i and d.
float CsOpacity(float c, float k, float lnqPerM, float C, float dl)
{
    float q = exp(-lnqPerM * dl);
    float cv = saturate(c);
    float ci = cv >= 1.0 ? 1.0 : 1.0 - (1.0 - cv) * q;
    ci = min(ci, 1.0 - (1.0 - C) * q);
    float d = ci > 0.0 ? k * dl * cv / ci : 0.0;
    return ci * (1.0 - exp(-d));
}

// MarchOpacityBound's bisection with CsOpacity.
float CsOpacityBound(float c, float k, float lnqPerM, float C, float lo, float hi)
{
    float r = hi;
    if (CsOpacity(c, k, lnqPerM, C, hi) > _MarchStep.x)
    {
        float a = log(max(lo, 1e-6));
        float bh = log(max(hi, 1e-6));
        [unroll]
        for (int i = 0; i < 6; i++)
        {
            float mid = 0.5 * (a + bh);
            if (CsOpacity(c, k, lnqPerM, C, exp(mid)) > _MarchStep.x) bh = mid;
            else a = mid;
        }
        r = exp(a);
    }
    return r;
}

// ---------------------------------------------------------------- the march (study copy of FarSegment with the CS union)

struct CsLoop
{
    CsState s;
    float m, quiet, lStar, n, tau;
    float4 counts;   // re-queries, shadow evaluations (site x step), ratchet events, clamped swept ranges
    float4 extra;    // sites visited, hidden-site re-queries, steps with q < 1 at c = 0, 0
};

void CsApply(inout CsLoop L, CoverageSample x, bool any, float lnq, float delta)
{
    if (!any && !(lnq > 0.0)) return;
    float ci, dd;
    CsStep(L.s, any ? x.cVol : 0.0, any ? x.k : 0.0, lnq, delta, _FarCs.z > 0.5, ci, dd);
    L.m += ci * dd;
    L.tau += ci * dd;
    if (any && x.k > 0.0) L.lStar = 1.0 / ((1.0 - MARCH_G) * x.k);
}

void CsAccount(inout CsLoop L, CsUnionOut u)
{
    L.counts.y += u.evals;
    L.counts.z += u.ratchet;
    L.counts.w += u.clamped;
    L.extra.x += u.visited;
}

void CsSegment(inout CsLoop L, float3 d, float b, float tA, float tB, float xi, inout bool capped)
{
    float t = tA;
    float pred = MARCH_FAR;
    // ONE call site of FarQuery / CsUnion (fxc inlines every call): per step a query loop holding the first query, the hidden-site and
    // the opacity-bound re-queries (each at most _MarchLimits.z, as FarSegment), and the remainder step once N_max is reached (capped).
    [loop]
    while (t < tB)
    {
        float3 pc = (_MarchCamHi.xyz + t * d) + _MarchCamLo.xyz;
        float cosZ = dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0));
        float bB, bC;
        MarchGeometricBounds(t, cosZ, bB, bC);
        float geo = min(bB, bC);
        bool last = L.n >= _MarchLimits.x - 1.0;
        float dl;
        if (last)
        {
            dl = tB - t;
            capped = true;
        }
        else
        {
            float dl0 = min(min(geo, pred), tB - t);
            float fl = min(FarFloor(t, L.m, bC), tB - t);
            dl = max(dl0, fl);
            if (_FarSb.x > 0.5) dl = max(min(dl, FarSiteBound(t, dl, d, b)), min(fl, dl));
        }
        bool any = false;
        CoverageSample x;
        CsUnionOut u;
        int nRefine = 0, nBound = 0;
        [loop]
        for (int qi = 0; qi < 16; qi++)
        {
            float ts = t + xi * dl;
            x = FarQuery(ts, d, b, dl, CsQueryMode(), any);
            u = CsUnion(t, t + dl, d, b);
            L.n += 1.0;
            if (last) break;
            float flr = min(FarFloor(t, L.m, bC), dl);
            float next = dl;
            bool again = false;
            if (!any)
            {
                // hidden-site rule (study): the union grows in the step but the sample sees no cover -> halve the step
                if (_FarCs.y > 0.5 && u.lnq > 0.0 && nRefine < (int)_MarchLimits.z && dl > flr && L.n < _MarchLimits.x - 1.0)
                {
                    next = max(0.5 * dl, flr);
                    again = true;
                    nRefine++;
                    L.extra.y += 1.0;
                }
            }
            else if (nBound < (int)_MarchLimits.z && L.n < _MarchLimits.x - 1.0)
            {
                float bound = max(CsOpacityBound(x.cVol, x.k, u.lnq / dl, L.s.C, flr, dl), flr);
                if (bound < 0.999 * dl)
                {
                    next = bound;
                    again = true;
                    nBound++;
                    L.counts.x += 1.0;
                }
            }
            if (!again) break;
            dl = next;
        }
        CsAccount(L, u);
        if (!any && u.lnq > 0.0) L.extra.z += 1.0;
        float mBefore = L.m;
        CsApply(L, x, any, u.lnq, dl);
        float md = L.m - mBefore;
        if (md < MARCH_EXIT_MD)
        {
            L.quiet += dl;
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
        float lnqPerM = u.lnq / dl;
        t += dl;
        float flN = FarFloor(t, L.m, bC);
        pred = any ? max(CsOpacityBound(x.cVol, x.k, lnqPerM, L.s.C, min(flN, geo), geo), flN) : MARCH_FAR;
        if (CsTransmittance(L.s) < _MarchLimits.y) return;
    }
}

void CsMarchPixel(uint2 pixel)
{
    float3 d = MarchRay(float2(pixel) + 0.5);
    float b = MarchB(d);
    float s1A, s1B, s2A, s2B;
    FarSegments(d, b, s1A, s1B, s2A, s2B);
    float xi = _MarchStbn.Load(int4(pixel.x % (uint)_MarchStbnSize.x, pixel.y % (uint)_MarchStbnSize.y, (uint)_MarchLimits.w, 0));
    CsLoop L;
    L.s.C = 0.0;
    L.s.A = 0.0;
    L.s.Ea = 1.0;
    L.s.Ei = 1.0;
    L.m = 0.0;
    L.quiet = 0.0;
    L.lStar = MARCH_FAR;
    L.n = 0.0;
    L.tau = 0.0;
    L.counts = float4(0.0, 0.0, 0.0, 0.0);
    L.extra = float4(0.0, 0.0, 0.0, 0.0);
    bool capped = false;
    // both shell segments through one call site
    [loop]
    for (int sg = 0; sg < 2; sg++)
    {
        float a0 = sg == 0 ? s1A : s2A, a1 = sg == 0 ? s1B : s2B;
        if (a1 > a0 && CsTransmittance(L.s) >= _MarchLimits.y) CsSegment(L, d, b, a0, a1, xi, capped);
    }
    float T = CsTransmittance(L.s);
    _FarOut0[pixel] = float4(1.0 - T, L.tau, L.n, capped ? 1.0 : 0.0);
    _FarOut1[pixel] = L.counts;
    _FarOut2[pixel] = L.extra;
}

#endif // S0_OVERLAP_LAW_INCLUDED
