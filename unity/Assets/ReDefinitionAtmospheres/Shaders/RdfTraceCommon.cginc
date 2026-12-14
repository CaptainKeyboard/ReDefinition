// THE RDF TRACE'S SHARED HLSL (S0 P19 / D-RDF-1): the RdfReference constants (RDF_* under the C# names; P19's define test compares them),
// the saturation humidity, the arrival height, the start value, the quantised substep inputs and the sphere in float (P16's Sphere). Used
// by the gridded production kernels (ReDefinitionAtmospheresRdfGrid.compute) and the analytic test-reference kernel
// (ReDefinitionAtmospheresRdf.compute). Needs RdfSkeleton.cginc first (RDF_PI, RdfAtan2, RdfTanh). Arcs: RdfAtan2 only (shader lint).
#ifndef RDF_TRACE_COMMON_INCLUDED
#define RDF_TRACE_COMMON_INCLUDED

// ---- RdfReference
#define RDF_TropopauseE 11000.0

// ---- the body's composition table (D-MOD-1 G3; RdfGridGpu.CompVectors from BodyParameters.CompositionTable / Condensable): the condensable's
// Magnus fit (A hPa, B, C K about T0 K) and epsilon, L_v and R_v, the air's c_p, R_d, g and kappa, the particle class. No compile-time
// value: water is one row of the table (Bolton 1980), not the shader's.
float4 _RdfComp[3];
#define COMP_MagnusA _RdfComp[0].x
#define COMP_MagnusB _RdfComp[0].y
#define COMP_MagnusC _RdfComp[0].z
#define COMP_Epsilon _RdfComp[0].w
#define COMP_Lv _RdfComp[1].x
#define COMP_Rv _RdfComp[1].y
#define COMP_Cp _RdfComp[1].z
#define COMP_Rd _RdfComp[1].w
#define COMP_G _RdfComp[2].x
#define COMP_Kappa _RdfComp[2].y
#define COMP_T0 _RdfComp[2].z
#define COMP_Class _RdfComp[2].w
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

// ---- the body's generator column (D-MOD-1 G2; GeneratorColumn.GpuPack): float2 (T K, ln p hPa) per node, [lat row x _RdfColumnZ + z row].
// The rows follow A3's own breakpoints (D-MOD-2 3; GeneratorColumn.GpuAxes): _RdfColumnAxes holds the _RdfColumnLat latitude rows (rad,
// ascending) and then the _RdfColumnZ height rows (reference m, ascending, the last = _RdfColumnTop). The twin is GeneratorColumn.
// TemperatureKF / LnPressureF (the same cell search and bilinear operations in float).
StructuredBuffer<float2> _RdfColumn;
// the rows (GeneratorColumn.GpuAxes): [lat rows][z rows]
StructuredBuffer<float> _RdfColumnAxes;
// per base cell (k0, row k0, row k0 + 1, row k0 + 2) (GeneratorColumn.GpuCells): [lat cells (_RdfColumnGrid.z)][z cells (_RdfColumnGrid.w)]
StructuredBuffer<float4> _RdfColumnCells;
int _RdfColumnLat;
int _RdfColumnZ;
float _RdfColumnTop;
// (latitude 1 / base step, height 1 / base step, latitude base cells, height base cells) (GeneratorColumn.GpuGrid)
float4 _RdfColumnGrid;
// (first latitude row, last latitude row, first height row, last height row) as float (GeneratorColumn.GpuEnds)
float4 _RdfColumnEnds;

// THE O(1) CELL (D-MOD-2 fix 1; GeneratorColumn.Cell / CellF): the cell [i, i + 1] of the ascending rows _RdfColumnAxes[off .. off + n)
// holding x (clamped) and the fraction in it. One read of the base cell's record (k0, row k0, row k0 + 1, row k0 + 2): x in [row k0, row
// k0 + 2) gives the cell at once; otherwise (two breakpoint rows in one base cell, a rounding of b) the steps over the rows from k0.
// i = the largest row <= x, i <= n - 2. r0 / rn: the first and last row (_RdfColumnEnds).
void RdfColumnCell(int off, int n, int coff, int nb, float inv, float r0, float rn, float x, out int i, out float f)
{
    float c = x < r0 ? r0 : (x > rn ? rn : x);
    int b = (int)floor((c - r0) * inv);
    b = b < 0 ? 0 : (b > nb - 1 ? nb - 1 : b);
    float4 cell = _RdfColumnCells[coff + b];
    int k = (int)cell.x;
    float a, e;
    if (cell.y <= c && c < cell.w)
    {
        bool up = c >= cell.z;
        k += up ? 1 : 0;
        a = up ? cell.z : cell.y;
        e = up ? cell.w : cell.z;
    }
    else
    {
        [loop] while (k > 0 && _RdfColumnAxes[off + k] > c) k--;
        [loop] while (k < n - 2 && _RdfColumnAxes[off + k + 1] <= c) k++;
        a = _RdfColumnAxes[off + k];
        e = _RdfColumnAxes[off + k + 1];
    }
    i = k;
    f = (c - a) / (e - a);
}

// the latitude cell, cached per thread (the regime's column walks and a parcel's substeps ask the same latitude many times); the cache holds
// the result of the same function, so values are unchanged
static float s_colLat = 1e30;
static int s_colI = 0;
static float s_colF = 0.0;

void RdfColumnLatCell(float lat, out int i, out float f)
{
    if (lat != s_colLat)
    {
        RdfColumnCell(0, _RdfColumnLat, 0, (int)_RdfColumnGrid.z, _RdfColumnGrid.x, _RdfColumnEnds.x, _RdfColumnEnds.y, lat, s_colI, s_colF);
        s_colLat = lat;
    }
    i = s_colI;
    f = s_colF;
}

// the height cell, cached per thread like the latitude cell (T and p are read at one height in pairs)
static float s_colZ = 1e30;
static int s_colJ = 0;
static float s_colG = 0.0;

void RdfColumnZCell(float zE, out int j, out float g)
{
    if (zE != s_colZ)
    {
        RdfColumnCell(_RdfColumnLat, _RdfColumnZ, (int)_RdfColumnGrid.z, (int)_RdfColumnGrid.w, _RdfColumnGrid.y, _RdfColumnEnds.z, _RdfColumnEnds.w,
            zE, s_colJ, s_colG);
        s_colZ = zE;
    }
    j = s_colJ;
    g = s_colG;
}

void RdfColumnLocate(float lat, float zE, out int i, out float f, out int j, out float g)
{
    RdfColumnLatCell(lat, i, f);
    RdfColumnZCell(zE, j, g);
}

// (T K, ln p) at (lat, zE): bilinear, height first
float2 RdfColumn(float lat, float zE)
{
    int i, j;
    float f, g;
    RdfColumnLocate(lat, zE, i, f, j, g);
    int k0 = i * _RdfColumnZ + j, k1 = k0 + _RdfColumnZ;
    float2 a0 = _RdfColumn[k0], a1 = _RdfColumn[k0 + 1], b0 = _RdfColumn[k1], b1 = _RdfColumn[k1 + 1];
    float2 lo = a0 + (a1 - a0) * g;
    float2 hi = b0 + (b1 - b0) * g;
    return lo + (hi - lo) * f;
}

// the saturation mixing ratio in the body's column (RdfReference.SaturationQF)
float RdfQs(float lat, float zE)
{
    float2 c = RdfColumn(lat, zE);
    float t = c.x;
    float tc = t - COMP_T0;
    float es = COMP_MagnusA * exp(COMP_MagnusB * tc / (tc + COMP_MagnusC));
    float p = exp(c.y);
    return COMP_Epsilon * es / (p - (1.0 - COMP_Epsilon) * es);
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
