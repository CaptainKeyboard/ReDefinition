// FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudFieldDome.cginc
// as of 2026-12-06 (the FS7 product state at the FS7 freeze, before FS8 changes the product); changed: the include guard and this header.
// Included by CloudDensityFieldFs7.cginc. CPU twin: Runner/FS7/Fs7DensityFieldSlice.cs, Fs7FootprintField.cs, Fs7BillowVolume.cs,
// Fs7DomeCeiling.cs. The frozen compute does not define FS_DOME_FS6; the excess-dome branch stays in the text unused. FS8 changes the
// product code; the product shader is the unity file.
//
// THE DOME N (S0-PLAN "Form" and "Far read"; LOOK-1121-STUDY 2-4, the 11-19 body in the one field). Included by
// CloudDensityField.cginc before FieldSample. CPU twin: src/Atmospheres/DensityField/DensityFieldSlice.cs (SampleDome, DomeShare, Dome,
// SurfaceDistance, BillowDisp, RimM, TopShare, FarWeight), FootprintField.cs (Read, NormalQuantile, Phi), BillowVolume.cs (the volume).
// Same arithmetic in float. "Billow" here means the cumuliform protuberances (the cauliflower lobes of the upper part), not the
// fluctus (Kelvin-Helmholtz) billows of the WMO atlas; "wisp" the ragged (fractus-like) underside.
//
// Per genus with cover f > 0 at the advected, warped position q, height z, horizontal footprint w = max(w_F, delta / 4), the step's
// vertical extent stepV = delta |v_z|, h_z = |v_xy|, the vertical filter w_v = min(w_F, _FqVertical.x):
//   bands bh = max(BandM, w), bv = max(BandM, 0.5 stepV); the layer test before any fetch;
//   FOOTPRINT: _FsFoot (g box mean, slope G of the level's normalised field, cluster c, lump a) at p_f = R(RotF) q FootScale + offset,
//     lod log2(1 + w FootScale / texel) (Schneider 2023's distance mip), through the stochastic tiling (3 vertices, variance-preserving
//     blend), returned as g / sqrt(V(lod)); g_f = Phi^-1(f) (Giles 2011 erfinv);
//   DOME: base = BaseM + BaseLumpM clamp(a); topF = clamp((TopMid + TopCoverGain (f - 1/2)) (1 + TopGain clamp(-c / 2, -1, 1)), TopLo, 1)
//     (map cover and cluster only); semiH = topF TopFill (TopM - base); rC = clamp(RimChordShare SetChordM f exp(g_f^2 / 2), BandM, RimMaxM)
//     (half the set's mean chord); e = g_f - g; dm = clamp(e / (G FootScale), -2 rC, rC) (metric, plateau at rC); xv = 1 - dm / rC;
//     hv = max(z - base, 0) / semiH; F = sqrt(xv^2 + hv^2); q = (1 - F) F / |(xv / rC [0 on the plateau], hv / semiH)|; (nh, nv) the normal;
//   NEAR: billows d = BillowAmp semiH (w0 (b0 - 1/2) + 0.37 w1 s F1 + 0.137 w2 s F2) from _FsBillow (R billow, G unused, BA curl) at 1 /
//     0.37 / 0.137 of the type's period (lod log2(1 + w / voxel), w_k fades a read out; the curl offsets the fine reads x CurlM (1 - z_rel);
//     s = -1 below WispHeight rising to +1: the inverted wispy base, Schneider 2017); CHEAP TEST: D at the largest |d| < -1/2 -> no billow
//     fetch; D = min((q + d) / (nh bh + nv max(bv, w h_z)), min(z - base, TopM - z) / bv); c_near = saturate(D + 1/2)^p;
//   FAR: sD = semiH + d, hv' = min((z - base)^+ / sD, 1); c_far = Phi((g_f - GMean0 FootScale (rC (1 - sqrt(1 - hv'^2)) - d) - g_w) /
//     sqrt(1 - V)) saturate(min(z - base, TopM - z) / bv + 1/2) saturate((base + sD - z) / max(bv, w h_z) + 1/2) (g_w = g sqrt(V) the box
//     mean; the excursion probability of the sub-footprint residual: its mean over g_w is the near dome's section share, Phi(g_f) = f at
//     the base);  c = lerp(c_near, c_far, saturate(log2(w FootScale / texel) + 1)) (far from one footprint texel on).
// Part: c_vol = c, k_in = kappa x the vertical fraction of [base - bv / 2, TopM + bv / 2] over w_v, r = 0, L_par the type's chord.
// FS_DOME_FS6 (the knob fs6form's kernel MarchFs6Form, a test asset): the earlier excess dome instead.

#ifndef REDEFINITION_CLOUD_FIELD_DOME_FS7_INCLUDED
#define REDEFINITION_CLOUD_FIELD_DOME_FS7_INCLUDED

Texture2D<float4> _FsFoot;           // R g ([-GRange, GRange]), G slope / GradMax, B cluster, A lump (the CPU's UNorm16 values, uploaded as RGBAFloat)
Texture3D<float4> _FsBillow;         // R billow rank, G unused, BA curl (RGBA8 UNorm, box mips)
float4 _FsFootInfo;                  // x 1 / period (m), y texel (m), z tiling grid (m), w GRange
float4 _FsFootLevelRot;                 // x GradMax (per m), y top lod, z cos RotF, w sin RotF
float4 _FsFootBand;                 // x mean slope of level 0 GMean0 (per m), y vertical band per step extent (VStepFactor), z horizontal
                                     // band per footprint (BandFootFactor), w footprint lod factor (FootLodK)
float4 _FsFootVar[6];                // [0..2] sampled variance of the R read per level (12 levels in xyzw), [3..5] covariance of consecutive levels
float4 _FsBillowInfo;                // x the excess dome's period (m; knob fs6form), y levels, z size (voxels), w the dome N's vertical
                                     // overlap length (m; 0 = global)
float4 _FsDome[FS_TYPES * 5];        // per genus: [0] FootScale, offset x, offset y, Aspect (fs6form); [1] TopLo, TopE0 (fs6form), TopGain, TopFill;
                                     // [2] BaseLumpM, BillowAmp, BandM, EdgePower; [3] CurlM, WispHeight, BillowPeriodM, SetChordM;
                                     // [4] TopMid, TopCoverGain, RimMaxM, 0
float4 _FsThresholdCover[FS_TYPES * 28]; // per genus 7 footprint levels x 16 threshold-cover nodes at f = i / 15, w = 0.5 m 4^k
                                          // (twin FieldType.ThresholdCover)

#define FS_DOME_ROWS 5
#define FS_FOOT_GRID_SEED 0x46504744u
#define FS_LUMP_CLAMP 2.5
#define FS_RIM_CHORD_SHARE 0.5       // twin DensityFieldSlice.RimChordShare
#define FS_DOME_MIN_M 1.0            // twin DensityFieldSlice.DomeMinM
#define FS_VARIANCE_MIN 1e-6         // twin FootprintField.VarianceMin
#define FS_RESIDUAL_MIN 1e-6         // twin DensityFieldSlice.ResidualMin

// stages of the last FieldDomeShare of the first type in its layer band (Probe export / StageDump)
static float4 g_fsDomeFoot;            // the footprint read (g normalised, G, c, a)
static float4 g_fsDomeStage;           // D, excess e, sh, d

// ---------------------------------------------------------------- the normal quantile (twin FootprintField.ErfInv / NormalQuantile)

float FsErfInv(float x)
{
    float w = -log((1.0 - x) * (1.0 + x));
    float p;
    if (w < 5.0)
    {
        w = w - 2.5;
        p = 2.81022636e-08;
        p = 3.43273939e-07 + p * w;
        p = -3.5233877e-06 + p * w;
        p = -4.39150654e-06 + p * w;
        p = 0.00021858087 + p * w;
        p = -0.00125372503 + p * w;
        p = -0.00417768164 + p * w;
        p = 0.246640727 + p * w;
        p = 1.50140941 + p * w;
    }
    else
    {
        w = sqrt(w) - 3.0;
        p = -0.000200214257;
        p = 0.000100950558 + p * w;
        p = 0.00134934322 + p * w;
        p = -0.00367342844 + p * w;
        p = 0.00573950773 + p * w;
        p = -0.0076224613 + p * w;
        p = 0.00943887047 + p * w;
        p = 1.00167406 + p * w;
        p = 2.83297682 + p * w;
    }
    return p * x;
}

float FsNormalQuantile(float f)
{
    float c = clamp(f, 1e-4, 1.0 - 1e-4);
    return 1.41421356 * FsErfInv(2.0 * c - 1.0);
}

// Phi(x) = (1 + erf(x / sqrt 2)) / 2, erf from Abramowitz and Stegun 1964, formula 7.1.26 (|error| <= 1.5e-7; twin FootprintField.Phi).
float FsPhi(float x)
{
    float a = abs(x) * 0.70710678;
    float t = 1.0 / (1.0 + 0.3275911 * a);
    float y = 1.0 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * exp(-a * a);
    return x >= 0.0 ? 0.5 + 0.5 * y : 0.5 - 0.5 * y;
}

// ---------------------------------------------------------------- the footprint read (twin FootprintField.Read)

float FsFootNode(int i)
{
    float4 v = _FsFootVar[i >> 2];
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

// The variance of the R read at a fractional lod (twin FootprintField.VarianceAt).
float FsFootVariance(float lod)
{
    float top = _FsFootLevelRot.y;
    if (!(lod > 0.0)) return FsFootNode(0);
    if (lod >= top) return FsFootNode((int)top);
    int i = (int)floor(lod);
    float f = lod - i, g = 1.0 - f;
    return g * g * FsFootNode(i) + f * f * FsFootNode(i + 1) + 2.0 * f * g * FsFootNode(12 + i);
}

// The variance of the read, kept positive (FS_VARIANCE_MIN; the 1 x 1 top level holds the field's mean).
float FsFootVarianceSafe(float lod)
{
    return max(FsFootVariance(lod), FS_VARIANCE_MIN);
}

float FsFootVertexHash(int i, int j, uint k)
{
    uint h = FsLowBias32(((uint)i * 0x85ebca6bu) ^ FsLowBias32(((uint)j * 0xc2b2ae35u) ^ k ^ FS_FOOT_GRID_SEED));
    return (float)(h >> 8) * (1.0 / 16777216.0);
}

// The blended footprint channels at the field-frame position x (m) and lod: (g / sqrt(V(lod)), G per m, cluster, lump).
float4 FieldFootRead(float2 x, float lod)
{
    const float F2 = 0.36602540378, G2 = 0.21132486540;
    float2 u = x / _FsFootInfo.z;
    float s = (u.x + u.y) * F2;
    float2 ij = floor(u + s);
    float t = (ij.x + ij.y) * G2;
    float2 d0 = u - (ij - t);
    float2 o1 = d0.x > d0.y ? float2(1.0, 0.0) : float2(0.0, 1.0);
    float2 d1 = d0 - o1 + G2;
    float2 d2 = d0 - 1.0 + 2.0 * G2;
    float3 w = float3(FsFalloff(d0), FsFalloff(d1), FsFalloff(d2));
    w *= rsqrt(max(dot(w, w), 1e-30));
    float g = 0.0, g2 = 0.0, c = 0.0, a = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float wk = k == 0 ? w.x : (k == 1 ? w.y : w.z);
        if (wk > 0.0)
        {
            int2 iv = (int2)(ij + (k == 0 ? float2(0.0, 0.0) : (k == 1 ? o1 : float2(1.0, 1.0))));
            float2 off = float2(FsFootVertexHash(iv.x, iv.y, 0u), FsFootVertexHash(iv.x, iv.y, 1u));
            float4 r = _FsFoot.SampleLevel(fs_trilinear_repeat_sampler, x * _FsFootInfo.x + off, lod);
            float gk = r.y * _FsFootLevelRot.x;
            g += wk * (r.x - 0.5) * (2.0 * _FsFootInfo.w);
            g2 += wk * wk * gk * gk;
            c += wk * (r.z - 0.5) * (2.0 * _FsFootInfo.w);
            a += wk * (r.w - 0.5) * (2.0 * _FsFootInfo.w);
        }
    }
    return float4(g * rsqrt(FsFootVarianceSafe(lod)), sqrt(g2), c, a);
}

float FsThresholdNode(int type, int i)
{
    float4 v = _FsThresholdCover[type * 28 + (i >> 2)];
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

float FsThresholdRow(int type, int level, float f)
{
    float x = saturate(f) * 15.0;
    int i = min((int)x, 14);
    float a = FsThresholdNode(type, level * 16 + i);
    return a + (x - i) * (FsThresholdNode(type, level * 16 + i + 1) - a);
}

// The threshold cover of type at the map cover f and footprint w: linear in f between the nodes, linear in log4(w / 0.5 m) between the
// levels, held outside (twin FieldType.ThresholdCoverOf(cover, w)).
float FieldThresholdCover(int type, float f, float w)
{
    float l = clamp(0.5 * log2(max(w, 1e-6) / 0.5), 0.0, 6.0);
    int k = min((int)l, 5);
    float a = FsThresholdRow(type, k, f);
    return a + (l - k) * (FsThresholdRow(type, k + 1, f) - a);
}

// The smallest threshold cover over the levels at f (a lower bound for any footprint; twin FieldType.ThresholdCoverOf(cover)).
float FieldThresholdCoverMin(int type, float f)
{
    float m = FsThresholdRow(type, 0, f);
    [unroll]
    for (int k = 1; k < 7; k++) m = min(m, FsThresholdRow(type, k, f));
    return m;
}

float FieldFootLod(int type, float w)
{
    return log2(1.0 + _FsFootBand.w * max(w, 0.0) * _FsDome[type * FS_DOME_ROWS].x / _FsFootInfo.y);
}

// ---------------------------------------------------------------- the billows (twin DensityFieldSlice.BillowDisp)

static const float FS_BILLOW_SCALE[3] = { 1.0, 0.37, 0.137 };
static const float FS_BILLOW_ROT[3] = { 17.9, 73.1, 131.7 };
static const float FS_BILLOW_OFF[3] = { 0.0, 0.31, 0.71 };

// The read k's lod at footprint w for the volume period periodM (the type's).
float FieldBillowLod(int k, float w, float periodM)
{
    float voxel = periodM * FS_BILLOW_SCALE[k] / _FsBillowInfo.z;
    return log2(1.0 + max(w, 0.0) / voxel);
}

float FieldBillowWeight(float lod)
{
    return saturate(_FsBillowInfo.y - 2.0 - lod);
}

// The largest |billow displacement| per metre of amplitude at footprint w (twin DensityFieldSlice.BillowBound).
float FieldBillowBound(int type, float w)
{
    float p = _FsDome[type * FS_DOME_ROWS + 3].z;
    return 0.5 * FieldBillowWeight(FieldBillowLod(0, w, p)) + 0.5 * FS_BILLOW_SCALE[1] * FieldBillowWeight(FieldBillowLod(1, w, p))
           + 0.5 * FS_BILLOW_SCALE[2] * FieldBillowWeight(FieldBillowLod(2, w, p));
}

// amp: metres per unit of the centred rank (twin DensityFieldSlice.BillowDisp).
float FieldBillowDisp(int type, float2 q, float z, float baseM, float amp, float w)
{
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3];
    float4 lay = _FsLayer[type];
    float zr = saturate((z - baseM) / (lay.y - lay.x));
    float sum = 0.0;
    float2 curl = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float lod = FieldBillowLod(k, w, d3.z), wk = FieldBillowWeight(lod);
        [branch]
        if (wk > 0.0)
        {
            float ang = radians(FS_BILLOW_ROT[k]);
            float2 r = FieldRot(q, cos(ang), sin(ang));
            float per = d3.z * FS_BILLOW_SCALE[k];
            if (k > 0) r += curl * (d3.x * (1.0 - zr));
            float4 s = _FsBillow.SampleLevel(fs_trilinear_repeat_sampler, float3(r / per + FS_BILLOW_OFF[k], z / per + FS_BILLOW_OFF[k]), lod);
            if (k == 0)
            {
                sum += wk * (s.x - 0.5);
                curl = float2(2.0 * s.z - 1.0, 2.0 * s.w - 1.0);
            }
            else
            {
                float wisp = 2.0 * saturate(zr / max(d3.y, 1e-4)) - 1.0;
                sum += wk * FS_BILLOW_SCALE[k] * wisp * (s.x - 0.5);
            }
        }
    }
    return amp * sum;
}

// ---------------------------------------------------------------- the share of one genus (twin DensityFieldSlice.DomeShare)

// D: the dome's q moved by the billows over the footprint box projected on the normal (nh bh + nv bvDome); the base plane and the layer
// top over bv (twin DensityFieldSlice.SurfaceDistance).
float FieldSurfaceDistance(float q, float nh, float nv, float z, float baseM, float layerTop, float disp, float bh, float bvDome, float bv)
{
    float dome = (q + disp) / max(nh * bh + nv * bvDome, 1e-6);
    return min(dome, min(z - baseM, layerTop - z) / bv);
}

static float g_fsDomeBase;             // the region's base of the last FieldDomeShare (k_in's vertical fraction)

// ---------------------------------------------------------------- the dome ceiling (twin DomeCeiling, DensityFieldSlice.CeilingM)

#define FS_CEIL_NONE 1e4
#define FS_BILLOW_BOUND_UNIT 0.7535  // twin DensityFieldSlice.BillowBoundUnit

// hv*(rho, beta) at rho = i / 16 (i = 1..16, rows) and beta = j / 16 (j = 0..16): the highest height in units of semiH where the dome's
// distance can reach above -beta semiH at rim rC = rho semiH (twin DomeCeiling.Table; derivation there)
static const float FS_CEIL_TABLE[16 * 17] =
{
    1.0011, 1.3126, 1.7851, 2.2765, 2.7730, 3.2714, 3.7525, 4.1778, 4.5613, 4.9134, 5.2407, 5.5479, 5.8382, 6.1143, 6.3780, 6.6309, 6.8743,
    1.0012, 1.1113, 1.3127, 1.5413, 1.7800, 2.0235, 2.2696, 2.5172, 2.7659, 3.0153, 3.2652, 3.5149, 3.7527, 3.9758, 4.1869, 4.3877, 4.5796,
    1.0012, 1.0699, 1.1841, 1.3245, 1.4762, 1.6339, 1.7950, 1.9583, 2.1230, 2.2886, 2.4551, 2.6220, 2.7894, 2.9571, 3.1251, 3.2933, 3.4616,
    1.0013, 1.0638, 1.1384, 1.2350, 1.3431, 1.4577, 1.5762, 1.6972, 1.8200, 1.9439, 2.0688, 2.1943, 2.3204, 2.4469, 2.5738, 2.7009, 2.8282,
    1.0013, 1.0638, 1.1264, 1.1978, 1.2801, 1.3690, 1.4619, 1.5576, 1.6553, 1.7544, 1.8546, 1.9555, 2.0571, 2.1592, 2.2617, 2.3645, 2.4676,
    1.0014, 1.0639, 1.1264, 1.1889, 1.2545, 1.3265, 1.4027, 1.4819, 1.5631, 1.6459, 1.7298, 1.8146, 1.9002, 1.9863, 2.0729, 2.1598, 2.2472,
    1.0015, 1.0640, 1.1264, 1.1889, 1.2514, 1.3139, 1.3785, 1.4461, 1.5159, 1.5873, 1.6600, 1.7337, 1.8082, 1.8833, 1.9589, 2.0349, 2.1114,
    1.0015, 1.0640, 1.1265, 1.1890, 1.2515, 1.3140, 1.3765, 1.4390, 1.5015, 1.5648, 1.6294, 1.6952, 1.7617, 1.8290, 1.8969, 1.9652, 2.0339,
    1.0016, 1.0641, 1.1266, 1.1891, 1.2516, 1.3140, 1.3765, 1.4390, 1.5015, 1.5640, 1.6265, 1.6890, 1.7515, 1.8140, 1.8765, 1.9394, 2.0027,
    1.0016, 1.0641, 1.1266, 1.1891, 1.2516, 1.3141, 1.3766, 1.4391, 1.5016, 1.5641, 1.6266, 1.6891, 1.7516, 1.8141, 1.8765, 1.9390, 2.0015,
    1.0017, 1.0642, 1.1267, 1.1892, 1.2517, 1.3142, 1.3767, 1.4392, 1.5016, 1.5641, 1.6266, 1.6891, 1.7516, 1.8141, 1.8766, 1.9391, 2.0016,
    1.0018, 1.0642, 1.1267, 1.1892, 1.2517, 1.3142, 1.3767, 1.4392, 1.5017, 1.5642, 1.6267, 1.6892, 1.7517, 1.8142, 1.8767, 1.9392, 2.0016,
    1.0018, 1.0643, 1.1268, 1.1893, 1.2518, 1.3143, 1.3768, 1.4393, 1.5018, 1.5643, 1.6267, 1.6892, 1.7517, 1.8142, 1.8767, 1.9392, 2.0017,
    1.0019, 1.0644, 1.1269, 1.1894, 1.2519, 1.3143, 1.3768, 1.4393, 1.5018, 1.5643, 1.6268, 1.6893, 1.7518, 1.8143, 1.8768, 1.9393, 2.0018,
    1.0019, 1.0644, 1.1269, 1.1894, 1.2519, 1.3144, 1.3769, 1.4394, 1.5019, 1.5644, 1.6269, 1.6894, 1.7519, 1.8143, 1.8768, 1.9393, 2.0018,
    1.0010, 1.0635, 1.1260, 1.1885, 1.2510, 1.3135, 1.3760, 1.4385, 1.5010, 1.5635, 1.6260, 1.6885, 1.7510, 1.8135, 1.8760, 1.9385, 2.0010,
};

// >= hv*(rho, beta): the node at or below rho and at or above beta (twin DomeCeiling.B); FS_CEIL_NONE where no bound is tabulated.
float FieldCeilingB(float rho, float beta)
{
    if (!(beta <= 1.0) || !(rho > 0.0)) return FS_CEIL_NONE;
    if (rho >= 1.0) return 1.0 + max(beta, 0.0);
    int i = (int)floor(rho * 16.0);
    if (i < 1) return FS_CEIL_NONE;
    int j = (int)ceil(max(beta, 0.0) * 16.0);
    return FS_CEIL_TABLE[(i - 1) * 17 + j];
}

// The height (m) above which neither share of the type can be > 0 anywhere in a map cell with covers in [fMin, fMax], at footprints <= w,
// step extents stepV and rays with |v_xy| = hz (twin DensityFieldSlice.CeilingM); 1e30 = no bound (also for the knob fs6form's dome).
float FieldDomeCeiling(int type, float fMin, float fMax, float w, float stepV, float hz)
{
#if defined(FS_DOME_FS6)
    return 1e30;
#else
    float4 d1 = _FsDome[type * FS_DOME_ROWS + 1], d2 = _FsDome[type * FS_DOME_ROWS + 2];
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3], d4 = _FsDome[type * FS_DOME_ROWS + 4];
    float4 lay = _FsLayer[type];
    float baseLo = lay.x - FS_LUMP_CLAMP * d2.x, baseHi = lay.x + FS_LUMP_CLAMP * d2.x;
    float inLo = d4.x + d4.y * (fMin - 0.5), inHi = d4.x + d4.y * (fMax - 0.5);
    float4 top4 = float4(inLo, inLo, inHi, inHi) * float4(1.0 - d1.z, 1.0 + d1.z, 1.0 - d1.z, 1.0 + d1.z);
    float topHi = clamp(max(max(top4.x, top4.y), max(top4.z, top4.w)), d1.x, 1.0);
    float topLo = clamp(min(min(top4.x, top4.y), min(top4.z, top4.w)), d1.x, 1.0);
    float sHi = max(topHi * d1.w * (lay.y - baseLo), FS_DOME_MIN_M), sLo = max(topLo * d1.w * (lay.y - baseHi), FS_DOME_MIN_M);
    float fT = FieldThresholdCoverMin(type, fMin);
    float gf = FsNormalQuantile(fT);
    float rLo = clamp(FS_RIM_CHORD_SHARE * d3.w * clamp(fT, 1e-4, 1.0 - 1e-4) * exp(0.5 * gf * gf), d2.z, d4.z);
    float bh = max(d2.z, _FsFootBand.z * w), bv = max(d2.z, _FsFootBand.y * stepV);
    float bvDome = max(bv, _FsFootBand.z * w * hz);
    float b = FieldCeilingB(rLo / sHi, d2.y * FS_BILLOW_BOUND_UNIT + 0.5 * sqrt(bh * bh + bvDome * bvDome) / sLo);
    return b >= FS_CEIL_NONE ? 1e30 : baseHi + sHi * b;
#endif
}

#if defined(FS_DOME_FS6)
// THE EXCESS DOME (knob fs6form; twin DensityFieldSlice.ExcessDomeShare / ExcessDome): topF from the local excess, rC = Aspect semiH, u at
// the mean slope, billows x min(rC, semiH), the band nh bh + nv bv.
float FieldDomeShare(int type, float cover, float2 q, float z, float w, float stepV, float hz, bool stage)
{
    float4 d0 = _FsDome[type * FS_DOME_ROWS], d1 = _FsDome[type * FS_DOME_ROWS + 1], d2 = _FsDome[type * FS_DOME_ROWS + 2];
    float4 lay = _FsLayer[type];
    float bh = max(d2.z, _FsFootBand.z * w), bv = max(d2.z, _FsFootBand.y * stepV);
    if (z < lay.x - FS_LUMP_CLAMP * d2.x - 0.5 * bv || z > lay.y + 0.5 * bv) return 0.0;
    float2 pf = FieldRot(q, _FsFootLevelRot.z, _FsFootLevelRot.w) * d0.x + d0.yz;
    float lodF = FieldFootLod(type, w);
    float4 fp = FieldFootRead(pf, lodF);
    float H = lay.y - lay.x;
    float baseM = lay.x + d2.x * clamp(fp.w, -FS_LUMP_CLAMP, FS_LUMP_CLAMP);
    g_fsDomeBase = baseM;
    float e = FsNormalQuantile(cover) - fp.x;
    float gm = _FsFootBand.x * d0.x;
    float lift = 1.0 + d1.z * clamp(-0.5 * fp.z, -1.0, 1.0);
    float topF = clamp((d1.x + (1.0 - d1.x) * (1.0 - exp(-max(e, 0.0) / d1.y))) * lift, d1.x, 1.0);
    float semiH = topF * d1.w * H, rC = d0.w * semiH;
    float axis = min(rC, semiH);
    float u = e / (gm * rC);
    float xv = 1.0 - min(u, 1.0), hv = max(z - baseM, 0.0) / semiH;
    float fr = sqrt(xv * xv + hv * hv);
    float gx = u < 1.0 ? xv * max(fp.y * d0.x, 1e-9) / (gm * rC) : 0.0, gz = hv / semiH;
    float gn = sqrt(gx * gx + gz * gz);
    float qd = axis, nh = 0.0, nv = 1.0;
    if (gn > 1e-12)
    {
        qd = (1.0 - fr) * fr / gn;
        nh = gx / gn;
        nv = gz / gn;
    }
    float amp = d2.y * axis;
    float dMax = FieldSurfaceDistance(qd, nh, nv, z, baseM, lay.y, amp * FieldBillowBound(type, w), bh, bv, bv);
    float disp = 0.0, d = dMax;
    [branch]
    if (!(dMax < -0.5))
    {
        disp = FieldBillowDisp(type, q, z, baseM, amp, w);
        d = FieldSurfaceDistance(qd, nh, nv, z, baseM, lay.y, disp, bh, bv, bv);
    }
    if (stage)
    {
        g_fsDomeFoot = fp;
        g_fsDomeStage = float4(d, e, qd, disp);
    }
    float share = saturate(d + 0.5);
    float pw = d2.w + (1.0 - d2.w) * saturate(log2(max(w, 1e-6) / d2.z));
    return share > 0.0 ? pow(share, pw) : 0.0;
}
#else
// stepV: the vertical extent of the step the sample stands for (delta |v_z|); hz: |v_xy| of the unit ray (twin DensityFieldSlice.DomeShare).
float FieldDomeShare(int type, float cover, float2 q, float z, float w, float stepV, float hz, bool stage)
{
    float4 d0 = _FsDome[type * FS_DOME_ROWS], d1 = _FsDome[type * FS_DOME_ROWS + 1], d2 = _FsDome[type * FS_DOME_ROWS + 2];
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3], d4 = _FsDome[type * FS_DOME_ROWS + 4];
    float4 lay = _FsLayer[type];
    float bh = max(d2.z, _FsFootBand.z * w), bv = max(d2.z, _FsFootBand.y * stepV);
    if (z < lay.x - FS_LUMP_CLAMP * d2.x - 0.5 * bv || z > lay.y + 0.5 * bv) return 0.0;
    float2 pf = FieldRot(q, _FsFootLevelRot.z, _FsFootLevelRot.w) * d0.x + d0.yz;
    float lodF = FieldFootLod(type, w);
    float4 fp = FieldFootRead(pf, lodF);
    // the dome (twin DensityFieldSlice.Dome, TopShare, RimM)
    float baseM = lay.x + d2.x * clamp(fp.w, -FS_LUMP_CLAMP, FS_LUMP_CLAMP);
    g_fsDomeBase = baseM;
    // the excursion threshold at the calibrated threshold cover (projected cover = map cover); topF from the map cover itself
    float fT = FieldThresholdCover(type, cover, w);
    float gf = FsNormalQuantile(fT);
    float e = gf - fp.x;
    float lift = 1.0 + d1.z * clamp(-0.5 * fp.z, -1.0, 1.0);
    float topF = clamp((d4.x + d4.y * (cover - 0.5)) * lift, d1.x, 1.0);
    float semiH = max(topF * d1.w * (lay.y - baseM), FS_DOME_MIN_M);
    float cc = clamp(fT, 1e-4, 1.0 - 1e-4);
    float rC = clamp(FS_RIM_CHORD_SHARE * d3.w * cc * exp(0.5 * gf * gf), d2.z, d4.z);
    float dm = clamp(e / max(fp.y * d0.x, 1e-9), -2.0 * rC, rC);
    float xv = 1.0 - dm / rC, hv = max(z - baseM, 0.0) / semiH;
    float fr = sqrt(xv * xv + hv * hv);
    float gx = dm < rC ? xv / rC : 0.0, gz = hv / semiH;
    float gn = sqrt(gx * gx + gz * gz);
    float qd = semiH, nh = 0.0, nv = 1.0;
    if (gn > 1e-12)
    {
        qd = (1.0 - fr) * fr / gn;
        nh = gx / gn;
        nv = gz / gn;
    }
    // near / far blend over one footprint texel on the body (twin DensityFieldSlice.FarWeight)
    float beta = saturate(log2(max(w, 1e-6) / (_FsFootInfo.y / d0.x)) + 1.0);
    float cNear = 0.0, cFar = 0.0, disp = 0.0, d = 0.0;
    float amp = d2.y * semiH, bound = amp * FieldBillowBound(type, w);
    float bvDome = max(bv, _FsFootBand.z * w * hz);
    bool nearCheap = false;
    if (beta < 1.0)
    {
        d = FieldSurfaceDistance(qd, nh, nv, z, baseM, lay.y, bound, bh, bvDome, bv);
        // CHEAP TEST: no billow fetch for the near rule where even the largest displacement cannot reach the band
        nearCheap = d < -0.5;
    }
    [branch]
    if ((beta > 0.0 && bound > 0.0) || (beta < 1.0 && !nearCheap))
        disp = FieldBillowDisp(type, q, z, baseM, amp, w);
    [branch]
    if (beta < 1.0)
    {
        if (!nearCheap) d = FieldSurfaceDistance(qd, nh, nv, z, baseM, lay.y, disp, bh, bvDome, bv);
        float share = saturate(d + 0.5);
        float pw = d2.w + (1.0 - d2.w) * saturate(log2(max(w, 1e-6) / d2.z));
        cNear = share > 0.0 ? pow(share, pw) : 0.0;
    }
    [branch]
    if (beta > 0.0)
    {
        // the far share (twin DensityFieldSlice.FarShare): the dome top moved by disp, the inset at the mean slope moved outward by disp
        float v = FsFootVarianceSafe(lodF);
        float sD = max(semiH + disp, FS_DOME_MIN_M);
        float hvD = min(max(z - baseM, 0.0) / sD, 1.0);
        float inset = _FsFootBand.x * d0.x * (rC * (1.0 - sqrt(1.0 - hvD * hvD)) - disp);
        float sr = sqrt(max(1.0 - v, FS_RESIDUAL_MIN));
        float band = saturate(min(z - baseM, lay.y - z) / bv + 0.5) * saturate((baseM + sD - z) / bvDome + 0.5);
        cFar = band > 0.0 ? FsPhi((gf - inset - fp.x * sqrt(v)) / sr) * band : 0.0;
        if (!(beta < 1.0)) d = cFar - 0.5;
    }
    if (stage)
    {
        g_fsDomeFoot = fp;
        g_fsDomeStage = float4(d, e, qd, disp);
    }
    return cNear + beta * (cFar - cNear);
}
#endif

// ---------------------------------------------------------------- the sample (twin DensityFieldSlice.SampleDome)

float4 FieldSampleDome(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
    clearM = 0.0;
    float4 m = FieldMap(p.xy);
    float keep = _FsMeasure.y > 0.5 ? 0.0 : 1.0;
    m.xy *= keep;
    float w = max(max(wF, 0.25 * delta), 1e-6);
    float wv = min(wF, _FqVertical.x);
    FqResult qr;
    qr.count = 0;
    qr.p0 = (FqPart)0;
    qr.p1 = (FqPart)0;
    bool anyBound = false, staged = false;
    float2 bound = float2(m.x, m.y), boundLo = bound;
    float edge = 0.0;
    // the dome N's vertical overlap length (nested sections; twin DensityFieldSlice.OverlapLengthM); 0 = the march's global L_v
    g_fsLv = _FsBillowInfo.w > 0.0 ? _FsBillowInfo.w : _MarchOverlap.x;
    if (clearWanted)
    {
        float2 g = (p.xy - _FsMapRect.xy) / _FsMapInfo.x - 0.5;
        float2 i0 = floor(g);
        float2 uv = (i0 + 1.0) / _FsMapInfo.yz;
        float4 cu = _FsMap.GatherRed(fs_point_clamp_sampler, uv);
        float4 sc = _FsMap.GatherGreen(fs_point_clamp_sampler, uv);
        bound = float2(max(max(cu.x, cu.y), max(cu.z, cu.w)), max(max(sc.x, sc.y), max(sc.z, sc.w))) * keep;
        boundLo = float2(min(min(cu.x, cu.y), min(cu.z, cu.w)), min(min(sc.x, sc.y), min(sc.z, sc.w))) * keep;
        float2 fr = g - i0;
        edge = _FsMapInfo.x * min(min(fr.x, 1.0 - fr.x), min(fr.y, 1.0 - fr.y));
    }
    // a real loop over the genera: one inlined copy of FieldDomeShare per call site instead of FS_TYPES (about two thirds of the compiled
    // slots and half the compile time; the _FsDome / _FsLayer reads become indexed)
    [loop]
    for (int type = 0; type < FS_TYPES; type++)
    {
        float cover = type == 0 ? m.x : m.y;
        float cb = type == 0 ? bound.x : bound.y;
        if (cb > 0.0)
        {
            anyBound = true;
            float4 lay = _FsLayer[type];
            float stepV = delta * abs(v.z);
            float bv = max(_FsDome[type * FS_DOME_ROWS + 2].z, _FsFootBand.y * stepV);
            float lo = lay.x - FS_LUMP_CLAMP * _FsDome[type * FS_DOME_ROWS + 2].x - 0.5 * bv, hi = lay.y + 0.5 * bv;
            [branch]
            if (cover > 0.0)
            {
                float2 adv = p.xy - _FsWind[type].xy;
                float4 wm = FieldMap(adv);
                float2 q = adv + (wm.zw * 2.0 - 1.0) * _FsMapInfo.w;
                bool stage = !staged;
                float c = FieldDomeShare(type, cover, q, p.z, w, stepV, length(v.xy), stage);
                if (stage && p.z >= lo && p.z <= hi)
                {
                    g_fsStage = float4(g_fsDomeStage.x, g_fsDomeStage.y, q);
                    staged = true;
                }
                if (c > 0.0)
                {
                    FqPart part = (FqPart)0;
                    part.kind = FQ_KIND_SHEET;
                    part.kappa = lay.z;
                    part.cObj = 1.0;
                    part.cTex = c;
                    // k_in = kappa x the D3-P05 vertical fraction of the region's slab (the vertical filter dilutes extinction, never cover)
                    part.kIn = lay.z * FieldQueryVerticalFraction(p.z, g_fsDomeBase - 0.5 * bv, lay.y + 0.5 * bv, wv, _FqVertical.y);
                    part.r = 0.0;
                    float4 shp = _FsShape[type];
                    float hh = length(v.xy);
                    float2 ab = float2(hh / shp.x, v.z / shp.y);
                    part.lPar = rsqrt(max(dot(ab, ab), 1e-12));
                    if (qr.count == 0) qr.p0 = part;
                    else qr.p1 = part;
                    qr.count += 1;
                }
            }
        }
    }
    float4 s = FieldQueryCombine(qr, 0.0, 0.0);
    if (clearWanted && !(s.x > 0.0))
    {
        // per type in the cell: the vertical distance to its slab [lo, top], top = min(TopM + bv / 2, the dome ceiling of the cell's covers
        // at the largest footprint a march sample inside the clear distance can have, w + dw/dt x the cap); outside the slab the ball is
        // clear of the genus (twin DensityFieldSlice.SampleDome)
        float clear = 1e30;
        float stepV = delta * abs(v.z);
        float wHi = w + MarchFootprint(1.0) * _FsClear.y;
        [loop]
        for (int ct = 0; ct < FS_TYPES; ct++)
        {
            float cb = ct == 0 ? bound.x : bound.y;
            if (cb > 0.0)
            {
                float4 lay = _FsLayer[ct];
                float bv = max(_FsDome[ct * FS_DOME_ROWS + 2].z, _FsFootBand.y * stepV);
                float lo = lay.x - FS_LUMP_CLAMP * _FsDome[ct * FS_DOME_ROWS + 2].x - 0.5 * bv;
                float hi = min(lay.y + 0.5 * bv, FieldDomeCeiling(ct, ct == 0 ? boundLo.x : boundLo.y, cb, wHi, stepV, length(v.xy)));
                clear = min(clear, max(p.z < lo ? lo - p.z : (p.z > hi ? p.z - hi : 0.0), 0.0));
            }
        }
        float r = 0.0;
        if (anyBound) r = min(clear, edge);
        else r = edge / max(length(v.xy), 1e-3);
        clearM = (r >= 0.0 && r < 1e29) ? min(r, _FsClear.y) : 0.0;
    }
    return s;
}

#endif // REDEFINITION_CLOUD_FIELD_DOME_FS7_INCLUDED
