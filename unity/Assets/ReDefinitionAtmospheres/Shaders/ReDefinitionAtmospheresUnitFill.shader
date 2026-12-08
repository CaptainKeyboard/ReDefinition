// THE GPU FILL OF THE CUMULUS UNITS (AKTUELLER-PLAN H B4.1; the twin of src/Atmospheres/Units/UnitFill.cs, which follows gen5.py line for line).
// A block of _N.x x _N.y x _N.z cells of _D metres (x, y sideways, z up from _Z0), sideways periodic when _Periodic is 1. Three passes, drawn
// as one full-screen triangle per target (a slice of a 3D target for passes 0 and 2):
//   0 "how far inside": per cell the largest 1 - (distance / r)^2 of the domes of its tile (full units into x, remnants into y), each dome
//     only inside its box of 1.6 radii as the CPU fill counts it (the box's cell range is computed on the CPU and passed with the dome);
//   1 the column's cloud top: the highest cell with a full unit's value above 0 (else the base + 200 m);
//   2 the extinction (1 / m): the noise erodes toward the base and raggs the remnants, the water rises with the height in the column's
//     cloud and with the column's depth (row 759), dense cores, capped at 0.4.
// The noise volumes are the CPU's (uploaded), so CPU and GPU read the same numbers (requirement 18).
Shader "Hidden/ReDefinition/Atmospheres/UnitFill"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        CGINCLUDE
        #pragma target 5.0
        #include "UnityCG.cginc"

        struct Dome
        {
            float4 a;      // x, y, z, r
            float4 b;      // vertical scale, shear x, shear y, remnant (1) or full (0)
            int4 box;      // i0, i1, j0, j1 (unwrapped cell ranges, end excluded)
            int4 kbox;     // k0, k1
        };
        StructuredBuffer<Dome> _Domes;
        StructuredBuffer<uint> _TileStart, _TileCount, _TileList;
        Texture3D<float2> _Q;
        Texture3D<float> _Coarse, _Fine;
        Texture2D<float> _Top;
        float4 _N;          // nx, ny, nz, tiles across x
        float4 _Grid;       // D, Z0, tile size in cells, periodic
        float4 _Water;      // base, water per m, exponent, cap
        float _Slice;

        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(uint id : SV_VertexID)
        {
            v2f o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2.0 - 1.0, 0.0, 1.0);
            return o;
        }

        // the unwrapped index of the wrapped cell c inside [lo, hi), or -100000 when it is not inside
        int Unwrap(int c, int lo, int hi, int n)
        {
            if (_Grid.w < 0.5) return (c >= lo && c < hi) ? c : -100000;
            int m = (int)ceil((lo - c) / (float)n);
            int u = c + m * n;
            return u < hi ? u : -100000;
        }

        float2 fragQ(v2f i) : SV_Target
        {
            int ci = (int)i.pos.x, cj = (int)i.pos.y, ck = (int)_Slice;
            float D = _Grid.x;
            int tile = (cj / (int)_Grid.z) * (int)_N.w + (ci / (int)_Grid.z);
            uint start = _TileStart[tile], count = _TileCount[tile];
            float qf = -9.0, qr = -9.0;
            float zc = (ck + 0.5) * D;
            for (uint t = 0; t < count; t++)
            {
                Dome d = _Domes[_TileList[start + t]];
                if (ck < d.kbox.x || ck >= d.kbox.y) continue;
                int ui = Unwrap(ci, d.box.x, d.box.y, (int)_N.x); if (ui < -50000) continue;
                int uj = Unwrap(cj, d.box.z, d.box.w, (int)_N.y); if (uj < -50000) continue;
                float zr = zc - d.a.z;
                float dx = (ui + 0.5) * D - d.a.x - d.b.y * zr, dy = (uj + 0.5) * D - d.a.y - d.b.z * zr, dz = zr / d.b.x;
                float v = 1.0 - (dx * dx + dy * dy + dz * dz) / (d.a.w * d.a.w);
                if (d.b.w > 0.5) qr = max(qr, v); else qf = max(qf, v);
            }
            return float2(qf, qr);
        }

        float fragTop(v2f i) : SV_Target
        {
            int ci = (int)i.pos.x, cj = (int)i.pos.y;
            for (int k = (int)_N.z - 1; k >= 0; k--)
                if (_Q.Load(int4(ci, cj, k, 0)).x > 0.0) return _Grid.y + (k + 0.5) * _Grid.x;
            return _Water.x + 200.0;
        }

        float fragExt(v2f i) : SV_Target
        {
            int ci = (int)i.pos.x, cj = (int)i.pos.y, ck = (int)_Slice;
            float z = _Grid.y + (ck + 0.5) * _Grid.x, base = _Water.x;
            if (z < base) return 0.0;
            float colmax = _Top.Load(int3(ci, cj, 0));
            float hrel = saturate((z - base) / max(colmax - base, 80.0));
            float2 q = _Q.Load(int4(ci, cj, ck, 0));
            float co = _Coarse.Load(int4(ci, cj, ck, 0)), fi = _Fine.Load(int4(ci, cj, ck, 0));
            float noise = (co + 0.45 * fi) / sqrt(1.2);
            float wf = 1.6 * q.x + (0.10 + 0.55 * pow(1.0 - hrel, 1.5)) * co + (0.10 + 0.25 * (1.0 - hrel)) * fi;
            float w = max(wf, q.y + 0.8 * noise);
            if (!(w > 0.0)) return 0.0;
            float wat = (_Water.y / 0.45) * (0.4 + 1.2 * hrel) * pow(max(colmax - base, 60.0) / 200.0, _Water.z);
            float sh = clamp(w / 1.3, 0.03, 1.0);
            return min(wat * 0.45 * sh * sh * exp(0.45 * fi), _Water.w);
        }
        ENDCG

        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragQ
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragTop
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragExt
            ENDCG }
    }
}
