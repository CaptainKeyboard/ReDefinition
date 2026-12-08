using System;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/FieldLight.cs as of 2026-12-06
    // (the FS6 product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField
    // (CellularNoise). FS7 changes the product code; the product file is the source.
    //
    // S0 FS6 (7) FIELD LIGHT (S0-PLAN FS6 "Items 7 and 8 CONCRETE" (7); LOOK-1121-STUDY 4b; FIELD-CLOUDS-RESEARCH 3). CPU twin of
    // CloudFieldLight.cginc (FieldLightJ, FieldSunTauVolume, FieldSunTauCheap). Still a STAND-IN light: F5 / P06 own the cloud light.
    //
    // WHERE: J is evaluated only at samples with density > 0 (the march's MarchApply returns before MARCH_J when the query reports no
    //   cloud; Schneider 2017, Nubis, "light only at non-zero density", 8.1 -> 3.34 ms on PS4). Lit() is the twin of that gate.
    // SUN OPTICAL DEPTH tau (three ways, _FsLight4.x on the GPU):
    //   Volume (product, mode 1): ONE near tap of the field's density entry point at the sample's own footprint (the near form incl. the
    //     billows, so lobes shadow each other), at p + sun Ln / 2 over Ln = min(NearM, path), plus ONE read of the light volume
    //     (FieldLightVolume: the sun's optical depth stored as exp(-tau / 4)) at q = p + sun Ln, ONLY where the volume's single cascade
    //     (19.5 m voxels) holds q; outside it the cheap path below, blended over the window's fade band (SunTauVolume).
    //   Cheap (knob lightcheap, mode 2): CheapTaps sun taps of the entry point at a coarse footprint max(w_F, CheapFootprintM, len / 2)
    //     (no fill), the first over CheapNearM, then doubling, the last stretched to the path's end.
    //   Fs5 (knob lightfs5, mode 0): FS5's march (StandInLight.SunSteps: 6, 18 m and the rest to the shell top, the FS5 density-only query
    //     FieldLightExtinction on the GPU; this twin uses the entry point at the FS5 footprints max(w_F, len / 2)).
    // J (per unit sigma_s of cloud material, StandInLight's units; E the sun's irradiance, A the ambient colour):
    //   J = E [ sum_{i<N} b^i P(cos theta, c^i) e^(-a^i tau) x powder + A_ms mu0 e^(-tau / tau_ms) / pi ] + A / (1 + K (1 - g) tau_up)
    //   P(mu, s) = w HG(mu, s g0) + (1 - w) HG(mu, s g1)            dual-lobe HG (Hillaire 2016 Eq. 18 form, lerp of two lobes)
    //   powder = 1 - W_p (1 - cos theta) / 2 e^(-2 tau)              (StandInLight.Powder's law with the scene's weight W_p)
    //   tau_up = sigma_local (z_top - z)                             analytic ambient by height: the local mean extinction to the type's
    //                                                                top, no taps (11-21 LV1 structure, LOOK-1121-STUDY 2)
    // CONSTANTS (source per constant): the 12-03 light state (memory cloud-light-model-findings: first scattering = the sun ray stepped plus
    // a cell-mean escape, later scatterings = the network netg_16_full) gives NO constants for this octave / lobe / powder structure (its
    // later-scattering term is a trained 28-16-16-1 network on a cell context, not a, b, c, g); so the constants are the CURRENT stand-in's
    // (StandInLight, FS2 / FS5): a = b = c = 1/2 and N = 6 (Wrenninge et al. 2013 defaults, StandInLight.OctavesFs2), g0 = 0.8
    // (StandInLight.G), A_ms 0.6 and tau_ms 8 (StandInLight.DiffuseAlbedo / DiffuseTau, Claude's FS2), K = 0.75 (StandInLight.AmbientK, the
    // two-stream diffuse transmission form), powder weight 0.5 (StandInLight.PowderFs2). The back lobe: w = 1 (LobeWeight), g1 = 0
    // (BackLobeG): no source of the 12-03 state or the stand-in gives a back lobe, the 11-21 values are excluded (S0-PLAN FS6 (7)); the lobe
    // is structure only until a sourced value exists.
    internal static class FieldLight
    {
        internal enum Mode
        {
            Fs5 = 0,
            Volume = 1,
            Cheap = 2,
        }

        // The near tap's length (m) of the volume path (chosen by the CPU check FieldLightTests.ExploreNearLengthInsideCascade0, 12-06: lit
        // samples inside cascade 0 (19.5 m voxels) vs the fine march, mean |dT| 0.078 / 0.058 / 0.031 / 0.074 at 0 / 6 / 12 / 25 m).
        internal const float NearM = 12f;
        // The near tap's footprint: max(w_F, NearFootFactor x Ln); 0 = the sample's own footprint (the near form with its billows; the
        // check: factor 0.5 was no better at any near length)
        internal const float NearFootFactor = 0f;
        // The cheap path: taps, the first tap's length and the footprint floor (the check ExploreNearLength: floor 0 / 12 / 25 / 100 m with a
        // 6 m first tap gave mean |dT| 0.057 / 0.071 / 0.098 / 0.160: a coarse floor loses the cloud at the S0 scale, so the floor is 0 and
        // the taps' own footprint max(w_F, len / 2) makes them coarse); the first tap as the volume path's near tap (12 m: 0.024 on the bar
        // test's points, 6 m: 0.057).
        internal const int CheapTaps = 3;
        internal const float CheapNearM = NearM, CheapFootprintM = 0f;
        // The dual lobe: weight of lobe g0 and the second lobe's g (inactive at weight 1, see above).
        internal const float LobeWeight = 1f, BackLobeG = 0f;
        // The longest sun path (m) of the volume fill and the light paths (Claude: long shadows of a low sun reach 20 km).
        internal const float MaxPathM = 20000f;

        // The march's light gate (MarchApply: `if (!any) return;` before MARCH_J, any = c_vol > 0).
        internal static bool Lit(float cVol)
        {
            return cVol > 0f;
        }

        // The sun path from z to the shell top (m), at least 0.
        internal static float SunPathM(float zTopM, float zM, float mu0, float maxM = MaxPathM)
        {
            return Math.Max(0f, Math.Min((zTopM - zM) / Math.Max(mu0, StandInLight.MinMu), maxM));
        }

        internal static float Phase(float cosTheta, float s, float g0 = StandInLight.G, float g1 = BackLobeG, float w = LobeWeight)
        {
            return w * StandInLight.HenyeyGreenstein(cosTheta, s * g0) + (1f - w) * StandInLight.HenyeyGreenstein(cosTheta, s * g1);
        }

        // The sun part of J per unit E: octaves x powder + the diffuse multiple-scattering term (FieldLightJ's sun bracket).
        internal static float Sun(float cosTheta, float tau, float mu0, float powderWeight = StandInLight.PowderFs2,
            int octaves = StandInLight.OctavesFs2, float a = StandInLight.A, float b = StandInLight.B, float c = StandInLight.C)
        {
            float sum = 0f, ai = 1f, bi = 1f, ci = 1f;
            for (int i = 0; i < octaves; i++)
            {
                sum += bi * Phase(cosTheta, ci) * (float)Math.Exp(-ai * tau);
                ai *= a;
                bi *= b;
                ci *= c;
            }
            float powder = 1f - powderWeight * 0.5f * (1f - cosTheta) * (float)Math.Exp(-2f * tau);
            float m = Math.Max(mu0, 0.05f);
            return sum * powder + StandInLight.DiffuseAlbedo * m * (float)Math.Exp(-tau / StandInLight.DiffuseTau) / (float)Math.PI;
        }

        // The ambient factor by height: tau_up = the local mean extinction (1/m) times the height to the type's top.
        internal static float AmbientUp(float extPerM, float zTopM, float zM, float g = StandInLight.G)
        {
            float tauUp = Math.Max(extPerM, 0f) * Math.Max(zTopM - zM, 0f);
            return 1f / (1f + StandInLight.AmbientK * (1f - g) * tauUp);
        }

        // The top of the type layer holding z (both: the higher; none: the shell top) (FieldLightTypeTop).
        internal static float TypeTop(float base0, float top0, float base1, float top1, float z, float shellTopM)
        {
            bool in0 = z >= base0 && z <= top0, in1 = z >= base1 && z <= top1;
            return in0 && in1 ? Math.Max(top0, top1) : (in0 ? top0 : (in1 ? top1 : shellTopM));
        }

        // ---------------------------------------------------------------- sun optical depth

        // Mean extinction (1/m) of the field at a chart point for a footprint w (the density entry point, a black box for the light).
        internal delegate float Extinction(float x, float y, float z, float w);

        // THE PRODUCT SPLIT (coordinator's decision 12-06 after the CPU bars): where the volume's window (cascade 0 only, 19.5 m voxels)
        // holds q = p + sun Ln: tau = near tap + volume read; outside it the cheap path (a); in the window's fade band (weight w) the blend
        //   tau = w (tau_near + tau_volume(q)) + (1 - w) tau_cheap(p).
        // taps counts the entry point's calls (1 inside, CheapTaps outside, both in the band).
        internal static float SunTauVolume(FieldLightVolume v, Func<int, int, int, int, float> stored, Extinction ext, float x, float y, float z,
            float wF, float sx, float sy, float sz, float nearM, out int taps, float nearFoot = NearFootFactor)
        {
            float path = SunPathM(v.ZTopM, z, sz);
            float ln = Math.Min(nearM, path);
            taps = 0;
            float qx = x + sx * ln, qy = y + sy * ln, qz = z + sz * ln;
            float wv;
            float tv = v.Read(qx, qy, qz, stored, out wv);
            float tauN = 0f, tauC = 0f;
            if (wv > 0f && ln > 0f)
            {
                tauN = ext(x + sx * 0.5f * ln, y + sy * 0.5f * ln, z + sz * 0.5f * ln, Math.Max(wF, nearFoot * ln)) * ln;
                taps++;
            }
            if (wv < 1f)
            {
                tauC = SunTauCheap(ext, x, y, z, wF, sx, sy, sz, v.ZTopM);
                taps += CheapTaps;
            }
            return wv * (tauN + tv) + (1f - wv) * tauC;
        }

        // The cheap tap lengths: the first NearM, then growing by the ratio that makes CheapTaps taps reach the path (equal lengths
        // where the path is short).
        internal static float[] CheapSteps(float path, int taps = CheapTaps, float nearM = CheapNearM)
        {
            var s = new float[taps];
            if (!(path > 0f)) return s;
            float first = Math.Min(nearM, path / taps);
            float rest = path - first;
            s[0] = first;
            // the remaining taps double (growth 2) and the last one is stretched to the end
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

        internal static float SunTauCheap(Extinction ext, float x, float y, float z, float wF, float sx, float sy, float sz, float zTopM,
            int taps = CheapTaps, float nearM = CheapNearM, float footM = CheapFootprintM)
        {
            float path = SunPathM(zTopM, z, sz);
            float[] st = CheapSteps(path, taps, nearM);
            float s = 0f, tau = 0f;
            foreach (float len in st)
            {
                if (!(len > 0f)) continue;
                float m = s + 0.5f * len;
                tau += ext(x + sx * m, y + sy * m, z + sz * m, Math.Max(Math.Max(wF, footM), 0.5f * len)) * len;
                s += len;
            }
            return tau;
        }

        // FS5's geometry (StandInLight.SunSteps over StandInLight.SunPathM), the entry point at max(w_F, len / 2).
        internal static float SunTauFs5(Extinction ext, float x, float y, float z, float wF, float sx, float sy, float sz, float zTopM)
        {
            float path = StandInLight.SunPathM(zTopM, z, sz);
            float[] st = StandInLight.SunSteps(path);
            float s = 0f, tau = 0f;
            foreach (float len in st)
            {
                float m = s + 0.5f * len;
                tau += ext(x + sx * m, y + sy * m, z + sz * m, Math.Max(wF, 0.5f * len)) * len;
                s += len;
            }
            return tau;
        }

        // A fine reference: the entry point at footprint wRef every stepM metres to the shell top (the CPU checks' truth).
        internal static float SunTauReference(Extinction ext, float x, float y, float z, float sx, float sy, float sz, float zTopM, float stepM,
            float wRef)
        {
            float path = SunPathM(zTopM, z, sz);
            int n = Math.Max(1, (int)Math.Ceiling(path / stepM));
            float len = path / n, tau = 0f;
            for (int i = 0; i < n; i++)
            {
                float m = (i + 0.5f) * len;
                tau += ext(x + sx * m, y + sy * m, z + sz * m, wRef) * len;
            }
            return tau;
        }
    }
}
