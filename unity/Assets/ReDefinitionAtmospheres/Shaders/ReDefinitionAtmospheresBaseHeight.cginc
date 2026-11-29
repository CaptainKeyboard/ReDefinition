// The height variation of the cloud layers (package T13): the base and the top of a cloud type move with the place. This file is the
// shader's mirror of src/Atmospheres/Render/Layers/Height (HeightModel.RootWeight, HeightModel.Ragged, LayerGeometry.LocalBaseTop), in
// float. It sits beside the noise include because the bundle project resolves includes only next to the shader; the brief names it
// Include/BaseHeight.cginc. It is included by ReDefinitionAtmospheresLayers.shader after the noise include and after MapUv.
//
// The maps: one RGBA32 slice per layer (R root offset, G top term, B variation), a byte b meaning (b - 128) / 127 of the layer's range in
// m (so 128 is zero). Per layer the ranges and the ragged boundary's numbers come in two uniforms.
#ifndef REDEFINITION_ATMOSPHERES_BASEHEIGHT
#define REDEFINITION_ATMOSPHERES_BASEHEIGHT

UNITY_DECLARE_TEX2DARRAY(_HeightMaps);
float4 _LayerH[4];    // root range m, top range m, variation range m, ragged boundary m (0: off)
float4 _LayerH2[4];   // 1 / ragged scale (1/m), thinnest cloud m (0: the layer has no height variation), ragged seed, maps present (1) or not (0)

// Smooth value noise in [0, 1) at a point in lattice units: the hash of the lattice corners blended trilinearly (HeightModel.ValueNoise).
float HeightValueNoise(float3 p, uint seed)
{
    float3 f0 = floor(p);
    int3 i0 = (int3)f0;
    float3 u = NzFade(p - f0);
    float acc = 0;
    [unroll] for (int k = 0; k < 8; k++)
    {
        int3 o = int3(k & 1, (k >> 1) & 1, (k >> 2) & 1);
        float w = (o.x ? u.x : 1.0 - u.x) * (o.y ? u.y : 1.0 - u.y) * (o.z ? u.z : 1.0 - u.z);
        acc += w * NzUnit(NzHash(i0 + o, seed));
    }
    return acc;
}

// The roughness of the lower boundary, -1 to 1 (HeightModel.Ragged).
float HeightRagged(float3 p, uint seed)
{
    float a = HeightValueNoise(p, seed) * 2.0 - 1.0;
    float b = HeightValueNoise(p * 2.31 + 17.0, seed ^ 0x5bd1e995u) * 2.0 - 1.0;
    return 0.7 * a + 0.3 * b;
}

// The share of a type that is rooted in the surface air (HeightModel.RootWeight).
float HeightRootWeight(float baseShare)
{
    float x = saturate((baseShare - 0.1) / 0.3);
    return 1.0 - x * x * (3.0 - 2.0 * x);
}

// How far below the layer's inner altitude and above its outer altitude a cloud of the layer can reach, in m.
float HeightReachDown(int li) { return _LayerH[li].x + _LayerH[li].z + 2.0 * _LayerH[li].w; }
float HeightReachUp(int li) { return _LayerH[li].x + _LayerH[li].z + _LayerH[li].y + 2.0 * _LayerH[li].w + _LayerH2[li].y; }

// The base and top shares of a type at a point (LayerGeometry.LocalBaseTop): the type table's shares b and tp, the type's erosion, the
// layer's thickness in m, the point relative to the planet's centre.
// uv: the map's uv of the point (MapUv(pc, shiftDeg), unclamped), which the caller has already (one asin and one atan2 less per sample).
// share: the height share of the point in the layer. The function returns false, with lb and lt unset, where the point lies outside the cloud whatever the ragged
// boundary's noise is (COST, E40 grain against TVC: the noise is 16 integer hashes, and most samples of a march lie above the tops or below the bases; the test
// uses the noise's bounds -1 and 1, so a point that passes gets exactly the base and top of before).
bool HeightLocalBaseTop(int li, float3 pc, float2 uv, float b, float tp, float erosion, float thickness, float share, out float lb, out float lt)
{
    lb = 0;
    lt = 0;
    float3 hm = 0;
    if (_LayerH2[li].w > 0.5)
        hm = (UNITY_SAMPLE_TEX2DARRAY_LOD(_HeightMaps, float3(uv, li), 0).rgb - 128.0 / 255.0) * (255.0 / 127.0);
    float root = HeightRootWeight(b);
    float smoothOffset = root * hm.x * _LayerH[li].x + hm.z * _LayerH[li].z;
    float baseOffset = smoothOffset;
    float topOffsetEarly = smoothOffset + root * hm.y * _LayerH[li].y;
    float raggedMost = _LayerH[li].w > 0 ? _LayerH[li].w * abs(erosion / 0.5) : 0.0;
    float lbLeast = b + (smoothOffset - raggedMost) / thickness;
    float liftMost = max(-_LayerA[li].x / thickness - lbLeast, 0.0);
    float ltMost = max(tp + topOffsetEarly / thickness, b + (smoothOffset + raggedMost) / thickness + _LayerH2[li].y / thickness) + liftMost;
    // 1e-4 of the layer's thickness of slack for the rounding of the two ways the same sums are formed.
    // Outside the band every offset can reach: lb and lt hold the band's edges (the march keeps a leap from passing over it, with layers.spanGrowthPerM).
    if (share < lbLeast - 1e-4 || share > ltMost + 1e-4)
    {
        lb = lbLeast;
        lt = ltMost;
        return false;
    }
    if (_LayerH[li].w > 0)
    {
        float k = (_PlanetR + _LayerA[li].x) / max(length(pc), 1.0) * _LayerH2[li].x;
        baseOffset += HeightRagged(pc * k, (uint)_LayerH2[li].z) * _LayerH[li].w * (erosion / 0.5);
    }
    float topOffset = smoothOffset + root * hm.y * _LayerH[li].y;
    lb = b + baseOffset / thickness;
    lt = max(tp + topOffset / thickness, lb + _LayerH2[li].y / thickness);
    // A type whose base the offsets lower below the sea level is lifted as a whole until its base rests on it (LayerGeometry.LocalBaseTop, floorShare).
    float lift = max(-_LayerA[li].x / thickness - lb, 0.0);
    lb += lift;
    lt += lift;
    return true;
}

// ---- M2c: the undulations of the stratiform types (variety undulatus) and master plan 43's top roughness: the slab's thickness at a point. Here since WOLKEN-KONZEPT
// F6 (from the layer pass's LayersCore), so that the layer pass and the cloud shadow read the same slab. They need the noise include's _NoiseOffset and _NoiseAxis and
// the includer's MAXT. ----
float4 _TypeUndulatus[8];   // each type's undulatus depth (CloudTypeDef.UndulatusAmount): layer li's type t at slot li * MAXT + t, four to a vector
float4 _UndulatusP;         // x the frame's switch (cloud.undulatus, 0: off), y the wavelength as a share of the layer's depth, z the top roughness' wavelength share,
                            // w the top roughness' factor (cloud.topRoughScale, 1; 0 for the cost measurement: no read)
float4 _TypeTopRough[8];    // master plan 43: each type's short-wave swing of its top (CloudTypeDef.TopRoughness), the same slots

float TypeUndulatusOf(int li, int type)
{
    int slot = li * MAXT + type;
    return _TypeUndulatus[slot >> 2][slot & 3];
}

float TypeTopRoughOf(int li, int type)
{
    int slot = li * MAXT + type;
    return _TypeTopRough[slot >> 2][slot & 3];
}

// Master plan 43, the form from above: the thickness factor of the top's short waves (WMO, stratus from an aircraft: "undulations (usually of short wavelengths)"), a
// two-octave value noise (HeightRagged, -1 to 1) with features of _UndulatusP.z of the layer's depth, moving with the layer's offset; amount the share the thickness swings by.
float TopRoughFactor(int li, float3 pc, float amount, float depthM)
{
    float len = max(_UndulatusP.z * depthM, 1.0);
    return max(1.0 + amount * HeightRagged((pc + _NoiseOffset[li].xyz) / len, (uint)_NoiseOffset[li].w + 9173u), 0.0);
}

// The thickness factor of the undulations at a point: long waves across the level's wind (_NoiseAxis, the layer's wind; the waves move with the layer's offset like
// its pattern), their crests bent by a value noise of twice their wavelength so that no crest is a straight line; amount the share the thickness swings by.
float UndulatusFactor(int li, float3 pc, float amount, float depthM)
{
    float len = max(_UndulatusP.y * depthM, 1.0);
    float3 q = pc + _NoiseOffset[li].xyz;
    float bend = HeightValueNoise(q / (2.0 * len), (uint)_NoiseOffset[li].w + 7019u);
    float phase = dot(q, _NoiseAxis[li].xyz) / len + 1.5 * bend;
    return max(1.0 + amount * sin(6.2831853 * phase), 0.0);
}

#endif
