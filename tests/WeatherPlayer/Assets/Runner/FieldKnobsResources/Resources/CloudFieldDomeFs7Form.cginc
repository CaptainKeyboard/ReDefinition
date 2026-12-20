// THE FS7 DOME N for the form knob fs7form only (kernels MarchFs7Form, LightFillFs7Form of ReDefinitionAtmospheresFieldMarchFs5Form.compute,
// which define FS_DOME_FS7FORM). Not part of the product shaders. A copy of the FS7 product dome terms of CloudFieldDome.cginc as of
// 2026-12-06 before the FS8 form change (S0-PLAN FS8 (2)), under distinct names; CPU twin DensityFieldSlice.DomeShareFs7 / DomeFs7 /
// SurfaceDistanceFs7 / BillowDispFs7 / BillowBoundFs7 / FarShareFs7 / CeilingMFs7 (DensityFieldSlice.Fs7DomeForm).
// The footprint read, the threshold-cover rows, the normal quantile, Phi, the billow lods and the ceiling table are the product's
// (unchanged by FS8). The constants are the product's _FsDome rows; the CPU sets the FS7 TopFill and billow period for this knob.
// FS7 terms: the half ellipsoid over the region's flat base cut by the base plane min(z - base, TopM - z) / bv; the additive two-signed
// billows d = BillowAmp semiH (w0 (b0 - 1/2) + 0.37 w1 s F1 + 0.137 w2 s F2); the share saturate(D + 1/2)^p over one band.
// Included after CloudDensityField.cginc (it uses its map read, chart, helpers and the product dome's reads).

#ifndef REDEFINITION_CLOUD_FIELD_DOME_FS7FORM_INCLUDED
#define REDEFINITION_CLOUD_FIELD_DOME_FS7FORM_INCLUDED

#define FS7F_BILLOW_BOUND_UNIT 0.7535   // twin DensityFieldSlice.BillowBoundUnit

// GPF-1: the product reads its covers from the chain (FieldWeather); the form knobs keep the chart map's covers and warp (their CPU twins
// read DensityFieldSlice.Map: SampleHeapProfile, SampleDome with Fs7DomeForm)
#ifndef FS_KNOB_MAP_DECLARED
#define FS_KNOB_MAP_DECLARED
float4 FieldMap(float2 xy)
{
    return _FsMap.SampleLevel(fs_linear_clamp_sampler, (xy - _FsMapRect.xy) * _FsMapRect.zw, 0);
}
#endif

// FS19: the product reads the reduced phases _FsAdv; this frozen knob keeps the legacy float offset wind x time (FieldScene.SetTime)
#ifndef FS_KNOB_WIND_DECLARED
#define FS_KNOB_WIND_DECLARED
float4 _FsWind[FS_TYPES];
#endif

static const float FS7F_BILLOW_SCALE[3] = { 1.0, 0.37, 0.137 };
static const float FS7F_BILLOW_ROT[3] = { 17.9, 73.1, 131.7 };
static const float FS7F_BILLOW_OFF[3] = { 0.0, 0.31, 0.71 };

float FieldBillowLodFs7F(int k, float w, float periodM)
{
    float voxel = periodM * FS7F_BILLOW_SCALE[k] / _FsBillowInfo.z;
    return log2(1.0 + max(w, 0.0) / voxel);
}

// The largest |billow displacement| per metre of amplitude at footprint w (twin DensityFieldSlice.BillowBoundFs7).
float FieldBillowBoundFs7F(int type, float w)
{
    float p = _FsDome[type * FS_DOME_ROWS + 3].z;
    return 0.5 * FieldBillowWeight(FieldBillowLodFs7F(0, w, p)) + 0.5 * FS7F_BILLOW_SCALE[1] * FieldBillowWeight(FieldBillowLodFs7F(1, w, p))
           + 0.5 * FS7F_BILLOW_SCALE[2] * FieldBillowWeight(FieldBillowLodFs7F(2, w, p));
}

// amp: metres per unit of the centred rank (twin DensityFieldSlice.BillowDispFs7).
float FieldBillowDispFs7F(int type, float2 q, float z, float baseM, float amp, float w)
{
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3];
    float4 lay = _FsLayer[type];
    float zr = saturate((z - baseM) / (lay.y - lay.x));
    float sum = 0.0;
    float2 curl = 0.0;
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        float lod = FieldBillowLodFs7F(k, w, d3.z), wk = FieldBillowWeight(lod);
        [branch]
        if (wk > 0.0)
        {
            float ang = radians(FS7F_BILLOW_ROT[k]);
            float2 r = FieldRot(q, cos(ang), sin(ang));
            float per = d3.z * FS7F_BILLOW_SCALE[k];
            if (k > 0) r += curl * (d3.x * (1.0 - zr));
            float4 s = _FsBillow.SampleLevel(fs_trilinear_repeat_sampler, float3(r / per + FS7F_BILLOW_OFF[k], z / per + FS7F_BILLOW_OFF[k]), lod);
            if (k == 0)
            {
                sum += wk * (s.x - 0.5);
                curl = float2(2.0 * s.z - 1.0, 2.0 * s.w - 1.0);
            }
            else
            {
                float wisp = 2.0 * saturate(zr / max(d3.y, 1e-4)) - 1.0;
                sum += wk * FS7F_BILLOW_SCALE[k] * wisp * (s.x - 0.5);
            }
        }
    }
    return amp * sum;
}

// D: the dome's q moved by the billows over the footprint box projected on the normal; the base plane and the layer top over bv (twin
// DensityFieldSlice.SurfaceDistanceFs7).
float FieldSurfaceDistanceFs7F(float q, float nh, float nv, float z, float baseM, float layerTop, float disp, float bh, float bvDome, float bv)
{
    float dome = (q + disp) / max(nh * bh + nv * bvDome, 1e-6);
    return min(dome, min(z - baseM, layerTop - z) / bv);
}

// The FS7 dome ceiling (twin DensityFieldSlice.CeilingMFs7): |d| <= BillowAmp BillowBoundUnit semiH above the dome.
float FieldDomeCeilingFs7F(int type, float fMin, float fMax, float w, float stepV, float hz)
{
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
    float b = FieldCeilingB(rLo / sHi, d2.y * FS7F_BILLOW_BOUND_UNIT + 0.5 * sqrt(bh * bh + bvDome * bvDome) / sLo);
    return b >= FS_CEIL_NONE ? 1e30 : baseHi + sHi * b;
}

// The FS7 share of one genus (twin DensityFieldSlice.DomeShareFs7).
float FieldDomeShareFs7F(int type, float cover, float2 q, float z, float w, float stepV, float hz, bool stage)
{
    float4 d0 = _FsDome[type * FS_DOME_ROWS], d1 = _FsDome[type * FS_DOME_ROWS + 1], d2 = _FsDome[type * FS_DOME_ROWS + 2];
    float4 d3 = _FsDome[type * FS_DOME_ROWS + 3], d4 = _FsDome[type * FS_DOME_ROWS + 4];
    float4 lay = _FsLayer[type];
    float bh = max(d2.z, _FsFootBand.z * w), bv = max(d2.z, _FsFootBand.y * stepV);
    if (z < lay.x - FS_LUMP_CLAMP * d2.x - 0.5 * bv || z > lay.y + 0.5 * bv) return 0.0;
    float2 pf = FieldRot(q, _FsFootLevelRot.z, _FsFootLevelRot.w) * d0.x + d0.yz;
    float lodF = FieldFootLod(type, w);
    float4 fp = FieldFootRead(pf, lodF);
    float baseM = lay.x + d2.x * clamp(fp.w, -FS_LUMP_CLAMP, FS_LUMP_CLAMP);
    g_fsDomeBase = baseM;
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
    float beta = saturate(log2(max(w, 1e-6) / (_FsFootInfo.y / d0.x)) + 1.0);
    float cNear = 0.0, cFar = 0.0, disp = 0.0, d = 0.0;
    float amp = d2.y * semiH, bound = amp * FieldBillowBoundFs7F(type, w);
    float bvDome = max(bv, _FsFootBand.z * w * hz);
    bool nearCheap = false;
    if (beta < 1.0)
    {
        d = FieldSurfaceDistanceFs7F(qd, nh, nv, z, baseM, lay.y, bound, bh, bvDome, bv);
        nearCheap = d < -0.5;
    }
    [branch]
    if ((beta > 0.0 && bound > 0.0) || (beta < 1.0 && !nearCheap))
        disp = FieldBillowDispFs7F(type, q, z, baseM, amp, w);
    [branch]
    if (beta < 1.0)
    {
        if (!nearCheap) d = FieldSurfaceDistanceFs7F(qd, nh, nv, z, baseM, lay.y, disp, bh, bvDome, bv);
        float share = saturate(d + 0.5);
        float pw = d2.w + (1.0 - d2.w) * saturate(log2(max(w, 1e-6) / d2.z));
        cNear = share > 0.0 ? pow(share, pw) : 0.0;
    }
    [branch]
    if (beta > 0.0)
    {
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

// The sample of the FS7 dome N (twin DensityFieldSlice.SampleDome with Fs7DomeForm).
float4 FieldSampleDomeFs7Form(float3 p, float wF, float delta, float3 v, bool clearWanted, out float clearM)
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
                float c = FieldDomeShareFs7F(type, cover, q, p.z, w, stepV, length(v.xy), stage);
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
                float hi = min(lay.y + 0.5 * bv, FieldDomeCeilingFs7F(ct, ct == 0 ? boundLo.x : boundLo.y, cb, wHi, stepV, length(v.xy)));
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

#endif // REDEFINITION_CLOUD_FIELD_DOME_FS7FORM_INCLUDED
