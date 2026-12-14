// THE RDF TRACE'S SHARED HLSL (S0 P19 / D-RDF-1): the RdfReference constants (RDF_* under the C# names; P19's define test compares them),
// the saturation humidity, the arrival height, the start value, the quantised substep inputs and the sphere in float (P16's Sphere). Used
// by the gridded production kernels (ReDefinitionAtmospheresRdfGrid.compute) and the analytic test-reference kernel
// (ReDefinitionAtmospheresRdf.compute). Needs RdfSkeleton.cginc first (RDF_PI, RdfAtan2, RdfTanh). Arcs: RdfAtan2 only (shader lint).
#ifndef RDF_TRACE_COMMON_INCLUDED
#define RDF_TRACE_COMMON_INCLUDED

// ---- RdfReference
#define RDF_TsEquatorK 300.0
#define RDF_TsContrastK 45.0
#define RDF_LapseRateKPerM 0.0065
#define RDF_BarometricExponent 5.2559
#define RDF_SurfacePressureHpa 1013.25
#define RDF_TropopauseE 11000.0
#define RDF_BoltonA 6.112
#define RDF_BoltonB 17.67
#define RDF_BoltonC 243.5
#define RDF_Epsilon 0.622
#define RDF_BlEdgeE 500.0
#define RDF_BlArrivalShare 0.5
#define RDF_EvapTauE 86400.0
#define RDF_BulkCe 0.0011
#define RDF_SeaQsFactor 0.98
#define RDF_EntrainmentE 0.005
#define RDF_RhClimW 0.15
#define RDF_RhClimW0E 0.02
#define RDF_RhClimMin 0.05
#define RDF_RhClimMax 0.95
#define RDF_LevelGroundClearE 1000.0
#define RDF_VortexStepShare 0.1
#define RDF_MaxSubsteps 32
#define RDF_StepTolTexel 0.125
#define RDF_StepGate 4.0
#define RDF_StepQuantum 256.0
#define RDF_StepTolZE 100.0

// the one mixed-phase saturation reference (RdfReference.EsMix, P21C-A2 F2): IFS Cy49r1 eqs. 7.99 / 7.101, e_i WMO 4.B.3
#define RDF_TIceK 250.16
#define RDF_T0K 273.16
#define RDF_IceB 22.46
#define RDF_IceC 272.62

// the window W (body s) of the schedule
float _RdfWindow;

float RdfEsMix(float t)
{
    float tc = t - 273.15;
    float ew = RDF_BoltonA * exp(RDF_BoltonB * tc / (tc + RDF_BoltonC));
    float ei = RDF_BoltonA * exp(RDF_IceB * tc / (tc + RDF_IceC));
    float u = saturate((t - RDF_TIceK) / (RDF_T0K - RDF_TIceK));
    float a = u * u;
    return a * ew + (1.0 - a) * ei;
}

float RdfQs(float lat, float zE)
{
    float z = clamp(zE, 0.0, RDF_TropopauseE);
    float s = sin(lat);
    float ts = RDF_TsEquatorK - RDF_TsContrastK * s * s;
    float t = ts - RDF_LapseRateKPerM * z;
    float es = RdfEsMix(t);
    float p = RDF_SurfacePressureHpa * pow(t / ts, RDF_BarometricExponent);
    return RDF_Epsilon * es / (p - (1.0 - RDF_Epsilon) * es);
}

float RdfLevelRef(int m) { return m == 0 ? 1000.0 : (m == 1 ? 5000.0 : 9000.0); }

// the low level arrives at RDF_BlArrivalShare x z_i above the ground (RdfReference.ArrivalHeightE, P21C-A2 fix 1)
float RdfArrivalZ(int m, float hE, float ziE)
{
    float h = max(hE, 0.0);
    float z = m == 0 ? h + RDF_BlArrivalShare * ziE : max(RdfLevelRef(m), h + RDF_LevelGroundClearE);
    return min(z, RDF_TropopauseE);
}

// the reference column's pressure (hPa) at zE (RdfTraceFloat.Pressure)
float RdfPressure(float lat, float zE)
{
    float z = clamp(zE, 0.0, RDF_TropopauseE);
    float s = sin(lat);
    float ts = RDF_TsEquatorK - RDF_TsContrastK * s * s;
    float t = ts - RDF_LapseRateKPerM * z;
    return RDF_SurfacePressureHpa * pow(t / ts, RDF_BarometricExponent);
}

// ---- THE CLIMATOLOGICAL HUMIDITY TABLES (ClimateTable, P21C; NCEP-1 MAM+SON per 10-degree |lat| band; the test compares every entry):
// start-value RH (%) [level 1000 925 850 700 600 500 400 300 hPa][band], ocean / land; near-surface RH (%) [band], ocean / land
static const float RDF_StartLevelHpa[8] = { 1000.0, 925.0, 850.0, 700.0, 600.0, 500.0, 400.0, 300.0 };
static const float RDF_StartOcean[72] = {
    81.464, 81.125, 80.938, 81.641, 85.129, 87.369, 88.072, 85.560, 82.217,
    76.371, 74.987, 74.276, 76.397, 82.071, 86.792, 82.343, 73.268, 68.444,
    68.982, 59.848, 52.948, 54.648, 62.676, 74.070, 76.380, 73.569, 73.657,
    50.147, 38.911, 33.407, 41.892, 56.180, 69.674, 73.575, 72.720, 70.279,
    42.634, 33.012, 30.445, 41.241, 57.372, 70.526, 73.169, 70.415, 64.910,
    39.432, 30.369, 32.153, 46.623, 63.034, 72.485, 72.181, 68.814, 60.139,
    36.186, 32.916, 40.417, 54.132, 65.078, 67.048, 61.268, 52.639, 40.463,
    60.641, 57.599, 64.822, 73.118, 71.424, 57.598, 42.762, 29.583, 18.429 };
static const float RDF_StartLand[72] = {
    83.297, 57.838, 48.539, 57.327, 73.082, 85.589, 81.596, 72.481, 65.508,
    74.741, 53.255, 45.435, 54.525, 70.082, 82.250, 78.111, 68.487, 61.289,
    69.523, 51.452, 44.028, 50.613, 63.172, 73.467, 72.596, 67.174, 56.780,
    63.417, 52.427, 41.562, 41.418, 52.296, 66.666, 65.536, 62.665, 51.638,
    54.439, 43.140, 35.554, 38.525, 53.061, 68.269, 65.975, 57.458, 48.868,
    48.149, 29.699, 27.717, 37.685, 55.776, 69.448, 66.736, 57.423, 48.400,
    44.076, 27.667, 28.481, 41.369, 59.283, 67.583, 61.574, 48.367, 39.049,
    62.786, 42.685, 42.352, 53.517, 62.522, 59.467, 41.521, 26.984, 16.645 };
static const float RDF_SurfaceOcean[9] = { 80.910, 80.294, 79.815, 80.847, 84.632, 87.285, 88.896, 88.867, 87.911 };
static const float RDF_SurfaceLand[9] = { 83.622, 57.888, 48.671, 57.754, 73.350, 86.174, 86.023, 78.867, 70.915 };

// the boundary layer's depth z_i (m above the surface) per band, ocean / land (ClimateTable.ZiOceanM / ZiLandM, P21C-A2 F1)
static const float RDF_ZiOcean[9] = { 1620.0, 1730.0, 1730.0, 1580.0, 1360.0, 1250.0, 1080.0, 700.0, 700.0 };
static const float RDF_ZiLand[9] = { 1770.0, 2400.0, 2200.0, 1740.0, 1500.0, 1320.0, 680.0, 380.0, 380.0 };

// THE ONE BODY-ACCESS KEY of the tables (ClimateTable.ReferenceLatitudeRadF, P21C-A2 F8): the reference-equivalent latitude
float RdfReferenceLat(float lat) { return abs(lat); }

// band weights: C1 Catmull-Rom through the band centres, bands mirrored at the equator and the pole (ClimateTable.BandWeightsF,
// P21C-A2 fix 2)
int RdfMirrorBand(int k) { return k < 0 ? -1 - k : (k > 8 ? 17 - k : k); }

void RdfBandWeights(float lat, out int4 i4, out float4 w4)
{
    float x = clamp(RdfReferenceLat(lat) * (180.0 / 3.14159265) / 10.0 - 0.5, -0.5, 8.5);
    int i = (int)floor(x);
    float t = x - i, t2 = t * t, t3 = t2 * t;
    i4 = int4(RdfMirrorBand(i - 1), RdfMirrorBand(i), RdfMirrorBand(i + 1), RdfMirrorBand(i + 2));
    w4 = float4(0.5 * (-t3 + 2.0 * t2 - t), 0.5 * (3.0 * t3 - 5.0 * t2 + 2.0), 0.5 * (-3.0 * t3 + 4.0 * t2 + t), 0.5 * (t3 - t2));
}

// level weights: linear in pressure between levels, clamped (ClimateTable.LevelWeightsF)
void RdfLevelWeights(float p, out int l0, out int l1, out float t)
{
    l0 = 0;
    l1 = 0;
    t = 0.0;
    if (p >= RDF_StartLevelHpa[0]) return;
    [unroll] for (int l = 1; l < 8; l++)
    {
        if (p >= RDF_StartLevelHpa[l] && l1 == 0)
        {
            l0 = l - 1;
            l1 = l;
            t = (RDF_StartLevelHpa[l0] - p) / (RDF_StartLevelHpa[l0] - RDF_StartLevelHpa[l1]);
        }
    }
    if (l1 == 0) { l0 = 7; l1 = 7; }
}

float RdfStartTable(int i, float w) { return RDF_StartLand[i] + (RDF_StartOcean[i] - RDF_StartLand[i]) * w; }

// the start value's RH at the origin (RdfTraceFloat.StartRh): wE the level's skeleton w (reference m/s)
float RdfStartBands(int o, int4 i4, float4 w4, float w)
{
    return w4.x * RdfStartTable(o + i4.x, w) + w4.y * RdfStartTable(o + i4.y, w) + w4.z * RdfStartTable(o + i4.z, w) + w4.w * RdfStartTable(o + i4.w, w);
}

// the start table's RH (0..1) at a pressure (ClimateTable.StartRhF)
float RdfStartRhTable(float lat, float p, float water)
{
    int4 i4;
    float4 w4;
    int l0, l1;
    float tl;
    RdfBandWeights(lat, i4, w4);
    RdfLevelWeights(p, l0, l1, tl);
    float w = saturate(water);
    float a = RdfStartBands(l0 * 9, i4, w4, w), c = RdfStartBands(l1 * 9, i4, w4, w);
    return 0.01 * (a + (c - a) * tl);
}

float RdfClimateRh(float lat, float zE, float water, float wE)
{
    return clamp(RdfStartRhTable(lat, RdfPressure(lat, zE), water) + RDF_RhClimW * RdfTanh(wE / RDF_RhClimW0E), RDF_RhClimMin, RDF_RhClimMax);
}

// the boundary layer's depth z_i (reference m above the ground) (ClimateTable.ZiF)
float RdfZiE(float lat, float water)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    float w = saturate(water);
    float4 v = float4(RDF_ZiLand[i4.x] + (RDF_ZiOcean[i4.x] - RDF_ZiLand[i4.x]) * w, RDF_ZiLand[i4.y] + (RDF_ZiOcean[i4.y] - RDF_ZiLand[i4.y]) * w,
        RDF_ZiLand[i4.z] + (RDF_ZiOcean[i4.z] - RDF_ZiLand[i4.z]) * w, RDF_ZiLand[i4.w] + (RDF_ZiOcean[i4.w] - RDF_ZiLand[i4.w]) * w);
    return w4.x * v.x + w4.y * v.y + w4.z * v.z + w4.w * v.w;
}

// the boundary layer's source target q: the surface air's q (RdfTraceFloat.SurfaceQ)
float RdfSurfaceQ(float lat, float hE, float water)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    float w = saturate(water);
    float4 v = float4(RDF_SurfaceLand[i4.x] + (RDF_SurfaceOcean[i4.x] - RDF_SurfaceLand[i4.x]) * w,
        RDF_SurfaceLand[i4.y] + (RDF_SurfaceOcean[i4.y] - RDF_SurfaceLand[i4.y]) * w,
        RDF_SurfaceLand[i4.z] + (RDF_SurfaceOcean[i4.z] - RDF_SurfaceLand[i4.z]) * w,
        RDF_SurfaceLand[i4.w] + (RDF_SurfaceOcean[i4.w] - RDF_SurfaceLand[i4.w]) * w);
    return 0.01 * (w4.x * v.x + w4.y * v.y + w4.z * v.z + w4.w * v.w) * RdfQs(lat, hE);
}

// THE BL BUDGET'S RATE AND TARGET (RdfReference.BlSource / RdfTraceFloat.BlSource, P21C-A2 step 2): z_i dq/dt = C_E U (0.98 q_s(SST)
// - q) + E (q_FT - q) over water, the table target with EvapTauE over land; uE the parcel's wind (reference m/s)
void RdfBlSource(float lat, float hE, float water, float zi, float uE, out float k, out float qStar)
{
    float w = saturate(water);
    float zTop = max(hE, 0.0) + zi;
    float qFt = RdfStartRhTable(lat, RdfPressure(lat, zTop), w) * RdfQs(lat, zTop);
    float ce = RDF_BulkCe * uE;
    float kO = (ce + RDF_EntrainmentE) / zi;
    float fO = (ce * RDF_SeaQsFactor * RdfQs(lat, 0.0) + RDF_EntrainmentE * qFt) / zi;
    float kL = 1.0 / RDF_EvapTauE;
    float fL = kL * RdfSurfaceQ(lat, hE, 0.0);
    k = w * kO + (1.0 - w) * kL;
    qStar = (w * fO + (1.0 - w) * fL) / k;
}

// quantised substep inputs (RdfTrace.Quantise / Count)
float RdfQuantise(float x) { return floor(x * RDF_StepQuantum + 0.5) / RDF_StepQuantum; }
int RdfCount(float x) { return (int)clamp(ceil(RdfQuantise(x)), 1.0, (float)RDF_MaxSubsteps); }

// ---- the sphere (P16's Sphere in float; frame: z north, x lon 0, y lon +90)
float3 RdfTangent(float3 p, float e, float n)
{
    float r = sqrt(p.x * p.x + p.y * p.y);
    float3 E = r > 1e-12 ? float3(-p.y / r, p.x / r, 0.0) : float3(0.0, 1.0, 0.0);
    float3 N = cross(p, E);
    return E * e + N * n;
}

float3 RdfMove(float3 p, float3 v, float dt, float R)
{
    float3 t = v - p * dot(p, v);
    float sp = length(t);
    if (sp == 0.0 || dt == 0.0) return p;
    float a = sp * dt / R;
    return normalize(p * cos(a) + t / sp * sin(a));
}

float3 RdfCarry(float3 a, float3 b, float3 v)
{
    float3 k = cross(a, b);
    float s = length(k);
    if (s == 0.0) return v;
    k /= s;
    float ang = RdfAtan2(s, dot(a, b));
    float c = cos(ang), sn = sin(ang);
    return v * c + cross(k, v) * sn + k * (dot(k, v) * (1.0 - c));
}

void RdfLatLon(float3 p, out float lat, out float lon)
{
    lat = RdfAtan2(p.z, sqrt(p.x * p.x + p.y * p.y));
    lon = RdfAtan2(p.y, p.x);
}

#endif
