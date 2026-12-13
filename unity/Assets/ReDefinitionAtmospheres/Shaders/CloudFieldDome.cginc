// THE DOME N (S0-PLAN "Form", "Far read", FS8 (2); LOOK-1121-STUDY 2-4, the 11-19 body in the one field). Included by
// CloudDensityField.cginc before FieldSample. CPU twin: src/Atmospheres/DensityField/DensityFieldSlice.cs (SampleDome, DomeShare, Dome,
// RimShare, BillowDisp, FarShare, CeilingM, RimM, TopShare, FarWeight), FootprintField.cs (Read, NormalQuantile, Phi), BillowVolume.cs (the
// volume, ErosionGain, ErodeMeanAt), DomeCeiling.cs. Same arithmetic in float. "Billow" here means the cumuliform protuberances (the
// cauliflower lobes of the upper part), not the fluctus (Kelvin-Helmholtz) billows of the WMO atlas; "wisp" the ragged (fractus-like) underside.
//
// Per genus with cover f > 0 at the advected, warped position q, height z, horizontal footprint w = max(w_F, delta / 4), the step's
// vertical extent stepV = delta |v_z|, h_z = |v_xy|, the vertical filter w_v = min(w_F, _FqVertical.x):
//   bands bh = max(BandM, w), bv = max(BandM, 0.5 stepV), bvDome = max(bv, w h_z); the layer test before any fetch: z outside
//     [BaseM - 2.5 BaseLumpM - bvDome / 2, TopM + bvDome / 2] -> 0;
//   FOOTPRINT: _FsFoot (g box mean, slope G of the level's normalised field, cluster c, lump a) at p_f = R(RotF) q FootScale + offset,
//     lod log2(1 + w' FootScale / texel) (Schneider 2023's distance mip) at w' = (1 + beta) w (FS11 (a): the far share's read over two
//     footprints, the pixel grid's Nyquist prefilter; beta the near / far weight below), through the stochastic tiling (3 vertices,
//     variance-preserving blend), returned as g / sqrt(V(lod)); g_f = Phi^-1(f) (Giles 2011 erfinv);
//   DOME (FS14 size dome, see FieldDomeShare): base = BaseM + BaseLumpM clamp(-m); topF = clamp((TopMid + TopCoverGain (f - 1/2)) (1 +
//     TopGain clamp(m / 2, -1, 1)), TopLo, 1) (map cover and modulation only); semiH = min(topF TopFill(S) (TopM - base), SizeAspectK
//     lambda_min 2^(5 S)); rC = clamp(RimCapK semiU, BandM, RimMaxM) (the shoulder); e = g_f - g; dm = clamp(e / (G FootScale), -2 rC, rC)
//     (metric, plateau at rC); xv = 1 - dm / rC;
//     ROUNDED UNDERSIDE (FS8 (2)): semiL = LowerShare semiH, semiU = semiH - semiL, the HULL's lift M_U = BillowAmp ErosionUnit semiH, the
//     widest section at z_c = base + M_U + semiL, hv = (z - z_c) / semiU above, / semiL below (signed); F = sqrt(xv^2 + hv^2);
//     q = (1 - F) F / |(xv / rC [0 on the plateau], hv / semi)| + M_U (the hull: the bare dome inflated by M_U, lowest point base); (nh, nv)
//     the normal (nv < 0 below z_c); R = RimKnee semiU the rim ramp's depth along the normal; no base plane;
//   NEAR: EROSION ONLY (FS8 (2)) d = -BillowAmp semiH g_e sum_k s_k e_k <= 0 from _FsBillow (R billow, G unused, BA curl; FS13 (0) every read
//     stochastically tiled, FieldBillowTiled) at s_k = 1 / 0.37
//     / 0.137 / 0.0507 of the type's period (lod log2(1 + w / voxel), w_k fades a read out; the curl offsets the fine reads x CurlM
//     (1 - z_rel)); e_k = w_k (lerp(max(0, b - 1/2), max(0, 1/2 - b), a_k) + max(m0 - m(lod), 0)) + (1 - w_k) m0, a_k = 1 (k = 0) or
//     saturate(z_rel / WispHeight) (the inverted wispy base, Schneider 2017), m the read's mean erosion per lod (_FsBillowErode), so the mean
//     erosion is the same at every footprint; CHEAP TEST: q < -bn / 2 -> no billow fetch (d <= 0); bn = nh bh + |nv| bvDome;
//     TRANSLUCENT RIM: c_near = (G(q + d + bn / 2) - G(q + d - bn / 2)) / bn, G the integral of saturate(x / R);
//   FAR: d_H = M_U + d - R / 2 (the ramp's middle), sU = max(semiU + d_H, 0), sL = max(semiL + d_H, 0), hv' = min(|z - z_c| / s, 1);
//     section share S(z) = Phi((g_f - GMean0 FootScale (rC (1 - sqrt(1 - hv'^2)) - d_H) - g_w) / sqrt(1 - V + mRes)) (FS10 (2): mRes =
//     ModAmp^2 (V_m(0) - V_m(lod))+, the modulation's sub-footprint residual, FieldModResidual; g_w = g sqrt(V) the box
//     mean; the excursion probability of the sub-footprint residual: its mean over g_w is the near dome's section share at the ramp's
//     middle); c_far = the mean of S over the step's slab [z - h, z + h], h = max(stepV, bvDome) / 2: the overlap [lo, hi] with
//     [z_c - sL, z_c + sU] times S's two-point Gauss mean over it, over 2 h (FS8 (3));  c = lerp(c_near, c_far, saturate(log2(w FootScale / texel) + 1))
//     (far from one footprint texel on).
// FS9 CHANGE (twin DensityFieldSlice.LocalThreshold / RimMOf / Dome): the footprint field's g band is 400 m - 4 km reference, channel B is
//   the MODULATION m (4 - 40 km reference): g_f = ModScale Phi^-1(f_T) + ModAmp m (mean preserving), rC from the local cover Phi(g_f), the
//   cluster c = -m. FS10 (1): the FS9 relief law (semiH from the interior distance, the far relief inset) is withdrawn; the height law is
//   FS8's above (semiH = topF TopFill (TopM - base), the plateau at rC).
// Part: c_vol = c, k_in = kappa x the vertical fraction of [base - bv / 2, TopM + bv / 2] over w_v, r = 0, L_par the type's chord.
// The knob fs7form's FS7 dome is a test asset (CloudFieldDomeFs7Form.cginc, FS_DOME_FS7FORM).

#ifndef REDEFINITION_CLOUD_FIELD_DOME_INCLUDED
#define REDEFINITION_CLOUD_FIELD_DOME_INCLUDED

Texture2D<float4> _FsFoot;           // R g ([-GRange, GRange]), G slope / GradMax, B the tiled modulation (unread since FS14 phase F (3):
                                     // _FsModTex), A the size channel (the CPU's binary16 values, RGBAHalf)
Texture3D<float4> _FsBillow;         // R billow rank, G unused, BA curl (RGBA8 UNorm, box mips)
float4 _FsFootInfo;                  // x 1 / period (m), y texel (m), z tiling grid (m), w GRange
float4 _FsFootLevelRot;                 // x GradMax (per m), y top lod, z cos RotF, w sin RotF
float4 _FsFootBand;                 // x mean slope of level 0 GMean0 (per m), y vertical band per step extent (VStepFactor), z horizontal
                                     // band per footprint (BandFootFactor), w footprint lod factor (FootLodK)
float4 _FsFootVar[6];                // [0..2] sampled variance of the R read per level (12 levels in xyzw), [3..5] covariance of consecutive levels
float4 _FsModVar[6];                 // FS10 (2) the same for the B read (the modulation m; FootprintField.MVariance / MCovariance)
float4 _FsSizeVar[6];                // FS14 phase C the same for the A read (FootprintField.AVariance / ACovariance)
Texture2D<float> _FsModTex;          // FS14 phase F (3) the modulation m, untiled (FootprintField.ModMips; the CPU's binary16, RHalf, box mips)
float4 _FsModInfo;                   // x 1 / its period (m), y its lod shift against the footprint's lod (FootprintField.ModLodShift), zw 0
float4 _FsBillowInfo;                // x the erosion's variance gain (BillowVolume.ErosionGain), y levels, z size (voxels), w the dome N's
                                     // vertical overlap length (m; 0 = global)
#define FS_BILLOW_LEVELS 8           // _FsBillowErode's levels (the 128^3 volume's mip chain)
float4 _FsBillowErode[FS_BILLOW_LEVELS]; // per level: x mean of max(0, 1/2 - R), y mean of max(0, R - 1/2) of the trilinear read
                                     // (BillowVolume.ErodeMeanB / ErodeMeanW)
float4 _FsDome[FS_TYPES * 5];        // per genus: [0] FootScale, offset x, offset y, LowerShare; [1] TopLo, RimKnee, TopGain, TopFill;
                                     // [2] BaseLumpM, BillowAmp, BandM, EdgePower (knob fs7form); [3] CurlM, WispHeight, BillowPeriodM, SetChordM;
                                     // [4] TopMid, TopCoverGain, RimMaxM, 0
// FS9 (1) the modulation (FootprintField.ModScale, ModAmp): the local threshold ModScale Phi^-1(f_T) + ModAmp m; zw 0
float4 _FsMod;
// FS14 THE SIZE DOME (twin DensityFieldSlice SizeShare, SizeHeightM, ErosionUnitAt, LobeGains, Dome, BillowDisp's turret octave): the size
// channel is _FsFoot's A (phase C (1), FootprintField.BakeSizeChannel; the base lump then from -m); _FsSizeLaw x SizeAspectK x lambda_min
// (field metres), y lambda_min (field metres; FS15 (1) the far soft mean's scale), z the size channel's mean (FS17 (1), FootprintField.AMean),
// w 0. The GPU holds the size-dome law only (phase F, review R11: the FS13 law's paths removed; DensityFieldSlice.SizeLaw
// Fs13Band is a CPU measurement)
float4 _FsSizeLaw;
#define FS_SIZE_OCTAVES 5.0          // twin DensityFieldSlice.SizeOctaves
#define FS_SIZE_SOFTNESS 0.35        // twin DensityFieldSlice.SizeSoftness
#define FS_LOBE_S 0.4                // twin DensityFieldSlice.LobeS (phase C (2))
#define FS_LOBE_CUT 0.5              // twin DensityFieldSlice.LobeCut
#define FS_LOBE_GAIN 2.0             // twin DensityFieldSlice.LobeGain
#define FS_SMALL_GATE_K 0.7          // twin DensityFieldSlice.SmallGateK (phase C (3))
#define FS_GATE_MEAN_COMP 0.39894228 // twin DensityFieldSlice.GateMeanComp (phase E (1): 1 / sqrt(2 pi))
#define FS_TURRET_SCALE 1.5          // twin DensityFieldSlice.TurretScale
#define FS_TURRET_PERIOD 3.0         // twin DensityFieldSlice.TurretPeriodScale
#define FS_TURRET_ROT 47.3           // twin DensityFieldSlice.TurretRotDeg
#define FS_TURRET_OFF 0.19           // twin DensityFieldSlice.TurretOffset
// the threshold-cover table's levels (FieldType.ThresholdCoverLevels; w = 0.5 m 2^k)
#define FS_THR_LEVELS 13
// FS9 (5b) the threshold-cover table as a small texture instead of 104 cbuffer float4 (the per-lane indexed constant reads serialise
// within a warp, FS9-CAUSE-COST C2 / C5): RFloat 16 x (13 x genera), texel (i, genus x 13 + level) = node i at f = i / 15 (the CPU's
// floats, FieldType.ThresholdCover; read by Load, no filter)
Texture2D<float> _FsThrCover;
// FS9 (5b) the dome ceiling's per-cell part, baked on the CPU (DensityFieldSlice.CeilingCellOf / CeilingTexels): RGBAFloat 512 x
// (256 x genera); row genus x 256 + fMin byte, texel 2 fMax byte = (Rho, BetaC, ULo, ZBase), 2 fMax byte + 1 = (UHi, GQMin, 0, 0) (FS10 (4)
// GQMin = ModScale Phi^-1(the smallest threshold cover at fMin), the local ceiling's)
Texture2D<float4> _FsCeil;

#define FS_DOME_ROWS 5
#define FS_FOOT_GRID_SEED 0x46504744u
#define FS_LUMP_CLAMP 2.5
#define FS_RIM_CHORD_SHARE 0.5       // twin DensityFieldSlice.RimChordShare (the product no longer reads it; the fs7form knob's
                                     // CloudFieldDomeFs7Form.cginc does)
#define FS_DOME_MIN_M 1.0            // twin DensityFieldSlice.DomeMinM
#define FS_RIM_CAP_K 1.25            // twin DensityFieldSlice.RimCapK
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

// FS9 (1) the local threshold at the threshold cover fT and the modulation m (twin DensityFieldSlice.LocalThreshold).
float FieldLocalThreshold(float fT, float m)
{
    return _FsMod.x * FsNormalQuantile(fT) + _FsMod.y * m;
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

// FS10 (2) the modulation read's variance at a fractional lod (twin FootprintField.ModVarianceAt) and its sub-footprint residual in
// threshold units, ModAmp^2 (V_m(0) - V_m(lod))+ (twin DensityFieldSlice.ModResidual).
float FsModNode(int i)
{
    float4 v = _FsModVar[i >> 2];
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

float FsModVariance(float lod)
{
    float top = _FsFootLevelRot.y;
    if (!(lod > 0.0)) return FsModNode(0);
    if (lod >= top) return FsModNode((int)top);
    int i = (int)floor(lod);
    float f = lod - i, g = 1.0 - f;
    return g * g * FsModNode(i) + f * f * FsModNode(i + 1) + 2.0 * f * g * FsModNode(12 + i);
}

// FS14 phase C (3) the size channel's variance (twin FootprintField.AVarianceAt; _FsSizeVar the same layout as _FsFootVar)
float FsSizeNode(int i)
{
    float4 v = _FsSizeVar[i >> 2];
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

#define FS_SIZE_VAR_LOD_CAP 7        // twin FootprintField.SizeVarLodCap
float FsSizeVarianceSafe(float lod)
{
    float top = _FsFootLevelRot.y, r;
    if (!(lod > 0.0)) r = FsSizeNode(0);
    else if (lod >= top) r = FsSizeNode((int)top);
    else
    {
        int i = (int)floor(lod);
        float f = lod - i, g = 1.0 - f;
        r = g * g * FsSizeNode(i) + f * f * FsSizeNode(i + 1) + 2.0 * f * g * FsSizeNode(12 + i);
    }
    // phase F (review R3): floored at its value at the level of the 2 x 457 m box beyond it (the band's long end; a few top texels
    // otherwise amplified to unit variance at map and high-orbit lods)
    if (lod > FS_SIZE_VAR_LOD_CAP) r = max(r, FsSizeNode(FS_SIZE_VAR_LOD_CAP));
    return max(r, FS_VARIANCE_MIN);
}

float FieldModResidual(float lod)
{
    return _FsMod.y * _FsMod.y * max(FsModNode(0) - FsModVariance(lod), 0.0);
}

float FsFootVertexHash(int i, int j, uint k)
{
    uint h = FsLowBias32(((uint)i * 0x85ebca6bu) ^ FsLowBias32(((uint)j * 0xc2b2ae35u) ^ k ^ FS_FOOT_GRID_SEED));
    return (float)(h >> 8) * (1.0 / 16777216.0);
}

// FS14 phase C (1) the sharp tiling falloff (twin FootprintField.VerticesSharp / SharpFalloff): radius^2 0.25, then the soft threshold.
#define FS_FOOT_FALLOFF_R2 0.25      // twin FootprintField.FootFalloffR2
#define FS_FOOT_SOFT_E 0.12          // twin FootprintField.FootSoftE
float FsFootFalloffSharp(float2 d)
{
    float a = max(FS_FOOT_FALLOFF_R2 - dot(d, d), 0.0);
    return a * a;
}

// The blended footprint channels at the field-frame position x (m) and lod: (g / sqrt(V(lod)), G per m, the modulation m, the size channel
// A) (FS14 phase C (1): A packed, no own texture; the tiling with the sharp falloff, fewer live vertices). Phase F (3): m from its own
// untiled smooth texture _FsModTex (one bilinear-mip read; twin FootprintField.ReadMod), not from the tiled B channel.
// FS19 (1) the hash index of a lattice vertex under the cell shift k (twin FieldAdvectPhase.Cell): iv - k wrapped to [-2^15, 2^15) per
// axis (unchanged for |iv| < 2^15 at k = 0)
int2 FsAdvCell(int2 iv, float2 k)
{
    int2 c = iv - (int2)k;
    return ((c + 32768) & 0xFFFF) - 32768;
}

// FS19 (1) a0, a1: the type's _FsAdv rows 0 and 1 (zero: the static read; twin FootprintField.Read(..., FieldAdvectPhase)): the lattice at x -
// a0.xy with the hash index FsAdvCell(iv, a0.zw), the texture at x / period - a1.xy, the modulation at x / its period - a1.zw.
float4 FieldFootReadAdv(float2 x, float lod, float4 a0, float4 a1)
{
    const float F2 = 0.36602540378, G2 = 0.21132486540;
    float2 u = (x - a0.xy) / _FsFootInfo.z;
    float s = (u.x + u.y) * F2;
    float2 ij = floor(u + s);
    float t = (ij.x + ij.y) * G2;
    float2 d0 = u - (ij - t);
    float2 o1 = d0.x > d0.y ? float2(1.0, 0.0) : float2(0.0, 1.0);
    float2 d1 = d0 - o1 + G2;
    float2 d2 = d0 - 1.0 + 2.0 * G2;
    float3 w = float3(FsFootFalloffSharp(d0), FsFootFalloffSharp(d1), FsFootFalloffSharp(d2));
    w *= rsqrt(max(dot(w, w), 1e-30));
    w = saturate((w - FS_FOOT_SOFT_E) / (1.0 - FS_FOOT_SOFT_E));
    w *= rsqrt(max(dot(w, w), 1e-30));
    float g = 0.0, g2 = 0.0, a = 0.0, ws = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float wk = k == 0 ? w.x : (k == 1 ? w.y : w.z);
        [branch]
        if (wk > 0.0)
        {
            ws += wk;
            int2 iv = FsAdvCell((int2)(ij + (k == 0 ? float2(0.0, 0.0) : (k == 1 ? o1 : float2(1.0, 1.0)))), a0.zw);
            float2 off = float2(FsFootVertexHash(iv.x, iv.y, 0u), FsFootVertexHash(iv.x, iv.y, 1u));
            // FS19 review (1): x * inv + (off - phase), one mad as in FS18 (off - 0 is exact, so UT 0 is bitwise FS18's coordinate)
            float4 r = _FsFoot.SampleLevel(fs_trilinear_repeat_sampler, x * _FsFootInfo.x + (off - a1.xy), lod);
            float gk = r.y * _FsFootLevelRot.x;
            g += wk * (r.x - 0.5) * (2.0 * _FsFootInfo.w);
            g2 += wk * wk * gk * gk;
            a += wk * (r.w - 0.5) * (2.0 * _FsFootInfo.w);
        }
    }
    // phase F (3): the smooth modulation (twin FootprintField.ReadMod: lod - ModLodShift, clamped by the sampler at 0)
    float c = (_FsModTex.SampleLevel(fs_trilinear_repeat_sampler, x * _FsModInfo.x - a1.zw, max(lod - _FsModInfo.y, 0.0)) - 0.5) * (2.0 * _FsFootInfo.w);
    // FS17 (1): A (one value per connected set, FootprintField.BakeSizeComponents) blended CONVEXLY, its spread about the mean _FsSizeLaw.z
    // kept at level 0's at every lod (_FsSizeVar relative to level 0; twin FootprintField.Read, AVarianceAt)
    a /= max(ws, 1e-30);
    a = _FsSizeLaw.z + (a - _FsSizeLaw.z) * rsqrt(FsSizeVarianceSafe(lod));
    return float4(g * rsqrt(FsFootVarianceSafe(lod)), sqrt(g2), c, a);
}

// The static read (the form knobs' includes)
float4 FieldFootRead(float2 x, float lod)
{
    return FieldFootReadAdv(x, lod, 0.0, 0.0);
}

// The product read of type `type` with its advection phases
float4 FieldFootRead(float2 x, float lod, int type)
{
    return FieldFootReadAdv(x, lod, _FsAdv[type * FS_ADV_ROWS], _FsAdv[type * FS_ADV_ROWS + 1]);
}

// FS19 (1) the plain-read phase of billow read r (0-3 the octaves, 4 the turret) of type
float2 FsAdvPlain(int type, int r)
{
    float4 v = _FsAdv[type * FS_ADV_ROWS + 8 + (r >> 1)];
    return (r & 1) != 0 ? v.zw : v.xy;
}

// FS19 (1) THE ONE HOOK (twin DensityFieldSlice.SampleDome): the read position of type at p without the band displacement, q = p + warp(p -
// D_warp); the warp channel of the map (periodic with the map's size since FS19, FieldWeatherMap.FbmPeriodic) read with the repeat sampler at
// the displaced position, so the warp moves with the noise. Every read then subtracts its own reduced phase (_FsAdv).
float2 FieldAdvQ(int type, float2 pxy)
{
    float2 a = pxy - _FsAdv[type * FS_ADV_ROWS + 2].xy;
    float4 wm = _FsMap.SampleLevel(fs_trilinear_repeat_sampler, (a - _FsMapRect.xy) * _FsMapRect.zw, 0);
    return pxy + (wm.zw * 2.0 - 1.0) * _FsMapInfo.w;
}

// Row `level` of the genus' threshold-cover table at map cover f: linear between its nodes (twin FieldType.NodeRow).
float FsThresholdRow(int type, int level, float f)
{
    float x = saturate(f) * 15.0;
    int i = min((int)x, 14);
    int row = type * FS_THR_LEVELS + level;
    float a = _FsThrCover.Load(int3(i, row, 0));
    return a + (x - i) * (_FsThrCover.Load(int3(i + 1, row, 0)) - a);
}

// The threshold cover of type at the map cover f and footprint w: linear in f between the nodes, linear in log2(w / 0.5 m) between the
// levels (w = 0.5 m 2^k, FS8 (3)), held outside (twin FieldType.ThresholdCoverOf(cover, w)).
// (FS14 phase D's per-ray row cache was removed in phase F4: the GPU A/B measured it slower in every view, e.g. ground_up p99 15.11 vs
// 14.74 ms; the four Loads per call, the same values.)
float FieldThresholdCover(int type, float f, float w)
{
    float l = clamp(log2(max(w, 1e-6) / 0.5), 0.0, FS_THR_LEVELS - 1.0);
    int k = min((int)l, FS_THR_LEVELS - 2);
    float x = saturate(f) * 15.0;
    int i = min((int)x, 14);
    int row = type * FS_THR_LEVELS + k;
    float4 v = float4(_FsThrCover.Load(int3(i, row, 0)), _FsThrCover.Load(int3(i + 1, row, 0)),
                      _FsThrCover.Load(int3(i, row + 1, 0)), _FsThrCover.Load(int3(i + 1, row + 1, 0)));
    // the same operations as FsThresholdRow twice and the level blend
    float a = v.x + (x - i) * (v.y - v.x);
    float b = v.z + (x - i) * (v.w - v.z);
    return a + (l - k) * (b - a);
}

// The smallest threshold cover over the levels at f (a lower bound for any footprint; twin FieldType.ThresholdCoverOf(cover)).
float FieldThresholdCoverMin(int type, float f)
{
    float m = FsThresholdRow(type, 0, f);
    [loop]
    for (int k = 1; k < FS_THR_LEVELS; k++) m = min(m, FsThresholdRow(type, k, f));
    return m;
}

float FieldFootLod(int type, float w)
{
    return log2(1.0 + _FsFootBand.w * max(w, 0.0) * _FsDome[type * FS_DOME_ROWS].x / _FsFootInfo.y);
}

// The near / far blend weight beta of type at footprint w: 0 at half a footprint texel on the body, 1 from one texel on (twin
// DensityFieldSlice.FarWeight(w, texel / FootScale)).
float FieldFarWeight(int type, float w)
{
    return saturate(log2(max(w, 1e-6) / (_FsFootInfo.y / _FsDome[type * FS_DOME_ROWS].x)) + 1.0);
}

// FS11 (a) THE DOME'S READ LOD (twin DensityFieldSlice.FootReadLod): the footprint read at (1 + FS_FAR_NYQUIST beta) w, the box over two
// footprints (its first zero at the pixel grid's Nyquist frequency) where the far share reads it; the near rule (beta 0) at w.
#define FS_FAR_NYQUIST 1.0           // twin DensityFieldSlice.FarNyquist
// FS15 (1) THE FAR SOFT MEAN (twin DensityFieldSlice.FarSoftFactor): beyond FS_FAR_SOFT_K x the band's short wavelength (body m) the read's
// box grows smoothly (smoothstep in log2 w over one octave) to FS_FAR_SOFT_N / 2 x the Nyquist box: clouds below ~4 pixels enter the far
// share as the excursion probability over the larger box (cover x mean optical depth); 1 below 64 m (near views, flight_3km)
#define FS_FAR_SOFT_K 1.125          // twin DensityFieldSlice.FarSoftK
#define FS_FAR_SOFT_N 4.0            // twin DensityFieldSlice.FarSoftN (FS15 (1a): 4)
float FieldFarSoftFactor(int type, float w)
{
    if (g_fsLightQuery) return 1.0;
    // FS15 R4 (2): w0 in body metres of the first genus for every genus (twin DensityFieldSlice.FarSoftFactor)
    float w0 = FS_FAR_SOFT_K * _FsSizeLaw.y / _FsDome[0].x;
    float x = saturate(log2(max(w, 1e-6) / w0));
    float s = x * x * (3.0 - 2.0 * x);
    return pow(0.5 * FS_FAR_SOFT_N, s);
}

float FieldFootReadLod(int type, float w)
{
    return FieldFootLod(type, (1.0 + FS_FAR_NYQUIST * FieldFarWeight(type, w)) * w * FieldFarSoftFactor(type, w));
}

// ---------------------------------------------------------------- the erosion (twin DensityFieldSlice.BillowDisp)

#define FS_BILLOW_OCTAVES 4          // twin DensityFieldSlice.BillowOctaves
static const float FS_BILLOW_SCALE[4] = { 1.0, 0.37, 0.137, 0.0507 };
static const float FS_BILLOW_ROT[4] = { 17.9, 73.1, 131.7, 199.3 };
static const float FS_BILLOW_OFF[4] = { 0.0, 0.31, 0.71, 0.53 };

// FS13 (0) THE TILED BILLOW READ (twin BillowVolume.SampleTiled / TileVertices / VertexHash / Falloff): a simplex lattice of edge
// FS_BILLOW_GRID_TILES periods in the read's (u, v); per vertex the tile rotated about the vertical by a hashed angle and shifted by a hashed
// (u, v, w); the reads blend variance-preserving about 1/2 with the weights max(0, FS_BILLOW_FALLOFF_R2 - d^2)^2, normalised.
#define FS_BILLOW_GRID_TILES 1.37    // twin BillowVolume.GridTiles
#define FS_BILLOW_SOFT_E 0.12        // twin BillowVolume.SoftE
#define FS_BILLOW_TILE_LOD_HI 5.5    // twin BillowVolume.TileLodHi
#define FS_BILLOW_TILED_OCTAVES 3    // twin DensityFieldSlice.BillowTiledOctaves (FS14 (d): the 5.6 m octave plain)
#define FS_BILLOW_FALLOFF_R2 0.25    // twin BillowVolume.FalloffR2
#define FS_BILLOW_GRID_SEED 0x42564744u

float FsBillowVertexHash(int i, int j, uint k)
{
    uint h = FsLowBias32(((uint)i * 0x85ebca6bu) ^ FsLowBias32(((uint)j * 0xc2b2ae35u) ^ k ^ FS_BILLOW_GRID_SEED));
    return (float)(h >> 8) * (1.0 / 16777216.0);
}

float FsBillowFalloff(float2 d)
{
    float a = max(FS_BILLOW_FALLOFF_R2 - dot(d, d), 0.0);
    return a * a;
}

// FS19 (1) adv: the read's _FsAdv row (lattice remainder xy in read units, cell shift zw; zero: the static read; twin BillowVolume.SampleTiled
// with FieldAdvectPhase): the lattice and the vertex-relative coordinate at p.xy - adv.xy, the hashes at FsAdvCell(iv, adv.zw)
float4 FieldBillowTiled(float3 p, float lod, int octave, float4 adv)
{
    const float F2 = 0.36602540378, G2 = 0.21132486540;
    p.xy -= adv.xy;
    float2 u = p.xy / FS_BILLOW_GRID_TILES;
    float s = (u.x + u.y) * F2;
    float2 ij = floor(u + s);
    float t = (ij.x + ij.y) * G2;
    float2 d0 = u - (ij - t);
    float2 o1 = d0.x > d0.y ? float2(1.0, 0.0) : float2(0.0, 1.0);
    float2 d1 = d0 - o1 + G2;
    float2 d2 = d0 - 1.0 + 2.0 * G2;
    float3 w = float3(FsBillowFalloff(d0), FsBillowFalloff(d1), FsBillowFalloff(d2));
    w *= rsqrt(max(dot(w, w), 1e-30));
    // FS13 (d) the soft threshold, renormalised (twin BillowVolume.TileVertices)
    w = saturate((w - FS_BILLOW_SOFT_E) / (1.0 - FS_BILLOW_SOFT_E));
    w *= rsqrt(max(dot(w, w), 1e-30));
    float4 acc = 0.5;
    uint ko = 4u * (uint)octave;
    // a loop, not unrolled: the four octaves would hold twelve copies of the read (FS13-SHADER-STATS: +543 slots unrolled)
    [loop]
    for (int n = 0; n < 3; n++)
    {
        float wn = n == 0 ? w.x : (n == 1 ? w.y : w.z);
        [branch]
        if (wn > 0.0)
        {
            int2 iv = (int2)(ij + (n == 0 ? float2(0.0, 0.0) : (n == 1 ? o1 : float2(1.0, 1.0))));
            int2 hv = FsAdvCell(iv, adv.zw);
            float ang = 6.28318531 * FsBillowVertexHash(hv.x, hv.y, ko);
            float ca = cos(ang), sa = sin(ang);
            // FS13 (d) the rotation about the vertex (twin BillowVolume.VertexU / VertexV; the unwrapped vertex of the shifted lattice)
            float2 pl = p.xy - ((float2)iv - (float)(iv.x + iv.y) * G2) * FS_BILLOW_GRID_TILES;
            float3 q = float3(ca * pl.x - sa * pl.y + FsBillowVertexHash(hv.x, hv.y, ko + 1u), sa * pl.x + ca * pl.y + FsBillowVertexHash(hv.x, hv.y, ko + 2u),
                p.z + FsBillowVertexHash(hv.x, hv.y, ko + 3u));
            acc += wn * (_FsBillow.SampleLevel(fs_trilinear_repeat_sampler, q, lod) - 0.5);
        }
    }
    return acc;
}

// FS13 (d) the lod gate (twin BillowVolume.SampleTiled): tiled below FS_BILLOW_TILE_LOD_HI - 1, plain above FS_BILLOW_TILE_LOD_HI, blended
// between.
// FS19 (1) adv: the read's lattice row, plain: its plain-read phase (read units; twin BillowVolume.SampleTiled's BP)
float4 FieldBillowRead(float3 p, float lod, int octave, float4 adv, float2 plain)
{
    float tt = saturate(FS_BILLOW_TILE_LOD_HI - lod);
    float4 s = 0.0;
    [branch]
    if (tt > 0.0) s = FieldBillowTiled(p, lod, octave, adv);
    [branch]
    if (tt < 1.0)
    {
        float4 pl = _FsBillow.SampleLevel(fs_trilinear_repeat_sampler, float3(p.xy - plain, p.z), lod);
        s = pl + tt * (s - pl);
    }
    return s;
}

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

// FS18 (3) the product erosion's read weight: the fade moved _FsCost.x lods finer (0 = FieldBillowWeight; twin
// DensityFieldSlice.BillowWeightCut). FieldBillowWeight stays for the FS7 form knob's include.
float FieldBillowWeightCut(float lod)
{
    return saturate(_FsBillowInfo.y - 2.0 - _FsCost.x - lod);
}

// The read's two mean erosions at a fractional lod (x billowy, y wispy; linear between the levels; twin BillowVolume.ErodeMeanAt).
float2 FieldErodeMean(float lod)
{
    float l = clamp(lod, 0.0, _FsBillowInfo.y - 1.0);
    int i = (int)floor(l);
    int j = min(i + 1, (int)_FsBillowInfo.y - 1);
    float f = l - i;
    float2 a = _FsBillowErode[i].xy, b = _FsBillowErode[j].xy;
    return a + f * (b - a);
}

// The hull's lift per metre of amplitude (twin DensityFieldSlice.ErosionUnit): g_e sum_k s_k max(B(0), W(0)).
float FieldErosionUnit()
{
    float s = 0.0;
    [unroll]
    for (int k = 0; k < FS_BILLOW_OCTAVES; k++) s += FS_BILLOW_SCALE[k];
    return _FsBillowInfo.x * s * max(_FsBillowErode[0].x, _FsBillowErode[0].y);
}

// FS13 (d) the largest |erosion| per metre of amplitude (twin DensityFieldSlice.DispMaxUnit).
float FieldDispMaxUnit()
{
    float s = 0.0;
    [unroll]
    for (int k = 0; k < FS_BILLOW_OCTAVES; k++) s += FS_BILLOW_SCALE[k];
    return _FsBillowInfo.x * s * (0.8660254 + max(_FsBillowErode[0].x, _FsBillowErode[0].y));
}

// FS14 (d) the turret's weight (twin DensityFieldSlice.TurretWeight): only large sets (S > FS_TURRET_S0) read the turret octave.
#define FS_TURRET_S0 0.6             // twin DensityFieldSlice.TurretS0 (phase C (1))
float FieldTurretWeight(float s)
{
    return FS_TURRET_SCALE * saturate((s - FS_TURRET_S0) / (1.0 - FS_TURRET_S0));
}

// FS14 phase C (2) the small sets' lobe gains of octaves 0 / 1 (twin DensityFieldSlice.LobeGains)
// phase C (1): the turret replaces octave 0 on the largest sets (twin DensityFieldSlice.LobeGains / TurretSwapW)
#define FS_TURRET_SWAP_W 0.2         // twin DensityFieldSlice.TurretSwapW
float2 FieldLobeGains(float s)
{
    float sm = 1.0 - saturate(s / FS_LOBE_S);
    return float2((1.0 - FS_LOBE_CUT * sm) * (1.0 - saturate((s - FS_TURRET_S0) / FS_TURRET_SWAP_W)), 1.0 + FS_LOBE_GAIN * sm);
}

// the erosion's scale sum at S (twin DensityFieldSlice.ScaleSumAt): sum_k s_k with the lobe gains and the turret's weight
float FieldScaleSumAt(float s)
{
    float sum = 0.0;
    [unroll]
    for (int k = 0; k < FS_BILLOW_OCTAVES; k++) sum += FS_BILLOW_SCALE[k];
    float2 lg = FieldLobeGains(s);
    return sum + FS_BILLOW_SCALE[0] * (lg.x - 1.0) + FS_BILLOW_SCALE[1] * (lg.y - 1.0) + FieldTurretWeight(s);
}

// FS14 ErosionUnit / DispMaxUnit at S (twin DensityFieldSlice.ErosionUnitAt / DispMaxUnitAt).
float FieldErosionUnitAt(float s)
{
    return _FsBillowInfo.x * FieldScaleSumAt(s) * max(_FsBillowErode[0].x, _FsBillowErode[0].y);
}

float FieldDispMaxUnitAt(float s)
{
    return _FsBillowInfo.x * FieldScaleSumAt(s) * (0.8660254 + max(_FsBillowErode[0].x, _FsBillowErode[0].y));
}

// FS14 the set's size S (twin DensityFieldSlice.SizeShare): the size channel A against the ungated threshold.
float FieldSizeShare(float gf, float size)
{
    return FsPhi((gf - size) / FS_SIZE_SOFTNESS);
}

// THE EROSION (<= 0, metres) at q, z, footprint w; amp: metres per unit erosion; turret: FS14 the turret octave's weight (twin
// DensityFieldSlice.BillowDisp). FS17 (3) stopDisp: the partial displacement is returned once it is <= stopDisp (-1e30: never).
float FieldBillowDisp(int type, float2 q, float z, float baseM, float amp, float w, float turret, float2 gains, float stopDisp)
{
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3];
    float4 lay = _FsLayer[type];
    float zr = saturate((z - baseM) / (lay.y - lay.x));
    float a = saturate(zr / max(d3.y, 1e-4));
    float2 e0 = _FsBillowErode[0].xy;
    float sum = 0.0;
    float2 curl = 0.0;
    // FS18 (3) the ray-transmittance cut: below _FsCost.y the octaves from _FsCost.z on are their level mean (the turret with them at z = 0;
    // twin BillowDisp's tCut); kFirst = 99 when the cut is off
    float kFirst = g_fsRayT < _FsCost.y ? _FsCost.z : 99.0;
    // FS14 THE TURRET OCTAVE, read first (twin BillowDisp; phase C (1): its curl serves the finer reads where octave 0's gain is 0):
    // FS_TURRET_PERIOD x the period, the billowy branch, tiled as octave index FS_BILLOW_OCTAVES
    float turretE = 0.0;
    float2 tcurl = 0.0;
    // phase F (review R1): the curl of the finer reads blends from octave 0's to the turret's over the swap band, sw = 1 - saturate((S -
    // FS_TURRET_S0) / FS_TURRET_SWAP_W) (no source switch at S = 0.8: the finer reads moved by up to 2 CurlM there, a step in the surface);
    // sw from the turret weight (turret = FS_TURRET_SCALE saturate((S - FS_TURRET_S0) / (1 - FS_TURRET_S0)))
    float sw = 1.0 - saturate(turret * ((1.0 - FS_TURRET_S0) / (FS_TURRET_SCALE * FS_TURRET_SWAP_W)));
    [branch]
    if (turret > 0.0)
    {
        float tm0 = e0.x;
        turretE = tm0;
        float per = d3.z * FS_TURRET_PERIOD;
        float lod = FieldBillowLod(0, w, per), wk = kFirst > 0.5 ? FieldBillowWeightCut(lod) : 0.0;
        [branch]
        if (wk > 0.0)
        {
            float ang = radians(FS_TURRET_ROT);
            float2 r = FieldRot(q, cos(ang), sin(ang));
            float3 pr = float3(r / per + FS_TURRET_OFF, z / per + FS_TURRET_OFF);
            float4 s = FieldBillowRead(pr, lod, FS_BILLOW_OCTAVES, _FsAdv[type * FS_ADV_ROWS + 3 + FS_BILLOW_OCTAVES], FsAdvPlain(type, FS_BILLOW_OCTAVES));
            float eb = max(0.0, 0.5 - s.x);
            float2 m = FieldErodeMean(lod);
            turretE = wk * (eb + max(tm0 - m.x, 0.0)) + (1.0 - wk) * tm0;
            tcurl = float2(2.0 * s.z - 1.0, 2.0 * s.w - 1.0);
        }
        // FS17 (3) the exact early out (twin DensityFieldSlice.BillowDisp's stopDisp: every term >= 0, the partial sum only falls)
        float part = -amp * _FsBillowInfo.x * (turret * turretE);
        [branch]
        if (part <= stopDisp) return part;
    }
    [unroll]
    for (int k = 0; k < FS_BILLOW_OCTAVES; k++)
    {
        float ak = k == 0 ? 1.0 : a;
        float m0 = e0.y + ak * (e0.x - e0.y);
        float e = m0;
        float lod = FieldBillowLod(k, w, d3.z), wk = (float)k < kFirst - 0.5 ? FieldBillowWeightCut(lod) : 0.0;
        // phase C (1): octave 0 at gain 0 is not read (the curl from the turret read)
        bool skip0 = k == 0 && !(gains.x > 0.0);
        if (skip0) curl = tcurl;
        [branch]
        if (wk > 0.0 && !skip0)
        {
            float ang = radians(FS_BILLOW_ROT[k]);
            float2 r = FieldRot(q, cos(ang), sin(ang));
            float per = d3.z * FS_BILLOW_SCALE[k];
            if (k > 0) r += curl * (d3.x * (1.0 - zr));
            float3 pr = float3(r / per + FS_BILLOW_OFF[k], z / per + FS_BILLOW_OFF[k]);
            // reads k < FS_BILLOW_TILED_OCTAVES tiled (twin DensityFieldSlice.BillowTiledOctaves), the finer ones plain; FS19 (1) with the
            // type's advection phases of read k
            float2 plain = FsAdvPlain(type, k);
            float4 s = k < FS_BILLOW_TILED_OCTAVES ? FieldBillowRead(pr, lod, k, _FsAdv[type * FS_ADV_ROWS + 3 + k], plain)
                : _FsBillow.SampleLevel(fs_trilinear_repeat_sampler, float3(pr.xy - plain, pr.z), lod);
            if (k == 0) curl = tcurl + sw * (float2(2.0 * s.z - 1.0, 2.0 * s.w - 1.0) - tcurl);
            float eb = max(0.0, 0.5 - s.x), ew = max(0.0, s.x - 0.5);
            float2 m = FieldErodeMean(lod);
            float corr = max(m0 - (m.y + ak * (m.x - m.y)), 0.0);
            e = wk * (ew + ak * (eb - ew) + corr) + (1.0 - wk) * m0;
        }
        // phase C (2): the lobe gains of octaves 0 and 1 (1 outside the size dome)
        sum += FS_BILLOW_SCALE[k] * (k == 0 ? gains.x : (k == 1 ? gains.y : 1.0)) * e;
        if (k + 1 < FS_BILLOW_OCTAVES)
        {
            float part = -amp * _FsBillowInfo.x * (sum + turret * turretE);
            [branch]
            if (part <= stopDisp) return part;
        }
    }
    sum += turret * turretE;
    return -amp * _FsBillowInfo.x * sum;
}

// ---------------------------------------------------------------- the share of one genus (twin DensityFieldSlice.DomeShare)

// THE TRANSLUCENT RIM (FS8 (2); twin DensityFieldSlice.RimShare): the band bn's share of the ramp saturate(x / R), x = q + d.
float FieldRampIntegral(float x, float r)
{
    return x <= 0.0 ? 0.0 : (x < r ? 0.5 * x * x / r : x - 0.5 * r);
}

float FieldRimShare(float x, float rampM, float bn)
{
    float r = max(rampM, 1e-6), h = 0.5 * bn;
    return saturate((FieldRampIntegral(x + h, r) - FieldRampIntegral(x - h, r)) / bn);
}

static float g_fsDomeBase;             // the region's base of the last FieldDomeShare (k_in's vertical fraction)
static float2 g_fsBodyChord;           // FS8 (3) the last FieldDomeShare's body: width 2 rC, vertical extent sU + sL (m; L_par, twin BodyWidthM / BodyHeightM)
static float g_fsSlabUnion;            // FS8 (3) the last FieldDomeShare's slab union share (twin DensityFieldSlice.SlabUnion)

// FS8 (3) the slab's chord for the within-step projection (twin DensityFieldSlice.SlabChordM)
#define FS_SLAB_SHARE_MAX 0.999999
#define FS_SLAB_CHORD_MAX_M 1e9
float FieldSlabChord(float c, float u, float delta)
{
    float cc = min(c, FS_SLAB_SHARE_MAX), uu = min(u, FS_SLAB_SHARE_MAX);
    if (!(cc > 0.0) || !(uu > cc)) return FS_SLAB_CHORD_MAX_M;
    float r = log(1.0 - uu) / log(1.0 - cc) - 1.0;
    return r > 0.0 ? min(delta / r, FS_SLAB_CHORD_MAX_M) : FS_SLAB_CHORD_MAX_M;
}

// ---------------------------------------------------------------- the dome ceiling (twin DomeCeiling, DensityFieldSlice.CeilingM)

#define FS_CEIL_NONE 1e4

// hv*(rho, beta) at rho = i / 16 (i = 1..16, rows) and beta = j / 16 (j = 0..16): the highest height above the widest section in units of
// the upper semi-axis s where the dome's distance can reach above -beta s at rim rC = rho s (twin DomeCeiling.Table; derivation there)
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
// step extents stepV and rays with |v_xy| = hz (twin DensityFieldSlice.CeilingM; derivation there): the erosion never moves the surface
// outward, so the hull's band bounds it: z_top <= baseHi + (au + LowerShare) sHi + uHi B(rC_lo / uHi, au / (1 - LowerShare) + bn / (2 uLo)),
// au = BillowAmp ErosionUnit, uHi / uLo = (1 - LowerShare) sHi / sLo; 1e30 = no bound. FS9 (5b): every per-cell term is read from the
// CPU-baked _FsCeil at the cell's 8-bit covers (twin DensityFieldSlice.CeilingCellBaked / CeilingFrom); per sample only bn.
float FieldDomeCeiling(int type, float fMin, float fMax, float w, float stepV, float hz)
{
    int iMin = clamp((int)(fMin * 255.0 + 0.5), 0, 255), iMax = clamp((int)(fMax * 255.0 + 0.5), 0, 255);
    int2 at = int2(2 * iMax, type * 256 + iMin);
    float4 cell = _FsCeil.Load(int3(at, 0));
    float uHi = _FsCeil.Load(int3(at.x + 1, at.y, 0)).x;
    float4 d2 = _FsDome[type * FS_DOME_ROWS + 2];
    float bh = max(d2.z, _FsFootBand.z * w), bv = max(d2.z, _FsFootBand.y * stepV);
    float bvDome = max(bv, _FsFootBand.z * w * hz);
    float b = FieldCeilingB(cell.x, cell.y + 0.5 * sqrt(bh * bh + bvDome * bvDome) / cell.z);
    return b >= FS_CEIL_NONE ? 1e30 : cell.w + uHi * b;
}


// stepV: the vertical extent of the step the sample stands for (delta |v_z|); hz: |v_xy| of the unit ray (twin DensityFieldSlice.DomeShare).
float FieldDomeShare(int type, float cover, float2 q, float z, float w, float stepV, float hz, bool stage)
{
    float4 d0 = _FsDome[type * FS_DOME_ROWS], d1 = _FsDome[type * FS_DOME_ROWS + 1], d2 = _FsDome[type * FS_DOME_ROWS + 2];
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3], d4 = _FsDome[type * FS_DOME_ROWS + 4];
    float4 lay = _FsLayer[type];
    float bh = max(d2.z, _FsFootBand.z * w), bv = max(d2.z, _FsFootBand.y * stepV);
    float bvDome = max(bv, _FsFootBand.z * w * hz);
    if (z < lay.x - FS_LUMP_CLAMP * d2.x - 0.5 * bvDome || z > lay.y + 0.5 * bvDome) return 0.0;
    float2 pf = FieldRot(q, _FsFootLevelRot.z, _FsFootLevelRot.w) * d0.x + d0.yz;
    // near / far blend over one footprint texel on the body (twin DensityFieldSlice.FarWeight); FS11 (a) the read at the Nyquist-prefiltered
    // footprint (1 + beta) w (twin DensityFieldSlice.FootReadLod)
    float beta = FieldFarWeight(type, w);
    float lodF = FieldFootLod(type, (1.0 + FS_FAR_NYQUIST * beta) * w * FieldFarSoftFactor(type, w));
    float4 fp = FieldFootRead(pf, lodF, type);
    // the dome (twin DensityFieldSlice.Dome, TopShare); FS14 phase C (1): A is the size channel, the base lump -m
    float baseM = lay.x + d2.x * clamp(-fp.z, -FS_LUMP_CLAMP, FS_LUMP_CLAMP);
    g_fsDomeBase = baseM;
    // the excursion threshold at the calibrated threshold cover (projected cover = map cover); FS9 (1) the LOCAL threshold with the
    // modulation channel fp.z (twin DensityFieldSlice.LocalThreshold); topF from the map cover and the cluster channel = -m
    float fT = FieldThresholdCover(type, cover, w);
    float gf = FieldLocalThreshold(fT, fp.z);
    // FS14: S at the ungated threshold; phase C (3) the small-scale cover gate g_f + K (1 - S) (min(m, 0) + 1 / sqrt(2 pi)) (phase D (1) the
    // clearing side; the constant centres the term over m alone, but S depends on m through g_f, so the gate is NOT mean-preserving
    // (review R4: the cover before calibration moves by up to +0.03); the per-level threshold calibration absorbs it; twin
    // DensityFieldSlice.Dome)
    // FS17 (1): S at the threshold without the modulation, ModScale Phi^-1(f_T) = gf - ModAmp m (km-smooth), constant over a bake set
    // (twin DensityFieldSlice.Dome); S no longer depends on m, so the gate's bracket has mean 0 over m at every S (the review R4 shift
    // above is gone)
    float sizeS = FieldSizeShare(gf - _FsMod.y * fp.z, fp.w);
    gf += FS_SMALL_GATE_K * (1.0 - sizeS) * (min(fp.z, 0.0) + FS_GATE_MEAN_COMP);
    float2 lobe = FieldLobeGains(sizeS);
    float e = gf - fp.x;
    float lift = 1.0 + d1.z * clamp(-0.5 * -fp.z, -1.0, 1.0);
    float topF = clamp((d4.x + d4.y * (cover - 0.5)) * lift, d1.x, 1.0);
    // FS10 (1) the FS8 HEIGHT LAW (twin DensityFieldSlice.Dome): semiH = the region's TopShare height, the plateau at rC below (dm's clamp);
    // the FS9 relief law (semiH linear in the interior distance) is withdrawn (cones at the set's medial axis)
    // FS14 THE SIZE DOME (twin DensityFieldSlice.Dome): S from the size channels, ErosionUnit(S), TopFill(S); semiH capped by the size's
    // height SizeAspectK lambda_min 2^(5 S) (type frame: / FootScale); the rim the shoulder FS_RIM_CAP_K semiU (no chord law)
    float eu = FieldErosionUnitAt(sizeS);
    float topFill = 1.0 / (1.0 + 2.0 * d2.y * eu);
    float semiH = max(topF * topFill * (lay.y - baseM), FS_DOME_MIN_M);
    semiH = max(min(semiH, _FsSizeLaw.x / d0.x * exp2(FS_SIZE_OCTAVES * sizeS)), FS_DOME_MIN_M);
    // the hull's lift M_U and the rounded underside: the widest section at z_c = base + M_U + semiL, the lower semi-axis semiL, the upper semiU
    float liftM = d2.y * eu * semiH;
    float semiL = d0.w * semiH, semiU = semiH - semiL, zc = baseM + liftM + semiL;
    // FS13 B2 the shoulder cap; FS14 the rim IS the shoulder FS_RIM_CAP_K semiU (twin DensityFieldSlice.Dome)
    float rC = max(d2.z, min(FS_RIM_CAP_K * semiU, d4.z));
    float dm = clamp(e / max(fp.y * d0.x, 1e-9), -2.0 * rC, rC);
    float semiV = z >= zc ? semiU : semiL;
    float xv = 1.0 - dm / rC, hv = (z - zc) / semiV;
    float fr = sqrt(xv * xv + hv * hv);
    float gx = dm < rC ? xv / rC : 0.0, gz = hv / semiV;
    float gn = sqrt(gx * gx + gz * gz);
    float qd = semiH, nh = 0.0, nv = 1.0, rampM = d1.y * semiU;
    if (gn > 1e-12)
    {
        qd = (1.0 - fr) * fr / gn;
        nh = gx / gn;
        nv = gz / gn;
    }
    // the hull: the bare dome inflated by M_U along its normal
    qd += liftM;
    float cNear = 0.0, cFar = 0.0, disp = 0.0, d = 0.0, uFar = 0.0;
    float amp = d2.y * semiH;
    float bn = max(nh * bh + abs(nv) * bvDome, 1e-6);
    d = qd / bn;
    // CHEAP TEST: the erosion only lowers q (d <= 0): q < -bn / 2 gives the near share 0 without a billow fetch; one erosion call site
    // for the near and the far rule
    bool nearLive = beta < 1.0 && !(d < -0.5);
    // FS13 (d) THE INTERIOR TEST (twin DensityFieldSlice.DomeShare): with beta 0 and q - amp DispMaxUnit > bn / 2 + rampM the share is 1 for
    // every erosion: no fetch, disp the mean erosion
    bool interior = !(beta > 0.0) && qd - amp * FieldDispMaxUnitAt(sizeS) > 0.5 * bn + rampM;
    [branch]
    if (interior)
        disp = -amp * eu;
    else if (nearLive || beta > 0.0)
        disp = FieldBillowDisp(type, q, z, baseM, amp, w * FieldFarSoftFactor(type, w), FieldTurretWeight(sizeS), lobe,   // FS15 (1b)
            beta > 0.0 ? -1e30 : -(qd + 0.5 * bn));   // FS17 (3) the exact early out for the near rule alone (the far share reuses disp)
    [branch]
    if (nearLive)
    {
        d = (qd + disp) / bn;
        cNear = FieldRimShare(qd + disp, rampM, bn);
    }
    [branch]
    if (beta > 0.0)
    {
        // the far share (twin DensityFieldSlice.FarShare): the bare dome moved by the hull's lift, the erosion and the rim ramp's middle
        float v = FsFootVarianceSafe(lodF);
        // the near dome's body (FS10 (1): the FS8 height law, no relief inset) moved by the hull's lift, the erosion and the rim ramp's middle
        float zcF = zc;
        float dispH = disp + (liftM - 0.5 * d1.y * semiU);
        float sU = max(semiU + dispH, 0.0), sL = max(semiL + dispH, 0.0);
        // FS8 (3) the step's slab [z - h, z + h], h = max(stepV, bvDome) / 2: the mean share over the slab, the body's overlap times the
        // section share's two-point Gauss mean over it (twin DensityFieldSlice.FarShare / SectionShare)
        float hS = 0.5 * max(stepV, bvDome);
        float lo = max(z - hS, zcF - sL), hi = min(z + hS, zcF + sU);
        [branch]
        if (hi > lo)
        {
            float mid = 0.5 * (lo + hi), half = 0.28867513 * (hi - lo);
            // FS10 (2): both sub-footprint residuals, g's and the modulation's (twin FarShare's mRes)
            float sr = sqrt(max(1.0 - v + FieldModResidual(lodF), FS_RESIDUAL_MIN));
            float gw = fp.x * sqrt(v);
            float s = 0.0;
            [unroll]
            for (int gi = 0; gi < 2; gi++)
            {
                float zg = gi == 0 ? mid - half : mid + half;
                float hvD = zg >= zcF ? (sU > 0.0 ? min((zg - zcF) / sU, 1.0) : 1.0) : (sL > 0.0 ? min((zcF - zg) / sL, 1.0) : 1.0);
                float inset = _FsFootBand.x * d0.x * (rC * (1.0 - sqrt(1.0 - hvD * hvD)) - dispH);
                s += FsPhi((gf - inset - gw) / sr);
            }
            // the slab's union share: the section at the overlap's height nearest z_c (twin FarShare's cUnion)
            float zu = max(lo, min(hi, zcF));
            float hvU = zu >= zcF ? (sU > 0.0 ? min((zu - zcF) / sU, 1.0) : 1.0) : (sL > 0.0 ? min((zcF - zu) / sL, 1.0) : 1.0);
            float insetU = _FsFootBand.x * d0.x * (rC * (1.0 - sqrt(1.0 - hvU * hvU)) - dispH);
            uFar = FsPhi((gf - insetU - gw) / sr);
            cFar = 0.5 * s * (hi - lo) / (2.0 * hS);
        }
        if (!(beta < 1.0)) d = cFar - 0.5;
    }
    float c = cNear + beta * (cFar - cNear);
    // FS8 (3) the slab's union share (twin DensityFieldSlice.SlabUnion) and the body's own chord for L_par (twin BodyHeightM / BodyWidthM)
    g_fsSlabUnion = cNear + beta * (uFar - cNear);
    float dB = disp + (liftM - 0.5 * d1.y * semiU);
    g_fsBodyChord = float2(2.0 * rC, max(max(semiU + dB, 0.0) + max(semiL + dB, 0.0), FS_DOME_MIN_M));
    if (stage)
    {
        g_fsDomeFoot = fp;
        g_fsDomeStage = float4(d, e, qd, disp);
    }
    return c;
}

// ---------------------------------------------------------------- the sample (twin DensityFieldSlice.SampleDome)

// FS11 (d) THE EMPTY CELL'S EXIT (twin FieldWeatherMap.CellExit, DensityFieldSlice.EmptyCellExitM): the along-ray distance before the ray
// can leave the bilinear map cell around xy, its horizontal chart velocity u (the place frame's v.xy) known within eps per axis: per axis
// the side ahead at (1 - f) texel / (u + eps), the side behind at f texel / (eps - u) where eps > u.
#define FS_EMPTY_CLEAR_MAX_M 10000.0      // twin DensityFieldSlice.EmptyClearMaxM
#define FS_EMPTY_EXIT_SCALE_TOL 0.01      // twin DensityFieldSlice.EmptyExitScaleTol
float FieldAxisExit(float behind, float ahead, float u, float eps)
{
    float r = 1e30;
    if (u + eps > 0.0) r = min(r, ahead / (u + eps));
    if (eps - u > 0.0) r = min(r, behind / (eps - u));
    return r;
}

float FieldMapCellExit(float2 xy, float2 u)
{
    float eps = (length(xy) + FS_EMPTY_CLEAR_MAX_M) / _MarchPlaceLat.z + FS_EMPTY_EXIT_SCALE_TOL;
    float2 g = (xy - _FsMapRect.xy) / _FsMapInfo.x - 0.5;
    float2 f = g - floor(g);
    return min(FieldAxisExit(f.x * _FsMapInfo.x, (1.0 - f.x) * _FsMapInfo.x, u.x, eps),
               FieldAxisExit(f.y * _FsMapInfo.x, (1.0 - f.y) * _FsMapInfo.x, u.y, eps));
}

// S0 P20 R4 LEVER (a) THE CELL BAKE'S BODY (kernel CellBake): the gathers of the bilinear cell whose lower-left texel index is i0 (the
// clamp sampler's 2 x 2 at uv = (i0 + 1) / n) and their minima and maxima, the expressions the march evaluated per clear sample before R4.
void FieldCellGather(float2 i0, out float4 cover, out float4 vLo, out float4 vHi, out float2 vDh)
{
    float2 uv = (i0 + 1.0) / _FsMapInfo.yz;
    float4 cu = _FsMap.GatherRed(fs_point_clamp_sampler, uv);
    float4 sc = _FsMap.GatherGreen(fs_point_clamp_sampler, uv);
    cover = float4(max(max(cu.x, cu.y), max(cu.z, cu.w)), max(max(sc.x, sc.y), max(sc.z, sc.w)),
                   min(min(cu.x, cu.y), min(cu.z, cu.w)), min(min(sc.x, sc.y), min(sc.z, sc.w)));
    float4 r0 = _FsVert.GatherRed(fs_point_clamp_sampler, uv), r1 = _FsVert.GatherGreen(fs_point_clamp_sampler, uv);
    float4 r2 = _FsVert.GatherBlue(fs_point_clamp_sampler, uv), r3 = _FsVert.GatherAlpha(fs_point_clamp_sampler, uv);
    vLo = float4(min(min(r0.x, r0.y), min(r0.z, r0.w)), min(min(r1.x, r1.y), min(r1.z, r1.w)),
                 min(min(r2.x, r2.y), min(r2.z, r2.w)), min(min(r3.x, r3.y), min(r3.z, r3.w)));
    vHi = float4(max(max(r0.x, r0.y), max(r0.z, r0.w)), max(max(r1.x, r1.y), max(r1.z, r1.w)),
                 max(max(r2.x, r2.y), max(r2.z, r2.w)), max(max(r3.x, r3.y), max(r3.z, r3.w)));
    float4 e0 = r0 - r2, e1 = r1 - r2;
    vDh = float2(min(min(e0.x, e0.y), min(e0.z, e0.w)), min(min(e1.x, e1.y), min(e1.z, e1.w)));
}

// The bake's texel of the cell around the sample's texel coordinate floor i0 (clamped: beyond the map the clamp sampler's gathers repeat the
// border cells, index 0 and n).
int3 FieldCellIndex(float2 i0)
{
    return int3(clamp(i0 + 1.0, 0.0, _FsMapInfo.yz), 0);
}

// S0 P20 R4 LEVER (b) THE SLABS FIRST (twin DensityFieldSlice.SampleDome, SlabSkipOn): a march query (clearWanted) evaluates the clear
// distance's slabs [lo, hi] of the types in the map cell BEFORE the density: the real interval that can hold the type's material anywhere in
// the cell (the layer test's band at the largest footprint of the clear distance, the dome ceiling of the cell's covers, the vertical map's
// cell ranges through TtMaterialBound), the bound the clear ball already rests on. A sample outside every slab has no density (the ball's
// premise at its own centre, at its own footprint and step), so its density work (FieldMap, FieldVert, FieldAdvQ, FieldDomeShare) is skipped
// and its clear distance comes from the same slabs; inside a slab the density runs as before and a clear result reuses the slabs. The slabs
// come first only after a clear march query of the ray (g_fsPrevClear; inside cloud the order before R4). The sample positions, densities
// and clear distances are the product's by construction in either order; taps, the fill and the probes without a clear distance keep the old
// order.
float4 FieldSampleDome(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
    clearM = 0.0;
    float4 m = 0.0;
    float keep = _FsMeasure.y > 0.5 ? 0.0 : 1.0;
    float w = max(max(wF, 0.25 * delta), 1e-6);
    float wv = min(wF, _FqVertical.x);
    FqResult qr;
    qr.count = 0;
    qr.p0 = (FqPart)0;
    qr.p1 = (FqPart)0;
    bool staged = false;
    float2 bound = 0.0, boundLo = 0.0;
    float edge = 0.0;
    // the dome N's vertical overlap length (nested sections; twin DensityFieldSlice.OverlapLengthM); 0 = the march's global L_v
    g_fsLv = _FsBillowInfo.w > 0.0 ? _FsBillowInfo.w : _MarchOverlap.x;
    [branch]
    if (clearWanted)
    {
        float2 g = (p.xy - _FsMapRect.xy) / _FsMapInfo.x - 0.5;
        float2 i0 = floor(g);
        // lever (a): the cell's cover range from the bake (the gathers' values)
        float4 cc = _FsCellMap.Load(FieldCellIndex(i0));
        bound = cc.xy * keep;
        boundLo = cc.zw * keep;
        float2 fr = g - i0;
        edge = _FsMapInfo.x * min(min(fr.x, 1.0 - fr.x), min(fr.y, 1.0 - fr.y));
    }
    else
    {
        m = FieldMap(p.xy);
        m.xy *= keep;
        bound = float2(m.x, m.y);
        boundLo = bound;
    }
    // FS10 (3) EARLY-OUT: no genus in the cell (every gathered cover 0): no genus loop runs (no cloud; the clear distance below is the ray's
    // exit from the cell (FS11 (d))); twin DensityFieldSlice.SampleDome's early return. A type with cover in the cell is "bound" (nTypes > 0).
    int nTypes = max(bound.x, bound.y) > 0.0 ? FS_TYPES : 0;
    bool vertOn = _FsVertInfo.x > 0.5;
    // lever (b): the clear distance's slabs before the density (the expressions of the clear block before R4)
    float clear = 1e30;
    float topMax = -1e30;   // the highest real material top of the cell's types (the lifted cell step)
    // THE ORDER (a scheduling choice: either order gives the same values): the slabs first only after a clear march query of this ray
    // (g_fsPrevClear), where a skip is likely; inside cloud the density first and the slabs only on a clear result, as before R4, so a run
    // of cloudy samples pays nothing for the lever. One call site each: phase 0 the slabs first, 1 the density, 2 the slabs after a clear
    // result.
    bool slabsFirst = clearWanted && nTypes > 0 && g_fsPrevClear;
    bool skip = false;
    float4 s = 0.0;
    [loop]
    for (int ph = slabsFirst ? 0 : 1; ph < 3; ph++)
    {
    [branch]
    if (ph != 1)
    {
        // per type in the cell: the vertical distance to its slab [lo, top], top = min(TopM + band / 2, the dome ceiling of the cell's covers
        // at the largest footprint a march sample inside the clear distance can have, w + dw/dt x the cap), band the layer test's at that
        // footprint; outside the slab the ball is clear of the genus (twin DensityFieldSlice.SampleDome)
        float stepV = delta * abs(v.z);
        float wHi = w + MarchFootprint(1.0) * _FsClear.y;
        // P17: the vertical map's ranges over the map cell (the four texels; twin FieldVerticalMap.CellRange; lever (a): from the bake): the
        // type-frame slab is carried to the real interval that holds it anywhere in the cell (TtSlabBound; twin FieldVerticalMap.RealSlab)
        float4 vLo = 0.0, vHi = 0.0;
        float2 vDh = 0.0;   // per type the cell minimum of (delta_t - h_eff) (twin FieldVerticalMap.CellRange's dhMin)
        [branch]
        if (vertOn)
        {
            int3 ci = FieldCellIndex(floor((p.xy - _FsMapRect.xy) / _FsMapInfo.x - 0.5));
            vLo = _FsCellVLo.Load(ci);
            vHi = _FsCellVHi.Load(ci);
            vDh = _FsCellVDh.Load(ci);
        }
        [loop]
        for (int ct = 0; ct < nTypes; ct++)
        {
            float cb = ct == 0 ? bound.x : bound.y;
            if (cb > 0.0)
            {
                float4 lay = _FsLayer[ct];
                float bv = max(_FsDome[ct * FS_DOME_ROWS + 2].z, _FsFootBand.y * stepV);
                float bl = max(bv, _FsFootBand.z * wHi * length(v.xy));
                float lo = lay.x - FS_LUMP_CLAMP * _FsDome[ct * FS_DOME_ROWS + 2].x - 0.5 * bl;
                // P17 fix round: the lifted cell step's top (twin DensityFieldSlice.SampleDome): the layer top without the dome ceiling, its
                // band at the footprint after FS_EMPTY_CLEAR_MAX_M, carried to the cell's real material top
                [branch]
                if (vertOn)
                {
                    float blL = max(bv, _FsFootBand.z * (w + MarchFootprint(1.0) * FS_EMPTY_CLEAR_MAX_M) * length(v.xy));
                    float2 rsL = TtMaterialBound(lo, lay.y + 0.5 * blL, ct == 0 ? vLo.x : vLo.y, ct == 0 ? vHi.x : vHi.y, vLo.z, vHi.z, vLo.w, vHi.w,
                                                 ct == 0 ? vDh.x : vDh.y, _FsVertInfo.y);
                    topMax = max(topMax, rsL.y);
                }
                // _FsMeasure.w = 1: the ceiling off (FS9 diagnosis cell recon_9_ceiloff; 0 in the product)
                float hi = _FsMeasure.w > 0.5 ? lay.y + 0.5 * bl
                    : min(lay.y + 0.5 * bl, FieldDomeCeiling(ct, ct == 0 ? boundLo.x : boundLo.y, cb, wHi, stepV, length(v.xy)));
                if (vertOn)
                {
                    float2 rs = TtMaterialBound(lo, hi, ct == 0 ? vLo.x : vLo.y, ct == 0 ? vHi.x : vHi.y, vLo.z, vHi.z, vLo.w, vHi.w,
                                                ct == 0 ? vDh.x : vDh.y, _FsVertInfo.y);
                    lo = rs.x;
                    hi = rs.y;
                }
                clear = min(clear, max(p.z < lo ? lo - p.z : (p.z > hi ? p.z - hi : 0.0), 0.0));
            }
        }
        if (ph == 2) break;
        // outside every slab of the cell's types (clear > 0): no density, the density work is skipped
        skip = clear > 0.0;
#if defined(MARCH_WORK_COUNT)
        if (skip) g_workSkipped += 1.0;
#endif
    }
    else
    {
    [branch]
    if (nTypes > 0 && !skip)
    {
    if (clearWanted)
    {
        m = FieldMap(p.xy);
        m.xy *= keep;
    }
    // S0 P17 THE VERTICAL MAP (twin DensityFieldSlice.SampleDome / FieldVerticalMap): the type frame height = TtInverse(p.z) - delta_t, read
    // bilinearly at the sample; below the real ground no density. Off (_FsVertInfo.x 0): p.z, the ground _FqVertical.y.
    float4 vm = FieldVert(p.xy);
    bool rock = vertOn && TtRock(p.z, vm.z, vm.w);
    float zEff = vertOn ? TtInverse(p.z, vm.z, vm.w, _FsVertInfo.y) : p.z;
    // a real loop over the genera: one inlined copy of FieldDomeShare per call site instead of FS_TYPES (about two thirds of the compiled
    // slots and half the compile time; the _FsDome / _FsLayer reads become indexed)
    [loop]
    for (int type = 0; type < nTypes; type++)
    {
        float cover = type == 0 ? m.x : m.y;
        float cb = type == 0 ? bound.x : bound.y;
        if (cb > 0.0)
        {
            float4 lay = _FsLayer[type];
            float stepV = delta * abs(v.z);
            float bv = max(_FsDome[type * FS_DOME_ROWS + 2].z, _FsFootBand.y * stepV);
            // the layer test's band: the dome's bvDome (twin DensityFieldSlice.LayerBandM)
            float bl = max(bv, _FsFootBand.z * w * length(v.xy));
            float lo = lay.x - FS_LUMP_CLAMP * _FsDome[type * FS_DOME_ROWS + 2].x - 0.5 * bl, hi = lay.y + 0.5 * bl;
            // P17: the type frame's height and ground
            float dT = type == 0 ? vm.x : vm.y;
            float zT = vertOn ? zEff - dT : p.z;
            float groundT = vertOn ? vm.z - dT : _FqVertical.y;
            [branch]
            if (cover > 0.0 && !rock)
            {
                // FS19 (1) the advected position without the displacement: q = p + warp(p - D_warp); the displacement enters every read as
                // its reduced phase (_FsAdv), never as wind x time (twin DensityFieldSlice.SampleDome)
                float2 q = FieldAdvQ(type, p.xy);
                bool stage = !staged;
                float c = FieldDomeShare(type, cover, q, zT, w, stepV, length(v.xy), stage);
                if (stage && zT >= lo && zT <= hi)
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
                    part.kIn = lay.z * FieldQueryVerticalFraction(zT, g_fsDomeBase - 0.5 * bv, lay.y + 0.5 * bv, wv, groundT);
                    part.r = 0.0;
                    // FS8 (3): the body's own chord (twin DensityFieldSlice.BodyChordM)
                    float hh = length(v.xy);
                    float2 ab = float2(hh / g_fsBodyChord.x, v.z / g_fsBodyChord.y);
                    part.lPar = min(rsqrt(max(dot(ab, ab), 1e-12)), FieldSlabChord(c, g_fsSlabUnion, delta));
                    if (qr.count == 0) qr.p0 = part;
                    else qr.p1 = part;
                    qr.count += 1;
                }
            }
        }
    }
    }
    s = FieldQueryCombine(qr, 0.0, 0.0);
    // the slabs are still needed only after a clear result of a march query that did not evaluate them first
    if (slabsFirst || !(clearWanted && nTypes > 0 && !(s.x > 0.0))) break;
    }
    }
    // the next march query of this ray takes the slabs first when this one was clear (taps and the fill leave the order alone)
    if (clearWanted) g_fsPrevClear = !(s.x > 0.0);
    // a type with cover in the cell (FS10 (3): nTypes > 0 exactly when one is)
    bool anyBound = nTypes > 0;
    if (clearWanted && !(s.x > 0.0))
    {
        // the clear distance from the slabs evaluated above (lever (b))
        float r = 0.0;
        if (anyBound) r = min(clear, edge);
        else r = FieldMapCellExit(p.xy, v.xy);   // FS11 (d): an empty cell, clear to the ray's exit from it
        clearM = (r >= 0.0 && r < 1e29) ? min(r, anyBound ? _FsClear.y : FS_EMPTY_CLEAR_MAX_M) : 0.0;
        // S0 P17 fix round (P17-CHECK C1): above the flat shell top + the dilated lift (only in a segment the lift tiles extended; 0 inside
        // the flat shell, so sea rays march as before; twin DensityFieldSlice.LiftStepM)
        [branch]
        if (vertOn && _FsLiftInfo.w > 0.0)
        {
            float shellTop = _MarchShellR.x - _MarchShellR.z;
            // the lift holds the band at BandM; the footprint's band (at the footprint after FS_EMPTY_CLEAR_MAX_M) on top (twin LiftStepM)
            float top = shellTop + FieldLiftAt(p.xy) + 0.5 * _FsFootBand.z * (w + MarchFootprint(1.0) * FS_EMPTY_CLEAR_MAX_M) * length(v.xy);
            // a ball (direction-free; the dilation holds within one tile): the height above that top and one tile
            if (p.z > shellTop && p.z > top)
                clearM = max(clearM, min(min(p.z - top, 0.5 * _FsLiftInfo.x), FS_EMPTY_CLEAR_MAX_M));
            // above the cell's material (twin DensityFieldSlice.SampleDome's lifted cell step), a ball: the height above the cell's highest
            // material top (no dome ceiling, the band at the footprint after FS_EMPTY_CLEAR_MAX_M) and the distance to the cell's nearest edge
            if (anyBound && p.z > shellTop && p.z > topMax)
            {
                float rc = min(min(p.z - topMax, edge), FS_EMPTY_CLEAR_MAX_M);
                if (rc > _FsClear.y) clearM = max(clearM, rc);
            }
        }
    }
    return s;
}

#endif // REDEFINITION_CLOUD_FIELD_DOME_INCLUDED
