// F4's march, GEOMETRY PART (S0 P05). Constants, rays, spheres, altitude, footprint and the step bounds; no field and no loop. Includers:
//   CloudMarch.cginc        P05: + variant (i) / site query + CloudMarchLoop.cginc
//   CloudDensityField.cginc the density field (dome N) and the field light + CloudMarchLoop.cginc
//   the frozen FS1-FS6 field includes of the weather player (Assets/Runner/FS*Resources)
// Precision and CPU twins: see CloudMarch.cginc (MarchFrame, StepAllocator; tests CloudRender/MarchTests.cs).

#ifndef REDEFINITION_CLOUD_MARCH_CORE_INCLUDED
#define REDEFINITION_CLOUD_MARCH_CORE_INCLUDED

#include "CoverageMarch.cginc"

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
float4 _MarchMeasure;     // MEASUREMENT ONLY (R30): x = 1 skips the Cu site query (cost split); y = 1 the withdrawn h_cell = max(h, w);
                          // z = 1 the closed-form opacity bound (FS2 profile cell); 0 in product
float4 _MarchFloor2;      // FS2: x the step floor after a clear sample (m; 0 = none, P05), y samples integrating the cap's remainder (0/1 = one)
float4 _MarchStep2;       // FS4: x grazing (b) gain (0 = none), y its start footprint (m), z, w 0
float4 _MarchRequery;     // FS5 (6): x 1 = the closed-form opacity bound (a) and a re-query only on a LARGE overshoot, y the overshoot factor
                          // kappa (re-query when the step's opacity exceeds kappa alpha_max), z, w 0. 0 = P05 / FS1-FS4's rule (6-halving
                          // bisection, re-query on any overshoot): every other includer leaves it unset

Texture3D<float> _MarchStbn;   // spatio-temporal blue noise, point-loaded
float4 _MarchStbnSize;         // size x, y, slices, 0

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
    if (_MarchMeasure.z > 0.5 || _MarchRequery.x > 0.5)
    {
        // Closed form with c_i held at c_vol and d = k delta: opacity c (1 - g_d) = alpha_max solved for delta (FS2 profile cell; FS5 (6)
        // product rule under _MarchRequery.x = 1). The true opacity c_i (1 - g(k delta c / c_i)) is >= c (1 - g(k delta)) because c_i >= c
        // and 1 - g is concave with g(0) = 1, so this delta is >= the exact bound: the step may OVERSHOOT alpha_max; MarchSegment checks the
        // true opacity at the step and re-queries only when it exceeds kappa alpha_max (_MarchRequery.y).
        float c = saturate(x.cVol);
        if (c <= _MarchStep.x || x.k <= 0.0) return hi;
        float e = 1.0 - _MarchStep.x / c;   // g_d target
        float d = x.r > 1e-4 ? (pow(e, -x.r) - 1.0) / x.r : -log(e);
        return clamp(d / x.k, lo, hi);
    }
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
    // FS4 (3) GRAZING DISTANCE RULE (S0-PLAN FS4 (3); FS3-CHECK 5): rays at |cos zenith| < 0.25 (20-60 km through the layer from the
    // ground) lengthen (b) by up to 1 + _MarchStep2.x once the footprint exceeds _MarchStep2.y (log2 ramp over two octaves). 0 = P4-v4's
    // c_step w (default; every other includer leaves it 0).
    float graze = 1.0 + _MarchStep2.x * saturate(1.0 - abs(cosZenith) / 0.25) * saturate(0.5 * log2(max(w, 1e-6) / max(_MarchStep2.y, 1e-3)));
    bB = _MarchStep.y * w * graze;
    bC = hc / max(abs(cosZenith), 1e-3);
}

// The floor max(min step, w / 4), yielded to (a) while m < 1 (entry regime), and never above max(h_cell / |cos zenith|, min step)
// (DECISIONS D3-P05: an uncapped floor overrides the vertical bound and can step over a closed layer; twin StepAllocator.Floor(w, m,
// minStep, hCell, cosZenith)).
float MarchFloor(float t, float m, float cosZenith)
{
    float cap = max(_MarchStep.z / max(abs(cosZenith), 1e-3), _MarchStep.w);
    return m < 1.0 ? _MarchStep.w : min(max(_MarchStep.w, 0.25 * MarchFootprint(t)), cap);
}

#endif // REDEFINITION_CLOUD_MARCH_CORE_INCLUDED
