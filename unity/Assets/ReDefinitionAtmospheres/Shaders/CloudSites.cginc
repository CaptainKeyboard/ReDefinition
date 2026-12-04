// Cloud sites and decks (S0 package P03; P3-v4 2.3, 2.4): the cumulus site kernel with a flat, sharp base, the stratocumulus deck closed
// forms, the q-table lookup and the union rules, evaluated per sample on the GPU (P3-v4 5 "Rates: per sample on the GPU"; 6 "the site
// kernel is ~40-60 instructions"). The q table is built on the CPU at load (ActivationTable) and uploaded; the painted stub I1 is the
// CPU's (StubI1) and reaches the GPU through the host (P07). Labelled stub wherever the stub feeds it.
//
// CPU twin: src/Atmospheres/Sites/ (CumulusSiteKernel, CumulusLattice, ScDeck, CoverUnion, ActivationTable, CumulusField), the same
// arithmetic in float; tests in tests/ReDefinition.Tests/Atmospheres/Sites/SitesAndStubI1Tests.cs. GPU and twin agree to float rounding
// (fused multiply-adds, GPU transcendentals), not bit for bit; the integer hash is bit-identical.
//
// The includer of CloudSitesCumulusSample() defines, BEFORE including this file:
//   #define CLOUD_SITES_CU_RECORD(xy) ...   an expression giving the weather state's Cu record at the local position xy (metres) as a float4
//                                           (amount, base m, top m, kappa 1/m); kappa = tau_E / depth_ref x s_v, computed by the host.
// The float4 carries NO source flag (generator vs painted stub): the host (P07) keeps the WeatherTexel source with the upload and the
// probe (P08) writes StubPlace.ViewDataLine ("stub I1 ...") into the view data of every view drawn from the stub.
// The includer also binds the q table as a StructuredBuffer<float> of CLOUD_SITES_Q_STEPS + 1 values (q at c = i / CLOUD_SITES_Q_STEPS).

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

float CloudSitesSector(float2 p, float2 q)
{
    return 0.5 * atan2(p.x * q.y - p.y * q.x, p.x * q.x + p.y * q.y);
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

// Area fraction of the axis-aligned box of side wF centred at d (relative to the ellipse centre) inside the ellipse (exact closed form).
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

// Lateral footprint cover of the site at height z (the cross-section ellipse at z in the w_f box), without the base step.
float CloudSitesLateralCover(CloudSite s, float3 p, float wF)
{
    float r = 0.0;
    if (p.z < s.topM)
    {
        float k = CloudSitesCrossSectionScale(s, p.z);
        if (k > 0.0)
            r = CloudSitesEllipseBoxCover(p.xy - s.xy, s.axis, s.semiMajor * k, s.semiMinor * k, wF);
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

#ifdef CLOUD_SITES_CU_RECORD

// The head of a site (what decides its activity): centre [m], rank, the Cu record at the centre.
struct CloudSiteHead
{
    uint key;
    float2 xy;
    float rank;
    float4 cu;
    bool active;
};

CloudSiteHead CloudSitesCumulusHead(StructuredBuffer<float> qTable, uint seed, uint phase, int ix, int iy, float spacingM)
{
    CloudSiteHead h;
    h.key = CloudSitesCellKey(seed, CLOUD_SITES_GROUP_CU, phase, ix, iy);
    h.xy = (float2(ix, iy) + float2(CloudSitesUniform(h.key, 0u), CloudSitesUniform(h.key, 1u))) * spacingM;
    h.rank = CloudSitesUniform(h.key, 5u);
    h.cu = CLOUD_SITES_CU_RECORD(h.xy);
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

// The site of lattice cell (ix, iy) (head + build).
CloudSite CloudSitesCumulusSite(StructuredBuffer<float> qTable, uint seed, uint phase, int ix, int iy, float spacingM)
{
    return CloudSitesCumulusBuild(CloudSitesCumulusHead(qTable, seed, phase, ix, iy, spacingM), spacingM);
}

// The cumulus genus' I2 sample at p (local metres, z above sea level) for a footprint wF and a unit ray direction v: c_vol = base step x
// random-overlap union of the lateral covers, k = kappa, r = 0, L_par = cover-weighted chord, omega0 liquid.
// Returns float4(c_vol, k, r, L_par); omega0 is CLOUD_SITES_LIQUID_OMEGA0.
float4 CloudSitesCumulusSample(StructuredBuffer<float> qTable, uint seed, uint phase, float spacingM, float3 p, float wF, float3 v)
{
    float reach = 0.5 / CLOUD_SITES_SPACING_PER_DIAMETER * CLOUD_SITES_SIZE_MAX * sqrt(CLOUD_SITES_ASPECT_MAX) * spacingM + 0.7072 * wF;
    // A site of cell i has its centre in [i, i + 1) x spacing: cells below floor((p - reach) / spacing) cannot reach p (exact range).
    int x0 = (int)floor((p.x - reach) / spacingM);
    int x1 = (int)floor((p.x + reach) / spacingM);
    int y0 = (int)floor((p.y - reach) / spacingM);
    int y1 = (int)floor((p.y + reach) / spacingM);
    float clear = 1.0;
    float wSum = 0.0;
    float lSum = 0.0;
    float kappa = 0.0;
    float bMax = 0.0;
    for (int iy = y0; iy <= y1; iy++)
    {
        for (int ix = x0; ix <= x1; ix++)
        {
            // The shape is built only for an active site whose base step is non-zero at p (exact skip).
            CloudSiteHead h = CloudSitesCumulusHead(qTable, seed, phase, ix, iy, spacingM);
            float b = CloudSitesBaseStep(p.z, h.cu.y, wF);
            if (h.active && b > 0.0)
            {
                CloudSite s = CloudSitesCumulusBuild(h, spacingM);
                float lat = CloudSitesLateralCover(s, p, wF);
                if (lat > 0.0)
                {
                    bMax = max(bMax, b);
                    clear *= 1.0 - lat;
                    wSum += b * lat;
                    lSum += b * lat * CloudSitesChord(s, v);
                    kappa = s.kappa;
                }
            }
        }
    }
    return float4(bMax * (1.0 - clear), kappa, 0.0, wSum > 0.0 ? lSum / wSum : 0.0);
}

#endif // CLOUD_SITES_CU_RECORD

#endif // REDEFINITION_CLOUD_SITES_INCLUDED
