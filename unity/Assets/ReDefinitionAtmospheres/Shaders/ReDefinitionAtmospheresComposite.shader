// F4's full-screen passes around the march (S0 P05; P4-v4 3.4 DS1, "Transparent objects behind and in clouds", R28 MV by contribution,
// WP2, WP5 one-depth form; DECISIONS D12; G0-RESULTS C02 cameras / depth, C05 Gamma ARGBHalf target). Hosts: the player scenes
// s0-march and fs8-field, the game's S0 field host (P07).
// Pass 0 MERGED DISTANCE (DS1): R32F linear metres along the pixel's ray = min(Camera 00's depth, the scaled-space camera's depth x the
//        scale factor, the body sphere's entry (S0 P09-CHECK N4)); a cleared depth (reversed Z: 0) = no geometry = MARCH_FAR. Reversed-Z decode z = f n / (depth (f - n) + n) (Reed
//        2015), t = z / dot(ray, forward).
// Pass 1 DEPTH WRITE before the transparent queue: d_c into the camera's hardware depth where a >= 0.5 (SV_Depth, ZWrite On, ColorMask 0,
//        nearer-or-equal test: the nearer of scene and cloud stays); nothing where d_c lies beyond Camera 00's far plane.
// Pass 2 ONE-DEPTH COMPOSITE into the Gamma ARGBHalf target: final = (1 - a) B + C_fog (Blend One OneMinusSrcAlpha). The per-step form
//        with aerial perspective is P33's (P6's law); this is its degenerate case without AP.
// Pass 3 CONTRIBUTION-WEIGHTED MOTION VECTORS (D12, P4-v4 R28): SV_Target0 = the chosen vector (uv now - uv before, unjittered
//        projections), SV_Target1 = the mask term (iii). Cloud vector: the point at d_c, moved back by v dt (v = 0: the stub is static,
//        FieldMotion.Static), projected with the previous camera. Background vector: the point at the merged distance (static body), or
//        the direction alone where there is no geometry. Rule: s_c = L(C_fog) / L(final); (i) featureless background (no geometry, or
//        |grad L(B)| below _MvRule.x per px): the cloud's vector where a >= 0.05; (ii) otherwise the cloud's where s_c >= 0.5, the
//        background's below; (iii) where the two differ by > 0.5 internal px and 0.05 <= s_c <= 0.95: mask 2 min(s_c, 1 - s_c). Never a
//        blend of vectors. In game this pass runs only while the upscaler runs (C30); the player runs it always to measure it.
// Twin: MotionVectorRule in src/Atmospheres/CloudRender/StepAllocator.cs.
// S0 P07: the passes need the march's geometry only (MarchRay, the camera constants, MARCH_FAR), so the shader includes
// CloudMarchCore.cginc, not CloudMarch.cginc: no code of the withdrawn site path (CloudSites.cginc, DECISIONS D-FIELD-1) is in the
// bundled composite. Hosts: the field scene of the weather player and the game's S0 field host (FieldHostRenderer).
Shader "Hidden/ReDefinition/AtmospheresComposite"
{
    CGINCLUDE
    #pragma target 5.0
    #include "UnityCG.cginc"
    #include "CloudMarchCore.cginc"

    Texture2D<float> _Depth00;          // Camera 00's hardware depth (reversed Z)
    Texture2D<float> _DepthScaled;      // the scaled-space camera's hardware depth (reversed Z)
    Texture2D<float> _MergedDistance;   // pass 0's output
    Texture2D<float4> _CloudColour;     // the march: C_fog, a
    Texture2D<float4> _CloudStats;      // the march: d_c, ...
    Texture2D<float4> _Background;      // the target's colour before the composite (pass 3)
    Texture2D<float4> _Final;           // the target's colour after the composite (pass 3)
    float4 _Depth00Range;               // near, far (m) of Camera 00
    float4 _DepthScaledRange;           // near, far (scaled units) of the scaled-space camera, scale factor (m per unit)
    float4 _PrevFwd;                    // previous frame's unjittered camera: forward
    float4 _PrevRight;                  // right, w tan(half fov x)
    float4 _PrevUp;                     // up, w tan(half fov y)
    float4 _PrevDelta;                  // xyz o - o_prev (double -> float), w dt_render (s)
    float4 _CloudVelocity;              // xyz cloud velocity v in the body frame (m/s; I2), w 0
    float4 _MvRule;                     // x featureless gradient threshold (L per px), y differ threshold (px), z a_min (0.05), w 0

    struct v2f { float4 pos : SV_POSITION; };

    // One full-screen triangle (DrawProcedural, 3 vertices); the fragments use SV_Position's pixel only.
    v2f vert(uint id : SV_VertexID)
    {
        v2f o;
        float2 corner = float2((id << 1) & 2, id & 2);
        o.pos = float4(corner * 2.0 - 1.0, 0.5, 1.0);
        return o;
    }

    // Internal pixel of a fragment (pixel centres at +0.5; the full-screen targets are internal-size).
    uint2 Pixel(float4 pos)
    {
        return uint2(pos.xy);
    }

    float ReversedToEye(float depth, float n, float f)
    {
        return f * n / (depth * (f - n) + n);
    }

    float EyeToReversed(float z, float n, float f)
    {
        return n / (f - n) * (f / z - 1.0);
    }

    float Luma(float3 c)
    {
        return dot(c, float3(0.2126, 0.7152, 0.0722));
    }

    // uv of a camera-relative point through an unjittered camera (fwd, right.w = tan x, up.w = tan y).
    float2 Project(float3 x, float4 fwd, float4 right, float4 up)
    {
        float z = dot(x, fwd.xyz);
        return float2(dot(x, right.xyz) / (z * right.w), dot(x, up.xyz) / (z * up.w)) * 0.5 + 0.5;
    }

    // The motion vector of the point at distance t along ray d (t >= MARCH_FAR: the direction alone), moving with velocity v.
    float2 Motion(float3 d, float t, float3 v)
    {
        float2 uvNow;
        float2 uvPrev;
        if (t >= 0.5 * MARCH_FAR)
        {
            uvNow = Project(d, _MarchCamFwd, _MarchCamRight, _MarchCamUp);
            uvPrev = Project(d, _PrevFwd, _PrevRight, _PrevUp);
        }
        else
        {
            float3 x = t * d;
            uvNow = Project(x, _MarchCamFwd, _MarchCamRight, _MarchCamUp);
            uvPrev = Project(x + _PrevDelta.xyz - v * _PrevDelta.w, _PrevFwd, _PrevRight, _PrevUp);
        }
        return uvNow - uvPrev;
    }
    ENDCG

    SubShader
    {
        // 0 merged distance
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float frag(v2f i) : SV_Target
            {
                uint2 px = Pixel(i.pos);
                float3 d = MarchRay(float2(px) + 0.5);
                float cosF = dot(d, _MarchCamFwd.xyz);
                float t = MARCH_FAR;
                float d0 = _Depth00.Load(int3(px, 0));
                if (d0 > 0.0) t = min(t, ReversedToEye(d0, _Depth00Range.x, _Depth00Range.y) / cosF);
                float ds = _DepthScaled.Load(int3(px, 0));
                if (ds > 0.0) t = min(t, ReversedToEye(ds, _DepthScaledRange.x, _DepthScaledRange.y) * _DepthScaledRange.z / cosF);
                // S0 P09-CHECK N4: the ray ends at the body's sphere (radius R, c_R in double from the CPU) also where no depth holds the
                // planet (the player's scenes; in game the far planet may be missing from Camera 00's depth): without it the march went on
                // through the planet into the far side of the shell. The CPU twin's rule (FieldRayMarch.PixelCore "ground"): the entry,
                // or the exit when the camera is inside the sphere. min(): where a scene depth is nearer, t is unchanged bit for bit.
                float r0, r1;
                if (MarchSphere(d, MarchB(d), _MarchShellR.z, _MarchShellC.z, r0, r1) && r1 > 0.0) t = min(t, r0 > 0.0 ? r0 : r1);
                return t;
            }
            ENDCG
        }

        // 1 depth write (d_c) before the transparent queue. "ZTest LEqual" = nearer or equal passes: Unity turns it into GREATER_EQUAL on
        // reversed-Z platforms (D3D11), which is the comparison wanted for our reversed-Z depth.
        Pass
        {
            Cull Off ZWrite On ZTest LEqual ColorMask 0
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i, out float depth : SV_Depth) : SV_Target
            {
                uint2 px = Pixel(i.pos);
                float a = _CloudColour.Load(int3(px, 0)).a;
                float dc = _CloudStats.Load(int3(px, 0)).x;
                float3 d = MarchRay(float2(px) + 0.5);
                float z = dc * dot(d, _MarchCamFwd.xyz);
                if (a < 0.5 || z >= _Depth00Range.y) discard;
                depth = EyeToReversed(max(z, _Depth00Range.x), _Depth00Range.x, _Depth00Range.y);
                return 0.0;
            }
            ENDCG
        }

        // 2 one-depth composite
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 frag(v2f i) : SV_Target
            {
                return _CloudColour.Load(int3(Pixel(i.pos), 0));
            }
            ENDCG
        }

        // 3 contribution-weighted motion vectors + mask term (iii)
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            struct MvOut { float2 mv : SV_Target0; float mask : SV_Target1; };
            MvOut frag(v2f i)
            {
                uint2 px = Pixel(i.pos);
                float3 d = MarchRay(float2(px) + 0.5);
                float4 cloud = _CloudColour.Load(int3(px, 0));
                float dc = _CloudStats.Load(int3(px, 0)).x;
                float tb = _MergedDistance.Load(int3(px, 0));
                float2 vBack = Motion(d, tb, float3(0.0, 0.0, 0.0));
                float2 vCloud = cloud.a > 0.0 ? Motion(d, dc, _CloudVelocity.xyz) : vBack;
                float lFinal = Luma(_Final.Load(int3(px, 0)).rgb);
                float sc = lFinal > 1e-6 ? saturate(Luma(cloud.rgb) / lFinal) : (cloud.a > 0.0 ? 1.0 : 0.0);
                // Background luminance gradient (central differences, clamped at the border).
                int2 hi = int2(_MarchTarget.xy) - 1;
                float lx0 = Luma(_Background.Load(int3(clamp(int2(px) - int2(1, 0), 0, hi), 0)).rgb);
                float lx1 = Luma(_Background.Load(int3(clamp(int2(px) + int2(1, 0), 0, hi), 0)).rgb);
                float ly0 = Luma(_Background.Load(int3(clamp(int2(px) - int2(0, 1), 0, hi), 0)).rgb);
                float ly1 = Luma(_Background.Load(int3(clamp(int2(px) + int2(0, 1), 0, hi), 0)).rgb);
                float grad = 0.5 * max(abs(lx1 - lx0), abs(ly1 - ly0));
                bool featureless = tb >= 0.5 * MARCH_FAR || grad < _MvRule.x;
                bool useCloud = featureless ? cloud.a >= _MvRule.z : sc >= 0.5;
                MvOut o;
                o.mv = useCloud ? vCloud : vBack;
                float differPx = length((vCloud - vBack) * _MarchTarget.xy);
                o.mask = (differPx > _MvRule.y && sc >= 0.05 && sc <= 0.95) ? 2.0 * min(sc, 1.0 - sc) : 0.0;
                return o;
            }
            ENDCG
        }
    }
}
