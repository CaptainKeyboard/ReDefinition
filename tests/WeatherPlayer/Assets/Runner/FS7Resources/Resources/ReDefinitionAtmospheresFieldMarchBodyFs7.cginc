// FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): unity/Assets/ReDefinitionAtmospheres/Shaders/
// ReDefinitionAtmospheresFieldMarchBody.cginc as of 2026-12-06 (the FS7 product state at the FS7 freeze, before FS8 changes the product);
// changed: the include guard, this header and the field include (CloudDensityFieldFs7.cginc). Included by ReDefinitionFS7FieldMarch.compute
// only (the knob compute is not frozen). FS8 changes the product code; the product shader is the unity file.
//
// The march pass's shared body: the field include, the pass's resources and uniforms, the interleave helpers, MarchBody and the light
// fill's body. Included by the product compute (ReDefinitionAtmospheresFieldMarch.compute) and the weather player's form-knob test asset,
// so the knob kernels run the same body on the same uniforms.

#ifndef REDEFINITION_FIELD_MARCH_BODY_FS7_INCLUDED
#define REDEFINITION_FIELD_MARCH_BODY_FS7_INCLUDED

#include "CloudDensityFieldFs7.cginc"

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
float4 _FsTemporal;     // x weight of a new sample, y 1 = history valid, z 1 = point history read (control), w 0
float4 _FsTemporalMotion;   // x 0, y new-sample weight under motion (0 = _FsTemporal.x always), z the motion (px / frame) from which y applies
                        // (ramp over z .. 2 z), w 0
RWTexture2D<float> _FsRejectOut;   // 1 where the distance rejection fired this frame (logged share)
float4 _FsPrevFwd;      // previous unjittered camera (as the composite's _Prev*)
float4 _FsPrevRight;
float4 _FsPrevUp;
float4 _FsPrevDelta;    // xyz o - o_prev (m), w 0
float4 _FsCloudShift;   // xyz the Cu band's own displacement since the previous frame (m, body frame), w 0
float4 _FsCloudShiftSc; // xyz the Sc band's
float4 _FsProbeDir;     // xyz the probe ray's local direction, w the step delta (m); (0, 0, 0, 0) = the vertical default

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
    // _FsMeasure.z = 1 writes the split of the floor / end / skip steps instead
    _MarchSteps[px] = _FsMeasure.z > 0.5 ? o.steps2 : o.steps;
}

RWTexture3D<float2> _FsLvOut;   // the light volume as the fill writes it (the same texture as _FsLv)

// The light volume's fill (CloudFieldLight.cginc): thread (i, j, s) fills voxel (i, j) of slice (_FsLvFill.x + s) mod slices with
// (exp(-up / k), exp(-down / k)) of the two marches along the light direction (FieldLvFillTau) from the voxel centre; dispatch
// (128 / 8, 128 / 8, _FsLvFill.y). CPU twin FieldLightVolume.FillTau.
void FieldLightFillBody(uint3 id)
{
    int n = (int)_FsLvGrid.z, nz = (int)_FsLvGrid.w;
    if ((int)id.x >= n || (int)id.y >= n || (float)id.z >= _FsLvFill.y) return;
    int k = ((int)_FsLvFill.x + (int)id.z) % max(nz, 1);
    float vox = _FsLvGrid.x;
    float dz = (_FsLvZ.y - _FsLvZ.x) / nz;
    float3 p = float3(_FsLvOrigin.xy + (float2(id.xy) + 0.5) * vox, _FsLvZ.x + (k + 0.5) * dz);
    float2 tau = FieldLvFillTau(p, vox);
    _FsLvOut[uint3(id.xy, (uint)k)] = max(exp(-tau / _FsLvZ.w), FS_LV_MIN_STORED);
}

#endif // REDEFINITION_FIELD_MARCH_BODY_FS7_INCLUDED
