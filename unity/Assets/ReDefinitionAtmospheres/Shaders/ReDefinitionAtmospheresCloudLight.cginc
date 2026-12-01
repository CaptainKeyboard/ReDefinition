// The light of the own cloud system (package T03), included twice by ReDefinitionAtmospheresLayers.shader:
//   CLOUDLIGHT_DECLARE  the uniforms and the analytic cell (a parity test hook, zero cost while _CellA.w = 0)
//   CLOUDLIGHT_FUNCS    the phase, the light march, the law of the sun's, the sky's and the ground's light, the lights and the light cache
// The functions need LayerDensity and LayerSpans of the including shader, so the second section comes after them.
//
// Model (a source function J at a march sample, radiance towards the viewer per unit extinction; the march integrates it with the
// energy-conserving step of Hillaire 2016, section 5.6.3):
//   J = albedo * ( sum over lights Lc * (D + beam)  +  the sky's and the ground's light )
// THE LAW (master plan 47.1 (A), the third design D3 with D3.10; CloudLightMath is the twin). The cloud is the delta-scaled medium: the forward peak's share
// f = g^2 of the scattering counts as not scattered, and the layers' extinctions ARE that medium's (what the march sees through), g' = g / (1 + g),
// gamma = 3 (1 - g') / 4 (Joseph, Wiscombe, Weinman 1976). No fitted constant.
//   D      the diffuse light: the Eddington two-stream streams F+, F- (Meador and Weaver 1980) at the sample's depth t below the lit surface of a cloud of the
//          depth T, under the incidence mi_e, with a transverse leak (the diffusion's fundamental mode in a column of the cloud's optical half width: a single
//          cloud loses light through its sides, a deck does not; times 1 - the cover share: the neighbours give it back), and the Eddington source toward the
//          viewer, (F+ + F-) / 2 pi + 3 g' (F+ - F-) m / 4 pi, m the viewer's cosine to the lit surface's normal
//   mi     the incidence: the optical depth to the cloud's nearest surface over the one toward the light (a plane top: the sun's sine), weighted by the
//          damping of the diffusion's second mode (a cloud thinner than its transport path has no local incidence)
//   beam   the first scattering and the forward peak's few scatterings along the light's way and back along the ray (Poisson in the peak's optical depth;
//          the orders 0 and 1 exact, the rest with the lobe of the third), the forward lobe blunted with each
//   sky    the conservative streams under a uniform sky on the top and the ground's light from below, at the vertical column through the sample; under equal
//          radiances above and below the sum is that radiance at every depth
//   tau    the optical depth towards the light: a short march of a few taps with growing steps (Schneider 2015)
// Kept from the model before: the dual-lobe Henyey-Greenstein phase, the sun's colour through the air, the bolts, the ambient floor. Gone with their constants
// (fitted to a reference that stopped at scattering order 128): the octaves above the first, the multiple scattering brightness, the diffusion and cell
// diffusion terms, the powder, the sky's opening and its diffused share.
// Lights: the sun and up to two more (moons, planet shine), each marched with its own taps; lightning bolts as point lights.
//
// The light cache (decision prototype B): a camera-following atlas of tau towards the sun and straight up, read instead of the per-sample
// march inside its box.
#ifdef CLOUDLIGHT_DECLARE
float4 _LightP;   // the law's medium (CloudLightMath.Droplets): the diffuse part's g' and gamma, the diffraction peak's share F, 1 / (1 - F)
float4 _PhaseD;   // the droplets' Draine lobe: alpha, its normalisation 1 / (1 + alpha (1 + 2 g^2) / 3), the diffuse depth scale K (1 - its chi2), w unused
float4 _PhaseI;   // the ice (CloudLightMath.Ice, WOLKEN-KONZEPT F7c): g, the diffuse part's g' and gamma, K
float4 _LightR;   // x, z, w unused; y tap step ratio
float4 _LightS;   // moon taps, up taps, z unused (the Cheap kind's sky gain went, WOLKEN-KONZEPT F7c), light cache (1 on)
float4 _LightT;   // bolt count, sun tap count override (0: the march's own), light cache fill taps, how the column above a sample is found (0 from the type's profile and the cloud's body, no taps; 1 taps straight up at every lit sample, 2 taps reused with the sun march, 3 reused and moved by the ray's progress)
float4 _SunAir;   // the sun's colour through the air (FX-T03): extinction rgb along the zenith path at sea level, scale height in m (w <= 0: the frame's sun colour as is); the aerosol component is _LightV.zw
float4 _LightU;   // x, y, z unused; w the sun air's white balance (1: only the air path beyond the zenith reddens)
float4 _LightV;   // x, y unused; z, w the sun air's second component (grey extinction along the zenith path at sea level, scale height in m)
float4 _LightM[4];  // per layer: x, y, z unused (z was the Cheap kind's phase plateau, gone with the ice's real phase, WOLKEN-KONZEPT F7c); w the width in m of the layer's clouds where a sample has no body of its own (the law's optical half width; 0: endless, a deck)
float4 _LightL[4];  // per layer: x 1 the layer is ice (cfg key ice: the Cheap kind's sheet takes _PhaseI), y, z, w unused
float4 _MoonDir[2], _MoonCol[2];   // towards the light; colour times intensity (rgb, 0: off)
float4 _BoltPos[4], _BoltCol[4];   // planet frame position and range (w); colour times intensity
float4 _CellA;    // parity test cell: centre (planet frame) and horizontal radius (w > 0: the cell replaces the layers' density)
float4 _CellB;    // vertical radius, edge softness, flat base (1), extinction
// The light cache (LightCache.cs): a texture array (one slice per voxel layer) of the optical depth towards the sun over a box in a local frame of the planet; x, y, z of the box are its three
// edge vectors (planet frame, length the edge in m; w 1 / the edge squared), _CacheA its corner (w 1 while the march reads it).
float4 _CacheA, _CacheX, _CacheY, _CacheZ;
float4 _CacheH;   // x the near taps of the sun march (the march's own layout over the first taps), y the growth of each of the fill's taps (_LightT.z) over the one before, z the slices
float4 _CacheSlice;   // the fill (a global, never on the material): x the slice being filled, y the slices, z, w the voxels across
UNITY_DECLARE_TEX2DARRAY(_LightCache);

// The cell's bounding sphere along a ray: false where the ray misses it.
bool CellHit(float3 o, float3 d, out float t0, out float t1)
{
    float3 oc = o - _CellA.xyz;
    float b = dot(oc, d);
    float c = dot(oc, oc) - _CellA.w * _CellA.w * 1.1025;
    float disc = b * b - c;
    t0 = 0; t1 = 0;
    if (disc <= 0) return false;
    float s = sqrt(disc);
    t0 = -b - s; t1 = -b + s;
    return true;
}

// The spans of a ray cut to the cell's bounding sphere.
void CellClip(float3 o, float3 d, inout float4 sp)
{
    if (DEV(_CellA.w, 0.0) <= 0) return;
    float c0, c1;
    if (!CellHit(o, d, c0, c1)) { sp = 0; return; }
    sp.x = max(sp.x, c0); sp.y = min(sp.y, c1);
    sp.z = max(sp.z, c0); sp.w = min(sp.w, c1);
    if (sp.y <= sp.x) sp.xy = 0;
    if (sp.w <= sp.z) sp.zw = 0;
}

// The analytic cell of the parity harness (tools/weather_metrics/parity_ref.py scene_single_cloud): an ellipsoid with a smoothstep edge, a
// flat bottom, the extinction _CellB.w.
float CellDensity(float3 pc)
{
    float3 q = pc - _CellA.xyz;
    float rv = _CellB.x;
    float r = sqrt((q.x * q.x + q.y * q.y) / (_CellA.w * _CellA.w) + q.z * q.z / (rv * rv));
    float x = saturate((1.0 - r) / max(_CellB.y, 1e-4));
    float v = x * x * (3.0 - 2.0 * x);
    if (_CellB.z > 0.5 && q.z <= -0.5 * rv) v = 0;
    return _CellB.w * v;
}
#endif

#ifdef CLOUDLIGHT_FUNCS
static const float LIGHT_INV4PI = 0.07957747;

float Hg(float mu, float g)
{
    return (1.0 - g * g) / (4.0 * PI * pow(max(1.0 + g * g - 2.0 * g * mu, 1e-6), 1.5));
}

// The droplets' Draine lobe (_PhaseP.y its g, _PhaseD.x alpha, _PhaseD.y its normalisation).
float DraineLobe(float mu)
{
    return Hg(mu, _PhaseP.y) * (1.0 + _PhaseD.x * mu * mu) * _PhaseD.y;
}

// The droplets' phase function (WOLKEN-KONZEPT F7a; Jendersie and d'Eon 2023): the diffraction peak (_PhaseP.x its g, _PhaseP.z its weight) and the Draine lobe.
float Phase(float mu)
{
    return _PhaseP.z * Hg(mu, _PhaseP.x) + (1.0 - _PhaseP.z) * DraineLobe(mu);
}

float Luma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

// The share of the sun's colour that reaches a point after the air above it (FX-T03): Beer-Lambert with an extinction per channel, the
// airmass of Kasten and Young (1989, Applied Optics 28: m = 1 / (sin h + 0.50572 (h + 6.07995 deg)^-1.6364)) and the air thinning with the
// point's altitude. A low sun comes out red (blue is removed first); the sun below the horizon gives nothing.
float3 SunAir(float3 pc, float3 sunDir)
{
    if (_SunAir.w <= 0) return 1.0;
    float3 up = pc * rsqrt(max(dot(pc, pc), 1.0));
    float s = clamp(dot(up, sunDir), -1.0, 1.0);
    float elev = asin(s) * 57.29577951;
    float m = 1.0 / (max(s, 0.0) + 0.50572 * pow(max(elev + 6.07995, 0.05), -1.6364));
    float h = max(length(pc) - _PlanetR, 0.0);
    float3 tau = _SunAir.xyz * exp(-h / _SunAir.w) + _LightV.z * exp(-h / _LightV.w);   // Rayleigh and aerosol, each with its own scale height (E40)
    // White balance (T03v2, _LightU.w): the frame's sun colour is the sun at the zenith above the point; only the air path beyond it reddens.
    if (_LightU.w > 0.5) m = max(m - 1.0, 0.0);
    return exp(-tau * m) * smoothstep(-0.02, 0.0, s);
}

// The sky light's share at a point against the camera's own sky (master plan 46.4): the ambient and the air's in-scatter are one value a frame, read for the camera's place.
// A cloud on the night side seen from the day side must not keep the day's: the share is the sun's light on the air at the point (SunAir's luminance) over the same at sea
// level under the camera (_FarE.w), at most 1. Camera and cloud under the same sky: 1. _FarE.w 0 (the camera in the night, or not set): 1 everywhere.
float DayShare(float3 sunAir)
{
    return min(1.0, (Luma(sunAir) + 0.01) / (_FarE.w + 0.01));
}

// The most taps a march sample's light takes through one OTHER layer (LightTau).
#define LIGHT_OTHER_TAPS 16

// The optical depth from a point along a direction through all layers (x) and its part inside the layer `own` (y: the law reads a single cloud's own depth toward the
// light apart from the other layers'): the own layer with `steps` taps of growing size (each `ratio` times the one before) over at most `range` m (below 0: up to -range m from pc),
// the other layers with even taps of about one of that layer's noise scales (at least a quarter of `steps` and two, at most LIGHT_OTHER_TAPS) (own < 0: all layers with `steps` growing taps).
// The other layers' taps: four taps each twice the one before over a span of 10 km are 0.7 to 5.3 km long, and each reads the density at one point: a cloud above
// between those points cast no shadow, one on a point a hard-edged shadow of the tap's whole length, and the shadows changed completely with the tap count (K-T2
// perfNpic2560dlssqshadowtaps, PRUEFPROTOKOLL 202). Even taps of the layer's noise scale (a cumulus layer's 250 m, up to the cap) resolve the clouds the way the layer
// draws them; a map-empty tap ends at the coverage bound.
// CLOUDR2 P3: the first `eroded` taps of each span read the density with its erosion detail (the lobes that shade each other are the detail's, not the shape's); the others the shape only.
float2 LightTau(float3 pc, float3 dir, int own, int steps, float t, int eroded, float range, float ratioIn)
{
    float2 tau = 0;
    float ratio = max(ratioIn, 1.0);
    // Measurement only (layers.costDebug bit 32): the other layers with the former half of the taps, each `ratio` times the one before.
    bool formerOther = fmod(floor(DEV(_CostP.y, 0.0) / 32.0), 2.0) > 0.5;
    [loop] for (int lj = 0; lj < MAXL; lj++)
    {
        if (lj >= (int)_LayerCount) break;
        // Cost attribution only (layers.costDebug bit 8): the march towards a light crosses the sample's own layer alone.
        if (own >= 0 && lj != own && fmod(floor(DEV(_CostP.y, 0.0) * 0.125), 2.0) > 0.5) continue;
        float4 sp;
        LayerSpans(lj, pc, dir, 1e30, sp);
        CellClip(pc, dir, sp);
        bool other = own >= 0 && lj != own;
        [loop] for (int k = 0; k < 2; k++)
        {
            float a = k == 0 ? sp.x : sp.z, b = k == 0 ? sp.y : sp.w;
            // range > 0: at most that far from the span's start; range < 0: no farther than -range from pc (the light cache's near taps, whose far part the cache holds).
            b = range < 0 ? min(b, -range) : min(b, a + range);
            if (b <= a) continue;
            int n = other ? max(1, steps / 2) : steps;
            float r = ratio;
            [branch] if (other && !formerOther)
            {
                float scale = _LayerD[lj].y > 0.0 ? 1.0 / _LayerD[lj].y : b - a;
                // At least a quarter of `steps` (two of the sun's eight), it was a half: the taps are one noise scale long by their own rule, and a span shorter than
                // four scales (a thin sheet above, crossed steeply) took four where its length asks for one or two (PRUEFPROTOKOLL 409: the light march is 3.4 ms of
                // the dense sky's view from above, where a pixel marches to the sun once or twice and each march crosses every other layer).
                n = clamp((int)ceil((b - a) / max(scale, 1.0)), max(2, steps / 4), LIGHT_OTHER_TAPS);
                r = 1.0;
            }
            float norm = r == 1.0 ? (float)n : (pow(r, (float)n) - 1.0) / (r - 1.0);
            float prev = a;
            float gain = 1.0;
            float acc = 0;
            [loop] for (int i = 0; i < 64; i++)
            {
                if (i >= n) break;
                float len = (b - a) * gain / norm;
                float edge = prev + len;
                float mid = 0.5 * (prev + edge);
                float3 q = pc + dir * mid;
                float qs;
                gRayVertical = max(abs(dot(dir, q)) / max(length(q), 1.0), 1e-3);   // the far mean's chord lies along the light here (ShapeShare)
                DensityRead qr;   // the tap needs only the density
                acc += LayerDensityEx(lj, q, length(q) - _PlanetR, t, i < eroded ? 2 : 1, qs, qr) * (edge - prev);   // the light path reads the shape only, not the erosion detail (T02), except the first taps (P3)
                prev = edge;
                gain *= r;
                // OPT2 for the light (PRUEFPROTOKOLL 439): where the map is empty around an even tap, the next taps' midpoints within its empty reach are empty too and add
                // nothing; they are skipped, as the march and the cloud shadow leap over theirs (the sum is the same). A reach that is not a number fails the test.
                [branch] if (r == 1.0 && qr.emptyM > 0.0)
                {
                    int skip = (int)min(floor(qr.emptyM / max(len, 1.0)), 64.0);
                    i += skip;
                    prev += skip * len;
                }
            }
            tau += float2(acc, lj == own ? acc : 0.0);
        }
    }
    return tau;
}

// ---- the light cache ----
// The optical depth towards the sun at a point from the cache (bilinear in each slice, linear between the two slices); inside is false outside the box.
float CacheFetch(float3 pc, out bool inside)
{
    float3 f = pc - _CacheA.xyz;
    float3 uvw = float3(dot(f, _CacheX.xyz) * _CacheX.w, dot(f, _CacheY.xyz) * _CacheY.w, dot(f, _CacheZ.xyz) * _CacheZ.w);
    inside = all(uvw >= 0.0) && all(uvw <= 1.0);
    float z = clamp(uvw.z * _CacheH.z - 0.5, 0.0, _CacheH.z - 1.0);
    float z0 = floor(z);
    float a = UNITY_SAMPLE_TEX2DARRAY_LOD(_LightCache, float3(uvw.xy, z0), 0).r;
    float b = UNITY_SAMPLE_TEX2DARRAY_LOD(_LightCache, float3(uvw.xy, min(z0 + 1.0, _CacheH.z - 1.0)), 0).r;
    return lerp(a, b, z - z0);
}

// The share of the sun march's length that its first `near` taps cover (the layout of LightTau: each tap `ratio` times the one before).
float NearShare(int near, int steps, float ratio)
{
    return ratio <= 1.0 ? (float)near / steps : (pow(ratio, (float)near) - 1.0) / (pow(ratio, (float)steps) - 1.0);
}

// ---- the law (CloudLightMath is the twin, function for function) ----
// The streams F+ (back toward the lit surface) and F- (onward) at the depth t of a cloud of the depth T (both along the lit surface's normal, optical depths of the
// scaled medium), under the incidence mu0 and with the transverse leak l, per unit of the light's irradiance on a plane facing it. Meador and Weaver's Eddington
// two-stream with gamma1 = gamma + l, gamma2 = gamma, gamma3 = (2 - 3 g' mu0) / 4 and a single-scattering albedo of 1; F-(0) = 0, F+(T) = 0. Without a leak
// (k T below 0.01) the conservative closed form: the general solution divides by k there.
void LawStreams(float t, float T, float mu0, float l, out float fp, out float fm)
{
    float gam = _LightP.y;
    float g3 = 0.25 * (2.0 - 3.0 * _LightP.x * mu0);
    float im = 1.0 / mu0;
    float k = sqrt(l * (2.0 * gam + l));
    float e = exp(-t * im);
    [branch] if (k * T < 0.01)
    {
        float kk = gam * mu0 - g3;
        float c = -mu0 * ((1.0 + kk) - kk * exp(-T * im)) / (1.0 + gam * T);
        fp = gam * c * t - mu0 * kk * e + c + mu0 * (1.0 + kk);
        fm = fp - (mu0 * e + c);
    }
    else
    {
        float g1 = gam + l, g4 = 1.0 - g3;
        // the particular solution A exp(-t / mu0), B exp(-t / mu0); its determinant floored with its sign
        float det = gam * gam - (g1 + im) * (g1 - im);
        det = abs(det) < 1e-5 ? (det < 0.0 ? -1e-5 : 1e-5) : det;
        float A = (-g3 * (g1 - im) - gam * g4) / det;
        float B = (-(g1 + im) * g4 - gam * g3) / det;
        // the homogeneous solutions, written from both ends so that no exponential grows
        float rp = (g1 - k) / gam, rm = (g1 + k) / gam;
        float e1 = exp(-k * (T - t)), e2 = exp(-k * t);
        float eT = e1 * e2, eb = exp(-T * im);
        float d2 = rp * eT * eT - rm;
        float c1 = (-B * eT + rm * A * eb) / d2;
        float c2 = (-A * eb * rp * eT + B) / d2;
        fp = c1 * e1 + c2 * e2 + A * e;
        fm = c1 * rp * e1 + c2 * rm * e2 + B * e;
    }
}

// The leak of a cloud of the optical half width ta: the diffusion equation's fundamental mode across a column (j01 = 2.405) with Marshak's extrapolation length.
float LawLeak(float ta)
{
    float b = 2.405 / (ta + 2.0 / (3.0 * (1.0 - _LightP.x)));
    return b * b / (2.0 * _LightP.y);
}

// The Eddington source toward a viewer whose cosine to the lit surface's normal is m, per unit extinction.
float LawSource(float fp, float fm, float m)
{
    return max((fp + fm) * (0.5 / PI) + 3.0 * _LightP.x * (fp - fm) * m * (0.25 / PI), 0.0);
}

// The beam: the first scattering and the diffraction peak's scatterings. ts the optical depth toward the light, tr back along the ray; x = F (ts + tr) / (1 - F) is
// the mean number of diffraction-peak scatterings on that way; the orders 0 and 1 with the peak at g1 and g1^2, the rest at g1^4 (the Draine lobe is every order's).
// The lobes depend on the angle between the ray and the light alone: LawLobes once per ray and light (the march sets the sun's, gSunLobes, before its samples; four
// powers a sample otherwise): the peak at g1, g1^2, g1^4 and the Draine lobe.
float4 LawLobes(float mu)
{
    float g1 = _PhaseP.x, g2 = g1 * g1;
    return float4(Hg(mu, g1), Hg(mu, g2), Hg(mu, g2 * g2), DraineLobe(mu));
}
static float4 gSunLobes = 0.0;
// The far mean's two numbers of a ray and a light (mu the cosine between them): x the Lambert sphere's mean incidence at the phase angle, y the lit share of the
// visible surface.
float2 LawFar(float mu)
{
    float ca = clamp(-mu, -1.0, 1.0);
    return float2(clamp((2.0 / 3.0) * (sqrt(1.0 - ca * ca) + (PI - acos(ca)) * ca) / PI, 0.05, 1.0), 0.5 * (1.0 + ca));
}
static float2 gSunFar = 0.0;

float LawBeam(float4 lobes, float ts, float tr)
{
    float x = _LightP.z * (ts + tr) * _LightP.w;
    float forward = exp(-x) * (lobes.x + x * lobes.y - (1.0 + x) * lobes.z) + lobes.z;
    return exp(-ts) * (_PhaseP.z * forward + (1.0 - _PhaseP.z) * lobes.w) * _LightP.w;
}

// A thin sheet's light without a light march (the Cheap kind; CloudLightMath.SheetLight is the twin; WOLKEN-KONZEPT F7c): the depth toward the light inside the
// sheet is the nominal extinction times the height above the sample over the light's sine (D3.10 A6); the beam the medium's (the droplets' LawBeam, the ice's one
// HG lobe); the diffuse part the conservative streams of the sheet along the vertical (LawStreams' closed form, the medium's g', gamma and K). tn the vertical depth
// above the sample, T the sheet's, sinE the light's sine, mu the cosine between the ray and the light, mView the ray's cosine to the viewer side of the vertical,
// tr the ray's depth so far; per unit of the light's irradiance.
float SheetLight(float tn, float T, float sinE, float mu, float mView, float tr, float4 lobes, bool ice)
{
    sinE = clamp(sinE, 1e-3, 1.0);
    float ts = tn / sinE;
    float beam = ice ? exp(-ts) * Hg(mu, _PhaseI.x) : LawBeam(lobes, ts, tr);
    float4 med = ice ? _PhaseI : float4(_PhaseP.x, _LightP.x, _LightP.y, _PhaseD.z);   // g, g', gamma, K
    float gs = med.y, gam = med.z;
    float t = med.w * tn, TT = med.w * max(T, tn);
    float g3 = 0.25 * (2.0 - 3.0 * gs * sinE), im = 1.0 / sinE, e = exp(-t * im);
    float kk = gam * sinE - g3;
    float c = -sinE * ((1.0 + kk) - kk * exp(-TT * im)) / (1.0 + gam * TT);
    float fp = gam * c * t - sinE * kk * e + c + sinE * (1.0 + kk);
    float fm = fp - (sinE * e + c);
    return max((fp + fm) * (0.5 / PI) + 3.0 * gs * (fp - fm) * mView * (0.25 / PI), 0.0) + beam;
}

// What the march hands the law about its sample (DensityRead's part and the ray's): see LightSource.
struct LightIn
{
    float sn, fc, column, columnAll, farW;
    float bodyQ, bodyXv, bodyHv, semiR, semiH;
    float tr;        // the optical depth along the view ray from the camera's side to the sample
    float trLayer;   // the part of it inside the sample's layer
};

// The cloud at the sample as the law sees it: the same for every light.
struct LawCloud
{
    float tn;      // the optical depth to the cloud's nearest surface
    float T;       // the cloud's optical depth along the lit normal
    float w;       // the incidence's weight (the second mode's damping)
    float leak;
    float nu;      // the lit normal's vertical share
    float farW;    // the far mean's weight: the sample stands for a whole cloud
    float ta;
    float trLayer;
};

// One light's source at a sample per unit of its irradiance: D + beam. ts the optical depth toward the light through everything, tsOwn its part inside the
// sample's own cloud; the rest lies in other clouds and counts as a deck above, lit at the light's sine (D3.10 A3).
float LawLight(LawCloud c, float3 ldir, float3 d, float3 up, float ts, float tsOwn, float tr, float4 lobes, float2 far)
{
    float sinE = clamp(dot(up, ldir), 1e-3, 1.0), cosE = max(sqrt(1.0 - sinE * sinE), 1e-3);
    tsOwn = min(tsOwn, ts);
    float tsOther = ts - tsOwn;
    float mi = clamp((c.tn + 0.01) / (tsOwn + 0.01), 0.05, 1.0);
    float tsBeam = ts, beamShare = 1.0;
    [branch] if (c.farW > 0.0)
    {
        // THE FAR MEAN (D3.9): the sample stands for a whole cloud below the pixel. Its incidence is the Lambert sphere's mean at the phase angle (far.x: once per
        // ray and light); its depth toward the light the neighbours' shade plus what the ray has crossed of the layer; of its visible surface the share p (far.y)
        // is lit, the rest lies a chord deeper (ONE beam at the lit share's depth times p + (1 - p) exp(-4/3 ta): the deeper share's lobes are taken as the lit
        // share's, three exponentials a sample less than two beams).
        mi = lerp(mi, far.x, c.farW);
        tsOwn = lerp(tsOwn, tsOwn + c.trLayer, c.farW);
        tsBeam = ts + c.farW * c.trLayer;
        beamShare = lerp(1.0, far.y + (1.0 - far.y) * exp(-(4.0 / 3.0) * c.ta), c.farW);
    }
    float beam = LawBeam(lobes, tsBeam, tr) * beamShare;
    float mie = 1.0 - c.w * (1.0 - mi);
    float t = mie * tsOwn + sinE * tsOther;
    float Tt = max(c.T, mie * tsOwn) + sinE * tsOther;
    float fp, fm;
    // the diffuse part in the Draine lobe's delta-scaled depth (K times the march's; c.w and c.leak are written in it already)
    LawStreams(_PhaseD.z * t, _PhaseD.z * Tt, mie, c.leak, fp, fm);
    // The viewer's cosine to the lit normal n = nu up + nb sh (sh the light's horizontal direction); the normal's share across the light's plane is not known.
    float nb = clamp((mi - c.nu * sinE) / cosE, -sqrt(saturate(1.0 - c.nu * c.nu)), sqrt(saturate(1.0 - c.nu * c.nu)));
    float3 sh = (ldir - sinE * up) / cosE;
    float m = -(c.nu * dot(d, up) + nb * dot(d, sh));
    return LawSource(fp, fm, m) + beam;
}

float3 BoltLight(float3 pc)
{
    float3 sum = 0;
    int n = (int)_LightT.x;
    [loop] for (int k = 0; k < 4; k++)
    {
        if (k >= n) break;
        float3 v = _BoltPos[k].xyz - pc;
        float r = max(_BoltPos[k].w, 1.0);
        sum += _BoltCol[k].rgb / (1.0 + dot(v, v) / (r * r));
    }
    return sum;
}

// The source function at a march sample of a lit layer (kind 0 weather). dir and amb return the direct and ambient parts (the aid view).
// tauReuse.x >= 0: the optical depth towards the sun of an earlier sample of the span (the cost package's reuse) and, in y, its part inside the own layer;
// tauSunOut returns the two used.
// tauUpReuse >= 0: the optical depth straight up of an earlier sample (the cost package T05's up-tap reuse, UpMode 1); tauUpOut returns the one used.
// _LightT.w is the up mode: 0 no taps (the column above from the cloud's body, in a deck the type's profile column, PRUEFPROTOKOLL 307), 1 a tap march at every lit
// sample, 2 and 3 the taps reused with the sun march's reuse (3 moved by the ray's progress).
// topAlt: the altitudes of the top and the base of the cloud type at the sample (the march's DensityRead.topAlt, .baseAlt).
// lin: what the density read and the ray hand the law (LightIn); dens: the sample's own density (the nominal extinction where the read gave none: the parity cell).
//
// WHAT THE LAW IS HANDED (D3.1, D3.10; all optical depths are the march's own):
//   a single cloud's body, while the field is open (sb = saturate((0.8 - cover share) / 0.3), 1 up to a share of 0.5): the depth to its nearest surface sn q,
//   its optical half width sn sqrt(semiR semiH), its depth 2 ta, the ellipsoid's normal; as the field closes these fade into the layer's: the column above (the
//   type's profile in a deck, else the nominal extinction times the height to the type's top), the type's whole column, half the layer's cloud width, the normal up.
//   The leak is the cloud's times 1 - the cover share: what leaves a cloud's side its neighbours give back in the share the field is covered (a deck's rim leaks,
//   its inside does not).

float3 LightSource(float3 pc, float3 d, float dens, int li, float t, float2 tauReuse, float tauUpReuse, float2 topAlt, LightIn lin, out float3 dirPart,
                   out float3 ambPart, out float taps, out float2 tauSunOut, out float tauUpOut)
{
    float3 sunDir = _Sun.xyz;
    int steps = _LightT.y > 0.5 ? (int)_LightT.y : (int)_MarchP.y;
    taps = 0;
    float tauSun = -1;
    // The light cache: the march's own first _CacheH.x taps over the distance they cover in a 12 km span (where a span is that long, their places are unchanged), the rest
    // of the way to the sun from the cache at that distance; every layer's near taps stop there, so nothing is counted twice.
    float sunRange = _Sun.w, farTau = 0.0;
    int sunSteps = steps;
    [branch] if (_LightS.w > 0.5 && tauReuse.x < 0 && (int)_CacheH.x < steps)
    {
        float near = _Sun.w * NearShare((int)_CacheH.x, steps, max(_LightR.y, 1.0));
        bool inside;
        float cached = CacheFetch(pc + sunDir * near, inside);
        if (inside) { sunRange = -near; sunSteps = max(1, (int)_CacheH.x); farTau = cached; }
    }
    if (tauReuse.x >= 0) tauSun = tauReuse.x;
    taps = tauSun >= 0 ? 0.5 : sunSteps;
    float3 sunAir = SunAir(pc, sunDir);
    float3 sunCol = _SunColor.rgb * sunAir;
    float day = DayShare(sunAir);
    // CLOUDR2 P4: the sun's, both moons' and the up tap's optical depths come from ONE call site of LightTau in a loop (the compiler inlines every call: five copies of the light march, each
    // with a copy of the density, were what the Unity 2019.4 shader compiler choked on). Slot 0 the sun, 1 and 2 the moons, 3 straight up.
    int moonSteps = max(1, (int)_LightS.x);
    #define LIGHT_SLOTS 4
    #define LIGHT_ERODED k == 0 ? (int)_BlendP.w : 0
    float3 tdir[LIGHT_SLOTS];
    int tsteps[LIGHT_SLOTS];
    float2 ttau[LIGHT_SLOTS];   // x the optical depth toward the light, y its part inside the own layer
    float trange[LIGHT_SLOTS];
    bool need[LIGHT_SLOTS];
    tdir[0] = sunDir; tsteps[0] = sunSteps; need[0] = tauSun < 0 && Luma(sunCol) > 0;
    trange[0] = sunRange; trange[1] = _Sun.w; trange[2] = _Sun.w; trange[3] = _Sun.w;
    tdir[1] = _MoonDir[0].xyz; tsteps[1] = moonSteps; need[1] = Luma(_MoonCol[0].rgb) > 0;
    tdir[2] = _MoonDir[1].xyz; tsteps[2] = moonSteps; need[2] = Luma(_MoonCol[1].rgb) > 0;
    tdir[3] = normalize(pc); tsteps[3] = max(1, (int)_LightS.y);
    need[3] = !(_LightT.w > 1.5 && tauUpReuse >= 0) && _LightT.w > 0.5;
    [loop] for (int k = 0; k < LIGHT_SLOTS; k++)
    {
        ttau[k] = 0.0;
        if (!need[k]) continue;
        ttau[k] = LightTau(pc, tdir[k], li, tsteps[k], t, LIGHT_ERODED, trange[k], _LightR.y);
    }
    // With the light cache the near taps cover only the first part of the way; the cache holds ONE sum for the rest. Its own-layer part is taken in the share
    // the near taps found (a sample deep in its own cloud: all of it; one with nothing of its own near it: none), so a single cloud's own depth toward the sun
    // is not cut at the near taps' reach (the review of PRUEFPROTOKOLL 420).
    if (need[0])
    {
        tauSun = ttau[0].x + farTau;
        ttau[0].y += farTau * ttau[0].y / max(ttau[0].x, 1e-4);
    }
    #undef LIGHT_ERODED
    tauSun = max(tauSun, 0.0);
    float ownNear = need[0] ? ttau[0].y : max(tauReuse.y, 0.0);
    tauSunOut = float2(tauSun, ownNear);
    // THE CLOUD AT THE SAMPLE, as the law sees it (the comment above LightSource).
    float3 up = pc * rsqrt(max(dot(pc, pc), 1.0));
    float alt = length(pc) - _PlanetR;
    float typeH = max(topAlt.x - topAlt.y, 1.0);
    float hAbove = max(topAlt.x - alt, 0.0), hBelow = max(alt - topAlt.y, 0.0);
    float sn = lin.sn > 0.0 ? lin.sn : dens;
    float tuL = lin.column > 0.0 ? lin.column : sn * hAbove;
    float TL = lin.columnAll > 0.0 ? lin.columnAll : sn * typeH;
    tauUpOut = 0;
    [branch] if (_LightT.w > 0.5)
    {
        // The column above measured by taps straight up (the own layer's part; the other layers' enter through the sun's march).
        float tu = (_LightT.w > 1.5 && tauUpReuse >= 0) ? tauUpReuse : ttau[3].y;
        if (need[3]) taps += max(1, (int)_LightS.y);
        tauUpOut = tu;
        tuL = tu;
        TL = max(TL, tu);
    }
    // ITEM 3.2 (the I1 port): THE LIGHT READS THE LOCAL COLUMN at every share: where the field placed a body (every share, the closed layer too) its column is the
    // height law's: above the sample sn (eta H - z), the whole column sn eta H (the base darkens under tall heads), the depth to the surface sn q. The deck switch by
    // the cover share (sbF: above a share of 0.8 every body counted as the layer's deck, the plates of konzepte/3.md D1 (b)) and the type's deck column are gone.
    float sb = lin.bodyQ >= 0.0 ? 1.0 : 0.0;
    float farE = lin.farW;
    float zBody = max(alt - topAlt.y, 0.0);
    [branch] if (sb > 0.5)
    {
        tuL = sn * max(lin.semiH - zBody, 0.0);
        TL = sn * lin.semiH;
    }
    float taBody = sn * sqrt(lin.semiR * lin.semiH);
    float taL = _LightM[li].w > 0.0 ? 0.5 * sn * _LightM[li].w : 1e4;
    float gam = _LightP.y, gs = _LightP.x;
    LawCloud c;
    c.farW = farE;
    c.trLayer = lin.trLayer;
    c.ta = max(lerp(lerp(taL, taBody, sb), taBody, farE), 1e-3);
    c.tn = lerp(tuL, min(tuL, sn * max(lin.bodyQ, 0.0)), sb);
    c.T = lerp(TL, max(TL, 2.0 * taBody), farE);
    float gz = lin.bodyHv / lin.semiH, gx = lin.bodyXv / lin.semiR;
    c.nu = lerp(1.0, gz * rsqrt(max(gx * gx + gz * gz, 1e-12)), sb * (1.0 - farE));
    c.w = 1.0 / (1.0 + (4.0 / 3.0) / ((1.0 - gs) * _PhaseD.z * c.ta));
    c.leak = LawLeak(_PhaseD.z * c.ta) * (1.0 - lin.fc);
    // THE LIGHTS: one call site of the law, the sun and the moons. A light's depth inside the sample's own cloud: in a deck the column above over the light's
    // sine, in a single cloud (and the far mean) what its march crossed of the own layer near the sample.
    ttau[0] = float2(tauSun, ownNear);
    float3 direct = 0;
    float sunOwn = 0.0;
    [loop] for (int q = 0; q < 3; q++)
    {
        float3 lightCol = sunCol;
        if (q > 0) lightCol = _MoonCol[q - 1].rgb;
        if (Luma(lightCol) <= 0) continue;
        // (3.2: a body's own depth toward the light is what the light's march crossed of the own layer; the column-over-sine stand-in stays only where no body was read)
        float own = lerp(min(ttau[q].x, tuL / clamp(dot(up, tdir[q]), 1e-3, 1.0)), min(ttau[q].x, ttau[q].y), max(sb, farE));
        if (q == 0) sunOwn = own;
        float4 lobes = gSunLobes;
        float2 far = gSunFar;
        [branch] if (q > 0)
        {
            float muq = dot(d, tdir[q]);
            lobes = LawLobes(muq);
            far = LawFar(muq);
        }
        direct += lightCol * LawLight(c, tdir[q], d, up, ttau[q].x, own, lin.tr, lobes, far);
    }
    #undef LIGHT_SLOTS
    if (need[1]) taps += moonSteps;
    if (need[2]) taps += moonSteps;
    // THE SKY'S AND THE GROUND'S LIGHT (D3.10 A4): the conservative streams under a uniform sky at the vertical column through the sample, tuV up to the cloud's
    // surface (a body: under its dome; the other layers above as the sun's march found them, times its sine), tb down to the base.
    float du = dot(d, up);
    float tuV = lerp(tuL, min(tuL, sn * max(lin.semiH * sqrt(saturate(1.0 - lin.bodyXv * lin.bodyXv)) - hBelow, 0.0)), sb);
    float tb = lin.column > 0.0 ? max(TL - tuL, 0.0) : sn * hBelow;
    [branch] if (farE > 0.0)
    {
        // The far mean: the sample stands for a whole cloud; its place in it is what the ray has crossed of the layer, from above or from below.
        float colF = sn * lin.semiH, crossed = lin.trLayer * abs(du);
        float tuF = du < 0.0 ? min(crossed, colF) : max(colF - crossed, 0.0);
        tuV = lerp(tuV, tuF, farE);
        tb = lerp(tb, colF - tuF, farE);
    }
    tuV += clamp(dot(up, sunDir), 0.0, 1.0) * max(tauSun - sunOwn, 0.0);
    float gk = gam * _PhaseD.z;   // the diffuse decay per unit of the march's depth (CloudLightMath.LightMedium.DiffuseDecay)
    float inv = 1.0 / (1.0 + gk * (tuV + tb));
    float aniso = 0.75 * gs * du * inv;
    float skyShare = max((0.5 + gk * tb) * inv + aniso, 0.0), groundShare = max((0.5 + gk * tuV) * inv - aniso, 0.0);
    // WOLKEN-KONZEPT F7 (2026-11-29): the sky's and the ground's light as they are (no desaturation of the sky's hue, no per-layer factor), and no
    // floor: a cloud has no light of its own (R6); a night is lit by the moons through the same law.
    float3 ambient = (_AmbientTop.rgb * skyShare + _AmbientBottom.rgb * groundShare) * day;
    dirPart = direct * _PhaseP.w;
    ambPart = ambient * _PhaseP.w;
    return dirPart + ambPart + BoltLight(pc) * _PhaseP.w;
}
#endif
