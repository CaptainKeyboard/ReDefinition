// The shared march library (S0 package P02; P3-v4 2.2 L-b, Props B1-B3 as amended by DECISIONS D3-P02; DECISIONS D3; INTEGRATION C1,
// C22, C23).
//
// ONE integrator state per footprint (C1): two populations, the cloudy set of the current correlated segment (cover c, mean transmittance
// E = mean e^-tau over the set) and the rest; T_fold carries the folded segments, T_cont the continuous media (fog, rain, snow; C22).
// No optical-depth moments in the march; no sub-columns. F4's march, F5's light rays, F6's per-pixel sun march and F8 call the same
// CoverageMarchStep(). The cloud light weight is the step's drop of transmittance, so the white furnace holds by construction.
//
// Call order (C23): the caller computes J with P5's CloudLight (and J_fog / J_precip with CloudLightCont) BEFORE CoverageMarchStep();
// the step is pure. m (expected cloud optical depth since the last entry) and the entry index are the caller's loop variables, updated
// from the returned c_i and d: m += c_i d.
//
// CPU twin: src/Atmospheres/MarchLibrary/CoverageMarch.cs, identical arithmetic in the same order (the exact limits of D3-P02 are proved
// bit for bit on the twin, tests/ReDefinition.Tests/Atmospheres/MarchLibrary/CoverageMarchTests.cs). The GPU may fuse multiply-adds and
// its exp/log/pow differ from the CPU's in the last bits, so GPU and twin agree to float rounding, not bit for bit.

#ifndef REDEFINITION_COVERAGE_MARCH_INCLUDED
#define REDEFINITION_COVERAGE_MARCH_INCLUDED

// Fold the current segment into T_fold when the step's overlap parameter falls below this.
#define COVERAGE_MARCH_FOLD_ALPHA 0.05
// Lower bound of a length used as a divisor (m).
#define COVERAGE_MARCH_TINY_LENGTH 1e-6

struct CoverageMarchState
{
    float tFold;   // transmittance of the folded (decorrelated) segments
    float tCont;   // transmittance of the continuous media
    float c;       // cover of the cloudy set of the current segment
    float E;       // mean transmittance over the cloudy set (1 when c = 0)
    float3 L;      // accumulated radiance
};

// The I2 sample fields the step reads: realised volume cover, in-cloud extinction [1/m], relative variance r (E[d^2] = d^2 (1 + r)),
// cloud size along the ray L_par [m], single-scattering albedo omega0 of the cloud material.
struct CoverageSample
{
    float cVol;
    float k;
    float r;
    float lPar;
    float omega0;
};

// The continuous media of one step (C22): real, unscaled extinction (C9), P4's IC-3 weights w_ext / w_insc on k_precip, albedos and P5's
// CloudLightCont sources per unit sigma_s of each medium.
struct CoverageMedia
{
    float kFog;
    float kPrecip;
    float wExt;
    float wInsc;
    float omegaFog;
    float omegaPrecip;
    float3 jFog;
    float3 jPrecip;
};

struct CoverageStepResult
{
    float ci;   // projected cover of the step
    float d;    // in-cloud optical depth of the step
    float T;    // expected transmittance after the step
};

CoverageMarchState CoverageMarchStart()
{
    CoverageMarchState s;
    s.tFold = 1.0;
    s.tCont = 1.0;
    s.c = 0.0;
    s.E = 1.0;
    s.L = float3(0.0, 0.0, 0.0);
    return s;
}

CoverageMedia CoverageMediaNone()
{
    CoverageMedia m;
    m.kFog = 0.0;
    m.kPrecip = 0.0;
    m.wExt = 0.0;
    m.wInsc = 0.0;
    m.omegaFog = 0.0;
    m.omegaPrecip = 0.0;
    m.jFog = float3(0.0, 0.0, 0.0);
    m.jPrecip = float3(0.0, 0.0, 0.0);
    return m;
}

// log1p(x)/x as log(u)/(u - 1), u = 1 + x; 1 where u rounds to 1.
float CoverageMarchLog1pOverX(float u)
{
    return (u == 1.0) ? 1.0 : log(u) / (u - 1.0);
}

// g_d = (1 + r d)^(-1/r): mean e^-tau of the step's in-cloud optical depth; e^-d at r = 0.
float CoverageMarchStepFactor(float d, float r)
{
    float u = 1.0 + max(r, 0.0) * d;
    return exp(-d * CoverageMarchLog1pOverX(u));
}

// Prop B2 for ONE population only (SunPathQuery face starts, column-query consumers; never a mixed cloudy set): E[e^-tau] for a gamma
// tau with mean m and variance v; e^-m at v = 0.
float CoverageMarchGamma(float m, float v)
{
    float g = 1.0;
    if (m > 0.0) g = exp(-m * CoverageMarchLog1pOverX(1.0 + max(v, 0.0) / m));
    return g;
}

// c_i = 1 - (1 - c_vol)^(1 + Delta / L_par).
float CoverageMarchProjectedCover(float cVol, float delta, float lPar)
{
    float c = saturate(cVol);
    float ci = c;   // 0 and 1 as they are
    if (c > 0.0 && c < 1.0)
    {
        float e = 1.0 + delta / max(lPar, COVERAGE_MARCH_TINY_LENGTH);
        ci = 1.0 - pow(1.0 - c, e);
    }
    return ci;
}

// d = k Delta c_vol / c_i; where c_i is 0, the limit k Delta / (1 + Delta / L_par).
float CoverageMarchStepDepth(float cVol, float ci, float k, float delta, float lPar)
{
    float kd = k * delta;
    float d;
    if (ci > 0.0) d = kd * saturate(cVol) / ci;
    else d = kd / (1.0 + delta / max(lPar, COVERAGE_MARCH_TINY_LENGTH));
    return d;
}

// Exponential-random overlap (Hogan and Illingworth 2000): alpha = exp(-dz / L_v - dx_perp / L_h(phi)).
float CoverageMarchOverlapAlpha(float dz, float lv, float dxPerp, float lh)
{
    return exp(-abs(dz) / max(lv, COVERAGE_MARCH_TINY_LENGTH) - abs(dxPerp) / max(lh, COVERAGE_MARCH_TINY_LENGTH));
}

// T = T_fold T_cont (1 - C + C E).
float CoverageMarchExpectedTransmittance(CoverageMarchState s)
{
    return s.tFold * s.tCont * (1.0 - s.c + s.c * s.E);
}

// T_fold <- T_fold (1 - C + C E); C <- 0, E <- 1.
void CoverageMarchFold(inout CoverageMarchState s)
{
    s.tFold = s.tFold * (1.0 - s.c + s.c * s.E);
    s.c = 0.0;
    s.E = 1.0;
}

// One step of length delta (D3-P02 "UPDATE"). J: P5's CloudLight per unit sigma_s of cloud material; alpha: overlap with the previous
// step. Returns c_i, d (for m += c_i d) and T after the step.
CoverageStepResult CoverageMarchStep(inout CoverageMarchState s, CoverageSample x, float delta, float alpha, float3 J, CoverageMedia media)
{
    float ci = CoverageMarchProjectedCover(x.cVol, delta, x.lPar);
    float d = CoverageMarchStepDepth(x.cVol, ci, x.k, delta, x.lPar);
    float a = saturate(alpha);
    float tPre = s.tFold * s.tCont;

    // O = alpha min(C, c_i) + (1 - alpha) C c_i.
    float oMax = min(s.c, ci);
    float oRand = s.c * ci;
    float o = (oMax == oRand) ? oMax : a * oMax + (1.0 - a) * oRand;

    // dL_cloud = T_fold T_cont omega0 J (O E + c_i - O)(1 - g_d).
    float g = CoverageMarchStepFactor(d, x.r);
    if (ci > 0.0)
    {
        float w = tPre * (o * s.E + (ci - o));
        s.L = s.L + J * (w * x.omega0 * (1.0 - g));
    }

    // C' = C + c_i - O; E' = [(C - O) E + (O E + c_i - O) g_d] / C' per part; C' = 0: E' = 1.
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

    // Continuous media (C22), after the step's cloud: dL_cont seen through (1 - C' + C' E'); then T_cont.
    float kc = media.kFog + media.wExt * media.kPrecip;
    if (kc > 0.0)
    {
        float tc = exp(-kc * delta);
        float tSeen = tPre * (1.0 - s.c + s.c * s.E);
        float3 source = media.jFog * (media.kFog * media.omegaFog) + media.jPrecip * (media.wInsc * media.kPrecip * media.omegaPrecip);
        s.L = s.L + source * (tSeen * (1.0 - tc) / kc);
        s.tCont = s.tCont * tc;
    }

    if (a < COVERAGE_MARCH_FOLD_ALPHA) CoverageMarchFold(s);

    CoverageStepResult result;
    result.ci = ci;
    result.d = d;
    result.T = CoverageMarchExpectedTransmittance(s);
    return result;
}

#endif
