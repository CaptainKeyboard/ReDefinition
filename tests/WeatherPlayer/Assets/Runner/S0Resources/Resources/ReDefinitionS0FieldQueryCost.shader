// S0 P04 T3 (P3-v4 3.4 T3, P9-v4 3.4): the cost of the field query of variant (i) and of P03's Cu site query per sample, at D2's internal
// resolution. A measuring shader of the player only (tests/WeatherPlayer/Assets/Runner/S0FieldQueryCostScene.cs); the query code is the
// product's (unity/Assets/ReDefinitionAtmospheres/Shaders/FieldQueryProcedural.cginc, CloudSites.cginc, linked into Assets/Linked/Resources).
// Per pixel: a ray of the view through the cloud shell [_Shell.x, _Shell.y], 64 samples evenly over the shell segment (per-pixel jitter),
// w_f = theta_disp t (F4's w_lvl, P3-v4 2.0), Delta = segment / 64. Every pixel evaluates exactly 64 samples, so ps per query =
// (pass ms - empty ms) / (pixels x 64). Pass 0: empty (loop, positions, footprint, a cheap accumulation); 1: variant (i) query (no sites);
// 2: the Cu site query alone (S0 P04c: CloudSitesListSample over the GPU-built active-site lists); 3: the full sample (query + site query
// where a Sites genus is listed + combine); 4: parity: pixel i evaluates the query at _Points[i] and writes P0's (cTex, kIn, r, cObj);
// 5: site parity (P04c): pixel i evaluates CloudSitesListSample at _Points[i] (xyz, w_f in w) along _SiteDir and writes (c_vol, k, 0, L_par).
Shader "Hidden/ReDefinition/S0FieldQueryCost"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        CGINCLUDE
        #pragma target 5.0
        #include "UnityCG.cginc"
        #include "../../../Linked/Resources/FieldQueryProcedural.cginc"
        #include "../../../Linked/Resources/CloudSites.cginc"

        StructuredBuffer<float4> _Points;
        StructuredBuffer<CloudSiteEntry> _SiteEntries;
        ByteAddressBuffer _SiteHeads;
        float4 _SiteListGrid;   // first list cell x, y, cells x, y (SiteListLayout.Grid)
        float4 _SiteDir;        // the site parity pass' unit ray direction
        float4 _CamPos;     // local metres
        float4 _CamRight;   // xyz, tan(half fov x) in w
        float4 _CamUp;      // xyz, tan(half fov y) in w
        float4 _CamFwd;
        float4 _Shell;      // z lo, z hi, t near, t far
        float4 _Sites;      // 0, 0, spacing m, theta_disp (rad per m of distance); the seed reaches only the list build (uint buffer)
        float4 _Target;     // width, height

        float4 SiteQuery(float3 p, float wF, float3 d)
        {
            return CloudSitesListSample(_SiteEntries, _SiteHeads, _SiteListGrid, _Sites.z, p, wF, d);
        }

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

        // The view ray of a pixel and its shell segment [t0, t1].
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

        #define SAMPLES 64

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
                {
                    acc += float4(p * 1e-6, wF);
                }
                else if (mode == 1)
                {
                    FqResult q = FieldQueryProcedural(p, wF, delta, d);
                    acc += float4(q.p0.cTex * q.p0.cObj, q.p0.kIn, q.p1.cTex * q.p1.cObj, q.p0.r + q.p0.lPar + q.p1.kIn);
                }
                else if (mode == 2)
                {
                    acc += SiteQuery(p, wF, d);
                }
                else
                {
                    FqResult q = FieldQueryProcedural(p, wF, delta, d);
                    float4 site = 0.0;
                    if ((q.count > 0 && q.p0.kind == FQ_KIND_SITES) || (q.count > 1 && q.p1.kind == FQ_KIND_SITES))
                        site = SiteQuery(p, wF, d);
                    acc += FieldQueryCombine(q, site.x, site.w);
                }
            }
            return acc * (1.0 / SAMPLES);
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
            float4 frag(v2f i) : SV_Target
            {
                uint idx = (uint)i.pos.x + (uint)i.pos.y * (uint)_Target.x;
                float4 pt = _Points[idx];
                FqResult q = FieldQueryProcedural(pt.xyz, pt.w, pt.w, float3(0.0, 0.0, -1.0));
                return float4(q.p0.cTex, q.p0.kIn, q.p0.r, q.p0.cObj + 10.0 * q.count);
            }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                uint idx = (uint)i.pos.x + (uint)i.pos.y * (uint)_Target.x;
                float4 pt = _Points[idx];
                return SiteQuery(pt.xyz, pt.w, _SiteDir.xyz);
            }
            ENDCG }
    }
}
