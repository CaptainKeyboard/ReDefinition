// Cloud sites and decks (S0 package P03; P3-v4 2.3, 2.4): the cumulus site kernel with a flat, sharp base, the stratocumulus deck closed
// forms, the q-table lookup and the union rules, evaluated per sample on the GPU (P3-v4 5 "Rates: per sample on the GPU"; 6 "the site
// kernel is ~40-60 instructions"). The q table is built on the CPU at load (ActivationTable) and uploaded; the painted stub I1 is the
// CPU's (StubI1) and reaches the GPU through the host (P07). Labelled stub wherever the stub feeds it.
//
// CPU twin: src/Atmospheres/Sites/ (CumulusSiteKernel, CumulusLattice, ScDeck, CoverUnion, ActivationTable, CumulusField, SiteRecordMap,
// SiteLists), the same arithmetic in float; tests in tests/ReDefinition.Tests/Atmospheres/Sites/. GPU and twin agree to float rounding
// (fused multiply-adds, GPU transcendentals), not bit for bit; the integer hash is bit-identical.
//
// ACTIVE-SITE LISTS (S0 P04c, DECISIONS D3-P04b): the per-sample cell scan of P03 is replaced. The compute shader
// ReDefinitionAtmospheresSiteLists.compute builds, whenever I1 changes, per lattice cell the list of the ACTIVE sites whose bounding box
// touches the cell (it calls CloudSitesCumulusHead / CloudSitesCumulusBuild below); CloudSitesListSample reads only the cells the w_f box
// touches and evaluates each site once. The lists are the only site source of the query (and later of the PCP bake, the column query /
// M1, SunPathQuery and P6 shadows). The Cu record of a site is read by EXPLICIT float bilinear (CloudSitesRecordBilinear: 4 Loads + lerp,
// the twin's SiteRecordMap.Record), never by the hardware filter (8-bit sub-texel weights decided activations differently from the twin).
// The record float4 is (amount, base m, top m, kappa 1/m); kappa = tau_E / depth_ref x s_v, computed by the host. It carries NO source
// flag (generator vs painted stub): the host (P07) keeps the WeatherTexel source with the upload and the probe (P08) writes
// StubPlace.ViewDataLine ("stub I1 ...") into the view data of every view drawn from the stub.
// The q table is a StructuredBuffer<float> of CLOUD_SITES_Q_STEPS + 1 values (q at c = i / CLOUD_SITES_Q_STEPS). The seed and the grid
// integers reach the build through a uint buffer (SiteListLayout.Params), never through a float.

#ifndef REDEFINITION_CLOUD_SITES_INCLUDED
#define REDEFINITION_CLOUD_SITES_INCLUDED

#define CLOUD_SITES_TINY 1e-6
#define CLOUD_SITES_PI 3.14159265358979
#define CLOUD_SITES_Q_STEPS 64
// Widest cross-section between base and top as a fraction of the depth (CumulusSiteKernel.CentreFraction).
#define CLOUD_SITES_CENTRE_FRACTION 0.25
// Population (CumulusPopulation): size factor log-uniform [0.5, 2], aspect log-uniform [0.8, 1.25], spacing 0.8 typical diameters.
#define CLOUD_SITES_SIZE_MIN 0.5
#define CLOUD_SITES_SIZE_MAX 2.0
#define CLOUD_SITES_ASPECT_MIN 0.8
#define CLOUD_SITES_ASPECT_MAX 1.25
#define CLOUD_SITES_SPACING_PER_DIAMETER 0.8
#define CLOUD_SITES_GROUP_CU 1u
#define CLOUD_SITES_LIQUID_OMEGA0 1.0
// Exact overlap shortcuts (D3-P04b (e)) are used for footprints up to this width (CumulusSiteKernel.FastOverlapMaxWfM). Set by the P04b
// measurement: they save ~4 ps near (w_f 0.01-1.5 m) and ~3 ps mid (2-8 m) and cost ~18 ps at orbit nadir (73 m).
#define CLOUD_SITES_FAST_OVERLAP_MAX_WF 8.0
// Lattice cells a site's bounding box reaches beyond its own cell on each side (SiteListLayout.ReachCells): largest semi-axis 1.398
// spacings x 1.0001 + 1 mm <= 2.
#define CLOUD_SITES_REACH_CELLS 2

// ---------------------------------------------------------------- hash (lowbias32, C. Wellons, public domain)

uint CloudSitesMix(uint x)
{
    x ^= x >> 16;
    x *= 0x7feb352du;
    x ^= x >> 15;
    x *= 0x846ca68bu;
    x ^= x >> 16;
    return x;
}

uint CloudSitesCellKey(uint seed, uint group, uint phase, int ix, int iy)
{
    uint h = CloudSitesMix(seed);
    h = CloudSitesMix(h ^ group);
    h = CloudSitesMix(h ^ phase);
    h = CloudSitesMix(h ^ asuint(ix));
    h = CloudSitesMix(h ^ asuint(iy));
    return h;
}

float CloudSitesUniform(uint key, uint k)
{
    return (CloudSitesMix(key + k * 0x9e3779b9u) >> 8) * (1.0 / 16777216.0);
}

// ---------------------------------------------------------------- site

struct CloudSite
{
    float2 xy;          // centre [m]
    float2 axis;        // (cos, sin) of the major axis
    float semiMajor;
    float semiMinor;
    float baseM;
    float topM;
    float centreM;
    float semiVertical;
    float kappa;
    float rank;
    bool active;
};

CloudSite CloudSitesMake(float2 xy, float theta, float semiMajor, float semiMinor, float baseM, float topM, float kappa, float rank,
    bool active)
{
    CloudSite s;
    float h = max(topM - baseM, CLOUD_SITES_TINY);
    s.xy = xy;
    s.axis = float2(cos(theta), sin(theta));
    s.semiMajor = semiMajor;
    s.semiMinor = semiMinor;
    s.baseM = baseM;
    s.topM = topM;
    s.centreM = baseM + CLOUD_SITES_CENTRE_FRACTION * h;
    s.semiVertical = (1.0 - CLOUD_SITES_CENTRE_FRACTION) * h;
    s.kappa = kappa;
    s.rank = rank;
    s.active = active;
    return s;
}

// Box-filtered step at the base: the fraction of a vertical box of width wF centred at z above the base.
float CloudSitesBaseStep(float z, float baseM, float wF)
{
    float r = z >= baseM ? 1.0 : 0.0;
    if (wF > CLOUD_SITES_TINY)
        r = saturate((z - baseM) / wF + 0.5);
    return r;
}

float CloudSitesBaseStepIntegral(float z, float baseM, float wF)
{
    float r = max(0.0, z - baseM);
    if (wF > CLOUD_SITES_TINY)
    {
        float t = z - baseM + 0.5 * wF;
        r = t <= 0.0 ? 0.0 : (t >= wF ? z - baseM : t * t / (2.0 * wF));
    }
    return r;
}

float CloudSitesCrossSectionScale(CloudSite s, float z)
{
    float t = (z - s.centreM) / max(s.semiVertical, CLOUD_SITES_TINY);
    return sqrt(max(0.0, 1.0 - t * t));
}

float CloudSitesEllipseRadius2(float2 d, float2 axis, float a, float b)
{
    float u = (d.x * axis.x + d.y * axis.y) / max(a, CLOUD_SITES_TINY);
    float v = (-d.x * axis.y + d.y * axis.x) / max(b, CLOUD_SITES_TINY);
    return u * u + v * v;
}

// Accurate float atan / atan2 with an explicit op sequence (P04c attempt 2, M2): fxc expands the atan2 intrinsic to a polynomial without
// range reduction (relative error 1.3e-4 at small angles, P04c-CHECK M2), which the disc-triangle sums amplify by a / w_f. Method: the
// range reduction of the Cephes Math Library's atanf (S. L. Moshier): |t| > tan(3 pi/8) -> pi/2 + atan(-1/t), |t| > tan(pi/8) -> pi/4 +
// atan((t - 1)/(t + 1)), then atan(x) = x + x^3 P(x^2) with a cubic P. The four coefficients are OUR OWN fit (minimax of the relative
// error on |x| <= tan(pi/8) by Lawson's reweighted least squares in float64; float32 atan2 over the plane: max abs error 2.7e-7 rad, max
// relative 2.3e-7). CumulusSiteKernel.Atan / Atan2 run the same operations in the same order in float (not Math.Atan2).
#define CLOUD_SITES_ATAN_C0 -0.3333294987678528
#define CLOUD_SITES_ATAN_C1 0.19977709650993347
#define CLOUD_SITES_ATAN_C2 -0.1387767344713211
#define CLOUD_SITES_ATAN_C3 0.08053703606128693
#define CLOUD_SITES_HALF_PI 1.5707963267948966
#define CLOUD_SITES_QUARTER_PI 0.7853981633974483

// Written with selects and one division (no branches): the reduced argument is num / den with (num, den) = (-1, a), (a - 1, a + 1) or
// (a, 1); a / 1 is a (the same values as the branched form, fewer live registers when it is inlined eight times per box).
float CloudSitesAtan(float t)
{
    float a = abs(t);
    bool big = a > 2.414213562373095;
    bool mid = a > 0.414213562373095;
    float num = big ? -1.0 : (mid ? a - 1.0 : a);
    float den = big ? a : (mid ? a + 1.0 : 1.0);
    float y = big ? CLOUD_SITES_HALF_PI : (mid ? CLOUD_SITES_QUARTER_PI : 0.0);
    float x = num / den;
    float z = x * x;
    float p = ((CLOUD_SITES_ATAN_C3 * z + CLOUD_SITES_ATAN_C2) * z + CLOUD_SITES_ATAN_C1) * z + CLOUD_SITES_ATAN_C0;
    float r = y + (p * z * x + x);
    return t < 0.0 ? -r : r;
}

float CloudSitesAtan2(float y, float x)
{
    float r = CloudSitesAtan(y / (x != 0.0 ? x : 1.0));
    float shifted = y >= 0.0 ? r + CLOUD_SITES_PI : r - CLOUD_SITES_PI;
    float axis = y > 0.0 ? CLOUD_SITES_HALF_PI : (y < 0.0 ? -CLOUD_SITES_HALF_PI : 0.0);
    return x < 0.0 ? shifted : (x == 0.0 ? axis : r);
}

float CloudSitesSector(float2 p, float2 q)
{
#ifdef CLOUD_SITES_MEASURE_INTRINSIC_ATAN2
    // MEASUREMENT ONLY (P04c attempt 2: the cost of the explicit atan2 against fxc's intrinsic, player shader
    // ReDefinitionS0FieldQueryCostIntrinsic); no product shader defines it.
    return 0.5 * atan2(p.x * q.y - p.y * q.x, p.x * q.x + p.y * q.y);
#else
    return 0.5 * CloudSitesAtan2(p.x * q.y - p.y * q.x, p.x * q.x + p.y * q.y);
#endif
}

// Signed area of the unit disc intersected with the triangle (origin, p, q).
float CloudSitesDiscTriangle(float2 p, float2 q)
{
    float2 d = q - p;
    float a2 = dot(d, d);
    float b2 = dot(p, d);
    float c2 = dot(p, p) - 1.0;
    float disc = b2 * b2 - a2 * c2;
    float r = 0.0;
    if (a2 > 1e-20)
    {
        if (disc <= 0.0)
        {
            r = CloudSitesSector(p, q);
        }
        else
        {
            float sq = sqrt(disc);
            float t1 = saturate((-b2 - sq) / a2);
            float t2 = saturate((-b2 + sq) / a2);
            float2 r1 = p + t1 * d;
            float2 r2 = p + t2 * d;
            r = CloudSitesSector(p, r1) + 0.5 * (r1.x * r2.y - r1.y * r2.x) + CloudSitesSector(r2, q);
        }
    }
    return r;
}

float2 CloudSitesMapCorner(float2 c, float2 axis, float a, float b)
{
    return float2((c.x * axis.x + c.y * axis.y) / a, (-c.x * axis.y + c.y * axis.x) / b);
}

// Area fraction of the axis-aligned box of side wF centred at d (relative to the ellipse centre) inside the ellipse (exact closed form;
// P03's form).
float CloudSitesEllipseBoxCover(float2 d, float2 axis, float a, float b, float wF)
{
    float r = 0.0;
    if (a > CLOUD_SITES_TINY && b > CLOUD_SITES_TINY)
    {
        if (wF <= CLOUD_SITES_TINY)
        {
            r = CloudSitesEllipseRadius2(d, axis, a, b) < 1.0 ? 1.0 : 0.0;
        }
        else
        {
            float h = 0.5 * wF;
            float rr = max(a, b);
            // The ellipse wholly inside the box (its axis-aligned bounding box inside): pi a b / w_f^2, exact.
            float2 e = sqrt(float2(a * axis.x * (a * axis.x) + b * axis.y * (b * axis.y), a * axis.y * (a * axis.y) + b * axis.x * (b * axis.x)));
            if (abs(d.x) + e.x <= h && abs(d.y) + e.y <= h)
            {
                r = saturate(CLOUD_SITES_PI * a * b / (wF * wF));
            }
            else if (abs(d.x) - h < rr && abs(d.y) - h < rr)
            {
                float2 p0 = CloudSitesMapCorner(d + float2(-h, -h), axis, a, b);
                float2 p1 = CloudSitesMapCorner(d + float2(h, -h), axis, a, b);
                float2 p2 = CloudSitesMapCorner(d + float2(h, h), axis, a, b);
                float2 p3 = CloudSitesMapCorner(d + float2(-h, h), axis, a, b);
                if (dot(p0, p0) <= 1.0 && dot(p1, p1) <= 1.0 && dot(p2, p2) <= 1.0 && dot(p3, p3) <= 1.0)
                {
                    r = 1.0;
                }
                else
                {
                    float area = CloudSitesDiscTriangle(p0, p1) + CloudSitesDiscTriangle(p1, p2) + CloudSitesDiscTriangle(p2, p3) +
                                 CloudSitesDiscTriangle(p3, p0);
                    r = saturate(area * a * b / (wF * wF));
                }
            }
        }
    }
    return r;
}

// The exact overlap shortcuts of D3-P04b (e) in front of the closed form (the study's wrapper; P04c attempt 2 keeps them OUTSIDE
// CloudSitesEllipseBoxCover: inside, the extra branch cost ~36 ps at orbit nadir where it is not even taken, P04c-CHECK M1). The box maps to
// the unit-disc space by a linear map whose largest stretch is 1 / min(a, b), so every mapped box point lies within rho = sqrt(2) (wF / 2)
// / min(a, b) of the mapped centre m: |m| >= 1 + rho -> 0, |m| + rho <= 1 -> 1 (exact statements about the true overlap); else the closed
// form. CumulusSiteKernel.EllipseBoxCoverFast the same.
float CloudSitesEllipseBoxCoverFast(float2 d, float2 axis, float a, float b, float wF)
{
    float r = 0.0;
    if (a > CLOUD_SITES_TINY && b > CLOUD_SITES_TINY)
    {
        if (wF <= CLOUD_SITES_TINY)
        {
            r = CloudSitesEllipseRadius2(d, axis, a, b) < 1.0 ? 1.0 : 0.0;
        }
        else
        {
            float2 m = CloudSitesMapCorner(d, axis, a, b);
            float rho = 0.70710678 * wF / min(a, b);
            float len = sqrt(dot(m, m));
            if (len >= 1.0 + rho)
                r = 0.0;
            else if (len + rho <= 1.0)
                r = 1.0;
            else
                r = CloudSitesEllipseBoxCover(d, axis, a, b, wF);
        }
    }
    return r;
}

// Lateral footprint cover of the site at height z (the cross-section ellipse at z in the w_f box), without the base step. The shortcuts
// for wF <= CLOUD_SITES_FAST_OVERLAP_MAX_WF (w_f is nearly uniform along a warp's samples, so the branch is coherent).
float CloudSitesLateralCover(CloudSite s, float3 p, float wF)
{
    float r = 0.0;
    if (p.z < s.topM)
    {
        float k = CloudSitesCrossSectionScale(s, p.z);
        if (k > 0.0)
        {
            if (wF <= CLOUD_SITES_FAST_OVERLAP_MAX_WF)
                r = CloudSitesEllipseBoxCoverFast(p.xy - s.xy, s.axis, s.semiMajor * k, s.semiMinor * k, wF);
            else
                r = CloudSitesEllipseBoxCover(p.xy - s.xy, s.axis, s.semiMajor * k, s.semiMinor * k, wF);
        }
    }
    return r;
}

// Footprint cover of one site: base step x lateral cover (CumulusSiteKernel.FootprintCover).
float CloudSitesFootprintCover(CloudSite s, float3 p, float wF)
{
    return CloudSitesBaseStep(p.z, s.baseM, wF) * CloudSitesLateralCover(s, p, wF);
}

// Column optical depth of the site along the vertical through xy (point column).
float CloudSitesColumnDepth(CloudSite s, float2 xy, float wF)
{
    float r2 = CloudSitesEllipseRadius2(xy - s.xy, s.axis, s.semiMajor, s.semiMinor);
    float r = 0.0;
    if (r2 < 1.0)
    {
        float half = s.semiVertical * sqrt(1.0 - r2);
        float lo = s.centreM - half;
        float hi = min(s.centreM + half, s.topM);
        if (hi > lo)
            r = s.kappa * (CloudSitesBaseStepIntegral(hi, s.baseM, wF) - CloudSitesBaseStepIntegral(lo, s.baseM, wF));
    }
    return r;
}

// Chord of the site's ellipsoid through its centre along the unit direction v (L_par).
float CloudSitesChord(CloudSite s, float3 v)
{
    float u = (v.x * s.axis.x + v.y * s.axis.y) / max(s.semiMajor, CLOUD_SITES_TINY);
    float w = (-v.x * s.axis.y + v.y * s.axis.x) / max(s.semiMinor, CLOUD_SITES_TINY);
    float z = v.z / max(s.semiVertical, CLOUD_SITES_TINY);
    float q = u * u + w * w + z * z;
    return q > 0.0 ? 2.0 * rsqrt(q) : 0.0;
}

// ---------------------------------------------------------------- q table

float CloudSitesActivationProbability(StructuredBuffer<float> qTable, float c)
{
    float r = 0.0;
    if (c >= 1.0)
    {
        r = qTable[CLOUD_SITES_Q_STEPS];
    }
    else if (c > 0.0)
    {
        float x = c * CLOUD_SITES_Q_STEPS;
        int i = min((int)x, CLOUD_SITES_Q_STEPS - 1);
        float f = x - i;
        r = qTable[i] + f * (qTable[i + 1] - qTable[i]);
    }
    return r;
}

// ---------------------------------------------------------------- deck (ScDeck)

struct CloudDeck
{
    float baseM;
    float topM;
    float cover;
    float kappa;
};

// Realised column values between two heights (c_col, m1, m2, base, top).
struct CloudColumn
{
    float cCol;
    float m1;
    float m2;
    float baseM;
    float topM;
};

float CloudDeckVerticalFraction(CloudDeck d, float z, float wF)
{
    float r = (z >= d.baseM && z < d.topM) ? 1.0 : 0.0;
    if (wF > CLOUD_SITES_TINY)
    {
        float lo = max(z - 0.5 * wF, d.baseM);
        float hi = min(z + 0.5 * wF, d.topM);
        r = hi > lo ? (hi - lo) / wF : 0.0;
    }
    return r;
}

float CloudDeckFootprintCover(CloudDeck d, float z, float wF)
{
    return d.cover * CloudDeckVerticalFraction(d, z, wF);
}

CloudColumn CloudDeckColumn(CloudDeck d, float z0, float z1)
{
    CloudColumn c;
    float lo = max(z0, d.baseM);
    float hi = min(z1, d.topM);
    c.cCol = 0.0;
    c.m1 = 0.0;
    c.m2 = 0.0;
    c.baseM = lo;
    c.topM = lo;
    if (hi > lo && d.cover > 0.0)
    {
        float tau = d.kappa * (hi - lo);
        c.cCol = d.cover;
        c.m1 = d.cover * tau;
        c.m2 = d.cover * tau * tau;
        c.topM = hi;
    }
    return c;
}

// Slant path up from z toward a direction with cosine-of-zenith mu > 0.
CloudColumn CloudDeckSlantPathUp(CloudDeck d, float z, float mu)
{
    CloudColumn c = CloudDeckColumn(d, z, 3.0e38);
    float m = max(mu, 1e-4);
    c.m1 /= m;
    c.m2 /= m * m;
    return c;
}

float CloudColumnExpectedTransmittance(CloudColumn c)
{
    return c.cCol > 0.0 ? 1.0 - c.cCol + c.cCol * exp(-c.m1 / c.cCol) : 1.0;
}

// ---------------------------------------------------------------- union rules (CoverUnion)

float CloudSitesRandomOverlap(float cA, float cB)
{
    return 1.0 - (1.0 - cA) * (1.0 - cB);
}

// One exponential-random union step: running cover c of the correlated segment and the next layer's ci with overlap parameter alpha
// (between genus layers alpha = exp(-gap / L_v), gap between the layers, 0 when they touch: Claude's reading, CoverUnion.Alpha);
// the clear fraction of folded segments in clearFolded (fold when alpha < 0.05, the march library's rule). Total = 1 - clearFolded (1 - c).
void CloudSitesUnionStep(inout float c, inout float clearFolded, float ci, float alpha)
{
    float oMax = min(c, ci);
    float oRand = c * ci;
    float o = oMax == oRand ? oMax : alpha * oMax + (1.0 - alpha) * oRand;
    c = saturate(c + ci - o);
    if (alpha < 0.05)
    {
        clearFolded *= 1.0 - c;
        c = 0.0;
    }
}

// ---------------------------------------------------------------- cumulus field (CumulusField)

// The weather state's record at xy (local metres) by EXPLICIT float bilinear over the texel centres (4 Loads + lerp in this order; clamp
// at the edges): the twin of SiteRecordMap.Record. map = (x0, y0 (m), 1 / texel (1/m), slice); size = (nx, ny).
float4 CloudSitesRecordBilinear(Texture2DArray<float4> records, float4 map, float4 size, float2 xy)
{
    float2 g = (xy - map.xy) * map.z - 0.5;
    float2 i0 = floor(g);
    float2 f = g - i0;
    int2 hi = (int2)size.xy - 1;
    int2 a = clamp((int2)i0, int2(0, 0), hi);
    int2 b = clamp((int2)i0 + 1, int2(0, 0), hi);
    int slice = (int)map.w;
    float4 t00 = records.Load(int4(a.x, a.y, slice, 0));
    float4 t10 = records.Load(int4(b.x, a.y, slice, 0));
    float4 t01 = records.Load(int4(a.x, b.y, slice, 0));
    float4 t11 = records.Load(int4(b.x, b.y, slice, 0));
    float4 r0 = t00 + f.x * (t10 - t00);
    float4 r1 = t01 + f.x * (t11 - t01);
    return r0 + f.y * (r1 - r0);
}

// The head of a site (what decides its activity): centre [m], rank, the Cu record at the centre.
struct CloudSiteHead
{
    uint key;
    float2 xy;
    float rank;
    float4 cu;
    bool active;
};

// The head of lattice cell (ix, iy): position and rank by hash, the record by explicit float bilinear, active when rank < q(amount).
CloudSiteHead CloudSitesCumulusHead(StructuredBuffer<float> qTable, uint seed, uint phase, int ix, int iy, float spacingM,
    Texture2DArray<float4> records, float4 recordMap, float4 recordSize)
{
    CloudSiteHead h;
    h.key = CloudSitesCellKey(seed, CLOUD_SITES_GROUP_CU, phase, ix, iy);
    h.xy = (float2(ix, iy) + float2(CloudSitesUniform(h.key, 0u), CloudSitesUniform(h.key, 1u))) * spacingM;
    h.rank = CloudSitesUniform(h.key, 5u);
    h.cu = CloudSitesRecordBilinear(records, recordMap, recordSize, h.xy);
    h.active = h.cu.x > 0.0 && h.rank < CloudSitesActivationProbability(qTable, h.cu.x);
    return h;
}

// The full site from its head; spacing = 0.8 x typical diameter, depth from the record (tallest = layer top).
CloudSite CloudSitesCumulusBuild(CloudSiteHead h, float spacingM)
{
    float size = exp(log(CLOUD_SITES_SIZE_MIN) + CloudSitesUniform(h.key, 2u) * log(CLOUD_SITES_SIZE_MAX / CLOUD_SITES_SIZE_MIN));
    float aspect = exp(log(CLOUD_SITES_ASPECT_MIN) + CloudSitesUniform(h.key, 3u) * log(CLOUD_SITES_ASPECT_MAX / CLOUD_SITES_ASPECT_MIN));
    float theta = CLOUD_SITES_PI * CloudSitesUniform(h.key, 4u);
    float r = 0.5 / CLOUD_SITES_SPACING_PER_DIAMETER * size * spacingM;
    float sa = sqrt(aspect);
    float depth = (h.cu.z - h.cu.y) * size / CLOUD_SITES_SIZE_MAX;
    return CloudSitesMake(h.xy, theta, r * sa, r / sa, h.cu.y, h.cu.y + depth, h.cu.w, h.rank, h.active);
}

// ---------------------------------------------------------------- active-site lists (SiteLists; D3-P04b)

// One list entry (48 bytes; SiteLists.Entry / CloudSiteEntry in the twin): the site as built, and the first lattice cell of its bounding box
// (the cell where a query whose box range starts at or below it evaluates the site, so each site is evaluated once).
struct CloudSiteEntry
{
    float4 xyAxis;      // centre x, y (m), cos, sin of the major axis
    float4 shape;       // semi-major, semi-minor of the widest cross-section (m), base, top (m)
    float kappa;
    int sx0;            // first lattice cell of the bounding box (absolute cell index)
    int sy0;
    float pad;
};

// The axis-aligned bounding box of the widest cross-section, x 1.0001 + 1 mm (conservative against rounding), in lattice cells.
int4 CloudSitesBoundingCells(CloudSite s, float spacingM)
{
    float a = s.semiMajor;
    float b = s.semiMinor;
    float c = s.axis.x;
    float sn = s.axis.y;
    float ex = sqrt(a * c * (a * c) + b * sn * (b * sn)) * 1.0001 + 1e-3;
    float ey = sqrt(a * sn * (a * sn) + b * c * (b * c)) * 1.0001 + 1e-3;
    return int4((int)floor((s.xy.x - ex) / spacingM), (int)floor((s.xy.y - ey) / spacingM), (int)floor((s.xy.x + ex) / spacingM),
                (int)floor((s.xy.y + ey) / spacingM));
}

CloudSiteEntry CloudSitesEntry(CloudSite s, int4 box)
{
    CloudSiteEntry e;
    e.xyAxis = float4(s.xy, s.axis);
    e.shape = float4(s.semiMajor, s.semiMinor, s.baseM, s.topM);
    e.kappa = s.kappa;
    e.sx0 = box.x;
    e.sy0 = box.y;
    e.pad = 0.0;
    return e;
}

// The site of an entry (centre height and vertical semi-axis by CloudSitesMake's arithmetic, so equal to the built site's).
CloudSite CloudSitesFromEntry(CloudSiteEntry e)
{
    float h = max(e.shape.w - e.shape.z, CLOUD_SITES_TINY);
    CloudSite s;
    s.xy = e.xyAxis.xy;
    s.axis = e.xyAxis.zw;
    s.semiMajor = e.shape.x;
    s.semiMinor = e.shape.y;
    s.baseM = e.shape.z;
    s.topM = e.shape.w;
    s.centreM = e.shape.z + CLOUD_SITES_CENTRE_FRACTION * h;
    s.semiVertical = (1.0 - CLOUD_SITES_CENTRE_FRACTION) * h;
    s.kappa = e.kappa;
    s.rank = 0.0;
    s.active = true;
    return s;
}

// The cumulus genus' I2 sample at p (local metres, z above sea level) for a footprint wF and a unit ray direction v, from the lists:
// c_vol = base step x random-overlap union of the lateral covers (bMax (1 - prod(1 - lat))), k = the COVER-WEIGHTED MEAN kappa of the
// contributing sites sum(b lat kappa) / sum(b lat) (order-independent; the weights of L_par and of the PCP's m1 / c_col), r = 0, L_par =
// cover-weighted chord, omega0 liquid. Returns float4(c_vol, k, r, L_par); omega0 is CLOUD_SITES_LIQUID_OMEGA0.
// heads: ByteAddressBuffer of n + 1 uint exclusive offsets (n = list cells; count = heads[i + 1] - heads[i]; no offset cap below 2^32).
// grid: first list cell x, y, cells x, y (integers below 2^24, checked by the host SiteListLayout).
float4 CloudSitesListSample(StructuredBuffer<CloudSiteEntry> entries, ByteAddressBuffer heads, float4 grid, float spacingM, float3 p,
    float wF, float3 v)
{
    float hw = 0.5 * wF;
    int gx0 = (int)grid.x;
    int gy0 = (int)grid.y;
    int gnx = (int)grid.z;
    int gny = (int)grid.w;
    int lx0 = max((int)floor((p.x - hw) / spacingM), gx0);
    int lx1 = min((int)floor((p.x + hw) / spacingM), gx0 + gnx - 1);
    int ly0 = max((int)floor((p.y - hw) / spacingM), gy0);
    int ly1 = min((int)floor((p.y + hw) / spacingM), gy0 + gny - 1);
    float clear = 1.0;
    float wSum = 0.0;
    float kSum = 0.0;
    float lSum = 0.0;
    float bMax = 0.0;
    for (int iy = ly0; iy <= ly1; iy++)
    {
        for (int ix = lx0; ix <= lx1; ix++)
        {
            uint2 range = heads.Load2((uint)((iy - gy0) * gnx + (ix - gx0)) * 4u);
            for (uint k = range.x; k < range.y; k++)
            {
                CloudSiteEntry e = entries[k];
                // Each site once: at the first cell of (its cell range) x (the box's cell range inside the grid).
                if (max(lx0, e.sx0) != ix || max(ly0, e.sy0) != iy)
                    continue;
                float b = CloudSitesBaseStep(p.z, e.shape.z, wF);
                if (b > 0.0)
                {
                    CloudSite s = CloudSitesFromEntry(e);
                    float lat = CloudSitesLateralCover(s, p, wF);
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

#endif // REDEFINITION_CLOUD_SITES_INCLUDED
