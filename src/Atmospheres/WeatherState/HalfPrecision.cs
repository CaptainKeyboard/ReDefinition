using System;

// The namespace stays FieldQuery while the dome field (OLD-SYSTEMS row 1) stands: 23 files of it, of its tests and of its frozen player scenes
// name the class there; on the weather's side only I1Layout does.
namespace ReDefinition.Atmospheres.FieldQuery
{
    // IEEE 754 binary16 rounding (round to nearest even) for the CPU twin of the half-float maps the GPU reads (RGBAHalf textures): the twin
    // rounds every stored map value as the upload does, so twin and GPU read the same numbers. Normal and subnormal ranges; overflow to
    // infinity. Also the 16-bit pattern for the upload.
    internal static class HalfPrecision
    {
        internal static ushort ToBits(float value)
        {
            uint f = BitConverter.ToUInt32(BitConverter.GetBytes(value), 0);
            uint sign = (f >> 16) & 0x8000u;
            int exp = (int)((f >> 23) & 0xffu);
            uint mant = f & 0x7fffffu;
            if (exp == 0xff)
                return (ushort)(sign | 0x7c00u | (mant != 0 ? 0x200u : 0u));
            int e = exp - 127 + 15;
            if (e >= 0x1f)
                return (ushort)(sign | 0x7c00u);
            if (e <= 0)
            {
                if (e < -10)
                    return (ushort)sign;
                mant |= 0x800000u;
                int shift = 14 - e;
                uint half = mant >> shift;
                uint rem = mant & ((1u << shift) - 1u);
                uint mid = 1u << (shift - 1);
                if (rem > mid || (rem == mid && (half & 1u) != 0))
                    half++;
                return (ushort)(sign | half);
            }
            uint h = sign | ((uint)e << 10) | (mant >> 13);
            uint r = mant & 0x1fffu;
            if (r > 0x1000u || (r == 0x1000u && (h & 1u) != 0))
                h++;
            return (ushort)h;
        }

        internal static float FromBits(ushort bits)
        {
            uint sign = (uint)(bits & 0x8000) << 16;
            int exp = (bits >> 10) & 0x1f;
            uint mant = (uint)(bits & 0x3ff);
            uint f;
            if (exp == 0)
            {
                if (mant == 0)
                    f = sign;
                else
                {
                    int e = -1;
                    do
                    {
                        mant <<= 1;
                        e++;
                    } while ((mant & 0x400u) == 0);
                    f = sign | ((uint)(127 - 15 - e) << 23) | ((mant & 0x3ffu) << 13);
                }
            }
            else if (exp == 0x1f)
                f = sign | 0x7f800000u | (mant << 13);
            else
                f = sign | ((uint)(exp - 15 + 127) << 23) | (mant << 13);
            return BitConverter.ToSingle(BitConverter.GetBytes(f), 0);
        }

        internal static float Round(float value)
        {
            return FromBits(ToBits(value));
        }
    }
}
