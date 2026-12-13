// The march pass's shared body: the field include, the pass's resources and uniforms, the interleave helpers, MarchBody and the light
// fill's body. Included by the product compute (ReDefinitionAtmospheresFieldMarch.compute) and the weather player's form-knob test asset,
// so the knob kernels run the same body on the same uniforms.

#ifndef REDEFINITION_FIELD_MARCH_BODY_INCLUDED
#define REDEFINITION_FIELD_MARCH_BODY_INCLUDED

#include "CloudDensityField.cginc"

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
#if defined(MARCH_WORK_COUNT)
    // S0 P20 R4 THE WORK ROWS (kernel MarchWork; FieldWorkRows reads them back): _MarchSteps (march queries, of them with cloud, near-tap
    // queries, loop iterations), _MarchStats (0: no query skips its density since the slabs-first lever was reverted, J computed, J
    // requested, 1 when the march loop ran: the ray met the shell)
    _MarchSteps[px] = float4(o.samples, g_workCloudy, g_lightCount.z, g_workIters);
    _MarchStats[px] = float4(0.0, g_lightCount.y, g_lightCount.x, g_workIters > 0.0 ? 1.0 : 0.0);
#else
    _MarchStats[px] = float4(o.dc, o.samples, o.capHit, o.entries);
#endif
#if defined(MARCH_WORK_COUNT)
#elif defined(FS_LIGHT_COUNT)
    // the light's counters (kernel MarchLightCount): _FsMeasure.z <= 1.5 the counts, > 1.5 the per-cascade reads (CloudFieldLight.cginc)
    _MarchSteps[px] = _FsMeasure.z > 1.5 ? g_lightCascade : g_lightCount;
#else
    // _FsMeasure.z = 1 writes the split of the floor / end / skip steps instead
    _MarchSteps[px] = _FsMeasure.z > 0.5 ? o.steps2 : o.steps;
#endif
}

RWTexture3D<float4> _FsLvOut;   // the cascaded light volume as the fill writes it (the same texture as _FsLv)

// The cascaded light volume's fill (CloudFieldLight.cginc): thread (i, j, z) with z = c s_f + s fills voxel (i, j) of slice
// (_FsLvOrigin[c].w + s) mod slices of cascade c (s_f = _FsLvFill.y slices per frame; FS9 (5a): _FsLvOrigin[c].w = this frame's first
// slice of cascade c, < 0 = c is not filled in this frame, FieldLightVolume.FirstSlice(c, frame)) with (exp(-up / k), exp(-down / k)) of
// the two marches along the light direction (FieldLvFillTau) from the voxel centre at the cascade's voxel; dispatch (128 / 8, 128 / 8,
// s_f x cascades). CPU twin FieldLightVolume.FillTau.
void FieldLightFillBody(uint3 id)
{
    int n = (int)_FsLvGrid.z, nz = (int)_FsLvGrid.w, spf = max((int)(_FsLvFill.y + 0.5), 1);
    int c = (int)id.z / spf, s = (int)id.z - c * spf;
    if ((int)id.x >= n || (int)id.y >= n || c >= FieldLvCascades()) return;
    float4 o = _FsLvOrigin[c];
    if (o.w < 0.0) return;
    int k = ((int)(o.w + 0.5) + s) % max(nz, 1);
    float vox = o.z;
    float dz = (_FsLvZ.y - _FsLvZ.x) / nz;
    float3 p = float3(o.xy + (float2(id.xy) + 0.5) * vox, 0.0);
    // S0 P17: the slice's real height above the voxel (the volume's frame, FieldRealZ; twin FieldLightVolume.VoxelCentre)
    p.z = FieldRealZ(p.xy, _FsLvZ.x + (k + 0.5) * dz);
    // FS14 phase E (2) THE CASCADE HANDOVER (twin FieldLightVolume.FillFootM): c >= 1 fills with the finer cascade's footprint inside its
    // window and blends to its own over FS_LV_HANDOVER_VOXELS of its voxels outside it (geometric, CascadeRatio 4 = exp2(2 t))
    float foot = FieldLvFillFoot(c, p.xy);
    // (FS14 phase F (1) built and REMOVED: a box mean of the finer cascade's fills did not change the read jump and cost +0.23 ms)
    float3 tau = FieldLvFillTau(p, foot);
    // FS13 (b): z the column's union cover, stored linear (twin FieldLightVolume.FillStored)
    _FsLvOut[uint3(id.xy, (uint)(c * nz + k))] = float4(max(exp(-tau.xy / _FsLvZ.w), FS_LV_MIN_STORED), tau.z, 0.0);
}

#endif // REDEFINITION_FIELD_MARCH_BODY_INCLUDED
