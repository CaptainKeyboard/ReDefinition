// FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): unity/Assets/ReDefinitionAtmospheres/Shaders/CloudFieldLight.cginc
// as of 2026-12-06 (the FS7 product state at the FS7 freeze, before FS8 changes the product); changed: the include guard and this header.
// Included by CloudDensityFieldFs7.cginc. CPU twin: Runner/FS7/Fs7FieldLight.cs and Fs7FieldLightVolume.cs. FS8 changes the product
// code; the product shader is the unity file.
//
// FIELD LIGHT. Included by CloudDensityField.cginc after the field query, before the march loop. CPU twin: src/Atmospheres/DensityField/
// FieldLight.cs (J, the optical depths; the model, its constants and their sources are described there) and FieldLightVolume.cs (the
// volume's layout, fill and read). Still a STAND-IN light (F5 / P06 own it).
//
// The density is the field's ENTRY POINT FieldSample (a black box here: mean extinction = c_vol x k), so the light follows whatever N
// the field query computes; FieldLightExt is the only call site.
// WHERE: J only at samples with density > 0 (CloudMarchLoop's MarchApply returns before MARCH_J when the query reports no cloud;
//   Schneider 2017, Nubis, PDF p. 97: "light only at non-zero density"). J is reused within max(_FsLightReuse.x, 2 w_F) along the ray.
// THE LIGHT DIRECTION l: the sun above the horizon, else straight up (the sun term is then 0); mu0 = max(l.z, _FsLightPath.w).
// THE OPTICAL DEPTHS (FieldSunTau): inside the light volume's window ONE near tap of FieldSample at the sample's footprint over
//   Ln = min(_FsLightPath.y, path) plus ONE read of the volume at q = p + l Ln (up and down from q): tau_s = tau_near + up(q), the chord
//   tau_c = up(q) + down(q); outside it _FsLightPath.z cheap taps (the first over _FsLightPath.x, then doubling, the last stretched to the
//   path's end, each at max(w_F, len / 2)) and tau_c = tau_s + sigma_local x the path down to z_base; blended over the fade band.
// J = E [ HG(cos theta, g0) e^(-tau_s) + D_sun(t, T) ] + A D_sky(t, T), t = tau_s mu0, T = max(tau_c mu0, t): the beam's single
//   scattering plus the conservative Eddington two-stream source of a slab of depth T at depth t (sun: collimated; sky: uniform on top).
// LIGHT VOLUME (LightFill kernel; FieldLightFillBody in ReDefinitionAtmospheresFieldMarchBody.cginc): 128 x 128 x 32 voxels of 19.53125 m (a 2.5 km window) over
//   [z_base, z_top] in the field's chart frame, one 3D texture (RGHalf, 2 MB): (exp(-up / k), exp(-down / k)); per voxel two marches of
//   FieldSample along +l and -l (<= 16 taps each at max(voxel, len / 2)); 4 of the 32 slices per frame round-robin.

#ifndef REDEFINITION_CLOUD_FIELD_LIGHT_FS7_INCLUDED
#define REDEFINITION_CLOUD_FIELD_LIGHT_FS7_INCLUDED

Texture3D<float2> _FsLv;             // the light volume: (exp(-up / k), exp(-down / k)) per voxel
float4 _FsLvGrid;                    // x voxel (m), y 0, z grid N (x, y), w slices
float4 _FsLvOrigin;                  // xy the window's origin (chart m), zw 0
float4 _FsLvZ;                       // x z_base, y z_top (m), z fade (voxels), w store k
float4 _FsLvFill;                    // x this frame's first slice, y count, z fill taps max, w the longest light path (m)
float4 _FsLightPath;                    // x the cheap path's first tap (m), y the near tap's length (m), z cheap taps, w the mu0 floor

#define FS_LV_MIN_STORED 6.2e-5      // just above half precision's smallest normal value 6.10e-5 (the stored RGHalf texels stay normal)
#define FS_LV_FILL_TAPS_MAX 16
#define FS_LIGHT_CHEAP_TAPS_MAX 3

// The field's mean extinction at p for footprint w (the density entry point; the light's only call of it).
float FieldLightExt(float3 p, float w)
{
    float clr;
    float4 s = FieldSample(p, w, 0.0, _FsSun.xyz, false, clr);
    float e = s.x * s.y;
    return e == e ? e : 0.0;   // NaN guard
}

// The light direction (twin FieldLight.Direction) and its mu0 (twin FieldLight.Mu0).
float3 FieldLightDir()
{
    return _FsSun.z > 0.0 ? _FsSun.xyz : float3(0.0, 0.0, 1.0);
}

float FieldLightMu0(float3 l)
{
    return max(l.z, _FsLightPath.w);
}

// The paths from z along l up to z_top and down to z_base (twin FieldLight.PathUpM / PathDownM).
float FieldLightPathUp(float z, float3 l)
{
    return clamp((_FsLvZ.y - z) / FieldLightMu0(l), 0.0, _FsLvFill.w);
}

float FieldLightPathDown(float z, float3 l)
{
    return clamp((z - _FsLvZ.x) / FieldLightMu0(l), 0.0, _FsLvFill.w);
}

// ---------------------------------------------------------------- the volume

// The fill at a point (twin FieldLightVolume.DirectTau): the marches up and down, n = clamp(ceil(path / vox), 1, taps max) equal taps at
// the footprint max(vox, len / 2); one call site of the entry point for both marches.
float2 FieldLvFillTau(float3 p, float vox)
{
    float3 l = FieldLightDir();
    float pu = FieldLightPathUp(p.z, l), pd = FieldLightPathDown(p.z, l);
    int cap = clamp((int)(_FsLvFill.z + 0.5), 1, FS_LV_FILL_TAPS_MAX);
    int nu = pu > 0.0 ? clamp((int)ceil(pu / vox), 1, cap) : 0;
    int nd = pd > 0.0 ? clamp((int)ceil(pd / vox), 1, cap) : 0;
    float lu = nu > 0 ? pu / nu : 0.0, ld = nd > 0 ? pd / nd : 0.0;
    float2 tau = 0.0;
    [loop]
    for (int i = 0; i < 2 * FS_LV_FILL_TAPS_MAX; i++)
    {
        if (i >= nu + nd) break;
        bool upw = i < nu;
        float len = upw ? lu : ld;
        float s = ((float)(upw ? i : i - nu) + 0.5) * len;
        float e = FieldLightExt(p + (upw ? l : -l) * s, max(vox, 0.5 * len)) * len;
        if (upw) tau.x += e;
        else tau.y += e;
    }
    return tau;
}

// The window weight at xy (twin FieldLightVolume.WindowWeight).
float FieldLvWeight(float2 xy)
{
    float2 g = (xy - _FsLvOrigin.xy) / _FsLvGrid.x - 0.5;
    float n1 = _FsLvGrid.z - 1.0;
    float d = min(min(g.x, n1 - g.x), min(g.y, n1 - g.y));
    return saturate(d / max(_FsLvZ.z, 1e-3));
}

// ONE trilinear fetch, decoded (twin FieldLightVolume.ReadStored); the slice coordinate is clamped to the slice centres.
float2 FieldLvSample(float3 q)
{
    float nz = _FsLvGrid.w;
    float2 uv = (q.xy - _FsLvOrigin.xy) / (_FsLvGrid.x * _FsLvGrid.z);
    float dz = (_FsLvZ.y - _FsLvZ.x) / nz;
    float gz = clamp((q.z - _FsLvZ.x) / dz - 0.5, 0.0, nz - 1.0);
    float2 s = _FsLv.SampleLevel(fs_linear_clamp_sampler, float3(uv, (gz + 0.5) / nz), 0);
    return -_FsLvZ.w * log(max(s, FS_LV_MIN_STORED));
}

// The volume's optical depths (up, down) at q and the window weight w (twin FieldLightVolume.Read).
float2 FieldLvRead(float3 q, out float w)
{
    w = FieldLvWeight(q.xy);
    if (!(w > 0.0)) return 0.0;
    float2 t = FieldLvSample(q);
    if (q.z >= _FsLvZ.y) t.x = 0.0;
    return t;
}

// ---------------------------------------------------------------- the optical depths

// tau_s and the chord tau_c at p (twin FieldLight.SunTauVolume). All taps share ONE call site of the entry point (a [loop]: k = 0 the near
// tap, k = 1 .. taps the cheap taps).
float FieldSunTau(float3 p, float wF, float extLocal, float3 l, out float tauC)
{
    float path = FieldLightPathUp(p.z, l);
    float ln = min(_FsLightPath.y, path);
    float wv;
    float2 tv = FieldLvRead(p + l * ln, wv);
    int taps = clamp((int)(_FsLightPath.z + 0.5), 1, FS_LIGHT_CHEAP_TAPS_MAX);
    float first = taps == 1 ? path : min(_FsLightPath.x, path / taps);
    float tauN = 0.0, tauCheap = 0.0, sum = 0.0, li = first;
    [loop]
    for (int k = 0; k <= FS_LIGHT_CHEAP_TAPS_MAX; k++)
    {
        float len, w;
        float3 c;
        if (k == 0)
        {
            if (!(wv > 0.0) || !(ln > 0.0)) continue;
            len = ln;
            c = p + l * (0.5 * ln);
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
            c = p + l * (sum + 0.5 * len);
            w = max(wF, 0.5 * len);
            sum += len;
            if (!(len > 0.0)) continue;
        }
        float e = FieldLightExt(c, w) * len;
        if (k == 0) tauN = e;
        else tauCheap += e;
    }
    tauC = wv * (tv.x + tv.y) + (1.0 - wv) * (tauCheap + max(extLocal, 0.0) * FieldLightPathDown(p.z, l));
    return wv * (tauN + tv.x) + (1.0 - wv) * tauCheap;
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

// J at the chart point p seen along the local view ray v (twin FieldLight.Sources and SunTauVolume); extLocal = c_vol k of the sample.
float3 FieldLightJAt(float3 p, float3 v, float wF, float extLocal, out float tauS, out float tauC)
{
    float3 l = FieldLightDir();
    float mu0 = FieldLightMu0(l);
    tauS = FieldSunTau(p, wF, extLocal, l, tauC);
    float t = tauS * mu0, T = max(tauC * mu0, t);
    float m = -v.z, g = _FsPhase.x;
    float sun = 0.0;
    if (_FsSun.z > 0.0)
        sun = FieldHG(dot(v, _FsSun.xyz), g) * exp(-tauS) + FieldEddington(FieldStreamsSun(t, T, mu0, g), m, g);
    float sky = FS_PI * FieldEddington(FieldStreamsSky(t, T, g), m, g);
    return _FsSunColour.rgb * sun + _FsAmbient.rgb * sky;
}

float3 FieldLightJ(CoverageSample x, float ts, float3 d, float b)
{
    if (_FsSun.w <= 0.0) return _MarchLight.xyz;   // the flat_light cell
    float wF = MarchFootprint(ts);
    if (abs(ts - g_lightT) <= max(_FsLightReuse.x, 2.0 * wF)) return g_lightJ;
    float3 p = FieldChart(ts, d, b);
    float3 v = FieldLocalDir(d);
    // the light's queries must not change the march's per-sample state (the union length, the clear distance)
    float keepLv = g_fsLv, keepClear = g_fsClear;
    float tauS, tauC;
    float3 J = FieldLightJAt(p, v, wF, x.cVol * x.k, tauS, tauC);
    g_fsLv = keepLv;
    g_fsClear = keepClear;
    g_lightT = ts;
    g_lightJ = J;
    return J;
}

#endif // REDEFINITION_CLOUD_FIELD_LIGHT_FS7_INCLUDED
