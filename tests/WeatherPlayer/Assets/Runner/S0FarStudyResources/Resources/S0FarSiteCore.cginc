// S0 P04g: ONE variant of the SR-K pixel function (included once per variant; no include guard). Defined by the includer:
//   SR_NAME     function name; SR_K sub-rays per axis
//   SR_STORE    0 tau in a register array, 1 LDS floats, 2 LDS packed halves (K = 16), 3 LDS union state (tau, first hit | interval)
//   SR_ROW      1 = exact per-row prefilter, 0 = bounding box of the hitting-offset ellipse
//   SR_NOCHORD  1 = the chords are skipped (cost split: walk + candidate tests + setup + ranges; outputs kept live)
//   SR_LIGHT    0 none, 1 light outputs (union tau, placeholder two-stream per sub-ray, first-hit depth, per-site central chord interval),
//               2 = 1 + the per-site node positions t(m = 0.5, 1.5, 3) (mid band light inputs; cost only)
//   SR_SUN      1 = the ground-shadow pass: from the view ray's sea point along _Sr2.xyz
//   SR_COLLECT  1 = completeness check: the candidate ids, then REF's sub-ray walk; every site with a chord must be a candidate
// Outputs: _FarOut0 = (alpha, mean tau, contributing sites, chords evaluated), _FarOut1 = (candidates tested, tiles visited, first-hit
// depth (SR_LIGHT), capped track), _FarOut2 = SR_LIGHT: (mean placeholder reflectance, mean t_in, mean t_out of the contributing sites'
// central chords, node sum) / SR_COLLECT: (misses, candidates, overflow, REF sub-rays with a site).

#ifndef SR_CAT2
#define SR_CAT2(a, b) a##b
#define SR_CAT(a, b) SR_CAT2(a, b)
#endif
#define SR_KK (SR_K * SR_K)

#if SR_STORE == 1
groupshared float SR_CAT(gsT_, SR_NAME)[64 * SR_KK];
#elif SR_STORE == 2
groupshared uint SR_CAT(gsP_, SR_NAME)[64 * SR_KK / 2];
#elif SR_STORE == 3
groupshared uint SR_CAT(gsL_, SR_NAME)[64 * SR_KK * 2];
#endif

void SR_NAME(uint2 pixel, uint gi)
{
    float3 d = MarchRay(float2(pixel) + 0.5);
    float b = MarchB(d);
    float3 ddx = MarchRay(float2(pixel) + float2(1.5, 0.5)) - d;
    float3 ddy = MarchRay(float2(pixel) + float2(0.5, 1.5)) - d;
    float coef = lerp(_MarchFootprint.z * _MarchFootprint.x, _MarchFootprint.y, _MarchFootprint.w);
    float sc = _MarchFootprint.z * _MarchFootprint.x / _MarchFootprint.y;
    float kf = (float)SR_K;
    float ax = sc / kf;
    float u = SrStbn(pixel, _Sr3.x, uint2(17u, 29u));
    float vv = SrStbn(pixel, _Sr3.y, uint2(41u, 7u));
    float s1A, s1B, s2A, s2B;
    FarSegments(d, b, s1A, s1B, s2A, s2B);
    float3 v0 = float3(0.0, 0.0, 0.0);
    float3 dir = d;
    float k0 = 0.0, k1 = 1.0;
#if SR_SUN
    {
        float e0, e1;
        bool sea = MarchSphere(d, b, _MarchShellR.z, _MarchShellC.z, e0, e1) && e0 > 0.0;
        s1A = 0.0;
        s1B = 0.0;
        s2A = 0.0;
        s2B = 0.0;
        if (sea)
        {
            float tg = e0;
            v0 = tg * d;
            dir = _Sr2.xyz;
            k0 = tg;
            k1 = 0.0;
            float cg = _MarchShellC.z + tg * (2.0 * b + tg);
            float pgs = dot(_MarchCamHi.xyz, dir) + dot(_MarchCamLo.xyz, dir) + tg * dot(d, dir);
            float kb = cg - (_MarchShellR.y - _MarchShellR.z) * (_MarchShellR.y + _MarchShellR.z);
            float kt = cg - (_MarchShellR.x - _MarchShellR.z) * (_MarchShellR.x + _MarchShellR.z);
            s1A = max(-pgs + sqrt(max(pgs * pgs - kb, 0.0)), 0.0);
            s1B = -pgs + sqrt(max(pgs * pgs - kt, 0.0));
        }
    }
#endif

    // ---- per-sub-ray state
#if SR_STORE == 0
    float srT[SR_KK];
    [unroll]
    for (int z0i = 0; z0i < SR_KK; z0i++) srT[z0i] = 0.0;
#elif SR_STORE == 1
    uint base = gi * SR_KK;
    for (int z1i = 0; z1i < SR_KK; z1i++) SR_CAT(gsT_, SR_NAME)[base + z1i] = 0.0;
#elif SR_STORE == 2
    uint base = gi * (SR_KK / 2);
    for (int z2i = 0; z2i < SR_KK / 2; z2i++) SR_CAT(gsP_, SR_NAME)[base + z2i] = 0u;
#elif SR_STORE == 3
    uint base = gi * SR_KK * 2;
    // word 0: tau (lo half) | first hit (hi half); word 1: running interval start | end; times relative to tRef; empty interval: end < start
    for (int z3i = 0; z3i < SR_KK; z3i++)
    {
        SR_CAT(gsL_, SR_NAME)[base + 2 * z3i] = f32tof16(0.0) | (f32tof16(65000.0) << 16);
        SR_CAT(gsL_, SR_NAME)[base + 2 * z3i + 1] = f32tof16(1.0) | (f32tof16(0.0) << 16);
    }
#endif
    float tRef = s1B > s1A ? s1A : s2A;
    float cand = 0.0, contrib = 0.0, chords = 0.0, tiles = 0.0, capped = 0.0;
    float sumIn = 0.0, sumOut = 0.0, sumNodes = 0.0;
#if SR_COLLECT
    int2 ids[96];
    int nIds = 0;
    float overflow = 0.0;
#endif

    [loop]
    for (int sg = 0; sg < 2; sg++)
    {
        float tA = sg == 0 ? s1A : s2A, tB = sg == 0 ? s1B : s2B;
        if (!(tB > tA)) continue;
        float3 pA = FarChartV(v0 + tA * dir);
        float3 pB = FarChartV(v0 + tB * dir);
        float2 off = -_FarPeriod.x * floor(pA.xy * _FarPeriod.y);
        pA.xy += off;
        pB.xy += off;
        float wMax = coef * max(k0 + k1 * tA, k0 + k1 * tB);
        float reach = 0.7072 * wMax + _Sr.z;
        float tile = _Sr.y;
        int nt = (int)_Sr.x;
        float len = length(pB.xy - pA.xy);
        float want = ceil(len / (2.0 * tile));
        if (want > _Sr.w) capped = 1.0;
        float ncF = clamp(want, 1.0, _Sr.w);
        int nc = (int)ncF;
        int4 prevR = int4(1, 1, 0, 0);
        float3 p0 = pA;
        [loop]
        for (int c = 0; c < nc; c++)
        {
            float tc0 = tA + (tB - tA) * c / ncF, tc1 = tA + (tB - tA) * (c + 1) / ncF;
            float3 p1 = c + 1 == nc ? pB : FarChartV(v0 + tc1 * dir) + float3(off, 0.0);
            // the chunk track extended by one chunk on both sides (a site of a tile reached from this chunk lies near it)
            float2 eA = p0.xy - (p1.xy - p0.xy), eB = p1.xy + (p1.xy - p0.xy);
            float teA = tc0 - (tc1 - tc0), teB = tc1 + (tc1 - tc0);
            float2 rlo = min(p0.xy, p1.xy) - reach, rhi = max(p0.xy, p1.xy) + reach;
            int4 R = int4((int)floor(rlo.x / tile), (int)floor(rlo.y / tile), (int)floor(rhi.x / tile), (int)floor(rhi.y / tile));
            [loop]
            for (int ty = R.y; ty <= R.w; ty++)
            {
                [loop]
                for (int tx = R.x; tx <= R.z; tx++)
                {
                    if (tx >= prevR.x && tx <= prevR.z && ty >= prevR.y && ty <= prevR.w) continue;
                    tiles += 1.0;
                    int twx = ((tx % nt) + nt) % nt, twy = ((ty % nt) + nt) % nt;
                    float2 shift = float2(tx - twx, ty - twy) * tile;
                    uint tid = (uint)(twy * nt + twx);
                    uint cnt = _SrTileCount[tid];
                    [loop]
                    for (uint k = 0u; k < cnt; k++)
                    {
                        CloudSiteEntry e = _SrTiles[tid * SR_CAP + k];
                        CloudSite s = CloudSitesFromEntry(e);
                        s.xy += shift;
                        cand += 1.0;
                        float ext = max(s.semiMajor, s.semiMinor);
                        float2 sgv = eB - eA;
                        float sl2 = dot(sgv, sgv);
                        float tt = sl2 > 1e-6 ? saturate(dot(s.xy - eA, sgv) / sl2) : 0.5;
                        float2 dd = s.xy - (eA + tt * sgv);
                        float lim = ext + 0.7072 * wMax + 1.0;
                        if (dot(dd, dd) >= lim * lim) continue;
#if SR_COLLECT
                        if (nIds < 96)
                        {
                            ids[nIds] = int2(e.sx0, e.sy0);
                            nIds++;
                        }
                        else
                        {
                            overflow = 1.0;
                        }
                        continue;
#endif
                        // linearisation parameter t_s
                        float ts;
                        if (len > ext)
                        {
                            ts = clamp(lerp(teA, teB, tt), tA, tB);
                        }
                        else
                        {
                            float den = pA.z - pB.z;
                            ts = abs(den) > 1e-3 ? tA + (tB - tA) * saturate((pA.z - s.centreM) / den) : 0.5 * (tA + tB);
                        }
                        float3 vs = v0 + ts * dir;
                        float3 Pc = FarChartV(vs);
                        Pc.xy += off;
                        float3 D = FarChartJV(vs, dir);
                        float osc = k0 + k1 * ts;
                        float3 Jx = osc * FarChartJV(vs, ddx), Jy = osc * FarChartJV(vs, ddy);
                        // clip: NOT the central ray's segment (run 3: a sub-ray offset across a slant footprint crosses the shell at
                        // other t; clipping it to the central ray's [tA, tB] cut chords: pcp off_centre -47 %, limb -0.7..-1.6 %). Only
                        // t >= 0 (camera / ground point); the far end only where the ray has a second shell segment (grazing / limb).
                        float hiClip = (s2B > s2A) ? (sg == 0 ? s2A : MARCH_FAR) - ts : MARCH_FAR;
                        float loClip = (sg == 1) ? s1B - ts : -ts;
                        SrSite q = SrSiteSetup(s, float3(Pc.xy - s.xy, Pc.z - s.centreM), D, Jx, Jy, Pc.z, loClip, hiClip);
                        SrPerp pp = SrPerpOf(q);
                        int i0, i1, j0, j1;
                        if (!SrRangeBox(pp, sc, ax, u, vv, kf, i0, i1, j0, j1)) continue;
                        bool hitAny = false;
#if SR_NOCHORD
                        chords += (float)((i1 - i0 + 1) * (j1 - j0 + 1));
                        hitAny = q.qa < 0.0;
#else
                        [loop]
                        for (int jj = j0; jj <= j1; jj++)
                        {
                            float oy = ax * (jj + vv) - 0.5 * sc;
                            int ri0 = i0, ri1 = i1;
#if SR_ROW
                            if (!SrRangeRow(pp, oy, sc, ax, u, kf, ri0, ri1)) continue;
#endif
                            [loop]
                            for (int ii = ri0; ii <= ri1; ii++)
                            {
                                float ox = ax * (ii + u) - 0.5 * sc;
                                chords += 1.0;
                                float entry;
                                float L = SrChord(q, ox, oy, entry);
                                if (L > 0.0)
                                {
                                    hitAny = true;
                                    uint j = (uint)(jj * SR_K + ii);
#if SR_STORE == 0
                                    srT[j] += s.kappa * L;
#elif SR_STORE == 1
                                    SR_CAT(gsT_, SR_NAME)[base + j] += s.kappa * L;
#elif SR_STORE == 2
                                    {
                                        uint wi = base + (j >> 1);
                                        uint wd = SR_CAT(gsP_, SR_NAME)[wi];
                                        uint sh = (j & 1u) * 16u;
                                        float x = f16tof32((wd >> sh) & 0xffffu) + s.kappa * L;
                                        uint h = f32tof16(min(x, 60000.0));
                                        SR_CAT(gsP_, SR_NAME)[wi] = (wd & ~(0xffffu << sh)) | (h << sh);
                                    }
#elif SR_STORE == 3
                                    {
                                        // running-interval union: exact where an overlap involves the latest interval of the sub-ray
                                        uint w0 = SR_CAT(gsL_, SR_NAME)[base + 2 * j], w1 = SR_CAT(gsL_, SR_NAME)[base + 2 * j + 1];
                                        float tau = f16tof32(w0 & 0xffffu), tf = f16tof32(w0 >> 16);
                                        float ca = f16tof32(w1 & 0xffffu), cb = f16tof32(w1 >> 16);
                                        float a = ts + entry - tRef, bq = a + L;
                                        if (cb >= ca && a <= cb && bq >= ca)
                                        {
                                            float na = min(a, ca), nb = max(bq, cb);
                                            tau += s.kappa * ((nb - na) - (cb - ca));
                                            ca = na;
                                            cb = nb;
                                        }
                                        else
                                        {
                                            tau += s.kappa * L;
                                            ca = a;
                                            cb = bq;
                                        }
                                        tf = min(tf, a);
                                        SR_CAT(gsL_, SR_NAME)[base + 2 * j] = f32tof16(min(tau, 60000.0)) | (f32tof16(tf) << 16);
                                        SR_CAT(gsL_, SR_NAME)[base + 2 * j + 1] = f32tof16(ca) | (f32tof16(cb) << 16);
                                    }
#endif
                                }
                            }
                        }
#endif
                        if (hitAny)
                        {
                            contrib += 1.0;
#if SR_LIGHT
                            // the site's central chord interval (offset 0) as the light inputs' t range; nodes t_in + m / kappa
                            float ce;
                            float cl = SrChord(q, 0.0, 0.0, ce);
                            float tin = ts + ce, tout = tin + cl;
                            sumIn += tin;
                            sumOut += tout;
#if SR_LIGHT == 2
                            float kap = max(s.kappa, 1e-6);
                            sumNodes += min(tin + 0.5 / kap, tout) + min(tin + 1.5 / kap, tout) + min(tin + 3.0 / kap, tout);
#endif
#endif
                        }
                    }
                }
            }
            prevR = R;
            p0 = p1;
#if !SR_COLLECT && SR_STORE != 3
            // long tracks: stop once every sub-ray is opaque (tau > 9: T < 1.3e-4)
            if (nc > 1 && (c & 3) == 3)
            {
                float mn = 1e30;
                for (int zz = 0; zz < SR_KK; zz++)
                {
#if SR_STORE == 0
                    mn = min(mn, srT[zz]);
#elif SR_STORE == 1
                    mn = min(mn, SR_CAT(gsT_, SR_NAME)[base + zz]);
#elif SR_STORE == 2
                    mn = min(mn, f16tof32((SR_CAT(gsP_, SR_NAME)[base + (zz >> 1)] >> ((zz & 1) * 16)) & 0xffffu));
#endif
                }
                if (mn > 9.0) break;
            }
#endif
        }
    }

#if SR_COLLECT
    // REF's sub-rays (the patch's _FarRect.w per axis, REF's regular grid): every site with a chord must be among the candidates
    float misses = 0.0, withSite = 0.0;
    {
        int ns = (int)_FarRect.w;
        float a = _FarPeriod.w;
        float nP = _FarPeriod.z;
        for (int rj = 0; rj < ns; rj++)
        {
            for (int ri = 0; ri < ns; ri++)
            {
                float2 roff = 0.5 + ((float2(ri, rj) + 0.5) / ns - 0.5) * sc;
                float3 rd = MarchRay(float2(pixel) + roff);
                float rb = MarchB(rd);
                float r1A, r1B, r2A, r2B;
                FarSegments(rd, rb, r1A, r1B, r2A, r2B);
                bool anySite = false;
                [loop]
                for (int rs = 0; rs < 2; rs++)
                {
                    float tA = rs == 0 ? r1A : r2A, tB = rs == 0 ? r1B : r2B;
                    if (!(tB > tA)) continue;
                    float3 v = float3(dot(rd, _MarchPlaceE.xyz), dot(rd, _MarchPlaceN.xyz), dot(rd, _MarchPlaceU.xyz));
                    float vh = sqrt(v.x * v.x + v.y * v.y);
                    float dt = vh > 1e-6 ? 0.5 * a / vh : MARCH_FAR;
                    int2 prev = int2(0, 0);
                    bool first = true;
                    float t = tA;
                    [loop]
                    for (int it = 0; it < 8192; it++)
                    {
                        float3 P = MarchStubChart(t, rd, rb);
                        int2 cc = int2((int)floor(P.x / a), (int)floor(P.y / a));
                        if (first || cc.x != prev.x || cc.y != prev.y)
                        {
                            float3 D = FarChartDerivative(t, rd, rb);
                            for (int dy = -2; dy <= 2; dy++)
                            {
                                for (int dx = -2; dx <= 2; dx++)
                                {
                                    int2 cell = cc + int2(dx, dy);
                                    if (!first && abs(cell.x - prev.x) <= 2 && abs(cell.y - prev.y) <= 2) continue;
                                    bool act;
                                    CloudSite s = FarSiteAt(cell.x, cell.y, act);
                                    if (!act) continue;
                                    if (!(FarChord(s, P, D, tA - t, tB - t) > 0.0)) continue;
                                    anySite = true;
                                    int2 wid = int2(((cell.x % (int)nP) + (int)nP) % (int)nP, ((cell.y % (int)nP) + (int)nP) % (int)nP);
                                    bool found = false;
                                    for (int m = 0; m < nIds; m++)
                                        found = found || (ids[m].x == wid.x && ids[m].y == wid.y);
                                    if (!found) misses += 1.0;
                                }
                            }
                            prev = cc;
                            first = false;
                        }
                        if (t >= tB) break;
                        t = min(t + dt, tB);
                    }
                }
                if (anySite) withSite += 1.0;
            }
        }
    }
    _FarOut0[pixel] = float4(0.0, 0.0, 0.0, 0.0);
    _FarOut1[pixel] = float4(cand, tiles, 0.0, capped);
    _FarOut2[pixel] = float4(misses, (float)nIds, overflow, withSite);
#else
    // ---- finish
    float tSum = 0.0, tauSum = 0.0, rSum = 0.0, dSum = 0.0, aSum = 0.0;
    for (int zf = 0; zf < SR_KK; zf++)
    {
        float tau;
#if SR_STORE == 0
        tau = srT[zf];
#elif SR_STORE == 1
        tau = SR_CAT(gsT_, SR_NAME)[base + zf];
#elif SR_STORE == 2
        tau = f16tof32((SR_CAT(gsP_, SR_NAME)[base + (zf >> 1)] >> ((zf & 1) * 16)) & 0xffffu);
#else
        uint w0 = SR_CAT(gsL_, SR_NAME)[base + 2 * zf];
        tau = f16tof32(w0 & 0xffffu);
        float tf = f16tof32(w0 >> 16);
#endif
        float ex = exp(-tau);
        tSum += ex;
        tauSum += tau;
#if SR_LIGHT
        // placeholder two-stream of a conservative slab (g 0.85): R = (1 - g) tau / (2 + (1 - g) tau), the per-sub-ray light work
        float ts2 = (1.0 - MARCH_G) * tau;
        rSum += ts2 / (2.0 + ts2);
        if (tau > 0.0)
        {
            dSum += (1.0 - ex) * (tRef + tf);
            aSum += 1.0 - ex;
        }
#endif
    }
    float inv = 1.0 / SR_KK;
    _FarOut0[pixel] = float4(1.0 - tSum * inv, tauSum * inv, contrib, chords);
    _FarOut1[pixel] = float4(cand, tiles, aSum > 0.0 ? dSum / aSum : 0.0, capped);
#if SR_LIGHT
    float cn = max(contrib, 1.0);
    _FarOut2[pixel] = float4(rSum * inv, sumIn / cn, sumOut / cn, sumNodes / cn);
#else
    _FarOut2[pixel] = float4(0.0, 0.0, 0.0, 0.0);
#endif
#endif
}

#undef SR_KK
