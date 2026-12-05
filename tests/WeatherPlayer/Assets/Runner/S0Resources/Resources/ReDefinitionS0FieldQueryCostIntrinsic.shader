// S0 P04c attempt 2, cost split of the explicit atan2: the harness of ReDefinitionS0FieldQueryCost.shader (same ray, samples, jitter and
// site / full modes) compiled with CLOUD_SITES_MEASURE_INTRINSIC_ATAN2, i.e. CloudSitesSector on fxc's atan2 intrinsic (attempt 2's
// shortcut placement, attempt 1's atan2). Timed in the same run as the production form (S0FieldQueryCostScene, cells *_atan_intrinsic).
// Pass 0: empty; 1: site query alone; 2: full sample.
Shader "Hidden/ReDefinition/S0FieldQueryCostIntrinsic"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        CGINCLUDE
        #pragma target 5.0
        #define CLOUD_SITES_MEASURE_INTRINSIC_ATAN2 1
        #include "UnityCG.cginc"
        #include "../../../Linked/Resources/FieldQueryProcedural.cginc"
        #include "../../../Linked/Resources/CloudSites.cginc"

        StructuredBuffer<CloudSiteEntry> _SiteEntries;
        ByteAddressBuffer _SiteHeads;
        float4 _SiteListGrid;
        float4 _CamPos;
        float4 _CamRight;
        float4 _CamUp;
        float4 _CamFwd;
        float4 _Shell;
        float4 _Sites;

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
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 2); }
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target { return March(i.uv, i.pos, 3); }
            ENDCG }
    }
}
