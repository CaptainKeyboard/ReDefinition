using System;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): src/Atmospheres/DensityField/FieldLight.cs as of 2026-12-06
    // (the FS7 product state at the FS7 freeze); changed: the namespace. FS8 changes the product code; the product file is the source.
    //
    // FIELD LIGHT: CPU twin of CloudFieldLight.cginc (FieldLightJAt, FieldSunTau). Still a STAND-IN light: F5 / P06 own the cloud light
    // (memory cloud-light-model-findings: first scattering + a trained network for the later scatterings).
    //
    // WHERE: J is evaluated only at samples with density > 0 (the march's MarchApply returns before MARCH_J when the query reports no
    //   cloud; Schneider 2017, Nubis, "light only at non-zero density", PDF p. 97). Lit() is the twin of that gate; the GPU gate itself is
    //   checked by the scene's light probe (LightProbe kernel), not here.
    // THE LIGHT DIRECTION l: the sun while it is above the horizon (sun.z > 0), else straight up (the sun term is then dropped and the
    //   depths below are the vertical ones the sky needs). mu0 = max(l.z, MinMu): ONE floor for the paths and the sources.
    // THE SUN'S OPTICAL DEPTH tau_s from the sample along l to the light volume's top z_top, and the CHORD tau_c: the optical depth of the
    //   whole line through the sample along l, from z_base to z_top (SunTauVolume):
    //   inside the light volume's window (FieldLightVolume, one cascade of 19.5 m voxels): ONE near tap of the field's density entry point
    //     at the sample's own footprint over Ln = min(NearM, path) (the near form with its billows: lobes shadow each other), plus ONE
    //     read of the volume at q = p + l Ln, which holds both the optical depth up from q (to z_top) and down from q (to z_base):
    //     tau_s = tau_near + up(q), tau_c = up(q) + down(q);
    //   outside the window: CheapTaps taps of the entry point at max(w_F, len / 2) (the first over CheapNearM, then doubling, the last
    //     stretched to the path's end) for tau_s, and tau_c = tau_s + sigma_local (z - z_base) / mu0 (the line below the sample taken at
    //     the sample's own mean extinction: no taps);
    //   in the window's fade band (weight w): w x the volume form + (1 - w) x the cheap form.
    // J per unit sigma_s of cloud material (E the sun's irradiance on a plane facing it, A the sky radiance as the ambient colour):
    //   J = E [ P(cos theta) e^(-tau_s) + D_sun ] + A D_sky,      P = HG(g0)
    //   the single scattering of the sun's beam, and the multiple scattering of ONE model: the conservative Eddington two-stream solution
    //   of a plane slab of optical depth T = tau_c mu0 lit at its top, at the depth t = tau_s mu0 below the lit side (D_sun: collimated
    //   sun, D_sky: a uniform sky of radiance 1 on the top, no ground); the source toward the viewer is the Eddington radiance
    //   (F+ + F-) / (2 pi) + 3 g (F+ - F-) m / (4 pi), m the up-cosine of the light's way to the camera, clamped at 0.
    //   A cloud of small optical size (T -> 0) has F+, F- -> 0: no diffuse source; a thick one approaches the semi-infinite slab.
    // CONSTANTS: g0 = 0.8 (G: ours, as RDR2 2019 slide 31 in FIELD-CLOUDS-RESEARCH; liquid droplets are about 0.85; a look value until the
    //   phase is sourced); the Eddington coefficients gamma1 = gamma2 = 3 (1 - g) / 4, gamma3 = (2 - 3 g mu0) / 4 (the conservative
    //   Eddington row, written out in .local/work/light-ref/two_stream_check.py; the closed form checked against a numerical solution of
    //   the same two-stream equations in FieldLightTests.TheStreamsSolveTheTwoStreamEquations). No fitted constant.
    // CHECKS: FieldLightTests.TheSlabMeetsAPhotonWalkWithTheSamePhase (flux within 1.5x at optical depths 0.3 .. 30); the 3D comparison
    //   against the photon traces of .local/work/von-null/light/lt2 is in the FS7 findings register (LIGHT F1). Known limits: no forward
    //   peak in the multiple scattering (too dark looking into the sun), no sideways leak out of small clouds (sparse thin cumulus too
    //   bright), no back lobe in the phase.
    internal static class FieldLight
    {
        // The near tap's length (m) of the volume path (FieldLightTests.ExploreNearTaps: the error against a 1 m reference by tap count
        // and length).
        internal const float NearM = 12f;
        // The cheap path: taps and the first tap's length (the taps' footprint is max(w_F, len / 2)).
        internal const int CheapTaps = 3;
        internal const float CheapNearM = NearM;
        // The phase's g (see above) and J's reuse distance along the ray (m; the march reuses J within max(ReuseM, 2 w_F)).
        internal const float G = 0.8f, ReuseM = 4f;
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

        // tau_s and tau_c at a sample (see above); extLocal the sample's own mean extinction (c_vol k); taps counts the entry point's calls.
        internal static float SunTauVolume(FieldLightVolume v, Func<int, int, int, float[]> stored, Extinction ext, float x, float y, float z,
            float wF, float extLocal, float nearM, out float tauC, out int taps)
        {
            float lx = v.LightX, ly = v.LightY, lz = v.LightZ;
            float path = PathUpM(v.ZTopM, z, lz);
            float ln = Math.Min(nearM, path);
            taps = 0;
            float wv, up, down;
            v.Read(x + lx * ln, y + ly * ln, z + lz * ln, stored, out up, out down, out wv);
            float tauN = 0f, tauS = 0f, tauCh = 0f;
            if (wv > 0f && ln > 0f)
            {
                tauN = ext(x + lx * 0.5f * ln, y + ly * 0.5f * ln, z + lz * 0.5f * ln, wF) * ln;
                taps++;
            }
            if (wv < 1f)
            {
                float tc = SunTauCheap(ext, x, y, z, wF, lx, ly, lz, v.ZTopM);
                tauS = (1f - wv) * tc;
                tauCh = (1f - wv) * (tc + Math.Max(extLocal, 0f) * PathDownM(v.ZBaseM, z, lz));
                taps += CheapTaps;
            }
            tauS += wv * (tauN + up);
            tauCh += wv * (up + down);
            tauC = tauCh;
            return tauS;
        }

        // The cheap tap lengths: the first CheapNearM, then doubling, the last stretched to the path's end (equal lengths where the path is
        // short; one tap covers the whole path).
        internal static float[] CheapSteps(float path, int taps = CheapTaps, float nearM = CheapNearM)
        {
            var s = new float[taps];
            if (!(path > 0f)) return s;
            float first = taps == 1 ? path : Math.Min(nearM, path / taps);
            float rest = path - first;
            s[0] = first;
            float li = first, sum = first;
            for (int k = 1; k < taps; k++)
            {
                li *= 2f;
                s[k] = k == taps - 1 ? Math.Max(path - sum, 0f) : Math.Min(li, rest);
                sum += s[k];
                rest = path - sum;
            }
            return s;
        }

        internal static float SunTauCheap(Extinction ext, float x, float y, float z, float wF, float lx, float ly, float lz, float zTopM,
            int taps = CheapTaps, float nearM = CheapNearM)
        {
            float path = PathUpM(zTopM, z, lz);
            float[] st = CheapSteps(path, taps, nearM);
            float s = 0f, tau = 0f;
            foreach (float len in st)
            {
                if (!(len > 0f)) continue;
                float mid = s + 0.5f * len;
                tau += ext(x + lx * mid, y + ly * mid, z + lz * mid, Math.Max(wF, 0.5f * len)) * len;
                s += len;
            }
            return tau;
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
