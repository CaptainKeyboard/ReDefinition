// S0 P19 THE SKELETON ON THE GPU (HLSL twin of src/Atmospheres/Moisture/PackedSkeleton.cs, which mirrors Skeleton.Sample of P18 for ONE
// moisture level in float). Reads one catalogue snapshot packed by RdfPack into a slot of _RdfSlots (float4 records, layout RdfPackLayout);
// gives the level's wind (body m/s east / north), w (body m/s) and |zeta| (body 1/s). w and wind only: nothing is drawn (D-FIELD-1).
// The RDF_* defines are the C# constants of RdfReference / RdfPackLayout under the same names; the SR_* names read the body's dynamics
// reference table from _RdfDyn (D-MOD-1 G1). P19's test compares every define and every SR_ index with its C# value.
#ifndef RDF_SKELETON_INCLUDED
#define RDF_SKELETON_INCLUDED

// ---- RdfPackLayout
#define RDF_Header 10
#define RDF_BalanceFloat 24
#define RDF_BalanceLevelFloats 4
#define RDF_TemplateStride 11
#define RDF_HighStride 2
#define RDF_TcStride 4
#define RDF_McsStride 3
#define RDF_TemplateBase 10
#define RDF_HighBase 538
#define RDF_TcBase 602
#define RDF_McsBase 634
#define RDF_SlotFloat4 1018
// a template's own compensation (CycloneTemplates.SetCompensation, GENERATOR-DESIGN 5.1 (C)): CompMid / CompHigh in its floats 40-41
#define RDF_CompFloat 40
#define RDF_SlotCount 544
// the subtropical renormalisation R_j per cell (Skeleton.Renormalise, GEN-1 item 1): header floats 36-39 = float4 9
#define RDF_SubRFloat 36

// ---- the body's dynamics reference table (D-MOD-1 G1): DynamicsReferenceTable.GpuPack() in _RdfDyn, set per host from the body's
// table (no compile-time reference value). SR_<name> = RDF_D(index of <name> in DynamicsReferenceTable.GpuNames); P19's test compares
// every index and the array size (GpuFloat4). A trailing digit is a level function's level (SR_CycloneLevelAmp1 = CycloneLevelAmp(1)).
float4 _RdfDyn[14];
#define RDF_D(i) (_RdfDyn[(i) >> 2][(i) & 3])
#define SR_ItczSeasonFactor RDF_D(0)
#define SR_SubtropicalLatDeg RDF_D(1)
#define SR_JetLatDeg RDF_D(2)
#define SR_BeltSeasonFactor RDF_D(3)
#define SR_BeltWidth2 RDF_D(4)
#define SR_SubWidth2 RDF_D(5)
#define SR_RigidBandLoDeg RDF_D(6)
#define SR_RigidBandHiDeg RDF_D(7)
#define SR_PolarFadeLoDeg RDF_D(8)
#define SR_PolarFadeHiDeg RDF_D(9)
#define SR_JetSpeedE RDF_D(10)
#define SR_AirDensityE RDF_D(11)
#define SR_TcEyewallWidth RDF_D(12)
#define SR_TcEyeIn RDF_D(13)
#define SR_TcEyeOut RDF_D(14)
#define SR_TcBandStartLo RDF_D(15)
#define SR_TcBandStartHi RDF_D(16)
#define SR_TcSecondaryBandAmp RDF_D(17)
#define SR_TcBandTurns RDF_D(18)
#define SR_TcBandJetShare RDF_D(19)
#define SR_TcInflowDeg RDF_D(20)
#define SR_TcPressureTaper RDF_D(21)
#define SR_EnvelopeCoreL RDF_D(22)
#define SR_EnvelopeRingL RDF_D(23)
#define SR_BalanceAscentE RDF_D(24)
#define SR_BalanceCellBlendDeg RDF_D(25)
#define SR_McsReach RDF_D(26)
#define SR_SquallLeadShare RDF_D(27)
#define SR_WFrontE RDF_D(28)
#define SR_WDryE RDF_D(29)
#define SR_WSubE RDF_D(30)
#define SR_WHighE RDF_D(31)
#define SR_WBeltE RDF_D(32)
#define SR_WTcEyewallE RDF_D(33)
#define SR_WTcBandE RDF_D(34)
#define SR_WTcEyeE RDF_D(35)
#define SR_EkmanViscosityE RDF_D(36)
#define SR_BruntE RDF_D(37)
#define SR_CoriolisCapDeg RDF_D(38)
#define SR_SaturationJetFactor RDF_D(39)
#define SR_FrictionTurnDeg RDF_D(40)
#define SR_FrictionSpeed RDF_D(41)
#define SR_CycloneLevelAmp1 RDF_D(42)
#define SR_CycloneLevelAmp2 RDF_D(43)
#define SR_CycloneLevelAmp3 RDF_D(44)
#define SR_CycloneLevelTilt1 RDF_D(45)
#define SR_CycloneLevelTilt2 RDF_D(46)
#define SR_CycloneLevelTilt3 RDF_D(47)
#define SR_HighLevelAmp1 RDF_D(48)
#define SR_HighLevelAmp2 RDF_D(49)
#define SR_HighLevelAmp3 RDF_D(50)
#define SR_TcLevelFactor0 RDF_D(51)
#define SR_TcLevelFactor1 RDF_D(52)
#define SR_TcLevelFactor2 RDF_D(53)
#define SR_TcLevelFactor3 RDF_D(54)
#define SR_WBandE RDF_D(55)
// ---- the body's climatological wind rows (D-GF-123 / D-GF-134; ClimateWindRows.GpuPack() in _RdfWind, set beside _RdfDyn): per body
// latitude row i (0, 2.5, ..., 90 deg at the annual jet) float4 3i = the BASIC east wind at wind levels 0-3 (sourced minus the systems'
// climatological mean), 3i + 1 = basic POLEWARD (reference m/s), 3i + 2 = (R, 0, 0, 0), the unresolved 10 m mean square (reference
// m^2/s^2); RdfClimateWind reads them like ClimateWindRows.At / Unresolved. P19's test compares the array size (ClimateWindRows.GpuFloat4).
float4 _RdfWind[111];
#define SK_WindRows 37
#define SK_WindInvStep 0.4

// the climatological (basic) wind at |latitude| dd (deg) under the season's jet jetDeg: e = east, p = poleward at wind levels 0-3 (reference
// m/s), r0 the unresolved 10 m mean square (reference m^2/s^2). ClimateWindRows.At / Unresolved in float (PackedSkeleton.ClimateWind): dd on
// the annual jet's axis (0 -> 0, jetDeg -> SR_JetLatDeg, 90 -> 90), the row below it and the weight, linear between the two rows
void RdfClimateWind(float dd, float jetDeg, out float4 e, out float4 p, out float r0)
{
    float jetA = SR_JetLatDeg;
    float a = dd <= jetDeg ? dd * (jetA / jetDeg) : jetA + (dd - jetDeg) * ((90.0 - jetA) / (90.0 - jetDeg));
    float x = a * SK_WindInvStep;
    int i = min((int)x, SK_WindRows - 2);
    float f = x - (float)i;
    float4 e0 = _RdfWind[3 * i], e1 = _RdfWind[3 * i + 3];
    float4 p0 = _RdfWind[3 * i + 1], p1 = _RdfWind[3 * i + 4];
    float s0 = _RdfWind[3 * i + 2].x, s1 = _RdfWind[3 * i + 5].x;
    e = e0 + (e1 - e0) * f;
    p = p0 + (p1 - p0) * f;
    r0 = s0 + (s1 - s0) * f;
}
// the layout's mass-balance cells per level (SkeletonLayout.BalanceCells = RdfPackLayout.BalanceLevelFloats; structural, every body)
#define SR_BalanceCells 4
// CycloneTemplates.BumpCut and Skeleton.HighCut (compact C1 Gaussians, P19 round 2)
#define SK_BumpCut 6.25
#define SK_HighCut 16.0
// GEN-1 item 1 (GENERATOR-DESIGN 5.1 REV 5, D-GF-64): CycloneTemplates.WcbPlateauInL / WcbPlateauOutL / WcbCullTaper (the warm-conveyor
// masks) and LineTroughPAmp (the line trough on the band); P19's define test pins them to the C# constants
#define SK_WcbPlateauInL 2.5
#define SK_WcbPlateauOutL 3.5
#define SK_WcbCullTaper 0.85
#define SK_LineTroughPAmp -0.3
// GENERATOR-DESIGN 5.1 (F): the cold-front band's high-level top floor (CycloneTemplates.HighBandTopFloor; P19RdfTests pin)
#define SK_HighBandTopFloor 0.85

#define RDF_PI 3.14159265
#define RDF_TWO_PI 6.28318531
#define RDF_HALF_PI 1.57079633
#define RDF_DEG (RDF_PI / 180.0)

// the packed snapshots (RdfPackLayout.SlotCount slots of RDF_SlotFloat4 float4 each)
StructuredBuffer<float4> _RdfSlots;
// the body constants (RdfPack.Body): [0] R Sh Sv St, [1] SF WF MinW MinWL2, [2] texelM highAx OmegaE flags, [3] highLon 0-3,
// [4] highLon 4-5 omegaP trade, [5] poleDrift tropicDrift zL zM, [6] zH lattice midShare tauBody
float4 _RdfBody[8];
// P11's L0 raster (6 x RDF_CUBE_N^2, L0Cube index order): water share 0/1 and h_eff (body m); flags in _RdfBody[2].w (1 water, 2 h_eff, 4 ocean)
StructuredBuffer<float> _RdfWater;
StructuredBuffer<float> _RdfHEff;
// GEN-1 item 3: the east-basin sea-surface temperature anomaly (K, SkeletonBody.DsstPacked: two halves per uint, texel 2k low, 2k + 1
// high; same order; flag 8 in _RdfBody[2].w); only the regime passes read it
StructuredBuffer<uint> _RdfDsst;

#define RDF_B(i) (_RdfBody[(i) >> 2][(i) & 3])

float RdfWrapPi(float x) { return x - RDF_TWO_PI * floor((x + RDF_PI) / RDF_TWO_PI); }
float RdfSmooth(float a, float b, float x) { float t = saturate((x - a) / (b - a)); return t * t * (3.0 - 2.0 * t); }
float RdfTanh(float x) { if (x > 20.0) return 1.0; if (x < -20.0) return -1.0; return 1.0 - 2.0 / (exp(2.0 * x) + 1.0); }

// THE ACCURATE ARC (RDF-COST-PARITY-ANALYSIS C.3 / C.6, RDF-ANALYSIS-CHECK C4): fxc lowers atan / atan2 / asin inline into the
// Abramowitz & Stegun 4.4.47 / 4.4.45 polynomials (max error 1.2e-5 / 6.8e-5 rad = 7 / 41 m on Kerbin), which broke the GPU parity. Every
// arc of the RDF shaders goes through RdfAtan2 (a shader-lint test fails on any bare asin / acos / atan / atan2 here). The float twin
// (Fm.Atan2, SkeletonPack.cs) runs the same operations in the same order. Form: t = min / max in [0, 1]; above tan(pi/8) the reduction
// atan(t) = pi/4 + atan((t - 1) / (t + 1)), so |x| <= tan(pi/8); there the Cephes atanf minimax polynomial (S. L. Moshier, Cephes Math
// Library, atanf.c: relative error 1.9e-7 over its domain); then the octant and quadrant fixes. Max error measured against the double arc:
// see P19RdfTests.TheAccurateAtan2MeetsTheDoubleArc.
float RdfAtan01(float t)
{
    bool big = t > 0.414213562;
    float x = big ? (t - 1.0) / (t + 1.0) : t;
    float z = x * x;
    float y = (((0.0805374449538 * z - 0.138776856032) * z + 0.199777106478) * z - 0.333329491539) * z * x + x;
    return big ? y + 0.785398163 : y;
}

float RdfAtan2(float y, float x)
{
    float ax = abs(x), ay = abs(y);
    float mx = max(ax, ay), mn = min(ax, ay);
    float r = RdfAtan01(mx > 0.0 ? mn / mx : 0.0);
    if (ay > ax) r = RDF_HALF_PI - r;
    if (x < 0.0) r = RDF_PI - r;
    return y < 0.0 ? -r : r;
}

// ---- the bilinear L0-cube read with ghost texels across face edges (L0CubeSampler, float; L0 frame: x lat0/lon0, y north, z lon +90)
static const float3 RDF_AXIS[6] = { float3(1, 0, 0), float3(-1, 0, 0), float3(0, 1, 0), float3(0, -1, 0), float3(0, 0, 1), float3(0, 0, -1) };
static const float3 RDF_E1[6] = { float3(0, 0, -1), float3(0, 0, 1), float3(1, 0, 0), float3(1, 0, 0), float3(1, 0, 0), float3(-1, 0, 0) };
static const float3 RDF_E2[6] = { float3(0, 1, 0), float3(0, 1, 0), float3(0, 0, -1), float3(0, 0, 1), float3(0, 1, 0), float3(0, 1, 0) };
#define RDF_CUBE_N 512

void RdfLocate(float3 d, out int face, out float gx, out float gy)
{
    float3 a = abs(d);
    if (a.x >= a.y && a.x >= a.z) face = d.x >= 0 ? 0 : 1;
    else if (a.y >= a.z) face = d.y >= 0 ? 2 : 3;
    else face = d.z >= 0 ? 4 : 5;
    float dn = dot(d, RDF_AXIS[face]);
    float u = dot(d, RDF_E1[face]) / dn, v = dot(d, RDF_E2[face]) / dn;
    gx = (RdfAtan2(u, 1.0) * 4.0 / RDF_PI + 1.0) * 0.5 * RDF_CUBE_N - 0.5;
    gy = (RdfAtan2(v, 1.0) * 4.0 / RDF_PI + 1.0) * 0.5 * RDF_CUBE_N - 0.5;
}

float RdfCubeRead(int which, int idx) { return which == 0 ? _RdfWater[idx] : which == 1 ? _RdfHEff[idx] : f16tof32(_RdfDsst[idx >> 1] >> (16u * (uint)(idx & 1))); }

float RdfCubeTexel(int which, int face, int row, int col)
{
    if (row >= 0 && row < RDF_CUBE_N && col >= 0 && col < RDF_CUBE_N)
        return RdfCubeRead(which, (face * RDF_CUBE_N + row) * RDF_CUBE_N + col);
    float a = tan(RDF_PI / 4.0 * ((col + 0.5) / RDF_CUBE_N * 2.0 - 1.0)), b = tan(RDF_PI / 4.0 * ((row + 0.5) / RDF_CUBE_N * 2.0 - 1.0));
    float3 d = RDF_AXIS[face] + a * RDF_E1[face] + b * RDF_E2[face];
    int f2;
    float gx, gy;
    RdfLocate(d, f2, gx, gy);
    gx = clamp(gx, 0.0, RDF_CUBE_N - 1.0);
    gy = clamp(gy, 0.0, RDF_CUBE_N - 1.0);
    int i0 = min((int)floor(gx), RDF_CUBE_N - 2), j0 = min((int)floor(gy), RDF_CUBE_N - 2);
    float fx = gx - i0, fy = gy - j0;
    int base = f2 * RDF_CUBE_N * RDF_CUBE_N;
    float v00 = RdfCubeRead(which, base + j0 * RDF_CUBE_N + i0), v10 = RdfCubeRead(which, base + j0 * RDF_CUBE_N + i0 + 1);
    float v01 = RdfCubeRead(which, base + (j0 + 1) * RDF_CUBE_N + i0), v11 = RdfCubeRead(which, base + (j0 + 1) * RDF_CUBE_N + i0 + 1);
    return (1 - fy) * ((1 - fx) * v00 + fx * v10) + fy * ((1 - fx) * v01 + fx * v11);
}

float RdfCube(int which, float lat, float lon)
{
    float3 d = float3(cos(lat) * cos(lon), sin(lat), cos(lat) * sin(lon));
    int face;
    float gx, gy;
    RdfLocate(d, face, gx, gy);
    int i0 = (int)floor(gx), j0 = (int)floor(gy);
    float fx = gx - i0, fy = gy - j0;
    float v00 = RdfCubeTexel(which, face, j0, i0), v10 = RdfCubeTexel(which, face, j0, i0 + 1);
    float v01 = RdfCubeTexel(which, face, j0 + 1, i0), v11 = RdfCubeTexel(which, face, j0 + 1, i0 + 1);
    return (1 - fy) * ((1 - fx) * v00 + fx * v10) + fy * ((1 - fx) * v01 + fx * v11);
}

float RdfWaterAt(float lat, float lon)
{
    int flags = (int)_RdfBody[2].w;
    if ((flags & 1) == 0) return (flags & 4) != 0 ? 1.0 : 0.0;
    return RdfCube(0, lat, lon);
}

float RdfHEffAt(float lat, float lon)
{
    int flags = (int)_RdfBody[2].w;
    if ((flags & 2) == 0) return 0.0;
    return RdfCube(1, lat, lon);
}

// the east-basin sea-surface anomaly (K; SkeletonBody.DsstAt), 0 without the raster
float RdfDsstAt(float lat, float lon)
{
    int flags = (int)_RdfBody[2].w;
    if ((flags & 8) == 0) return 0.0;
    return RdfCube(2, lat, lon);
}

// ---- the climatological steering (ClimatologicalSteering.AtLatitude)
float2 RdfSteering(float lat)
{
    float d = abs(lat) / RDF_DEG;
    float wm = RdfSmooth(SR_RigidBandLoDeg, SR_RigidBandHiDeg, d);
    float wt = 1.0 - wm;
    float east = RDF_B(18) * RDF_B(0) * cos(lat) * wm - RDF_B(19) * wt;
    float pole = 1.0 - RdfSmooth(SR_PolarFadeLoDeg, SR_PolarFadeHiDeg, d);
    float v = RDF_B(20) * wm * pole + RDF_B(21) * wt * RdfSmooth(0.0, 5.0, d);
    return float2(east, lat < 0.0 ? -v : v);
}

// a centre moved on the sphere by en (east, north m/s) over dt s
void RdfMoveCentre(float R, inout float lat, inout float lon, float2 en, float dt)
{
    float cl = cos(lat), sl = sin(lat), co = cos(lon), so = sin(lon);
    float3 p = float3(cl * co, cl * so, sl);
    float3 t = float3(-so * en.x - sl * co * en.y, co * en.x - sl * so * en.y, cl * en.y);
    float sp = length(t);
    if (sp == 0.0 || dt == 0.0) return;
    float a = sp * dt / R;
    float3 q = normalize(p * cos(a) + t / sp * sin(a));
    lat = RdfAtan2(q.z, sqrt(q.x * q.x + q.y * q.y));
    lon = RdfAtan2(q.y, q.x);
}

float RdfWindowZ(float b, float t, float z) { return RdfSmooth(b - 0.15, b, z) * (1.0 - RdfSmooth(t, t + 0.15, z)); }

void RdfSlab(inout float asc, float a, float b, float t, float zm)
{
    if (!(a > 0.0)) return;
    float v = a * RdfWindowZ(b, t, zm);
    if (v > asc) asc = v;
}

float RdfLogSpiral(float r, float psi, float rh, float k, float phi0, float phiMax, float minW)
{
    if (phiMax <= 0.0 || r <= 0.0) return 0.0;
    float best = 0.0;
    float phiBase = psi - phi0;
    phiBase -= RDF_TWO_PI * floor(phiBase / RDF_TWO_PI);
    [loop] for (int n = 0; n < 3; n++)
    {
        float phi = phiBase + n * RDF_TWO_PI;
        if (phi > phiMax) break;
        float rr = rh * exp(-k * phi);
        float w = 0.25 * rr + 0.5 * minW;
        float dr = (r - rr) / w;
        float v = exp(-dr * dr) * (1.0 - RdfSmooth(phiMax - RDF_PI, phiMax, phi)) * RdfSmooth(0.0, 0.5, phi);
        if (v > best) best = v;
    }
    return best;
}

float RdfHolland(float rE, float rmwE, float b, float dp, float fAbs)
{
    if (!(rE > 1.0)) return 0.0;
    float q = pow(rmwE / rE, b);
    float a = b * dp / SR_AirDensityE * q * exp(-q);
    float h = 0.5 * rE * fAbs;
    float v = sqrt(a + h * h) - h;
    return v > 0.0 ? v : 0.0;
}

// the compact C1 Gaussian (CycloneTemplates.CompactGauss): g, dg/de, d2g/de2
float3 RdfCompactGauss(float e, float ec)
{
    if (e >= ec) return 0;
    float ex = exp(-e), ee = exp(-ec);
    return float3(ex - ee * (1.0 + ec - e), ee - ex, ex);
}

void RdfBump(float x, float y, float qx, float qy, float wd, float amp, inout float gx, inout float gy, inout float lap)
{
    float dx = x - qx, dy = y - qy;
    float w2 = wd * wd;
    float e = (dx * dx + dy * dy) / w2;
    float3 g = RdfCompactGauss(e, SK_BumpCut);
    gx += amp * g.y * 2.0 * dx / w2;
    gy += amp * g.y * 2.0 * dy / w2;
    lap += amp * (g.z * 4.0 * e / w2 + g.y * 4.0 / w2);
}

// smoothstep and its first two derivatives (CycloneTemplates.SmoothD): x = value, y = d/dx, z = d2/dx2
float3 RdfSmoothD(float a, float b, float x)
{
    float h = b - a, t = (x - a) / h;
    if (t <= 0.0 || t >= 1.0) return float3(t <= 0.0 ? 0.0 : 1.0, 0.0, 0.0);
    return float3(t * t * (3.0 - 2.0 * t), 6.0 * t * (1.0 - t) / h, (6.0 - 12.0 * t) / (h * h));
}

// THE LINE TROUGH ON THE COLD-FRONT BAND (CycloneTemplates.LineTrough, GEN-1 item 1): a compact Gaussian in the band normal n of width wc,
// tapered along the band like the slab; pressure, gradient and Laplacian in the frame
void RdfLineTrough(float xs, float y, float sTc, float cTc, float kappa, float lc, float wc, float amp, inout float pt, inout float gx, inout float gy,
    inout float lap)
{
    float dcx = -sTc, dcy = -cTc, ecx = cTc, ecy = -sTc;
    float a = xs * dcx + y * dcy;
    if (!(a > -0.05 * lc && a < lc)) return;
    float n = xs * ecx + y * ecy - kappa * a * a;
    float w2 = wc * wc;
    float e = n * n / w2;
    if (e >= SK_BumpCut) return;
    float3 g = RdfCompactGauss(e, SK_BumpCut);
    float3 S1 = RdfSmoothD(-0.05 * lc, 0.15 * lc, a);
    float3 S2 = RdfSmoothD(0.85 * lc, lc, a);
    float tau = S1.x * (1.0 - S2.x), tau1 = S1.y * (1.0 - S2.x) - S1.x * S2.y, tau2 = S1.z * (1.0 - S2.x) - 2.0 * S1.y * S2.y - S1.x * S2.z;
    float nx = ecx - 2.0 * kappa * a * dcx, ny = ecy - 2.0 * kappa * a * dcy;
    float ex = 2.0 * n * nx / w2, ey = 2.0 * n * ny / w2;
    float gn2 = 1.0 + 4.0 * kappa * kappa * a * a;
    float lapE = 2.0 * (gn2 - 2.0 * kappa * n) / w2;
    float eDotA = -4.0 * n * kappa * a / w2;
    pt += amp * g.x * tau;
    gx += amp * (g.y * tau * ex + g.x * tau1 * dcx);
    gy += amp * (g.y * tau * ey + g.x * tau1 * dcy);
    lap += amp * (tau * (g.z * (ex * ex + ey * ey) + g.y * lapE) + 2.0 * g.y * tau1 * eDotA + g.x * tau2);
}

// a frame gradient -> east / north (CycloneTemplates.FrameToEastNorth); 0 within 1 m of T
float2 RdfFrameToEN(float rho, float sbf, float cbf, float hs, float R, float gamma, float gx, float gy)
{
    if (!(rho > 1.0)) return float2(0.0, 0.0);
    float dRho = gx * sbf + gy * cbf;
    float dBeta = hs * rho * (gx * cbf - gy * sbf);
    float c = rho / R;
    float tang = dBeta / (R * max(sin(c), 1e-9));
    float sg = sin(gamma), cg = cos(gamma);
    return float2(dRho * sg + tang * cg, dRho * cg - tang * sg);
}

// THE LINE TROUGH UNDER THE FRONTS' CLIP (CycloneTemplates.AddClipped, D-GF-134): c = smoothstep(clipLat - ClipFade, clipLat, hs lat) times
// the trough, with the product rule in the gradient (dp, east / north) and the Laplacian
void RdfAddClipped(float clipLat, float hs, float lat, float sinLat, float cosLat, float R, float pt, float2 dt, float lapt, inout float2 dp,
    inout float lap)
{
    float3 cl = RdfSmoothD(clipLat - 0.1745, clipLat, hs * lat);
    float cyN = hs * cl.y / R, clap = (cl.z - sinLat / cosLat * hs * cl.y) / (R * R);
    dp += cl.x * dt + float2(0.0, pt * cyN);
    lap += cl.x * lapt + 2.0 * cyN * dt.y + pt * clap;
}

// THE WARM-CONVEYOR MASK of one template (CycloneTemplates.WcbMask, GEN-1 item 1), max-combined into ms; rho, n, dc in the frame
void RdfWcbMask(float rho, float n, float dc, float L, float cullRho, float fade, float wc, float ds, float minW, inout float ms)
{
    float pm = (1.0 - RdfSmooth(SK_WcbPlateauInL * L, SK_WcbPlateauOutL * L, rho)) * (1.0 - RdfSmooth(SK_WcbCullTaper * cullRho, cullRho, rho)) * fade;
    if (!(pm > 0.0)) return;
    float swm = RdfSmooth(0.0, max(0.35 * ds, 3.0 * minW), -dc);
    if (!(swm > 0.0)) return;
    float eTm = max(0.5 * wc, minW);
    ms = max(ms, RdfSmooth(-0.5 * wc - eTm, 0.0, n) * swm * pm);
}

// THE COMPENSATION'S SHAPE of one template (CycloneTemplates.CompShape, GENERATOR-DESIGN 5.1 (C)): the max of the cold-sector and the dry
// slot's geometry, faded over 3-4 L; x, y, rho, n in the frame
float RdfCompShape(float x, float y, float rho, float n, float L, float wc, float dsAx, float dsAy, float hs, float minW)
{
    if (!(rho < 4.0 * L)) return 0.0;
    float v = RdfSmooth(-2.0 * wc, -6.0 * wc, n) * exp(-(rho * rho) / (4.0 * L * L));
    float al = (x * dsAx + y * dsAy) / L;
    if (al > 0.0 && al < 1.1)
    {
        float perpM = abs(-x * dsAy + y * dsAx - 0.3 * hs * al * al * L);
        float hwM = (0.08 + 0.3 * sqrt(al)) * L, eD = max(0.5 * hwM, 2.0 * minW);
        float eA = max(0.2, 2.0 * minW / L);
        v = max(v, (1.0 - RdfSmooth(hwM - eD, hwM, perpM)) * RdfSmooth(0.0, eA, al) * (1.0 - RdfSmooth(1.1 - eA, 1.1, al)));
    }
    return v * (1.0 - RdfSmooth(3.0 * L, 4.0 * L, rho));
}

// the meridional cells' weights (Skeleton.CellWeights): (1 - s0, s0 - s1, s1 - s2, s2)
float4 RdfCellWeights(float lat, float declLag)
{
    float hc = SR_BalanceCellBlendDeg * RDF_DEG, shc = SR_BeltSeasonFactor * declLag;
    float scl = SR_SubtropicalLatDeg * RDF_DEG, itc = SR_ItczSeasonFactor * declLag;
    float s0 = RdfSmooth(-scl + shc - hc, -scl + shc + hc, lat), s1 = RdfSmooth(itc - hc, itc + hc, lat);
    float s2 = RdfSmooth(scl + shc - hc, scl + shc + hc, lat);
    return float4(1.0 - s0, s0 - s1, s1 - s2, s2);
}

// SYSTEM-RELATIVE GEOMETRY from unit vectors (PackedSkeleton.FrameVec): x = cos c, y = rho, z = bearing of p at c, w = gamma at p
float4 RdfFrameVec(float3 p, float3 c, float R)
{
    float cosC = dot(p, c);
    float rc = sqrt(c.x * c.x + c.y * c.y);
    float3 ec = rc > 1e-7 ? float3(-c.y / rc, c.x / rc, 0.0) : float3(0.0, 1.0, 0.0);
    float3 nc = cross(c, ec);
    float3 t = p - c * cosC;
    float rho = RdfAtan2(length(t), cosC) * R;
    float b = RdfAtan2(dot(t, ec), dot(t, nc));
    float3 u = p * cosC - c;
    float rp = sqrt(p.x * p.x + p.y * p.y);
    float3 ep = rp > 1e-7 ? float3(-p.y / rp, p.x / rp, 0.0) : float3(0.0, 1.0, 0.0);
    float3 np = cross(p, ep);
    return float4(cosC, rho, b, RdfAtan2(dot(u, ep), dot(u, np)));
}

// a centre unit vector moved by the steering at its latitude over dt s (PackedSkeleton.MoveVec)
float3 RdfMoveVec(float3 c, float dt)
{
    float rc = sqrt(c.x * c.x + c.y * c.y);
    float2 en = RdfSteering(RdfAtan2(c.z, rc));
    float3 e = rc > 1e-7 ? float3(-c.y / rc, c.x / rc, 0.0) : float3(0.0, 1.0, 0.0);
    float3 n = cross(c, e);
    float3 t = e * en.x + n * en.y;
    float sp = length(t);
    if (sp == 0.0 || dt == 0.0) return c;
    float a = sp * dt / RDF_B(0);
    return normalize(c * cos(a) + t / sp * sin(a));
}

float2 RdfBalanced(float ge, float gn, float sh, float rho, float fe, float vsat)
{
    float gE = ge / sh, gN = gn / sh;
    float ug = -gN / rho * fe, vg = gE / rho * fe;
    float vgm = sqrt(ug * ug + vg * vg);
    if (vgm > 1e-9)
    {
        float sc = vsat * RdfTanh(vgm / vsat) / vgm;
        ug *= sc;
        vg *= sc;
    }
    return float2(ug, vg);
}

// ONE LEVEL m (0 low, 1 mid, 2 high) at the place pv (unit vector, P16 frame) = (lat, lon) from slot `slot`; shift: the stage's UT minus
// the slot's UT (s): every tracked system (templates, migratory highs, TCs, MCS) is moved by the steering over it.
// Out: wind (east, north, body m/s), w (body m/s), |zeta| (body 1/s).
void SkelEval(int slot, float3 pv, float lat, float lon, int m, float shift, out float2 wind, out float w, out float zetaAbs)
{
    float R = RDF_B(0), Sh = RDF_B(1), Sv = RDF_B(2), St = RDF_B(3), SF = RDF_B(4), WF = RDF_B(5), minW = RDF_B(6), minWL2 = RDF_B(7);
    float texelM = RDF_B(8), highAx = RDF_B(9), omegaE = RDF_B(10);
    int flags = (int)RDF_B(11);
    float zm = m == 0 ? RDF_B(22) : (m == 1 ? RDF_B(23) : RDF_B(24));
    float sinLat = sin(lat), cosLat = cos(lat);
    int o = slot * RDF_SlotFloat4;
    float4 h0 = _RdfSlots[o], h1 = _RdfSlots[o + 1];
    float declLag = h0.x;
    int nT = (int)h0.y, nH = (int)h0.z, nC = (int)h0.w, nM = (int)h1.x;
    float4 phA = _RdfSlots[o + 2], phB = _RdfSlots[o + 3], phC = _RdfSlots[o + 4], phD = _RdfSlots[o + 5];
    // phases 0..12: phA = 0-3, phB = 4-7, phC = 8-11, phD.x = 12

    // ---- belts
    float itczLat = SR_ItczSeasonFactor * declLag;
    float la = abs(lat);
    float moist = RdfWaterAt(lat, lon);
    float beltLat = lat - itczLat;
    float beltW2 = SR_BeltWidth2, subOff = 0.0, subW2 = SR_SubWidth2;
    if (abs(beltLat) < 0.9)
    {
        // GEN-1 item 4: the 3-degree meander and the 0.8-1.25 width modulation (Belts.At)
        float mer = 0.0198 * sin(lon + phA.x) + 0.0148 * sin(2.0 * lon + phA.y) + 0.0105 * sin(3.0 * lon + phA.z) + 0.0073 * sin(4.0 * lon + phA.w);
        beltLat -= mer + 0.9 * itczLat * (1.0 - moist);
        float wmv = clamp(1.0 + 0.154 * sin(3.0 * lon + phC.w) + 0.096 * sin(5.0 * lon + phB.x), 0.8, 1.25);
        beltW2 = SR_BeltWidth2 * wmv * wmv;
    }
    else beltLat = 9.0;
    if (la < 1.3)
    {
        subOff = 0.08 * sin(2.0 * lon + phC.x) + 0.06 * sin(3.0 * lon + phC.y) + 0.04 * sin(5.0 * lon + phC.z);
        subW2 = SR_SubWidth2 * (1.0 + 0.357142857 * sin(4.0 * lon + phD.x));
    }
    float belt = exp(-(beltLat * beltLat) / beltW2);
    float e1 = SR_SubtropicalLatDeg * RDF_DEG + subOff;
    float sub = exp(-((la - e1) * (la - e1)) / subW2);
    {
        float ax = highAx, ay = 0.45 * ax, sum = 0.0;
        [loop] for (int hemi = 0; hemi < 2; hemi++)
        {
            float hsH = hemi == 0 ? 1.0 : -1.0;
            float latH = hsH * (SR_SubtropicalLatDeg * RDF_DEG + SR_BeltSeasonFactor * hsH * declLag);
            [loop] for (int k = 0; k < 3; k++)
            {
                float dx = RdfWrapPi(lon - RDF_B(12 + hemi * 3 + k)) * R * cosLat - 0.3 * ax;
                float dy = (lat - latH) * R;
                float e = dx * dx / (ax * ax) + dy * dy / (ay * ay);
                if (e < 9.0) sum += exp(-e);
            }
        }
        sub = max(0.4 * sub, min(1.0, sum));
    }

    // ---- cyclone templates (with the band's own slab and the warm-conveyor masks, GEN-1 item 1)
    float asc = 0.0, desc = 0.0, envSum = 0.0, bandA = 0.0, ms = 0.0, tComp = 0.0;
    float2 g1 = 0, g2 = 0, g3 = 0;
    float lap1 = 0.0;
    [loop] for (int i = 0; i < nT; i++)
    {
        int p = o + RDF_TemplateBase + i * RDF_TemplateStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1];
        float3 tc = A.xyz;
        float rot = A.w, L = Bq.x, hs = Bq.y;
        if (shift != 0.0) tc = RdfMoveVec(tc, shift);
        int fl = (int)Bq.z;
        bool sk = (fl & 1) != 0, headOnly = (fl & 2) != 0;
        float4 fr = RdfFrameVec(pv, tc, R);
        float4 Cq = _RdfSlots[p + 2], Dq = _RdfSlots[p + 3], Eq = _RdfSlots[p + 4], Fq = _RdfSlots[p + 5];
        float4 Gq = _RdfSlots[p + 6], Hq = _RdfSlots[p + 7], Iq = _RdfSlots[p + 8], Jq = _RdfSlots[p + 9];
        if (fr.x < Bq.w || fr.y > Cq.x) continue;
        float rho = fr.y, bb = fr.z, gamma = fr.w;
        float bm = hs > 0.0 ? bb : RDF_PI - bb;
        float bf = bm + rot;
        float sbf = sin(bf), cbf = cos(bf);
        float x = rho * sbf, y = rho * cbf;
        float GM = Cq.y, GO = Cq.z, GD = Cq.w, GF = Dq.x, GB = Dq.y, GS = Dq.z;
        float amp = Dq.w, pAmp = Eq.x, clipLat = Eq.w;
        float sTc = Fq.x, cTc = Fq.y, kappa = Fq.z, lc = Fq.w, wc = Gq.x;
        float sTw = Gq.y, cTw = Gq.z, ds = Gq.w, cc = Hq.x, x0 = Hq.y, lw = Hq.z;
        float cx = Hq.w, cy = Iq.x, rh = Iq.y, dsAx = Iq.z, dsAy = Iq.w, omg = Jq.x;
        float envAmp = Jq.z, envRing = Jq.w;

        float fade = 1.0 - GD;
        float clip = RdfSmooth(clipLat - 0.1745, clipLat, hs * lat);
        float frontsOn = headOnly ? 0.0 : fade * clip;
        // cold-front band
        float along = x * -sTc + y * -cTc;
        float n = x * cTc + y * -sTc - kappa * along * along;
        if (frontsOn > 0.0 && along > -wc && along < lc + wc)
        {
            float eL = max(0.25 * wc, minW), eT = max(0.5 * wc, minW);
            float prof = n >= 0.0 ? 1.0 - RdfSmooth(0.25 * wc, 0.25 * wc + eL, n) : 1.0 - RdfSmooth(0.5 * wc, 0.5 * wc + eT, -n);
            float taper = RdfSmooth(-0.05 * lc, 0.15 * lc, along) * (1.0 - RdfSmooth(0.85 * lc, lc, along));
            float fracture = 1.0;
            if (sk && GF > 0.0)
            {
                float fa = along / (0.6 * L);
                fracture = 1.0 - 0.9 * GF * exp(-fa * fa);
            }
            float band = prof * taper * frontsOn * fracture;
            if (band > 0.0)
            {
                float tBand = 1.0 - 0.6 * saturate(along / lc);
                // the high level's top floored (GENERATOR-DESIGN 5.1 (F), CycloneTemplates.HighBandTop)
                if (m == 2) tBand = max(tBand, SK_HighBandTopFloor);
                RdfSlab(asc, amp * band, 0.05, tBand, zm);
                RdfSlab(bandA, amp * band, 0.05, tBand, zm);
            }
        }
        // warm-front shield
        float xw = x * sTw + y * cTw, d = x * -cTw + y * sTw;
        float dc = d - 0.25 * (xw - 0.45 * lw) * (xw - 0.45 * lw) / L;
        if (frontsOn > 0.0 && xw > -0.35 * L && xw < lw + 0.2 * L && d > -(0.35 * ds + 2.0 * minW))
        {
            float q = (xw - x0) / lw;
            float edge = ds * (1.0 + cc * (1.0 - q * q));
            float ax0 = (xw - 0.45 * lw) / (0.62 * lw);
            edge *= 1.0 - 0.45 * min(1.0, ax0 * ax0);
            if (edge < 0.3 * ds) edge = 0.3 * ds;
            float rel = d / edge, relRim = dc / edge;
            float e = minW / edge;
            float hwA = 0.62 * lw * (1.0 - 0.45 * rel * rel);
            float axw = (xw - 0.45 * lw) / hwA;
            float taper = axw < 0.0 ? 1.0 - RdfSmooth(0.35, 1.0, -axw) : 1.0 - RdfSmooth(0.15, 1.0, axw);
            float eRim = max(0.2, e);
            float a = amp * RdfSmooth(0.02 - eRim, 0.02, relRim) * (1.0 - RdfSmooth(1.0 - e, 1.0, rel)) * taper * frontsOn;
            if (a > 0.0) RdfSlab(asc, a, 0.75 * saturate(rel), 1.0, zm);
        }
        // head
        float hx = x - cx, hy = y - cy;
        float hr = sqrt(hx * hx + hy * hy);
        float headOn = headOnly ? 1.0 : (GM + GO + GD);
        if (headOn > 0.0 && hr < rh + 3.0 * (0.25 * rh + minW))
        {
            float g = hr / (0.6 * rh);
            float head = exp(-g * g) * headOn;
            if (head > 1e-4) RdfSlab(asc, amp * head, 0.05, 1.0, zm);
        }
        // Shapiro-Keyser bent-back front and seclusion
        if (sk && (GB > 0.0 || GS > 0.0))
        {
            float rb = 0.7 * rh, wb = max(0.12 * L, minW);
            float dr = (hr - rb) / wb;
            if (dr * dr < 16.0)
            {
                float start = RdfAtan2(-cy, -cx);
                float ext = min(RDF_TWO_PI, GB * 1.5 * RDF_PI + GS * 0.5 * RDF_PI);
                float phi = RdfAtan2(hy, hx) - start;
                phi -= RDF_TWO_PI * floor(phi / RDF_TWO_PI);
                float arc = RdfSmooth(0.0, 0.3, phi) * (1.0 - RdfSmooth(ext - 0.5, ext, phi));
                float a = 0.8 * amp * exp(-dr * dr) * arc * fade;
                if (a > 0.0) RdfSlab(asc, a, 0.05, 0.8, zm);
            }
            if (GS > 0.0)
            {
                float core = 1.0 - RdfSmooth(0.25 * rb, 0.5 * rb, hr);
                desc = max(desc, 0.6 * GS * core);
            }
        }
        // envelope: level 0 the pair with zero integral on the sphere, the mid / high levels the core alone (its ascent returns through the
        // template's own compensation, GENERATOR-DESIGN 5.1 (C)); summed (CycloneTemplates.Evaluate / SetEnvelope, D-P18-2)
        if (envAmp > 0.0)
        {
            float ea = SR_EnvelopeCoreL * L, eb = SR_EnvelopeRingL * L, r2 = rho * rho;
            float dog = exp(-r2 / (ea * ea));
            if (m == 0) dog -= envRing * exp(-r2 / (eb * eb));
            envSum += envAmp * dog * (1.0 - RdfSmooth(3.0 * L, 4.0 * L, rho)) * RdfWindowZ(0.05, 0.7, zm);
        }
        // the template's own compensating descent (CycloneTemplates.SetCompensation / CompShape, GENERATOR-DESIGN 5.1 (C)), mid / high only
        if (m > 0)
        {
            float4 Kq = _RdfSlots[p + RDF_CompFloat / 4];
            float ck = m == 1 ? Kq.x : Kq.y;
            if (ck > 0.0) tComp += ck * RdfCompShape(x, y, rho, n, L, wc, dsAx, dsAy, hs, minW);
        }
        // dry slot
        if (!headOnly && (GM + GO + GD) > 0.0)
        {
            float al = (x * dsAx + y * dsAy) / L;
            if (al > 0.0 && al < 1.1)
            {
                float perpM = abs(-x * dsAy + y * dsAx - 0.3 * hs * al * al * L);
                float hwM = (0.08 + 0.3 * sqrt(al)) * L, eD = max(0.5 * hwM, 2.0 * minW);
                float eA = max(0.2, 2.0 * minW / L);
                float dsv = (1.0 - RdfSmooth(hwM - eD, hwM, perpM)) * RdfSmooth(0.0, eA, al) * (1.0 - RdfSmooth(1.1 - eA, 1.1, al)) * (GM + GO + GD) * 0.95;
                desc = max(desc, dsv);
            }
        }
        // warm sector
        float env15 = exp(-(rho * rho) / (2.25 * L * L));
        float ws = headOnly ? 0.0 : RdfSmooth(0.0, wc, n) * RdfSmooth(0.0, max(0.35 * ds, 3.0 * minW), -dc) * env15 * fade;
        if (ws > 0.0) RdfSlab(asc, 0.3 * omg * ws, 0.0, 0.12, zm);
        // the warm-conveyor mask
        if (!headOnly) RdfWcbMask(rho, n, dc, L, Cq.x, fade, wc, ds, minW, ms);

        // pressure bumps, levels 1-3
        [unroll] for (int k = 1; k < 4; k++)
        {
            float tilt = k == 1 ? SR_CycloneLevelTilt1 : (k == 2 ? SR_CycloneLevelTilt2 : SR_CycloneLevelTilt3);
            float xs = x + tilt * L;
            float gx = 0.0, gy = 0.0, lap = 0.0, pt = 0.0, gxt = 0.0, gyt = 0.0, lapt = 0.0;
            RdfBump(xs, y, cx, cy, 0.6 * L, -pAmp, gx, gy, lap);
            if (!headOnly)
            {
                RdfBump(xs, y, 1.6 * L, 0.0, 0.8 * L, 0.6 * pAmp, gx, gy, lap);
                float bx = 0.5 * lc * -sTc - 0.8 * L * cTc, by = 0.5 * lc * -cTc - 0.8 * L * -sTc;
                // the post-frontal ridge; RDF_B(28) = CycloneTemplates.PostFrontalRidgeShare (0 only in the test-only ridge fallback, 5.1 (D))
                if (RDF_B(28) > 0.0) RdfBump(xs, y, bx, by, 0.6 * L, 0.4 * pAmp * RDF_B(28), gx, gy, lap);
                RdfLineTrough(xs, y, sTc, cTc, kappa, lc, wc, SK_LineTroughPAmp * pAmp * fade, pt, gxt, gyt, lapt);
            }
            float2 dp = RdfFrameToEN(rho, sbf, cbf, hs, R, gamma, gx, gy);
            RdfAddClipped(clipLat, hs, lat, sinLat, cosLat, R, pt, RdfFrameToEN(rho, sbf, cbf, hs, R, gamma, gxt, gyt), lapt, dp, lap);
            if (k == 1) { g1 += SR_CycloneLevelAmp1 * dp; lap1 += lap; }
            else if (k == 2) g2 += SR_CycloneLevelAmp2 * dp;
            else g3 += SR_CycloneLevelAmp3 * dp;
        }
    }
    // the meridional cells (the subtropical renormalisation and the mass balance)
    float4 cw = RdfCellWeights(lat, declLag);
    // rev 7b: the mask acts only in the extratropical cells (Skeleton.Sample: M_s x (c0 + c3))
    ms *= cw.x + cw.w;
    float wFront, wBelt;
    if (m == 0)
    {
        wFront = SR_WFrontE * (asc + envSum) - SR_WDryE * desc;
        wBelt = SR_WBeltE * belt - 0.5 * SR_WSubE * sub;
    }
    else
    {
        // GEN-1 item 1 (Skeleton.Sample): the band at WBandE, the dry slot, the templates' own compensation and the subtropical subsidence
        // x (1 - M_s), the latter renormalised per cell (R_j)
        float4 rj = _RdfSlots[o + RDF_SubRFloat / 4];
        float subR = rj.x * cw.x + rj.y * cw.y + rj.z * cw.z + rj.w * cw.w;
        wFront = max(SR_WFrontE * asc, SR_WBandE * bandA) + SR_WFrontE * envSum - (SR_WDryE * desc + tComp) * (1.0 - ms);
        wBelt = SR_WBeltE * belt - SR_WSubE * sub * (1.0 - ms) * (1.0 + subR);
    }

    // ---- anticyclones
    float wHigh = 0.0;
    [loop] for (int ih = 0; ih < nH; ih++)
    {
        int p = o + RDF_HighBase + ih * RDF_HighStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1];
        float hLat = A.x, hLon = A.y;
        if (shift != 0.0 && Bq.y > 0.5) RdfMoveCentre(R, hLat, hLon, RdfSteering(hLat), shift);
        float dx = RdfWrapPi(lon - hLon) * R * cosLat, dy = (lat - hLat) * R;
        float ax2 = A.z * A.z, ay2 = A.w * A.w;
        float e = dx * dx / ax2 + dy * dy / ay2;
        if (e >= SK_HighCut) continue;
        float3 g = RdfCompactGauss(e, SK_HighCut);
        float wgt = g.x;
        float2 hg = float2(Bq.x * g.y * 2.0 * dx / ax2, Bq.x * g.y * 2.0 * dy / ay2);
        lap1 += Bq.x * (g.z * (4.0 * dx * dx / (ax2 * ax2) + 4.0 * dy * dy / (ay2 * ay2)) + g.y * (2.0 / ax2 + 2.0 / ay2));
        g1 += hg;
        g2 += SR_HighLevelAmp2 * hg;
        g3 += SR_HighLevelAmp3 * hg;
        if (Bq.y > 0.5)
        {
            if (m == 0) wHigh -= 0.5 * SR_WHighE * Bq.z * wgt;
            else wHigh -= SR_WHighE * Bq.z * wgt * (1.0 - ms) * (1.0 + Bq.w);
        }
    }

    // ---- tropical cyclones
    float wTc = 0.0, zetaTc = 0.0;
    float2 t1 = 0, t2 = 0, t3 = 0;
    [loop] for (int ic = 0; ic < nC; ic++)
    {
        int p = o + RDF_TcBase + ic * RDF_TcStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1], Cq = _RdfSlots[p + 2], Dq = _RdfSlots[p + 3];
        float3 cc = A.xyz;
        if (shift != 0.0) cc = RdfMoveVec(cc, shift);
        float hsC = Bq.x, rmwE = Bq.y, dpE = Bq.z, bH = Bq.w, win = Cq.x;
        int bands = (int)Cq.y;
        float kS = Cq.z, phi0 = Cq.w, outer = Dq.x, rmwM = Dq.y, reach = Dq.z, fAbs = Dq.w;
        float4 fr = RdfFrameVec(pv, cc, R);
        if (fr.x < cos(min(RDF_PI, reach / R))) continue;
        float r = fr.y, bearing = fr.z, gamma = fr.w;
        float taper = 1.0 - RdfSmooth((1.0 - SR_TcPressureTaper) * reach, reach, r);
        win *= taper;
        float rn = r / rmwM;
        float ew = (rn - 1.0) / SR_TcEyewallWidth;
        float eyewall = SR_WTcEyewallE * exp(-ew * ew);
        float eye = SR_WTcEyeE * (1.0 - RdfSmooth(SR_TcEyeIn, SR_TcEyeOut, rn));
        float psi = RDF_HALF_PI - bearing;
        if (hsC < 0.0) psi = -psi;
        float band = 0.0;
        [loop] for (int kb = 0; kb < bands; kb++)
        {
            float ampB = kb == 0 ? 1.0 : SR_TcSecondaryBandAmp;
            float v = RdfLogSpiral(r, psi, outer, kS, phi0 + RDF_TWO_PI * kb / bands, SR_TcBandTurns * RDF_PI, minWL2) * ampB;
            if (v > band) band = v;
        }
        band *= RdfSmooth(SR_TcBandStartLo, SR_TcBandStartHi, r / rmwM);
        float bandW = SR_WTcBandE * band;
        wTc += win * (eyewall + eye + (m == 2 ? SR_TcBandJetShare : 1.0) * bandW);
        float rE = r * Sh;
        float vBody = RdfHolland(rE, rmwE, bH, dpE, fAbs) * SF * taper;
        float sg = sin(gamma), cg = cos(gamma);
        float tE = -cg * hsC, tN = sg * hsC;
        float inflow = SR_TcInflowDeg * RDF_DEG, ci = cos(inflow), si = sin(inflow);
        t1 += SR_TcLevelFactor1 * vBody * float2(ci * tE - si * sg, ci * tN - si * cg);
        t2 += SR_TcLevelFactor2 * vBody * float2(tE, tN);
        t3 += SR_TcLevelFactor3 * vBody * float2(tE, tN);
        float rv = rE > 100.0 ? rE : 100.0;
        float hv = 0.01 * rv;
        float v0 = RdfHolland(rv, rmwE, bH, dpE, fAbs);
        float dv = (RdfHolland(rv + hv, rmwE, bH, dpE, fAbs) - RdfHolland(rv - hv, rmwE, bH, dpE, fAbs)) / (2.0 * hv);
        zetaTc += (dv + v0 / rv) * hsC * win;
    }

    // ---- MCS and squall lines
    float mcs = 0.0;
    [loop] for (int im = 0; im < nM; im++)
    {
        int p = o + RDF_McsBase + im * RDF_McsStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1], Cq = _RdfSlots[p + 2];
        float mLat = A.x, mLon = A.y;
        if (shift != 0.0) RdfMoveCentre(R, mLat, mLon, RdfSteering(mLat), shift);
        float dx = RdfWrapPi(lon - mLon) * R * cosLat, dy = (lat - mLat) * R;
        float ca = A.z, sa = A.w, asp = Bq.x, rad = Bq.y, stv = Bq.z;
        float reachM = SR_McsReach * rad * asp;
        if (dx * dx + dy * dy > reachM * reachM) continue;
        float invAlong = 1.0 / (rad * asp), invAcross = asp / rad;
        float px = (dx * ca + dy * sa) * invAlong, py = (-dx * sa + dy * ca) * invAcross;
        float r2 = px * px + py * py;
        float v;
        if (m == 0)
        {
            float r2L = r2;
            if (Bq.w > 0.5)
            {
                float dxL = dx - Cq.x * SR_SquallLeadShare * rad / asp;
                float qx = (dxL * ca + dy * sa) * invAlong, qy = (-dxL * sa + dy * ca) * invAcross;
                r2L = qx * qx + qy * qy;
            }
            v = stv * exp(-r2L);
        }
        else v = stv * exp(-r2 / (m == 1 ? 1.44 : 2.56));
        if (v > mcs) mcs = v;
    }

    // ---- balanced flow + climatological wind + TC
    float fCap = 2.0 * omegaE * sin(SR_CoriolisCapDeg * RDF_DEG);
    float f0 = 2.0 * omegaE * sinLat;
    float fe = f0 / (f0 * f0 + fCap * fCap);
    float vsat = SR_SaturationJetFactor * SR_JetSpeedE;
    float hsP = lat < 0.0 ? -1.0 : 1.0;
    float jetDeg = SR_JetLatDeg + SR_BeltSeasonFactor * hsP * declLag / RDF_DEG;
    float dd = la / RDF_DEG;
    float4 ce, cp;
    float cr0;
    RdfClimateWind(dd, jetDeg, ce, cp, cr0);
    cp *= hsP;
    float2 b1 = RdfBalanced(g1.x, g1.y, Sh, SR_AirDensityE, fe, vsat);
    float2 b2 = RdfBalanced(g2.x, g2.y, Sh, SR_AirDensityE, fe, vsat);
    float2 b3 = RdfBalanced(g3.x, g3.y, Sh, SR_AirDensityE, fe, vsat);
    float2 w1 = float2(SF * ce.y + SF * b1.x + t1.x, SF * cp.y + SF * b1.y + t1.y);
    float2 w2 = float2(SF * ce.z + SF * b2.x + t2.x, SF * cp.z + SF * b2.y + t2.y);
    float2 w3 = float2(SF * ce.w + SF * b3.x + t3.x, SF * cp.w + SF * b3.y + t3.y);
    if (m == 0) wind = w1;
    else if (m == 1) wind = w2 + (w3 - w2) * RDF_B(26);
    else wind = w3;

    // ---- Ekman pumping
    float fE = 2.0 * omegaE * sinLat;
    float af = max(abs(fE), fCap);
    float lapE = lap1 / (Sh * Sh);
    float ek = sqrt(SR_EkmanViscosityE / (2.0 * af));
    // the divergence form's dG/dy dp/dy (Skeleton.Sample, D-P18-2)
    float dfdy = abs(fE) > fCap ? 2.0 * omegaE * cosLat * hsP / (R * Sh) : 0.0;
    float flux = -1.5 / af * dfdy * g1.y / Sh;
    float wEk = WF * ek * ((lapE + flux) / (SR_AirDensityE * af) + zetaTc * hsP);
    float zetaGeo = lapE / (SR_AirDensityE * af);

    // ---- orographic lift
    float wOro = 0.0;
    if ((flags & 2) != 0 && m < 2)
    {
        // zero over sea; over land ramped in over one texel's height change (Skeleton.Sample, P21C merge check item 3)
        float hh = RdfHEffAt(lat, lon);
        if (hh > 0.0)
        {
            float dLon = texelM / (R * max(cosLat, 1e-6)), dLat = texelM / R;
            float dhdx = (RdfHEffAt(lat, lon + dLon) - RdfHEffAt(lat, lon - dLon)) / (2.0 * texelM);
            float dhdy = (RdfHEffAt(lat + dLat, lon) - RdfHEffAt(lat - dLat, lon)) / (2.0 * texelM);
            // the level-1 wind (Skeleton.Sample; rev 7b: the orographic pair is out of the cell closure, the D-GF-76 wind is gone)
            float uE = sqrt(w1.x * w1.x + w1.y * w1.y) * Sh / St;
            float fr = uE / (SR_BruntE * hh * Sv);
            float ramp = min(1.0, hh / (sqrt(dhdx * dhdx + dhdy * dhdy) * texelM));
            wOro = ramp * min(1.0, fr) * (w1.x * dhdx + w1.y * dhdy);
        }
    }

    float share = m == 0 ? 1.0 : (m == 1 ? 0.5 : 0.0);
    w = (wFront + wBelt + wHigh + wTc + mcs) * WF + share * (wEk + wOro);
    // the mass balance per meridional cell (Skeleton.Balance / CellWeights; header floats 24 + 4 m + j = float4 6 + m)
    {
        float4 ca = _RdfSlots[o + RDF_BalanceFloat / 4 + m];
        float comp = ca.x * cw.x + ca.y * cw.y + ca.z * cw.z + ca.w * cw.w;
        // the cell-wide remainder by the raw w's descent weight alone (rev 7, Skeleton.Balance)
        w -= comp * (1.0 - RdfSmooth(0.0, SR_BalanceAscentE * WF, w));
    }
    zetaAbs = (abs(zetaGeo) + abs(zetaTc)) * St;
}

#endif
