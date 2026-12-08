// THE LIGHT OF THE UNITS ON THE GPU (AKTUELLER-PLAN H B4.2b; the twin of src/Atmospheres/Units/LightTwin.cs, which is the offline training's
// light exactly). A block of _N.x x _N.y x _N.z cells of _D metres (sideways periodic), drawn per slice of a 3D target:
//   0 a box mean along one axis (_Axis 0, 1: wrapped; 2: the nearest cell), _Size cells (odd);
//   1 the optical depth from the middle of a cell straight up to the block's top;
//   2 the later scatterings' source for an axis view (_ViewIndex 0 nadir, 1 the viewer at -x, 2 at -y, 3 at +x): the 28 inputs of the
//     network (the six box means; the five larger ones moved one box size toward the sun and toward the viewer, read by eight exact loads;
//     exp(-k tau) toward the sun, straight up and toward the viewer, k = 1, 0.3, 0.1; the angle's cosine, mu0, the view's vertical part),
//     the network 28 -> 16 -> 16 -> 1, times its scale x the extinction / mu0.
Shader "Hidden/ReDefinition/Atmospheres/UnitLight"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        CGINCLUDE
        #pragma target 5.0
        #include "UnityCG.cginc"

        Texture3D<float> _In, _Beta, _Light, _Up, _M0, _M1, _M2, _M3, _M4, _M5;
        float4 _N;            // nx, ny, nz
        float _D, _Slice, _Axis, _Size, _ViewIndex, _Mu0, _Ys;
        float4 _Sun, _View;   // the light's direction of travel; the way to the viewer
        float _W0[448];
        float _B0[16];
        float _W1[256];
        float _B1[16];
        float _W2[16];
        float _B2;
        float _Mx[28];
        float _Sx[28];

        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2.0 - 1.0, 0.0, 1.0);
            return o;
        }

        int Wrap(int p, int n) { int m = p % n; return m < 0 ? m + n : m; }

        float fragBox(v2f i) : SV_Target
        {
            int3 c = int3((int)i.pos.x, (int)i.pos.y, (int)_Slice);
            int a = (int)_Axis, h = (int)_Size / 2;
            float s = 0.0;
            for (int q = -h; q <= h; q++)
            {
                int3 p = c;
                if (a == 0) p.x = Wrap(c.x + q, (int)_N.x);
                else if (a == 1) p.y = Wrap(c.y + q, (int)_N.y);
                else p.z = clamp(c.z + q, 0, (int)_N.z - 1);
                s += _In.Load(int4(p, 0));
            }
            return s / _Size;
        }

        float fragUp(v2f i) : SV_Target
        {
            int3 c = int3((int)i.pos.x, (int)i.pos.y, (int)_Slice);
            float s = 0.0;
            for (int k = (int)_N.z - 1; k >= c.z; k--) s += _Beta.Load(int4(c.x, c.y, k, 0));
            return (s - 0.5 * _Beta.Load(int4(c, 0))) * _D;
        }

        float LoadM(int b, int3 p)
        {
            if (b == 1) return _M1.Load(int4(p, 0));
            if (b == 2) return _M2.Load(int4(p, 0));
            if (b == 3) return _M3.Load(int4(p, 0));
            if (b == 4) return _M4.Load(int4(p, 0));
            return _M5.Load(int4(p, 0));
        }

        // linear between the eight cells round a position given in cells, the position clamped to the block (scipy's shift, mode nearest)
        float At(int b, float3 x)
        {
            x = clamp(x, 0.0, _N.xyz - 1.0);
            int3 p0 = (int3)floor(x), p1 = min(p0 + 1, (int3)_N.xyz - 1);
            float3 f = x - p0;
            float c000 = LoadM(b, p0), c100 = LoadM(b, int3(p1.x, p0.y, p0.z)), c010 = LoadM(b, int3(p0.x, p1.y, p0.z)), c110 = LoadM(b, int3(p1.x, p1.y, p0.z));
            float c001 = LoadM(b, int3(p0.x, p0.y, p1.z)), c101 = LoadM(b, int3(p1.x, p0.y, p1.z)), c011 = LoadM(b, int3(p0.x, p1.y, p1.z)), c111 = LoadM(b, p1);
            float c00 = lerp(c000, c100, f.x), c10 = lerp(c010, c110, f.x), c01 = lerp(c001, c101, f.x), c11 = lerp(c011, c111, f.x);
            return lerp(lerp(c00, c10, f.y), lerp(c01, c11, f.y), f.z);
        }

        float Lg(float a) { return log10(a + 1e-5) + 5.0; }

        float fragSource(v2f i) : SV_Target
        {
            int3 c = int3((int)i.pos.x, (int)i.pos.y, (int)_Slice);
            float beta = _Beta.Load(int4(c, 0));
            if (!(beta > 1e-4)) return 0.0;
            int vi = (int)_ViewIndex;
            // the optical depth to the viewer's face of the block
            float s = 0.0;
            if (vi == 0) { for (int k = (int)_N.z - 1; k >= c.z; k--) s += _Beta.Load(int4(c.x, c.y, k, 0)); }
            else if (vi == 3) { for (int x = (int)_N.x - 1; x >= c.x; x--) s += _Beta.Load(int4(x, c.y, c.z, 0)); }
            else if (vi == 1) { for (int x = 0; x <= c.x; x++) s += _Beta.Load(int4(x, c.y, c.z, 0)); }
            else { for (int y = 0; y <= c.y; y++) s += _Beta.Load(int4(c.x, y, c.z, 0)); }
            float tv = (s - 0.5 * beta) * _D;
            float x[28];
            x[0] = Lg(_M0.Load(int4(c, 0))); x[1] = Lg(_M1.Load(int4(c, 0))); x[2] = Lg(_M2.Load(int4(c, 0)));
            x[3] = Lg(_M3.Load(int4(c, 0))); x[4] = Lg(_M4.Load(int4(c, 0))); x[5] = Lg(_M5.Load(int4(c, 0)));
            float box[6] = { 40.0, 120.0, 200.0, 360.0, 680.0, 1320.0 };
            float3 pc = float3(c);
            [unroll] for (int b = 1; b < 6; b++) x[5 + b] = Lg(At(b, pc - box[b] / _D * _Sun.xyz));
            float ts = -log(max(_Light.Load(int4(c, 0)), 1e-30));
            float tu = _Up.Load(int4(c, 0));
            x[11] = exp(-ts); x[12] = exp(-0.3 * ts); x[13] = exp(-0.1 * ts);
            x[14] = exp(-tu); x[15] = exp(-0.3 * tu); x[16] = exp(-0.1 * tu);
            [unroll] for (int b2 = 1; b2 < 6; b2++) x[16 + b2] = Lg(At(b2, pc + box[b2] / _D * _View.xyz));
            x[22] = exp(-tv); x[23] = exp(-0.3 * tv); x[24] = exp(-0.1 * tv);
            x[25] = dot(_Sun.xyz, _View.xyz); x[26] = _Mu0; x[27] = _View.z;
            float h1[16], h2[16];
            [unroll] for (int j = 0; j < 16; j++) h1[j] = _B0[j];
            for (int n = 0; n < 28; n++)
            {
                float v = (x[n] - _Mx[n]) / _Sx[n];
                [unroll] for (int j2 = 0; j2 < 16; j2++) h1[j2] += v * _W0[n * 16 + j2];
            }
            [unroll] for (int j3 = 0; j3 < 16; j3++) { h1[j3] = max(h1[j3], 0.0); h2[j3] = _B1[j3]; }
            for (int m = 0; m < 16; m++) { [unroll] for (int j4 = 0; j4 < 16; j4++) h2[j4] += h1[m] * _W1[m * 16 + j4]; }
            float y = _B2;
            [unroll] for (int j5 = 0; j5 < 16; j5++) y += max(h2[j5], 0.0) * _W2[j5];
            return max(y, 0.0) * _Ys * beta / _Mu0;
        }
        // 3 THE MARCH (B4.2c): a ray per pixel of a _Img.x x _Img.y picture from the camera _Cam along _Fwd / _Right / _UpV (_TanHalf the
        // half height's tangent) through the block, steps of one cell from the entry, at most _MaxSteps; every value read linearly between
        // eight exact loads (the CPU twin src/Atmospheres/Units/UnitMarch.cs does the same arithmetic); the picture in the trace's units / K.
        float4 _Cam, _Fwd, _Right, _UpV, _Img;
        float _TanHalf, _MaxSteps, _K;

        float Tri(Texture3D<float> t, float3 x)
        {
            x = clamp(x, 0.0, _N.xyz - 1.0);
            int3 p0 = (int3)floor(x), p1 = min(p0 + 1, (int3)_N.xyz - 1);
            float3 f = x - p0;
            float c00 = lerp(t.Load(int4(p0, 0)), t.Load(int4(p1.x, p0.y, p0.z, 0)), f.x), c10 = lerp(t.Load(int4(p0.x, p1.y, p0.z, 0)), t.Load(int4(p1.x, p1.y, p0.z, 0)), f.x);
            float c01 = lerp(t.Load(int4(p0.x, p0.y, p1.z, 0)), t.Load(int4(p1.x, p0.y, p1.z, 0)), f.x), c11 = lerp(t.Load(int4(p0.x, p1.y, p1.z, 0)), t.Load(int4(p1, 0)), f.x);
            return lerp(lerp(c00, c10, f.y), lerp(c01, c11, f.y), f.z);
        }

        float TriM(int b, float3 x)
        {
            if (b == 0) return Tri(_M0, x);
            if (b == 1) return Tri(_M1, x);
            if (b == 2) return Tri(_M2, x);
            if (b == 3) return Tri(_M3, x);
            if (b == 4) return Tri(_M4, x);
            return Tri(_M5, x);
        }

        bool Slab(float o, float d, float lo, float hi, inout float t0, inout float t1)
        {
            if (abs(d) < 1e-12) return o >= lo && o <= hi;
            float a = (lo - o) / d, b = (hi - o) / d;
            if (a > b) { float c = a; a = b; b = c; }
            t0 = max(t0, a); t1 = min(t1, b);
            return t0 <= t1;
        }

        // 4 THE COARSE LIGHT'S FACTOR (B4.4b; the twin of CoarseLight.Features + CoarseLightNet.LogFactor): per coarse cell with a mean above
        // 1e-5 / m the 25 coarse inputs (the mean in _Beta, the fraction in _Frac, the clumping in _Clump, the sun's light in _Light, the box
        // means of 3 / 5 / 9 cells in _M1 / _M2 / _M3) and the network (weights in _CW: W0 (25 x H), B0, W1 (H x H), B1, W2, B2, Mx, Sx); the
        // log of the factor on the coarse twin's own source; 0 elsewhere.
        Texture3D<float> _Frac, _Clump;
        StructuredBuffer<float> _CW;
        float _CHidden;

        float fragCoarse(v2f i) : SV_Target
        {
            int3 c = int3((int)i.pos.x, (int)i.pos.y, (int)_Slice);
            float m = _Beta.Load(int4(c, 0));
            if (!(m > 1e-5)) return 0.0;
            int vi = (int)_ViewIndex;
            float s = 0.0, su = 0.0;
            for (int k = (int)_N.z - 1; k >= c.z; k--) su += _Beta.Load(int4(c.x, c.y, k, 0));
            if (vi == 0) s = su;
            else if (vi == 3) { for (int x = (int)_N.x - 1; x >= c.x; x--) s += _Beta.Load(int4(x, c.y, c.z, 0)); }
            else if (vi == 1) { for (int x = 0; x <= c.x; x++) s += _Beta.Load(int4(x, c.y, c.z, 0)); }
            else { for (int y = 0; y <= c.y; y++) s += _Beta.Load(int4(c.x, y, c.z, 0)); }
            float up = (su - 0.5 * m) * _D, tv = (s - 0.5 * m) * _D;
            float x[25];
            x[0] = Lg(m); x[1] = _Frac.Load(int4(c, 0)); x[2] = _Clump.Load(int4(c, 0));
            float bx[3] = { 3.0, 5.0, 9.0 };
            float3 pc = float3(c);
            x[3] = Lg(_M1.Load(int4(c, 0))); x[4] = Lg(_M2.Load(int4(c, 0))); x[5] = Lg(_M3.Load(int4(c, 0)));
            [unroll] for (int b = 0; b < 3; b++) x[6 + b] = Lg(At(b + 1, pc - bx[b] * _Sun.xyz));
            [unroll] for (int b2 = 0; b2 < 3; b2++) x[9 + b2] = Lg(At(b2 + 1, pc + bx[b2] * _View.xyz));
            float ts = -log(max(_Light.Load(int4(c, 0)), 1e-30));
            x[12] = exp(-ts); x[13] = exp(-0.3 * ts); x[14] = exp(-0.1 * ts);
            x[15] = exp(-up); x[16] = exp(-0.3 * up); x[17] = exp(-0.1 * up);
            x[18] = exp(-tv); x[19] = exp(-0.3 * tv); x[20] = exp(-0.1 * tv);
            x[21] = dot(_Sun.xyz, _View.xyz); x[22] = _Mu0; x[23] = _View.z; x[24] = log2(_D / 40.0);
            int H = (int)_CHidden, oB0 = 25 * H, oW1 = oB0 + H, oB1 = oW1 + H * H, oW2 = oB1 + H, oB2 = oW2 + H, oMx = oB2 + 1, oSx = oMx + 25;
            float h1[32], h2[32];
            for (int j = 0; j < H; j++) h1[j] = _CW[oB0 + j];
            for (int n = 0; n < 25; n++)
            {
                float v = (x[n] - _CW[oMx + n]) / _CW[oSx + n];
                for (int j2 = 0; j2 < H; j2++) h1[j2] += v * _CW[n * H + j2];
            }
            for (int j3 = 0; j3 < H; j3++) { h1[j3] = max(h1[j3], 0.0); h2[j3] = _CW[oB1 + j3]; }
            for (int q = 0; q < H; q++) { for (int j4 = 0; j4 < H; j4++) h2[j4] += h1[q] * _CW[oW1 + q * H + j4]; }
            float y = _CW[oB2];
            for (int j5 = 0; j5 < H; j5++) y += max(h2[j5], 0.0) * _CW[oW2 + j5];
            return y;
        }

        // 5 THE NESTED MARCH (B4.3b; the twin of src/Atmospheres/Units/NestedMarch.cs): the fine volume (_Beta, _Light, _Up, _M1.._M5; cells of
        // _D0, its corner at _Fine.xy, _N0 cells) inside the coarse one (_CBeta, _Frac, _Clump, _CLight, _CUp, _CM1.._CM3 = boxes of 3 / 5 / 9
        // cells; cells of _D1, _N1 cells, its corner at 0); per sample the finest volume that holds it, its cell the step.
        Texture3D<float> _CBeta, _CLight, _CUp, _CM1, _CM2, _CM3;
        float4 _N0, _N1, _Fine;
        float _D0, _D1, _F0, _Frame;

        SamplerState unit_linear_clamp_sampler;

        float TriN(Texture3D<float> t, float3 x, float3 n)
        {
            x = clamp(x, 0.0, n - 1.0);
            #if defined(UNIT_HWFILTER)      // B4.5 (a): the hardware's linear filter (one fetch, its weights rounded)
            return t.SampleLevel(unit_linear_clamp_sampler, (x + 0.5) / n, 0);
            #endif
            int3 p0 = (int3)floor(x), p1 = min(p0 + 1, (int3)n - 1);
            float3 f = x - p0;
            float c00 = lerp(t.Load(int4(p0, 0)), t.Load(int4(p1.x, p0.y, p0.z, 0)), f.x), c10 = lerp(t.Load(int4(p0.x, p1.y, p0.z, 0)), t.Load(int4(p1.x, p1.y, p0.z, 0)), f.x);
            float c01 = lerp(t.Load(int4(p0.x, p0.y, p1.z, 0)), t.Load(int4(p1.x, p0.y, p1.z, 0)), f.x), c11 = lerp(t.Load(int4(p0.x, p1.y, p1.z, 0)), t.Load(int4(p1, 0)), f.x);
            return lerp(lerp(c00, c10, f.y), lerp(c01, c11, f.y), f.z);
        }
        float FineM(int b, float3 x)
        {
            if (b == 0) return TriN(_Beta, x, _N0.xyz);
            if (b == 1) return TriN(_M1, x, _N0.xyz);
            if (b == 2) return TriN(_M2, x, _N0.xyz);
            if (b == 3) return TriN(_M3, x, _N0.xyz);
            if (b == 4) return TriN(_M4, x, _N0.xyz);
            return TriN(_M5, x, _N0.xyz);
        }
        float CoarseM(int b, float3 x)      // netg's boxes at the coarse scale: 40 / 120 / 200 m = the cell; 360 / 680 / 1320 m = 3 / 5 / 9 cells
        {
            if (b < 3) return TriN(_CBeta, x, _N1.xyz);
            if (b == 3) return TriN(_CM1, x, _N1.xyz);
            if (b == 4) return TriN(_CM2, x, _N1.xyz);
            return TriN(_CM3, x, _N1.xyz);
        }
        float CoarseB(int b, float3 x)      // the coarse factor's boxes of 3 / 5 / 9 cells
        {
            if (b == 0) return TriN(_CM1, x, _N1.xyz);
            if (b == 1) return TriN(_CM2, x, _N1.xyz);
            return TriN(_CM3, x, _N1.xyz);
        }
        // B4.5 cost attribution only (variants UNIT_COST_NOCOARSE / UNIT_COST_NONETS: a network replaced by a constant; the picture is then wrong)
        float Netg(float x[28])
        {
            #if defined(UNIT_COST_NONETS)
            return 0.1;
            #endif
            float h1[16], h2[16];
            [unroll] for (int j = 0; j < 16; j++) h1[j] = _B0[j];
            for (int n = 0; n < 28; n++)
            {
                float v = (x[n] - _Mx[n]) / _Sx[n];
                [unroll] for (int j2 = 0; j2 < 16; j2++) h1[j2] += v * _W0[n * 16 + j2];
            }
            [unroll] for (int j3 = 0; j3 < 16; j3++) { h1[j3] = max(h1[j3], 0.0); h2[j3] = _B1[j3]; }
            for (int m = 0; m < 16; m++) { [unroll] for (int j4 = 0; j4 < 16; j4++) h2[j4] += h1[m] * _W1[m * 16 + j4]; }
            float y = _B2;
            [unroll] for (int j5 = 0; j5 < 16; j5++) y += max(h2[j5], 0.0) * _W2[j5];
            return y;
        }
        // B4.5: the coarse network of the nested march (width 16, the 160 / 640 m network) from constant arrays with unrolled loops, as netg
        // (from the structured buffer in loops it cost 7.8 ms of 11.8 at 853 x 480, netg 2.8: 789)
        float _KW0[400];
        float _KB0[16];
        float _KW1[256];
        float _KB1[16];
        float _KW2[16];
        float _KB2;
        float _KMx[25];
        float _KSx[25];

        float CoarseNet(float x[25])
        {
            #if defined(UNIT_COST_NOCOARSE) || defined(UNIT_COST_NONETS)
            return 0.0;
            #endif
            float k1[16], k2[16];
            [unroll] for (int a = 0; a < 16; a++) k1[a] = _KB0[a];
            for (int n0 = 0; n0 < 25; n0++)
            {
                float v0 = (x[n0] - _KMx[n0]) / _KSx[n0];
                [unroll] for (int a2 = 0; a2 < 16; a2++) k1[a2] += v0 * _KW0[n0 * 16 + a2];
            }
            [unroll] for (int a3 = 0; a3 < 16; a3++) { k1[a3] = max(k1[a3], 0.0); k2[a3] = _KB1[a3]; }
            for (int m0 = 0; m0 < 16; m0++) { [unroll] for (int a4 = 0; a4 < 16; a4++) k2[a4] += k1[m0] * _KW1[m0 * 16 + a4]; }
            float yk = _KB2;
            [unroll] for (int a5 = 0; a5 < 16; a5++) yk += max(k2[a5], 0.0) * _KW2[a5];
            return yk;
        }

        float fragNested(v2f i) : SV_Target
        {
            float px = floor(i.pos.x), py = floor(i.pos.y);
            float sx = ((px + 0.5) / _Img.x * 2 - 1) * _TanHalf * _Img.x / _Img.y, sy = (1 - (py + 0.5) / _Img.y * 2) * _TanHalf;
            float3 dir = normalize(_Fwd.xyz + sx * _Right.xyz + sy * _UpV.xyz);
            float3 cam = _Cam.xyz, L = float3(_N1.xy * _D1, _N1.z * _D1);
            // B4.5 (c): the sample's place inside its step, per pixel and frame (NestedMarch.Offset bit for bit); _Frame < 0: the middle
            float u = 0.5;
            if (_Frame >= 0)
            {
                uint hh = (uint)px * 1973u + (uint)py * 9277u + (uint)_Frame * 26699u | 1u;
                hh ^= hh >> 16; hh *= 0x7feb352du; hh ^= hh >> 15; hh *= 0x846ca68bu; hh ^= hh >> 16;
                u = (hh & 0xFFFFFFu) / 16777216.0;
            }
            float t0 = 0.0, t1 = 3.4e38;
            if (!Slab(cam.x, dir.x, 0, L.x, t0, t1) || !Slab(cam.y, dir.y, 0, L.y, t0, t1) || !Slab(cam.z, dir.z, 0, L.z, t0, t1)) return 0.0;
            float3 sun = _Sun.xyz, d = -dir;
            float cosSv = dot(sun, d);
            float g = 0.85, phase = (1 - g * g) / (4 * 3.14159265358979 * pow(1 + g * g - 2 * g * cosSv, 1.5));
            float box[6] = { 40.0, 120.0, 200.0, 360.0, 680.0, 1320.0 };
            float cbx[3] = { 3.0, 5.0, 9.0 };
            float trans = 1.0, tau = 0.0, sum = 0.0, t = t0;
            float3 fineHi = float3(_Fine.xy + _N0.xy * _D0, _N0.z * _D0);
            int steps = (int)_MaxSteps;
            for (int s = 0; s < steps; s++)
            {
                if (!(t < t1)) break;
                float3 p = cam + t * dir;
                bool fine = p.x >= _Fine.x && p.x < fineHi.x && p.y >= _Fine.y && p.y < fineHi.y && p.z >= 0 && p.z < fineHi.z;
                float step = fine ? _D0 : _D1, beta, source = 0.0;
                p = cam + (t + u * step) * dir;
                float x[28];
                if (fine)
                {
                    float3 c = float3((p.x - _Fine.x) / _D0, (p.y - _Fine.y) / _D0, p.z / _D0) - 0.5;
                    beta = TriN(_Beta, c, _N0.xyz);
                    if (beta > 1e-4)
                    {
                        float light = TriN(_Light, c, _N0.xyz), tv = tau + 0.5 * beta * step;
                        [unroll] for (int b = 0; b < 6; b++) x[b] = Lg(FineM(b, c));
                        [unroll] for (int b1 = 1; b1 < 6; b1++) x[5 + b1] = Lg(FineM(b1, c - box[b1] / _D0 * sun));
                        float ts = -log(max(light, 1e-30)), tu = TriN(_Up, c, _N0.xyz);
                        x[11] = exp(-ts); x[12] = exp(-0.3 * ts); x[13] = exp(-0.1 * ts);
                        x[14] = exp(-tu); x[15] = exp(-0.3 * tu); x[16] = exp(-0.1 * tu);
                        [unroll] for (int b2 = 1; b2 < 6; b2++) x[16 + b2] = Lg(FineM(b2, c + box[b2] / _D0 * d));
                        x[22] = exp(-tv); x[23] = exp(-0.3 * tv); x[24] = exp(-0.1 * tv);
                        x[25] = cosSv; x[26] = _Mu0; x[27] = d.z;
                        source = beta * phase / _Mu0 * light + max(Netg(x), 0.0) * _Ys * beta / (_Mu0 * _F0 * 64000.0);
                    }
                }
                else
                {
                    float3 c = p / _D1 - 0.5;
                    beta = TriN(_CBeta, c, _N1.xyz);
                    if (beta > 1e-5)
                    {
                        float light = TriN(_CLight, c, _N1.xyz), up = TriN(_CUp, c, _N1.xyz), tv = tau + 0.5 * beta * step;
                        float later = 0.0;
                        float ts = -log(max(light, 1e-30));
                        if (beta > 1e-4)
                        {
                            [unroll] for (int b = 0; b < 6; b++) x[b] = Lg(CoarseM(b, c));
                            [unroll] for (int b1 = 1; b1 < 6; b1++) x[5 + b1] = Lg(CoarseM(b1, c - box[b1] / _D1 * sun));
                            x[11] = exp(-ts); x[12] = exp(-0.3 * ts); x[13] = exp(-0.1 * ts);
                            x[14] = exp(-up); x[15] = exp(-0.3 * up); x[16] = exp(-0.1 * up);
                            [unroll] for (int b2 = 1; b2 < 6; b2++) x[16 + b2] = Lg(CoarseM(b2, c + box[b2] / _D1 * d));
                            x[22] = exp(-tv); x[23] = exp(-0.3 * tv); x[24] = exp(-0.1 * tv);
                            x[25] = cosSv; x[26] = _Mu0; x[27] = d.z;
                            later = max(Netg(x), 0.0) * _Ys * beta / (_Mu0 * _F0 * 64000.0);
                        }
                        float own = beta * phase / _Mu0 * light + later;
                        float xc[25];
                        xc[0] = Lg(beta); xc[1] = TriN(_Frac, c, _N1.xyz); xc[2] = TriN(_Clump, c, _N1.xyz);
                        [unroll] for (int k = 0; k < 3; k++) xc[3 + k] = Lg(CoarseB(k, c));
                        [unroll] for (int k1 = 0; k1 < 3; k1++) xc[6 + k1] = Lg(CoarseB(k1, c - cbx[k1] * sun));
                        [unroll] for (int k2 = 0; k2 < 3; k2++) xc[9 + k2] = Lg(CoarseB(k2, c + cbx[k2] * d));
                        xc[12] = exp(-ts); xc[13] = exp(-0.3 * ts); xc[14] = exp(-0.1 * ts);
                        xc[15] = exp(-up); xc[16] = exp(-0.3 * up); xc[17] = exp(-0.1 * up);
                        xc[18] = exp(-tv); xc[19] = exp(-0.3 * tv); xc[20] = exp(-0.1 * tv);
                        xc[21] = cosSv; xc[22] = _Mu0; xc[23] = d.z; xc[24] = log2(_D1 / 40.0);
                        source = own * exp(CoarseNet(xc));
                    }
                }
                float bd = beta * step;
                if (beta > 1e-5) sum += source * trans * (1 - exp(-bd)) / bd;
                trans *= exp(-bd); tau += bd;
                if (trans < 1e-4) break;
                t += step;
            }
            return sum;
        }

        float fragMarch(v2f i) : SV_Target
        {
            float px = floor(i.pos.x), py = floor(i.pos.y);
            float sx = ((px + 0.5) / _Img.x * 2 - 1) * _TanHalf * _Img.x / _Img.y, sy = (1 - (py + 0.5) / _Img.y * 2) * _TanHalf;
            float3 dir = normalize(_Fwd.xyz + sx * _Right.xyz + sy * _UpV.xyz);
            float3 cam = _Cam.xyz, L = _N.xyz * _D;
            float t0 = 0.0, t1 = 3.4e38;
            if (!Slab(cam.x, dir.x, 0, L.x, t0, t1) || !Slab(cam.y, dir.y, 0, L.y, t0, t1) || !Slab(cam.z, dir.z, 0, L.z, t0, t1)) return 0.0;
            float3 sun = _Sun.xyz, d = -dir;
            float cosSv = dot(sun, d);
            float g = 0.85, phase = (1 - g * g) / (4 * 3.14159265358979 * pow(1 + g * g - 2 * g * cosSv, 1.5));
            float box[6] = { 40.0, 120.0, 200.0, 360.0, 680.0, 1320.0 };
            float trans = 1.0, tau = 0.0, sum = 0.0;
            int steps = (int)_MaxSteps;
            for (int s = 0; s < steps; s++)
            {
                float t = t0 + (s + 0.5) * _D;
                if (t > t1) break;
                float3 c = (cam + t * dir) / _D - 0.5;
                float beta = Tri(_Beta, c), bd = beta * _D;
                if (beta > 1e-4)
                {
                    float light = Tri(_Light, c), tv = tau + 0.5 * bd;
                    float x[28];
                    [unroll] for (int b = 0; b < 6; b++) x[b] = Lg(TriM(b, c));
                    [unroll] for (int b1 = 1; b1 < 6; b1++) x[5 + b1] = Lg(TriM(b1, c - box[b1] / _D * sun));
                    float ts = -log(max(light, 1e-30)), tu = Tri(_Up, c);
                    x[11] = exp(-ts); x[12] = exp(-0.3 * ts); x[13] = exp(-0.1 * ts);
                    x[14] = exp(-tu); x[15] = exp(-0.3 * tu); x[16] = exp(-0.1 * tu);
                    [unroll] for (int b2 = 1; b2 < 6; b2++) x[16 + b2] = Lg(TriM(b2, c + box[b2] / _D * d));
                    x[22] = exp(-tv); x[23] = exp(-0.3 * tv); x[24] = exp(-0.1 * tv);
                    x[25] = cosSv; x[26] = _Mu0; x[27] = d.z;
                    float h1[16], h2[16];
                    [unroll] for (int j = 0; j < 16; j++) h1[j] = _B0[j];
                    for (int n = 0; n < 28; n++)
                    {
                        float v = (x[n] - _Mx[n]) / _Sx[n];
                        [unroll] for (int j2 = 0; j2 < 16; j2++) h1[j2] += v * _W0[n * 16 + j2];
                    }
                    [unroll] for (int j3 = 0; j3 < 16; j3++) { h1[j3] = max(h1[j3], 0.0); h2[j3] = _B1[j3]; }
                    for (int m = 0; m < 16; m++) { [unroll] for (int j4 = 0; j4 < 16; j4++) h2[j4] += h1[m] * _W1[m * 16 + j4]; }
                    float y = _B2;
                    [unroll] for (int j5 = 0; j5 < 16; j5++) y += max(h2[j5], 0.0) * _W2[j5];
                    float later = max(y, 0.0) * _Ys * beta / _Mu0;
                    float source = beta * phase / _Mu0 * light + later / _K;
                    sum += source * trans * (1 - exp(-bd)) / bd;
                }
                trans *= exp(-bd); tau += bd;
                if (trans < 1e-4) break;
            }
            return sum;
        }
        ENDCG

        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragBox
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragUp
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragSource
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragMarch
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragCoarse
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragNested
            // B4.5: each a variant of its own, so a switch does not change the others' compilation (788, 789)
            #pragma multi_compile __ UNIT_HWFILTER
            #pragma multi_compile __ UNIT_COST_NOCOARSE UNIT_COST_NONETS
            ENDCG }
    }
}
