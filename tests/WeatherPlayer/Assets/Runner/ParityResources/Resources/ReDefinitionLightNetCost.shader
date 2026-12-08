// A measuring shader of the weather player, not shipped (AKTUELLER-PLAN A7 / A10 step 1, PRUEFPROTOKOLL 611): what a small network per
// march sample costs on the GPU. Per pixel it walks _Samples samples of a ray through a 3D texture with mips and, per sample, does
// what the light candidate needs: 11 reads of the mean extinction (six mip levels at the sample, five toward the sun), six exponentials
// of two optical depths, and a network 20 -> 16 -> 16 -> 1 with weights from uniform arrays. _Mode 0: the reads and exponentials only;
// 1: with the network. The sum is written out so that nothing is optimised away. tests/WeatherPlayer/Assets/Runner/LightNetCostScene.cs
// sets the uniforms and times the pass.
Shader "Hidden/ReDefinition/LightNetCost"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"

            sampler3D _Vol;
            float _Samples, _Mode;
            float4 _SunDir;
            float _W0[320];
            float _B0[16];
            float _W1[256];
            float _B1[16];
            float _W2[16];

            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

            v2f vert(appdata_img v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 p = float3(i.uv * 3.0, 0.13);
                float3 dir = normalize(float3(i.uv - 0.5, 1.0)) * 0.021;
                float tview = 0.0, tsun = 0.0, sum = 0.0;
                int n = (int)_Samples;
                for (int s = 0; s < 64; s++)
                {
                    if (s >= n) break;
                    float f[20];
                    float box = 1.0 / 128.0;
                    for (int l = 0; l < 6; l++)
                    {
                        f[l] = tex3Dlod(_Vol, float4(p, l)).r;
                        if (l > 0) f[5 + l] = tex3Dlod(_Vol, float4(p + _SunDir.xyz * box, l)).r;
                        box *= 2.0;
                    }
                    tview += f[0] * 0.3;
                    tsun = tsun * 0.9 + f[6] * 2.0;
                    f[11] = exp(-tsun); f[12] = exp(-0.3 * tsun); f[13] = exp(-0.1 * tsun);
                    f[14] = exp(-tview); f[15] = exp(-0.3 * tview); f[16] = exp(-0.1 * tview);
                    f[17] = _SunDir.w; f[18] = _SunDir.z; f[19] = dir.z;
                    float o = f[0] + f[10] + f[13] + f[16];
                    if (_Mode > 0.5)
                    {
                        float h[16];
                        for (int a = 0; a < 16; a++)
                        {
                            float v = _B0[a];
                            for (int b = 0; b < 20; b++) v += _W0[a * 20 + b] * f[b];
                            h[a] = max(v, 0.0);
                        }
                        o = 0.0;
                        for (int c = 0; c < 16; c++)
                        {
                            float v2 = _B1[c];
                            for (int d = 0; d < 16; d++) v2 += _W1[c * 16 + d] * h[d];
                            o += _W2[c] * max(v2, 0.0);
                        }
                    }
                    sum += o * exp(-tview);
                    p += dir;
                }
                return float4(sum, tview, tsun, 1.0);
            }
            ENDCG
        }
    }
}
