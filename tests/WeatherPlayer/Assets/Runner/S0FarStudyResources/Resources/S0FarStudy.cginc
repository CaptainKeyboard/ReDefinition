// S0 package P04d, DESIGN STUDY (player only; no production file is changed): far / orbit site designs priced INSIDE a march kernel on a
// full-screen Cu 0.3 field. The field is P03's PAINTED STUB extended ("stub-wide", labelled stub): the Cu record of StubI1 everywhere,
// the site lattice made PERIODIC with period N lattice cells (the head hash of cell (ix mod N, iy mod N), the site shifted by whole
// periods), so one period of lists / PCP serves the whole screen of every pose without seams. Scene: S0FarStudyScene (s0-far-study).
//
// Candidates (each a kernel of ReDefinitionS0FarStudy.compute; the march loop is a STUDY COPY of CloudMarch.cginc's MarchSegment /
// MarchPixel, unchanged except the query hook, no bounding sphere (the field fills the shell), the sea sphere as merged distance and an
// optional floor cap):
//   E    the production query (FieldQueryProcedural + CloudSitesListSample over the active-site lists), at the wrapped chart position.
//   Ed3  E with the D3-P05 EXTENDED site base rule (vertical width min(w_f, shell / 4); the box meeting the site gives its lateral cover,
//        the vertical fraction dilutes extinction), a study copy of CloudSitesListSample.
//   PT   PCP read per sample, trilinear at lod log2(w_f / a) + offset, P3-v4 2.3's vertical rule in its conserving form, band switch to
//        the expectation above N_crit (D4 "expectation only above a computed count").
//   PB   as PT with the EXACT box filter of the cell field at w_f (<= 3 x 3 Loads at the level with c_L <= w_f < 2 c_L).
//   X    the expectation (the PCP's top level = the period mean of the realisation) everywhere: the baseline that MUST fail T1 (b) in the
//        realised bands.
//   M1   column march (MISSING-METHODS M1 / LF3-2): per pixel a 2D walk over footprint columns (step = one column of the box level), per
//        column ONE integrator step with the column's realised (c_col, m1, m2) from the PCP box at w_f and the analytic vertical
//        integral of the vertical rule over the ray's z range in that column; band switch as PT.
// PCP bake (study): per lattice cell the EXACT realised column values of the sites touching it: c_col = random-overlap union of the
// exact ellipse-box covers of the widest cross-sections (enumeration's union rule), m1 = sum of the sites' EXACT column mass in the cell
// prism / cell area (closed form FarSiteBoxColumn, checked in tests/ReDefinition.Tests/Atmospheres/CloudRender/FarColumnMassTests.cs:
// a tiling sums to the site's volume, so region totals equal the enumeration's = C1-exact totals), m2 = sum of the sites' exact
// int tau^2 dA / area (no cross terms between overlapping sites). Parents = means of children (exact sums).
// Reference (REF): per pixel Ns x Ns sub-rays, each the EXACT optical depth sum of the chords through the sites it crosses (flat base, the
// chart linearised at the site), T = mean exp(-tau): the box filter of one realisation (P3-v4 2.0 DEFINITION) without light.

#ifndef S0_FAR_STUDY_INCLUDED
#define S0_FAR_STUDY_INCLUDED

#include "../../../Linked/Resources/CloudMarch.cginc"

#define FAR_PROFILE_N 64
#define FAR_TWO_PI 6.28318530718

float4 _FarPeriod;       // x period P (m), y 1 / P, z cells per period N, w lattice spacing a (m)
float4 _FarLayer;        // x Cu base (m), y Cu layer depth H (m), z a_max of the profile, w integral of the profile over z_rel in [0, 1]
float4 _FarLayer2;       // x z_rel of the profile's peak, y 0, z 0, w 0
float4 _FarBand;         // x N_crit, y active sites per lattice cell, z trilinear lod offset, w 1 = band switch on
float4 _FarPcpInfo;      // x top level (log2 N), y box level offset (FarPcpBox; M1's column step stays one footprint level)
float4 _FarShape;        // representative site for L_par: x A, y B, z sV (m); w L_h between M1 columns (m)
float4 _FarOptions;      // x 1 = floor capped by the vertical bound (candidate fix of the map deck defect), y 1 = texture part off (comparison
                         // frames), z vertical filter max (m), w 0
float4 _FarRect;         // x0, y0 of the dispatch rectangle (strips, REF tiles), z 0, w sub-rays per axis (REF)
float4 _FarCs;           // P04f: x step scale s (>= 1), y 1 = re-query on q < 1 at c = 0, z 1 = two-population E (A2F), 0 = single E,
                         // w max lattice cells per axis of a step's swept box
float4 _FarRecordMap;    // the Cu record slice of _FqKeyA: x0, y0 (m), 1 / texel, slice
float4 _FarRecordSize;   // nx, ny
StructuredBuffer<float> _FarQ;          // the q table (ActivationTable)
StructuredBuffer<uint> _FarSeed;        // [0] the seed's bits
StructuredBuffer<float4> _FarProfile;   // FAR_PROFILE_N + 1 nodes over z_rel 0..1: x a(z_rel), y int_0^z_rel a
Texture2D<float4> _FarPcpTex;           // c_col, m1, m2, active sites; mips 0..top; wrap
SamplerState far_trilinear_repeat_sampler;
RWTexture2D<float4> _FarOut0;           // march / M1 / REF: alpha, mean optical depth sum (c_i d), samples (REF: DDA steps), cap hit
RWTexture2D<float4> _FarOut1;           // march: re-queries, steps bound by (a), (b), (c)

// ---------------------------------------------------------------- periodic stub-wide field

float2 FarWrap(float2 xy)
{
    return xy - _FarPeriod.x * floor(xy * _FarPeriod.y);
}

int FarWrapIndex(int i, int n)
{
    return ((i % n) + n) % n;
}

// The site of lattice cell (ix, iy) of the periodic field: P03's head and build at the wrapped cell, shifted by whole periods.
CloudSite FarSiteAt(int ix, int iy, out bool active)
{
    int n = (int)_FarPeriod.z;
    int ixw = FarWrapIndex(ix, n);
    int iyw = FarWrapIndex(iy, n);
    CloudSiteHead h = CloudSitesCumulusHead(_FarQ, _FarSeed[0], 0u, ixw, iyw, _FarPeriod.w, _FqKeyA, _FarRecordMap, _FarRecordSize);
    active = h.active;
    CloudSite s = CloudSitesCumulusBuild(h, _FarPeriod.w);
    s.xy += float2(ix - ixw, iy - iyw) * _FarPeriod.w;
    return s;
}

// ---------------------------------------------------------------- exact column mass of a site in a box (FarColumnMass, C# twin)

float FarAtan2(float y, float x)
{
    return CloudSitesAtan2(y, x);
}

float FarAsin(float x)
{
    return CloudSitesAtan2(x, sqrt(max(0.0, 1.0 - x * x)));
}

float FarCross(float2 a, float2 b)
{
    return a.x * b.y - a.y * b.x;
}

float FarEdgeI(float h, float l)
{
    float k2 = max(1.0 - h * h, 0.0);
    float k = sqrt(k2);
    float sl = sqrt(max(0.0, k2 - l * l));
    float ratio = k > 0.0 ? clamp(l / k, -1.0, 1.0) : 0.0;
    return FarAtan2(l, h * sl) - h * (1.0 + 0.5 * k2) * FarAsin(ratio) - 0.5 * h * l * sl;
}

float FarEdgeQ(float h, float l)
{
    return 0.5 * h * l - 0.25 * h * h * h * l - h * l * l * l / 12.0;
}

// Signed (area, int sqrt(1 - rho^2), int (1 - rho^2)) of the triangle (0, p, q) inside the disc of radius r (unit ellipse space).
float3 FarTriangle(float2 p, float2 q, float r)
{
    float3 o = float3(0.0, 0.0, 0.0);
    float cr = FarCross(p, q);
    if (cr != 0.0)
    {
        float sgn = 1.0;
        if (cr < 0.0)
        {
            float2 tmp = p;
            p = q;
            q = tmp;
            sgn = -1.0;
        }
        float2 d = q - p;
        float a2 = dot(d, d);
        float b2 = dot(p, d);
        float c2 = dot(p, p) - r * r;
        float disc = b2 * b2 - a2 * c2;
        float r2 = r * r;
        float arcS = (1.0 - pow(max(0.0, 1.0 - r2), 1.5)) / 3.0;
        float arcQ = 0.5 * r2 - 0.25 * r2 * r2;
        float arcA = 0.5 * r2;
        float angle;
        if (disc <= 0.0)
        {
            angle = FarAtan2(FarCross(p, q), dot(p, q));
        }
        else
        {
            float sq = sqrt(disc);
            float t1 = saturate((-b2 - sq) / a2);
            float t2 = saturate((-b2 + sq) / a2);
            float2 r1 = p + t1 * d;
            float2 r2v = p + t2 * d;
            angle = FarAtan2(FarCross(p, r1), dot(p, r1)) + FarAtan2(FarCross(r2v, q), dot(r2v, q));
            float2 e = d * rsqrt(a2);
            float h = FarCross(p, e);
            float l1 = dot(r1, e);
            float l2 = dot(r2v, e);
            o.x += 0.5 * h * (l2 - l1);
            o.y += (FarAtan2(l2, h) - FarAtan2(l1, h) - (FarEdgeI(h, l2) - FarEdgeI(h, l1))) / 3.0;
            o.z += FarEdgeQ(h, l2) - FarEdgeQ(h, l1);
        }
        o += float3(arcA, arcS, arcQ) * angle;
        o *= sgn;
    }
    return o;
}

// (mass, int tau^2 dA) of site s inside the vertical prism over the box [lo, hi] (metres; geometric site, sharp base).
float2 FarSiteBoxColumn(CloudSite s, float2 lo, float2 hi)
{
    float A = s.semiMajor;
    float B = s.semiMinor;
    float sV = s.semiVertical;
    float scale1 = s.kappa * sV * A * B;
    float scale2 = s.kappa * s.kappa * sV * sV * A * B;
    float2 ext = sqrt(float2(A * s.axis.x * (A * s.axis.x) + B * s.axis.y * (B * s.axis.y), A * s.axis.y * (A * s.axis.y) + B * s.axis.x * (B * s.axis.x)));
    float2 r = float2(0.0, 0.0);
    if (s.xy.x - ext.x >= lo.x && s.xy.x + ext.x <= hi.x && s.xy.y - ext.y >= lo.y && s.xy.y + ext.y <= hi.y)
    {
        r = float2(80.0 * CLOUD_SITES_PI / 81.0 * scale1, 254.0 * CLOUD_SITES_PI / 243.0 * scale2);
    }
    else if (s.xy.x + ext.x > lo.x && s.xy.x - ext.x < hi.x && s.xy.y + ext.y > lo.y && s.xy.y - ext.y < hi.y)
    {
        float2 c[4];
        c[0] = CloudSitesMapCorner(float2(lo.x, lo.y) - s.xy, s.axis, A, B);
        c[1] = CloudSitesMapCorner(float2(hi.x, lo.y) - s.xy, s.axis, A, B);
        c[2] = CloudSitesMapCorner(float2(hi.x, hi.y) - s.xy, s.axis, A, B);
        c[3] = CloudSitesMapCorner(float2(lo.x, hi.y) - s.xy, s.axis, A, B);
        float rho0 = 0.9428090416;   // sqrt(8 / 9)
        float g1 = 0.0, g2 = 0.0;
        [unroll]
        for (int i = 0; i < 4; i++)
        {
            float3 one = FarTriangle(c[i], c[(i + 1) & 3], 1.0);
            float3 in0 = FarTriangle(c[i], c[(i + 1) & 3], rho0);
            g1 += 2.0 * one.y - in0.y + in0.x / 3.0;
            g2 += 4.0 * one.z - 3.0 * in0.z + 2.0 / 3.0 * in0.y + in0.x / 9.0;
        }
        r = float2(g1 * scale1, g2 * scale2);
    }
    return r;
}

// ---------------------------------------------------------------- vertical rule and PCP reads

float2 FarProfileAt(float zr)
{
    float x = saturate(zr) * FAR_PROFILE_N;
    int i = min((int)x, FAR_PROFILE_N - 1);
    float f = x - i;
    float2 r = lerp(_FarProfile[i].xy, _FarProfile[i + 1].xy, f);
    if (zr < 0.0) r = float2(0.0, 0.0);
    if (zr > 1.0) r = float2(0.0, _FarProfile[FAR_PROFILE_N].y);
    return r;
}

float FarChordLength(float3 v)
{
    float q = (v.x * v.x + v.y * v.y) / max(_FarShape.x * _FarShape.y, 1e-6) + v.z * v.z / max(_FarShape.z * _FarShape.z, 1e-6);
    return q > 0.0 ? 2.0 * rsqrt(q) : 0.0;
}

float3 FarPcpTop()
{
    return _FarPcpTex.Load(int3(0, 0, (int)_FarPcpInfo.x)).xyz;
}

// D4 band weight: the computed count of active sites in the footprint n = (w / a)^2 x density against N_crit, blended to the expectation
// over one octave of w (n x 4).
float FarBandWeight(float w)
{
    float r = 0.0;
    if (_FarBand.w > 0.5)
    {
        float u = w / _FarPeriod.w;
        float n = u * u * _FarBand.y;
        r = saturate(0.5 * log2(max(n, 1e-6) / _FarBand.x));
    }
    return r;
}

float3 FarPcpTrilinear(float2 xy, float w)
{
    float lod = clamp(log2(max(w, 1e-3) / _FarPeriod.w) + _FarBand.z, 0.0, _FarPcpInfo.x);
    return _FarPcpTex.SampleLevel(far_trilinear_repeat_sampler, xy * _FarPeriod.y, lod).xyz;
}

// The exact box filter (width w, centre xy) of the piecewise-constant cell field at the level with c_L <= w < 2 c_L plus the level offset
// _FarPcpInfo.y (0: <= 3 x 3 Loads; -1: <= 5 x 5; level 0 below a).
float3 FarPcpBox(float2 xy, float w)
{
    float lv = clamp(floor(log2(max(w, 1e-3) / _FarPeriod.w)) + _FarPcpInfo.y, 0.0, _FarPcpInfo.x);
    int L = (int)lv;
    float c = _FarPeriod.w * exp2(lv);
    int nL = max(((int)_FarPeriod.z) >> L, 1);
    float x0 = (xy.x - 0.5 * w) / c, x1 = (xy.x + 0.5 * w) / c;
    float y0 = (xy.y - 0.5 * w) / c, y1 = (xy.y + 0.5 * w) / c;
    int i0 = (int)floor(x0), i1 = (int)ceil(x1) - 1;
    int j0 = (int)floor(y0), j1 = (int)ceil(y1) - 1;
    float3 s = float3(0.0, 0.0, 0.0);
    [loop]
    for (int j = j0; j <= j1; j++)
    {
        float oy = min(y1, j + 1.0) - max(y0, (float)j);
        int jw = FarWrapIndex(j, nL);
        [loop]
        for (int i = i0; i <= i1; i++)
        {
            float ox = min(x1, i + 1.0) - max(x0, (float)i);
            s += (ox * oy) * _FarPcpTex.Load(int3(FarWrapIndex(i, nL), jw, L)).xyz;
        }
    }
    return s / max((x1 - x0) * (y1 - y0), 1e-12);
}

// The column (c_col, m1, m2) of the footprint: PCP (trilinear or box) blended to the expectation by the band weight.
float3 FarPcpColumn(float2 xy, float w, bool box)
{
    float beta = FarBandWeight(w);
    float3 top = FarPcpTop();
    float3 col = top;
    if (beta < 1.0)
        col = lerp(box ? FarPcpBox(xy, w) : FarPcpTrilinear(xy, w), top, beta);
    return col;
}

// P3-v4 2.3's vertical rule in its CONSERVING form: c_vol(z) = c_col a(z) / a_max; in-cloud k = m1 a_max / (c_col int a dz) (constant
// per column), so int c_vol k dz = m1 (the rule as written, k proportional to p(z), integrates to m1 int a^2 / (a_max int a) < m1).
CoverageSample FarVerticalRule(float3 col, float z, float3 v)
{
    CoverageSample x;
    float a = FarProfileAt((z - _FarLayer.x) / _FarLayer.y).x;
    float c = saturate(col.x);
    x.cVol = c * a / _FarLayer.z;
    x.k = (c > 1e-6 && col.y > 0.0) ? col.y * _FarLayer.z / (c * _FarLayer.y * _FarLayer.w) : 0.0;
    x.r = col.y > 1e-9 ? max(0.0, col.z * c / (col.y * col.y) - 1.0) : 0.0;
    x.lPar = max(FarChordLength(v), COVERAGE_MARCH_TINY_LENGTH);
    x.omega0 = _MarchLight.w;
    return x;
}

// ---------------------------------------------------------------- queries of the per-sample march

// Study copy of CloudSitesListSample with the D3-P05 EXTENDED base rule: vertical width min(w_f, _FarOptions.z); where the vertical box
// meets the site its lateral cover counts as cover, the vertical fraction dilutes kappa.
float4 FarListSampleD3(float3 p, float wF, float3 v)
{
    float hw = 0.5 * wF;
    float spacingM = _MarchSites.z;
    float4 grid = _MarchSiteGrid;
    int gx0 = (int)grid.x, gy0 = (int)grid.y, gnx = (int)grid.z, gny = (int)grid.w;
    int lx0 = max((int)floor((p.x - hw) / spacingM), gx0);
    int lx1 = min((int)floor((p.x + hw) / spacingM), gx0 + gnx - 1);
    int ly0 = max((int)floor((p.y - hw) / spacingM), gy0);
    int ly1 = min((int)floor((p.y + hw) / spacingM), gy0 + gny - 1);
    float wv = min(wF, _FarOptions.z);
    float clear = 1.0, wSum = 0.0, kSum = 0.0, lSum = 0.0;
    for (int iy = ly0; iy <= ly1; iy++)
    {
        for (int ix = lx0; ix <= lx1; ix++)
        {
            uint2 range = _SiteHeads.Load2((uint)((iy - gy0) * gnx + (ix - gx0)) * 4u);
            for (uint k = range.x; k < range.y; k++)
            {
                CloudSiteEntry e = _SiteEntries[k];
                if (max(lx0, e.sx0) != ix || max(ly0, e.sy0) != iy)
                    continue;
                float b = CloudSitesBaseStep(p.z, e.shape.z, wv);
                if (b > 0.0)
                {
                    CloudSite s = CloudSitesFromEntry(e);
                    float lat = CloudSitesLateralCover(s, p, wF);
                    if (lat > 0.0)
                    {
                        clear *= 1.0 - lat;
                        wSum += lat;
                        kSum += lat * b * s.kappa;
                        lSum += lat * CloudSitesChord(s, v);
                    }
                }
            }
        }
    }
    return wSum > 0.0 ? float4(1.0 - clear, kSum / wSum, 0.0, lSum / wSum) : float4(0.0, 0.0, 0.0, 0.0);
}

// CANDIDATE (d) (N1): an APPROXIMATE ellipse-box cover without the disc-triangle closed form. Exact shortcuts first (box wholly outside the
// ellipse's bounding box -> 0; ellipse wholly inside the box -> pi a b / w^2; mapped box wholly inside the unit disc -> 1); else the box is
// split into 3 x 3 sub-boxes, each covered by a linear ramp of the signed distance of its centre to the ellipse across the sub-box width:
// signed distance ~ (1 - r) |q| / r (q = sub-centre relative to the ellipse centre in metres, r its unit radius; exact for a circle).
float FarApproxEllipseBoxCover(float2 d, float2 axis, float a, float b, float wF)
{
    float r = 0.0;
    if (a > CLOUD_SITES_TINY && b > CLOUD_SITES_TINY)
    {
        float h = 0.5 * wF;
        float2 e = sqrt(float2(a * axis.x * (a * axis.x) + b * axis.y * (b * axis.y), a * axis.y * (a * axis.y) + b * axis.x * (b * axis.x)));
        if (abs(d.x) + e.x <= h && abs(d.y) + e.y <= h)
        {
            r = saturate(CLOUD_SITES_PI * a * b / (wF * wF));
        }
        else if (abs(d.x) - h < e.x && abs(d.y) - h < e.y)
        {
            float2 m = CloudSitesMapCorner(d, axis, a, b);
            float rho = 0.70710678 * wF / min(a, b);
            float len = sqrt(dot(m, m));
            if (len + rho <= 1.0)
            {
                r = 1.0;
            }
            else
            {
                float sub = wF / 3.0;
                float sum = 0.0;
                [unroll]
                for (int j = -1; j <= 1; j++)
                {
                    [unroll]
                    for (int i = -1; i <= 1; i++)
                    {
                        float2 q = d + float2(i, j) * sub;
                        float2 u = CloudSitesMapCorner(q, axis, a, b);
                        float ru = sqrt(dot(u, u));
                        float dist = ru > 1e-6 ? (1.0 - ru) * sqrt(dot(q, q)) / ru : min(a, b);
                        sum += saturate(0.5 + dist / sub);
                    }
                }
                r = sum / 9.0;
            }
        }
    }
    return r;
}

// Study copy of CloudSitesListSample (product rule) with the lateral cover by FarApproxEllipseBoxCover (candidate (d)).
float4 FarListSampleApprox(float3 p, float wF, float3 v)
{
    float hw = 0.5 * wF;
    float spacingM = _MarchSites.z;
    float4 grid = _MarchSiteGrid;
    int gx0 = (int)grid.x, gy0 = (int)grid.y, gnx = (int)grid.z, gny = (int)grid.w;
    int lx0 = max((int)floor((p.x - hw) / spacingM), gx0);
    int lx1 = min((int)floor((p.x + hw) / spacingM), gx0 + gnx - 1);
    int ly0 = max((int)floor((p.y - hw) / spacingM), gy0);
    int ly1 = min((int)floor((p.y + hw) / spacingM), gy0 + gny - 1);
    float clear = 1.0, wSum = 0.0, kSum = 0.0, lSum = 0.0, bMax = 0.0;
    for (int iy = ly0; iy <= ly1; iy++)
    {
        for (int ix = lx0; ix <= lx1; ix++)
        {
            uint2 range = _SiteHeads.Load2((uint)((iy - gy0) * gnx + (ix - gx0)) * 4u);
            for (uint k = range.x; k < range.y; k++)
            {
                CloudSiteEntry e = _SiteEntries[k];
                if (max(lx0, e.sx0) != ix || max(ly0, e.sy0) != iy)
                    continue;
                float b = CloudSitesBaseStep(p.z, e.shape.z, wF);
                if (b > 0.0 && p.z < e.shape.w)
                {
                    CloudSite s = CloudSitesFromEntry(e);
                    float ks = CloudSitesCrossSectionScale(s, p.z);
                    float lat = ks > 0.0 ? FarApproxEllipseBoxCover(p.xy - s.xy, s.axis, s.semiMajor * ks, s.semiMinor * ks, wF) : 0.0;
                    if (lat > 0.0)
                    {
                        float c = b * lat;
                        bMax = max(bMax, b);
                        clear *= 1.0 - lat;
                        wSum += c;
                        kSum += c * s.kappa;
                        lSum += c * CloudSitesChord(s, v);
                    }
                }
            }
        }
    }
    return wSum > 0.0 ? float4(bMax * (1.0 - clear), kSum / wSum, 0.0, lSum / wSum) : float4(0.0, 0.0, 0.0, 0.0);
}

// mode: 0 E, 1 Ed3, 2 PT, 3 PB, 4 X, 5 Ea (approximate overlap). The texture part (variant (i): the Cu genus' knee c, k_in / kappa and r)
// multiplies every mode alike, unless _FarOptions.y = 1 (texture off: the comparison frames against REF / M1, which carry no texture part).
CoverageSample FarQuery(float t, float3 d, float b, float delta, int mode, out bool any)
{
    float3 p = MarchStubChart(t, d, b);
    float wF = MarchFootprint(t);
    float3 v = float3(dot(d, _MarchPlaceE.xyz), dot(d, _MarchPlaceN.xyz), dot(d, _MarchPlaceU.xyz));
    float3 pw = float3(FarWrap(p.xy), p.z);
    FqResult q = FieldQueryProcedural(pw, wF, delta, v);
    CoverageSample x;
    x.cVol = 0.0;
    x.k = 0.0;
    x.r = 0.0;
    x.lPar = COVERAGE_MARCH_TINY_LENGTH;
    x.omega0 = _MarchLight.w;
    if (q.count > 0 && q.p0.kind == FQ_KIND_SITES)
    {
        float c = 0.0, k = 0.0, r = 0.0, l = 0.0;
        if (mode == 0)
        {
            float4 s = CloudSitesListSample(_SiteEntries, _SiteHeads, _MarchSiteGrid, _MarchSites.z, pw, wF, v);
            c = s.x;
            k = s.y;
            l = s.w;
        }
        else if (mode == 1)
        {
            float4 s = FarListSampleD3(pw, wF, v);
            c = s.x;
            k = s.y;
            l = s.w;
        }
        else if (mode == 5)
        {
            float4 s = FarListSampleApprox(pw, wF, v);
            c = s.x;
            k = s.y;
            l = s.w;
        }
        else
        {
            float3 col = mode == 4 ? FarPcpTop() : FarPcpColumn(pw.xy, wF, mode == 3);
            CoverageSample y = FarVerticalRule(col, pw.z, v);
            c = y.cVol;
            k = y.k;
            r = y.r;
            l = y.lPar;
        }
        FqPart pp = q.p0;
        bool tex = _FarOptions.y < 0.5;
        float cc = tex ? c * pp.cTex : c;
        if (cc > 0.0 && k > 0.0)
        {
            x.cVol = cc;
            x.k = tex ? k * (pp.kappa > 1e-9 ? pp.kIn / pp.kappa : 1.0) : k;
            x.r = tex ? (1.0 + r) * (1.0 + pp.r) - 1.0 : r;
            x.lPar = max(l, COVERAGE_MARCH_TINY_LENGTH);
        }
    }
    any = x.cVol > 0.0;
    return x;
}

// ---------------------------------------------------------------- the per-sample march (study copy of MarchSegment / MarchPixel)

struct FarLoop
{
    CoverageMarchState s;
    float m, quiet, lStar, n, tau, tLast, hLast;
    float4 bound;   // re-queries, (a), (b), (c)
    bool cloudBefore;
};

// P04f: _FarCs.x = step scale s >= 1 (the scene uploads _MarchStep / s and N_max x s; the floor's w / 4 term is divided here); s = 1 is
// MarchFloor exactly.
float FarFloor(float t, float m, float bC)
{
    float sc = max(_FarCs.x, 1.0);
    float f = m < 1.0 ? _MarchStep.w : max(_MarchStep.w, 0.25 * MarchFootprint(t) / sc);
    return _FarOptions.x > 0.5 ? min(f, max(bC, _MarchStep.w)) : f;
}

void FarApply(inout FarLoop L, CoverageSample x, bool any, float ts, float h, float delta)
{
    if (!any) return;
    float alpha = 1.0;
    if (L.cloudBefore)
    {
        float dt = ts - L.tLast;
        float dz = h - L.hLast;
        alpha = CoverageMarchOverlapAlpha(dz, _MarchOverlap.x, sqrt(max(dt * dt - dz * dz, 0.0)), x.lPar);
    }
    CoverageStepResult r = CoverageMarchStep(L.s, x, delta, alpha, _MarchLight.xyz, CoverageMediaNone());
    L.m += r.ci * r.d;
    L.tau += r.ci * r.d;
    if (x.k > 0.0) L.lStar = 1.0 / ((1.0 - MARCH_G) * x.k);
    L.tLast = ts;
    L.hLast = h;
    L.cloudBefore = true;
}

// P04g: the SITE-EXTENT STEP BOUND SB (_FarSb.x = n_s > 0; 0 = off, every P04d / P04f cell). From the list sites of the step's swept box
// (the period lists, the step's chart track linearised at its start), each site's interval along the central ray where the footprint box
// (half-width w / 2 at the step end) meets the site's bounding box (x, y +- the larger semi-axis, z from base - min(w, h_filter) / 2 to top):
// the step never crosses an entry (it ends there) and inside an interval it is at most (t_out - t_in) / n_s. The caller keeps the floor.
float4 _FarSb;   // x n_s (0 = off), y, z, w 0

float3 FarChartDerivative(float t, float3 d, float b);

float FarSiteBound(float t, float dl, float3 d, float b)
{
    float3 pA = MarchStubChart(t, d, b);
    pA.xy += -_FarPeriod.x * floor(pA.xy * _FarPeriod.y);
    float3 D = FarChartDerivative(t, d, b);
    float3 pB = pA + D * dl;
    float hw = 0.5 * MarchFootprint(t + dl);
    float wb = min(2.0 * hw, _FarOptions.z);
    float2 lo = min(pA.xy, pB.xy) - hw - 50.0, hi = max(pA.xy, pB.xy) + hw + 50.0;
    float spacingM = _MarchSites.z;
    float4 grid = _MarchSiteGrid;
    int gx0 = (int)grid.x, gy0 = (int)grid.y, gnx = (int)grid.z, gny = (int)grid.w;
    // range clamp tested in float before the int cast (P04f-RUN-CHECK: inf would scan the whole grid)
    float2 c0 = floor(lo / spacingM), c1 = floor(hi / spacingM);
    if (!(c1.x - c0.x < 32.0) || !(c1.y - c0.y < 32.0))
    {
        float2 cb = floor(pB.xy / spacingM);
        c0 = max(c0, cb - 16.0);
        c1 = min(c1, cb + 16.0);
    }
    int lx0 = max((int)c0.x, gx0), lx1 = min((int)c1.x, gx0 + gnx - 1);
    int ly0 = max((int)c0.y, gy0), ly1 = min((int)c1.y, gy0 + gny - 1);
    float bound = dl;
    float ns = max(_FarSb.x, 1.0);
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
                float ext = max(e.shape.x, e.shape.y) + hw;
                float3 cMin = float3(e.xyAxis.xy - ext, e.shape.z - 0.5 * wb);
                float3 cMax = float3(e.xyAxis.xy + ext, e.shape.w);
                float tIn = -1e30, tOut = 1e30;
                bool hit = true;
                [unroll]
                for (int ax = 0; ax < 3; ax++)
                {
                    if (abs(D[ax]) < 1e-9)
                    {
                        if (pA[ax] <= cMin[ax] || pA[ax] >= cMax[ax]) hit = false;
                    }
                    else
                    {
                        float t1 = (cMin[ax] - pA[ax]) / D[ax], t2 = (cMax[ax] - pA[ax]) / D[ax];
                        tIn = max(tIn, min(t1, t2));
                        tOut = min(tOut, max(t1, t2));
                    }
                }
                if (!hit || !(tOut > tIn) || tOut <= 0.0) continue;
                if (tIn <= 0.0) bound = min(bound, (tOut - tIn) / ns);
                else bound = min(bound, tIn);
            }
        }
    }
    return bound;
}

void FarSegment(inout FarLoop L, float3 d, float b, float tA, float tB, float xi, int mode, inout bool capped)
{
    float t = tA;
    float pred = MARCH_FAR;
    [loop]
    while (t < tB && L.n < _MarchLimits.x)
    {
        float3 pc = (_MarchCamHi.xyz + t * d) + _MarchCamLo.xyz;
        float cosZ = dot(d, pc) * rsqrt(max(dot(pc, pc), 1.0));
        float bB, bC;
        MarchGeometricBounds(t, cosZ, bB, bC);
        float geo = min(bB, bC);
        float dl0 = min(min(geo, pred), tB - t);
        float fl = min(FarFloor(t, L.m, bC), tB - t);
        float dl = max(dl0, fl);
        if (_FarSb.x > 0.5) dl = max(min(dl, FarSiteBound(t, dl, d, b)), min(fl, dl));
        int which = 0;
        if (!(fl > dl0) && min(geo, pred) <= tB - t)
            which = pred < geo ? 1 : (bB <= bC ? 2 : 3);
        float ts = t + xi * dl;
        bool any;
        CoverageSample x = FarQuery(ts, d, b, dl, mode, any);
        L.n += 1.0;
        if (any)
        {
            for (int k = 0; k < (int)_MarchLimits.z; k++)
            {
                float lo = min(FarFloor(t, L.m, bC), dl);
                float bound = max(MarchOpacityBound(x, lo, dl), lo);
                if (bound >= 0.999 * dl || L.n >= _MarchLimits.x) break;
                dl = bound;
                which = 1;
                ts = t + xi * dl;
                x = FarQuery(ts, d, b, dl, mode, any);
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
        FarApply(L, x, any, ts, h, dl);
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
        t += dl;
        float flN = FarFloor(t, L.m, bC);
        pred = any ? max(MarchOpacityBound(x, min(flN, geo), geo), flN) : MARCH_FAR;
        if (CoverageMarchExpectedTransmittance(L.s) < _MarchLimits.y) return;
    }
    if (t < tB && CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y)
    {
        capped = true;
        float dl = tB - t;
        float ts = t + xi * dl;
        bool any;
        CoverageSample x = FarQuery(ts, d, b, dl, mode, any);
        L.n += 1.0;
        FarApply(L, x, any, ts, MarchAltitude(ts, b), dl);
    }
}

// The shell segments of a ray: [s1A, s1B] and [s2A, s2B] (empty when B <= A), clipped by the sea sphere (the merged distance).
void FarSegments(float3 d, float b, out float s1A, out float s1B, out float s2A, out float s2B)
{
    s1A = 0.0;
    s1B = 0.0;
    s2A = 0.0;
    s2B = 0.0;
    float a0, a1;
    if (!MarchSphere(d, b, _MarchShellR.x, _MarchShellC.x, a0, a1)) return;
    float g0, g1;
    bool below = MarchSphere(d, b, _MarchShellR.y, _MarchShellC.y, g0, g1);
    float e0, e1;
    float sea = (MarchSphere(d, b, _MarchShellR.z, _MarchShellC.z, e0, e1) && e0 > 0.0) ? e0 : MARCH_FAR;
    s1A = max(a0, 0.0);
    s1B = min(below ? g0 : a1, sea);
    if (below && g1 < 0.0) s1B = min(a1, sea);
    if (below && g0 < 0.0 && g1 >= 0.0) s1B = s1A;
    if (below && g1 >= 0.0)
    {
        s2A = max(g1, 0.0);
        s2B = min(a1, sea);
    }
}

void FarMarchPixel(uint2 pixel, int mode)
{
    float3 d = MarchRay(float2(pixel) + 0.5);
    float b = MarchB(d);
    float s1A, s1B, s2A, s2B;
    FarSegments(d, b, s1A, s1B, s2A, s2B);
    float xi = _MarchStbn.Load(int4(pixel.x % (uint)_MarchStbnSize.x, pixel.y % (uint)_MarchStbnSize.y, (uint)_MarchLimits.w, 0));
    FarLoop L;
    L.s = CoverageMarchStart();
    L.m = 0.0;
    L.quiet = 0.0;
    L.lStar = MARCH_FAR;
    L.n = 0.0;
    L.tau = 0.0;
    L.tLast = 0.0;
    L.hLast = 0.0;
    L.bound = float4(0.0, 0.0, 0.0, 0.0);
    L.cloudBefore = false;
    bool capped = false;
    if (s1B > s1A) FarSegment(L, d, b, s1A, s1B, xi, mode, capped);
    if (s2B > s2A && CoverageMarchExpectedTransmittance(L.s) >= _MarchLimits.y) FarSegment(L, d, b, s2A, s2B, xi, mode, capped);
    float T = CoverageMarchExpectedTransmittance(L.s);
    _FarOut0[pixel] = float4(1.0 - T, L.tau, L.n, capped ? 1.0 : 0.0);
    _FarOut1[pixel] = L.bound;
}

// ---------------------------------------------------------------- M1 column march over the PCP

// One integrator step with a given projected cover c_i and in-cloud depth d (CoverageMarchStep's cloud part, no media).
void FarStepCD(inout CoverageMarchState s, float ci, float d, float r, float alpha)
{
    float a = saturate(alpha);
    float tPre = s.tFold * s.tCont;
    float oMax = min(s.c, ci);
    float oRand = s.c * ci;
    float o = (oMax == oRand) ? oMax : a * oMax + (1.0 - a) * oRand;
    float g = CoverageMarchStepFactor(d, r);
    if (ci > 0.0)
    {
        float w = tPre * (o * s.E + (ci - o));
        s.L = s.L + _MarchLight.xyz * (w * _MarchLight.w * (1.0 - g));
    }
    float cNew = saturate(s.c + ci - o);
    if (cNew > 0.0)
    {
        float wa = o / cNew;
        float wb = (s.c - o) / cNew;
        float we = (ci - o) / cNew;
        s.E = saturate(wb * s.E + wa * s.E * g + we * g);
    }
    else
    {
        s.E = 1.0;
    }
    s.c = cNew;
    if (a < COVERAGE_MARCH_FOLD_ALPHA) CoverageMarchFold(s);
}

// Walk one shell segment column by column: step = one column of the box level along the chart's horizontal direction (the whole segment
// for a vertical ray); per column the box column at the step's mid point and the vertical rule integrated over the step's z range.
void FarColumnSegment(inout CoverageMarchState s, inout float n, inout float tau, inout float zPrev, inout bool before, inout bool capped,
    float3 d, float b, float tA, float tB)
{
    float3 v = float3(dot(d, _MarchPlaceE.xyz), dot(d, _MarchPlaceN.xyz), dot(d, _MarchPlaceU.xyz));
    float vh = sqrt(v.x * v.x + v.y * v.y);
    float w0 = MarchFootprint(0.5 * (tA + tB));
    float cL = _FarPeriod.w * exp2(clamp(floor(log2(max(w0, 1e-3) / _FarPeriod.w)), 0.0, _FarPcpInfo.x));
    float dtCol = vh > 1e-6 ? cL / vh : MARCH_FAR;
    float aMax = _FarLayer.z;
    float total = _FarLayer.w;
    float t = tA;
    [loop]
    while (t < tB && n < _MarchLimits.x)
    {
        // The N_max-th step takes the remainder of the segment in one column step (the march's cap rule; counted as a cap hit).
        bool last = n + 1.0 >= _MarchLimits.x;
        float dt = last ? tB - t : min(dtCol, tB - t);
        if (last && dt > dtCol) capped = true;
        float tm = t + 0.5 * dt;
        float3 pm = MarchStubChart(tm, d, b);
        float z0 = MarchAltitude(t, b), z1 = MarchAltitude(t + dt, b);
        float zlo = min(min(z0, z1), pm.z), zhi = max(max(z0, z1), pm.z);
        float zr0 = (zlo - _FarLayer.x) / _FarLayer.y, zr1 = (zhi - _FarLayer.x) / _FarLayer.y;
        n += 1.0;
        if (zr1 > 0.0 && zr0 < 1.0)
        {
            float w = MarchFootprint(tm);
            float3 col = FarPcpColumn(FarWrap(pm.xy), w, true);
            float c = saturate(col.x);
            if (c > 1e-6 && col.y > 0.0)
            {
                float2 p0 = FarProfileAt(zr0), p1 = FarProfileAt(zr1);
                float aPeak = FarProfileAt(clamp(_FarLayer2.x, max(zr0, 0.0), min(zr1, 1.0))).x;
                float ci = c * aPeak / aMax;
                float frac = (p1.y - p0.y) / total;
                float dzm = zhi - zlo;
                float tauSeg = dzm > 1e-3 * dt ? col.y * frac * dt / dzm : col.y * FarProfileAt((pm.z - _FarLayer.x) / _FarLayer.y).x / (total * _FarLayer.y) * dt;
                if (ci > 1e-6 && tauSeg > 0.0)
                {
                    float r = max(0.0, col.z * c / (col.y * col.y) - 1.0);
                    float alpha = before ? CoverageMarchOverlapAlpha(pm.z - zPrev, _MarchOverlap.x, vh * dt, _FarShape.w) : 1.0;
                    FarStepCD(s, ci, tauSeg / ci, r, alpha);
                    tau += tauSeg;
                    zPrev = pm.z;
                    before = true;
                }
            }
        }
        t += dt;
        if (CoverageMarchExpectedTransmittance(s) < _MarchLimits.y) return;
    }
}

void FarColumnPixel(uint2 pixel)
{
    float3 d = MarchRay(float2(pixel) + 0.5);
    float b = MarchB(d);
    float s1A, s1B, s2A, s2B;
    FarSegments(d, b, s1A, s1B, s2A, s2B);
    CoverageMarchState s = CoverageMarchStart();
    float n = 0.0, tau = 0.0, zPrev = 0.0;
    bool before = false, capped = false;
    if (s1B > s1A) FarColumnSegment(s, n, tau, zPrev, before, capped, d, b, s1A, s1B);
    if (s2B > s2A && CoverageMarchExpectedTransmittance(s) >= _MarchLimits.y) FarColumnSegment(s, n, tau, zPrev, before, capped, d, b, s2A, s2B);
    float T = CoverageMarchExpectedTransmittance(s);
    _FarOut0[pixel] = float4(1.0 - T, tau, n, capped ? 1.0 : 0.0);
    _FarOut1[pixel] = float4(0.0, 0.0, 0.0, 0.0);
}

// ---------------------------------------------------------------- REF: exact chords of sub-rays

// d(chart) / dt along the ray at t (x, y of MarchStubChart differentiated; z = d|o + t d| / dt).
float3 FarChartDerivative(float t, float3 d, float b)
{
    float e = _MarchPlaceE.w + t * dot(d, _MarchPlaceE.xyz);
    float a = _MarchPlaceA.w + t * dot(d, _MarchPlaceA.xyz);
    float pz = _MarchPlaceP.w + t * dot(d, _MarchPlaceP.xyz);
    float de = dot(d, _MarchPlaceE.xyz), da = dot(d, _MarchPlaceA.xyz), dpz = dot(d, _MarchPlaceP.xyz);
    float ae2 = a * a + e * e;
    float q = sqrt(ae2);
    float dx = _MarchPlaceLat.y * (a * de - e * da) / ae2;
    float dq = (a * da + e * de) / q;
    float dy = _MarchPlaceLat.z * (q * dpz - pz * dq) / (ae2 + pz * pz);
    float dz = (b + t) / (_MarchShellR.z + MarchAltitude(t, b));
    return float3(dx, dy, dz);
}

// Chord (m along the ray) of the line P + D tau through the site, flat base, tau within [lo, hi]; P04g: also the entry parameter tau of
// the (clipped) chord (MARCH_FAR when it misses). FarChord below is the P04d form.
float FarChordEntry(CloudSite s, float3 P, float3 D, float lo, float hi, out float entry)
{
    entry = MARCH_FAR;
    float2 q0 = P.xy - s.xy;
    float A = max(s.semiMajor, CLOUD_SITES_TINY), B = max(s.semiMinor, CLOUD_SITES_TINY), V = max(s.semiVertical, CLOUD_SITES_TINY);
    float3 u0 = float3((q0.x * s.axis.x + q0.y * s.axis.y) / A, (-q0.x * s.axis.y + q0.y * s.axis.x) / B, (P.z - s.centreM) / V);
    float3 u1 = float3((D.x * s.axis.x + D.y * s.axis.y) / A, (-D.x * s.axis.y + D.y * s.axis.x) / B, D.z / V);
    float qa = dot(u1, u1), qb = dot(u0, u1), qc = dot(u0, u0) - 1.0;
    float disc = qb * qb - qa * qc;
    float r = 0.0;
    if (qa > 0.0 && disc > 0.0)
    {
        float sq = sqrt(disc);
        float ta = (-qb - sq) / qa, tb = (-qb + sq) / qa;
        bool ok = true;
        if (abs(D.z) > 1e-9)
        {
            float tz = (s.baseM - P.z) / D.z;
            if (D.z > 0.0) ta = max(ta, tz);
            else tb = min(tb, tz);
        }
        else
        {
            ok = P.z >= s.baseM;
        }
        ta = max(ta, lo);
        tb = min(tb, hi);
        r = ok ? max(tb - ta, 0.0) : 0.0;
        if (r > 0.0) entry = ta;
    }
    return r;
}

float FarChord(CloudSite s, float3 P, float3 D, float lo, float hi)
{
    float entry;
    return FarChordEntry(s, P, D, lo, hi, entry);
}

// The optical depth of one sub-ray over one shell segment: a walk over the lattice cells under its chart path (steps of <= a / 2), each
// newly reached 5 x 5 neighbourhood cell's site once (monotone paths: a cell outside the previous neighbourhood was never seen).
// P04g: tFirst = the smallest ray parameter t at which the sub-ray enters a site (first-hit depth).
float FarRefSegment(float3 d, float b, float tA, float tB, inout float steps, inout float tFirst)
{
    float a = _FarPeriod.w;
    float3 v = float3(dot(d, _MarchPlaceE.xyz), dot(d, _MarchPlaceN.xyz), dot(d, _MarchPlaceU.xyz));
    float vh = sqrt(v.x * v.x + v.y * v.y);
    float dt = vh > 1e-6 ? 0.5 * a / vh : MARCH_FAR;
    float tau = 0.0;
    int2 prev = int2(0, 0);
    bool first = true;
    float t = tA;
    [loop]
    for (int it = 0; it < 8192; it++)
    {
        float3 P = MarchStubChart(t, d, b);
        int2 c = int2((int)floor(P.x / a), (int)floor(P.y / a));
        if (first || c.x != prev.x || c.y != prev.y)
        {
            float3 D = FarChartDerivative(t, d, b);
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int2 cell = c + int2(dx, dy);
                    if (!first && abs(cell.x - prev.x) <= 2 && abs(cell.y - prev.y) <= 2)
                        continue;
                    bool act;
                    CloudSite s = FarSiteAt(cell.x, cell.y, act);
                    if (act)
                    {
                        float entry;
                        float l = FarChordEntry(s, P, D, tA - t, tB - t, entry);
                        tau += s.kappa * l;
                        if (l > 0.0) tFirst = min(tFirst, t + entry);
                    }
                }
            }
            prev = c;
            first = false;
        }
        steps += 1.0;
        if (t >= tB) break;
        t = min(t + dt, tB);
    }
    return tau;
}

void FarRefPixel(uint2 pixel)
{
    int ns = (int)_FarRect.w;
    // R1: the sub-rays span the display footprint w_f = k_lod theta_disp t (the candidates' box), not the internal pixel: scale
    // s = k_lod theta_disp / theta_int (0.667) about the pixel centre.
    float sc = _MarchFootprint.z * _MarchFootprint.x / _MarchFootprint.y;
    float tSum = 0.0, tauSum = 0.0, steps = 0.0, dSum = 0.0, aSum = 0.0;
    // P04g: _FarRect.z > 0 jitters every sub-ray inside its stratum by a hash of (pixel, sub-ray, _FarRect.z) (the REF noise floor:
    // two REFs with independent jitter); 0 = the P04d regular grid. Out1: alpha-weighted first-hit depth sum, alpha sum (per sub-ray mean).
    uint seed = (uint)_FarRect.z;
    for (int j = 0; j < ns; j++)
    {
        for (int i = 0; i < ns; i++)
        {
            float2 jit = float2(0.5, 0.5);
            if (seed != 0u)
            {
                uint h = CloudSitesMix(pixel.x * 0x9e3779b9u ^ CloudSitesMix(pixel.y + 0x7f4a7c15u * (uint)(j * ns + i)) ^ seed * 0x85ebca6bu);
                jit = float2((CloudSitesMix(h) >> 8) * (1.0 / 16777216.0), (CloudSitesMix(h ^ 0x68e31da4u) >> 8) * (1.0 / 16777216.0));
            }
            float2 off = 0.5 + ((float2(i, j) + jit) / ns - 0.5) * sc;
            float3 d = MarchRay(float2(pixel) + off);
            float b = MarchB(d);
            float s1A, s1B, s2A, s2B;
            FarSegments(d, b, s1A, s1B, s2A, s2B);
            float tau = 0.0, tFirst = MARCH_FAR;
            if (s1B > s1A) tau += FarRefSegment(d, b, s1A, s1B, steps, tFirst);
            if (s2B > s2A) tau += FarRefSegment(d, b, s2A, s2B, steps, tFirst);
            float e = exp(-tau);
            tSum += e;
            tauSum += tau;
            if (tFirst < MARCH_FAR)
            {
                dSum += (1.0 - e) * tFirst;
                aSum += 1.0 - e;
            }
        }
    }
    float inv = 1.0 / (ns * ns);
    _FarOut0[pixel] = float4(1.0 - tSum * inv, tauSum * inv, steps * inv, 0.0);
    _FarOut1[pixel] = float4(dSum * inv, aSum * inv, 0.0, 0.0);
}

#endif // S0_FAR_STUDY_INCLUDED
