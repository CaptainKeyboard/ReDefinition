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
#define RDF_BlDepthE 1500.0
#define RDF_BlEdgeE 500.0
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

// the window W (body s) of the schedule
float _RdfWindow;

float RdfQs(float lat, float zE)
{
    float z = clamp(zE, 0.0, RDF_TropopauseE);
    float s = sin(lat);
    float ts = RDF_TsEquatorK - RDF_TsContrastK * s * s;
    float t = ts - RDF_LapseRateKPerM * z;
    float tc = t - 273.15;
    float es = RDF_BoltonA * exp(RDF_BoltonB * tc / (tc + RDF_BoltonC));
    float p = RDF_SurfacePressureHpa * pow(t / ts, RDF_BarometricExponent);
    return RDF_Epsilon * es / (p - (1.0 - RDF_Epsilon) * es);
}

float RdfLevelRef(int m) { return m == 0 ? 1000.0 : (m == 1 ? 5000.0 : 9000.0); }

float RdfArrivalZ(int m, float hE)
{
    float h = max(hE, 0.0);
    float z = m == 0 ? h + RdfLevelRef(0) : max(RdfLevelRef(m), h + RDF_LevelGroundClearE);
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
    81.464, 81.125, 80.938, 81.641, 85.123, 87.181, 85.758, 77.926, 70.736,
    76.371, 74.987, 74.276, 76.397, 82.033, 86.291, 79.747, 67.223, 59.658,
    68.982, 59.848, 52.948, 54.645, 62.552, 72.793, 72.269, 65.846, 62.483,
    50.147, 38.911, 33.407, 41.787, 54.674, 64.177, 64.053, 60.204, 56.025,
    42.634, 33.012, 30.371, 39.968, 52.345, 59.893, 59.064, 54.658, 48.836,
    38.704, 29.699, 30.394, 41.084, 51.740, 56.041, 53.587, 49.361, 42.142,
    31.765, 28.492, 33.300, 42.058, 47.919, 46.931, 41.383, 34.515, 26.078,
    44.975, 42.310, 46.030, 49.604, 46.664, 36.427, 26.393, 17.923, 11.104 };
static const float RDF_StartLand[72] = {
    83.297, 57.838, 48.539, 57.327, 73.032, 85.034, 76.154, 64.256, 55.950,
    74.741, 53.255, 45.435, 54.525, 69.984, 81.514, 71.336, 59.589, 51.294,
    69.523, 51.452, 44.028, 50.612, 63.011, 72.467, 64.730, 56.751, 46.394,
    63.417, 52.427, 41.562, 41.355, 51.043, 62.140, 54.788, 49.426, 39.932,
    54.439, 43.140, 35.474, 37.563, 48.511, 58.561, 51.911, 43.870, 36.637,
    47.151, 28.973, 26.214, 33.404, 45.686, 53.972, 48.520, 40.790, 33.841,
    38.575, 23.958, 23.492, 32.016, 43.260, 47.258, 40.787, 31.480, 25.098,
    46.552, 31.419, 30.125, 36.029, 40.200, 37.186, 25.173, 16.234, 9.956 };
static const float RDF_SurfaceOcean[9] = { 80.910, 80.294, 79.815, 80.847, 84.626, 87.074, 86.139, 79.961, 74.268 };
static const float RDF_SurfaceLand[9] = { 83.622, 57.888, 48.661, 57.616, 73.181, 85.252, 76.328, 64.570, 56.018 };

// band weights: linear in |lat| between band centres, clamped (ClimateTable.BandWeightsF)
void RdfBandWeights(float lat, out int b0, out int b1, out float t)
{
    float x = abs(lat) * (180.0 / 3.14159265) / 10.0 - 0.5;
    b0 = 0;
    b1 = 0;
    t = 0.0;
    if (x <= 0.0) return;
    if (x >= 8.0) { b0 = 8; b1 = 8; return; }
    b0 = (int)floor(x);
    b1 = b0 + 1;
    t = x - b0;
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
float RdfClimateRh(float lat, float zE, float water, float wE)
{
    int b0, b1, l0, l1;
    float tb, tl;
    RdfBandWeights(lat, b0, b1, tb);
    RdfLevelWeights(RdfPressure(lat, zE), l0, l1, tl);
    float w = saturate(water);
    float v00 = RdfStartTable(l0 * 9 + b0, w), v01 = RdfStartTable(l0 * 9 + b1, w), v10 = RdfStartTable(l1 * 9 + b0, w), v11 = RdfStartTable(l1 * 9 + b1, w);
    float a = v00 + (v01 - v00) * tb, c = v10 + (v11 - v10) * tb;
    return clamp(0.01 * (a + (c - a) * tl) + RDF_RhClimW * RdfTanh(wE / RDF_RhClimW0E), RDF_RhClimMin, RDF_RhClimMax);
}

// the boundary layer's source target q: the surface air's q (RdfTraceFloat.SurfaceQ)
float RdfSurfaceQ(float lat, float hE, float water)
{
    int b0, b1;
    float tb;
    RdfBandWeights(lat, b0, b1, tb);
    float w = saturate(water);
    float v0 = RDF_SurfaceLand[b0] + (RDF_SurfaceOcean[b0] - RDF_SurfaceLand[b0]) * w;
    float v1 = RDF_SurfaceLand[b1] + (RDF_SurfaceOcean[b1] - RDF_SurfaceLand[b1]) * w;
    return 0.01 * (v0 + (v1 - v0) * tb) * RdfQs(lat, hE);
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
