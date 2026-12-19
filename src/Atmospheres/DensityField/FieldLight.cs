using System;

namespace ReDefinition.Atmospheres.DensityField
{
    // FIELD LIGHT: CPU twin of CloudFieldLight.cginc (FieldLightJAt, FieldSunTau, FieldNearLength, FieldNearTau). The product light:
    // Eddington two-stream (D-LIGHT-2/3); EX extensions pending (P06-EX-REPORT).
    //
    // WHERE: J is evaluated only at samples with density > 0 (the march's MarchApply returns before MARCH_J when the query reports no
    //   cloud; Schneider 2017, Nubis, "light only at non-zero density", PDF p. 97). Lit() is the twin of that gate; the GPU gate itself is
    //   checked by the scene's light probe (LightProbe kernel), not here.
    // THE LIGHT DIRECTION l: the sun while it is above the horizon (sun.z > 0), else straight up (the sun term is then dropped and the
    //   depths below are the vertical ones the sky needs). mu0 = max(l.z, MinMu): ONE floor for the paths and the sources.
    // THE SUN'S OPTICAL DEPTH tau_s from the sample along l to the light volume's top z_top, and the CHORD tau_c (the optical depth of the
    //   line through the sample along l) by ONE estimator over the whole view (SunTau; S0-PLAN FS8 (1)):
    //   the cascaded light volume (FieldLightVolume: 6 cascades of 19.5 m .. 20 km voxels about the camera) read at ONE point q (one fetch,
    //     two in a cascade's fade band) at the level lambda(q, w_F); up(q), down(q) its optical depths up and down along l;
    //   NEAR TAP over Ln = NearVoxels x the voxel of the level at the sample, faded out from w_F = voxel / 2 to w_F = voxel (no near tap where
    //     the footprint >= the voxel), clamped to the path; q = p + l Ln. At c0 (Ln <= 12 m) ONE point query of the density entry point at
    //     p + l Ln / 2 at w_F, FS9 (3) COVER-AWARE: tau_near = (1 - beta) c k Ln - ln((1 - beta c) + beta c exp(-k Ln)), beta = FarWeight(w_F)
    //     (NearTau; FS8: c_vol k Ln). FS12 (1): beyond c0 TapPoints (3) point queries at w_F along the excess path (TapCount / TapOffsetM), each
    //     over Ln / 3 in 12 m segments of the c0 law (NearTauSegments), summed (FS11's one box tap, TapFootprintM / TapBeta / TapStepVM, is kept
    //     here only for the FS11-state pictures of the explores; the GPU has no twin of it any more). The GPU queries the points at the march
    //     loop's one query site (FS9 (5c)), one per iteration, with the same arithmetic;
    //   tau_s = tau_near + up(q), tau_c = up(q) + down(q): far away the footprint MEAN optical depths of the cascade (FS8 coordinator
    //     decision 2026-12-06: the far light = the plain cascade mean; the fill resolves the vertical structure at every cascade,
    //     FieldLightVolume.FillSlices). Replaced: the far part's own path through the dome's ellipsoid at k (orbit Cu x1.28, Sc x1.48) and
    //     the in-cloud depth as the footprint mean over the sample's cover (Cu x1.38, Sc x0.77: the share at the sample's height inflates
    //     tau near the tops).
    //   The removed FS7 forms: the single 2.5 km window with its fade edge, the three cheap taps outside it, the chord below the sample at
    //   the footprint mean extinction (FS7-CHECK 2, 3d, 3e).
    // J per unit sigma_s of cloud material (E the sun's irradiance on a plane facing it, A the sky radiance as the ambient colour):
    //   J = E [ P(cos theta) e^(-tau_s) + D_sun ] + A D_sky,      P = HG(g0)
    //   the single scattering of the sun's beam, and the multiple scattering of ONE model: the conservative Eddington two-stream solution
    //   of a plane slab of optical depth T = tau_c mu0 lit at its top, at the depth t = tau_s mu0 below the lit side (D_sun: collimated
    //   sun, D_sky: a uniform sky of radiance 1 on the top, no ground); the source toward the viewer is the Eddington radiance
    //   (F+ + F-) / (2 pi) + 3 g (F+ - F-) m / (4 pi), m the up-cosine of the light's way to the camera, clamped at 0.
    //   A cloud of small optical size (T -> 0) has F+, F- -> 0: no diffuse source; a thick one approaches the semi-infinite slab.
    // CONSTANTS: g0 = 0.85 (G; FS14 (c): liquid droplets about 0.85; FS7-FS13 used 0.8, RDR2 2019 slide 31 in FIELD-CLOUDS-RESEARCH); the Eddington coefficients gamma1 = gamma2 = 3 (1 - g) / 4, gamma3 = (2 - 3 g mu0) / 4 (the conservative
    //   Eddington row, written out in .local/work/light-ref/two_stream_check.py; the closed form checked against a numerical solution of
    //   the same two-stream equations in FieldLightTests.TheStreamsSolveTheTwoStreamEquations). No fitted constant.
    // CHECKS: FieldLightTests.TheSlabMeetsAPhotonWalkWithTheSamePhase (flux within 1.5x at optical depths 0.3 .. 30); the 3D comparison
    //   against the photon traces of .local/work/von-null/light/lt2 is in the FS7 findings register (LIGHT F1);
    //   FieldLightTests.TheFarBrightnessMeetsTheFineReferenceAtOrbit (the far estimator vs fine sub-rays with the fine light). Known limits:
    //   no forward peak in the multiple scattering (too dark looking into the sun), no sideways leak out of small clouds (sparse thin
    //   cumulus too bright), no back lobe in the phase; far away the light sees the footprint mean, not the clouds' in-cloud depth
    //   (orbit, 2026-12-06: Cu x0.889, Sc x1.000 of the fine reference; Cu open against the 10 % bar).
    internal static class FieldLight
    {
        // The near tap's length in voxels of the read's level: FS7's 12 m at the 19.53 m voxel (FieldLightTests.ExploreNearTaps: the error
        // against a 1 m reference by tap count and length).
        // FS13 (1): in voxels, so the tap's length (NearVoxels x VoxelM0, 12 m at FS12's voxel) follows the voxel's scale rule.
        internal const float NearVoxels = 12f / FieldLightVolume.VoxelDesignM;
        // The phase's g (see above) and J's reuse distance along the ray (m; the march reuses J within max(ReuseM, 2 w_F)). FS13 (1): ReuseM
        // follows the voxel's scale rule (4 m at FS12's voxel; host _FsLightReuse.x).
        // FS14 (c): 0.85 (liquid droplets, the value this comment named since FS7; FS14-REPORT: the far Cu BRF against the photon trace at
        // g 0.85 (light_truth4), 0.37 per covered pixel); the host passes it to the shader (_FsPhase.x)
        internal const float G = 0.85f;
        internal static readonly float ReuseM = 4f * FieldLightVolume.VoxelM0 / FieldLightVolume.VoxelDesignM;
        // The longest light path (m) and the one floor of mu0 (paths and sources): at mu0 = MinMu the path over the shell's ~250 m is ~25 km,
        // so MaxPathM bounds it.
        internal const float MaxPathM = 20000f, MinMu = 0.01f;

        // The march's light gate (MarchApply: `if (!any) return;` before MARCH_J, any = c_vol > 0).
        internal static bool Lit(float cVol)
        {
            return cVol > 0f;
        }

        internal static bool SunUp(float sunZ)
        {
            return sunZ > 0f;
        }

        // The light direction l: the sun above the horizon, else straight up.
        internal static void Direction(float sx, float sy, float sz, out float lx, out float ly, out float lz)
        {
            if (SunUp(sz))
            {
                lx = sx;
                ly = sy;
                lz = sz;
            }
            else
            {
                lx = 0f;
                ly = 0f;
                lz = 1f;
            }
        }

        internal static float Mu0(float lz)
        {
            return Math.Max(lz, MinMu);
        }

        // GF2 THE SUN PER PLACE (twin CloudFieldLight.cginc FieldPlaceOf / FieldToLocal / FieldSunAt; global-feed DESIGN 2.3): a direction
        // (e, n, u) in the chart's place frame turned into the local frame at chart point (x, y) of a chart with latitude lat0 (rad), R cos lat0
        // and R (the GPU's _MarchPlaceLat): longitude x / (R cos lat0) from the chart's meridian, latitude lat0 + y / R; through the chart's
        // base a_A = cos(lat0) u - sin(lat0) n, a_P = sin(lat0) u + cos(lat0) n, q = cos(lon) a_A + sin(lon) e. Float like the GPU.
        internal static void ToLocalAt(float e, float n, float u, float lat0, float rCos0, float r, float x, float y, out float le, out float ln, out float lu)
        {
            float s0 = (float)Math.Sin(lat0), c0 = (float)Math.Cos(lat0);
            double lon = x / Math.Max(rCos0, 1f), lat = lat0 + y / Math.Max(r, 1f);
            float sl = (float)Math.Sin(lon), cl = (float)Math.Cos(lon), sp = (float)Math.Sin(lat), cp = (float)Math.Cos(lat);
            float aA = c0 * u - s0 * n, aP = s0 * u + c0 * n;
            float q = cl * aA + sl * e;
            le = cl * e - sl * aA;
            ln = cp * aP - sp * q;
            lu = cp * q + sp * aP;
        }

        // The sky's gate per place (twin FieldSkyGate; the host's stand-in SkyFactor before GF2): 0 below -5.7 deg sun elevation (sin -0.1),
        // 1 above +5.7 deg, a smoothstep in sin(elevation) between (no kink), so the clouds do not glow at night.
        internal static float SkyGate(float sunUp)
        {
            float x = Math.Max(0f, Math.Min(1f, (sunUp + 0.1f) / 0.2f));
            return x * x * (3f - 2f * x);
        }

        // GF2 fix THE SUN'S VISIBILITY AT A SAMPLE (twin CloudFieldLight.cginc FieldSunVisible; k20 20261218-235535 and GF2-BATCH-CODE-CHECK
        // fix 4): the planet's shadow, not the sample's horizontal plane. The sun's centre stays above the limb seen from height h over the
        // sphere of radius r while sunUp > -sin(dip), sin(dip) = sqrt(1 - (r / (r + h))^2); the star's disc of angular radius alpha
        // (sinAlpha: the game's star radius / its distance) sets in linearly over sunUp + sin(dip) in [-sin alpha, +sin alpha]; sinAlpha 0: a
        // step.
        internal static float SunVisible(float sunUp, float hM, float radiusM, float sinAlpha)
        {
            float k = radiusM / (radiusM + Math.Max(hM, 0f));
            float e = sunUp + (float)Math.Sqrt(Math.Max(0f, Math.Min(1f, 1f - k * k)));
            if (!(sinAlpha > 0f)) return e > 0f ? 1f : 0f;
            return Math.Max(0f, Math.Min(1f, e / (2f * sinAlpha) + 0.5f));
        }

        // The path from z along l to zTop (up) or to zBase (down), at least 0.
        internal static float PathUpM(float zTopM, float zM, float lz)
        {
            return Math.Max(0f, Math.Min((zTopM - zM) / Mu0(lz), MaxPathM));
        }

        internal static float PathDownM(float zBaseM, float zM, float lz)
        {
            return Math.Max(0f, Math.Min((zM - zBaseM) / Mu0(lz), MaxPathM));
        }

        internal static float Phase(float cosTheta, float g = G)
        {
            return StandInLight.HenyeyGreenstein(cosTheta, g);
        }

        // ---------------------------------------------------------------- the two-stream sources

        // The conservative Eddington streams (F+ up, F- down) at the depth t of a slab of depth T lit at its top by a collimated beam at the
        // cosine mu0, per unit of the beam's irradiance on a plane facing it (the direct beam itself excluded).
        internal static void StreamsSun(float t, float T, float mu0, float g, out float fp, out float fm)
        {
            double gam = 0.75 * (1.0 - g), a = 0.25 * (2.0 - 3.0 * g * mu0), k = gam * mu0 - a;
            double c = -mu0 * ((1.0 + k) - k * Math.Exp(-T / mu0)) / (1.0 + gam * T);
            double e = Math.Exp(-Math.Min(t, T) / mu0), tt = Math.Min(t, T);
            double p = gam * c * tt - mu0 * k * e + c + mu0 * (1.0 + k);
            fp = (float)p;
            fm = (float)(p - (mu0 * e + c));
        }

        // The same under a uniform sky on the top, per unit of the sky's flux through the top (pi L_sky).
        internal static void StreamsSky(float t, float T, float g, out float fp, out float fm)
        {
            float gam = 0.75f * (1f - g), tt = Math.Min(t, T), d = 1f + gam * T;
            fp = gam * (T - tt) / d;
            fm = (1f + gam * (T - tt)) / d;
        }

        // The Eddington radiance toward the camera from the streams, m the up-cosine of the light's way to the camera; at least 0.
        internal static float Eddington(float fp, float fm, float m, float g)
        {
            return Math.Max(0f, (fp + fm) / (2f * (float)Math.PI) + 3f * g * (fp - fm) * m / (4f * (float)Math.PI));
        }

        // The sun's part of J per unit E: the single scattering of the beam and the Eddington source at t = tau_s mu0 in T = tau_c mu0.
        internal static float SunSource(float cosTheta, float tauS, float tauC, float mu0, float m, float g = G)
        {
            float t = tauS * mu0, T = Math.Max(tauC * mu0, t), fp, fm;
            StreamsSun(t, T, mu0, g, out fp, out fm);
            return Phase(cosTheta, g) * (float)Math.Exp(-tauS) + Eddington(fp, fm, m, g);
        }

        // The sky's part of J per unit sky radiance.
        internal static float SkySource(float tauS, float tauC, float mu0, float m, float g = G)
        {
            float t = tauS * mu0, T = Math.Max(tauC * mu0, t), fp, fm;
            StreamsSky(t, T, g, out fp, out fm);
            return (float)Math.PI * Eddington(fp, fm, m, g);
        }

        // J's two parts at a sample (per unit E and per unit sky radiance): cosTheta = dot(view ray, sun), m = -(view ray).z, sunZ the sun's
        // up component (the sun part is 0 below the horizon).
        internal static void Sources(float cosTheta, float tauS, float tauC, float lz, float sunZ, float m, out float sun, out float sky)
        {
            float mu0 = Mu0(lz);
            sun = SunUp(sunZ) ? SunSource(cosTheta, tauS, tauC, mu0, m) : 0f;
            sky = SkySource(tauS, tauC, mu0, m);
        }

        // ---------------------------------------------------------------- the optical depths

        // Mean extinction (1/m) of the field at a chart point for a footprint w (the density entry point, a black box for the light).
        internal delegate float Extinction(float x, float y, float z, float w);

        // The light's query of the entry point (twin of CloudFieldLight.cginc FieldLightExt): c_vol k at the point for a HORIZONTAL footprint
        // w, step 0, ray direction straight up. The light's footprints are horizontal areas (a voxel of a cascade, the sample's footprint at
        // the near tap), not a pixel disc across a ray: with the sun as the ray direction the entry point added the disc's vertical extent
        // w |l_xy| to the dome's vertical band (bvDome = max(bv, w hz)), the far share became the mean over a slab of that height, and a
        // layer thinner than w |l_xy| lost column mass about as 1 / w (FS8 run 2026-12-06: the 20 km cascade c5 held no texel with tau >
        // 0.1; LightGateCascadeExplore). With the vertical direction the vertical extent is the surface band only (hz = 0, stepV = 0).
        internal static Extinction FieldExtinction(DensityFieldSlice f)
        {
            Cover cover = FieldCover(f);
            return (x, y, z, w) =>
            {
                float k, beta;
                float c = cover(x, y, z, w, 0f, out k, out beta);
                return c * k;
            };
        }

        // The cover c_vol (returned), the in-cloud extinction k (1/m) and the far weight beta (the AREA part of c) of the field at a chart
        // point for a footprint w (the near tap's query); stepV: the vertical extent the query stands for (FS11 review: the tap's ln l_z, the
        // far share's slab mean over it; 0 = the band only; FS12's point taps use 0).
        internal delegate float Cover(float x, float y, float z, float w, float stepV, out float k, out float beta);

        // The light's query as (cover, in-cloud extinction) (twin of CloudFieldLight.cginc FieldLightCK / FieldLightCKOf): the same query as
        // FieldExtinction; (0, 0) where c k is NaN (the GPU's guard). beta: DensityFieldSlice.FarWeight at w on the first genus's footprint
        // texel (twin FieldLightBeta: the dome's own near / far blend weight of the Cu genus; one weight for the combined query).
        internal static Cover FieldCover(DensityFieldSlice f)
        {
            return (float x, float y, float z, float w, float stepV, out float k, out float beta) =>
            {
                float clear;
                // the ray straight up: delta = stepV is the query's vertical extent
                ReDefinition.Atmospheres.MarchLibrary.CoverageSample s = f.Sample(x, y, z, w, stepV, 0f, 0f, 1f, 0f, out clear);
                beta = DensityFieldSlice.FarWeight(w, f.Foot.TexelM / f.Types[0].FootScale);
                float e = s.CVol * s.K;
                if (e != e)
                {
                    k = 0f;
                    return 0f;
                }
                k = s.K;
                return s.CVol;
            };
        }

        // A cover query for a plain extinction (tests with a synthetic medium): the whole footprint is cloud of that extinction (c = 1, beta 0).
        internal static Cover Solid(Extinction ext)
        {
            return (float x, float y, float z, float w, float stepV, out float k, out float beta) =>
            {
                k = ext(x, y, z, w);
                beta = 0f;
                return 1f;
            };
        }

        // THE NEAR TAP'S OPTICAL DEPTH (twin CloudFieldLight.cginc FieldNearTau). FS9 (3), phase B (coordinator 12-07): the dome's c is an AREA
        // share of the footprint only in its far part (weight beta); its near part is mostly the translucent rim's DENSITY ramp. So the area
        // part c_a = beta c takes the march's coverage law (1 - c_a) + c_a exp(-k ln) (a share c_a of the footprint is cloud of in-cloud
        // extinction k, the rest clear), the near part (1 - beta) c the FS8 mean extinction:
        //   T = exp(-(1 - beta) c k ln) ((1 - c_a) + c_a exp(-k ln)),  tau = -ln T.
        // beta = 0: c k ln (FS8); beta = 1: the coverage law (phase A). FS9-CAUSE-FAR C4; FS9-REPORT 4 (the phase-A finding).
        internal static float NearTau(float c, float k, float ln, float beta)
        {
            float cc = Math.Max(0f, Math.Min(1f, c)), b = Math.Max(0f, Math.Min(1f, beta)), kk = Math.Max(k, 0f);
            float ca = b * cc;
            float t = (1f - ca) + ca * (float)Math.Exp(-kk * ln);
            return (1f - b) * cc * kk * ln - (float)Math.Log(Math.Max(t, 1e-30f));
        }

        // FS12 (1) ONE TAP POINT'S OPTICAL DEPTH IN SEGMENTS OF THE c0 TAP (twin CloudFieldLight.cginc FieldNearTauSegments): the point
        // stands for len metres of the path, counted as len / s segments of s = min(ln, Ln0) (ln the whole tap, Ln0 = 12 m the c0 tap's
        // length), each with the c0 law at the pixel's own far weight beta = FarWeight(w_F): tau = (1 - beta) c k len - (len / s)
        // ln((1 - beta c) + beta c exp(-k s)). One point with len = ln <= Ln0 (c0): NearTau exactly (FS10's near look); n points at the same
        // place with len = ln / n sum to it too (the c0 -> c1 transition is continuous). It is the fine reference's law (16 point taps at w_F
        // every 12 m, Fs12Explore.TauNearFine).
        internal static float NearTauSegments(float c, float k, float len, float ln, float beta)
        {
            float s = Math.Min(ln, NearVoxels * FieldLightVolume.VoxelM0);
            if (!(s > 0f) || !(len > 0f)) return 0f;
            float cc = Math.Max(0f, Math.Min(1f, c)), b = Math.Max(0f, Math.Min(1f, beta)), kk = Math.Max(k, 0f);
            float ca = b * cc;
            float t = (1f - ca) + ca * (float)Math.Exp(-kk * s);
            return (1f - b) * cc * kk * len - len / s * (float)Math.Log(Math.Max(t, 1e-30f));
        }

        // The near tap's length at a sample (twin CloudFieldLight.cginc FieldNearLength): NearVoxels x the voxel of the level, faded out from
        // w_F = voxel / 2 to w_F = voxel, clamped to the path up; 0 = no tap.
        internal static float NearLength(FieldLightVolume v, float x, float y, float z, float wF)
        {
            float path = PathUpM(v.TopRealM(x, y), z, v.LightZ);   // S0 P17: the volume's top above (x, y)
            float vox = FieldLightVolume.VoxelAt(v.Level(x, y, wF));
            return Math.Min(NearVoxels * vox * Math.Max(0f, Math.Min(1f, 2f - 2f * wF / vox)), path);
        }

        // FS11 (b) the near tap's footprint: max(w_F, (ln - Ln0) / 2), Ln0 = NearVoxels VoxelM0 = 12 m, the finest cascade's tap. The c0 tap
        // keeps the pixel footprint (FS6's measured near correction, the billow-scale self-shadow, lit-sample |dT| 0.031; FS11's CPU near
        // pictures at max(w_F, ln / 2) lost that shading detail); a longer tap (48 m at c1, 192 m at c2: the horizon) stands for its excess
        // length as a box ((ln - Ln0) / 2 ~ ln / 2, the fill's rule) instead of one point (FS11-REPORT 1 (b)). Continuous in ln. FS11 STATE
        // ONLY (the explores' before pictures); no GPU twin since FS12 (1).
        internal static float TapFootprintM(float wF, float ln)
        {
            return Math.Max(wF, 0.5f * (ln - NearVoxels * FieldLightVolume.VoxelM0));
        }

        // FS11 (b) review fix (FS11-CODE-REVIEW 2, defects A and B): the tap law's far weight beta_tap = FarWeight(w_F) w_F / w_tap: the
        // coverage (area) law only for the pixel's own footprint share of the tap's box, the box excess by the mean extinction c k ln (no cap
        // -ln(1 - c) on the tap's optical depth: a box c < 1 at ONE height leaked light under decks and Cu undersides). w_tap = w_F (c0):
        // FS10's law. FS11 STATE ONLY (the explores' before pictures); no GPU twin since FS12 (1).
        internal static float TapBeta(float betaWF, float wF, float wTap)
        {
            return betaWF * wF / Math.Max(wTap, 1e-6f);
        }

        // The near tap's vertical extent (m): the height range of the path's excess over Ln0 = 12 m, (ln - Ln0) |l_z| (as the box,
        // TapFootprintM: the c0 tap stays FS10's point query; the query's footprint max(w, delta / 4) stays w_tap because (ln - Ln0) / 2 >=
        // (ln - Ln0) |l_z| / 4). FS11 STATE ONLY (the explores' before pictures); no GPU twin since FS12 (1).
        internal static float TapStepVM(float ln, float lz)
        {
            return Math.Max(ln - NearVoxels * FieldLightVolume.VoxelM0, 0f) * Math.Abs(lz);
        }

        // FS12 (1) the near tap's point count: 1 for ln <= Ln0 (c0), TapPoints beyond; point i's distance along l: FS13 B1 the whole-path
        // strata (i + xi) ln / n (TapOffsetM), xi the pixel's jitter (1/2 without). GPU twin CloudFieldLight.cginc FieldTapCount /
        // FieldTapOffset.
        // FS13 (5): static for the CPU measurement of fewer points (the GPU's FS_TAP_POINTS is its twin; the host logs both)
        internal static int TapPoints = 3;

        // FS14 (d) THE LEVER "fewer taps beyond c1": TapPointsFar points where ln > TapC1Factor Ln0 (c2 and coarser: the cascades' x4 voxel
        // step, 1 % margin; GPU FS_TAP_POINTS_FAR / FS_TAP_C1_FACTOR). Static for the CPU before pictures (3 = the FS13 law).
        internal static int TapPointsFar = 2;
        internal const float TapC1Factor = 4.04f;

        internal static int TapCount(float ln)
        {
            float ln0 = NearVoxels * FieldLightVolume.VoxelM0;
            return ln > TapC1Factor * ln0 ? TapPointsFar : (ln > ln0 ? TapPoints : 1);
        }

        internal static float TapOffsetM(float ln, int i, int n)
        {
            return TapOffsetM(ln, i, n, 0.5f);
        }

        // FS13 (5) STRATIFIED TAP JITTER: point i at ln / 2 + (i + xi - n / 2) (ln - Ln0) / n, xi in [0, 1) the pixel's tap jitter (xi = 1/2: the
        // FS12 points). Each point stays in its own n-th of the excess path; over the frames (the STBN slice per frame, TapXi) the points sweep
        // the whole path, so the temporal mean is the stratified integral of the path and no fixed set of three point shadows stays per pixel.
        // FS13 B1 (code review): stratified over the WHOLE path, s_i = (i + xi) ln / n, c0 included (n = 1: one point jittered over [0, ln]).
        // FS12's points at ln / 2 + (i - (n - 1) / 2) (ln - Ln0) / n never read the first and last Ln0 / 2 of the path while each counted
        // ln / n (the rim next to the sample got no weight, the interior too much: J too dark at W-v). xi = 1/2 (no jitter): the strata's
        // centres; the c0 point stays at ln / 2.
        internal static float TapOffsetM(float ln, int i, int n, float xi)
        {
            return (i + xi) * ln / n;
        }

        // The tap jitter of the pixel being marched (FieldRayMarch.Pixel sets frac(xi + 1/2) of the pixel's STBN value when TapJitterOn; GPU
        // g_fsTapXi); 1/2 = no jitter. Single-threaded CPU renders only.
        internal static float TapXi = 0.5f;
        // MEASUREMENT (FS13 (5) cost): the near tap's point queries made by SunTau (CPU renders; never reset by the product)
        internal static long TapQueries;
        // FS13 (5): on in the product (ExploreTaps at W-v 3.5: the 16-frame mean's speckle and |dJ| against the fine light fall at the same
        // tap count; 2 jittered points were measured too and miss the 5 % bar against the fine reference further)
        internal static bool TapJitterOn = true;

        // FS13 (b) THE IN-CLOUD CHORD (code review (b); twin CloudFieldLight.cginc FieldSunTau): the volume's column optical depth is the
        // footprint MEAN (clear parts included); the Eddington source's T is the cloud's own, so tau_c = (up + down) / max(union cover,
        // UnionEps), the union the column's stored cover (never the share at the sample's height: FS8's x1.38 inflation). A stored triple
        // without the third channel counts as union 1 (FS12's tau_c).
        internal const float UnionEps = 0.05f;

        internal static float InCloudChord(float tau, float union)
        {
            return tau / Math.Max(union, UnionEps);
        }

        // The far weight's scale of the field's light queries (FieldCover's beta: the first genus's footprint texel on the body).
        internal static float CoverScaleM(DensityFieldSlice f)
        {
            return f.Foot.TexelM / f.Types[0].FootScale;
        }

        // tau_s and tau_c at a sample (see above); taps the entry point's calls (0 / 1), fetches the volume's cascade reads (1 / 2, 0 outside
        // every cascade), level lambda at q. cover: the near tap's query (FieldCover).
        // farScaleM: the first genus's footprint texel on the body (Foot.TexelM / FootScale_0, CoverScaleM), the scale of the far weight at
        // w_F; <= 0 takes the cover's own beta (synthetic covers: Solid, beta 0).
        internal static float SunTau(FieldLightVolume v, Func<int, int, int, int, float[]> stored, Cover cover, float x, float y, float z,
            float wF, float farScaleM, out float tauC, out int taps, out int fetches, out float level)
        {
            float lx = v.LightX, ly = v.LightY, lz = v.LightZ;
            float ln = NearLength(v, x, y, z, wF);
            taps = 0;
            float tauN = 0f;
            if (ln > 0f)
            {
                // FS12 (1) THE NEAR TAP AS POINT TAPS ALONG THE PATH (TapCount, TapOffsetM): n = 1 at c0 (ln <= 12 m: the FS10 point tap at
                // ln / 2), n = TapPoints (3) for c1 / c2 taps, each a query at the PIXEL footprint w_F with the field's own blend (no box, no
                // slab) and its own optical depth over ln / n by the segment law (NearTauSegments), summed: the structure of the fine reference
                // (16 point taps at w_F) with 3 points. FS11's one box tap (w_tap 18 - 90 m) read the far rule there, a section share without
                // relief: every tap shadow a vertical prism, fanning toward the nadir in perspective (the fan streaks); FS12's first fix (the box
                // read on the near dome, beta_tap) inflated the box c (the near rule beyond half a footprint texel, DensityFieldSlice :1469-1472)
                // and darkened the c1 / c2 rows by 10 / 25 % with an edge between them (FS12-CODE-REVIEW 1a). FS12-REPORT 8.
                int n = TapCount(ln);
                for (int i = 0; i < n; i++)
                {
                    float s = TapOffsetM(ln, i, n, TapXi), k, beta;
                    float c = cover(x + lx * s, y + ly * s, z + lz * s, wF, 0f, out k, out beta);
                    tauN += NearTauSegments(c, k, ln / n, ln, farScaleM > 0f ? DensityFieldSlice.FarWeight(wF, farScaleM) : beta);
                }
                taps = n;
                TapQueries += n;
            }
            float qx = x + lx * ln, qy = y + ly * ln, qz = z + lz * ln;
            level = v.Level(qx, qy, wF);
            float up, down, union;
            v.Read(qx, qy, qz, level, stored, out up, out down, out union, out fetches);
            tauC = InCloudChord(up + down, union);
            return tauN + up;
        }

        // A fine reference: the entry point at footprint wRef every stepM metres over the path (up: to zTop, down: to zBase) (the CPU checks'
        // truth).
        internal static float TauReference(Extinction ext, float x, float y, float z, float lx, float ly, float lz, float pathM, float stepM, float wRef)
        {
            int n = Math.Max(1, (int)Math.Ceiling(pathM / stepM));
            float len = pathM / n, tau = 0f;
            for (int i = 0; i < n; i++)
            {
                float mid = (i + 0.5f) * len;
                tau += ext(x + lx * mid, y + ly * mid, z + lz * mid, wRef) * len;
            }
            return tau;
        }
    }

}
