using System;

namespace ReDefinition.Atmospheres.MarchLibrary
{
    // RGB radiance in float: the twin of the shader's float3 (component-wise products and sums, nothing else).
    internal struct MarchRgb
    {
        internal float R, G, B;

        internal MarchRgb(float r, float g, float b)
        {
            R = r;
            G = g;
            B = b;
        }

        internal static MarchRgb Grey(float v)
        {
            return new MarchRgb(v, v, v);
        }

        public static MarchRgb operator *(MarchRgb a, float s)
        {
            return new MarchRgb(a.R * s, a.G * s, a.B * s);
        }

        public static MarchRgb operator +(MarchRgb a, MarchRgb b)
        {
            return new MarchRgb(a.R + b.R, a.G + b.G, a.B + b.B);
        }
    }

    // THE integrator state of one footprint (P3-v4 2.2 Prop B3 as amended by DECISIONS D3-P02, INTEGRATION C1): ONE state per pixel, two
    // populations (the cloudy set of the current correlated segment, cover C, and the rest). E is the mean transmittance e^-tau over the
    // cloudy set; the march carries no optical-depth moments. No sub-columns. m and the entry index are the caller's loop variables (C23).
    internal struct CoverageMarchState
    {
        internal float TFold;  // transmittance of the folded (decorrelated) segments
        internal float TCont;  // transmittance of the continuous media (fog, rain, snow; C22)
        internal float C;      // cover of the cloudy set of the current segment
        internal float E;      // mean transmittance over the cloudy set (1 when C = 0)
        internal MarchRgb L;   // accumulated radiance

        internal static CoverageMarchState Start()
        {
            return new CoverageMarchState { TFold = 1f, TCont = 1f, E = 1f };
        }
    }

    // The I2 sample fields Step() reads (P3-v4 5 I2: c_vol realised, k, r, L_par, omega0). L_v and L_h(phi) enter through alpha.
    internal struct CoverageSample
    {
        internal float CVol;    // realised volume cover [0, 1]
        internal float K;       // in-cloud extinction [1/m]
        internal float R;       // relative variance of the step's in-cloud optical depth (E[d^2] = d^2 (1 + r))
        internal float LPar;    // cloud size along the ray [m]
        internal float Omega0;  // single-scattering albedo of the cloud material (C23)
    }

    // The continuous media of one step (C22): real, unscaled extinction (C9), P4's IC-3 weights, and P5's CloudLightCont sources J per unit
    // sigma_s of each medium.
    internal struct ContinuousMedia
    {
        internal float KFog, KPrecip;          // [1/m]
        internal float WExt, WInsc;            // w_bar weights on k_precip for extinction and in-scatter
        internal float OmegaFog, OmegaPrecip;
        internal MarchRgb JFog, JPrecip;

        internal static ContinuousMedia None
        {
            get { return new ContinuousMedia(); }
        }
    }

    // Step()'s outputs to F4 (C23): c_i and d for the loop update m += c_i d, and the expected transmittance after the step.
    internal struct CoverageStepResult
    {
        internal float Ci;
        internal float D;
        internal float T;
    }

    // The shared march library, CPU twin of unity/Assets/ReDefinitionAtmospheres/Shaders/CoverageMarch.cginc (identical arithmetic in the
    // same order; float throughout; exp/log/pow in double rounded to float where the shader uses its intrinsics).
    // Source: P3-v4 2.2 (L-b, Props B1-B3) as amended by DECISIONS D3-P02 (E state, light weight = transmittance drop, media after the
    // step's cloud), with C22 (continuous-media in-scatter) and C23 (J and omega0 inputs, c_i and d outputs).
    internal static class CoverageMarch
    {
        // Fold the current segment into T_fold when the step's overlap parameter falls below this (P3-v4 2.2).
        internal const float FoldAlpha = WeatherState.OverlapRule.FoldAlpha;

        // Lower bound of a length used as a divisor (m).
        internal const float TinyLengthM = WeatherState.OverlapRule.TinyLengthM;

        internal static float Exp(float x)
        {
            return (float)Math.Exp(x);
        }

        internal static float Log(float x)
        {
            return (float)Math.Log(x);
        }

        internal static float Pow(float x, float y)
        {
            return (float)Math.Pow(x, y);
        }

        internal static float Clamp01(float x)
        {
            return x < 0f ? 0f : (x > 1f ? 1f : x);
        }

        // log1p(x)/x for x >= 0 as log(u)/(u - 1), u = 1 + x (exact form of log1p in float, Goldberg 1991); 1 where u rounds to 1.
        private static float Log1pOverX(float u)
        {
            return u == 1f ? 1f : Log(u) / (u - 1f);
        }

        // The step factor g_d = (1 + r d)^(-1/r): mean e^-tau of the step's in-cloud optical depth (gamma, mean d, relative variance r);
        // e^-d exactly at r = 0.
        internal static float StepFactor(float d, float r)
        {
            float u = 1f + Math.Max(r, 0f) * d;
            return Exp(-d * Log1pOverX(u));
        }

        // Prop B2 for ONE population only (D3-P02: SunPathQuery face starts, column-query consumers; never a mixed cloudy set):
        // E[e^-tau] for a gamma tau with mean m and variance v, (1 + m/nu)^-nu, nu = m^2 / v; e^-m at v = 0.
        internal static float Gamma(float m, float v)
        {
            if (!(m > 0f))
                return 1f;
            return Exp(-m * Log1pOverX(1f + Math.Max(v, 0f) / m));
        }

        // c_i = 1 - (1 - c_vol)^(1 + Delta / L_par): the step's projected cover (within-step projection, Prop B3).
        internal static float ProjectedCover(float cVol, float delta, float lPar)
        {
            float c = Clamp01(cVol);
            if (c <= 0f)
                return 0f;
            if (c >= 1f)
                return 1f;
            float e = 1f + delta / Math.Max(lPar, TinyLengthM);
            return 1f - Pow(1f - c, e);
        }

        // d = k Delta c_vol / c_i: the in-cloud optical depth of the step over its projected cover; where c_i is 0 the limit c_vol -> 0,
        // k Delta / (1 + Delta / L_par).
        internal static float StepDepth(float cVol, float ci, float k, float delta, float lPar)
        {
            float kd = k * delta;
            if (ci > 0f)
                return kd * Clamp01(cVol) / ci;
            return kd / (1f + delta / Math.Max(lPar, TinyLengthM));
        }

        // Exponential-random overlap (Hogan and Illingworth 2000): alpha = exp(-dz / L_v - dx_perp / L_h(phi)) between this step and the
        // previous one.
        internal static float OverlapAlpha(float dz, float lv, float dxPerp, float lh)
        {
            return WeatherState.OverlapRule.OverlapAlpha(dz, lv, dxPerp, lh);
        }

        // T = T_fold T_cont (1 - C + C E).
        internal static float ExpectedTransmittance(CoverageMarchState s)
        {
            return s.TFold * s.TCont * (1f - s.C + s.C * s.E);
        }

        // T_fold <- T_fold (1 - C + C E); C <- 0, E <- 1.
        internal static void Fold(ref CoverageMarchState s)
        {
            s.TFold = s.TFold * (1f - s.C + s.C * s.E);
            s.C = 0f;
            s.E = 1f;
        }

        // One step of length delta (D3-P02 "UPDATE"). Pure: J (P5's CloudLight, called by F4 BEFORE this, C23) and the media's J_fog,
        // J_precip (P5's CloudLightCont, C22) are inputs. alpha is the overlap with the previous step (OverlapAlpha). Returns c_i, d (F4's
        // m += c_i d) and T after the step.
        internal static CoverageStepResult Step(ref CoverageMarchState s, CoverageSample x, float delta, float alpha, MarchRgb j,
            ContinuousMedia media)
        {
            float ci = ProjectedCover(x.CVol, delta, x.LPar);
            float d = StepDepth(x.CVol, ci, x.K, delta, x.LPar);
            float a = Clamp01(alpha);
            float tPre = s.TFold * s.TCont;

            // O = alpha min(C, c_i) + (1 - alpha) C c_i (equal ends taken as they are: exact in the resolved field).
            float oMax = Math.Min(s.C, ci);
            float oRand = s.C * ci;
            float o = oMax == oRand ? oMax : a * oMax + (1f - a) * oRand;

            // dL_cloud = T_fold T_cont omega0 J (O E + c_i - O)(1 - g_d): the step's drop of cloud transmittance, so the furnace holds.
            float g = StepFactor(d, x.R);
            if (ci > 0f)
            {
                float w = tPre * (o * s.E + (ci - o));
                s.L = s.L + j * (w * x.Omega0 * (1f - g));
            }

            // C' = C + c_i - O;  E' = [(C - O) E + (O E + c_i - O) g_d] / C', written per part (old-only, overlap, new-only) so that the
            // exact limits hold bit for bit; C' = 0: E' = 1.
            float cNew = Clamp01(s.C + ci - o);
            if (cNew > 0f)
            {
                float wa = o / cNew;
                float wb = (s.C - o) / cNew;
                float we = (ci - o) / cNew;
                s.E = Clamp01(wb * s.E + wa * s.E * g + we * g);
            }
            else
                s.E = 1f;
            s.C = cNew;

            // dL_cont = T_fold T_cont (1 - C' + C' E') (k_fog omega_fog J_fog + w_insc k_precip omega_precip J_precip) / k_c
            //           x (1 - e^{-k_c Delta});  T_cont <- T_cont e^{-k_c Delta}  (C22; media after the step's cloud; nothing when k_c = 0).
            float kc = media.KFog + media.WExt * media.KPrecip;
            if (kc > 0f)
            {
                float tc = Exp(-kc * delta);
                float tSeen = tPre * (1f - s.C + s.C * s.E);
                MarchRgb source = media.JFog * (media.KFog * media.OmegaFog) + media.JPrecip * (media.WInsc * media.KPrecip * media.OmegaPrecip);
                s.L = s.L + source * (tSeen * (1f - tc) / kc);
                s.TCont = s.TCont * tc;
            }

            if (a < FoldAlpha)
                Fold(ref s);

            return new CoverageStepResult { Ci = ci, D = d, T = ExpectedTransmittance(s) };
        }
    }
}
