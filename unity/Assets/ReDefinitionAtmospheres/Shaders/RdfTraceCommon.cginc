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
#define RDF_RhEqWater 0.85
#define RDF_RhEqLand 0.55
#define RDF_RhClimWater 0.80
#define RDF_RhClimLand 0.65
#define RDF_RhClimDrop 0.40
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

float RdfClimateRh(float zE, float water, float wE)
{
    float r0 = RDF_RhClimLand + (RDF_RhClimWater - RDF_RhClimLand) * saturate(water);
    float r = r0 - RDF_RhClimDrop * zE / RDF_TropopauseE + RDF_RhClimW * RdfTanh(wE / RDF_RhClimW0E);
    return clamp(r, RDF_RhClimMin, RDF_RhClimMax);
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
