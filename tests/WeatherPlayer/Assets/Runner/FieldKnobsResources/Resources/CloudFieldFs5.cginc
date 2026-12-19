// The FS5 density N for the form knob fs5form only (kernels MarchFs5, LightFillFs5 of ReDefinitionAtmospheresFieldMarchFs5Form.compute,
// which define FS_FIELD_FS5). Not part of the product shaders. CPU twin DensityFieldSlice.SampleFs5.
//
// Per sample p (chart metres), footprint w_f, step delta, ray v, per type present in the map cell: advected position a = p.xy - wind
// offset of the type's band, warp read at a, q = a + warp; the heap channel of the type = -g_w, the PRODUCT'S footprint read of the type
// (FieldFootRead at the product's rotation, FootScale, offset and tiling; S0-PLAN FS8 (2) "same field": the knob's clouds stand where the
// product's do) at the footprint lod lod_H + _FsHeapInfo.x, lod H from the
// along-ray footprint max(w, 0.5 delta |v_xy|), tile A (3D, 1536 m, rotated by A; channels z, w) and tile B (3D, 96 m, rotated by B;
// skipped at its top lod) at the footprint lods; N_box = sum a_o(z_rel) n_o; f = g(cover) x P(z_rel) (g: the projected-cover
// calibration); t = Q(1 - f); cover table at (N_box / sigma_box, t, slice, key); k_in = kappa ER / c x the vertical box fraction;
// FieldQueryCombine. Clear distance: per type in the map cell (t_min - (N_coarse + residual bound + B bound)) / L, capped at the map
// cell's edge.
// Included after CloudDensityField.cginc (it uses its map read, chart, helpers and statics).

#ifndef REDEFINITION_CLOUD_FIELD_FS5_INCLUDED
#define REDEFINITION_CLOUD_FIELD_FS5_INCLUDED

// FS19: the product reads the reduced phases _FsAdv; this frozen knob keeps the legacy float offset wind x time (FieldScene.SetTime)
// GPF-1: the product reads its covers from the chain (FieldWeather); the form knobs keep the chart map's covers and warp (their CPU twins
// read DensityFieldSlice.Map: SampleHeapProfile, SampleDome with Fs7DomeForm)
#ifndef FS_KNOB_MAP_DECLARED
#define FS_KNOB_MAP_DECLARED
float4 FieldMap(float2 xy)
{
    return _FsMap.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
}
#endif
#ifndef FS_KNOB_WIND_DECLARED
#define FS_KNOB_WIND_DECLARED
float4 _FsWind[FS_TYPES];
#endif

#define FS_SLICES 24                 // half-octave cover-table slices (twin CoverTable.Slices)
#define FS_QSTEPS 64
#define FS_COVERMAP 16
#define FS_UNION_LEVELS 8            // the union's map cover levels (twin FieldColumnUnion.CoverLevels; a multiple of 4)

Texture2D<float> _FsThreshold;       // (QSTEPS + 1) x (3 x types): rows type x 3 + {bottom, top, min}
Texture2DArray<float4> _FsCover;     // 64 x 64 x (types x slices x key bins): c, ER, ER2

float4 _FsTileInfo;                  // 1 / period A, 1 / period B, 1 / texel B, top lod B
float4 _FsHeapInfo;                  // x the footprint lod offset of the heap lod (DensityFieldSlice.FootHeapLodOffset), top lod H,
                                     // 1 / texel H, along-ray footprint factor
float4 _FsRot;                       // cos H, sin H (unused since FS8: the heap is the footprint read), cos A, sin A
float4 _FsRotB;                      // cos B, sin B, 0, 0
float4 _FsCoverT;                    // the t range of each type's table: x, y Cu min / max, z, w Sc min / max
float4 _FsCoverKey;                  // x the table's key bins per (type, slice) (1 = no key), y key mode (1 z_rel, 2 span strength),
                                     // z span envelope factor K
float4 _FsCoverRange[FS_TYPES * FS_SLICES];   // per type and slice: x N_box/sigma low, y high, z coarse residual bound, w union length
float4 _FsCoverMap[10];              // g(C) nodes: type t node i at t x 20 + i (17 nodes), packed in xyzw
float4 _FsAmpBot[FS_TYPES * 2];      // [type * 2] heap + tile A amplitudes (x, y heap; z, w tile A), [type * 2 + 1] tile B, layer bottom
float4 _FsAmpTop[FS_TYPES * 2];      // the same at the layer top
float4 _FsProfile[FS_TYPES];         // base value, rise (z_rel), top exponent, z jitter (x tile A's centred Perlin); plateau = _FsLayer.w
float4 _FsHeapBias;                  // x 1 / bias start footprint (m), y largest bias (lod), w log2 of the Nyquist factor
float4 _FsFar;                       // x 1 = tile A carries the far bias, y 1 = the z jitter at max(2, lod A)
float4 _FsForm[FS_TYPES];            // x ErodeLo, y ErodeHi (detail gate on heap / sigma; y <= x off), z tile A's z factor, w 1 / HeapSigma
float4 _FsSpan[FS_TYPES];            // element span: x SpanTopDrop, y SpanBaseRise (both 0 = off), z 1 / SpanSigma, w SpanLod
float4 _FsUnionLv[FS_TYPES * FS_SLICES * FS_UNION_LEVELS / 4];   // the union length per type, cover level and slice, float
                                     // i = (type x FS_UNION_LEVELS + c) x FS_SLICES + k packed in xyzw (twin FieldType.UnionLvM[c][k])
float4 _FsUnionCover[FS_UNION_LEVELS / 4 + 1];   // the map cover levels of _FsUnionLv packed in xyzw (FieldColumnUnion.Covers);
                                     // [FS_UNION_LEVELS / 4].x 1 = per cover (0 = _FsCoverRange.w, one cover)
float4 _FsDetail[2];                 // eroding detail: [0] x, y tile A channels z, w gains, z 1 = additive; [1] tile B's four gains

static float g_fsSpanUZ = 0.5;       // the span envelope's strength for FieldZp (g_fsSpanU stays the cover table's key)
static float g_fsSpanU = 0.5;        // the element strength u of the last FieldNoiseCoarse

// Profile (twin FieldType.Profile): rounded underside BaseP0 -> 1 over [0, Rise] (smoothstep), 1 up to the plateau, then
// 1 - u^TopExponent to the top.
float FieldProfile(int type, float zRel)
{
    float4 pr = _FsProfile[type];
    float plateau = _FsLayer[type].w;
    if (zRel < 0.0 || zRel > 1.0) return 0.0;
    if (zRel < pr.y)
    {
        float s = zRel / pr.y;
        return pr.x + (1.0 - pr.x) * s * s * (3.0 - 2.0 * s);
    }
    if (zRel <= plateau) return 1.0;
    float u = (zRel - plateau) / max(1.0 - plateau, 1e-4);
    return max(0.0, 1.0 - pow(max(u, 0.0), pr.z));
}

// float i of a packed float4 array
float FieldPacked(float4 v, int i)
{
    int k = i & 3;
    return k == 0 ? v.x : (k == 1 ? v.y : (k == 2 ? v.z : v.w));
}

// g(C): the projected-cover calibration (twin FieldType.MapCover).
float FieldMapCover(int type, float c)
{
    float x = saturate(c) * FS_COVERMAP;
    int i = min((int)x, FS_COVERMAP - 1);
    float w = x - i;
    int ia = type * 20 + i, ib = ia + 1;
    float a = FieldPacked(_FsCoverMap[ia >> 2], ia), b = FieldPacked(_FsCoverMap[ib >> 2], ib);
    return a + w * (b - a);
}

float FieldThreshold(int type, float zRel, float f)
{
    float2 uv = float2((saturate(f) * FS_QSTEPS + 0.5) / (FS_QSTEPS + 1), (type * 3.0 + saturate(zRel) + 0.5) / (3.0 * FS_TYPES));
    return _FsThreshold.SampleLevel(fs_linear_clamp_sampler, uv, 0);
}

float FieldThresholdMin(int type, float f)
{
    float2 uv = float2((saturate(f) * FS_QSTEPS + 0.5) / (FS_QSTEPS + 1), (type * 3.0 + 2.0 + 0.5) / (3.0 * FS_TYPES));
    return _FsThreshold.SampleLevel(fs_linear_clamp_sampler, uv, 0);
}

// The table's third key of a sample (twin DensityFieldSlice.CoverKeyOf): z_rel (mode 1) or the span strength u of the last
// FieldNoiseCoarse (mode 2, g_fsSpanU).
float FieldCoverKey(float zr)
{
    return _FsCoverKey.y > 1.5 ? g_fsSpanU : saturate(zr);
}

// Array layer of (type, slice k, key bin b): (type x FS_SLICES + k) x key bins + b (twin CoverTable.Values[k][b]).
float3 FieldCoverRead(int type, int k, int b, float x, float v)
{
    float4 r = _FsCoverRange[type * FS_SLICES + k];
    float layer = (float)((type * FS_SLICES + k) * (int)_FsCoverKey.x + b);
    return _FsCover.SampleLevel(fs_linear_clamp_sampler, float3(saturate((x - r.x) / (r.y - r.x)), v, layer), 0).xyz;
}

// The read at (x, t, slice s, key): bilinear per array layer, the two slices around s mixed linearly, and the two key bins around the
// key (centres (b + 0.5) / bins) (twin CoverTable.Lookup).
float3 FieldCoverTable(int type, float x, float t, float s, float key)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    float2 tr = type == 0 ? _FsCoverT.xy : _FsCoverT.zw;
    float v = saturate((t - tr.x) / (tr.y - tr.x));
    int nb = max((int)_FsCoverKey.x, 1);
    float g = clamp(key * nb - 0.5, 0.0, nb - 1.0);
    int b0 = (int)floor(g);
    int b1 = min(b0 + 1, nb - 1);
    float3 a = FieldCoverRead(type, k0, b0, x, v);
    float3 b = FieldCoverRead(type, k1, b0, x, v);
    [branch]
    if (b1 != b0 && g - b0 > 0.0)
    {
        a = lerp(a, FieldCoverRead(type, k0, b1, x, v), g - b0);
        b = lerp(b, FieldCoverRead(type, k1, b1, x, v), g - b0);
    }
    return lerp(a, b, sl - k0);
}

float FieldUnionNode(int i)
{
    return FieldPacked(_FsUnionLv[i >> 2], i);
}

float FieldUnionCoverLevel(int c)
{
    return FieldPacked(_FsUnionCover[c >> 2], c);
}

// The union length of cover level c at slice s (log-linear between slices; 0 where not set).
float FieldUnionLvLevel(int type, int c, float sl, int k0, int k1)
{
    int b0 = (type * FS_UNION_LEVELS + c) * FS_SLICES;
    float a = FieldUnionNode(b0 + k0), b = FieldUnionNode(b0 + k1);
    if (!(a > 0.0) || !(b > 0.0)) return a > 0.0 ? a : b;
    return exp(log(a) + (sl - k0) * (log(b) - log(a)));
}

// The type's vertical union length at slice s (log-linear between slices; 0 = the global L_v); with _FsUnionCover[FS_UNION_LEVELS / 4].x
// = 1 at the sample's map cover too, log-linear between the two cover levels around it (end levels held). Twin FieldType.UnionLvAt.
float FieldUnionLv(int type, float s, float cover)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    float a, b;
    if (_FsUnionCover[FS_UNION_LEVELS / 4].x > 0.5)
    {
        float c = clamp(cover, FieldUnionCoverLevel(0), FieldUnionCoverLevel(FS_UNION_LEVELS - 1));
        int c0 = 0;
        [unroll]
        for (int i = 1; i < FS_UNION_LEVELS - 1; i++)
            if (c > FieldUnionCoverLevel(i)) c0 = i;
        int c1 = c0 + 1;
        float l0 = FieldUnionCoverLevel(c0), l1 = FieldUnionCoverLevel(c1);
        a = FieldUnionLvLevel(type, c0, sl, k0, k1);
        b = FieldUnionLvLevel(type, c1, sl, k0, k1);
        if (!(a > 0.0) || !(b > 0.0)) return a > 0.0 ? a : (b > 0.0 ? b : _MarchOverlap.x);
        return exp(log(a) + saturate((c - l0) / max(l1 - l0, 1e-6)) * (log(b) - log(a)));
    }
    a = _FsCoverRange[type * FS_SLICES + k0].w;
    b = _FsCoverRange[type * FS_SLICES + k1].w;
    if (!(a > 0.0) || !(b > 0.0)) return a > 0.0 ? a : (b > 0.0 ? b : _MarchOverlap.x);
    return exp(log(a) + (sl - k0) * (log(b) - log(a)));
}

float FieldResidualBound(int type, float s)
{
    float sl = clamp(s, 0.0, FS_SLICES - 1.0);
    int k0 = (int)floor(sl);
    int k1 = min(k0 + 1, FS_SLICES - 1);
    return max(_FsCoverRange[type * FS_SLICES + k0].z, _FsCoverRange[type * FS_SLICES + k1].z);
}

// Tile A's two detail channels (centred) as they enter N: -g max(0, -v) <= 0 (the detail erodes), or v when additive.
float2 FieldDetail2(float2 v)
{
    return _FsDetail[0].z > 0.5 ? v : -_FsDetail[0].xy * max(0.0, -v);
}

// ---------------------------------------------------------------- one type

struct FieldLods
{
    float lodH, lodA, lodB, slice, wv;
    float tapM, sigmaH;   // anisotropic heap read (two taps +-tapM along dir; 0 = one read), the heap lod of sigma_box
    float2 dir;           // the ray's unit horizontal direction (local chart)
    float w;              // the footprint max(w_F, delta / 4)
};

// The far lod bias by footprint (twin DensityFieldSlice.FarLodBias): max(0, log2(w / start)) plus the Nyquist factor
// nyq = max(0, log2(k w / texel)) - max(0, log2(w / texel)), texel = the heap's 12 m (_FsHeapBias.w = log2 k; _FsHeapInfo.z = 1 / texel).
float FieldHeapBias(float w)
{
    float ww = max(w, 1e-6);
    float o = log2(ww * _FsHeapBias.x);
    float lt = log2(ww * _FsHeapInfo.z);
    float nyq = max(0.0, lt + _FsHeapBias.w) - max(0.0, lt);
    return clamp(max(o, 0.0) + nyq, 0.0, _FsHeapBias.y);
}

// v: the ray's local direction (east, north, up); its horizontal part sets the along-ray heap extent (twin DensityFieldSlice.HeapRead).
FieldLods FieldLodsOf(float wF, float delta, float3 v)
{
    FieldLods l;
    float w = max(max(wF, 0.25 * delta), 1e-6);
    l.w = w;
    float hz = length(v.xy);
    float bias = FieldHeapBias(w);
    // tile A by the same footprint rule as the heap (twin DensityFieldSlice.LodA)
    l.lodA = clamp(log2(w * _FqTile.z) + (_FsFar.x > 0.5 ? bias : 0.0), 0.0, _FqTileLevels.x);
    float along = _FsHeapInfo.w * delta * hz;
    l.dir = hz > 1e-6 ? v.xy / max(hz, 1e-6) : float2(0.0, 0.0);
    float wC = max(wF, 1e-6);   // the cross-ray (screen) footprint; w already holds delta / 4
    if (along > 2.0 * wC)
    {
        l.lodH = min(_FsHeapInfo.y, clamp(log2(max(wC, 0.5 * along) * _FsHeapInfo.z), 0.0, _FsHeapInfo.y) + bias);
        l.tapM = 0.25 * along;
        l.sigmaH = min(_FsHeapInfo.y, l.lodH + 0.5);
    }
    else
    {
        l.lodH = min(_FsHeapInfo.y, clamp(log2(max(w, along) * _FsHeapInfo.z), 0.0, _FsHeapInfo.y) + bias);
        l.tapM = 0.0;
        l.sigmaH = l.lodH;
    }
    float lb = log2(w * _FsTileInfo.z);
    l.lodB = clamp(lb, 0.0, _FqTileLevels.y);
    l.slice = clamp(2.0 * lb, 0.0, FS_SLICES - 1.0);   // half-octave slices (twin CoverTable.SliceOf)
    l.wv = min(wF, _FqVertical.x);
    return l;
}

// ---------------------------------------------------------------- the heap channel (twin DensityFieldSlice.HeapCentred)
// FS8 (2) SAME FIELD: the type's channel is -g_w, the box mean of the product's footprint read of the type (CloudFieldDome.cginc FieldFootRead:
// rotation RotF, FootScale, offset, the footprint field's stochastic tiling) at the footprint lod lodH + _FsHeapInfo.x; the other channel 0
// (its amplitude is 0 for this type). Mean 0, variance V(lod) (the packed _FqVarC / _FqCovC xy are the footprint field's levels).
float2 FieldHeapFoot(int type, float2 q, float lodH)
{
    float4 d0 = _FsDome[type * FS_DOME_ROWS];
    float lod = lodH + _FsHeapInfo.x;
    float2 pf = FieldRot(q, _FsFootLevelRot.z, _FsFootLevelRot.w) * d0.x + d0.yz;
    float g = -FieldFootRead(pf, lod).x * sqrt(FsFootVarianceSafe(lod));
    return type == 0 ? float2(g, 0.0) : float2(0.0, g);
}

// The COARSE part of N of a type at q, z: the heap channel (anisotropic two-tap read where l.tapM > 0), the element span's heap read,
// tile A through the detail gate and the z jitter's Perlin read pa (tile A's centred Perlin channel).
void FieldNoiseCoarse(int type, float2 q, float z, float zr, FieldLods l, out float nA, out float pa)
{
    float4 bA = _FsAmpBot[type * 2], tA = _FsAmpTop[type * 2];
    float4 ampA = sqrt(lerp(bA * bA, tA * tA, zr));
    float2 h;
    [branch]
    if (l.tapM > 0.0)
    {
        float2 o = l.dir * l.tapM;
        h = 0.5 * (FieldHeapFoot(type, q + o, l.lodH) + FieldHeapFoot(type, q - o, l.lodH));
    }
    else h = FieldHeapFoot(type, q, l.lodH);
    float hp = dot(ampA.xy, h);
    // the element strength u for FieldZp: the heap channels with the TOP amplitudes at max(SpanLod, lod H), one isotropic read
    // (twin DensityFieldSlice.SpanZ / FieldType.SpanStrength)
    g_fsSpanU = 0.5;
    g_fsSpanUZ = 0.5;
    float4 sp = _FsSpan[type];
    [branch]
    if (sp.x > 0.0 || sp.y > 0.0)
    {
        // the main read already is that read where it is isotropic at lod H >= SpanLod: no fetch
        float2 hs = (l.tapM > 0.0 || l.lodH < sp.w) ? FieldHeapFoot(type, q, min(_FsHeapInfo.y, max(sp.w, l.lodH))) : h;
        float hv = dot(tA.xy, hs);
        float su = saturate((hv * sp.z + 1.0) * 0.5);
        g_fsSpanU = su * su * (3.0 - 2.0 * su);
        // span envelope (twin DensityFieldSlice.SpanZ): coarser than SpanLod the profile height takes the span of hs + K x the
        // sub-footprint spread sqrt(sum amp^2 (V(SpanLod) - V(lodS))), V(l) = V(0) - residual(l); u above stays the table key
        float lodS = min(_FsHeapInfo.y, max(sp.w, l.lodH));
        g_fsSpanUZ = g_fsSpanU;
        if (_FsCoverKey.z > 0.0 && lodS > sp.w)
        {
            float2 dv = FieldQueryResidualC(lodS).xy - FieldQueryResidualC(sp.w).xy;
            float se = saturate(((hv + _FsCoverKey.z * sqrt(max(dot(tA.xy * tA.xy, dv), 0.0))) * sp.z + 1.0) * 0.5);
            g_fsSpanUZ = se * se * (3.0 - 2.0 * se);
        }
    }
    // tile A's z factor and the detail gate on the heap part (twin DensityFieldSlice.N / FieldType.DetailGate)
    float4 form = _FsForm[type];
    float3 uvwA = float3(FieldRot(q, _FsRot.z, _FsRot.w), z * form.z) * _FsTileInfo.x;
    float2 a = FieldDetail2(_FqTileCoarse.SampleLevel(fs_trilinear_repeat_sampler, uvwA, l.lodA).zw * _FqScaleC.zw + _FqBiasC.zw
        - FieldQueryMeanC(l.lodA).zw);
    float gate = 1.0;
    if (form.y > form.x)
    {
        float s = saturate((hp * form.w - form.x) / (form.y - form.x));
        gate = s * s * (3.0 - 2.0 * s);
    }
    nA = hp + gate * dot(ampA.zw, a);
    // the z jitter at lod 2, or at max(2, lod A) (twin DensityFieldSlice.JitterLodOf)
    float lodJ = _FsFar.y > 0.5 ? max(2.0, l.lodA) : 2.0;
    pa = _FqTileCoarse.SampleLevel(fs_trilinear_repeat_sampler, uvwA, lodJ).w * _FqScaleC.w + _FqBiasC.w - FieldQueryMeanC(lodJ).w;
}

// The element-span height z_s of type t: z_rel remapped to the element's span [b, h] (u = g_fsSpanUZ of the last heap stage); outside
// [0, 1] the profile is 0. Span off: z_rel. Twin DensityFieldSlice.SpanZ.
float FieldZs(int type, float zr)
{
    float4 sp = _FsSpan[type];
    float zs = zr;
    if (sp.x > 0.0 || sp.y > 0.0)
    {
        float v = 1.0 - g_fsSpanUZ;
        float b = sp.y * v, h = 1.0 - sp.x * v;
        zs = (zr - b) / max(h - b, 0.05);
    }
    return zs;
}

// The profile height: z_s with the jitter (outside the span it stays outside [0, 1]).
float FieldZpOf(int type, float zs, float pa)
{
    return (zs < 0.0 || zs > 1.0) ? zs : saturate(zs + _FsProfile[type].w * pa);
}

float FieldZp(int type, float zr, float pa)
{
    return FieldZpOf(type, FieldZs(type, zr), pa);
}

// The FINE part (tile B; 0 at its top lod).
float FieldNoiseFine(int type, float2 q, float z, float zr, FieldLods l)
{
    if (!(l.lodB < _FsTileInfo.w)) return 0.0;
    float4 bB = _FsAmpBot[type * 2 + 1], tB = _FsAmpTop[type * 2 + 1];
    float4 ampB = sqrt(lerp(bB * bB, tB * tB, zr));
    float3 uvwB = float3(FieldRot(q, _FsRotB.x, _FsRotB.y), z) * _FsTileInfo.y;
    float4 nB4 = _FqTileFine.SampleLevel(fs_trilinear_repeat_sampler, uvwB, l.lodB) * _FqScaleF + _FqBiasF - FieldQueryMeanF(l.lodB);
    nB4 = _FsDetail[0].z > 0.5 ? nB4 : -_FsDetail[1] * max(0.0, -nB4);
    return dot(ampB, nB4);
}

// sigma_box (heap at l.sigmaH) and the residual std.
void FieldSigma(int type, float zr, FieldLods l, out float sg, out float sres)
{
    float4 bA = _FsAmpBot[type * 2], tA = _FsAmpTop[type * 2];
    float4 bB = _FsAmpBot[type * 2 + 1], tB = _FsAmpTop[type * 2 + 1];
    float4 ampA = sqrt(lerp(bA * bA, tA * tA, zr));
    float4 ampB = sqrt(lerp(bB * bB, tB * tB, zr));
    float4 resH = FieldQueryResidualC(l.sigmaH), resA = FieldQueryResidualC(l.lodA), resB = FieldQueryResidualF(l.lodB);
    float4 vC = float4(_FqVarC[0].xy - resH.xy, _FqVarC[0].zw - resA.zw);
    float var = dot(ampA * ampA, vC) + dot(ampB * ampB, _FqVarF[0] - resB);
    sg = sqrt(max(var, 1e-12));
    float res = dot(ampA * ampA, float4(resH.xy, resA.zw)) + dot(ampB * ampB, resB);
    sres = sqrt(max(res, 0.0));
}

// The type's part of the I2 sample and its clear distance (m, 3D).
FqPart FieldType(int type, float3 p, float3 v, float cover, float coverBound, FieldLods l, bool clearWanted, inout bool staged,
    out float rClear)
{
    float4 lay = _FsLayer[type];
    float4 shp = _FsShape[type];
    rClear = 0.0;
    float zr = saturate((clamp(p.z, lay.x, lay.y) - lay.x) / max(lay.y - lay.x, 1e-3));
    float fv = FieldQueryVerticalFraction(p.z, lay.x, lay.y, l.wv, _FqVertical.y);
    float2 adv = p.xy - _FsWind[type].xy;
    float4 wm = FieldMap(adv);
    float2 q = adv + (wm.zw * 2.0 - 1.0) * _FsMapInfo.w;
    float nA, pa;
    FieldNoiseCoarse(type, q, p.z, zr, l, nA, pa);
    float cg = FieldMapCover(type, cover);
    float gBound = FieldMapCover(type, saturate(coverBound + _FsClear.x));
    float tMin = FieldThresholdMin(type, gBound);
    float budget = tMin - (shp.w + FieldResidualBound(type, l.slice));
    float lip = max(shp.z, 1e-6);
    // profile and threshold at the jittered height in the element's span
    float zp = FieldZp(type, zr, pa);
    float f = cg * FieldProfile(type, zp);
    // clear-air gate: the coarse part plus every bound below the cell's lowest threshold proves c = 0 at p; tile B and the cover table
    // are then skipped (twin DensityFieldSlice.Sample)
    float r = (budget - nA) / lip;
    if (clearWanted)
    {
        float dz = (p.z < lay.x ? lay.x - p.z : (p.z > lay.y ? p.z - lay.y : 0.0)) - 0.5 * l.wv;
        rClear = max(max(r, 0.0), dz);
    }
    float3 k = 0.0;
    [branch]
    if (cover > 0.0 && fv > 0.0 && f > 0.0 && !(r > 0.0))
    {
        float sg, sres;
        FieldSigma(type, zr, l, sg, sres);
        float th = FieldThreshold(type, zp, f);
        float nFine = FieldNoiseFine(type, q, p.z, zr, l);
        float nBox = nA + nFine;
        if (!staged)
        {
            g_fsStage = float4(nBox / sg, th, q);
            staged = true;
        }
        k = FieldCoverTable(type, nBox / sg, th, l.slice, FieldCoverKey(zr));
    }
    FqPart part = (FqPart)0;
    part.kind = FQ_KIND_SHEET;
    part.kappa = lay.z;
    part.cObj = 1.0;
    part.cTex = k.x;
    part.kIn = (k.x > 1e-6 ? lay.z * k.y / k.x : lay.z) * fv;
    part.r = (k.x > 1e-6 && k.y > 1e-6) ? max(0.0, k.z * k.x / (k.y * k.y) - 1.0) : 0.0;
    float hh = length(v.xy);
    float2 ab = float2(hh / shp.x, v.z / shp.y);
    part.lPar = rsqrt(max(dot(ab, ab), 1e-12));
    return part;
}

// ---------------------------------------------------------------- the sample (twin DensityFieldSlice.SampleFs5)

float4 FieldSampleFs5(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
{
    clearM = 0.0;
    float4 m = FieldMap(p.xy);
    float keep = _FsMeasure.y > 0.5 ? 0.0 : 1.0;
    m.xy *= keep;
    FieldLods l = FieldLodsOf(wF, delta, v);
    FqResult q;
    q.count = 0;
    q.p0 = (FqPart)0;
    q.p1 = (FqPart)0;
    float clear = 1e30;
    bool anyBound = false, staged = false;
    float2 bound = float2(m.x, m.y);
    float edge = 0.0;
    float lvCover = 0.0;
    g_fsLv = _MarchOverlap.x;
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
            float r;
            FqPart part = FieldType(type, p, v, cover, cb, l, clearWanted, staged, r);
            clear = min(clear, r);
            if (part.cTex > 0.0)
            {
                if (q.count == 0) q.p0 = part;
                else q.p1 = part;
                q.count += 1;
                // the union length of the type with the larger cover (twin DensityFieldSlice.LastUnionLvM), at the sample's map cover
                if (part.cTex > lvCover)
                {
                    lvCover = part.cTex;
                    g_fsLv = FieldUnionLv(type, l.slice, cover);
                }
            }
        }
    }
    float4 s = FieldQueryCombine(q, 0.0, 0.0);
    if (clearWanted && !(s.x > 0.0))
    {
        float r = 0.0;
        if (anyBound) r = min(clear, edge);
        else r = edge / max(length(v.xy), 1e-3);
        clearM = (r >= 0.0 && r < 1e29) ? min(r, _FsClear.y) : 0.0;
    }
    return s;
}

#endif // REDEFINITION_CLOUD_FIELD_FS5_INCLUDED
