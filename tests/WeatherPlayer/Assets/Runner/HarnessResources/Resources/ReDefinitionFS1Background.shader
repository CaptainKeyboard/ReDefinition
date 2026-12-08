// S0 FS1 player scene fs1-field: the background the field march is composited over (a test stand-in for KSP's cameras and Scatterer's
// sky, not product code). Pass 0: colour + Camera 00's hardware depth (reversed Z): the body sphere as sea, lit by the stand-in sun
// (Lambert x sea colour), and above the horizon a STAND-IN SKY gradient (zenith colour to a lighter horizon, by the ray's elevation at the
// camera); black space above the atmosphere (camera altitude > _Sky.w). Pass 1: the scaled-space camera's depth (ColorMask 0).
// Geometry from CloudMarchCore.cginc (the same body frame and two-float camera as the march).
Shader "Hidden/ReDefinition/FS1Background"
{
    CGINCLUDE
    #pragma target 5.0
    #include "UnityCG.cginc"
    #include "../../../Linked/Resources/CloudMarchCore.cginc"

    float4 _Depth00Range;       // near, far (m)
    float4 _DepthScaledRange;   // near, far (scaled units), scale factor
    float4 _Sea;                // sea colour (display law)
    float4 _SkyZenith;          // rgb zenith colour (display law)
    float4 _SkyHorizon;         // rgb horizon colour
    float4 _Sky;                // x camera altitude (m), y fade-out altitude (m): above it space is black, zw 0
    float4 _SunBody;            // xyz sun direction in the body frame, w 0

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
                float3 up = normalize(_MarchCamHi.xyz + _MarchCamLo.xyz);
                float elev = dot(d, up);
                float air = saturate(1.0 - _Sky.x / max(_Sky.y, 1.0));
                float3 sky = lerp(_SkyHorizon.rgb, _SkyZenith.rgb, pow(saturate(elev), 0.5)) * air;
                float4 c = float4(sky, 1.0);
                if (hit)
                {
                    float3 p = (_MarchCamHi.xyz + t0 * d) + _MarchCamLo.xyz;
                    float lambert = saturate(dot(normalize(p), _SunBody.xyz));
                    c = float4(_Sea.rgb * (0.25 + 0.75 * lambert), 1.0);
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
    }
}
