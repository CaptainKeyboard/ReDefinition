// S0 P05 player scene s0-march: the plain background the march is composited over (a test stand-in for KSP's cameras, not product code).
// Pass 0: colour (sea-coloured body sphere, black space) + Camera 00's hardware depth (reversed Z, written for every pixel; 0 = nothing
//         within Camera 00's far plane). Pass 1: the scaled-space camera's hardware depth of the same body at 1 / scale (ColorMask 0).
// Pass 2: TRANSPARENT PROBE: a full-screen "transparent" at eye depth _Probe.x drawn with the nearer-or-equal test against the depth after
//         F4's depth write (FT4-T-type check of P4-v4 "Transparent objects behind and in clouds"); writes 1 where it is drawn.
// The geometry uses CloudMarch.cginc's constants and ray (the same body frame and two-float camera as the march).
Shader "Hidden/ReDefinition/S0MarchBackground"
{
    CGINCLUDE
    #pragma target 5.0
    #include "UnityCG.cginc"
    #include "../../../Linked/Resources/CloudMarch.cginc"

    float4 _Depth00Range;       // near, far (m)
    float4 _DepthScaledRange;   // near, far (scaled units), scale factor
    float4 _Sea;                // body colour (gamma)
    float4 _Space;              // background colour where no body
    float4 _Probe;              // x eye depth of the transparent probe (m)

    struct v2f { float4 pos : SV_POSITION; };

    v2f vert(uint id : SV_VertexID)
    {
        v2f o;
        float2 corner = float2((id << 1) & 2, id & 2);
        o.pos = float4(corner * 2.0 - 1.0, 0.5, 1.0);
        return o;
    }

    float EyeToReversed(float z, float n, float f)
    {
        return n / (f - n) * (f / z - 1.0);
    }
    ENDCG

    SubShader
    {
        Pass
        {
            Cull Off ZWrite On ZTest Always
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i, out float depth : SV_Depth) : SV_Target
            {
                float3 d = MarchRay(floor(i.pos.xy) + 0.5);
                float b = MarchB(d);
                float t0, t1;
                bool hit = MarchSphere(d, b, _MarchShellR.z, _MarchShellC.z, t0, t1) && t0 > 0.0;
                float z = t0 * dot(d, _MarchCamFwd.xyz);
                depth = (hit && z < _Depth00Range.y) ? EyeToReversed(max(z, _Depth00Range.x), _Depth00Range.x, _Depth00Range.y) : 0.0;
                float4 c = _Space;
                if (hit)
                {
                    float3 p = (_MarchCamHi.xyz + t0 * d) + _MarchCamLo.xyz;
                    float mu = saturate(-dot(normalize(p), d));
                    c = float4(_Sea.rgb * (0.55 + 0.45 * mu), 1.0);
                }
                return c;
            }
            ENDCG
        }

        Pass
        {
            Cull Off ZWrite On ZTest Always ColorMask 0
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i, out float depth : SV_Depth) : SV_Target
            {
                float3 d = MarchRay(floor(i.pos.xy) + 0.5);
                float s = _DepthScaledRange.z;
                float3 o = (_MarchCamHi.xyz + _MarchCamLo.xyz) / s;
                float r = _MarchShellR.z / s;
                float b = dot(o, d);
                float c = dot(o, o) - r * r;
                float disc = b * b - c;
                float t = disc >= 0.0 ? -b - sqrt(disc) : -1.0;
                float z = t * dot(d, _MarchCamFwd.xyz);
                depth = (t > 0.0 && z < _DepthScaledRange.y) ? EyeToReversed(max(z, _DepthScaledRange.x), _DepthScaledRange.x, _DepthScaledRange.y) : 0.0;
                return 0.0;
            }
            ENDCG
        }

        Pass
        {
            // "LEqual" = nearer or equal passes (Unity flips it to GREATER_EQUAL on reversed-Z D3D11).
            Cull Off ZWrite Off ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i, out float depth : SV_Depth) : SV_Target
            {
                depth = EyeToReversed(_Probe.x, _Depth00Range.x, _Depth00Range.y);
                return 1.0;
            }
            ENDCG
        }
    }
}
