using System;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): src/Atmospheres/DensityField/StandInLight.cs as of 2026-12-06
    // (the FS7 product state at the FS7 freeze); changed: the namespace. FS8 changes the product code; the product file is the source.
    //
    // THE STAND-IN LIGHT of the frozen field scenes fs1-field .. fs3-field (they read these values from src; F5 / P06 own the cloud light,
    // the product field light is FieldLight). J (per unit sigma_s of cloud material, C23: computed before Step()) =
    //   E_sun sum_{i<N} b^i HG(cos theta, c^i g) exp(-a^i tau_sun) x powder  +  ambient (0.3 + 0.7 z_rel)
    // - multiple-scattering octaves: Wrenninge, Kulla, Lundqvist 2013, "Oz: The Great and Volumetric", SIGGRAPH 2013 Talks, Eq. 1-2 (a
    //   extinction attenuation, b contribution, c eccentricity attenuation; their defaults a = b = c = 1/2); energy condition "a <= b" of
    //   Hillaire 2016 (Frostbite course notes p. 41, Eq. 19-20, roles of a and b swapped there) = contribution <= extinction attenuation here;
    // - phase: Henyey and Greenstein 1941, ApJ 93, 70-83, Eq. (2) with albedo 1; theta between the sun's light and the ray to the camera;
    // - powder: Schneider and Vos 2015 (Horizon Zero Dawn, SIGGRAPH Advances, slide 62): "powder" 1 - e^(-2 d) beside Beer e^(-d), shown
    //   only where the view looks away from the light (slide 66, view-dependent); here powder = lerp(1, 1 - e^(-2 tau), PowderWeight
    //   (1 - cos theta) / 2) (the blend law is our own: the slides give no formula for it). Not energy-conserving; a stand-in look term.
    // - ambient: "ambient sky contribution increases over height" (Schneider and Vos 2015 slide 88; no formula there): linear in z_rel.
    internal static class StandInLight
    {
        // Own stand-in values: Oz's defaults for a, b, c with three octaves; HG g 0.8 (Mie-like forward lobe of liquid cloud); four
        // light-march steps doubling from 8 m.
        internal const float A = 0.5f, B = 0.5f, C = 0.5f, G = 0.8f, PowderWeight = 1f;
        internal const int Octaves = 3, LightSteps = 4;
        internal const float LightStep0M = 8f;

        // The six-octave set of the fs2 / fs3 scenes (own values; the member names are read by the frozen scenes): six octaves; a diffuse
        // multiple-scattering term A_ms mu0 e^(-tau / tau_ms) / pi (per unit E) so a thick sunlit cloud reflects about A_ms of E mu0 / pi
        // from above; the light march: 3 steps of 6, 18, 54 m (growth 3) through a density-only query; J reused within ReuseM along the ray.
        internal const int OctavesFs2 = 6, LightStepsFs2 = 3;
        internal const float StepGrowthFs2 = 3f, LightStep0Fs2 = 6f, DiffuseAlbedo = 0.6f, DiffuseTau = 8f, ReuseM = 4f, PowderFs2 = 0.5f;

        // Beyond this march footprint the light march is ONE step over the near steps' total length (or 2 w), and J is reused within
        // max(ReuseM, 2 w) along the ray.
        internal const float FarLightFootprintM = 50f;

        // SUN PATH THROUGH THE LAYER: the march reaches the shell top along the sun, path = clamp((zTop - z) / max(mu0, MinMu), the steps'
        // total, SunPathMaxM); the LAST near step is lengthened to the path's end (the first steps keep their 6 / 18 m resolution), the far
        // one-step light covers the whole path. MinMu 0.1 and SunPathMaxM 2 km (own values): a sun lower than ~6 deg would otherwise send
        // one step through kilometres of other clouds.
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

        // AMBIENT THROUGH THE CLOUD ABOVE (stand-in): the sky light reaching a sample falls with the cloud's vertical optical depth above it,
        // tau_v = tau_sun max(mu0, MinMu), as 1 / (1 + AmbientK (1 - g) tau_v): the form of the two-stream diffuse transmission of a
        // non-absorbing slab with the Eddington coefficient 3 / 4 (the product light's two-stream form is in FieldLight). Thin bases stay
        // bright, thick cell bases darken.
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
