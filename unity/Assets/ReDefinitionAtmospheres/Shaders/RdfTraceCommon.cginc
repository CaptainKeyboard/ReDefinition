// THE RDF TRACE'S SHARED HLSL (S0 P19 / D-RDF-1): the RdfReference constants (RDF_* under the C# names; P19's define test compares them),
// the saturation humidity, the arrival height, the start value, the quantised substep inputs and the sphere in float (P16's Sphere). Used
// by the gridded production kernels (ReDefinitionAtmospheresRdfGrid.compute) and the regime pass. Needs RdfSkeleton.cginc first (RDF_PI, RdfAtan2, RdfTanh). Arcs: RdfAtan2 only (shader lint).
#ifndef RDF_TRACE_COMMON_INCLUDED
#define RDF_TRACE_COMMON_INCLUDED

// ---- RdfReference
#define RDF_TropopauseE 11000.0

// ---- the body's composition table (D-MOD-1 G3; RdfGridGpu.CompVectors from BodyParameters.CompositionTable / Condensable): the condensable's
// Magnus fit (A hPa, B, C K about T0 K) and epsilon, L_v and R_v, the air's c_p, R_d, g and kappa, the particle class; the ice branch of the
// one mixed-phase saturation reference (P21C-A2 F2; Condensable.SaturationRefHpa): ice Magnus B, C, the all-ice and the all-liquid T (K).
// No compile-time value: water is one row of the table (Bolton 1980 / WMO 4.B.3 / IFS 7.99-7.101), not the shader's.
float4 _RdfComp[4];
#define COMP_IceB _RdfComp[3].x
#define COMP_IceC _RdfComp[3].y
#define COMP_IceK _RdfComp[3].z
#define COMP_MixTopK _RdfComp[3].w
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
#define RDF_BlEdgeE 500.0
#define RDF_BlArrivalShare 0.5
#define RDF_EvapTauE 86400.0
#define RDF_BulkCe 0.0011
#define RDF_SeaQsFactor 0.98
#define RDF_EntrainmentA 0.2
#define RDF_StratDzE 1000.0
#define RDF_N2MinE 1e-6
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

// THE ONE MIXED-PHASE SATURATION REFERENCE (hPa) of the condensable (Condensable.SaturationRefHpaF, P21C-A2 F2)
float RdfEsMix(float t)
{
    float tc = t - COMP_T0;
    float ew = COMP_MagnusA * exp(COMP_MagnusB * tc / (tc + COMP_MagnusC));
    float ei = COMP_MagnusA * exp(COMP_IceB * tc / (tc + COMP_IceC));
    float u = saturate((t - COMP_IceK) / (COMP_MixTopK - COMP_IceK));
    float a = u * u;
    return a * ew + (1.0 - a) * ei;
}

// the body column's pressure (hPa) at zE (RdfTraceFloat.Pressure)
float RdfPressure(float lat, float zE) { return exp(RdfColumn(lat, zE).y); }

// the saturation mixing ratio in the body's column (RdfReference.SaturationQF), on the one mixed-phase reference
float RdfQs(float lat, float zE)
{
    float2 c = RdfColumn(lat, zE);
    float es = RdfEsMix(c.x);
    float p = exp(c.y);
    return COMP_Epsilon * es / (p - (1.0 - COMP_Epsilon) * es);
}

float RdfLevelRef(int m) { return m == 0 ? 1000.0 : (m == 1 ? 5000.0 : 9000.0); }

// the low level arrives at RDF_BlArrivalShare x z_i above the ground (RdfReference.ArrivalHeightE, P21C-A2 fix 1)
float RdfArrivalZ(int m, float hE, float ziE)
{
    float h = max(hE, 0.0);
    float z = m == 0 ? h + RDF_BlArrivalShare * ziE : max(RdfLevelRef(m), h + RDF_LevelGroundClearE);
    return min(z, RDF_TropopauseE);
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

// the calibrated cover threshold B per height class (low, mid, high) and band, [class x 9 + band] (ClimateTable.CoverBDerived, D-P21C-4;
// [SRC: CALIPSO-GOCCP via the derivation script P21CCalibrateExplore])
static const float RDF_CoverB[27] = {
    0.8188, 0.6231, 0.6947, 0.8204, 0.8644, 0.7899, 0.7085, 0.7161, 0.6353,
    0.9638, 0.5951, 0.3256, 0.4154, 0.5950, 0.4015, 0.3719, 0.5487, 0.5290,
    1.0000, 0.4422, 0.3691, 0.7546, 0.9408, 0.8079, 0.9461, 0.5616, 0.3000 };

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

// the start table's RH (0..1) at a pressure (ClimateTable.StartRhF), on given band weights
float RdfStartRhTableW(int4 i4, float4 w4, float p, float water)
{
    int l0, l1;
    float tl;
    RdfLevelWeights(p, l0, l1, tl);
    float w = saturate(water);
    float a = RdfStartBands(l0 * 9, i4, w4, w), c = RdfStartBands(l1 * 9, i4, w4, w);
    return 0.01 * (a + (c - a) * tl);
}

float RdfStartRhTable(float lat, float p, float water)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    return RdfStartRhTableW(i4, w4, p, water);
}

float RdfClimateRh(float lat, float zE, float water, float wE)
{
    return clamp(RdfStartRhTable(lat, RdfPressure(lat, zE), water) + RDF_RhClimW * RdfTanh(wE / RDF_RhClimW0E), RDF_RhClimMin, RDF_RhClimMax);
}

// the calibrated cover threshold of height class cls at a latitude (ClimateTable.CoverBF / CoverBMonotoneF, D-GF-64 (3)): a MONOTONE C1
// cubic Hermite through the band nodes (mirrored at the equator and the pole), tangents the harmonic mean of the neighbouring secants
// (Fritsch-Butland; 0 where they differ in sign) - never outside the two nodes it joins, unlike the tables' Catmull-Rom
float RdfCoverB(float lat, int cls)
{
    float x = clamp(RdfReferenceLat(lat) * (180.0 / 3.14159265) / 10.0 - 0.5, -0.5, 8.5);
    int i = (int)floor(x);
    float u = x - i;
    int o = cls * 9;
    float v0 = RDF_CoverB[o + RdfMirrorBand(i - 1)], v1 = RDF_CoverB[o + RdfMirrorBand(i)], v2 = RDF_CoverB[o + RdfMirrorBand(i + 1)],
          v3 = RDF_CoverB[o + RdfMirrorBand(i + 2)];
    float dm = v1 - v0, d0 = v2 - v1, dp = v3 - v2;
    float m1 = dm * d0 > 0.0 ? 2.0 * dm * d0 / (dm + d0) : 0.0;
    float m2 = d0 * dp > 0.0 ? 2.0 * d0 * dp / (d0 + dp) : 0.0;
    float u2 = u * u, u3 = u2 * u;
    return v1 * (2.0 * u3 - 3.0 * u2 + 1.0) + m1 * (u3 - 2.0 * u2 + u) + v2 * (-2.0 * u3 + 3.0 * u2) + m2 * (u3 - u2);
}

// the deep trigger's unresolved spread (ClimateTable.Spread, P21D): rows Oh, Sh, Or, Sr, Rho x 9 bands, ocean / land
// (ClimateTable.TriggerOceanDerived / TriggerLandDerived; [SRC data] NCEP/NCAR R1 via tools/p21d_trigger_spread.py minus the generator's own part)
static const float RDF_TriggerOcean[45] = {
    -5451.3, -5214.7, -2408.4, -347.7, 711.8, 1875.1, 2215.6, 3260.6, 599.5,
    2421.3, 5554.0, 6809.4, 6086.7, 6173.0, 6020.0, 7430.7, 8296.0, 6752.9,
    -0.0268, -0.0493, -0.0448, -0.0469, -0.0200, -0.0170, -0.0134, 0.0182, 0.0370,
    0.0901, 0.1051, 0.1315, 0.1610, 0.1801, 0.1805, 0.2263, 0.2561, 0.2503,
    0.4090, 0.5475, 0.5917, 0.4670, 0.3488, 0.3078, 0.5013, 0.5230, 0.5489 };
static const float RDF_TriggerLand[45] = {
    6458.3, 2946.5, 421.3, -981.4, -1437.0, -3052.1, -3187.9, -2335.6, -627.2,
    0.0, 5911.3, 9009.3, 7760.5, 7741.2, 7278.5, 6644.1, 7082.5, 7211.2,
    0.0448, 0.0155, 0.0105, 0.0215, 0.0018, 0.0109, 0.0179, -0.0497, -0.0388,
    0.0778, 0.1096, 0.1660, 0.1893, 0.1803, 0.1801, 0.2358, 0.3608, 0.3727,
    0.3634, 0.6347, 0.5507, 0.3745, 0.3512, 0.3075, 0.3980, 0.4869, 0.5142 };

float RdfTriggerRow(int o, int4 i4, float4 w4, float w)
{
    float4 v = float4(RDF_TriggerLand[o + i4.x] + (RDF_TriggerOcean[o + i4.x] - RDF_TriggerLand[o + i4.x]) * w,
        RDF_TriggerLand[o + i4.y] + (RDF_TriggerOcean[o + i4.y] - RDF_TriggerLand[o + i4.y]) * w,
        RDF_TriggerLand[o + i4.z] + (RDF_TriggerOcean[o + i4.z] - RDF_TriggerLand[o + i4.z]) * w,
        RDF_TriggerLand[o + i4.w] + (RDF_TriggerOcean[o + i4.w] - RDF_TriggerLand[o + i4.w]) * w);
    return w4.x * v.x + w4.y * v.y + w4.z * v.z + w4.w * v.w;
}

void RdfTriggerSpread(float lat, float water, out float oh, out float sh, out float orr, out float sr, out float rho)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    float w = saturate(water);
    oh = RdfTriggerRow(0, i4, w4, w);
    sh = max(0.0, RdfTriggerRow(9, i4, w4, w));
    orr = RdfTriggerRow(18, i4, w4, w);
    sr = max(0.0, RdfTriggerRow(27, i4, w4, w));
    rho = clamp(RdfTriggerRow(36, i4, w4, w), -1.0, 1.0);
}

// the boundary layer's depth z_i (reference m above the ground) (ClimateTable.ZiF), on given band weights
float RdfZiEW(int4 i4, float4 w4, float water)
{
    float w = saturate(water);
    float4 v = float4(RDF_ZiLand[i4.x] + (RDF_ZiOcean[i4.x] - RDF_ZiLand[i4.x]) * w, RDF_ZiLand[i4.y] + (RDF_ZiOcean[i4.y] - RDF_ZiLand[i4.y]) * w,
        RDF_ZiLand[i4.z] + (RDF_ZiOcean[i4.z] - RDF_ZiLand[i4.z]) * w, RDF_ZiLand[i4.w] + (RDF_ZiOcean[i4.w] - RDF_ZiLand[i4.w]) * w);
    return w4.x * v.x + w4.y * v.y + w4.z * v.z + w4.w * v.w;
}

float RdfZiE(float lat, float water)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    return RdfZiEW(i4, w4, water);
}

// THE WARP TIER'S EMULATOR CALIBRATION (ClimateTable.TierRhOcean / TierRhLand / TierRh): rows [row x 9 + band], rows 0-2 the gain of
// level 0 / 1 / 2, rows 3-5 the offset; ocean / land blended by the water share
static const float RDF_TierOcean[54] = {
    1.7547, 2.6111, 2.4470, 2.5019, 1.9252, 1.6043, 1.8110, 3.6397, 1.6986,
    4.2750, 2.7541, 2.2790, 3.5381, 3.6141, 3.5957, 3.6887, 4.0083, 4.0575,
    4.5442, 2.0058, 1.7161, 3.0589, 2.5091, 2.6798, 3.2887, 3.8942, 3.0913,
    -0.4313, -0.8841, -0.7267, -0.8127, -0.5194, -0.4006, -0.5944, -1.9161, -0.3404,
    -0.9696, -0.4998, -0.3841, -0.9756, -1.3025, -1.6668, -1.8759, -2.0758, -1.4723,
    -1.5985, -0.5203, -0.5326, -1.2663, -0.8193, -0.7024, -0.6993, -0.6865, -0.3002 };
static const float RDF_TierLand[54] = {
    1.1260, 1.3908, 1.6762, 1.4790, 1.1138, 1.2750, 1.5437, 1.8640, 1.6986,
    2.4488, 2.2136, 2.5762, 2.9789, 2.6502, 3.4647, 4.5222, 4.6657, 4.0575,
    2.9514, 1.7723, 2.3587, 2.8740, 2.6407, 2.9231, 3.5559, 4.9920, 3.0913,
    0.1108, -0.0033, -0.0715, -0.0189, 0.1196, -0.1145, -0.3299, -0.4632, -0.3404,
    -0.4152, -0.3752, -0.4131, -0.5623, -0.6687, -1.6345, -2.2800, -1.9445, -1.4723,
    -0.8501, -0.2701, -0.4840, -0.7498, -0.7005, -0.9326, -0.8163, -0.8125, -0.3002 };

float RdfTierTable(int i, float w) { return RDF_TierLand[i] + (RDF_TierOcean[i] - RDF_TierLand[i]) * w; }

float RdfTierBands(int o, int4 i4, float4 w4, float w)
{
    return w4.x * RdfTierTable(o + i4.x, w) + w4.y * RdfTierTable(o + i4.y, w) + w4.z * RdfTierTable(o + i4.z, w) + w4.w * RdfTierTable(o + i4.w, w);
}

// the tier's RH of level m (0..1) from the template's: gain x RH + offset, clamped to [0, 1]
float RdfTierRh(float lat, float water, int m, float rh)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    float w = saturate(water);
    return saturate(RdfTierBands(m * 9, i4, w4, w) * rh + RdfTierBands((3 + m) * 9, i4, w4, w));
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

// THE FLUX-SCALED ENTRAINMENT VELOCITY (RdfReference.Entrainment, D-P21C-5 (B)): E = (1 + 2A) B_0 / (N^2 z_i), B_0 = g (1/eps - 1) C_E U
// dq_ref, N^2 from the column at the BL top (t1, p1) and StratDzE above it (t2, p2)
float RdfEntrainment(float ce, float qs0, float rhOcean, float zi, float t1, float p1, float t2, float p2)
{
    float n2 = max(COMP_G / RDF_StratDzE * (t2 / t1 * pow(p1 / p2, COMP_Kappa) - 1.0), RDF_N2MinE);
    float dq = max((RDF_SeaQsFactor - rhOcean) * qs0, 0.0);
    float b0 = COMP_G * (1.0 / COMP_Epsilon - 1.0) * ce * dq;
    return (1.0 + 2.0 * RDF_EntrainmentA) * b0 / (n2 * zi);
}

// THE BL BUDGET'S RATE AND TARGET (RdfReference.BlSource / RdfTraceFloat.BlSource, P21C-A2 step 2): z_i dq/dt = C_E U (0.98 q_s(SST)
// - q) + E (q_FT - q) over water, the table target with EvapTauE over land; uE the parcel's wind (reference m/s)
// The same arithmetic as RdfBlSource on given band weights, with the shared work done once (P21C merge check item 2): one column read
// at z_top gives both p and q_s there, the band weights are the caller's (shared with z_i), and the branch a texel does not use is
// skipped (pure ocean: no land target; pure land: no SST and free-troposphere terms). The skipped terms are multiplied by zero in the
// blend, so the results equal the full form.
void RdfBlSourceW(float lat, int4 i4, float4 w4, float hE, float water, float zi, float uE, out float k, out float qStar)
{
    float w = saturate(water);
    float kL = 1.0 / RDF_EvapTauE;
    float kO = 0.0, fO = 0.0, fL = 0.0;
    [branch] if (w > 0.0)
    {
        float zTop = max(hE, 0.0) + zi;
        float2 col = RdfColumn(lat, zTop);
        float pTop = exp(col.y);
        float esTop = RdfEsMix(col.x);
        float qsTop = COMP_Epsilon * esTop / (pTop - (1.0 - COMP_Epsilon) * esTop);
        float qFt = RdfStartRhTableW(i4, w4, pTop, w) * qsTop;
        float ce = RDF_BulkCe * uE;
        float qs0 = RdfQs(lat, 0.0);
        float ocean = 0.01 * (w4.x * RDF_SurfaceOcean[i4.x] + w4.y * RDF_SurfaceOcean[i4.y] + w4.z * RDF_SurfaceOcean[i4.z] + w4.w * RDF_SurfaceOcean[i4.w]);
        float2 colUp = RdfColumn(lat, zTop + RDF_StratDzE);
        float e = RdfEntrainment(ce, qs0, ocean, zi, col.x, pTop, colUp.x, exp(colUp.y));
        kO = (ce + e) / zi;
        fO = (ce * RDF_SeaQsFactor * qs0 + e * qFt) / zi;
    }
    [branch] if (w < 1.0)
    {
        float land = w4.x * RDF_SurfaceLand[i4.x] + w4.y * RDF_SurfaceLand[i4.y] + w4.z * RDF_SurfaceLand[i4.z] + w4.w * RDF_SurfaceLand[i4.w];
        fL = kL * (0.01 * land * RdfQs(lat, hE));
    }
    k = w * kO + (1.0 - w) * kL;
    qStar = k > 0.0 ? (w * fO + (1.0 - w) * fL) / k : 0.0;
}

void RdfBlSource(float lat, float hE, float water, float zi, float uE, out float k, out float qStar)
{
    int4 i4;
    float4 w4;
    RdfBandWeights(lat, i4, w4);
    RdfBlSourceW(lat, i4, w4, hE, water, zi, uE, k, qStar);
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
