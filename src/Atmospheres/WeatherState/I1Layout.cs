using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.Atmospheres.WeatherState
{
    // THE I1 GRID-L0 RECORD (P2-v4 6 I1 "Grid-L0 fields per texel (118 B, recounted; 393 216 texels = 46-48 MB per keyframe), GPU-resident";
    // S0-PLAN P17 "I1 grid-L0 record (P2 6)"). Engine-free. The grid is L0Cube (P11's equiangular cube, 6 x 256^2 texel centres, face-row
    // order; area ratio max / min 1.41). HLSL twin of the layout: I1Record.cginc (the I1_OFF_* offsets equal Offsets below; tested).
    //
    // THE 118 BYTES (P2-v4 6's field list; the formats are the plan's; the ORDER is P17's choice: grouped by format so every Half sits on a
    // 2-byte boundary and the GPU reads it with one 32-bit load and f16tof32):
    //   Halves (43 x 2 = 86 B), from offset 0: base[10], top[10] (genus order Ci Cc Cs Ac As Ns Sc St Cu Cb, m body, effective column);
    //     h_eff; BL depth; fog top; fog visibility (m, unscaled); wind u0 v0 u1 v1 u2 v2 u3 v3 (m/s at the header's four heights); w at BL
    //     top, mid, jet (m/s); u_p, v_p (m/s); T surface (deg C); wet-bulb freezing level (m); EIS-equivalent (K); CAPE-equivalent (J/kg);
    //     precipitation rate (mm/h); deformation magnitude (1/s).
    //   Bytes (32 B), from offset 86: amount[10] UNorm8; tau_E[10] log UNorm8; total projected cover UNorm8; RH low, mid, high UNorm8; rain,
    //     snow, sleet-freezing fractions UNorm8; convective fraction UNorm8; cell regime SNorm8; organisation UNorm8; cirrus origin UNorm8;
    //     deformation axis UNorm8 (angle / pi in [0, 1)).
    // GPU STRIDE 120 B (P17's choice): the record padded by 2 bytes to whole 32-bit words (ByteAddressBuffer loads), 47.2 MB per keyframe,
    // inside the plan's 46-48 MB.
    // tau_E LOG UNorm8 (P17's choice; the plan says "log UNorm8" only): byte 0 = tau 0 (no cloud); 1..255 = tau log-spaced from TauMin 0.1 to
    // TauMax 400 (the ISCCP classes reach 379), 3.3 % per step.
    // Header (one per keyframe): the layout version, N, the four wind heights (body m above h_eff, WindProfile), TauMin, TauMax.
    internal static class I1Layout
    {
        internal const int LayoutVersion = 1;
        internal const int Genera = 10;
        internal const int RecordBytes = 118;
        internal const int StrideBytes = 120;
        // THE PARTICLE CLASS (D-MOD-1 G3; I2 "particle class"): one byte per texel in the first of the stride's two pad bytes, so the record's
        // 118 bytes and the 120 B stride are unchanged; BodyParameters.ParticleClass (water = 0: a water body's keyframes keep their bits)
        internal const int ParticleClassOffset = RecordBytes;
        internal const float TauMin = 0.1f, TauMax = 400f;
        // WindProfile's level heights, reference-equivalent metres above h_eff (body = / s_v)
        internal static readonly double[] WindHeightsRefM = { 10.0, 1000.0, 3000.0, 9000.0 };

        internal enum Format { Half, UNorm8, SNorm8 }

        internal struct Field
        {
            internal string Name;
            internal Format Format;
            internal int Offset;
        }

        // Scalar Half fields after base[10] and top[10], in order.
        internal static readonly string[] HalfScalars =
        {
            "h_eff", "bl_depth", "fog_top", "fog_visibility",
            "wind_u0", "wind_v0", "wind_u1", "wind_v1", "wind_u2", "wind_v2", "wind_u3", "wind_v3",
            "w_bl_top", "w_mid", "w_jet", "u_p", "v_p",
            "t_surface", "freezing_level", "eis", "cape", "precip_rate", "deformation",
        };

        // Scalar byte fields after amount[10] and tau[10], in order (cell_regime is SNorm8, the rest UNorm8).
        internal static readonly string[] ByteScalars =
        {
            "total_cover", "rh_low", "rh_mid", "rh_high", "rain_fraction", "snow_fraction", "sleet_fraction", "convective_fraction",
            "cell_regime", "organisation", "cirrus_origin", "deformation_axis",
        };

        internal const int BaseOffset = 0, TopOffset = 2 * Genera, HalfScalarOffset = 4 * Genera;
        internal static readonly int ByteOffset = HalfScalarOffset + 2 * HalfScalars.Length;
        internal static readonly int AmountOffset = ByteOffset, TauOffset = ByteOffset + Genera, ByteScalarOffset = ByteOffset + 2 * Genera;

        private static Dictionary<string, Field> fields;

        // Every field by name ("base_3", "amount_9", "h_eff", ...).
        internal static Dictionary<string, Field> Fields
        {
            get
            {
                if (fields != null) return fields;
                var d = new Dictionary<string, Field>(StringComparer.Ordinal);
                for (int g = 0; g < Genera; g++)
                {
                    d["base_" + g] = new Field { Name = "base_" + g, Format = Format.Half, Offset = BaseOffset + 2 * g };
                    d["top_" + g] = new Field { Name = "top_" + g, Format = Format.Half, Offset = TopOffset + 2 * g };
                    d["amount_" + g] = new Field { Name = "amount_" + g, Format = Format.UNorm8, Offset = AmountOffset + g };
                    d["tau_" + g] = new Field { Name = "tau_" + g, Format = Format.UNorm8, Offset = TauOffset + g };
                }
                for (int i = 0; i < HalfScalars.Length; i++)
                    d[HalfScalars[i]] = new Field { Name = HalfScalars[i], Format = Format.Half, Offset = HalfScalarOffset + 2 * i };
                for (int i = 0; i < ByteScalars.Length; i++)
                    d[ByteScalars[i]] = new Field
                    {
                        Name = ByteScalars[i], Format = ByteScalars[i] == "cell_regime" ? Format.SNorm8 : Format.UNorm8, Offset = ByteScalarOffset + i,
                    };
                fields = d;
                return d;
            }
        }

        // The keyframe's bytes at the GPU stride (texels in L0Cube index order).
        internal static long KeyframeBytes(int texels = L0Cube.Count)
        {
            return (long)texels * StrideBytes;
        }

        // ---------------------------------------------------------------- encodings

        internal static byte UNorm8(float v)
        {
            float c = v < 0f ? 0f : (v > 1f ? 1f : v);
            return (byte)Math.Floor(c * 255f + 0.5f);
        }

        internal static float FromUNorm8(byte b)
        {
            return b / 255f;
        }

        // D3D's SNORM8: -127..127 (-128 reads as -1).
        internal static byte SNorm8(float v)
        {
            float c = v < -1f ? -1f : (v > 1f ? 1f : v);
            return unchecked((byte)(sbyte)Math.Floor(c * 127f + 0.5f));
        }

        internal static float FromSNorm8(byte b)
        {
            return Math.Max(-1f, (sbyte)b / 127f);
        }

        internal static byte TauLog8(float tau)
        {
            if (!(tau > 0f)) return 0;
            double t = (Math.Log(Math.Max(tau, TauMin)) - Math.Log(TauMin)) / (Math.Log(TauMax) - Math.Log(TauMin));
            int b = 1 + (int)Math.Floor(Math.Min(1.0, t) * 254.0 + 0.5);
            return (byte)Math.Min(255, b);
        }

        internal static float FromTauLog8(byte b)
        {
            if (b == 0) return 0f;
            return (float)Math.Exp(Math.Log(TauMin) + (b - 1) / 254.0 * (Math.Log(TauMax) - Math.Log(TauMin)));
        }

        // ---------------------------------------------------------------- pack / unpack

        // Writes one record at dst[offset .. offset + RecordBytes) and, where dst holds the stride, the particle class at
        // ParticleClassOffset (the last pad byte stays the caller's).
        internal static void Pack(I1Record r, byte[] dst, int offset)
        {
            if (offset + ParticleClassOffset < dst.Length) dst[offset + ParticleClassOffset] = r.ParticleClass;
            for (int g = 0; g < Genera; g++)
            {
                PutHalf(dst, offset + BaseOffset + 2 * g, r.BaseM[g]);
                PutHalf(dst, offset + TopOffset + 2 * g, r.TopM[g]);
                dst[offset + AmountOffset + g] = UNorm8(r.Amount[g]);
                dst[offset + TauOffset + g] = TauLog8(r.TauE[g]);
            }
            for (int i = 0; i < HalfScalars.Length; i++)
                PutHalf(dst, offset + HalfScalarOffset + 2 * i, r.Halves[i]);
            for (int i = 0; i < ByteScalars.Length; i++)
                dst[offset + ByteScalarOffset + i] = ByteScalars[i] == "cell_regime" ? SNorm8(r.Bytes[i]) : UNorm8(r.Bytes[i]);
        }

        internal static I1Record Unpack(byte[] src, int offset)
        {
            var r = new I1Record();
            if (offset + ParticleClassOffset < src.Length) r.ParticleClass = src[offset + ParticleClassOffset];
            for (int g = 0; g < Genera; g++)
            {
                r.BaseM[g] = GetHalf(src, offset + BaseOffset + 2 * g);
                r.TopM[g] = GetHalf(src, offset + TopOffset + 2 * g);
                r.Amount[g] = FromUNorm8(src[offset + AmountOffset + g]);
                r.TauE[g] = FromTauLog8(src[offset + TauOffset + g]);
            }
            for (int i = 0; i < HalfScalars.Length; i++)
                r.Halves[i] = GetHalf(src, offset + HalfScalarOffset + 2 * i);
            for (int i = 0; i < ByteScalars.Length; i++)
            {
                byte b = src[offset + ByteScalarOffset + i];
                r.Bytes[i] = ByteScalars[i] == "cell_regime" ? FromSNorm8(b) : FromUNorm8(b);
            }
            return r;
        }

        private static void PutHalf(byte[] dst, int at, float v)
        {
            ushort h = HalfPrecision.ToBits(v);
            dst[at] = (byte)h;
            dst[at + 1] = (byte)(h >> 8);
        }

        private static float GetHalf(byte[] src, int at)
        {
            return HalfPrecision.FromBits((ushort)(src[at] | (src[at + 1] << 8)));
        }
    }

    // One I1 texel unquantised (the fields of I1Layout; Halves / Bytes in I1Layout.HalfScalars / ByteScalars order).
    internal sealed class I1Record
    {
        internal readonly float[] Amount = new float[I1Layout.Genera];
        internal readonly float[] BaseM = new float[I1Layout.Genera];
        internal readonly float[] TopM = new float[I1Layout.Genera];
        internal readonly float[] TauE = new float[I1Layout.Genera];
        internal readonly float[] Halves = new float[I1Layout.HalfScalars.Length];
        internal readonly float[] Bytes = new float[I1Layout.ByteScalars.Length];
        // the texel's particle class (BodyParameters.ParticleClass; I1Layout.ParticleClassOffset)
        internal byte ParticleClass;

        internal float this[string name]
        {
            get
            {
                int i = Array.IndexOf(I1Layout.HalfScalars, name);
                if (i >= 0) return Halves[i];
                i = Array.IndexOf(I1Layout.ByteScalars, name);
                if (i >= 0) return Bytes[i];
                throw new ArgumentException("no I1 scalar " + name, "name");
            }
            set
            {
                int i = Array.IndexOf(I1Layout.HalfScalars, name);
                if (i >= 0)
                {
                    Halves[i] = value;
                    return;
                }
                i = Array.IndexOf(I1Layout.ByteScalars, name);
                if (i >= 0)
                {
                    Bytes[i] = value;
                    return;
                }
                throw new ArgumentException("no I1 scalar " + name, "name");
            }
        }
    }
}
