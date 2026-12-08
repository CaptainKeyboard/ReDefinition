// F4's minimal march (S0 package P05; P4-v4 2.0, R4, R11-R13, "Step allocator and the entry regime", 3.1 (a), 3.3 P1, WP1/WP3 cut to
// S0's poses; DECISIONS D2, D3, D3-P02, D4, D12; INTEGRATION C1, C22, C23). ONE march at the internal resolution, ONE integrator state per
// pixel (P02's CoverageMarchStep), the field of variant (i) (P04's FieldQueryProcedural + P04c's CloudSitesListSample), in the
// BODY-CENTRED frame (origin body centre, body-fixed axes, metres). Every camera (flight, map view, tracking station) uses this code: the
// host converts the scaled-space pose x 6000 in double before it fills the constants (R4).
//
// Since 12-05 (FS1) this file is P05's FIELD PART only: the geometry is CloudMarchCore.cginc, the loop CloudMarchLoop.cginc (shared with
// FS1's density field, CloudDensityField.cginc); the loop gained D3-P05's floor cap (MarchFloor) and two hooks that P05 leaves at their
// defaults (flat J, no empty-space skipping).
//
// NOT in P05 (named so nobody mistakes the stand-ins for the plan's parts): light (P06: CloudLight before Step(), nodes 0 / 0.5 / 1.5 / 3,
// the entry regime's piecewise-linear J integral; here a FLAT STAND-IN J, constant RGB, so the node integral equals the constant), media
// (fog / precipitation: CoverageMediaNone), per-step aerial perspective (P33), IC-6 and tau_px50 / S_px50 (P29), the L-tile read, the
// upscaler helpers (I5-1 / I5-2, step 6). The field is P03's PAINTED STUB I1 ("stub"); its local chart (MarchStubChart) is P03's frame
// and is replaced with the generator's cubed sphere (P17 / P20).
//
// Precision (P4-v4 "Floating origin and precision"): the camera position o arrives as two floats (hi + lo, split in double on the CPU);
// c = |o|^2 - r^2 of every sphere comes from the CPU in double; ray / sphere by the perpendicular form disc = r^2 - |o - b d|^2 (Haines et
// al., Ray Tracing Gems 2019, ch. 7) with the stable root pair t1 = q, t2 = c / q; the sample altitude from c_R + t (2 b + t) (no |p| of a
// 6e5 m vector minus R); the chart from camera-to-place offsets computed in double. Sample points stay camera-relative floats.
//
// CPU twins: src/Atmospheres/CloudRender/ (MarchFrame: constants and the shell intersection in float and double; StepAllocator: the
// opacity bound and the step rule; MotionVectorRule: D12's per-pixel vector choice and the reprojection). Tests:
// tests/ReDefinition.Tests/Atmospheres/CloudRender/MarchTests.cs.

#ifndef REDEFINITION_CLOUD_MARCH_INCLUDED
#define REDEFINITION_CLOUD_MARCH_INCLUDED

#include "CloudMarchCore.cginc"
#include "FieldQueryProcedural.cginc"
#include "CloudSites.cginc"

float4 _MarchSites;       // xy 0, z site spacing (m), w 0
float4 _MarchSiteGrid;    // the site lists' grid (SiteListLayout.Grid)

StructuredBuffer<CloudSiteEntry> _SiteEntries;
ByteAddressBuffer _SiteHeads;

// P03's local chart of the stub = StubPlace.ToLocal (equirectangular about the place): x = R cos(lat0) atan2(p.E, p.A), y = R (atan2(p.P,
// sqrt(p.A^2 + p.E^2)) - lat0), z = altitude; p.axis = dot(o, axis) (double) + t dot(d, axis). CloudSitesAtan2 (accurate, P04c), not the
// intrinsic. Twin: MarchConstants.StubChart; reference PlaceFrame.Chart (MarchTests).
float3 MarchStubChart(float t, float3 d, float b)
{
    float e = _MarchPlaceE.w + t * dot(d, _MarchPlaceE.xyz);
    float a = _MarchPlaceA.w + t * dot(d, _MarchPlaceA.xyz);
    float pz = _MarchPlaceP.w + t * dot(d, _MarchPlaceP.xyz);
    return float3(_MarchPlaceLat.y * CloudSitesAtan2(e, a), _MarchPlaceLat.z * (CloudSitesAtan2(pz, sqrt(a * a + e * e)) - _MarchPlaceLat.x),
        MarchAltitude(t, b));
}

// ---------------------------------------------------------------- the I2 sample of the stub (variant (i))

CoverageSample MarchQuery(float t, float3 d, float b, float delta, out bool any)
{
    float3 p = MarchStubChart(t, d, b);
    float wF = MarchFootprint(t);
    // the ray direction in the chart's frame (for L_par and the site chord): local east / north / up components.
    float3 v = float3(dot(d, _MarchPlaceE.xyz), dot(d, _MarchPlaceN.xyz), dot(d, _MarchPlaceU.xyz));
    FqResult q = FieldQueryProcedural(p, wF, delta, v);
    float4 site = 0.0;
    if (_MarchMeasure.x < 0.5 && ((q.count > 0 && q.p0.kind == FQ_KIND_SITES) || (q.count > 1 && q.p1.kind == FQ_KIND_SITES)))
        site = CloudSitesListSample(_SiteEntries, _SiteHeads, _MarchSiteGrid, _MarchSites.z, p, wF, v);
    float4 s = FieldQueryCombine(q, site.x, site.w);
    CoverageSample x;
    x.cVol = s.x;
    x.k = s.y;
    x.r = s.z;
    x.lPar = max(s.w, COVERAGE_MARCH_TINY_LENGTH);
    x.omega0 = _MarchLight.w;
    any = s.x > 0.0;
    return x;
}

// ---------------------------------------------------------------- the march (shared loop; P05 keeps the flat J and no skipping)

#include "CloudMarchLoop.cginc"

#endif // REDEFINITION_CLOUD_MARCH_INCLUDED
