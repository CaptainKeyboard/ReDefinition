// GPF-2 item 1 (DESIGN-GPU-FIELD rev 3, 6.1 / 16.5; D2, D16): THE BODY-FIXED NOISE LATTICE. Twin of BodyNoiseLattice.cs (same operation
// order, single precision); the derivation and every rule are written there. NOT YET READ BY THE PRODUCT MARCH: the footprint / billow reads
// still run in the chart frame (CloudFieldDome.cginc FieldFootReadAdv); this file is included only by the measurement kernel until the read
// is switched in one step (GPF-2 item 1, part 2).
//
// Needs before the include: FsLowBias32 (CloudDensityField.cginc), and for FieldFootReadBody the footprint bindings of CloudFieldDome.cginc.
#ifndef FIELD_BODY_LATTICE_INCLUDED
#define FIELD_BODY_LATTICE_INCLUDED

#define FB_SEED 0x46424C54u          // twin BodyNoiseLattice.Seed
#define FB_POLE_DOT 0.9              // twin BodyNoiseLattice.PoleDot
#define FB_PHASE_JITTER (1.0 / 12.0) // twin BodyNoiseLattice.PhaseJitter
#define FB_LAMBDA_CUT 0.29289322     // twin BodyNoiseLattice.LambdaCut
#define FB_TAU_S 600.0               // twin BodyNoiseLattice.TauS

Buffer<float> _FbTan;                // the tan table, M + 1 floats (BodyNoiseLattice.TanTable)
float4 _FbInfo;                      // x M (cells per face edge), y the reference radius (m), z phi = (UT mod tau) / tau (double on the CPU), w tau (s)

// face frames (twin BodyNoiseLattice.Axis / E1 / E2)
static const float3 FB_AXIS[6] = { float3(1, 0, 0), float3(-1, 0, 0), float3(0, 1, 0), float3(0, -1, 0), float3(0, 0, 1), float3(0, 0, -1) };
static const float3 FB_E1[6] = { float3(0, 0, -1), float3(0, 0, 1), float3(1, 0, 0), float3(1, 0, 0), float3(1, 0, 0), float3(-1, 0, 0) };
static const float3 FB_E2[6] = { float3(0, 1, 0), float3(0, 1, 0), float3(0, 0, -1), float3(0, 0, 1), float3(0, 1, 0), float3(0, 1, 0) };

int FbFaceOf(float3 d)
{
    float3 a = abs(d);
    if (a.x >= a.y && a.x >= a.z) return d.x >= 0.0 ? 0 : 1;
    if (a.y >= a.z) return d.y >= 0.0 ? 2 : 3;
    return d.z >= 0.0 ? 4 : 5;
}

// One equal-angle axis measured from the nearer face edge (twin BodyNoiseLattice.Axis1)
void FbAxis(float p, float dn, int m, out int k, out float s)
{
    const float TwoOverPi = 0.636619772;
    if (p < 0.0)
    {
        float e = atan((dn + p) / (dn - p)) * TwoOverPi * m;
        float fl = floor(e);
        k = (int)fl;
        s = e - fl;
        if (k > m - 1) { k = m - 1; s = 1.0; }
        if (k < 0) { k = 0; s = e; }
    }
    else
    {
        float e = atan((dn - p) / (dn + p)) * TwoOverPi * m;
        float fl = floor(e);
        k = m - 1 - (int)fl;
        s = 1.0 - (e - fl);
        if (k < 0) { k = 0; s = 0.0; }
        if (k > m - 1) { k = m - 1; s = 1.0 - e; }
    }
}

// The triangle of d on its face (twin BodyNoiseLattice.Locate): vertex face coordinates (vi[k], vj[k]) and barycentric weights lam
int FbLocate(float3 d, int m, out int3 vi, out int3 vj, out float3 lam)
{
    int f = FbFaceOf(d);
    float dn = dot(d, FB_AXIS[f]);
    int i, j;
    float s, t;
    FbAxis(dot(d, FB_E1[f]), dn, m, i, s);
    FbAxis(dot(d, FB_E2[f]), dn, m, j, t);
    if (s + t < 1.0)
    {
        vi = int3(i, i + 1, i);
        vj = int3(j, j, j + 1);
        lam = float3(1.0 - s - t, s, t);
    }
    else
    {
        vi = int3(i + 1, i, i + 1);
        vj = int3(j + 1, j + 1, j);
        lam = float3(s + t - 1.0, 1.0 - s, 1.0 - t);
    }
    return f;
}

int3 FbCubePoint(int f, int i, int j, int m)
{
    return m * (int3)FB_AXIS[f] + (2 * i - m) * (int3)FB_E1[f] + (2 * j - m) * (int3)FB_E2[f];
}

// canonical face (lowest index holding q) and coordinates there (twin BodyNoiseLattice.Canonical)
int FbCanonical(int3 q, int m, out int ci, out int cj)
{
    int cf = q.x == m ? 0 : (q.x == -m ? 1 : (q.y == m ? 2 : (q.y == -m ? 3 : (q.z == m ? 4 : 5))));
    ci = (dot(q, (int3)FB_E1[cf]) + m) / 2;
    cj = (dot(q, (int3)FB_E2[cf]) + m) / 2;
    return cf;
}

// the vertex hash (twin BodyNoiseLattice.Pcg3 / Hash): PCG3D (Jarzynski and Olano 2020, JCGT 9 (3)) of the cube point; x, y the texture
// offset, z the phase jitter, each (h >> 8) / 2^24
float3 FbHash3(int3 q)
{
    uint3 v = (uint3)q;
    v.x ^= FB_SEED;
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    v ^= v >> 16u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    return (float3)(v >> 8) * (1.0 / 16777216.0);
}

int FbColour(int ci, int cj)
{
    return ((ci - cj) % 3 + 3) % 3;
}

// the tangent frame of a vertex straight from its cube point (twin BodyNoiseLattice.Frame): e1, e2 (n is not needed by the read)
void FbFrame(int3 q, int m, out float3 e1, out float3 e2)
{
    int3 t = (q + m) >> 1;
    float3 n = normalize(float3(_FbTan[t.x], _FbTan[t.y], _FbTan[t.z]));
    float3 e = abs(n.y) > FB_POLE_DOT ? float3(1.0, 0.0, 0.0) - n.x * n : float3(n.z, 0.0, -n.x);
    e1 = normalize(e);
    e2 = cross(n, e1);
}

float FbAge(float phi, int colour, float hash)
{
    float a = phi - (colour * (1.0 / 3.0) + (hash - 0.5) * FB_PHASE_JITTER);
    return a - floor(a);
}

// the sharp spatial weights with the soft threshold, sum w^2 = 1 (twin BodyNoiseLattice.SharpWeights; FS_FOOT_SOFT_E from CloudFieldDome)
float3 FbSharpWeights(float3 lam)
{
    float3 a = max(lam - FB_LAMBDA_CUT, 0.0);
    float3 w = a * a;
    w *= rsqrt(max(dot(w, w), 1e-30));
    w = saturate((w - FS_FOOT_SOFT_E) / (1.0 - FS_FOOT_SOFT_E));
    return w * rsqrt(max(dot(w, w), 1e-30));
}

// THE FOOTPRINT READ IN VERTEX FRAMES (the body-frame twin of FieldFootReadAdv's g / G / A channels; the modulation m stays the caller's):
// d the unit body direction, lod the footprint lod, wind the body-frame wind (m/s) at the sample, scale the type's FootScale. Per live vertex:
// canonical point, frame, flow age; the texture at (x_v - u_v a tau) scale / period + hash offset; weights W sin(pi a) renormalised.
float4 FieldFootReadBody(float3 d, float lod, float3 wind, float scale)
{
    int m = (int)_FbInfo.x;
    int3 vi, vj;
    float3 lam;
    int f = FbLocate(d, m, vi, vj, lam);
    float3 w = FbSharpWeights(lam);
    float3 ages, ww;
    int3 qs[3];
    float2 offs[3];
    // the face's frame once (integer), the vertices' cube points by arithmetic
    int3 fa = m * (int3)FB_AXIS[f] - m * (int3)FB_E1[f] - m * (int3)FB_E2[f], f1 = 2 * (int3)FB_E1[f], f2 = 2 * (int3)FB_E2[f];
    [unroll]
    for (int k = 0; k < 3; k++)
    {
        int3 q = fa + vi[k] * f1 + vj[k] * f2;
        // the colour on the canonical face; an interior vertex is canonical on its own face (no lookup), only face-border vertices
        // (a ~2 / M share of the reads) take the canonical face's coordinates
        int ci = vi[k], cj = vj[k];
        [branch]
        if (min(min(ci, cj), m - max(ci, cj)) == 0) FbCanonical(q, m, ci, cj);
        float3 h = FbHash3(q);
        qs[k] = q;
        offs[k] = h.xy;
        ages[k] = FbAge(_FbInfo.z, FbColour(ci, cj), h.z);
    }
    ww = w * sin(3.14159265 * ages);
    ww *= rsqrt(max(dot(ww, ww), 1e-30));
    float g = 0.0, g2 = 0.0, a = 0.0, ws = 0.0;
    [unroll]
    for (int k2 = 0; k2 < 3; k2++)
    {
        float wk = ww[k2];
        [branch]
        if (wk > 0.0)
        {
            int3 q = qs[k2];
            float3 e1, e2;
            FbFrame(q, m, e1, e2);
            float2 x = _FbInfo.y * float2(dot(d, e1), dot(d, e2)) - float2(dot(wind, e1), dot(wind, e2)) * (ages[k2] * _FbInfo.w);
            float2 off = offs[k2];
            float4 r = _FsFoot.SampleLevel(fs_trilinear_repeat_sampler, x * (scale * _FsFootInfo.x) + off, lod);
            float gk = r.y * _FsFootLevelRot.x;
            ws += wk;
            g += wk * (r.x - 0.5) * (2.0 * _FsFootInfo.w);
            g2 += wk * wk * gk * gk;
            a += wk * (r.w - 0.5) * (2.0 * _FsFootInfo.w);
        }
    }
    a /= max(ws, 1e-30);
    a = _FsSizeLaw.z + (a - _FsSizeLaw.z) * rsqrt(FsSizeVarianceSafe(lod));
    return float4(g * rsqrt(FsFootVarianceSafe(lod)), sqrt(g2), 0.0, a);
}

#endif
