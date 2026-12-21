// FIELD LIGHT. Included by CloudDensityField.cginc after the field query, before the march loop. CPU twin: src/Atmospheres/DensityField/
// FieldLight.cs (J, the optical depths; the model, its constants and their sources are described there) and FieldLightVolume.cs (the
// cascades' layout, fill and read). Eddington two-stream (D-LIGHT-2/3); EX extensions pending (P06-EX-REPORT).
//
// The density is the field's ENTRY POINT FieldSample (a black box here: mean extinction = c_vol x k), so the light follows whatever N
// the field query computes; FieldLightCK is the light's call site (fill, probe); the march kernels query the near tap at their one site.
// WHERE: J only at samples with density > 0 (CloudMarchLoop's MarchApply returns before MARCH_J when the query reports no cloud;
//   Schneider 2017, Nubis, PDF p. 97: "light only at non-zero density"). J is reused within max(_FsLightReuse.x, 2 w_F) along the ray.
// THE LIGHT DIRECTION l: the sun above the horizon, else straight up (the sun term is then 0); mu0 = max(l.z, _FsLightPath.w).
//   GF2: PER PLACE (FieldSunAt): the sun, its horizon gate, mu0, the sky's gate and the view's up-cosine at the sample's own chart point;
//   the light volume laid per column (FieldLvFillTau).
// ONE ESTIMATOR OVER THE WHOLE VIEW (FieldSunTau; S0-PLAN FS8 (1)): the cascaded light volume read at ONE point q at the level
//   lambda(q, w_F) (FieldLvLevel: the finest cascade whose window holds q, faded into the next coarser one, never finer than the
//   footprint); NEAR TAP: FS12 (1) point taps of FieldSample at w_F along the path (1 at c0, FS_TAP_POINTS beyond: FieldTapCount /
//   FieldTapOffset, law FieldNearTauSegments; replaces FS11's one box tap) over Ln = _FsLightPath.x x the voxel at the sample, faded out from
//   w_F = voxel / 2 to w_F = voxel (no near tap where the footprint >= the voxel), its optical depth COVER-AWARE for the far weight beta
//   (FS9 (3), FieldNearTau: (1 - beta) c k Ln - ln((1 - beta c) + beta c exp(-k Ln))), queried at the march loop's one query site as its own phase (FS9 (5c), FieldLightPrepare);
//   q = p + l Ln, tau_s = tau_near + up(q),
//   tau_c = up(q) + down(q): far away the cascade's footprint MEAN optical depths (FS8 decision 2026-12-06: the far light = the plain
//   cascade mean; the in-cloud far parts of the first FS8 states are removed).
// J = E [ HG(cos theta, g0) e^(-tau_s) + D_sun(t, T) ] + A D_sky(t, T), t = tau_s mu0, T = max(tau_c mu0, t): the beam's single
//   scattering plus the conservative Eddington two-stream source of a slab of depth T at depth t (sun: collimated; sky: uniform on top).
// CASCADED LIGHT VOLUME (LightFill kernel; FieldLightFillBody in ReDefinitionAtmospheresFieldMarchBody.cginc): FS_LV_CASCADES cascades of
//   128 x 128 x 32 voxels, voxel 19.53125 m x 4^c (windows of 2.5 .. 2560 km about the camera's chart point) over [z_base, z_top] in the
//   field's chart frame, ONE 3D texture (RGHalf, 128 x 128 x 192, 12 MB; cascade c in slices [32 c, 32 c + 32)): (exp(-up / k),
//   exp(-down / k)); per voxel two marches of FieldSample along +l and -l (<= 16 taps each at max(voxel, len / 2), each at most the voxel
//   and 2 slices long along l); 4 of the 32 slices of a cascade per fill round-robin, c0 - c2 in every frame, c3 / c4 / c5 in every 2nd /
//   4th / 8th frame, staggered (FS9 (5a); _FsLvOrigin[c].w).
// COUNTERS (kernel MarchLightCount, define FS_LIGHT_COUNT only; the product March kernel has none): per pixel g_lightCount (J requested,
//   J computed, near taps, 0) and g_lightCascade (computed J per cascade read, packed c0 + 4096 c1,
//   c2 + 4096 c3, c4 + 4096 c5; w the reads of two cascades), written to _MarchSteps by MarchBody.

#ifndef REDEFINITION_CLOUD_FIELD_LIGHT_INCLUDED
#define REDEFINITION_CLOUD_FIELD_LIGHT_INCLUDED

#define FS_LV_CASCADES 6

Texture3D<float4> _FsLv;                 // the cascaded light volume: (exp(-up / k), exp(-down / k), union cover, 0) per voxel (FS13 (b): ARGBHalf)
Texture3D<float4> _FsLvFrame;            // GF-BLOCKS (D-GF-51): per cascade c >= FS_LV_FRAME_FROM (slice c - FS_LV_FRAME_FROM) the frame its columns
                                         // are laid in, (h_eff, Delta, offset, 0) at the fill footprint, FS_LV_FRAME_RES^2 samples a column
                                         // (ARGBFloat, 384 x 384 x 3; written by LightFill, read by FieldLvStoredZ)
#define FS_LV_FRAME_RES 3                // twin FieldLightVolume.FrameRes
#define FS_LV_FRAME_FROM 3               // twin FieldLightVolume.StoredFrameFrom
float4 _FsLvGrid;                        // x cascade 0's voxel (m), y cascades, z grid N (x, y), w slices per cascade
float4 _FsLvOrigin[FS_LV_CASCADES];      // per cascade: xy the window's origin (chart m), z its voxel (m), w this frame's first slice to
                                         // fill (< 0: not filled in this frame; FS9 (5a))
float4 _FsLvZ;                           // x z_base, y z_top (m), z fade (voxels), w store k
float4 _FsLvFill;                        // x the full-rate cascades' first slice (info), y slices per fill (each cascade), z fill taps max, w the longest light path (m)
float4 _FsLightPath;                     // x the near tap's length in voxels (FieldLight.NearVoxels), y log2 of the cascade ratio, z the footprint
                                         // level's offset of the lay floor (FieldLightVolume.FootLevelOffset, FS12 review), w the mu0 floor
float4 _FsLvCam;                         // xy the camera's chart point (the lay floor's camera-centred windows; FieldLightVolume.CameraX / Y), zw 0

#define FS_LV_MIN_STORED 6.2e-5          // just above half precision's smallest normal value 6.10e-5 (the stored RGHalf texels stay normal)
#define FS_LV_FILL_TAPS_MAX 16
#define FS_LV_HANDOVER_VOXELS 8.0        // twin FieldLightVolume.HandoverVoxels (FS14 phase E (2))

#if defined(FS_LIGHT_COUNT)
static float4 g_lightCount = 0.0;        // J requested, J computed, near taps, 0
static float4 g_lightCascade = 0.0;      // computed J per cascade read, packed c0 + 4096 c1, c2 + 4096 c3, c4 + 4096 c5; w two-cascade reads
#endif

// The light's query result (cover c_vol, in-cloud extinction k) from the entry point's (c_vol, k_in, r, L_par); (0, 0) where c k is NaN
// (twin FieldLight.FieldCover's guard).
float2 FieldLightCKOf(float4 s)
{
    float e = s.x * s.y;
    return e == e ? s.xy : float2(0.0, 0.0);   // NaN guard
}

// The field's (cover, in-cloud extinction) at p for footprint w (the density entry point; the light's query of it). Twin
// FieldLight.FieldCover / FieldExtinction: the footprint is HORIZONTAL (a voxel, the sample's footprint), so the query's ray is straight up
// (hz = 0: no pixel-disc vertical extent w |l_xy| in the dome's band; with the sun as the ray a layer thinner than that lost column mass
// about as 1 / w; FS8 run 2026-12-06). The march kernels query the near tap at their one query site instead (MarchQuerySite).
float2 FieldLightCK(float3 p, float w)
{
    float clr;
    g_fsLightQuery = true;
    float2 ck = FieldLightCKOf(FieldSample(p, w, 0.0, float3(0.0, 0.0, 1.0), false, clr));
    g_fsLightQuery = false;
    return ck;
}

// The mean extinction c k at p (the fill's taps).
float FieldLightExt(float3 p, float w)
{
    float2 ck = FieldLightCK(p, w);
    return ck.x * ck.y;
}

// The far weight beta at the footprint w (the AREA part of the dome's c; the first genus's near / far blend, CloudFieldDome.cginc
// FieldDomeShare's beta for type 0; twin DensityFieldSlice.FarWeight(w, texel / FootScale_0) in FieldLight.FieldCover).
float FieldLightBeta(float w)
{
    return saturate(log2(max(w, 1e-6) / (_FsFootInfo.y / _FsDome[0].x)) + 1.0);
}

// FS9 (3) THE NEAR TAP'S OPTICAL DEPTH, COVER-AWARE AND beta-WEIGHTED (twin FieldLight.NearTau; coordinator 12-07 after phase A): the area
// part c_a = beta c takes the march's coverage law (1 - c_a) + c_a exp(-k ln), the near part (1 - beta) c (the rim's density ramp) the FS8
// mean extinction: tau = (1 - beta) c k ln - ln((1 - c_a) + c_a exp(-k ln)).
float FieldNearTau(float2 ck, float ln, float beta)
{
    float c = saturate(ck.x), b = saturate(beta), k = max(ck.y, 0.0);
    float ca = b * c;
    float T = (1.0 - ca) + ca * exp(-k * ln);
    return (1.0 - b) * c * k * ln - log(max(T, 1e-30));
}

// GF2 THE SUN PER PLACE (global-feed DESIGN 2.3, D-GF-1 F8; twin FieldLight.SunAt / ToLocalAt): _FsSun holds the sun in the chart's
// place frame (east, north, up at the chart's origin). At chart point xy (longitude x / (R cos lat0) from the chart's meridian, latitude
// lat0 + y / R in the chart's own frame: CloudMarch.cginc's chart inverted) a direction is turned into THAT point's local frame (the
// chart's x and y directions there, up there): through the chart's base (A the meridian's equator point, E, P the pole),
// a_A = cos(lat0) u - sin(lat0) n, a_P = sin(lat0) u + cos(lat0) n, q = cos(lon) a_A + sin(lon) e, then
// (cos(lon) e - sin(lon) a_A, cos(lat) a_P - sin(lat) q, cos(lat) q + sin(lat) a_P). The identity at the origin; body-generic (R and lat0
// from _MarchPlaceLat). _FsSunPlace.x 0: every point keeps the place frame's components (one sun for the field).
struct FieldPlaceAt
{
    float s0, c0, sl, cl, sp, cp;
};

FieldPlaceAt FieldPlaceOf(float2 xy)
{
    FieldPlaceAt f;
    sincos(_MarchPlaceLat.x, f.s0, f.c0);
    sincos(xy.x / max(_MarchPlaceLat.y, 1.0), f.sl, f.cl);
    sincos(_MarchPlaceLat.x + xy.y / max(_MarchPlaceLat.z, 1.0), f.sp, f.cp);
    return f;
}

float3 FieldToLocal(FieldPlaceAt f, float3 s)
{
    float aA = f.c0 * s.z - f.s0 * s.y, aP = f.s0 * s.z + f.c0 * s.y;
    float q = f.cl * aA + f.sl * s.x;
    return float3(f.cl * s.x - f.sl * aA, f.cp * aP - f.sp * q, f.cp * q + f.sp * aP);
}

// The sun at chart point xy in its local frame (the place frame's components when the sun per place is off).
float3 FieldSunAt(float2 xy)
{
    float3 s = _FsSun.xyz;
    [branch]
    if (_FsSunPlace.x > 0.5) s = FieldToLocal(FieldPlaceOf(xy), _FsSun.xyz);
    return s;
}

// GF2 the sky's gate per place (twin FieldLight.SkyGate; the host's stand-in SkyFactor before GF2): 0 below -5.7 deg sun elevation, 1
// above +5.7 deg, a smoothstep in sin(elevation) between (GF2 fix: the linear ramp's kinks drew straight edges along the iso-elevation
// lines, k20 20261218-235535 gf2.v6_300km); 1 when the sun per place is off (the player's scenes keep their ambient as set).
float FieldSkyGate(float sunUp)
{
    return _FsSunPlace.x < 0.5 ? 1.0 : smoothstep(-0.1, 0.1, sunUp);
}

// GF2 fix THE SUN'S VISIBILITY AT A SAMPLE (twin FieldLight.SunVisible; k20 20261218-235535: the gate "sun above the sample's own
// horizontal plane" cut the sunlight in one step along a straight line across the field). A sample at height h above the sphere of
// radius R sees the sun's centre while sun_up > -sin(dip), sin(dip) = sqrt(1 - (R / (R + h))^2) (the planet's shadow; cloud tops at
// 2.5 km on Kerbin: 5.2 deg below their horizontal), and the star's disc of angular radius alpha (sin alpha = _FsSunPlace.y, the game's
// star radius / its distance; Kerbol from Kerbin 1.1 deg) sets in over +-alpha: the visible share, linear in sun_up + sin(dip) over
// 2 sin(alpha). One sun for the field (_FsSunPlace.x 0): the old gate sun_up > 0.
float FieldSunVisible(float sunUp, float h)
{
    if (_FsSunPlace.x < 0.5) return sunUp > 0.0 ? 1.0 : 0.0;
    float k = _MarchPlaceLat.z / (_MarchPlaceLat.z + max(h, 0.0));
    float e = sunUp + sqrt(saturate(1.0 - k * k));
    return _FsSunPlace.y > 0.0 ? saturate(e / (2.0 * _FsSunPlace.y) + 0.5) : (e > 0.0 ? 1.0 : 0.0);
}

// The light direction at a sample (twin FieldLight.LightDirection): the sun while any of it is visible, never steeper than the mu0 floor
// below the horizontal (a sun under the sample's horizontal but above the planet's limb lights it at grazing incidence: the slab's paths
// stay the upward ones the light volume stores), else straight up (no sun; the sky's vertical depths); its mu0 (twin FieldLight.Mu0).
float3 FieldLightDirOf(float3 s, float vis)
{
    if (!(vis > 0.0)) return float3(0.0, 0.0, 1.0);
    return (_FsSunPlace.x < 0.5 || s.z >= _FsLightPath.w) ? s : normalize(float3(s.xy, _FsLightPath.w));
}

float3 FieldLightDir(float3 p)
{
    float3 s = FieldSunAt(p.xy);
    return FieldLightDirOf(s, FieldSunVisible(s.z, p.z));
}

float FieldLightMu0(float3 l)
{
    return max(l.z, _FsLightPath.w);
}

// The paths from p along l up to z_top and down to z_base (twin FieldLight.PathUpM / PathDownM); S0 P17: z_top / z_base are the volume's
// frame heights carried to real heights above p.xy (FieldRealZ; twin FieldLightVolume.TopRealM / BaseRealM).
float FieldLightPathUp(float3 p, float3 l)
{
    return clamp((FieldRealZ(p.xy, _FsLvZ.y) - p.z) / FieldLightMu0(l), 0.0, _FsLvFill.w);
}

float FieldLightPathDown(float3 p, float3 l)
{
    return clamp((p.z - FieldRealZ(p.xy, _FsLvZ.x)) / FieldLightMu0(l), 0.0, _FsLvFill.w);
}

// ---------------------------------------------------------------- the cascaded volume

// The fill at a point (twin FieldLightVolume.DirectTau): the marches up and down, n = clamp(ceil(path / step), 1, taps max) equal taps
// at the footprint max(vox, len / 2), step = min(vox, FS_LV_FILL_SLICES slices along l) (the vertical structure resolved at every cascade);
// one call site of the entry point for both marches.
#define FS_LV_FILL_SLICES 2.0            // twin FieldLightVolume.FillSlices

// FS14 phase E (2) the fill's query footprint of cascade c at xy (twin FieldLightVolume.FillFootM): the finer cascade's inside its window,
// blending geometrically to c's own over FS_LV_HANDOVER_VOXELS of c's voxels outside it (CascadeRatio 4 = exp2(2 t))
float FieldLvFillFoot(int c, float2 xy)
{
    float vox = _FsLvOrigin[c].z;
    if (c < 1) return vox;
    float4 oc = _FsLvOrigin[c - 1];
    float ext = _FsLvGrid.z * oc.z;
    float2 dd = max(max(oc.xy - xy, xy - (oc.xy + ext)), 0.0);
    float t = saturate(max(dd.x, dd.y) / (FS_LV_HANDOVER_VOXELS * vox));
    return oc.z * exp2(2.0 * t);
}
// GF2 (D-GF-1 F8): the light laid PER COLUMN, l the sun at the voxel's own chart point (not at a cascade's centre: c4 / c5's windows of
// 549 / 2 194 km would put the terminator up to 26 / 105 deg off)
// fr: the frame at p.xy (FieldFrameAt), shared by the paths up and down
float3 FieldLvFillTauAt(float3 p, float vox, FsFrame fr)
{
    float3 l = FieldLightDir(p);
    float mu0 = FieldLightMu0(l);
    float pu = clamp((FieldRealZOf(fr, _FsLvZ.y) - p.z) / mu0, 0.0, _FsLvFill.w);
    float pd = clamp((p.z - FieldRealZOf(fr, _FsLvZ.x)) / mu0, 0.0, _FsLvFill.w);
    float step = min(vox, FS_LV_FILL_SLICES * (_FsLvZ.y - _FsLvZ.x) / _FsLvGrid.w / FieldLightMu0(l));
    int cap = clamp((int)(_FsLvFill.z + 0.5), 1, FS_LV_FILL_TAPS_MAX);
    int nu = pu > 0.0 ? clamp((int)ceil(pu / step), 1, cap) : 0;
    int nd = pd > 0.0 ? clamp((int)ceil(pd / step), 1, cap) : 0;
    float lu = nu > 0 ? pu / nu : 0.0, ld = nd > 0 ? pd / nd : 0.0;
    // FS13 (b): z the column's union cover, the largest saturate(c) of the taps (twin FieldLightVolume.DirectTau(cover, ...) / MarchUnion)
    float3 tau = 0.0;
    [loop]
    for (int i = 0; i < 2 * FS_LV_FILL_TAPS_MAX; i++)
    {
        if (i >= nu + nd) break;
        bool upw = i < nu;
        float len = upw ? lu : ld;
        float s = ((float)(upw ? i : i - nu) + 0.5) * len;
        float2 ck = FieldLightCK(p + (upw ? l : -l) * s, max(vox, 0.5 * len));
        float e = ck.x * ck.y * len;
        if (upw) tau.x += e;
        else tau.y += e;
        tau.z = max(tau.z, saturate(ck.x));
    }
    return tau;
}

float3 FieldLvFillTau(float3 p, float vox)
{
    // GF-BLOCKS: the frame at the fill's footprint (twin FieldLightVolume.DirectTau's TopRealM / BaseRealM at footM)
    // GF-ORBIT2 check F1: the frame read keeps the fill's lambda_8 (g_fsLightQuery; twin DirectTau's TopRealM / BaseRealM under FillQuery)
    g_fsLightQuery = true;
    FsFrame fr = FieldFrameAtFoot(p.xy, vox);
    g_fsLightQuery = false;
    return FieldLvFillTauAt(p, vox, fr);
}

int FieldLvCascades()
{
    return clamp((int)(_FsLvGrid.y + 0.5), 0, FS_LV_CASCADES);
}

// Cascade c's window weight at xy (twin FieldLightVolume.WindowWeight).
float FieldLvWeight(int c, float2 xy)
{
    float4 o = _FsLvOrigin[c];
    float2 g = (xy - o.xy) / o.z - 0.5;
    float n1 = _FsLvGrid.z - 1.0;
    float d = min(min(g.x, n1 - g.x), min(g.y, n1 - g.y));
    return saturate(d / max(_FsLvZ.z, 1e-3));
}

// The window level at xy of windows of the cascades' sizes centred on the chart point centre (twin FieldLightVolume.WindowLevel): c + 1 - w_c
// of the finest window that holds xy, faded; cascades outside every window. Not snapped to voxels (no data in them; a snapped centre would
// move the fade band by a voxel step as the camera moves).
float FieldLvWindowLevelAbout(float2 xy, float2 centre)
{
    int nc = FieldLvCascades();
    float n1 = _FsLvGrid.z - 1.0;
    [loop]
    for (int c = 0; c < FS_LV_CASCADES; c++)
    {
        if (c >= nc) break;
        float vox = _FsLvOrigin[c].z;
        float2 o = centre - 0.5 * _FsLvGrid.z * vox;
        float2 g = (xy - o) / vox - 0.5;
        float d = min(min(g.x, n1 - g.x), min(g.y, n1 - g.y));
        float wc = saturate(d / max(_FsLvZ.z, 1e-3));
        if (wc > 0.0) return (float)c + (1.0 - wc);
    }
    return (float)nc;
}

// The level lambda at xy for the footprint w (twin FieldLightVolume.Level): max(c + 1 - w_c of the finest cascade with w_c > 0,
// log4(w / voxel 0), the floor above), in [0, cascades].
float FieldLvLevel(float2 xy, float w)
{
    int nc = FieldLvCascades();
    float lp = (float)nc;
    [loop]
    for (int c = 0; c < FS_LV_CASCADES; c++)
    {
        if (c >= nc) break;
        float wc = FieldLvWeight(c, xy);
        if (wc > 0.0)
        {
            lp = (float)c + (1.0 - wc);
            break;
        }
    }
    float lf = w > 0.0 ? max(log2(w / _FsLvGrid.x) / _FsLightPath.y, 0.0) : 0.0;
    // FS12 review (2) the floor of a lay away from the camera (twin FieldLightVolume.Level): min(the camera-centred lay's window level,
    // lambda_foot + _FsLightPath.z); equal to the lay's own level where the lay is about the camera
    float floorL = min(FieldLvWindowLevelAbout(xy, _FsLvCam.xy), lf + _FsLightPath.z);
    return min(max(max(lp, lf), floorL), (float)nc);
}

// The voxel at a fractional level (twin FieldLightVolume.VoxelAt).
float FieldLvVoxelAt(float level)
{
    return _FsLvGrid.x * exp2(_FsLightPath.y * level);
}

// GF-BLOCKS (D-GF-51) cascade c's (c >= FS_LV_FRAME_FROM) frame height of q.z: the frame its columns are laid in (at the fill
// footprint), stored by the fill at FS_LV_FRAME_RES^2 points a column and blended bilinearly by ONE fetch (the volume's uv: the frame
// texture's texels subdivide the columns; slice c - FS_LV_FRAME_FROM; twin FieldLightVolume.StoredFrameZ). Before: the level-0 frame
// at q, which put a coarse column's far samples slices off its lay (grey blocks, k20b 20261220-180602).
float FieldLvStoredZ(int c, float3 q)
{
    float4 o = _FsLvOrigin[c];
    float2 uv = (q.xy - o.xy) / (o.z * _FsLvGrid.z);
    float4 fs = _FsLvFrame.SampleLevel(fs_linear_clamp_sampler,
                                       float3(uv, ((float)(c - FS_LV_FRAME_FROM) + 0.5) / (float)(FS_LV_CASCADES - FS_LV_FRAME_FROM)), 0);
    return TtInverse(q.z, fs.x, fs.y, _FsTerrainInfo.y) - fs.z;
}

// ONE trilinear fetch of cascade c at the frame height zv, decoded (twin FieldLightVolume.ReadStored); the slice coordinate is clamped
// to the cascade's slice centres; above z_top no depth up.
float3 FieldLvSample(int c, float3 q, float zv)
{
    float4 o = _FsLvOrigin[c];
    float nz = _FsLvGrid.w;
    float2 uv = (q.xy - o.xy) / (o.z * _FsLvGrid.z);
    float dz = (_FsLvZ.y - _FsLvZ.x) / nz;
    float gz = clamp((zv - _FsLvZ.x) / dz - 0.5, 0.0, nz - 1.0);
    float4 s = _FsLv.SampleLevel(fs_linear_clamp_sampler, float3(uv, ((float)c * nz + gz + 0.5) / (nz * _FsLvGrid.y)), 0);
    float3 t = float3(-_FsLvZ.w * log(max(s.xy, FS_LV_MIN_STORED)), s.z);
    if (zv >= _FsLvZ.y) t.x = 0.0;
    return t;
}

// The volume's optical depths (up, down) at q at the level lambda: (1 - f) R(c0) + f R(c0 + 1), R(cascades) = 0; above z_top up = 0
// (per cascade, in the frame it takes; twin FieldLightVolume.Read / PairFrameZ). One fetch site. The frame height: c < FS_LV_FRAME_FROM
// the level-0 frame at q (one chain read per read, as before: cheaper than the stored fetch where c0 - c2 are read, timing pair 20261221);
// from FS_LV_FRAME_FROM on the stored frame, and c0 + 1 reuses c0's where both lay at one fill footprint at q (the window fade band).
float3 FieldLvRead(float3 q, float level)
{
    int nc = FieldLvCascades();
    int c0 = min((int)floor(level), nc);
    float f = level - (float)c0;
    float3 t = 0.0;
    bool terr = _FsTerrainInfo.x > 0.5;
    float zv = q.z;
    [branch]
    if (terr && c0 < FS_LV_FRAME_FROM) zv = FieldFrameZ(q.xy, q.z);
    float footPrev = -1.0;
    [loop]
    for (int k = 0; k < 2; k++)
    {
        int c = c0 + k;
        float wk = k == 0 ? 1.0 - f : f;
        if (c < nc && wk > 0.0)
        {
            [branch]
            if (terr && c >= FS_LV_FRAME_FROM)
            {
                float foot = FieldLvFillFoot(c, q.xy);
                if (!(abs(foot - footPrev) <= 1e-3 * foot)) zv = FieldLvStoredZ(c, q);
                footPrev = foot;
            }
            t += wk * FieldLvSample(c, q, zv);
        }
    }
#if defined(FS_LIGHT_COUNT)
    int cc = min(c0, FS_LV_CASCADES - 1);
    float4 one = float4(cc == 0 ? 1.0 : (cc == 1 ? 4096.0 : 0.0), cc == 2 ? 1.0 : (cc == 3 ? 4096.0 : 0.0), cc == 4 ? 1.0 : (cc == 5 ? 4096.0 : 0.0),
                        (f > 0.0 && c0 + 1 < nc) ? 1.0 : 0.0);
    if (c0 < nc) g_lightCascade += one;
#endif
    return t;
}

// ---------------------------------------------------------------- the optical depths

// The near tap's length at p (twin FieldLight.NearLength): Ln = _FsLightPath.x x the voxel of the level at p, faded out from w_F = voxel / 2
// to w_F = voxel, clamped to the path up; 0 = no tap. The tap is FieldTapCount(Ln) point queries of the entry point at p + l FieldTapOffset
// at the footprint w_F (one at Ln / 2 for Ln <= 12 m).
float FieldNearLength(float3 p, float wF, float3 l)
{
    float path = FieldLightPathUp(p, l);
    float vox = FieldLvVoxelAt(FieldLvLevel(p.xy, wF));
    return min(_FsLightPath.x * vox * saturate(2.0 - 2.0 * wF / vox), path);
}

// FS12 (1) THE NEAR TAP AS POINT TAPS ALONG THE PATH (twin FieldLight.SunTau, TapCount, TapOffsetM, NearTauSegments): n = 1 at c0 (ln <=
// Ln0 = _FsLightPath.x _FsLvGrid.x, 10.3 m at s_v 3.5), n = FS_TAP_POINTS for c1 / c2 taps, at (i + xi) ln / n (FS13 B1: strata over the
// whole path, FieldTapOffset); each a query at the PIXEL footprint w_F with the field's own blend, no slab, its optical depth over ln / n in 12 m segments
// of the c0 law at the pixel's far weight, summed. Replaces FS11's one box tap (18 - 90 m box: the far rule's relief-less share, vertical
// prism shadows = the fan streaks) and FS12's first fix (the box on the near dome: inflated c, the c1 / c2 rows 10 / 25 % too dark with an
// edge; FS12-CODE-REVIEW 1a). The points are the march loop's light phase, one query per iteration (MARCH_ONE_SITE).
#define FS_TAP_POINTS 3                  // twin FieldLight.TapPoints
// FS14 (d) beyond c1 (ln > FS_TAP_C1_FACTOR Ln0, the cascades' x4 voxel step with 1 % margin) FS_TAP_POINTS_FAR points (twin
// FieldLight.TapPointsFar / TapC1Factor)
#define FS_TAP_POINTS_FAR 2
#define FS_TAP_C1_FACTOR 4.04
int FieldTapCount(float ln)
{
    float ln0 = _FsLightPath.x * _FsLvGrid.x;
    return ln > FS_TAP_C1_FACTOR * ln0 ? FS_TAP_POINTS_FAR : (ln > ln0 ? FS_TAP_POINTS : 1);
}

// FS13 (5) STRATIFIED TAP JITTER (twin FieldLight.TapOffsetM(ln, i, n, xi), TapXi): point i at (i + xi) ln / n, xi the pixel's
// frac(STBN + 1/2) when FS_TAP_JITTER (twin FieldLight.TapJitterOn), else 1/2 (the strata's centres; the LightProbe kernel keeps 1/2).
#define FS_TAP_JITTER 1                  // twin FieldLight.TapJitterOn
#define FS_UNION_EPS 0.05                // twin FieldLight.UnionEps
static float g_fsTapXi = 0.5;

void FieldTapJitter(float xi)
{
#if FS_TAP_JITTER
    g_fsTapXi = frac(xi + 0.5);
#endif
}

// FS13 B1: stratified over the whole path (twin FieldLight.TapOffsetM): s_i = (i + xi) ln / n, c0 included.
float FieldTapOffset(float ln, int i, int n)
{
    return ((float)i + g_fsTapXi) * ln / (float)n;
}

// One point's optical depth over len of the tap ln in segments of s = min(ln, Ln0) at the far weight beta: (1 - beta) c k len - (len / s)
// ln((1 - beta c) + beta c exp(-k s)); one point with len = ln <= Ln0: FieldNearTau exactly.
float FieldNearTauSegments(float2 ck, float len, float ln, float beta)
{
    float s = min(ln, _FsLightPath.x * _FsLvGrid.x);
    if (!(s > 0.0) || !(len > 0.0)) return 0.0;
    float c = saturate(ck.x), b = saturate(beta), k = max(ck.y, 0.0);
    float ca = b * c;
    float T = (1.0 - ca) + ca * exp(-k * s);
    return (1.0 - b) * c * k * len - (len / s) * log(max(T, 1e-30));
}

// tau_s and the chord tau_c at p (twin FieldLight.SunTau): the near taps' optical depth tauN (summed over the tap points) and one cascade
// read at q = p + l ln.
float FieldSunTau(float3 p, float wF, float3 l, float ln, float tauN, out float tauC)
{
    float3 q = p + l * ln;
    float3 t = FieldLvRead(q, FieldLvLevel(q.xy, wF));
    // FS13 (b) the in-cloud chord: the column's depth over its union cover (twin FieldLight.InCloudChord, UnionEps 0.05)
    tauC = (t.x + t.y) / max(t.z, FS_UNION_EPS);
    return tauN + t.x;
}

// ---------------------------------------------------------------- the sources (twin FieldLight.StreamsSun / StreamsSky / Eddington)

// The conservative Eddington streams (F+, F-) at depth t of a slab of depth T lit by a collimated beam at mu0, per unit of its irradiance.
float2 FieldStreamsSun(float t, float T, float mu0, float g)
{
    float gam = 0.75 * (1.0 - g), a = 0.25 * (2.0 - 3.0 * g * mu0), k = gam * mu0 - a;
    float c = -mu0 * ((1.0 + k) - k * exp(-T / mu0)) / (1.0 + gam * T);
    float tt = min(t, T);
    float e = exp(-tt / mu0);
    float fp = gam * c * tt - mu0 * k * e + c + mu0 * (1.0 + k);
    return float2(fp, fp - (mu0 * e + c));
}

// The same under a uniform sky on the top, per unit of the sky's flux through the top.
float2 FieldStreamsSky(float t, float T, float g)
{
    float gam = 0.75 * (1.0 - g), tt = min(t, T), d = 1.0 + gam * T;
    return float2(gam * (T - tt), 1.0 + gam * (T - tt)) / d;
}

// The Eddington radiance toward the camera, m the up-cosine of the light's way to the camera; at least 0.
float FieldEddington(float2 f, float m, float g)
{
    return max((f.x + f.y) / (2.0 * FS_PI) + 3.0 * g * (f.x - f.y) * m / (4.0 * FS_PI), 0.0);
}

// ---------------------------------------------------------------- J

// J at the chart point p seen along the local view ray v (twin FieldLight.Sources and SunTau); ln, tauN the near taps (FieldSunTau).
// GF2: the sun, its gate, mu0, the sky's gate and m (the view's up-cosine) at p's own place; cos theta = dot(v, sun) is the same in every
// frame (both in the place frame).
float3 FieldLightJAt(float3 p, float3 v, float wF, float ln, float tauN, out float tauS, out float tauC)
{
    float3 s = _FsSun.xyz;
    float m = -v.z;
    [branch]
    if (_FsSunPlace.x > 0.5)
    {
        FieldPlaceAt f = FieldPlaceOf(p.xy);
        s = FieldToLocal(f, _FsSun.xyz);
        m = -FieldToLocal(f, v).z;
    }
    float vis = FieldSunVisible(s.z, p.z);
    float3 l = FieldLightDirOf(s, vis);
    float mu0 = FieldLightMu0(l);
    tauS = FieldSunTau(p, wF, l, ln, tauN, tauC);
    float t = tauS * mu0, T = max(tauC * mu0, t);
    float g = _FsPhase.x;
    float sun = 0.0;
    if (vis > 0.0)
        sun = vis * (FieldHG(dot(v, _FsSun.xyz), g) * exp(-tauS) + FieldEddington(FieldStreamsSun(t, T, mu0, g), m, g));
    float sky = FS_PI * FieldEddington(FieldStreamsSky(t, T, g), m, g) * FieldSkyGate(s.z);
    return _FsSunColour.rgb * sun + _FsAmbient.rgb * sky;
}

// FS9 (5c) THE NEAR TAP AS A PHASE OF THE ONE-SITE LOOP (CloudMarchLoop.cginc, MARCH_LIGHT_TAP): before a cloudy sample is applied the
// loop calls FieldLightPrepare (the J mode: flat light, reuse of the last J, or a new J with its near tap length); where the new J needs
// a tap the loop's NEXT iteration(s) make one field query per tap point (MarchQuerySite with tap = true; FS12 (1): FieldTapCount points, one
// per iteration) and hand each result to FieldLightTapDone, which sums the points' optical depths; then the sample is applied and FieldLightJ
// computes J from the prepared state (FieldSunTau with the summed tauN). The march kernels keep one inlined field query (the light's own
// query site is gone from MarchApply).
// FS10 (3): the state carried from the sample's iteration to the tap's is only the mode and the tap length (plus the loop's waiting
// sample): the chart point is the query site's g_fsSiteP of the iteration that uses it (the tap's query runs at the same ts), the footprint
// MarchFootprint(ts) and the tap point g_fsSiteP + l ln / 2 are recomputed there (FS9 (5c) carried p, w_F and the tap point across the
// loop's back edge: seven more live registers in every iteration, the empty path's included).
// FS12 (1): a new J's tap points are FieldTapCount(ln) consecutive light-phase iterations; their optical depths are summed in g_lightTauN.
static int g_lightMode = 0;              // 0 flat light, 1 reuse g_lightJ, 2 a new J from the prepared state
static float g_lightLn = 0.0;            // the prepared sample's near tap length (0 = no tap)
static int g_lightTapI = 0;              // the next tap point
static float g_lightTauN = 0.0;          // the near taps' summed optical depth

// Prepares J for the sample at ts (the query site's point g_fsSiteP; twin: FieldLight.SunTau's split); true when the near tap must be
// queried (its points at g_fsSiteP + l FieldTapOffset, footprint MarchFootprint(ts), in the next iterations).
bool FieldLightPrepare(float ts, float3 d, float b)
{
    g_lightTauN = 0.0;
    g_lightTapI = 0;
    if (_FsSun.w <= 0.0)
    {
        g_lightMode = 0;   // the flat_light cell
        return false;
    }
    float wF = MarchFootprint(ts);
    if (abs(ts - g_lightT) <= max(_FsLightReuse.x, 2.0 * wF))
    {
        g_lightMode = 1;
        return false;
    }
    // FS18 (1) the weight-based reuse (twin FieldCost.ReuseByWeight): a J exists on the ray and the sample's weight (or the summed weight
    // the J serves, _FsLightReuse.z = 1) stays below the cutoff
    if (_FsLightReuse.y > 0.0 && g_lightT > -1e29 && (_FsLightReuse.z > 0.5 ? g_lightWAcc + g_lightW : g_lightW) < _FsLightReuse.y)
    {
        g_lightWAcc += g_lightW;
        g_lightMode = 1;
        return false;
    }
    g_lightMode = 2;
    float ln = FieldNearLength(g_fsSiteP, wF, FieldLightDir(g_fsSiteP));
    g_lightLn = ln;
    return ln > 0.0;
}

// The tap point g_lightTapI's query result from the loop's query site (the entry point's (c_vol, k_in, r, L_par)): its optical depth over
// ln / n added; true while more points of this J remain (the loop stays in the light phase).
bool FieldLightTapDone(CoverageSample x, float ts)
{
    int n = FieldTapCount(g_lightLn);
    g_lightTauN += FieldNearTauSegments(FieldLightCKOf(float4(x.cVol, x.k, x.r, x.lPar)), g_lightLn / (float)n, g_lightLn,
                                        FieldLightBeta(MarchFootprint(ts)));
#if defined(FS_LIGHT_COUNT)
    g_lightCount.z += 1.0;
#endif
    g_lightTapI += 1;
    return g_lightTapI < n;
}

float3 FieldLightJ(CoverageSample x, float ts, float3 d, float b)
{
    if (g_lightMode == 0) return _MarchLight.xyz;   // the flat_light cell
#if defined(FS_LIGHT_COUNT)
    g_lightCount.x += 1.0;
#endif
    if (g_lightMode == 1) return g_lightJ;
#if defined(FS_LIGHT_COUNT)
    g_lightCount.y += 1.0;
#endif
    float3 v = FieldLocalDir(d);
    float tauS, tauC;
    float3 J = FieldLightJAt(g_fsSiteP, v, MarchFootprint(ts), g_lightLn, g_lightTauN, tauS, tauC);
    g_lightT = ts;
    g_lightJ = J;
    g_lightWAcc = 0.0;
    return J;
}

// FS18 (1) MARCH_LIGHT_WEIGHT: the kept cloudy sample's weight in the pixel, T_before x the step's opacity (twin FieldRayMarch.J), for
// FieldLightPrepare; 1 (never below a cutoff) when the weight reuse is off.
void FieldLightWeight(CoverageSample x, float dl, float T)
{
    g_lightW = 1.0;
    [branch]
    if (_FsLightReuse.y > 0.0) g_lightW = T * MarchStepOpacity(x, dl);
}

// The near taps at p for the probes outside the march (LightProbe): the length and the summed optical depth of the tap points (a second
// entry-point call site, outside the march kernels; the same points and law as the march's light phase).
float FieldNearTapAt(float3 p, float wF, out float tauN)
{
    float3 l = FieldLightDir(p);
    float ln = FieldNearLength(p, wF, l);
    float clr;
    tauN = 0.0;
    if (ln > 0.0)
    {
        int n = FieldTapCount(ln);
        [loop]
        for (int i = 0; i < FS_TAP_POINTS; i++)
        {
            if (i >= n) break;
            float2 ck = FieldLightCKOf(FieldSample(p + l * FieldTapOffset(ln, i, n), wF, 0.0, float3(0.0, 0.0, 1.0), false, clr));
            tauN += FieldNearTauSegments(ck, ln / (float)n, ln, FieldLightBeta(wF));
        }
    }
    return ln;
}

#endif // REDEFINITION_CLOUD_FIELD_LIGHT_INCLUDED
