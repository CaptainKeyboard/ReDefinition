// THE I1 SHARED FUNCTIONS, HLSL TWINS (P2-v4 6 I1 "Shared functions (CPU and HLSL twins, parity-tested): W(z); the terrain transform; the
// overlap rule"; S0-PLAN P17). CPU twins (same operations in the same order, float): src/Atmospheres/WeatherState/TerrainTransform.cs,
// WindProfile.cs, OverlapRule.cs; their double references and the parity tests in tests/ReDefinition.Tests/Atmospheres/WeatherState/.
// The GPU may fuse multiply-adds and its exp/log differ in the last bits, so GPU and twin agree to float rounding, not bit for bit.

#ifndef REDEFINITION_I1_SHARED_INCLUDED
#define REDEFINITION_I1_SHARED_INCLUDED

#include "CoverageMarch.cginc"   // CoverageMarchOverlapAlpha, COVERAGE_MARCH_FOLD_ALPHA

// ---------------------------------------------------------------- the terrain transform (twin TerrainTransform)
// z_real = z_eff + (h_real - h_eff) b(z_eff - h_eff), b(d) = max(0, 1 - d / H_b); dlt = h_real - h_eff. Inside rock: z_real < h_eff + dlt.

#define TT_MIN_BLEND_DEPTH_M 1.0         // twin TerrainTransform.MinBlendDepthM

float TtForward(float zEff, float hEff, float dlt, float hb)
{
    float h = max(hb, TT_MIN_BLEND_DEPTH_M);
    return zEff + dlt * max(0.0, 1.0 - (zEff - hEff) / h);
}

// The effective height of a real height in air (the band's linear piece below h_eff + H_b, the identity above; unique on air, see the twin).
float TtInverse(float zReal, float hEff, float dlt, float hb)
{
    if (dlt == 0.0) return zReal;
    float h = max(hb, TT_MIN_BLEND_DEPTH_M);
    float zb = hEff + h;
    if (zReal >= zb) return zReal;
    float s = 1.0 - dlt / h;
    if (!(s > 0.0)) return zReal;
    return hEff + (zReal - (hEff + dlt)) / s;
}

bool TtRock(float zReal, float hEff, float dlt)
{
    return zReal < hEff + dlt;
}

// The real interval of the effective slab [lo + d_t, hi + d_t] over a cell with d_t in [d0, d1], h_eff in [h0, h1], dlt in [dl0, dl1]
// (twin TerrainTransform.SlabBound).
float2 TtSlabBound(float lo, float hi, float d0, float d1, float h0, float h1, float dl0, float dl1, float hb)
{
    float h = max(hb, TT_MIN_BLEND_DEPTH_M);
    float eLo = lo + d0, eHi = hi + d1;
    float bHi = max(0.0, 1.0 - (eLo - h1) / h);
    float bLo = max(0.0, 1.0 - (eHi - h0) / h);
    float a = dl0 * bLo, b = dl0 * bHi, c = dl1 * bLo, d = dl1 * bHi;
    return float2(eLo + min(min(a, b), min(c, d)), eHi + max(max(a, b), max(c, d)));
}

// The same for cloud material (no rock points; twin TerrainTransform.MaterialBound): the top through the band's increasing part,
// dh0 the cell minimum of the per-texel (delta_t - h_eff).
float2 TtMaterialBound(float lo, float hi, float d0, float d1, float h0, float h1, float dl0, float dl1, float dh0, float hb)
{
    float2 r = TtSlabBound(lo, hi, d0, d1, h0, h1, dl0, dl1, hb);
    float h = max(hb, TT_MIN_BLEND_DEPTH_M);
    r.y = min(r.y, hi + d1 + max(0.0, dl1) * max(0.0, 1.0 - (hi + dh0) / h));
    return r;
}

// ---------------------------------------------------------------- W(z) (twin WindProfile.At)
// z above the texel's h_eff (m, body); zl the four level heights; u, v the four winds (m/s); z0 the roughness length. Log layer below level
// 0, the vector linear in ln z between levels 0 and 1 (Ekman turning), linear in z above (thermal wind), level 3's wind above level 3.

float2 WindAt(float z, float4 zl, float4 u, float4 v, float z0)
{
    if (!(z > z0)) return float2(0.0, 0.0);
    if (z < zl.x)
    {
        float f = log(z / z0) / log(zl.x / z0);
        return float2(u.x * f, v.x * f);
    }
    if (z < zl.y)
    {
        float t = log(z / zl.x) / log(zl.y / zl.x);
        return float2(u.x + (u.y - u.x) * t, v.x + (v.y - v.x) * t);
    }
    if (z < zl.z)
    {
        float t = (z - zl.y) / (zl.z - zl.y);
        return float2(u.y + (u.z - u.y) * t, v.y + (v.z - v.y) * t);
    }
    if (z < zl.w)
    {
        float t = (z - zl.z) / (zl.w - zl.z);
        return float2(u.z + (u.w - u.z) * t, v.z + (v.w - v.z) * t);
    }
    return float2(u.w, v.w);
}

// ---------------------------------------------------------------- the overlap rule (twin OverlapRule.TotalCover)
// Exponential-random union of up to I1_MAX_LAYERS genera (amount, base, top; body m) with the decorrelation length lv: sorted by (base,
// index), O = alpha min(C, c) + (1 - alpha) C c, alpha = exp(-gap / L_v), fold when alpha < COVERAGE_MARCH_FOLD_ALPHA.

#define I1_MAX_LAYERS 10

float I1TotalCover(float amount[I1_MAX_LAYERS], float baseM[I1_MAX_LAYERS], float topM[I1_MAX_LAYERS], float lv)
{
    // the order by (base, index) of the layers with cover as RANKS (no data-dependent loop; twin OverlapRule.TotalCover):
    // rank i = the covered layers j with base_j < base_i, or base_j == base_i and j < i
    int order[I1_MAX_LAYERS] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    int m = 0;
    [unroll]
    for (int i = 0; i < I1_MAX_LAYERS; i++)
    {
        if (!(amount[i] > 0.0)) continue;
        int r = 0;
        [unroll]
        for (int j = 0; j < I1_MAX_LAYERS; j++)
            r += (amount[j] > 0.0 && (baseM[j] < baseM[i] || (baseM[j] == baseM[i] && j < i))) ? 1 : 0;
        order[r] = i;
        m++;
    }
    float clearFolded = 1.0, c = 0.0;
    [loop]
    for (int k = 0; k < m; k++)
    {
        int i = order[k];
        float ci = saturate(amount[i]);
        // (the index max(k - 1, 0): HLSL evaluates both sides of ?:)
        float a = k == 0 ? 1.0 : CoverageMarchOverlapAlpha(max(0.0, baseM[i] - topM[order[max(k - 1, 0)]]), lv, 0.0, 1.0);
        float oMax = min(c, ci), oRand = c * ci;
        float o = a * oMax + (1.0 - a) * oRand;
        c = saturate(c + ci - o);
        if (a < COVERAGE_MARCH_FOLD_ALPHA)
        {
            clearFolded *= 1.0 - c;
            c = 0.0;
        }
    }
    return 1.0 - clearFolded * (1.0 - c);
}

// a level layer of the genera g0, g1, g2 (g2 == g1: two genera); twin OverlapRule.Level
void I1Level(float amount[I1_MAX_LAYERS], float baseM[I1_MAX_LAYERS], float topM[I1_MAX_LAYERS], int g0, int g1, int g2, out float a, out float b, out float t)
{
    a = 0.0;
    b = 3.0e38;
    t = -3.0e38;
    int g[3] = { g0, g1, g2 };
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        if (k == 2 && g2 == g1) continue;
        int i = g[k];
        if (!(amount[i] > 0.0)) continue;
        a += amount[i];
        b = min(b, baseM[i]);
        t = max(t, topM[i]);
    }
    a = min(1.0, a);
    if (!(a > 0.0)) { b = 0.0; t = 0.0; }
}

// THE TOTAL COVER OF AN I1 TEXEL from its ten genus amounts (P20a R2; twin OverlapRule.ColumnCover): level layers low = St + Sc, mid =
// Ac + As, high = Ci + Cc + Cs; S = Ns + (1 - Ns) I1TotalCover(low / (1 - Ns), mid / (1 - Ns), high); total = 1 - (1 - Cb)(1 - Cu)(1 - S).
// Genus order Ci 0 Cc 1 Cs 2 Ac 3 As 4 Ns 5 Sc 6 St 7 Cu 8 Cb 9.
float I1ColumnCover(float amount[I1_MAX_LAYERS], float baseM[I1_MAX_LAYERS], float topM[I1_MAX_LAYERS], float lv)
{
    float la[I1_MAX_LAYERS] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    float lb[I1_MAX_LAYERS] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    float lt[I1_MAX_LAYERS] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    float a, b, t;
    I1Level(amount, baseM, topM, 7, 6, 6, a, b, t); la[0] = a; lb[0] = b; lt[0] = t;
    I1Level(amount, baseM, topM, 3, 4, 4, a, b, t); la[1] = a; lb[1] = b; lt[1] = t;
    I1Level(amount, baseM, topM, 0, 1, 2, a, b, t); la[2] = a; lb[2] = b; lt[2] = t;
    float ns = saturate(amount[5]);
    float outside = 1.0 - ns;
    la[0] = outside > 1e-6 ? min(1.0, la[0] / outside) : 0.0;
    la[1] = outside > 1e-6 ? min(1.0, la[1] / outside) : 0.0;
    float s = ns + outside * I1TotalCover(la, lb, lt, lv);
    return 1.0 - (1.0 - saturate(amount[9])) * (1.0 - saturate(amount[8])) * (1.0 - s);
}

#endif // REDEFINITION_I1_SHARED_INCLUDED
