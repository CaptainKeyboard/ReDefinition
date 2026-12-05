// S0 package P04b (design study, player only): candidate designs of the Cu site query priced with P04's T3 harness (1707 x 960, 64 samples
// per pixel over the cloud shell, w_f = theta_disp t, empty kernel subtracted). Nothing here is product code: the product's site kernel is
// CloudSites.cginc (P03, unchanged); the candidates below are study copies of its scan with one change each.
//   pass 0  empty (loop, positions, footprint)                                 as P04
//   pass 1  REF: P03's CloudSitesCumulusSample, the record from _StudyRec       the baseline
//   pass 2  (a): the I1 record block (2 x 2 texels) loaded ONCE per sample, the record at each site centre bilinear in ALU (fallback to the
//           per-cell sample when the scanned centres span more than one bilinear cell); the key prefix (seed, group, phase) once per sample
//           and the column hash once per column (same keys, same sites)
//   pass 3  (a) + (e): (a) with the exact overlap fast paths (box wholly outside / inside the ellipse in the mapped space)
//   pass 4  (b): per-lattice-cell lists of the ACTIVE sites (built on the CPU when I1 changes), only the cells the footprint box touches;
//           each site processed once (at the first cell of its range inside the box's range); P03's overlap unchanged
//   pass 5  (b) + (e)
//   pass 6  (c): PCP: realised column pyramid (c_col, m1, m2 per lattice cell, parents = means of children) read trilinearly at the
//           footprint's level + P3-v4 2.3's vertical rule (size-averaged cross-section profile); orbit footprint only
//   pass 7  values (not timed): per pixel the D3-P02 march transmittance T, the column total sum c_vol k Delta, max c_vol, mean c_vol for
//           the candidate in _Mode (1-6), to compare each candidate with REF
Shader "Hidden/ReDefinition/S0SiteStudy"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        CGINCLUDE
        #pragma target 5.0
        #include "UnityCG.cginc"

        Texture2D<float4> _StudyRec;    // the Cu record (amount, base m, top m, kappa 1/m) per texel, RGBAHalf, bilinear clamp
        SamplerState study_linear_clamp_sampler;
        SamplerState study_trilinear_clamp_sampler;
        float4 _StudyRecMap;           // x0, y0 (m), 1 / texel (1/m), texel (m)
        float4 _StudyRecSize;           // nx, ny, 1 / (texel nx), 1 / (texel ny)

        float4 StudyRecord(float2 xy)
        {
            return _StudyRec.SampleLevel(study_linear_clamp_sampler, (xy - _StudyRecMap.xy) * _StudyRecSize.zw, 0);
        }

        #define CLOUD_SITES_CU_RECORD(xy) StudyRecord(xy)
        #include "../../../Linked/Resources/CloudSites.cginc"
        #include "../../../Linked/Resources/CoverageMarch.cginc"

        StructuredBuffer<float> _QTable;
        float4 _CamPos;     // local metres
        float4 _CamRight;   // xyz, tan(half fov x) in w
        float4 _CamUp;      // xyz, tan(half fov y) in w
        float4 _CamFwd;
        float4 _Shell;      // z lo, z hi, t near, t far
        float4 _Sites;      // seed (its 32 bits as the float's bits: asuint), phase, spacing m, theta_disp (rad per m of distance)
        float4 _March;      // L_v (m), 0, 0, 0
        float _Mode;

        struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

        v2f vert(appdata_img v)
        {
            v2f o;
            o.pos = UnityObjectToClipPos(v.vertex);
            o.uv = v.texcoord;
            return o;
        }

        uint Hash(uint x)
        {
            x ^= x >> 16; x *= 0x7feb352du; x ^= x >> 15; x *= 0x846ca68bu; x ^= x >> 16;
            return x;
        }

        void Ray(float2 uv, out float3 o, out float3 d, out float t0, out float t1)
        {
            float2 s = uv * 2.0 - 1.0;
            o = _CamPos.xyz;
            d = normalize(_CamFwd.xyz + s.x * _CamRight.w * _CamRight.xyz + s.y * _CamUp.w * _CamUp.xyz);
            float a = (_Shell.x - o.z) / (abs(d.z) > 1e-6 ? d.z : 1e-6);
            float b = (_Shell.y - o.z) / (abs(d.z) > 1e-6 ? d.z : 1e-6);
            t0 = max(min(a, b), _Shell.z);
            t1 = min(max(a, b), _Shell.w);
            if (!(t1 > t0))
            {
                t0 = _Shell.z;
                t1 = _Shell.z + 1.0;
            }
        }

        // ------------------------------------------------------------ REF: P03's scan as it was before P04c (study copy)
        // P04c removed CloudSitesCumulusSample and the CLOUD_SITES_CU_RECORD hook from CloudSites.cginc (DECISIONS D3-P04b); the study keeps
        // its reference here: hardware-filtered record per scanned cell, kappa of the last contributing site. CloudSitesEllipseBoxCover now
        // carries the (e) shortcuts for w_f <= 8 m, so a re-run of this study no longer separates (b) from (b)+(e) there.
        CloudSiteHead StudyRefHead(uint seed, uint phase, int ix, int iy, float spacingM)
        {
            CloudSiteHead h;
            h.key = CloudSitesCellKey(seed, CLOUD_SITES_GROUP_CU, phase, ix, iy);
            h.xy = (float2(ix, iy) + float2(CloudSitesUniform(h.key, 0u), CloudSitesUniform(h.key, 1u))) * spacingM;
            h.rank = CloudSitesUniform(h.key, 5u);
            h.cu = StudyRecord(h.xy);
            h.active = h.cu.x > 0.0 && h.rank < CloudSitesActivationProbability(_QTable, h.cu.x);
            return h;
        }

        float4 StudyRefSample(uint seed, uint phase, float spacingM, float3 p, float wF, float3 v)
        {
            float reach = 0.5 / CLOUD_SITES_SPACING_PER_DIAMETER * CLOUD_SITES_SIZE_MAX * sqrt(CLOUD_SITES_ASPECT_MAX) * spacingM + 0.7072 * wF;
            int x0 = (int)floor((p.x - reach) / spacingM);
            int x1 = (int)floor((p.x + reach) / spacingM);
            int y0 = (int)floor((p.y - reach) / spacingM);
            int y1 = (int)floor((p.y + reach) / spacingM);
            float clear = 1.0, wSum = 0.0, lSum = 0.0, kappa = 0.0, bMax = 0.0;
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    CloudSiteHead h = StudyRefHead(seed, phase, ix, iy, spacingM);
                    float b = CloudSitesBaseStep(p.z, h.cu.y, wF);
                    if (h.active && b > 0.0)
                    {
                        CloudSite s = CloudSitesCumulusBuild(h, spacingM);
                        float lat = CloudSitesLateralCover(s, p, wF);
                        if (lat > 0.0)
                        {
                            bMax = max(bMax, b);
                            clear *= 1.0 - lat;
                            wSum += b * lat;
                            lSum += b * lat * CloudSitesChord(s, v);
                            kappa = s.kappa;
                        }
                    }
                }
            }
            return float4(bMax * (1.0 - clear), kappa, 0.0, wSum > 0.0 ? lSum / wSum : 0.0);
        }

        // ------------------------------------------------------------ (e) exact overlap fast paths
        // The box (side wF, centre d) maps to the unit-disc space by a linear map whose largest stretch is 1 / min(a, b), so every mapped box
        // point lies within rho = sqrt(2) (wF / 2) / min(a, b) of the mapped centre m: |m| >= 1 + rho -> no overlap (0); |m| + rho <= 1 ->
        // the box wholly inside (1). Otherwise P03's exact path. Exact where it fires (P03's path gives 0 / 1 there up to float rounding).
        float StudyEllipseBoxCoverFast(float2 d, float2 axis, float a, float b, float wF)
        {
            float r = 0.0;
            if (a > CLOUD_SITES_TINY && b > CLOUD_SITES_TINY)
            {
                if (wF <= CLOUD_SITES_TINY)
                {
                    r = CloudSitesEllipseRadius2(d, axis, a, b) < 1.0 ? 1.0 : 0.0;
                }
                else
                {
                    float2 m = CloudSitesMapCorner(d, axis, a, b);
                    float rho = 0.70710678 * wF / min(a, b);
                    float len = length(m);
                    if (len >= 1.0 + rho)
                        r = 0.0;
                    else if (len + rho <= 1.0)
                        r = 1.0;
                    else
                        r = CloudSitesEllipseBoxCover(d, axis, a, b, wF);
                }
            }
            return r;
        }

        float StudyLateralCover(CloudSite s, float3 p, float wF, bool fast)
        {
            float r = 0.0;
            if (p.z < s.topM)
            {
                float k = CloudSitesCrossSectionScale(s, p.z);
                if (k > 0.0)
                {
                    if (fast)
                        r = StudyEllipseBoxCoverFast(p.xy - s.xy, s.axis, s.semiMajor * k, s.semiMinor * k, wF);
                    else
                        r = CloudSitesEllipseBoxCover(p.xy - s.xy, s.axis, s.semiMajor * k, s.semiMinor * k, wF);
                }
            }
            return r;
        }

        // ------------------------------------------------------------ (a) record block once per sample, hash prefix hoisted
        float4 StudySampleA(float3 p, float wF, float3 v, bool fast)
        {
            uint seed = asuint(_Sites.x);
            uint phase = (uint)_Sites.y;
            float spacingM = _Sites.z;
            float reach = 0.5 / CLOUD_SITES_SPACING_PER_DIAMETER * CLOUD_SITES_SIZE_MAX * sqrt(CLOUD_SITES_ASPECT_MAX) * spacingM + 0.7072 * wF;
            int x0 = (int)floor((p.x - reach) / spacingM);
            int x1 = (int)floor((p.x + reach) / spacingM);
            int y0 = (int)floor((p.y - reach) / spacingM);
            int y1 = (int)floor((p.y + reach) / spacingM);

            // The scanned centres lie in [x0, x1 + 1) x [y0, y1 + 1) spacings; one bilinear cell of the record map holds them all when the
            // texel-centre grid coordinate of both corners has the same floor (then the 2 x 2 block below is the hardware filter's support).
            float2 g0 = (float2(x0, y0) * spacingM - _StudyRecMap.xy) * _StudyRecMap.z - 0.5;
            float2 g1 = (float2(x1 + 1, y1 + 1) * spacingM - _StudyRecMap.xy) * _StudyRecMap.z - 0.5;
            int2 i0 = (int2)floor(g0);
            int2 i1 = (int2)floor(g1);
            bool block = i0.x == i1.x && i0.y == i1.y && i0.x >= 0 && i0.y >= 0 && i0.x + 1 < (int)_StudyRecSize.x && i0.y + 1 < (int)_StudyRecSize.y;
            float4 t00 = 0.0, t10 = 0.0, t01 = 0.0, t11 = 0.0;
            [branch] if (block)
            {
                t00 = _StudyRec.Load(int3(i0, 0));
                t10 = _StudyRec.Load(int3(i0 + int2(1, 0), 0));
                t01 = _StudyRec.Load(int3(i0 + int2(0, 1), 0));
                t11 = _StudyRec.Load(int3(i0 + int2(1, 1), 0));
            }

            uint pre = CloudSitesMix(CloudSitesMix(CloudSitesMix(seed) ^ CLOUD_SITES_GROUP_CU) ^ phase);
            float clear = 1.0, wSum = 0.0, lSum = 0.0, kappa = 0.0, bMax = 0.0;
            for (int ix = x0; ix <= x1; ix++)
            {
                uint hx = CloudSitesMix(pre ^ asuint(ix));
                for (int iy = y0; iy <= y1; iy++)
                {
                    CloudSiteHead h;
                    h.key = CloudSitesMix(hx ^ asuint(iy));
                    h.xy = (float2(ix, iy) + float2(CloudSitesUniform(h.key, 0u), CloudSitesUniform(h.key, 1u))) * spacingM;
                    h.rank = CloudSitesUniform(h.key, 5u);
                    [branch] if (block)
                    {
                        float2 f = (h.xy - _StudyRecMap.xy) * _StudyRecMap.z - 0.5 - float2(i0);
                        h.cu = lerp(lerp(t00, t10, f.x), lerp(t01, t11, f.x), f.y);
                    }
                    else
                    {
                        h.cu = StudyRecord(h.xy);
                    }
                    h.active = h.cu.x > 0.0 && h.rank < CloudSitesActivationProbability(_QTable, h.cu.x);
                    float b = CloudSitesBaseStep(p.z, h.cu.y, wF);
                    if (h.active && b > 0.0)
                    {
                        CloudSite s = CloudSitesCumulusBuild(h, spacingM);
                        float lat = StudyLateralCover(s, p, wF, fast);
                        if (lat > 0.0)
                        {
                            bMax = max(bMax, b);
                            clear *= 1.0 - lat;
                            wSum += b * lat;
                            lSum += b * lat * CloudSitesChord(s, v);
                            kappa = s.kappa;
                        }
                    }
                }
            }
            return float4(bMax * (1.0 - clear), kappa, 0.0, wSum > 0.0 ? lSum / wSum : 0.0);
        }

        // ------------------------------------------------------------ (b) per-cell lists of the active sites
        struct StudySite
        {
            float4 xyAxis;      // centre x, y (m), cos, sin of the major axis
            float4 shape;       // semi-major, semi-minor of the widest cross-section (m), base, top (m)
            float kappa;
            int sx0;            // first lattice cell of the site's bounding box (absolute cell index)
            int sy0;
            float pad;
        };
        StructuredBuffer<StudySite> _ListSites;
        StructuredBuffer<uint> _ListHeads;   // per lattice cell: offset << 8 | count
        float4 _ListGrid;                    // first cell x, first cell y, cells x, cells y

        float4 StudySampleB(float3 p, float wF, float3 v, bool fast)
        {
            float spacingM = _Sites.z;
            float hw = 0.5 * wF;
            int cx0 = (int)floor((p.x - hw) / spacingM);
            int cx1 = (int)floor((p.x + hw) / spacingM);
            int cy0 = (int)floor((p.y - hw) / spacingM);
            int cy1 = (int)floor((p.y + hw) / spacingM);
            int gx0 = (int)_ListGrid.x, gy0 = (int)_ListGrid.y, gnx = (int)_ListGrid.z, gny = (int)_ListGrid.w;
            int lx0 = max(cx0, gx0), lx1 = min(cx1, gx0 + gnx - 1);
            int ly0 = max(cy0, gy0), ly1 = min(cy1, gy0 + gny - 1);
            float clear = 1.0, wSum = 0.0, lSum = 0.0, kappa = 0.0, bMax = 0.0;
            for (int iy = ly0; iy <= ly1; iy++)
            {
                for (int ix = lx0; ix <= lx1; ix++)
                {
                    uint head = _ListHeads[(iy - gy0) * gnx + (ix - gx0)];
                    uint off = head >> 8;
                    uint n = head & 255u;
                    for (uint k = 0; k < n; k++)
                    {
                        StudySite r = _ListSites[off + k];
                        // Each site once: at the first cell of (its cell range) x (the box's cell range).
                        if (max(cx0, r.sx0) != ix || max(cy0, r.sy0) != iy)
                            continue;
                        float b = CloudSitesBaseStep(p.z, r.shape.z, wF);
                        if (b > 0.0)
                        {
                            float hh = max(r.shape.w - r.shape.z, CLOUD_SITES_TINY);
                            CloudSite s;
                            s.xy = r.xyAxis.xy;
                            s.axis = r.xyAxis.zw;
                            s.semiMajor = r.shape.x;
                            s.semiMinor = r.shape.y;
                            s.baseM = r.shape.z;
                            s.topM = r.shape.w;
                            s.centreM = r.shape.z + CLOUD_SITES_CENTRE_FRACTION * hh;
                            s.semiVertical = (1.0 - CLOUD_SITES_CENTRE_FRACTION) * hh;
                            s.kappa = r.kappa;
                            s.rank = 0.0;
                            s.active = true;
                            float lat = StudyLateralCover(s, p, wF, fast);
                            if (lat > 0.0)
                            {
                                bMax = max(bMax, b);
                                clear *= 1.0 - lat;
                                wSum += b * lat;
                                lSum += b * lat * CloudSitesChord(s, v);
                                kappa = s.kappa;
                            }
                        }
                    }
                }
            }
            return float4(bMax * (1.0 - clear), kappa, 0.0, wSum > 0.0 ? lSum / wSum : 0.0);
        }

        // ------------------------------------------------------------ (c) PCP at the footprint level + vertical rule
        Texture2D<float4> _Pcp;     // per lattice cell: c_col (random-overlap union of projected footprint covers), m1, m2 of the column
                                    // optical depth over the cell; mips = means of the children
        Texture2D<float> _Prof;     // size-averaged cross-section profile a(z_rel) / a_max over z_rel in [-0.5, 1] (z_rel = (z - base) / depth)
        float4 _PcpMap;             // x0, y0 (m), 1 / (spacing nx), 1 / (spacing ny)
        float4 _PcpLod;             // 1 / spacing, top lod, integral of a / a_max over z_rel [0, 1], lod offset

        float4 StudySampleC(float3 p, float wF, float3 v)
        {
            float4 rec = StudyRecord(p.xy);
            float lod = clamp(log2(max(wF, 1e-3) * _PcpLod.x) + _PcpLod.w, 0.0, _PcpLod.y);
            float4 col = _Pcp.SampleLevel(study_trilinear_clamp_sampler, (p.xy - _PcpMap.xy) * _PcpMap.zw, lod);
            float depth = max(rec.z - rec.y, 1e-3);
            float zr = (p.z - rec.y) / depth;
            float u = saturate((zr + 0.5) / 1.5);
            float prof = _Prof.SampleLevel(study_linear_clamp_sampler, float2(u * (95.0 / 96.0) + 0.5 / 96.0, 0.5), 0);
            prof = zr <= 1.0 ? prof : 0.0;
            float b = CloudSitesBaseStep(p.z, rec.y, wF);
            float colDepth = depth * _PcpLod.z;
            float c = b * col.x * prof;
            float k = (col.x > 1e-6) ? col.y / (col.x * colDepth) : 0.0;
            float r = (col.x > 1e-6 && col.y > 1e-9) ? max(0.0, col.z * col.x / (col.y * col.y) - 1.0) : 0.0;
            return float4(c, k, r, colDepth / max(abs(v.z), 1e-3));
        }

        // ------------------------------------------------------------ dispatch
        #define SAMPLES 64

        float4 Candidate(int mode, float3 p, float wF, float3 d)
        {
            float4 s = 0.0;
            [branch] if (mode == 1)
                s = StudyRefSample(asuint(_Sites.x), (uint)_Sites.y, _Sites.z, p, wF, d);
            else if (mode == 2)
                s = StudySampleA(p, wF, d, false);
            else if (mode == 3)
                s = StudySampleA(p, wF, d, true);
            else if (mode == 4)
                s = StudySampleB(p, wF, d, false);
            else if (mode == 5)
                s = StudySampleB(p, wF, d, true);
            else if (mode == 6)
                s = StudySampleC(p, wF, d);
            return s;
        }

        float4 March(float2 uv, float4 sv, int mode)
        {
            float3 o, d;
            float t0, t1;
            Ray(uv, o, d, t0, t1);
            float delta = (t1 - t0) / SAMPLES;
            uint px = (uint)sv.x + (uint)sv.y * 4099u;
            float jitter = (Hash(px) >> 8) * (1.0 / 16777216.0);
            float4 acc = 0.0;
            [loop]
            for (int i = 0; i < SAMPLES; i++)
            {
                float t = t0 + (i + jitter) * delta;
                float3 p = o + t * d;
                float wF = _Sites.w * t;
                if (mode == 0)
                    acc += float4(p * 1e-6, wF);
                else
                    acc += Candidate(mode, p, wF, d);
            }
            return acc * (1.0 / SAMPLES);
        }

        // Values for the comparison: T of the D3-P02 march (no light, no media), sum c_vol k Delta, max c_vol, mean c_vol.
        float4 Values(float2 uv, float4 sv, int mode)
        {
            float3 o, d;
            float t0, t1;
            Ray(uv, o, d, t0, t1);
            float delta = (t1 - t0) / SAMPLES;
            uint px = (uint)sv.x + (uint)sv.y * 4099u;
            float jitter = (Hash(px) >> 8) * (1.0 / 16777216.0);
            CoverageMarchState st = CoverageMarchStart();
            CoverageMedia none = CoverageMediaNone();
            float alpha = CoverageMarchOverlapAlpha(delta * abs(d.z), _March.x, 0.0, 1e30);
            float total = 0.0, cMax = 0.0, cSum = 0.0;
            float T = 1.0;
            [loop]
            for (int i = 0; i < SAMPLES; i++)
            {
                float t = t0 + (i + jitter) * delta;
                float3 p = o + t * d;
                float wF = _Sites.w * t;
                float4 s = Candidate(mode, p, wF, d);
                CoverageSample x;
                x.cVol = s.x;
                x.k = s.y;
                x.r = s.z;
                x.lPar = max(s.w, 1e-3);
                x.omega0 = 1.0;
                CoverageStepResult res = CoverageMarchStep(st, x, delta, alpha, float3(0.0, 0.0, 0.0), none);
                T = res.T;
                total += s.x * s.y * delta;
                cMax = max(cMax, s.x);
                cSum += s.x;
            }
            return float4(T, total, cMax, cSum * (1.0 / SAMPLES));
        }
        ENDCG

        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 0); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 1); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 2); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 3); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 4); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 5); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 6); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return Values(i.uv, i.pos, (int)(_Mode + 0.5)); }
            ENDCG }
    }
}
