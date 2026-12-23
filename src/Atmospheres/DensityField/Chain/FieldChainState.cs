using System;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;

// Namespace DensityField.Chain (not DensityField): FieldTables' key hashes the statics of the field's own namespace; the chain carries
// weather values, never the calibrated field's (as I1Input and Terrain).
namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 2 THE PACKED WEATHER STATE (DESIGN-GPU-FIELD rev 2 3.1 "packed state 16 B ... written by the regime pass directly"; D3):
    // per grid-L0 texel and keyframe the 16 bytes the field's chain reads, written by the regime pass (I1Regime.cginc RegPack) beside the
    // 120 B record, from the record's QUANTISED values (the bytes the record stores), so this CPU twin decodes a record into the same bits:
    //   x: Cu amount UNorm8 | deck amount UNorm8 << 8 | total cover UNorm8 << 16 | flags << 24 (0, reserved)
    //   y: Cu base half | deck base half << 16              (body m)
    //   z: deck top half | precip rate half << 16           (body m; the record's precip_rate)
    //   w: u_p half | v_p half << 16                        (the pattern velocity, body m/s; the advected blend's wind)
    // THE DECK (D-P20-4, FieldI1Keyframe.FromBytes): Sc + St + Ns amounts summed (min 255 as bytes = min 1), base and top amount-weighted
    // in float in the order Sc, St, Ns (a = byte x InvByte, height = the record's half), Sc's own base / top where the deck is empty.
    // GPU == CPU: amounts, Cu base, precip and u_p / v_p bitwise (byte and half copies); deck base / top bitwise unless the compiler
    // reorders the float sum (the kernel computes it `precise`); the parity scene field-chain-parity counts both.
    internal static class FieldChainState
    {
        internal const int Bytes = PackedWeatherState.Bytes;
        // (float)(1 / 255): the kernel's literal 0.00392156886, a multiply in both twins
        internal const float InvByte = (float)(1.0 / 255.0);
        // the genera of the low stratiform deck, in FromBytes' order
        internal static readonly int[] DeckGenera = { OverlapRule.GSc, OverlapRule.GSt, OverlapRule.GNs };
        internal static readonly int UpOffset = I1Layout.HalfScalarOffset + 2 * Array.IndexOf(I1Layout.HalfScalars, "u_p");
        internal static readonly int VpOffset = I1Layout.HalfScalarOffset + 2 * Array.IndexOf(I1Layout.HalfScalars, "v_p");
        internal static readonly int PrecipOffset = I1Layout.HalfScalarOffset + 2 * Array.IndexOf(I1Layout.HalfScalars, "precip_rate");
        internal static readonly int TotalOffset = I1Layout.ByteScalarOffset + Array.IndexOf(I1Layout.ByteScalars, "total_cover");

        // The packed state of record texel t of a keyframe's raw bytes (I1Layout.StrideBytes per texel), into o[4 t .. 4 t + 3].
        internal static void Pack(byte[] raw, int t, uint[] o)
        {
            int r = t * I1Layout.StrideBytes;
            uint cu = raw[r + I1Layout.AmountOffset + OverlapRule.GCu];
            uint deck8 = 0;
            float amount = 0f, baseSum = 0f, topSum = 0f;
            foreach (int g in DeckGenera)
            {
                byte b = raw[r + I1Layout.AmountOffset + g];
                deck8 += b;
                float a = b * InvByte;
                if (!(a > 0f)) continue;
                amount += a;
                baseSum += a * Half(raw, r + I1Layout.BaseOffset + 2 * g);
                topSum += a * Half(raw, r + I1Layout.TopOffset + 2 * g);
            }
            if (deck8 > 255u) deck8 = 255u;
            ushort deckBase = amount > 0f ? HalfPrecision.ToBits(baseSum / amount) : Bits(raw, r + I1Layout.BaseOffset + 2 * OverlapRule.GSc);
            ushort deckTop = amount > 0f ? HalfPrecision.ToBits(topSum / amount) : Bits(raw, r + I1Layout.TopOffset + 2 * OverlapRule.GSc);
            uint total = raw[r + TotalOffset];
            o[4 * t] = cu | (deck8 << 8) | (total << 16);
            o[4 * t + 1] = Bits(raw, r + I1Layout.BaseOffset + 2 * OverlapRule.GCu) | ((uint)deckBase << 16);
            o[4 * t + 2] = deckTop | ((uint)Bits(raw, r + PrecipOffset) << 16);
            o[4 * t + 3] = Bits(raw, r + UpOffset) | ((uint)Bits(raw, r + VpOffset) << 16);
        }

        // ---- the unpacked fields of one texel (the bake's twin reads them)
        internal static float CuAmount(uint[] p, int t) { return (p[4 * t] & 0xffu) / 255f; }
        internal static float DeckAmount(uint[] p, int t) { return ((p[4 * t] >> 8) & 0xffu) / 255f; }
        internal static float Total(uint[] p, int t) { return ((p[4 * t] >> 16) & 0xffu) / 255f; }
        internal static float CuBase(uint[] p, int t) { return Safe(HalfPrecision.FromBits((ushort)(p[4 * t + 1] & 0xffffu))); }
        internal static float DeckBase(uint[] p, int t) { return Safe(HalfPrecision.FromBits((ushort)(p[4 * t + 1] >> 16))); }
        internal static float DeckTop(uint[] p, int t) { return Safe(HalfPrecision.FromBits((ushort)(p[4 * t + 2] & 0xffffu))); }
        internal static float Precip(uint[] p, int t) { return Safe(HalfPrecision.FromBits((ushort)(p[4 * t + 2] >> 16))); }
        internal static float Up(uint[] p, int t) { return Safe(HalfPrecision.FromBits((ushort)(p[4 * t + 3] & 0xffffu))); }
        internal static float Vp(uint[] p, int t) { return Safe(HalfPrecision.FromBits((ushort)(p[4 * t + 3] >> 16))); }

        private static ushort Bits(byte[] raw, int at) { return (ushort)(raw[at] | (raw[at + 1] << 8)); }

        private static float Half(byte[] raw, int at) { return Safe(HalfPrecision.FromBits(Bits(raw, at))); }

        // a NaN or infinite half never enters the field (FieldI1Keyframe's rule; the regime pass writes none)
        private static float Safe(float v) { return float.IsNaN(v) || float.IsInfinity(v) ? 0f : v; }
    }
}
