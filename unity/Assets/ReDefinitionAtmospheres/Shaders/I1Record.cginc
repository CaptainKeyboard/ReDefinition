// THE I1 GRID-L0 RECORD ON THE GPU (P2-v4 6 I1; S0-PLAN P17). CPU twin of the layout: src/Atmospheres/WeatherState/I1Layout.cs (the
// I1_OFF_* offsets below equal I1Layout's; tests/ReDefinition.Tests/Atmospheres/WeatherState/P17I1LayoutTests.cs reads this file).
// A keyframe is a ByteAddressBuffer of L0Cube.Count records at I1_STRIDE bytes (118 B record + 2 B pad), texels in L0Cube index order
// (face-row). Halves sit on 2-byte boundaries: one aligned 32-bit load and f16tof32 of its low or high half. No reader in S0 before P20.

#ifndef REDEFINITION_I1_RECORD_INCLUDED
#define REDEFINITION_I1_RECORD_INCLUDED

#define I1_LAYOUT_VERSION 1
#define I1_GENERA 10
#define I1_RECORD_BYTES 118
#define I1_STRIDE 120
// the particle class byte in the first pad byte (I1Layout.ParticleClassOffset, D-MOD-1 G3)
#define I1_OFF_PARTICLE_CLASS 118
#define I1_OFF_BASE 0
#define I1_OFF_TOP 20
#define I1_OFF_H_EFF 40
#define I1_OFF_BL_DEPTH 42
#define I1_OFF_FOG_TOP 44
#define I1_OFF_FOG_VISIBILITY 46
#define I1_OFF_WIND 48
#define I1_OFF_W_BL_TOP 64
#define I1_OFF_W_MID 66
#define I1_OFF_W_JET 68
#define I1_OFF_U_P 70
#define I1_OFF_V_P 72
#define I1_OFF_T_SURFACE 74
#define I1_OFF_FREEZING_LEVEL 76
#define I1_OFF_EIS 78
#define I1_OFF_CAPE 80
#define I1_OFF_PRECIP_RATE 82
#define I1_OFF_DEFORMATION 84
#define I1_OFF_AMOUNT 86
#define I1_OFF_TAU 96
#define I1_OFF_TOTAL_COVER 106
#define I1_OFF_RH_LOW 107
#define I1_OFF_RH_MID 108
#define I1_OFF_RH_HIGH 109
#define I1_OFF_RAIN_FRACTION 110
#define I1_OFF_SNOW_FRACTION 111
#define I1_OFF_SLEET_FRACTION 112
#define I1_OFF_CONVECTIVE_FRACTION 113
#define I1_OFF_CELL_REGIME 114
#define I1_OFF_ORGANISATION 115
#define I1_OFF_CIRRUS_ORIGIN 116
#define I1_OFF_DEFORMATION_AXIS 117
#define I1_TAU_MIN 0.1
#define I1_TAU_MAX 400.0

// The half at a byte offset of texel t (offset even).
float I1Half(ByteAddressBuffer b, uint t, uint off)
{
    uint a = t * I1_STRIDE + off;
    uint w = b.Load(a & ~3u);
    return f16tof32((a & 2u) != 0u ? (w >> 16) : (w & 0xffffu));
}

uint I1Byte(ByteAddressBuffer b, uint t, uint off)
{
    uint a = t * I1_STRIDE + off;
    return (b.Load(a & ~3u) >> (8u * (a & 3u))) & 0xffu;
}

float I1UNorm8(ByteAddressBuffer b, uint t, uint off)
{
    return (float)I1Byte(b, t, off) / 255.0;
}

float I1SNorm8(ByteAddressBuffer b, uint t, uint off)
{
    int v = (int)I1Byte(b, t, off);
    if (v >= 128) v -= 256;
    return max(-1.0, (float)v / 127.0);
}

// genus g (Ci Cc Cs Ac As Ns Sc St Cu Cb)
float I1Amount(ByteAddressBuffer b, uint t, uint g) { return I1UNorm8(b, t, I1_OFF_AMOUNT + g); }
float I1Base(ByteAddressBuffer b, uint t, uint g) { return I1Half(b, t, I1_OFF_BASE + 2u * g); }
float I1Top(ByteAddressBuffer b, uint t, uint g) { return I1Half(b, t, I1_OFF_TOP + 2u * g); }

// tau_E: byte 0 = 0, 1..255 log-spaced over [I1_TAU_MIN, I1_TAU_MAX] (twin I1Layout.FromTauLog8)
float I1TauE(ByteAddressBuffer b, uint t, uint g)
{
    uint v = I1Byte(b, t, I1_OFF_TAU + g);
    if (v == 0u) return 0.0;
    return exp(log(I1_TAU_MIN) + (float)(v - 1u) / 254.0 * (log(I1_TAU_MAX) - log(I1_TAU_MIN)));
}

// wind level k (0..3): (u, v) m/s
float2 I1Wind(ByteAddressBuffer b, uint t, uint k)
{
    return float2(I1Half(b, t, I1_OFF_WIND + 4u * k), I1Half(b, t, I1_OFF_WIND + 4u * k + 2u));
}

#endif // REDEFINITION_I1_RECORD_INCLUDED
