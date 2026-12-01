// THE CLOUDS' FORMS (owner orders CELLS 2026-11-17 and CLOUD FIELD 2026-11-19): the clouds of a type with a form, placed by the layer map's cloud share and the cloud field.
//
// The layer map of a body is coarse (Kerbin: 512 x 256, a texel of 7.4 km), a fair-weather cumulus is 0.5 to 5 km wide: the map cannot place the clouds, read as it is it draws its smoothed
// texels as the clouds. The map is kept for what it can say, how much of a region is cloud (the share), and the cloud field (FieldCloud below, CloudField.cs) puts that share down as clouds.
//
// Each cloud is a body, drawn as Schneider draws his clouds in Nubis (SIGGRAPH 2022 and 2023: a body with a sharp surface, its share rising within a thin band inside it,
// the bulges moving that surface): a half ellipsoid over the type's flat base whose depth in metres the bulge noise moves in three sizes, the heads on the heads in the same proportion.
//
// The code is the project's own. (The first placement, a jittered lattice of discs, was a test tool since the field and went with master plan 47.U stage 1.)
#ifndef REDEFINITION_CLOUD_CELLS
#define REDEFINITION_CLOUD_CELLS

// The body of a cloud per layer (CloudLayerDef's cell keys, the viewer's overrides through CloudLookTuning): x how far the bulges move the body's surface, as a share of its shorter
// semi-axis (cfg cellBulge); y the width in m of the band the share rises over at the surface (cellBand); z the gain of the finer bulge octaves (cellFine; 0: not read); w unused
// (until master plan 47.U stage 1 the test lattice's march flags).
float4 _CellE[4];

// The width in m of the band the share rises over at the surface: the layer's.
float CellBand(int li)
{
    return max(_CellE[li].y, 1.0);
}

// The body's numbers are carried in the units the first placement (a lattice of discs, removed in master plan 47.U stage 1) had: a body's horizontal coordinate times CELL_EDGE_X and its
// horizontal semi-axis over CELL_EDGE_X (gCellX, gCellR). The C# twin is CloudCells.cs (the same number).
#define CELL_EDGE_X 0.725

// The share of the region that is cloud: the mean of the layer's shape over the uniform noise value without erosion (x0 the map's place on the edge ramp, a the noise's width on it; the closed form
// of the mean of saturate over [x0 - a/2, x0 + a/2]).
float CellAnti(float x)
{
    return x <= 0.0 ? 0.0 : (x < 1.0 ? 0.5 * x * x : x - 0.5);
}

float CellShare(float cov, float coverage, float edge, float amount)
{
    float x0 = (cov + coverage - 1.0) / edge + 0.5;
    float a = amount / edge;
    if (a < 1e-3) return saturate(x0);
    return (CellAnti(x0 + 0.5 * a) - CellAnti(x0 - 0.5 * a)) / a;
}

// What the field's read and the reach test (FieldCloud, FieldBody) leave for the body (CellBody; gCellX below 0: no body read): the point's horizontal coordinate in the body times CELL_EDGE_X, the cloud's core
// strength and the body's horizontal semi-axis over CELL_EDGE_X, in m.
static float gCellX = -1.0;
static float gCellCore = 0.0;
static float gCellR = 0.0;
// The point's height in the body (FieldBody): 0 its base, 1 its surface at the body's middle, by the type's OUTLINE (master plan 47.U stage 3): the height over the body's
// top where the type has no outline curve (the half ellipsoid), the curve's equivalent height where it has one (the caller's FormHeight).
static float gCellHv = 0.0;
// ITEM 3.1 (the I1 port): the depth below the height law's surface in m (FieldBody) and the length the bulges scale with (the body's shorter semi-axis).
static float gCellQ = 0.0, gCellAxis = 1.0;

// The finer bulge octaves of a cloud's body: the cumuliform field (the shape volume's green channel, preset bulge) read at 0.37 and 0.137 of its period at the noise lattice's true vertical scale
// (as the cumuliform lookup, so the heads are round), each centred on 0. The reads are straight (no blend), offset from each other and from the first octave. Needs the noise include's lookup.
float2 CellFineBulges(int li, float3 pc)
{
    float scale = _LayerD[li].y > 0 ? 1.0 / _LayerD[li].y : 250.0;
    float3 q = NoiseLookupBase(li, pc, scale, 0);
    float rl = max(length(pc), 1.0);
    q += (pc / rl) * ((1.0 - _NoiseStretch[li].y) * (rl - _PlanetR - 0.5 * (_LayerA[li].x + _LayerA[li].y)));
    float period = _NoiseR.z * scale;
    float b2 = tex3Dlod(_NoiseShape, float4(q / (0.37 * period) + float3(0.31, 0.57, 0.83), 0)).g;
    float b3 = tex3Dlod(_NoiseShape, float4(q / (0.137 * period) + float3(0.71, 0.13, 0.47), 0)).g;
    return float2(b2 - 0.5, b3 - 0.5);
}

// The body of a cloud at a point: its share, 0 outside and 1 inside, rising over the band at its surface. The body is a half ellipsoid over the type's flat base: horizontal semi-axis the
// footprint's half width the field hands on (CELL_EDGE_X times gCellR, see CELL_EDGE_X above), vertical the cloud's own height (a share of the type's height typeHeightM from the core
// strength). Its depth below the surface in m, approximated as (1 - the ellipsoid's radial coordinate) times the shorter semi-axis, is moved by the bulges: the first octave (bulge: the
// layer's blended noise rank, 0..1) by up to _CellE.x of that semi-axis, the finer ones (fine, centred on 0) in proportion to their size, so the heads on the heads are smaller in the same
// ratio (the cumulus's fractal surface). The point's height in the body is gCellHv (the type's outline; a body of another outline is the half ellipsoid at the height
// where that one is as wide, so the bulges and the band act on every outline alike).
float CellBody(int li, float bulge, float2 fine, float typeHeightM)
{
    float4 e = _CellE[li];
    // ITEM 3.1 (the I1 port): the depth below the height law's surface (FieldBody, the only maker of a body) replaces the half ellipsoid's radial depth
    float axis = gCellAxis;
    float qBase = gCellQ;
    float band = CellBand(li);
    float q = qBase + e.x * axis * (bulge - 0.5 + e.z * (0.37 * fine.x + 0.137 * fine.y));
    // The core profile (cloud.cellCoreDepth / .cellCoreFloor, a share rising from the surface into the body) was removed on 2026-11-25: no visible effect in the game (PRUEFPROTOKOLL 82).
    return saturate(q / band + 0.5);
}

// CLOUD FIELD (CloudField.cs, CloudFieldGpu.cs; globals for the layer pass and the cloud shadow alike). THE CLOUDS LIVE (WOLKEN-KONZEPT F4, 2026-11-29): _CloudField and
// _CloudField2 are two independent Gaussian fields of the same spectrum (x G of unit variance, yz its gradient per km, w the coarse field of unit variance; CloudField.BuildLife);
// the field at the life clock is _FieldL.x x the first + _FieldL.y x the second (cos and sin of its phase: at every time a Gaussian field of the same spectrum, so the
// share {u < f} with u = Phi(G) stays f while each cloud grows, merges, splits and dissolves). _FieldW: G's residual variance inside a texel of each mip level (a level's mean
// m of G is the rank's mean Phi(m / sqrt(1 + w))). Until then one ranked field (r u, g the rank's gradient, b the coarse rank), fixed in time.
// _FieldP x on, yz the streets' direction, w the smallest feature in m; _FieldC the form slots (x aspect, y top gain, z scale, w street stretch; CloudField.SlotOf: the classes and the types' own numbers).
sampler2D _CloudField;
sampler2D _CloudField2;
// The two at the life clock's phase, blended once a frame (the layer shader's pass 9, CloudFieldGpu; PRUEFPROTOKOLL 446): what FieldCloud reads.
sampler2D _CloudFieldNow;
float4 _FieldL;   // the living field's phase: x cos, y sin; z G's variance inside the 7-pixel box (CloudField.Living.BoxLossG); w unused

// The blend of pass 9: the field at the life clock at a texel of the top level (the blit's texel centres).
float4 FieldBlend(float2 uv)
{
    return _FieldL.x * tex2Dlod(_CloudField, float4(uv, 0, 0)) + _FieldL.y * tex2Dlod(_CloudField2, float4(uv, 0, 0));
}
float4 _FieldP;

// The standard normal distribution and density (CloudField.Phi and Density: Abramowitz and Stegun 26.2.17).
float FieldPhi(float x)
{
    float z = abs(x), t = 1.0 / (1.0 + 0.2316419 * z);
    float p = t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
    float q = 1.0 - 0.39894228 * exp(-0.5 * z * z) * p;
    return x >= 0.0 ? q : 1.0 - q;
}
// The form slots (CloudField.FormSlots): the classes and the types' own numbers. The arrays carry the number itself (the read-back list's test reads
// declared vector arrays by a numeric size).
#define FIELD_FORM_SLOTS 24
float4 _FieldC[24];
// The form slots' fifth number (CloudField.Classes): x 1 a SHEET, 0 CELLS (WOLKEN-KONZEPT F5; CloudField.IsSheet).
float4 _FieldC2[24];

// Whether a form slot is a sheet's.
bool FormSheet(int slot)
{
    return slot > 0 && _FieldC2[slot].x > 0.5;
}

// ---- ITEM 3.1 THE HEIGHT LAW (the I1 port; the CPU twin HeightLaw.cs, line for line) ----
// The table a(f, k_c, m_c) (HeightLaw.BuildTable3: 16 z_f nodes even in the probit, 8 k_c nodes log-spaced 0.05 to 4, 6 m_c nodes 0.25 to 0.75) and the field's
// rms gradient (x, 1/m at the native scale), the probit's ends (y, z).
#define FIELD_HA_SIZE 768
float _FieldHA[FIELD_HA_SIZE];
float4 _FieldHL;
// The class's mean top share m_c (konzepte/3.md: first value today's mean heights; TUNING).
#define FIELD_MEAN_TOP 0.6
float HlE(float d, float kc) { return d <= 0.0 ? 0.0 : sqrt(d * d + 2.0 * kc * d); }
float HlCap(float x) { float x2 = x * x; return x * rsqrt(sqrt(1.0 + x2 * x2)); }
// the cap's derivative (1 + x^4)^(-5/4)
float HlCapD(float x) { float x2 = x * x; float b = 1.0 + x2 * x2; return 1.0 / (b * sqrt(sqrt(b))); }
float HlA(float zf, float kc, float mc)
{
    float x = saturate((zf - _FieldHL.y) / (_FieldHL.z - _FieldHL.y)) * 15.0;
    float y = saturate(log(max(kc, 0.05) / 0.05) / log(4.0 / 0.05)) * 7.0;
    float z = saturate((mc - 0.25) / 0.5) * 5.0;
    int i0 = min((int)x, 14), j0 = min((int)y, 6), k0 = min((int)z, 4);
    float fx = x - i0, fy = y - j0, fz = z - k0;
    float r = 0.0;
    [unroll] for (int dk = 0; dk < 2; dk++)
        [unroll] for (int dj = 0; dj < 2; dj++)
        {
            int b = ((k0 + dk) * 8 + j0 + dj) * 16 + i0;
            float row = lerp(_FieldHA[b], _FieldHA[b + 1], fx);
            r += row * (dj == 0 ? 1.0 - fy : fy) * (dk == 0 ? 1.0 - fz : fz);
        }
    return r;
}
// THE CLOUDS TRAVEL WITH THE WIND (WOLKEN-KONZEPT F3, 2026-11-28): the field's offset of each layer (index layer x FIELD_FORM_SLOTS + form slot) in the field's own
// texture coordinate, wrapped to one tile on the CPU (CloudFieldGpu: the layer's drift in m east and north, the wind of its height at the camera
// integrated over time, the same drift the noise and the motion vectors take). The field is read at the place minus that offset, so its clouds move
// with the wind while the map's share (the weather) moves with the weather systems.
float4 _FieldO[96];   // 4 layers x FIELD_FORM_SLOTS; zw (WOLKEN-KONZEPT N3): the drift in m wrapped to the anchors' period (CloudFlow.WrapDrift)

// THE FORMS' ORIENTATION FROM THE LOCAL FLOW (WOLKEN-KONZEPT N3; the twin: CloudFlow.cs): _CloudFlow per weather texel the axis of each band as a doubled angle times a
// strength (xy the low band, zw the high band); _CloudFlowP.x 1 while it holds a round's flow. A class with a stretch above 1 is stretched along its band's axis by
// 1 + (stretch - 1) x the strength, read about anchor cells (FieldReadAnchored).
// declared with its sampler apart: the band winds' texture (N2) reads with this sampler (the layer shader holds 16 samplers, the most d3d11 allows)
UNITY_DECLARE_TEX2D(_CloudFlow);
// x 1: the flow is on; y the anchor cells' border half width as a share of a cell (CloudFlow.BorderShare)
float4 _CloudFlowP;
#define FIELD_ANCHOR_CELL 0.5
#define FIELD_ANCHOR_PERIOD 64

// The axis (cos, sin) and the effective stretch of a form slot at a layer map's coordinate (without the flow: the global street direction and the class's stretch).
void FieldAxis(float2 uv, int formSlot, float stretch, out float2 ax, out float st)
{
    ax = _FieldP.yz;
    st = stretch;
    [branch] if (_CloudFlowP.x > 0.5 && stretch > 1.0)
    {
        float4 fl = UNITY_SAMPLE_TEX2D_LOD(_CloudFlow, uv, 0);
        float2 d = _FieldC2[formSlot].y > 0.5 ? fl.zw : fl.xy;
        float s = length(d);
        // calm air: no axis (atan2(0, 0) is undefined on the GPU: a NaN drew the calm texels as blocks, PRUEFPROTOKOLL 454); round
        float a = s > 1e-4 ? 0.5 * atan2(d.y, d.x) : 0.0;
        ax = float2(cos(a), sin(a));
        st = 1.0 + (stretch - 1.0) * saturate(s);
    }
}

// An anchor cell's hashed offset as shares of a tile (CloudFlow.AnchorOffset: the same integer hash, the cell index taken modulo the period).
float2 FieldAnchorOffset(float2 cell)
{
    int2 ci = int2(cell) & (FIELD_ANCHOR_PERIOD - 1);
    uint h = ((uint)ci.x * 0x8DA6B343u) ^ ((uint)ci.y * 0xD8163841u) ^ 0x51EDu;
    h ^= h >> 15;
    h *= 0x2C1B3C6Du;
    h ^= h >> 12;
    h *= 0x297A2D39u;
    h ^= h >> 15;
    return float2((float)(h & 0xFFFFu), (float)(h >> 16)) / 65536.0;
}

// The field's texel (G, the gradient's size in y, 0, the coarse G) read about the anchors of a place pM (m, the drift off) with the axis ax and the stretch st: the
// cells' Gaussian values blended and divided by sqrt(sum w^2) (CloudFlow.AnchoredChannels). scale: the class's lookup scale; lod: the mip level.
float4 FieldReadAnchored(float2 pM, float2 ax, float st, float scale, float lod)
{
    float tile = 102400.0 / scale, cellM = FIELD_ANCHOR_CELL * tile;
    float2 q = pM / cellM - 0.5;
    float2 i0 = floor(q);
    float2 w1 = smoothstep(0.5 - _CloudFlowP.y, 0.5 + _CloudFlowP.y, q - i0);
    float sg = 0.0, sc = 0.0, sgrad = 0.0, sw2 = 0.0;
    [unroll] for (int k = 0; k < 4; k++)
    {
        float2 o = float2(k & 1, k >> 1);
        float w = (o.x > 0.5 ? w1.x : 1.0 - w1.x) * (o.y > 0.5 ? w1.y : 1.0 - w1.y);
        [branch] if (w > 0.0)
        {
            float2 cell = i0 + o;
            float2 c = (cell + 0.5) * cellM;
            float2 r = pM - c;
            float al = dot(r, ax) / st, ac = -r.x * ax.y + r.y * ax.x;
            float2 pf = c + float2(al * ax.x - ac * ax.y, al * ax.y + ac * ax.x) + FieldAnchorOffset(cell) * tile;
            float4 g = tex2Dlod(_CloudFieldNow, float4(pf / tile, 0, lod));
            sg += w * g.x;
            sc += w * g.w;
            sgrad += w * w * dot(g.yz, g.yz);
            sw2 += w * w;
        }
    }
    float inv = rsqrt(max(sw2, 1e-12));
    return float4(sg * inv, sqrt(sgrad) * inv, 0.0, sc * inv);
}

// THE CLOUDS CARRIED BY THE LOCAL FLOW (WOLKEN-KONZEPT N2; the twin: CloudFlow.CarriedChannels): _CloudWind per weather texel each band's wind (m/s; xy the low band east
// and north, zw the high band); _CloudFlowP.z 1 while it is on. The field is read at the place minus the band's wind times a phase's age plus the phase's offset, of one
// of two phases (_CloudPhase0, 1: age s, weight, offset in anchor cells east and north; CloudFlow.PhasesAt on the CPU). In a fade each pixel takes ONE phase, phase 0
// where its pick (gPhasePick, a per-pixel sequence over the frames set by the march) is below phase 0's weight: the history blends the two (a dissolve). Two reads blended
// (sum(w G) / sqrt(sum w^2), the first build) cost the dense sky 1.1 ms even where unused (PRUEFPROTOKOLL 455). Callers without a pixel (the shadow pass) keep the pick
// 0.5: the phase with the larger weight, as the CPU twin (CloudFlow.CarriedChannels).
// The winds' texture has no sampler of its own: it reads with _CloudFlow's (the same filter and wrap; the layer shader is at d3d11's 16 samplers).
#ifndef CLOUD_WIND_DECLARED
#define CLOUD_WIND_DECLARED
UNITY_DECLARE_TEX2D_NOSAMPLER(_CloudWind);
#define CLOUD_WIND_LOD(uv) UNITY_SAMPLE_TEX2D_SAMPLER_LOD(_CloudWind, _CloudFlow, uv, 0)
#endif
float4 _CloudPhase0, _CloudPhase1;

static float gPhasePick = 0.5;

// The carried place of pM (m) for a class of the lookup scale (its anchor cell sets the offset's unit): the pixel's phase, its offset added and its band's wind (band:
// the high band) at the layer map's coordinate uv times the phase's age taken off.
float2 FieldCarriedPlace(float2 pM, float2 uv, bool band, float scale)
{
    float4 ph = gPhasePick < _CloudPhase0.y ? _CloudPhase0 : _CloudPhase1;
    float4 wv = CLOUD_WIND_LOD(uv);
    return pM + ph.zw * (FIELD_ANCHOR_CELL * 102400.0 / scale) - (band ? wv.zw : wv.xy) * ph.x;
}

// The form slot of a layer's type (the nearer type's, as TypeForm takes it); FieldCloud reads the layer's offset of it (only where it reads the field).
int FormSlot(float wa, float wb, float f)
{
    return (int)(f < 0.5 ? wa : wb);
}

// The form at a place between two neighbouring types (the weight f of the second): the nearer type's four numbers (the twin: LayerTypeTable.FormAtTypeValue); x 0 where
// the nearer type has none. wa, wb: what the type tables carry of the two types' forms (the slot, plus a half where the type has an outline curve;
// LayerTypeTable.FormInfoOfType); gFormOutline: the nearer type has an outline curve (the caller reads it for the point's height in the body).
static float gFormOutline = 0.0;
float4 TypeForm(float wa, float wb, float f)
{
    float w = f < 0.5 ? wa : wb;
    int slot = (int)w;
    gFormOutline = frac(w) > 0.25 ? 1.0 : 0.0;
    if (slot <= 0) return float4(0.0, 0.0, 0.0, 0.0);
    return _FieldC[slot];
}

// A HEAP IS ITS CLOUDS (WOLKEN-KONZEPT F2, 2026-11-28): the field's clouds touch where its share passes the percolation threshold of a two-dimensional
// random field (one half: below it the cloudy places are separate islands, above it they connect). A heap keeps the domes of the clouds it grew from:
// its outline is the share's (as before), its top the domes the field has at the threshold, and between them the merged mass stands up to a saddle
// height that rises with how far the share is past the threshold (up to FIELD_HEAP_SADDLE of the body's height over FIELD_HEAP_MERGE of rank).
// Below the threshold nothing changes: a single cloud is the dome it was. Until then a merged region was one plateau of the body's full height.
#define FIELD_TURRET 0.5
#define FIELD_HEAP_SADDLE 0.5
#define FIELD_HEAP_MERGE 0.2
// The heap's saddle height as a share of the body's height (0: no heap) at the field's share f. A function, not a global: a store to a static in the
// density read costs every tap (PRUEFPROTOKOLL 419).
float FieldHeapSaddle(float f)
{
    return FIELD_HEAP_SADDLE * saturate((f - FIELD_TURRET) / FIELD_HEAP_MERGE);
}

// The field's far view (master plan 46.4, PRUEFPROTOKOLL 340, 341, 344, 357), set by FieldCloud for the caller: gFieldFar the weight of the far mean (0: the clouds alone),
// gFieldTop the body's top there as a share of the type's height, gFieldRC that body's horizontal semi-axis in m (both from the coarse channel at the footprint's mip level).
static float gFieldFar, gFieldTop, gFieldRC;
// ITEM 3.1 (the I1 port): the height law's top share at the place and 1 / sqrt(1 + its surface's slope^2) (FieldCloud for FieldBody).
static float gFieldEta = 0.0, gFieldSlopeInv = 1.0;
// The point's place across the body (0 its middle, 1 the footprint's edge) and the cloud's core strength, from FieldCloud for FieldBody.
static float gFieldXv = 0.0, gFieldCore = 0.0;
// The far mean's cover at a height (FieldFarShare below): the field's share with the map's surplus (gFieldF; below 0: no share), the field's mean and spread over the
// footprint (gFieldMean, gFieldSpread: the middle stage) and the field's rise across one body radius (gFieldG: the gradient times the radius, in rank).
static float gFieldF = -1.0, gFieldMean, gFieldSpread, gFieldG;

// The share of the pixel's footprint that is inside a cloud at the height hv (the point's height over the body's top, 0 the base): the far mean's cover there. It is the
// near view's body counted over the footprint: a place is inside at hv where its horizontal coordinate in the body, 1 - (f - u) / (gradient x radius), is below
// sqrt(1 - hv^2) (the half ellipsoid), which is u < f - G (1 - sqrt(1 - hv^2)): the field's filtered share (the middle stage: saturate over mean +- spread) at a share
// lowered by that much. At the base it is the footprint's cloud share; a dense field's merged interior stays full up to the top, separate clouds thin toward it.
// Until master plan 47.U stage 2 it was share x (1 - hv^2), every cloud a separate dome whatever the share: from space a field of a share of 0.8 to 1 was a third
// thinner than the near view's merged bodies (PRUEFPROTOKOLL 401: the clouds' level C fell from 0.63 to 0.57 when the map's sheet no longer drew those shares).
// hv is the point's height in the body by the type's outline (the caller's FormHeight): another outline closes the same share of the half width at its equivalent height.
// ITEM 3.3 / ITEM 2 (the I1 port; HeightLaw.InsideMean, FarComposite): the footprint's field mean m and residual variance w (gFieldM, gFieldW) and the height law's numbers
// at the place, from FieldCloud. FieldInsideZ: the threshold z*(h) at the height share h of the type; the share of the footprint inside at h (a_h) is Phi((z* - m) / sqrt w),
// the column cover (a) the same at h = 0. Until 12-01 the far share was the rank's even spread about its mean with the heap's turret (FieldFarShare's old body).
static float gFieldM = 0.0, gFieldW = 1.0, gFieldZf = 0.0, gFieldKc = 0.1, gFieldAL = 1.0, gFieldGC = 1.0;
float HlCapInv(float y) { if (y <= 0.0) return 0.0; if (y >= 1.0) return 1e6; float y2 = y * y; return y * rsqrt(sqrt(1.0 - y2 * y2)); }
float FieldInsideZ(float h)
{
    if (h <= 0.0) return gFieldZf;
    if (h >= 1.0) return -1e6;
    float x = HlCapInv(h) / max(gFieldAL * gFieldGC, 1e-4);
    return gFieldZf - (sqrt(gFieldKc * gFieldKc + x * x) - gFieldKc);
}
float FieldFarCover() { return FieldPhi((gFieldZf - gFieldM) * rsqrt(max(gFieldW, 1e-4))); }
// h: the point's height as a share of the TYPE's height (a sheet: its outline at every height)
float FieldFarShare(float h, bool sheet)
{
    if (gFieldF < 0.0) return 0.0;
    if (!sheet && h >= 1.0) return 0.0;
    float z = sheet ? gFieldZf : FieldInsideZ(h);
    return FieldPhi((z - gFieldM) * rsqrt(max(gFieldW, 1e-4)));
}
// The pixel's footprint, as a share of the field's smallest feature, from which the far mean begins (the feature spans 8 pixels) and at which it has taken over (4 pixels).
#define FIELD_FAR_FROM 0.125
#define FIELD_FAR_TO 0.25
// The field's spread inside a texel of each mip level (CloudFieldGpu, CloudField.MipSpread): the half width of the field's values about the texel's mean.
#define FIELD_SPREAD_LEVELS 12
float _FieldV[FIELD_SPREAD_LEVELS];
// The living field's G: its residual variance inside a texel of each mip level (WOLKEN-KONZEPT F4: a level's mean m of G is the rank's mean Phi(m / sqrt(1 + w))).
float _FieldW[FIELD_SPREAD_LEVELS];
// And its gradient's variance inside a texel of each level (per km squared, both components; the 7-pixel box's own loss included): the gradient's size over the
// footprint is the root mean square sqrt(|the level's mean|^2 + this) (CloudField.Living.BoxLoss).
float _FieldWG[FIELD_SPREAD_LEVELS];

// A puffy type's cloud from the field, the one code of the layer pass and the cloud shadow (its twin on the CPU, number for number: CloudField.Cloud in CloudField.cs; a change here is a change there,
// judged by the weather player's scene cloud-shadow -shadownoise 3). The cloud is where the field u(x) is below the map's local share f ({u < f} has the map's cover
// whatever the field); its body is CellBody's with the distance to the footprint's edge in m, (f - u) over the gradient of u: a dome of the
// class's aspect over the type's flat base, its top lifted in the clusters' cores (the coarse channel). The field carries every share: the closed cloud layer is the field at a share of 1, its bodies merged
// (until master plan 47.U stage 2 the map's own value was drawn above a share of 0.8, the map's texels as blocks).
// Returns 0 where the map has no share (the density is 0), 1 where it has one: the caller then takes the point's height in the body from the type's outline and asks
// FieldBody (the reach test; it sets the cell read's globals for CellBody). fc: the type's form (TypeForm). uv: the layer map's
// coordinate (not clamped); rm: the layer's mid radius in m; typeHeightM: the type's height in m. The field is read at the mip level of the march's
// spacing (foot): without it the field's 50 to 200 m texels alias into a speckle at distance.
// Where the pixel's footprint (foot, 0: none) nears the field's smallest feature the clouds lie below the pixel: the caller blends by gFieldFar to the clumpy medium of
// ShapeShare with FieldFarShare, the share of the footprint inside the clouds (the field's filtered picture, the middle stage below; the map's share where the footprint spans the whole field). Until 2026-11-26 the map's own value was handed to the threshold there, which drew the map's 7.4 km texels as the clouds (dots and blocks from orbit).
int FieldCloud(int li, float4 fc, int formSlot, float2 uv, float cov, float coverage, float edge, float amount, float foot, float rm, float typeHeightM)
{
    float fShare = CellShare(cov, coverage, edge, amount);
    // THE FIELD CARRIES EVERY SHARE (master plan 47.U stage 2): the closed layer is the field at a share of 1, its clouds merged. Where the map lies above what a full
    // cover needs (the share is 1 from cov + coverage - 1 = half the edge plus half the noise's swing on), the surplus carries on above 1: the field's highest places,
    // the last to close, then lie as deep inside the merged body as the map is above the threshold, and a map well above it leaves no pit at them.
    float fField = fShare + max(cov + coverage - 1.0 - 0.5 * (edge + abs(amount)), 0.0);
    // The far mean takes over while the field's smallest feature (_FieldP.w) shrinks from 8 pixels to 4 (PRUEFPROTOKOLL 355, 356): a cloud of fewer pixels cannot be drawn
    // as a shape by one sample a pixel; drawn so (until 2026-11-26 down to 1.3 pixels) the fields were a speckle from orbit (the owner: too noisy from above).
    gFieldFar = (foot > 0.0 ? saturate((foot - FIELD_FAR_FROM * _FieldP.w) / ((FIELD_FAR_TO - FIELD_FAR_FROM) * _FieldP.w)) : 0.0);
    float lat = (0.5 - uv.y) * 3.14159265;
    float xM = uv.x * 2.0 * 3.14159265 * rm * max(cos(lat), 0.02), yM = lat * rm;
    // A texel is CloudField.TileM / CloudField.Size / z = 100 / z m.
    float lod = foot > 0.0 ? max(log2(foot * fc.z / 100.0), 0.0) : 0.0;
    // the living field (WOLKEN-KONZEPT F4): the two fields at the life clock's phase, blended once a frame (_CloudFieldNow); the rank's mean over the footprint from G's
    // mean and its residual variance there
    // N3: a stretched class along its band's local axis, read about the anchors; N2: carried by the band's wind at the place (two phases); without the carry the
    // layer's drift (_FieldO: zw in m for the anchors, xy in texture coordinates for the global read) and one phase
    // N2: the place carried by its band's wind (FieldCarriedPlace: the pixel's phase; drift 0), or the layer's drift (_FieldO: zw in m for the anchors, xy in texture
    // coordinates for the global read). The read itself is N3's, unchanged: a second read or a loop here cost the dense sky 1.1 ms even unused (PRUEFPROTOKOLL 455).
    float2 pM = float2(xM, yM);
    float4 drift = _FieldO[li * FIELD_FORM_SLOTS + formSlot];
    [branch] if (_CloudFlowP.z > 0.5)
    {
        pM = FieldCarriedPlace(pM, uv, _FieldC2[formSlot].y > 0.5, fc.z);
        drift = 0.0;
    }
    float4 gL;
    [branch] if (_CloudFlowP.x > 0.5 && fc.w > 1.0)
    {
        // N3: a stretched class along its band's local axis, read about the anchors
        float2 ax;
        float st;
        FieldAxis(uv, formSlot, fc.w, ax, st);
        gL = FieldReadAnchored(pM - drift.zw, ax, st, fc.z, lod);
    }
    else
    {
        float along = (pM.x * _FieldP.y + pM.y * _FieldP.z) / fc.w, across = -pM.x * _FieldP.z + pM.y * _FieldP.y;
        float2 pF = float2(along * _FieldP.y - across * _FieldP.z, along * _FieldP.z + across * _FieldP.y) * (fc.z / 102400.0) - drift.xy;
        gL = tex2Dlod(_CloudFieldNow, float4(pF, 0, lod));
    }
    float lodW = min(lod, 10.999);
    int levelW = (int)floor(lodW);
    float resW = lerp(_FieldW[levelW], _FieldW[levelW + 1], lodW - levelW);
    float resG = lerp(_FieldWG[levelW], _FieldWG[levelW + 1], lodW - levelW);
    // the rank's gradient over the footprint (CloudField.LifeAt, the twin; as the 7-pixel box's mean of phi(G) |grad G| was before): the density's mean over G's
    // spread there (phi(m / sqrt(1 + w)) / sqrt(1 + w), w at least the box's own: _FieldL.z) times the gradient's mean size sqrt(|m|^2 + pi / 4 x its spread)
    float inv = rsqrt(1.0 + resW), invD = rsqrt(1.0 + max(resW, _FieldL.z));
    float3 fv = float3(FieldPhi(gL.x * inv), 0.39894228 * invD * exp(-0.5 * gL.x * gL.x * invD * invD) * sqrt(dot(gL.yz, gL.yz) + 0.78539816 * resG), FieldPhi(gL.w));
    float dm = (fField - fv.x) / max(fv.y * fc.z * 0.001, 1e-6);
    float coreF = clamp(0.5 * (cov + coverage - 1.0) + 0.35, 0.15, 0.5) * (1.0 + fc.y * (1.0 - 2.0 * fv.z));
    // a sheet's top is its type's (WOLKEN-KONZEPT F5): it does not grow with the map's surplus
    bool sheet = FormSheet(formSlot);
    // ITEM 3.1, THE HEIGHT LAW (the I1 port; HeightLaw.cs): the top's share eta = c(a(f) g_C e(z_f - G)) of the type's height, a function of G alone at the
    // place, with no floor at any share; it replaces the gradient distance dm, the turret max, the heap's saddle and coreF / topF (the plateau at half height,
    // konzepte/3.md D1). k_c from the field's finest rms gradient x the class's scale x aspect x the type's height / 2; g_C the coarse channel's top gain.
    float zf = NzProbit(min(fShare, 0.998)) + 4.0 * max(fField - 0.998, 0.0);
    float kc = max(_FieldHL.x * fc.z * fc.x * typeHeightM * 0.5, 1e-3);
    float gC = 1.0 + fc.y * (1.0 - 2.0 * FieldPhi(gL.w));
    float aL = HlA(zf, kc, FIELD_MEAN_TOP);
    float dG = zf - gL.x, eL = HlE(dG, kc);
    float etaX = aL * gC * eL;
    float eta = HlCap(etaX);
    // the surface's slope for the depth below it: grad(eta H) = H c'(x) a g_C (d + k_c) / e grad G (G's gradient in 1/m: the channels per km at the class's scale)
    // (outside the outline, d <= 0, eta is 0 and its surface is the base plane: no slope; the formula's e = 0 there gave every outside place the band's half share)
    float slope = dG > 0.0 ? typeHeightM * HlCapD(etaX) * aL * gC * (dG + kc) / max(eL, 1e-4) * length(gL.yz) * fc.z * 0.001 : 0.0;
    gFieldEta = sheet ? 1.0 : eta;
    gFieldSlopeInv = rsqrt(1.0 + slope * slope);
    // the far share's numbers (FieldFarShare): G's mean at the footprint and its residual variance there, the law's at the place
    gFieldM = gL.x;
    gFieldW = resW;
    gFieldZf = zf;
    gFieldKc = kc;
    gFieldAL = aL;
    gFieldGC = gC;
    float topF = sheet ? 1.0 : max(eta, 1e-3);
    float semiH = max(topF * typeHeightM, 1.0), rC = fc.x * semiH;
    // THE FAR VIEW'S MIDDLE STAGE (PRUEFPROTOKOLL 357): the share of the pixel's footprint that lies inside the clouds, {u < f}, is the field's own filtered picture.
    // fv.x is the field's mean over the footprint (the mip level of the footprint); inside it the field is spread about that mean by _FieldV at the level (taken as even
    // over mean +- spread; CloudField.MipSpread, from the field's own variance by level). Spread 0 (the finest level): the step u < f, the clouds' footprint itself;
    // the coarsest levels (mean 0.5, spread 0.5): f, the map's share. Between, the field's clusters and streets stay as a soft cover while they are wider than a pixel, and
    // on the approach the clouds sharpen out of their own blurred picture (the owner: nothing may pop). The body's top and width follow the coarse channel at the
    // same level. Until 2026-11-26 the far share was the map's alone: an even veil with the map's shapes as its borders.
    // Worked out only where the far mean has begun: a near sample (every accepted view) does none of it (PRUEFPROTOKOLL 359).
    gFieldF = fShare > 0.0 ? fField : -1.0;
    gFieldMean = fv.x;
    gFieldSpread = 0.0;
    gFieldG = fv.y * fc.z * 0.001 * rC;
    gFieldTop = topF;
    gFieldRC = rC;
    [branch] if (gFieldFar > 0.0)
    {
        float lodV = min(lod, FIELD_SPREAD_LEVELS - 1.001);
        int level = (int)floor(lodV);
        gFieldSpread = lerp(_FieldV[level], _FieldV[level + 1], lodV - level);
    }
    // No share of the region is cloud: nothing, whatever the field holds there (its lowest places are below any share above 0 only).
    if (fShare <= 0.0) return 0;
    // a sheet keeps its outline ramp (FieldSheetCov: the field's distance from the outline over the body's half width from the core strength, as before the
    // height law: eta's radius goes to 0 at the rim); a cumuliform body is the height law's (FieldBody): outside the outline eta is 0 and the depth below the
    // surface is minus the height, so the band softens the rim there as at every surface
    float rOutline = fc.x * max(clamp(coreF / 0.5, 0.15, 1.0) * typeHeightM, 1.0);
    gFieldXv = 1.0 - clamp(dm / rOutline, -2.0, 1.0);
    gFieldCore = coreF;
    return 1;
}

// The second step after FieldCloud returned 1 (the twin: CloudField.Body): the point's height in the body, hv (the caller's FormHeight at the point's height over
// gFieldTop: the type's outline), and the body's reach. 0: outside the reach (the density is 0); 1: inside, with the cell read's globals set for CellBody.
// Cells only: a sheet (WOLKEN-KONZEPT F5) has no body (FieldSheetCov).
int FieldBody(int li, float hv, float typeHeightM)
{
    float semiH = max(gFieldTop * typeHeightM, 1.0);
    float axis = min(gFieldRC, semiH);
    float swing = _CellE[li].x * axis * (0.5 + 0.5 * _CellE[li].z * (0.37 + 0.137));
    // ITEM 3.1: the depth below the height law's surface, (eta - h) H along its normal (hv = h / eta: the caller's height over the top); the early out kept:
    // a point above the top by more than the bulges' swing reads no noise
    float q = (1.0 - hv) * gFieldTop * typeHeightM * gFieldSlopeInv;
    if (q + swing + 0.5 * CellBand(li) < 0.0) return 0;
    gCellX = 0.0;
    gCellR = gFieldRC / CELL_EDGE_X;
    gCellCore = gFieldCore;
    gCellHv = hv;
    gCellQ = q;
    gCellAxis = axis;
    return 1;
}

// A SHEET's map value after FieldCloud returned 1 (WOLKEN-KONZEPT F5; the twin: CloudField.SheetCov): the field's distance from its outline raises the map value the type's map
// path reads, from the threshold at the outline (cRim: no noise value passes) to the full map (covFull) at the body's semi-axis inside (aspect x the type's height), so the
// sheet's rim is torn by the type's own noise and shaped in height by its own lift, profile and pannus. No geometric body: a lens of the outline drew vertical walls with an
// outline and a dome's cap without one (PRUEFPROTOKOLL 435).
float FieldSheetCov(float cRim, float covFull)
{
    return lerp(cRim, covFull, saturate(1.0 - gFieldXv));
}

#endif
