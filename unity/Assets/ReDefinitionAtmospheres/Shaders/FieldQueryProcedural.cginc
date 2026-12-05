// Variant (i) of the field, procedural everywhere (S0 package P04; P3-v4 2.1 L-a, 3 "(i) ... = 9 fetches", 5 I2): the per-sample query
// over the partition, the I1 keyframes, the type maps, two wavelet tiles in two phases and the knee table.
//
// CPU twin: src/Atmospheres/FieldQuery/ (ProceduralQuery, FieldMaps, WaveletNoiseTile, TextureOctaves, GenusTexture, KneeTable), the same
// arithmetic in float; tests in tests/ReDefinition.Tests/Atmospheres/FieldQuery/. GPU and twin agree to the hardware filter rounding
// (8-bit fixed-point filter weights), not bit for bit.
//
// Fetches per sample: partition 1; per listed genus I1 A + I1 B + type map = 3 and knee 1; texture 4 once (coarse + fine tile, phases A
// and B). One genus: 1 + 3 + 4 + 1 = 9; two genera: 13.
//
// The host binds (names as below): the tiles (Texture3D RGBA8 UNorm, mips uploaded from the twin, wrap trilinear), the I1 keyframes and
// the type map (Texture2DArray RGBAHalf, one slice per genus, P2 I1 genus order), the partition (Texture2D RGHalf, point), the knee table
// (Texture2D RGBAHalf), and the constants (FieldQuery host packing in the player scene S0FieldQueryCostScene / P07's host).
// A Sites genus' object part comes from CloudSites.cginc's active-site lists (CloudSitesListSample, S0 P04c); the list build reads the
// genus' slice of _FqKeyA by explicit float bilinear (CloudSitesRecordBilinear), not through this file.

#ifndef REDEFINITION_FIELD_QUERY_PROCEDURAL_INCLUDED
#define REDEFINITION_FIELD_QUERY_PROCEDURAL_INCLUDED

#define FQ_NO_GENUS 15
#define FQ_GENUS_SC 6
#define FQ_GENUS_CU 8
#define FQ_KIND_SHEET 1
#define FQ_KIND_SITES 2
#define FQ_GENERA 10
#define FQ_LEVELS 8

Texture3D<float4> _FqTileCoarse;
Texture3D<float4> _FqTileFine;
Texture2DArray<float4> _FqKeyA;
Texture2DArray<float4> _FqKeyB;
Texture2DArray<float4> _FqType;
Texture2D<float4> _FqPartition;
Texture2D<float4> _FqKnee;
SamplerState fq_linear_repeat_sampler;
SamplerState fq_linear_clamp_sampler;

float4 _FqMap;          // x0, y0 (m), 1 / texel (1/m), 0
float4 _FqMapSize;      // nx, ny, 1 / (texel nx), 1 / (texel ny)
float4 _FqTile;         // 1 / coarse period, 1 / fine period, 1 / coarse cell, 1 / fine cell (1/m)
float4 _FqTileLevels;   // top lod coarse, top lod fine
float4 _FqScaleC, _FqBiasC, _FqScaleF, _FqBiasF;     // decode of the UNorm channels to unit variance
float4 _FqVarC[FQ_LEVELS];                            // decoded variance per mip level, channels in xyzw
float4 _FqVarF[FQ_LEVELS];
float4 _FqCovC[FQ_LEVELS];                            // covariance of the samples of levels k and k + 1 (last entry 0)
float4 _FqCovF[FQ_LEVELS];
float4 _FqMeanC[FQ_LEVELS];                           // decoded mean of level k minus level 0 (byte rounding of the level means)
float4 _FqMeanF[FQ_LEVELS];
float4 _FqPhaseA;       // displacement D_A (m) xyz, normalised weight w_A / sqrt(w_A^2 + w_B^2)
float4 _FqShiftA;       // tile shift of phase A xyz
float4 _FqPhaseB;
float4 _FqShiftB;
float4 _FqKeyOffsets;   // keyframe A displacement xy, keyframe B displacement xy (m)
float4 _FqKeyWeight;    // weight of keyframe B in x
float4 _FqAmpC[FQ_GENERA];  // genus octave amplitudes, coarse channels
float4 _FqAmpF[FQ_GENERA];  // fine channels
float4 _FqGenus[FQ_GENERA]; // kind, 1 / knee width, L_par cap (m), 0
float4 _FqKneeCoord;    // x range, u max, columns, rows
float4 _FqVertical;     // D3-P05: x maximum vertical filter width (shell / 4, m), y ground / shell bottom (m); the host must set both

struct FqPart
{
    float kind;
    float kappa;
    float cObj;     // sheet: 1 where the clipped vertical box meets the layer (the fraction is in kIn, D3-P05); sites: 1 (Combine multiplies c_vol)
    float cTex;     // knee c
    float kIn;      // kappa ER / c
    float r;        // ER2 c / ER^2 - 1
    float lPar;     // sheet: depth along the ray, capped
};

struct FqResult
{
    int count;
    FqPart p0;
    FqPart p1;
};

float2 FieldQueryMapUv(float2 xy)
{
    return (xy - _FqMap.xy) * _FqMapSize.zw;
}

// Residual variance per channel after the box at a lod: V(0) minus the variance of the hardware's mip blend (1 - f) S_i + f S_i+1, i.e.
// (1 - f)^2 V_i + f^2 V_i+1 + 2 f (1 - f) C_i (WaveletNoiseTile.VarianceAt; constant-buffer indexing, no local array copy).
float4 FieldQueryResidualC(float lod)
{
    int i = (int)floor(lod);
    int j = min(i + 1, FQ_LEVELS - 1);
    float f = lod - i;
    float g = 1.0 - f;
    return _FqVarC[0] - (g * g * _FqVarC[i] + f * f * _FqVarC[j] + 2.0 * f * g * _FqCovC[i]);
}

float4 FieldQueryResidualF(float lod)
{
    int i = (int)floor(lod);
    int j = min(i + 1, FQ_LEVELS - 1);
    float f = lod - i;
    float g = 1.0 - f;
    return _FqVarF[0] - (g * g * _FqVarF[i] + f * f * _FqVarF[j] + 2.0 * f * g * _FqCovF[i]);
}

// The level-mean offset at a lod (linear in f, as the trilinear-mip blend's mean; WaveletNoiseTile.MeanOffsetAt).
float4 FieldQueryMeanC(float lod)
{
    int i = (int)floor(lod);
    int j = min(i + 1, FQ_LEVELS - 1);
    return lerp(_FqMeanC[i], _FqMeanC[j], lod - i);
}

float4 FieldQueryMeanF(float lod)
{
    int i = (int)floor(lod);
    int j = min(i + 1, FQ_LEVELS - 1);
    return lerp(_FqMeanF[i], _FqMeanF[j], lod - i);
}

// Both phases of one tile at a lod, decoded (minus the level-mean offset) and blended per channel (variance preserving).
float4 FieldQueryPhases(Texture3D<float4> tile, float invPeriod, float3 p, float lod, float4 scale, float4 bias, float4 meanOffset)
{
    float4 a = tile.SampleLevel(fq_linear_repeat_sampler, (p - _FqPhaseA.xyz) * invPeriod + _FqShiftA.xyz, lod) * scale + bias - meanOffset;
    float4 b = tile.SampleLevel(fq_linear_repeat_sampler, (p - _FqPhaseB.xyz) * invPeriod + _FqShiftB.xyz, lod) * scale + bias - meanOffset;
    return _FqPhaseA.w * a + _FqPhaseB.w * b;
}

// Box fraction of [z - w/2, z + w/2] inside [base, top], the box clipped at the ground and the fraction renormalised to the clipped length
// (D3-P05; twin ProceduralQuery.VerticalFraction).
float FieldQueryVerticalFraction(float z, float baseM, float topM, float wF, float groundM)
{
    float r = (z >= baseM && z < topM) ? 1.0 : 0.0;
    if (wF > 1e-6)
    {
        float bl = max(z - 0.5 * wF, groundM);
        float bh = z + 0.5 * wF;
        r = 0.0;
        if (bh > bl)
        {
            float lo = max(bl, baseM);
            float hi = min(bh, topM);
            r = hi > lo ? (hi - lo) / (bh - bl) : 0.0;
        }
    }
    return r;
}

FqPart FieldQueryGenus(int id, float3 p, float wF, float vz, float4 nC, float4 nF, float4 resC, float4 resF)
{
    float2 uvA = FieldQueryMapUv(p.xy - _FqKeyOffsets.xy);
    float2 uvB = FieldQueryMapUv(p.xy - _FqKeyOffsets.zw);
    float4 a = _FqKeyA.SampleLevel(fq_linear_clamp_sampler, float3(uvA, id), 0);
    float4 b = _FqKeyB.SampleLevel(fq_linear_clamp_sampler, float3(uvB, id), 0);
    float t = _FqType.SampleLevel(fq_linear_clamp_sampler, float3(FieldQueryMapUv(p.xy), id), 0).x;
    float4 rec = a + _FqKeyWeight.x * (b - a);

    float4 g = _FqGenus[id];
    float4 ac = _FqAmpC[id];
    float4 af = _FqAmpF[id];
    float nBox = dot(ac, nC) + dot(af, nF);
    float sigma = sqrt(max(dot(ac * ac, resC) + dot(af * af, resF), 0.0));
    float mu = (nBox - t) * g.y;
    float s = sigma * g.y;
    float x = mu / (1.0 + s);
    float u = s / (1.0 + s);
    float2 kuv = float2(((x + _FqKneeCoord.x) / (2.0 * _FqKneeCoord.x) * (_FqKneeCoord.z - 1.0) + 0.5) / _FqKneeCoord.z,
                        (u / _FqKneeCoord.y * (_FqKneeCoord.w - 1.0) + 0.5) / _FqKneeCoord.w);
    float3 k = _FqKnee.SampleLevel(fq_linear_clamp_sampler, kuv, 0).xyz;

    FqPart q;
    q.kind = g.x;
    q.kappa = rec.w;
    q.cTex = k.x;
    q.kIn = k.x > 1e-6 ? rec.w * k.y / k.x : rec.w;
    q.r = (k.x > 1e-6 && k.y > 1e-6) ? max(0.0, k.z * k.x / (k.y * k.y) - 1.0) : 0.0;
    if (g.x == FQ_KIND_SHEET)
    {
        // D3-P05: vertical filter min(w_f, shell / 4), clipped at the ground; it dilutes extinction, cover stays the texture's c.
        float fv = FieldQueryVerticalFraction(p.z, rec.y, rec.z, min(wF, _FqVertical.x), _FqVertical.y);
        q.cObj = fv > 0.0 ? 1.0 : 0.0;
        q.kIn *= fv;
        q.lPar = min((rec.z - rec.y) / max(abs(vz), 1e-3), g.z);
    }
    else
    {
        q.cObj = 1.0;
        q.lPar = 0.0;
    }
    return q;
}

// The query at p (local metres, z above sea level) for footprint wF, step delta and unit ray direction v.
FqResult FieldQueryProcedural(float3 p, float wF, float delta, float3 v)
{
    FqResult r;
    r.count = 0;
    r.p0 = (FqPart)0;
    r.p1 = (FqPart)0;
    int2 texel = clamp((int2)floor((p.xy - _FqMap.xy) * _FqMap.z), int2(0, 0), (int2)_FqMapSize.xy - 1);
    float2 ids = _FqPartition.Load(int3(texel, 0)).xy;
    int id0 = (int)(ids.x + 0.5);
    int id1 = (int)(ids.y + 0.5);
    if (id0 != FQ_NO_GENUS)
    {
        float w = max(wF, 0.25 * delta);
        float lodC = clamp(log2(max(w, 1e-6) * _FqTile.z), 0.0, _FqTileLevels.x);
        float lodF = clamp(log2(max(w, 1e-6) * _FqTile.w), 0.0, _FqTileLevels.y);
        float4 nC = FieldQueryPhases(_FqTileCoarse, _FqTile.x, p, lodC, _FqScaleC, _FqBiasC, FieldQueryMeanC(lodC));
        float4 nF = FieldQueryPhases(_FqTileFine, _FqTile.y, p, lodF, _FqScaleF, _FqBiasF, FieldQueryMeanF(lodF));
        float4 resC = FieldQueryResidualC(lodC);
        float4 resF = FieldQueryResidualF(lodF);
        r.p0 = FieldQueryGenus(id0, p, wF, v.z, nC, nF, resC, resF);
        r.count = 1;
        if (id1 != FQ_NO_GENUS)
        {
            r.p1 = FieldQueryGenus(id1, p, wF, v.z, nC, nF, resC, resF);
            r.count = 2;
        }
    }
    return r;
}

// The I2 sample (c_vol, k, r, L_par) of a result with the site query's c_vol and L_par for a Sites genus (ProceduralQuery.Combine).
float4 FieldQueryCombine(FqResult q, float siteC, float siteL)
{
    float clear = 1.0, mean = 0.0, second = 0.0, lSum = 0.0, cSum = 0.0;
    [unroll]
    for (int i = 0; i < 2; i++)
    {
        if (i < q.count)
        {
            FqPart p = q.p0;
            if (i == 1)
                p = q.p1;
            bool sites = p.kind == FQ_KIND_SITES;
            float c = (sites ? siteC : p.cObj) * p.cTex;
            if (c > 0.0)
            {
                clear *= 1.0 - c;
                mean += c * p.kIn;
                second += c * p.kIn * p.kIn * (1.0 + p.r);
                lSum += c * (sites ? siteL : p.lPar);
                cSum += c;
            }
        }
    }
    float cv = 1.0 - clear;
    float4 o = 0.0;
    if (cv > 0.0 && mean > 0.0)
        o = float4(cv, mean / cv, max(0.0, second * cv / (mean * mean) - 1.0), lSum / cSum);
    return o;
}

#endif // REDEFINITION_FIELD_QUERY_PROCEDURAL_INCLUDED
