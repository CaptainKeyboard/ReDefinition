// FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudFieldLight.cginc
// as of 2026-12-06 (the FS6 product state at the FS6 freeze, before FS7 changes the product); changed: the include guard and this header.
// Included by CloudDensityFieldFs6.cginc. CPU twin: Runner/FS6/Fs6FieldLight.cs and Fs6FieldLightVolume.cs. The frozen compute
// (ReDefinitionFS6FieldMarch.compute) compiles only the product mode (FS_LIGHT_MODE 1); the knob modes stay in the text unused. FS7 changes
// the product code; the product shader is the unity file.
//
// S0 FS6 (7) FIELD LIGHT (S0-PLAN FS6 "Items 7 and 8 CONCRETE" (7); LOOK-1121-STUDY 4b; FIELD-CLOUDS-RESEARCH 3). Included by
// CloudDensityField.cginc after the field query and FS5's FieldStandInJ, before the march loop. CPU twin: src/Atmospheres/DensityField/
// FieldLight.cs (J, the sun paths) and FieldLightVolume.cs (the volume's layout, fill and read). Still a STAND-IN light (F5 / P06 own it).
//
// The density is the field's ENTRY POINT FieldSample (a black box here: mean extinction = c_vol x k), so the light follows whatever N
// the field query computes; FieldLightExt is the only call site.
// WHERE: J only at samples with density > 0 (CloudMarchLoop's MarchApply returns before MARCH_J when the query reports no cloud;
//   Schneider 2017, Nubis: "light only at non-zero density"). J is reused within max(_FsLight2.x, 2 w_F) along the ray (FS2's rule).
// MODES (compile time per kernel, FS_LIGHT_MODE below; 0 = FS5's FieldStandInJ unchanged in kernel MarchLightFs5):
//   1 SPLIT (product, kernels March and MarchFs5): where the light volume's window holds q = p + sun Ln: ONE near tap of FieldSample at
//     the sample's footprint at p + sun Ln / 2, Ln = min(_FsLight4.y = 12 m, path) (the near form with its billows: lobes shadow each
//     other), plus ONE trilinear read of the light volume _FsLv at q; outside the window the cheap taps of mode 2; blended in its fade band.
//   2 CHEAP (knob lightcheap, kernel MarchLightCheap): _FsLight4.z taps of FieldSample at the footprint max(w_F, _FsLight4.w, len / 2),
//     the first over _FsLight4.x, then doubling, the last stretched to the path's end; no volume, no fill.
// J = E [ sum_{i<N} b^i P(cos theta, c^i) e^(-a^i tau) x powder + A_ms mu0 e^(-tau / tau_ms) / pi ] + A / (1 + K (1 - g) tau_up),
//   P(mu, s) = (1 - w_b) HG(mu, s g0) + w_b HG(mu, s g1) (dual lobe; _FsPhase2.x = w_b, 0 = one lobe), tau_up = c_vol k (z_top(type) - z)
//   (analytic ambient by height, no taps). Constants and their sources: FieldLight.cs.
// LIGHT VOLUME (LightFill kernel in ReDefinitionAtmospheresFieldMarch.compute): ONE cascade of 128 x 128 x 32 voxels of 19.53125 m (a
//   2.5 km window; layout and its CPU-check reason in FieldLightVolume.cs; the code keeps up to FS_LV_CASCADES_MAX cascades) over
//   [z_base, z_top] in the field's chart frame, one 3D texture (RHalf, 1 MB), stored exp(-tau / 4); per voxel a direct sun march of
//   FieldSample at the voxel's footprint; 4 of the 32 slices per frame round-robin (a full refresh every 8 frames). Reimplemented after our
//   11-21 LV1 (b321e9df) and Schneider 2023 (Nubis^3 summed-density voxels every 8 frames); no code taken.

#ifndef REDEFINITION_CLOUD_FIELD_LIGHT_FS6_INCLUDED
#define REDEFINITION_CLOUD_FIELD_LIGHT_FS6_INCLUDED

Texture3D<float> _FsLv;              // the light volume: (x, y, cascade x slices + slice), exp(-tau / store k)
#define FS_LV_CASCADES_MAX 4
float4 _FsLvGrid;                    // x voxel (m) of cascade 0, y the factor per cascade, z grid N (x, y), w slices per cascade
float4 _FsLvOrigin[FS_LV_CASCADES_MAX];   // xy cascade c's window origin (chart m), zw 0
float4 _FsLvInfo;                    // x cascades (<= FS_LV_CASCADES_MAX), yzw 0
float4 _FsLvZ;                       // x z_base, y z_top (m), z fade (voxels), w store k
float4 _FsLvFill;                    // x the first global slice of this frame's fill, y count, z fill taps max, w the longest sun path (m)
float4 _FsLight4;                    // x the cheap path's first tap (m), y the near tap's length (m), z cheap taps, w cheap footprint floor (m)
float4 _FsPhase2;                    // x back-lobe weight w_b (0 = one lobe), y back-lobe g1, z ambient K, w 0

// The light mode is a COMPILE-TIME choice per kernel (one copy of the field query per kernel; ReDefinitionAtmospheresFieldMarch.compute:
// March = 1 volume (product), MarchFs5 = 0 (FS_LIGHT_FS5), MarchCheap = 2 (FS_LIGHT_CHEAP)); _FsLight4.x only reports it.
#if defined(FS_LIGHT_FS5)
#define FS_LIGHT_MODE 0
#elif defined(FS_LIGHT_CHEAP)
#define FS_LIGHT_MODE 2
#else
#define FS_LIGHT_MODE 1
#endif

#define FS_LV_MIN_STORED 6.2e-5
#define FS_LV_FILL_TAPS_MAX 16

// The field's mean extinction at p for footprint w (the density entry point; the light's only call of it).
float FieldLightExt(float3 p, float w)
{
    float clr;
    float4 s = FieldSample(p, w, 0.0, _FsSun.xyz, false, clr);
    float e = s.x * s.y;
    return e == e ? e : 0.0;   // NaN guard
}

float FieldLightPath(float z)
{
    return min(max(_FsLvZ.y - z, 0.0) / max(_FsSun.z, 0.1), _FsLvFill.w);
}

// ---------------------------------------------------------------- the volume

// The fill of one voxel centre (twin FieldLightVolume.DirectTau): n = clamp(ceil(path / voxel), 1, taps max) equal taps at the voxel's
// footprint.
float FieldLvFillTau(float3 p, float vox)
{
    float path = FieldLightPath(p.z);
    if (!(path > 0.0)) return 0.0;
    int n = clamp((int)ceil(path / vox), 1, min((int)_FsLvFill.z, FS_LV_FILL_TAPS_MAX));
    float len = path / n;
    float tau = 0.0;
    [loop]
    for (int i = 0; i < FS_LV_FILL_TAPS_MAX; i++)
    {
        if (i >= n) break;
        tau += FieldLightExt(p + _FsSun.xyz * ((i + 0.5) * len), vox) * len;
    }
    return tau;
}

float FieldLvVoxel(int c)
{
    return _FsLvGrid.x * pow(_FsLvGrid.y, (float)c);
}

float2 FieldLvOrigin(int c)
{
    return _FsLvOrigin[c].xy;
}

// The window weight of cascade c at xy (twin FieldLightVolume.WindowWeight).
float FieldLvWeight(int c, float2 xy)
{
    float2 g = (xy - FieldLvOrigin(c)) / FieldLvVoxel(c) - 0.5;
    float n1 = _FsLvGrid.z - 1.0;
    float d = min(min(g.x, n1 - g.x), min(g.y, n1 - g.y));
    return saturate(d / max(_FsLvZ.z, 1e-3));
}

// ONE trilinear fetch of cascade c, decoded (twin FieldLightVolume.ReadCascade); the slice coordinate is clamped inside the cascade.
float FieldLvCascade(int c, float3 q)
{
    float vox = FieldLvVoxel(c);
    float nz = _FsLvGrid.w;
    float2 uv = (q.xy - FieldLvOrigin(c)) / (vox * _FsLvGrid.z);
    float dz = (_FsLvZ.y - _FsLvZ.x) / nz;
    float gz = clamp((q.z - _FsLvZ.x) / dz - 0.5, 0.0, nz - 1.0);
    float s = _FsLv.SampleLevel(fs_linear_clamp_sampler, float3(uv, (c * nz + gz + 0.5) / (_FsLvInfo.x * nz)), 0);
    return -_FsLvZ.w * log(max(s, FS_LV_MIN_STORED));
}

// The volume's optical depth at q and its weight w (twin FieldLightVolume.Read): the finest cascade whose window holds q, faded into the
// next; ONE fetch, two in a fade band (one call site of the fetch in a [loop]).
float FieldLvRead(float3 q, out float w)
{
    w = 0.0;
    if (q.z >= _FsLvZ.y)
    {
        w = 1.0;
        return 0.0;
    }
    float sum = 0.0;
    int nc = min((int)(_FsLvInfo.x + 0.5), FS_LV_CASCADES_MAX);
    [loop]
    for (int c = 0; c < FS_LV_CASCADES_MAX; c++)
    {
        if (c >= nc || !(w < 1.0)) break;
        float wc = FieldLvWeight(c, q.xy);
        if (!(wc > 0.0)) continue;
        float take = (1.0 - w) * wc;
        sum += take * FieldLvCascade(c, q);
        w += take;
    }
    return w > 0.0 ? sum / w : 0.0;
}

// ---------------------------------------------------------------- the sun paths

// Mode 1, THE PRODUCT SPLIT (twin FieldLight.SunTauVolume; coordinator's decision 12-06): inside the volume's window (one cascade,
// 19.5 m voxels) the near tap + the volume read; outside it the cheap path's taps; in the window's fade band (weight w) both,
//   tau = w (tau_near + tau_volume(q)) + (1 - w) tau_cheap(p).
// All taps share ONE call site of the entry point (a [loop]: k = 0 the near tap, k = 1 .. taps the cheap taps), so the kernel holds one
// copy of the field query for the light (FS6 (7a): two call sites doubled the March kernel's texture instructions).
float FieldSunTauVolume(float3 p, float wF, float path)
{
    float3 sun = _FsSun.xyz;
    float ln = min(_FsLight4.y, path);
    float wv;
    float tv = FieldLvRead(p + sun * ln, wv);
    int taps = clamp((int)(_FsLight4.z + 0.5), 1, 3);
    float first = min(_FsLight4.x, path / taps);
    float tauN = 0.0, tauC = 0.0, sum = 0.0, li = first;
    [loop]
    for (int k = 0; k < 4; k++)
    {
        float len, w;
        float3 c;
        if (k == 0)
        {
            if (!(wv > 0.0) || !(ln > 0.0)) continue;
            len = ln;
            c = p + sun * (0.5 * ln);
            w = wF;
        }
        else
        {
            if (!(wv < 1.0) || k > taps || !(path > 0.0)) break;
            int j = k - 1;
            if (j == 0) len = first;
            else
            {
                li *= 2.0;
                len = j == taps - 1 ? max(path - sum, 0.0) : min(li, path - sum);
            }
            c = p + sun * (sum + 0.5 * len);
            w = max(max(wF, _FsLight4.w), 0.5 * len);
            sum += len;
            if (!(len > 0.0)) continue;
        }
        float e = FieldLightExt(c, w) * len;
        if (k == 0) tauN = e;
        else tauC += e;
    }
    return wv * (tauN + tv) + (1.0 - wv) * tauC;
}

// Mode 2 (twin FieldLight.SunTauCheap / CheapSteps).
float FieldSunTauCheap(float3 p, float wF, float path)
{
    float3 sun = _FsSun.xyz;
    int taps = clamp((int)(_FsLight4.z + 0.5), 1, 4);
    if (!(path > 0.0)) return 0.0;
    float first = min(_FsLight4.x, path / taps);
    float rest = path - first, li = first, sum = 0.0, s = 0.0, tau = 0.0;
    [loop]
    for (int k = 0; k < 4; k++)
    {
        if (k >= taps) break;
        float len;
        if (k == 0) len = first;
        else
        {
            li *= 2.0;
            len = k == taps - 1 ? max(path - sum, 0.0) : min(li, rest);
        }
        sum += len;
        rest = path - sum;
        if (len > 0.0)
            tau += FieldLightExt(p + sun * (s + 0.5 * len), max(max(wF, _FsLight4.w), 0.5 * len)) * len;
        s += len;
    }
    return tau;
}

// ---------------------------------------------------------------- J

float FieldLightPhase(float cosT, float s)
{
    return (1.0 - _FsPhase2.x) * FieldHG(cosT, s * _FsPhase.x) + _FsPhase2.x * FieldHG(cosT, s * _FsPhase2.y);
}

// The top of the type layer holding z (both: the higher; none: the shell top) (twin FieldLight.TypeTop).
float FieldLightTypeTop(float z)
{
    bool in0 = z >= _FsLayer[0].x && z <= _FsLayer[0].y;
    bool in1 = z >= _FsLayer[1].x && z <= _FsLayer[1].y;
    return (in0 && in1) ? max(_FsLayer[0].y, _FsLayer[1].y) : (in0 ? _FsLayer[0].y : (in1 ? _FsLayer[1].y : _FsLvZ.y));
}

float3 FieldLightJ(CoverageSample x, float ts, float3 d, float b)
{
#if FS_LIGHT_MODE == 0
    return FieldStandInJ(x, ts, d, b);
#else
    if (_FsSun.w <= 0.0) return _MarchLight.xyz;   // the flat_light cell
    float wF = MarchFootprint(ts);
    if (abs(ts - g_lightT) <= max(_FsLight2.x, 2.0 * wF)) return g_lightJ;
    float3 p = FieldChart(ts, d, b);
    float3 v = FieldLocalDir(d);
    float path = FieldLightPath(p.z);
    // the light's queries must not change the march's per-sample state (the union length, the clear distance)
    float keepLv = g_fsLv, keepClear = g_fsClear;
#if FS_LIGHT_MODE == 1
    float tau = FieldSunTauVolume(p, wF, path);
#else
    float tau = FieldSunTauCheap(p, wF, path);
#endif
    g_fsLv = keepLv;
    g_fsClear = keepClear;
    float cosT = dot(v, _FsSun.xyz);
    float sum = 0.0, bi = 1.0, ai = 1.0, ci = 1.0;
    int oct = (int)_FsMs.w;
    [unroll]
    for (int o = 0; o < FS_OCTAVES_MAX; o++)
    {
        if (o < oct) sum += bi * FieldLightPhase(cosT, ci) * exp(-ai * tau);
        bi *= _FsMs.y;
        ai *= _FsMs.x;
        ci *= _FsMs.z;
    }
    float powder = 1.0 - _FsAmbient.w * 0.5 * (1.0 - cosT) * exp(-2.0 * tau);
    float mu0 = max(_FsSun.z, 0.05);
    float tauUp = max(x.cVol * x.k, 0.0) * max(FieldLightTypeTop(p.z) - p.z, 0.0);
    float amb = 1.0 / (1.0 + _FsPhase2.z * (1.0 - _FsPhase.x) * tauUp);
    float3 J = _FsSunColour.rgb * (sum * powder + _FsLight2.z * mu0 * exp(-tau / max(_FsLight2.w, 1e-3)) / FS_PI) + _FsAmbient.rgb * amb;
    g_lightT = ts;
    g_lightJ = J;
    return J;
#endif
}

#endif // REDEFINITION_CLOUD_FIELD_LIGHT_FS6_INCLUDED
