// FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): unity/Assets/ReDefinitionAtmospheres/Shaders/
// ReDefinitionAtmospheresFieldMarchBody.cginc as of 2026-12-06 (the FS6 product state at the FS6 freeze, before FS7 changes the product);
// changed: the include guard, this header and the field include (CloudDensityFieldFs6.cginc). Included by ReDefinitionFS6FieldMarch.compute
// only (the knob computes are not frozen). FS7 changes the product code; the product shader is the unity file.
//
// S0 FS6: the march pass's shared body (moved verbatim out of ReDefinitionAtmospheresFieldMarch.compute): the field include, the pass's
// resources and uniforms, the interleave helpers and MarchBody. Included by the PRODUCT compute (ReDefinitionAtmospheresFieldMarch.compute:
// March, Accumulate, Probe, StageDump, LightFill) and the KNOB compute (ReDefinitionAtmospheresFieldMarchKnobs.compute: MarchFs5,
// MarchLightFs5, MarchLightCheap), so both march kernels run the same body on the same uniforms; the knob kernels live in their own asset
// so the product asset's compile time is its own and stays under Unity's import limit.

#ifndef REDEFINITION_FIELD_MARCH_BODY_FS6_INCLUDED
#define REDEFINITION_FIELD_MARCH_BODY_FS6_INCLUDED

#include "CloudDensityFieldFs6.cginc"

Texture2D<float> _MarchDistance;
RWTexture2D<float4> _MarchColour;
RWTexture2D<float4> _MarchStats;
RWTexture2D<float4> _MarchSteps;
float4 _FsStrip;        // x0, y0 of the dispatch (lattice units with the interleave), z 1 = linear output, w 0
float4 _FsInterleave;   // x cell size n (1 = off), y slot (0 .. n^2 - 1), zw 0

Texture2D<float4> _FsHistory;
Texture2D<float> _FsHistDist;
RWTexture2D<float4> _FsAccum;
RWTexture2D<float> _FsAccumDist;
float4 _FsTemporal;     // x weight of a new sample, y 1 = history valid, z 1 = point history read (control), w 1 = 2 x 2 box (R1)
float4 _FsTemporal2;    // FS4 (5): x 1 = no 2 x 2 clamp of the history read, y new-sample weight under motion (0 = x always), z the motion
                        // (px / frame) from which y applies (ramp over z .. 2 z), w 0
RWTexture2D<float> _FsRejectOut;   // FS4 (5): 1 where the distance rejection fired this frame (logged share)
float4 _FsPrevFwd;      // previous unjittered camera (as the composite's _Prev*)
float4 _FsPrevRight;
float4 _FsPrevUp;
float4 _FsPrevDelta;    // xyz o - o_prev (m), w 0
float4 _FsCloudShift;   // xyz the Cu band's own displacement since the previous frame (m, body frame), w 0
float4 _FsCloudShift2;  // xyz the Sc band's (FS3-PLAUSIBILITY R2)
float4 _FsProbeDir;     // FS3-PLAUSIBILITY R4: xyz the probe ray's local direction, w the step delta (m); (0, 0, 0, 0) = the vertical default

StructuredBuffer<float4> _FsProbeIn;
RWStructuredBuffer<float4> _FsProbeOut;
RWStructuredBuffer<float> _FsProbeClear;
RWStructuredBuffer<float4> _FsProbeStage;
RWStructuredBuffer<float4> _FsDump;
uint _FsProbeCount;

int FsCell()
{
    return max(1, (int)(_FsInterleave.x + 0.5));
}

int2 FsSlot()
{
    int n = FsCell();
    int s = (int)(_FsInterleave.y + 0.5) % (n * n);
    return int2(s % n, s / n);
}

bool FsMarchedThisFrame(int2 px)
{
    int n = FsCell();
    if (n == 1) return true;
    int2 r = (px - FsSlot()) % n;
    return all(r == 0);
}

void MarchBody(uint3 id)
{
    int n = FsCell();
    uint2 px = n > 1 ? (uint)n * (id.xy + (uint2)_FsStrip.xy) + (uint2)FsSlot() : id.xy + (uint2)_FsStrip.xy;
    if (px.x >= (uint)_MarchTarget.x || px.y >= (uint)_MarchTarget.y) return;
    float dist = _MarchDistance.Load(int3(px, 0));
    MarchOut o = MarchPixel(px, dist);
    float a = o.colour.a;
    float3 c = o.colour.rgb;
    if (_FsStrip.z < 0.5)
    {
        // STAND-IN display conversion: premultiplied a x encode(L / a x exposure), encode = x^(1/2.2) (the Gamma ARGBHalf target)
        c = a > 1e-6 ? a * pow(max(c / a * _FsSunColour.w, 0.0), 1.0 / 2.2) : 0.0;
    }
    if (!(all(c == c) && a == a)) { c = 0.0; a = 0.0; }
    _MarchColour[px] = float4(c, a);
    _MarchStats[px] = float4(o.dc, o.samples, o.capHit, o.entries);
    // FS4 (3): _FsMeasure.z = 1 writes the split of the floor / end / skip steps instead
    _MarchSteps[px] = _FsMeasure.z > 0.5 ? o.steps2 : o.steps;
}

#endif // REDEFINITION_FIELD_MARCH_BODY_FS6_INCLUDED
