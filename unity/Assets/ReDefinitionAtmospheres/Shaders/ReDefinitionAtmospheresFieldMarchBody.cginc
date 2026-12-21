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
RWTexture2D<float> _MarchIters;   // S0 P20 L4-2 per pixel the march loop's iterations (MARCH_LANE_ITERS kernels; read by LaneCount)
#define FS_NAN_FLAG 65536.0         // gf-pkg-5 item 1: added to _MarchIters where MarchWrite zeroed a NaN pixel (iterations stay < 16 515)
float4 _FsStrip;        // x0, y0 of the dispatch (lattice units with the interleave), z 1 = linear output, w 0
float4 _FsInterleave;   // x cell size n (1 = off), y slot (0 .. n^2 - 1), z 1 = THE LATTICE LAYOUT (CLEAN-1, the game host: _MarchColour,
                        // _MarchStats, _MarchSteps and _MarchIters hold this frame's lattice only, ceil(W / n) x ceil(H / n) texels, texel
                        // (px - slot) / n; FsStore), w 1 = THE PRODUCT'S OUTPUTS ONLY (CLEAN-1, R28, the game host: the diagnostic _MarchSteps
                        // and _FsRejectOut are not written); z = w = 0: full-size targets and every output (the weather player's scenes)

Texture2D<float4> _FsHistory;
Texture2D<float> _FsHistDist;
RWTexture2D<float4> _FsAccum;
RWTexture2D<float> _FsAccumDist;
float4 _FsTemporal;     // x weight of a new sample, y 1 = history valid, z 1 = point history read (control), w GF2 the re-anchor
                        // cross-fade's new-sample weight (0 = no fade; FieldHostRenderer.FadeWeight)
float4 _FsTemporalMotion;   // x 1 = SAV-1 V1b variance clip (FsVarianceClip; 0 = the 3 x 3 min / max box), y new-sample weight under motion (0 = _FsTemporal.x always), z the motion (px / frame) from which y applies
                            // (ramp over z .. 2 z), w 1 = no box clamp of the history (SAV-1 item 0 (d) diagnostic; 0 in the product)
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

// D-GF-74 THE FAR-ONLY SPARSE LATTICE (owner 12-21: cell 4 + V1b only where the cloud lies beyond 30 km; FieldHostFrame.SparseFar):
// two lattices in one frame, cell 3 (the _MarchColour / _MarchStats targets) and cell 4 (_MarchColour4 / _MarchStats4, _FsInterleave4); per
// pixel the weight of the cell 4 reconstruction w = saturate((d - near) / (far - near)) from the PREVIOUS frame's accumulated d_c at the pixel
// (_FsHistDist; clear sky counts as far; no history: w .5, both). Each march runs only in the tiles whose dilated class needs its lattice
// (D-GF-77, FsMixSkip); Accumulate runs the reconstruction of each lattice the pixel needs (g_lat4
// selects the lattice for FsCell / FsSlot / FsStore / FsLatColour / FsLatDc) and blends them by w over the band (no hard switch: no
// flicker between the lattices). _FsMix: x 1 = on, y near (m), z far (m), w 1 = this march dispatch is the cell 4 one.
Texture2D<float4> _MarchColour4;
Texture2D<float4> _MarchStats4;
float4 _FsInterleave4;  // x 4, y the cell 4 slot of this frame
float4 _FsMix;
static bool g_lat4 = false;

int FsCell()
{
    return max(1, (int)((g_lat4 ? _FsInterleave4.x : _FsInterleave.x) + 0.5));
}

int2 FsSlot()
{
    int n = FsCell();
    int s = (int)((g_lat4 ? _FsInterleave4.y : _FsInterleave.y) + 0.5) % (n * n);
    return int2(s % n, s / n);
}

bool FsMarchedThisFrame(int2 px)
{
    int n = FsCell();
    if (n == 1) return true;
    int2 r = (px - FsSlot()) % n;
    return all(r == 0);
}

// The pixel of lattice position (i, j) of the dispatch (the compact interleaved dispatch: cell n, this frame's slot).
uint2 FsLatticePixel(uint2 ij)
{
    int n = FsCell();
    return n > 1 ? (uint)n * (ij + (uint2)_FsStrip.xy) + (uint2)FsSlot() : ij + (uint2)_FsStrip.xy;
}

bool FsOutsideTarget(uint2 px)
{
    return px.x >= (uint)_MarchTarget.x || px.y >= (uint)_MarchTarget.y;
}

// CLEAN-1 the march targets' texel of this frame's lattice pixel px (px = slot mod n per axis): (px - slot) / n in the lattice layout
// (_FsInterleave.z 1), else px. Each lattice pixel has its own texel, so the layout changes where a value is stored, not the value.
int2 FsStore(int2 px)
{
    if (_FsInterleave.z < 0.5) return px;
    return (px - FsSlot()) / FsCell();
}

// D-GF-74: the current lattice's colour / d_c at its lattice pixel q, whether q was marched (not skipped by the far-only selection), and
// the pixel's cell 4 weight
float4 FsLatColour(int2 q)
{
    return g_lat4 ? _MarchColour4.Load(int3(FsStore(q), 0)) : _MarchColour[FsStore(q)];
}

float FsLatDc(int2 q)
{
    return g_lat4 ? _MarchStats4.Load(int3(FsStore(q), 0)).x : _MarchStats[FsStore(q)].x;
}

// D-GF-77 THE TILE CLASSES (sav0 093023: the per-pixel skip cost the lane compaction and ~29 validity loads per pixel): MixClassify gives
// each FS_MIX_TILE x FS_MIX_TILE pixel tile bit 1 = some pixel needs cell 3 (previous d_c < far), bit 2 = some pixel needs cell 4 (d_c >
// near; no history: both), MixDilate ORs the 3 x 3 neighbour tiles into _FsMixTilesD. A lattice pixel is marched in a lattice only if its
// dilated tile has the lattice's bit, so every lattice sample within FS_MIX_TILE px (> the boxes' 8 px reach) of a pixel that needs the
// lattice exists: Accumulate needs no validity reads, and near-only / far-only tiles run one lattice.
#define FS_MIX_TILE 16
Texture2D<float> _FsMixTilesD;

bool FsMixSkip(uint2 px)
{
    if (_FsMix.x < 0.5) return false;
    uint c = (uint)(_FsMixTilesD.Load(int3(px / FS_MIX_TILE, 0)) + 0.5);
    uint need = _FsMix.w > 0.5 ? 2u : 1u;
    return (c & need) == 0u;
}

float FsFarWeight(int2 px)
{
    if (_FsTemporal.y < 0.5) return 0.5;
    float d = _FsHistDist.Load(int3(px, 0));
    return saturate((d - _FsMix.y) / max(_FsMix.z - _FsMix.y, 1.0));
}

// CLEAN-1 (R28): whether this frame writes the diagnostic outputs (_MarchSteps, _FsRejectOut); off under _FsInterleave.w 1
bool FsDiagnostics()
{
    return _FsInterleave.w < 0.5;
}

// The march's outputs of one pixel px, at its texel t of the march targets (FsStore; the work kernel keeps the full-size layout of its
// own targets, which FieldWorkRows reads).
void MarchWrite(uint2 px, MarchOut o)
{
#if defined(MARCH_WORK_COUNT)
    uint2 t = px;
#else
    uint2 t = (uint2)FsStore((int2)px);
#endif
    float a = o.colour.a;
    float3 c = o.colour.rgb;
#if defined(MARCH_BUDGET_STUB)
    // the budget gate's stubs enter at weight _FsStub.w (0: measured, not seen; CloudDensityField.cginc FieldBudgetStub)
    c += _FsStub.w * (g_stubAcc.rgb + g_stubAcc.www);
#endif
    if (_FsStrip.z < 0.5)
    {
        // STAND-IN display conversion: premultiplied a x encode(L / a x exposure), encode = x^(1/2.2) (the Gamma ARGBHalf target)
        c = a > 1e-6 ? a * pow(max(c / a * _FsSunColour.w, 0.0), 1.0 / 2.2) : 0.0;
    }
    bool nanZeroed = !(all(c == c) && a == a);
    if (nanZeroed) { c = 0.0; a = 0.0; }
    _MarchColour[t] = float4(c, a);
#if defined(MARCH_LANE_ITERS)
    // S0 P20 L4-2 the loop's iterations for the lane gate (LaneCount; kernels March and MarchQueue); gf-pkg-5 item 1: + FS_NAN_FLAG where
    // the pixel's colour or opacity was NaN and both were zeroed (its cloud dropped; LaneCount counts them into _FsLaneOut[4])
    _MarchIters[t] = o.iters + (nanZeroed ? FS_NAN_FLAG : 0.0);
#endif
#if defined(MARCH_WORK_COUNT)
    // S0 P20 R4 THE WORK ROWS (kernel MarchWork; FieldWorkRows reads them back): _MarchSteps (march queries, of them with cloud, near-tap
    // queries, loop iterations), _MarchStats (J computed, J requested, 1 when the march loop ran: the ray met the shell; w the ray's d_c in
    // m, MARCH_FAR without cloud: SAV-1 item 0 (b), the band share by distance)
    _MarchSteps[t] = float4(o.samples, g_workCloudy, g_lightCount.z, g_workIters);
    _MarchStats[t] = float4(g_lightCount.y, g_lightCount.x, g_workIters > 0.0 ? 1.0 : 0.0, o.dc);
#else
    // x d_c (read by Accumulate); yzw diagnostics (field queries, cap hit, entries; the game host's R32F target keeps x only)
    _MarchStats[t] = float4(o.dc, o.samples, o.capHit, o.entries);
#endif
#if defined(MARCH_WORK_COUNT)
#elif defined(FS_LIGHT_COUNT)
    // the light's counters (kernel MarchLightCount): _FsMeasure.z <= 1.5 the counts, > 1.5 the per-cascade reads (CloudFieldLight.cginc)
    _MarchSteps[t] = _FsMeasure.z > 1.5 ? g_lightCascade : g_lightCount;
#else
    // _FsMeasure.z = 1 writes the split of the floor / end / skip steps instead (diagnostic: not under _FsInterleave.w 1)
    if (FsDiagnostics()) _MarchSteps[t] = _FsMeasure.z > 0.5 ? o.steps2 : o.steps;
#endif
}

void MarchBody(uint3 id)
{
    uint2 px = FsLatticePixel(id.xy);
    if (FsOutsideTarget(px)) return;
    // D-GF-74 / D-GF-77: the far-only selection by tile class (this dispatch's lattice is not needed in the pixel's dilated tile); the
    // product March / MarchQueue kernels only (FS_MIX_SELECT)
#if defined(FS_MIX_SELECT)
    if (FsMixSkip(px)) return;
#endif
    float dist = _MarchDistance.Load(int3(px, 0));
    MarchOut o = MarchPixel(px, dist);
    MarchWrite(px, o);
}

// ---------------------------------------------------------------- S0 P20 L4-2 THE LANE GATE AND THE LANE-COMPACTED MARCH
//
// THE LANE-COMPACTED MARCH (P4-v4 lever L4-2, "M9 lane compaction / persistent threads", allowed below 0.60 active lanes): an 8 x 8 group
// marches the FS_QUEUE_RAYS lattice pixels of its tile; each thread starts with ray gi and, when its ray ends, takes the next ray index
// from the group's counter (gsQueueNext), so a warp keeps marching live rays instead of idling behind its longest one (persistent threads
// with work pulling: Aila and Laine 2009, see the credits). Each ray runs the same source as March (MarchRayStart, MarchLoopStart,
// CloudMarchLoopBody.cginc, MarchRayOut, MarchWrite) from the same per-thread field state (MARCH_RAY_RESET): the same samples in the same
// order, the same result; only the lane that runs it changes.
// THE LANE GATE'S COUNT (kernel LaneCount after the frame's march, either kernel): per lattice pixel its loop's iterations (_MarchIters, the
// work of its lane), summed, and per warp of March (8 x 4 lattice pixels of an 8 x 8 group, rows 0-3 / 4-7) 32 x the largest, summed; their
// ratio is FieldWorkRows.Lanes32's active-lane share (pixels outside the target and without a segment count 0). Into _FsLaneOut as 64-bit
// sums (low word, carry word).
#define FS_QUEUE_TILE 16                                // lattice pixels per side of a MarchQueue group's tile (a multiple of 8)
#define FS_QUEUE_RAYS (FS_QUEUE_TILE * FS_QUEUE_TILE)   // rays per group
#define FS_QUEUE_THREADS 64                             // threads per MarchQueue group (8 x 8, 4 rays per thread; measured: 8 x 4 with 8 rays
                                                        // per thread was 0.6-1.0 ms faster at flight_20km and 1.7 ms slower at orbit_slant)
// the literal guard of the thread's loop: every ray's iterations and one pull per ray
#define FS_QUEUE_GUARD (FS_QUEUE_RAYS * (MARCH_ONE_SITE_ITERATIONS + 1) + 64)

RWStructuredBuffer<uint> _FsLaneOut;   // 0, 1 the iterations (low, carry); 2, 3 the warps' 32 x largest (low, carry)
groupshared uint gsLaneSum;
groupshared uint gsLaneNan;
groupshared uint gsLaneMax[2];
groupshared uint gsQueueNext;

void FsLaneAdd(uint slot, uint v)
{
    uint before;
    InterlockedAdd(_FsLaneOut[slot], v, before);
    if (before + v < before) InterlockedAdd(_FsLaneOut[slot + 1], 1u);
}

void FsLaneCountBody(uint3 id, uint gi)
{
    if (gi == 0)
    {
        gsLaneSum = 0;
        gsLaneNan = 0;
    }
    if (gi < 2) gsLaneMax[gi] = 0;
    GroupMemoryBarrierWithGroupSync();
    uint2 px = FsLatticePixel(id.xy);
    uint s = FsOutsideTarget(px) ? 0u : (uint)(_MarchIters[FsStore((int2)px)] + 0.5);
    // gf-pkg-5 item 1: the NaN flag split off (MarchWrite's FS_NAN_FLAG)
    uint nan = s >> 16;
    s &= 0xFFFFu;
    InterlockedAdd(gsLaneSum, s);
    InterlockedMax(gsLaneMax[gi >> 5], s);
    if (nan > 0u) InterlockedAdd(gsLaneNan, 1u);
    GroupMemoryBarrierWithGroupSync();
    if (gi == 0)
    {
        FsLaneAdd(0, gsLaneSum);
        FsLaneAdd(2, 32u * (gsLaneMax[0] + gsLaneMax[1]));
        if (gsLaneNan > 0u) InterlockedAdd(_FsLaneOut[4], gsLaneNan);
    }
}

// ray r of a tile -> its lattice offset: 8 x 8 blocks in row order (block r / 64), row-major inside
uint2 FsQueueOffset(uint r)
{
    uint blk = r >> 6, per = FS_QUEUE_TILE / 8;
    return uint2(((blk % per) << 3) + (r & 7u), ((blk / per) << 3) + ((r >> 3) & 7u));
}

void MarchQueueBody(uint3 gid, uint gi)
{
    // the queue's first free ray after the FS_QUEUE_THREADS the threads start with
    if (gi == 0) gsQueueNext = FS_QUEUE_THREADS;
    GroupMemoryBarrierWithGroupSync();
    uint2 tile0 = gid.xy * FS_QUEUE_TILE;
    uint ray = gi, rayIt = 0;
    bool live = false, fresh = true;
    uint2 px = uint2(0, 0);
    // the ray's state as MarchPixel holds it
    float3 d = float3(0.0, 0.0, 1.0);
    float b = 0.0, xi = 0.0, sA = 0.0, sB = 0.0, s2A = 0.0, s2B = 0.0;
    bool second = false;
    MarchLoop L = MarchLoopStart();
    float nMax = min(_MarchLimits.x, 4096.0);
    int reqMax = min((int)_MarchLimits.z, 8);
    int seg = -1, phase = MARCH_PHASE_STEP, k = 0, which = 0, kc = 0, ks = 1;
    float t = 0.0, tB = 0.0, pred = MARCH_FAR, dl = 0.0, ts = 0.0, geo = 0.0, cosZ = 1.0, clear = 0.0;
    bool capped = false;
#if defined(MARCH_LIGHT_TAP)
    CoverageSample xPend = (CoverageSample)0;
    int phasePend = MARCH_PHASE_STEP;
#endif
#define MARCH_BODY_NEXT break
#define MARCH_BODY_END { ended = true; break; }
    [loop]
    for (uint guard = 0; guard < FS_QUEUE_GUARD; guard++)
    {
        if (!live)
        {
            // the next ray of the tile (the thread's own first, then the group's counter)
            if (!fresh) InterlockedAdd(gsQueueNext, 1u, ray);
            fresh = false;
            if (ray >= FS_QUEUE_RAYS) break;
            px = FsLatticePixel(tile0 + FsQueueOffset(ray));
            if (FsOutsideTarget(px)) continue;
#if defined(FS_MIX_SELECT)
            // D-GF-77: a ray of a lattice its tile does not need is not pulled into a lane (the compaction keeps the lanes busy)
            if (FsMixSkip(px)) continue;
#endif
#ifdef MARCH_RAY_RESET
            MARCH_RAY_RESET;
#endif
            float dist = _MarchDistance.Load(int3(px, 0));
            if (!MarchRayStart(px, dist, d, b, xi, sA, sB, second, s2A, s2B))
            {
                MarchWrite(px, MarchNone());
                continue;
            }
            L = MarchLoopStart();
            seg = -1;
            phase = MARCH_PHASE_STEP;
            k = 0;
            which = 0;
            kc = 0;
            ks = 1;
            t = 0.0;
            tB = 0.0;
            pred = MARCH_FAR;
            dl = 0.0;
            ts = 0.0;
            geo = 0.0;
            cosZ = 1.0;
            clear = 0.0;
            capped = false;
#if defined(MARCH_LIGHT_TAP)
            xPend = (CoverageSample)0;
            phasePend = MARCH_PHASE_STEP;
#endif
            rayIt = 0;
            live = true;
        }
        // one iteration of the ray's loop (MarchPixel's body)
        bool ended = false;
        do
        {
#include "CloudMarchLoopBody.cginc"
        } while (false);
        rayIt += 1;
        if (ended || rayIt >= MARCH_ONE_SITE_ITERATIONS)
        {
            MarchWrite(px, MarchRayOut(L, capped, (float)rayIt));
            live = false;
        }
    }
#undef MARCH_BODY_NEXT
#undef MARCH_BODY_END
}

RWTexture3D<float4> _FsLvOut;   // the cascaded light volume as the fill writes it (the same texture as _FsLv)
RWTexture3D<float4> _FsLvFrameOut;   // GF-BLOCKS: the columns' frames as the fill writes them (the same texture as _FsLvFrame)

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
    // FS14 phase E (2) THE CASCADE HANDOVER (twin FieldLightVolume.FillFootM): c >= 1 fills with the finer cascade's footprint inside its
    // window and blends to its own over FS_LV_HANDOVER_VOXELS of its voxels outside it (geometric, CascadeRatio 4 = exp2(2 t))
    float foot = FieldLvFillFoot(c, p.xy);
    // S0 P17: the slice's real height above the voxel (the volume's frame, FieldRealZ; twin FieldLightVolume.VoxelCentre)
    // GPF-1: the column's frame once (one chain read), shared with the fill's paths up and down; GF-BLOCKS (D-GF-51): at the fill's
    // footprint (twin FieldLightVolume.ColumnFrame)
    // c < FS_LV_FRAME_FROM: the level-0 frame as before (twin FieldLightVolume.LayFootM)
    FsFrame fr = FieldFrameAtFoot(p.xy, c >= FS_LV_FRAME_FROM ? foot : 0.0);
    p.z = FieldRealZOf(fr, _FsLvZ.x + (k + 0.5) * dz);
    // the frame for every read of this cascade (FieldLvStoredZ): FS_LV_FRAME_RES^2 samples of the column, each at its own point and fill
    // footprint (twin FieldLightVolume.FrameSample), written by the thread of slice 0 (once per refresh cycle of the cascade: a lay fills
    // every slice, slice 0 included, before it is drawn; the chains' frame moves far slower than the 16 - 64 frames of a cycle)
    if (k == 0 && c >= FS_LV_FRAME_FROM)
    {
        float sub = vox / FS_LV_FRAME_RES;
        // [loop]: unrolled, the nine frame reads made LightFill 1.5 x as long (2985 fxc slots) and the fill +0.010 ms per frame in the
        // player timing pair (F2), looped 2084 slots and +0.004 ms (F3)
        [loop]
        for (int b = 0; b < FS_LV_FRAME_RES; b++)
        {
            [loop]
            for (int a = 0; a < FS_LV_FRAME_RES; a++)
            {
                uint2 t = id.xy * FS_LV_FRAME_RES + uint2(a, b);
                float2 ps = o.xy + (float2(t) + 0.5) * sub;
                FsFrame fs = FieldFrameAtFoot(ps, FieldLvFillFoot(c, ps));
                _FsLvFrameOut[uint3(t, (uint)(c - FS_LV_FRAME_FROM))] = float4(fs.hEff, fs.dReal, fs.off, 0.0);
            }
        }
    }
    // (FS14 phase F (1) built and REMOVED: a box mean of the finer cascade's fills did not change the read jump and cost +0.23 ms)
    float3 tau = FieldLvFillTauAt(p, foot, fr);
    // FS13 (b): z the column's union cover, stored linear (twin FieldLightVolume.FillStored)
    _FsLvOut[uint3(id.xy, (uint)(c * nz + k))] = float4(max(exp(-tau.xy / _FsLvZ.w), FS_LV_MIN_STORED), tau.z, 0.0);
}

#endif // REDEFINITION_FIELD_MARCH_BODY_INCLUDED
