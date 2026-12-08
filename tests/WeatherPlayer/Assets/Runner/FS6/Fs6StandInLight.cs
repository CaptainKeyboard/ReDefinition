using System;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/StandInLight.cs as of 2026-12-06
    // (the FS6 product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField
    // (CellularNoise). FS7 changes the product code; the product file is the source.
    //
    // FS1's STAND-IN LIGHT (labelled stand-in wherever it appears; F5 / P06 own the cloud light: the trained network and the long sun path).
    // CPU twin of FieldStandInJ in CloudDensityField.cginc. J (per unit sigma_s of cloud material, C23: computed before Step()) =
    //   E_sun sum_{i<N} b^i HG(cos theta, c^i g) exp(-a^i tau_sun) x powder  +  ambient (0.3 + 0.7 z_rel)
    // - multiple-scattering octaves: Wrenninge, Kulla, Lundqvist 2013, "Oz: The Great and Volumetric", SIGGRAPH 2013 Talks, Eq. 1-2 (a
    //   extinction attenuation, b contribution, c eccentricity attenuation; their defaults a = b = c = 1/2); energy condition "a <= b" of
    //   Hillaire 2016 (Frostbite course notes p. 41, Eq. 19-20, roles of a and b swapped there) = contribution <= extinction attenuation here;
    // - phase: Henyey and Greenstein 1941, ApJ 93, 70-83, Eq. (2) with albedo 1; theta between the sun's light and the ray to the camera;
    // - powder: Schneider and Vos 2015 (Horizon Zero Dawn, SIGGRAPH Advances, slide 62): "powder" 1 - e^(-2 d) beside Beer e^(-d), shown
    //   only where the view looks away from the light (slide 66, view-dependent); here powder = lerp(1, 1 - e^(-2 tau), PowderWeight
    //   (1 - cos theta) / 2) (the blend law is Claude's: the slides give no formula for it). Not energy-conserving; a stand-in look term.
    // - ambient: "ambient sky contribution increases over height" (Schneider and Vos 2015 slide 88; no formula there): linear in z_rel.
    internal static class StandInLight
    {
        // Claude's stand-in values: Oz's defaults for a, b, c with three octaves; HG g 0.8 (Mie-like forward lobe of liquid cloud); four
        // light-march steps doubling from 8 m.
        internal const float A = 0.5f, B = 0.5f, C = 0.5f, G = 0.8f, PowderWeight = 1f;
        internal const int Octaves = 3, LightSteps = 4;
        internal const float LightStep0M = 8f;

        // FS2 (FS1-CHECK rank 3, Claude): six octaves; a diffuse multiple-scattering term A_ms mu0 e^(-tau / tau_ms) / pi (per unit E) so a
        // thick sunlit cloud reflects about A_ms of E mu0 / pi from above (the octaves alone: ~0.14 linear in backscatter, too grey); the
        // light march: 3 steps of 6, 18, 54 m (growth 3) through a density-only query; J reused within ReuseM along the ray.
        internal const int OctavesFs2 = 6, LightStepsFs2 = 3;
        internal const float StepGrowthFs2 = 3f, LightStep0Fs2 = 6f, DiffuseAlbedo = 0.6f, DiffuseTau = 8f, ReuseM = 4f, PowderFs2 = 0.5f;

        // FS3 (S0-PLAN FS3 (3)): beyond this march footprint the light march is ONE step over the near steps' total length (or 2 w), and J is
        // reused within max(ReuseM, 2 w) along the ray (CloudDensityField.FieldStandInJ).
        internal const float FarLightFootprintM = 50f;

        // FS5 (8c) SUN PATH THROUGH THE LAYER (FS4-CHECK 3: the light march totalled 6 + 18 + 54 = 78 m < the 103 m Sc deck, so a cell's base
        // could not darken with the cell's thickness): the march reaches the shell top along the sun, path = clamp((zTop - z) / max(mu0,
        // MinMu), FS2's total, SunPathMaxM); the LAST near step is lengthened to the path's end (the first steps keep their 6 / 18 m
        // resolution), the far one-step light covers the whole path. MinMu 0.1 and SunPathMaxM 2 km (Claude): a sun lower than ~6 deg
        // would otherwise send one step through kilometres of other clouds. Twin of FieldStandInJ under _FsLight3.x = 1.
        internal const float MinMu = 0.1f, SunPathMaxM = 2000f;

        internal static float SunPathM(float zTopM, float zM, float mu0, int steps = LightStepsFs2, float step0M = LightStep0Fs2,
            float growth = StepGrowthFs2, float maxM = SunPathMaxM)
        {
            float total = 0f, li = step0M;
            for (int k = 0; k < steps; k++)
            {
                total += li;
                li *= growth;
            }
            float path = (zTopM - zM) / Math.Max(mu0, MinMu);
            return Math.Max(total, Math.Min(Math.Max(maxM, total), path));
        }

        // The near light march's step lengths under the rule: step0M growth^i, the last one lengthened to reach pathM.
        internal static float[] SunSteps(float pathM, int steps = LightStepsFs2, float step0M = LightStep0Fs2, float growth = StepGrowthFs2)
        {
            var s = new float[steps];
            float li = step0M, sum = 0f;
            for (int k = 0; k < steps; k++)
            {
                s[k] = k == steps - 1 ? Math.Max(li, pathM - sum) : li;
                sum += s[k];
                li *= growth;
            }
            return s;
        }

        // FS5 (8c) AMBIENT THROUGH THE CLOUD ABOVE (stand-in, Claude; replaces the height ramp 0.4 + 0.6 z_rel under _FsLight3.w = 1): the
        // sky light reaching a sample falls with the cloud's vertical optical depth above it, tau_v = tau_sun max(mu0, MinMu) (the sun path
        // reaches the shell top), as 1 / (1 + AmbientK (1 - g) tau_v): the form of the two-stream diffuse transmission of a non-absorbing
        // slab; the coefficient 0.75 is not checked against a source (two-stream variants differ in it). Thin bases stay bright, thick cell
        // bases darken.
        internal const float AmbientK = 0.75f;

        internal static float AmbientThrough(float tauSun, float mu0, float g = G)
        {
            return 1f / (1f + AmbientK * (1f - g) * tauSun * Math.Max(mu0, MinMu));
        }

        internal static float Diffuse(float mu0, float tauSun)
        {
            return DiffuseAlbedo * Math.Max(mu0, 0.05f) * (float)Math.Exp(-tauSun / DiffuseTau) / (float)Math.PI;
        }

        internal static float HenyeyGreenstein(float cosTheta, float g)
        {
            float d = 1f + g * g - 2f * g * cosTheta;
            return (1f - g * g) / (4f * (float)Math.PI * d * (float)Math.Sqrt(Math.Max(d, 1e-8f)));
        }

        // The sun part of J per unit sun irradiance.
        internal static float Sun(float cosTheta, float tauSun, int octaves = Octaves, float a = A, float b = B, float c = C, float g = G)
        {
            float sum = 0f, bi = 1f, ai = 1f, ci = 1f;
            for (int i = 0; i < octaves; i++)
            {
                sum += bi * HenyeyGreenstein(cosTheta, ci * g) * (float)Math.Exp(-ai * tauSun);
                bi *= b;
                ai *= a;
                ci *= c;
            }
            return sum * Powder(cosTheta, tauSun);
        }

        internal static float Powder(float cosTheta, float tauSun)
        {
            float w = PowderWeight * 0.5f * (1f - cosTheta);
            return 1f + w * (-(float)Math.Exp(-2f * tauSun));
        }

        // Light-march step lengths: LightStep0M x 2^i.
        internal static float StepM(int i)
        {
            return LightStep0M * (1 << i);
        }
    }
}
