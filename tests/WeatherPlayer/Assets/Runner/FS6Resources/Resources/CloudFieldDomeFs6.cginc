// FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudFieldDome.cginc
// as of 2026-12-06 (the FS6 product state at the FS6 freeze, before FS7 changes the product); changed: the include guard and this header.
// Included by CloudDensityFieldFs6.cginc. CPU twin: Runner/FS6/Fs6DensityFieldSlice.cs, Fs6FootprintField.cs, Fs6BillowVolume.cs. FS7
// changes the product code; the product shader is the unity file.
//
// S0 FS6 (8) THE DOME N (S0-PLAN FS6 items 8a-8d; LOOK-1121-STUDY 2-4, the owner-approved 11-19 body reimplemented in the one field; own
// code). Included by CloudDensityField.cginc before FieldSample. CPU twin: src/Atmospheres/DensityField/DensityFieldSlice.cs (SampleN6,
// ShareN6, Dome, DistanceN6, BillowDisp), FootprintField.cs (Read, NormalQuantile), BillowVolume.cs (the volume). Same arithmetic in float.
//
// Per type with cover f > 0 at the advected, warped position q, height z, horizontal footprint w = max(w_F, delta / 4), the step's
// vertical extent stepV = delta |v_z|, the vertical filter w_v = min(w_F, _FqVertical.x):
//   bands bh = max(BandM, w), bv = max(BandM, 0.5 stepV); the layer test before any fetch;
//   FOOTPRINT (8a): _FsFoot (RGBA16 UNorm: g, |grad g|, cluster, lump) at p_f = R(RotF) q FootScale + offset, lod log2(1 + w FootScale /
//     texel) (Schneider 2023's distance mip), read through the stochastic tiling (3 vertices, variance-preserving blend), g / sqrt(V(lod));
//     cloud where g < g_f = Phi^-1(f) (Giles 2011 erfinv): cover = f by construction at every lod (re-synthesised N(0, 1) mips);
//   DOME (8b): base = BaseM + BaseLumpM clamp(a); e = g_f - g; topF from e and the cluster lift; semiH = topF TopFill H; rC = Aspect semiH;
//     u = e / (Gm rC) (Gm the level-0 mean slope); xv = 1 - min(u, 1); hv = max(z - base, 0) / semiH; F = sqrt(xv^2 + hv^2);
//     q = (1 - F) / |grad F| with d xv / dx = -G / (Gm rC) (G local: the wall is metric), d hv / dz = 1 / semiH; (nh, nv) the unit normal;
//   CHEAP TEST (6+): D at the largest billow displacement < -1/2 -> 0, no billow fetch;
//   LOBES (8c): d = BillowAmp axis (w0 (b0 - 1/2) + 0.37 w1 s F1 + 0.137 w2 s F2) from _FsBillow (RGBA8 3D: billow, cavity, curl) at 1 /
//     0.37 / 0.137 of the period (lod log2(1 + w / voxel), w_k fades a read out; the curl offsets the fine reads x CurlM (1 - z_rel); s = -1
//     below WispHeight rising to +1: the inverted wispy base, Schneider 2017);
//   SURFACE (8d): D = min((q + d) / (nh bh + nv bv), min(z - base, TopM - z) / bv); share = saturate(D + 1/2); c = share^p.
// Part: c_vol = c, k_in = kappa x the vertical fraction of [base - bv / 2, TopM + bv / 2] over w_v, r = 0, L_par the type's chord.

#ifndef REDEFINITION_CLOUD_FIELD_DOME_FS6_INCLUDED
#define REDEFINITION_CLOUD_FIELD_DOME_FS6_INCLUDED

Texture2D<float4> _FsFoot;           // FS6 (8a): R g (normal score in [-GRange, GRange]), G |grad g| / GradMax, B cluster, A lump (RGBA16 UNorm)
Texture3D<float4> _FsBillow;         // FS6 (8c): R billow rank, G cavity, BA curl (RGBA8 UNorm, box mips)
float4 _FsFootInfo;                  // x 1 / period (m), y texel (m), z tiling grid (m), w GRange
float4 _FsFootInfo2;                 // x GradMax (per m), y top lod, z cos RotF, w sin RotF
float4 _FsFootInfo3;                 // x mean slope of level 0 GMean0 (per m), y vertical band per step extent (VStepFactor), z horizontal
                                     // band per footprint (BandFootFactor), w footprint lod factor (FootLodK)
float4 _FsFootVar[6];                // [0..2] sampled variance of the R read per level (12 levels in xyzw), [3..5] covariance of consecutive levels
float4 _FsBillowInfo;                // x period (m), y levels, z size (voxels), w the dome N's vertical overlap length (m; 0 = global)
float4 _FsDome[FS_TYPES * 4];        // per type: [0] FootScale, offset x, offset y, Aspect; [1] TopLo, TopE0, TopGain, TopFill;
                                     // [2] BaseLumpM, BillowAmp, BandM, EdgePower; [3] CurlM, WispHeight, 0, 0

#define FS_FOOT_GRID_SEED 0x46504744u
#define FS_LUMP_CLAMP 2.5
#define FS_BILLOW_BOUND_UNIT 0.7535

// stages of the last FieldShareN6 of the first type in its layer band (Probe export / StageDump)
static float4 g_fsN6Foot;            // the footprint read (g normalised, G, c, a)
static float4 g_fsN6Stage;           // D, excess e, sh, d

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
    float top = _FsFootInfo2.y;
    if (!(lod > 0.0)) return FsFootNode(0);
    if (lod >= top) return FsFootNode((int)top);
    int i = (int)floor(lod);
    float f = lod - i, g = 1.0 - f;
    return g * g * FsFootNode(i) + f * f * FsFootNode(i + 1) + 2.0 * f * g * FsFootNode(12 + i);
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
            float gk = r.y * _FsFootInfo2.x;
            g += wk * (r.x - 0.5) * (2.0 * _FsFootInfo.w);
            g2 += wk * wk * gk * gk;
            c += wk * (r.z - 0.5) * (2.0 * _FsFootInfo.w);
            a += wk * (r.w - 0.5) * (2.0 * _FsFootInfo.w);
        }
    }
    return float4(g * rsqrt(FsFootVariance(lod)), sqrt(g2), c, a);
}

float FieldFootLod(int type, float w)
{
    return log2(1.0 + _FsFootInfo3.w * max(w, 0.0) * _FsDome[type * 4].x / _FsFootInfo.y);
}

// ---------------------------------------------------------------- the billows (twin DensityFieldSlice.BillowDisp)

static const float FS_BILLOW_SCALE[3] = { 1.0, 0.37, 0.137 };
static const float FS_BILLOW_ROT[3] = { 17.9, 73.1, 131.7 };
static const float FS_BILLOW_OFF[3] = { 0.0, 0.31, 0.71 };

float FieldBillowLod(int k, float w)
{
    float voxel = _FsBillowInfo.x * FS_BILLOW_SCALE[k] / _FsBillowInfo.z;
    return log2(1.0 + max(w, 0.0) / voxel);
}

float FieldBillowWeight(float lod)
{
    return saturate(_FsBillowInfo.y - 2.0 - lod);
}

float FieldBillowDisp(int type, float2 q, float z, float baseM, float axis, float w)
{
    float4 d0 = _FsDome[type * 4], d1 = _FsDome[type * 4 + 1], d2 = _FsDome[type * 4 + 2], d3 = _FsDome[type * 4 + 3];
    float4 lay = _FsLayer[type];
    float zr = saturate((z - baseM) / (lay.y - lay.x));
    float sum = 0.0;
    float2 curl = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float lod = FieldBillowLod(k, w), wk = FieldBillowWeight(lod);
        [branch]
        if (wk > 0.0)
        {
            float ang = radians(FS_BILLOW_ROT[k]);
            float2 r = FieldRot(q, cos(ang), sin(ang));
            float per = _FsBillowInfo.x * FS_BILLOW_SCALE[k];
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
    return d2.y * axis * sum;
}

// ---------------------------------------------------------------- the share of one type (twin DensityFieldSlice.ShareN6)

// D: the dome's q moved by the billows over the footprint box projected on the normal (nh bh + nv bv); the base plane and the layer top
// over bv (twin DensityFieldSlice.DistanceN6).
float FieldDistanceN6(float q, float nh, float nv, float z, float baseM, float layerTop, float disp, float bh, float bv)
{
    float dome = (q + disp) / max(nh * bh + nv * bv, 1e-6);
    return min(dome, min(z - baseM, layerTop - z) / bv);
}

static float g_fsN6Base;             // the region's base of the last FieldShareN6 (k_in's vertical fraction)

// stepV: the vertical extent of the step the sample stands for (delta |v_z|).
float FieldShareN6(int type, float cover, float2 q, float z, float w, float stepV, bool stage)
{
    float4 d0 = _FsDome[type * 4], d1 = _FsDome[type * 4 + 1], d2 = _FsDome[type * 4 + 2];
    float4 lay = _FsLayer[type];
    float bh = max(d2.z, _FsFootInfo3.z * w), bv = max(d2.z, _FsFootInfo3.y * stepV);
    if (z < lay.x - FS_LUMP_CLAMP * d2.x - 0.5 * bv || z > lay.y + 0.5 * bv) return 0.0;
    float2 pf = FieldRot(q, _FsFootInfo2.z, _FsFootInfo2.w) * d0.x + d0.yz;
    float lodF = FieldFootLod(type, w);
    float4 fp = FieldFootRead(pf, lodF);
    // the dome (twin DensityFieldSlice.Dome)
    float H = lay.y - lay.x;
    float baseM = lay.x + d2.x * clamp(fp.w, -FS_LUMP_CLAMP, FS_LUMP_CLAMP);
    g_fsN6Base = baseM;
    float e = FsNormalQuantile(cover) - fp.x;
    float gm = _FsFootInfo3.x * d0.x;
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
    float bound = d2.y * axis * (0.5 * FieldBillowWeight(FieldBillowLod(0, w)) + 0.5 * FS_BILLOW_SCALE[1] * FieldBillowWeight(FieldBillowLod(1, w))
                                 + 0.5 * FS_BILLOW_SCALE[2] * FieldBillowWeight(FieldBillowLod(2, w)));
    float dMax = FieldDistanceN6(qd, nh, nv, z, baseM, lay.y, bound, bh, bv);
    float disp = 0.0, d = dMax;
    // CHEAP TEST (6+): no billow fetch where even the largest displacement cannot reach the band
    [branch]
    if (!(dMax < -0.5))
    {
        disp = FieldBillowDisp(type, q, z, baseM, axis, w);
        d = FieldDistanceN6(qd, nh, nv, z, baseM, lay.y, disp, bh, bv);
    }
    if (stage)
    {
        g_fsN6Foot = fp;
        g_fsN6Stage = float4(d, e, qd, disp);
    }
    float share = saturate(d + 0.5);
    float pw = d2.w + (1.0 - d2.w) * saturate(log2(max(w, 1e-6) / d2.z));
    return share > 0.0 ? pow(share, pw) : 0.0;
}

// ---------------------------------------------------------------- the sample (twin DensityFieldSlice.SampleN6)

float4 FieldSampleN6(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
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
    float clear = 1e30;
    bool anyBound = false, staged = false;
    float2 bound = float2(m.x, m.y);
    float edge = 0.0;
    // the dome N's vertical overlap length (nested sections; twin DensityFieldSlice.UnionLvN6M); 0 = the march's global L_v
    g_fsLv = _FsBillowInfo.w > 0.0 ? _FsBillowInfo.w : _MarchOverlap.x;
    if (clearWanted)
    {
        float2 g = (p.xy - _FsMapRect.xy) / _FsMapInfo.x - 0.5;
        float2 i0 = floor(g);
        float2 uv = (i0 + 1.0) / _FsMapInfo.yz;
        float4 cu = _FsMap.GatherRed(fs_point_clamp_sampler, uv);
        float4 sc = _FsMap.GatherGreen(fs_point_clamp_sampler, uv);
        bound = float2(max(max(cu.x, cu.y), max(cu.z, cu.w)), max(max(sc.x, sc.y), max(sc.z, sc.w))) * keep;
        float2 fr = g - i0;
        edge = _FsMapInfo.x * min(min(fr.x, 1.0 - fr.x), min(fr.y, 1.0 - fr.y));
    }
    [unroll]
    for (int type = 0; type < FS_TYPES; type++)
    {
        float cover = type == 0 ? m.x : m.y;
        float cb = type == 0 ? bound.x : bound.y;
        if (cb > 0.0)
        {
            anyBound = true;
            float4 lay = _FsLayer[type];
            float stepV = delta * abs(v.z);
            float bv = max(_FsDome[type * 4 + 2].z, _FsFootInfo3.y * stepV);
            float lo = lay.x - FS_LUMP_CLAMP * _FsDome[type * 4 + 2].x - 0.5 * bv, hi = lay.y + 0.5 * bv;
            clear = min(clear, max(p.z < lo ? lo - p.z : (p.z > hi ? p.z - hi : 0.0), 0.0));
            [branch]
            if (cover > 0.0)
            {
                float2 adv = p.xy - _FsWind[type].xy;
                float4 wm = FieldMap(adv);
                float2 q = adv + (wm.zw * 2.0 - 1.0) * _FsMapInfo.w;
                bool stage = !staged;
                float c = FieldShareN6(type, cover, q, p.z, w, stepV, stage);
                if (stage && p.z >= lo && p.z <= hi)
                {
                    g_fsStage = float4(g_fsN6Stage.x, g_fsN6Stage.y, q);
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
                    part.kIn = lay.z * FieldQueryVerticalFraction(p.z, g_fsN6Base - 0.5 * bv, lay.y + 0.5 * bv, wv, _FqVertical.y);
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
        float r = 0.0;
        if (anyBound) r = _FsClear.z > 0.5 ? min(clear, edge) : 0.0;
        else if (_FsClear.w > 0.5) r = edge / max(length(v.xy), 1e-3);
        clearM = (r >= 0.0 && r < 1e29) ? min(r, _FsClear.y) : 0.0;
    }
    return s;
}

#endif // REDEFINITION_CLOUD_FIELD_DOME_FS6_INCLUDED
