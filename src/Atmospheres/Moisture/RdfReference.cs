using System;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE REFERENCE VALUES OF THE RDF MOISTURE (S0-PLAN P19; P2-v4 4.0 point 2, 4.1). Reference-equivalent (Earth) units unless named
    // "body"; body times = reference / s_t, body heights = reference / s_v (P2 3). Origin per line:
    //   [P2 n]   the plan's number (P2-v4.md line n);
    //   [SRC]    a sourced textbook value, the source named;
    //   [CLAUDE] Claude's proposal (no source read): refitted in WP12 and judged by T1 (P22), like P18's skeleton constants.
    // Every value is a const or a pure function (no mutable static). The HLSL twin (RdfMoisture.cginc) carries the same names as #define
    // RDF_<name>; P19's test compares them.
    internal static class RdfReference
    {
        // ---- window and step (P2-v4 4.1)
        // W0 = 72 h Earth-eq for grid L0 [P2 129]; dt0 = 20 min Earth-eq, dt = dt0 (1 + s / 12 h) [P2 133]
        internal const double WindowL0E = 72.0 * 3600.0, Dt0E = 20.0 * 60.0, StepGrowthE = 12.0 * 3600.0;
        // THE SNAPSHOT LATTICE (body game seconds) [CLAUDE, P19 choice C1]: every RK2 stage time of a step sits on this lattice (steps are
        // rounded to multiples of two lattice spacings), so the catalogue is built only at lattice UTs, once per lattice UT, and reused by
        // every keyframe whose window holds it. Half of P16's 300 s track step; the keyframe lattice (600 s) is a multiple.
        internal const double LatticeSeconds = 150.0;
        // the vortex rule (P2-v4 4.1): substeps dt <= 0.1 x the local rotation period 4 pi / |zeta| [P2 139]; at most 32 [CLAUDE: 2 100 s /
        // 32 = 66 s, below the plan's 93 s for a TC core]
        internal const double VortexStepShare = 0.1;
        internal const int MaxSubsteps = 32;
        // the step controller (RdfTrace.ErrorSubsteps): the error budget = half the bar (0.125 texel) spread over the window; step doubling
        // only where the Euler-vs-midpoint distance exceeds StepGate x the step's budget [CLAUDE: gate 4, measured in P19-REPORT R2]; the
        // substep inputs quantised to 1/StepQuantum
        internal const double StepTolTexel = 0.5 * StepDoublingBarTexels, StepGate = 4.0, StepQuantum = 256.0;
        // the parcel height's error budget over the window (reference m) [CLAUDE, P20a R2 / P20A-CHECK C4: the arrival RH is a last-saturation
        // value by height; outliers on the amounts came from height errors of 0.1-1.8 km at horizontally converged origins]
        internal const double StepTolZE = 100.0;
        // the step criterion: the RK2 arrival-position error by step doubling <= 0.25 texel of the grid level [P2 136]
        internal const double StepDoublingBarTexels = 0.25;

        // ---- the three moisture levels (P2-v4 4.0 point 2 "per texel and level (low, mid, high)"; I1 "RH low, mid, high") [CLAUDE: the
        // levels are I1's three w heights, DynamicsReferenceTable.WHeightRefM 1 000 / 5 000 / 9 000 m]: the low level arrives at the BL top above
        // h_eff (terrain-following, as low clouds); mid and high at their height above sea level, at least LevelGroundClearE above h_eff
        internal const int Levels = 3;
        internal static double LevelRefM(int m) { return m == 0 ? 1000.0 : (m == 1 ? 5000.0 : 9000.0); }
        internal const double LevelGroundClearE = 1000.0;
        // the mid level's wind: W(z) of P17 at 5 000 m between I1 wind levels 2 (3 000 m) and 3 (9 000 m), linear (thermal wind)
        internal const double MidWindShare = (5000.0 - 3000.0) / (9000.0 - 3000.0);

        // ---- thermodynamics of the environment (advection-condensation model: the parcel saturates at the ENVIRONMENT's saturation mixing
        // ratio at its place; Pierrehumbert, Brogniez & Roca 2007 and Galewsky, Sobel & Held 2005 as cited by P2 43-44, not read here)
        // surface temperature T_s(lat) = TsEquator - TsContrast sin^2(lat) [CLAUDE: an Earth zonal-mean stand-in, 300 K at the equator, 255 K
        // at the poles; the sin^2 shape as in Held & Suarez 1994's radiative-equilibrium profile (P2 39), not its numbers]
        internal const double TsEquatorK = 300.0, TsContrastK = 45.0;
        // lapse rate 6.5 K/km and the barometric exponent g M / (R Gamma) = 5.2559 [SRC: US Standard Atmosphere 1976, troposphere layer]
        internal const double LapseRateKPerM = 0.0065, BarometricExponent = 5.2559, SurfacePressureHpa = 1013.25;
        // tropopause = the skeleton's troposphere (11 km) [DynamicsReferenceTable.TroposphereE]; the parcel is kept between h_eff and it
        internal const double TropopauseE = 11000.0;
        // saturation vapour pressure over water, Bolton 1980 (MWR 108, 1046-1053) eq. 10: e_s = 6.112 exp(17.67 T_c / (T_c + 243.5)) hPa
        // [SRC, textbook form; used below 0 C too (over water): named]; mixing ratio q_s = eps e_s / (p - (1 - eps) e_s), eps 0.622 [SRC]
        internal const double BoltonA = 6.112, BoltonB = 17.67, BoltonC = 243.5, Epsilon = 0.622;

        // ---- sources (P2-v4 4.0 point 2 "evaporation by surface type and air-sea difference") [CLAUDE]: inside the boundary layer (h_eff +
        // 1 500 m, fading over 500 m) the parcel relaxes toward RH_eq x q_s with an e-folding time of one Earth-eq day; RH_eq 0.85 over
        // water, 0.55 over land
        internal const double BlDepthE = 1500.0, BlEdgeE = 500.0, EvapTauE = 86400.0, RhEqWater = 0.85, RhEqLand = 0.55;

        // ---- the start value q_clim(lat, surface type, z_E, skeleton w at the origin) [P2 109] [CLAUDE]: RH_clim = r_0 - drop z_E / 11 km
        // + RhClimW tanh(w_E / RhClimW0E), clamped; r_0 0.80 over water, 0.65 over land
        internal const double RhClimWater = 0.80, RhClimLand = 0.65, RhClimDrop = 0.40, RhClimW = 0.15, RhClimW0E = 0.02;
        internal const double RhClimMin = 0.05, RhClimMax = 0.95;

        // ---- functions (double reference; the HLSL twin has the same operations in float)

        internal static double SurfaceTemperatureK(double latRad)
        {
            double s = Math.Sin(latRad);
            return TsEquatorK - TsContrastK * s * s;
        }

        // environmental temperature (K) and pressure (hPa) at reference height zE (m above sea level), clamped to the troposphere
        internal static double TemperatureK(double latRad, double zE)
        {
            double z = zE < 0.0 ? 0.0 : (zE > TropopauseE ? TropopauseE : zE);
            return SurfaceTemperatureK(latRad) - LapseRateKPerM * z;
        }

        internal static double PressureHpa(double latRad, double zE)
        {
            double ts = SurfaceTemperatureK(latRad);
            return SurfacePressureHpa * Math.Pow(TemperatureK(latRad, zE) / ts, BarometricExponent);
        }

        // the environment's saturation mixing ratio (kg/kg) at (lat, zE)
        internal static double SaturationQ(double latRad, double zE)
        {
            double tc = TemperatureK(latRad, zE) - 273.15;
            double es = BoltonA * Math.Exp(BoltonB * tc / (tc + BoltonC));
            double p = PressureHpa(latRad, zE);
            return Epsilon * es / (p - (1.0 - Epsilon) * es);
        }

        // the boundary-layer weight 0..1 of a parcel at zE above a ground at hE (reference metres)
        internal static double BoundaryLayerWeight(double zE, double hE)
        {
            return 1.0 - SmoothStep(BlDepthE, BlDepthE + BlEdgeE, zE - hE);
        }

        // RH_eq of the surface below (water share 0..1)
        internal static double EquilibriumRh(double water)
        {
            return RhEqLand + (RhEqWater - RhEqLand) * Clamp01(water);
        }

        // the start value's relative humidity at the origin: wE = the level's skeleton w there (reference m/s)
        internal static double ClimateRh(double zE, double water, double wE)
        {
            double r0 = RhClimLand + (RhClimWater - RhClimLand) * Clamp01(water);
            double r = r0 - RhClimDrop * zE / TropopauseE + RhClimW * Math.Tanh(wE / RhClimW0E);
            return r < RhClimMin ? RhClimMin : (r > RhClimMax ? RhClimMax : r);
        }

        // the arrival height (reference m above sea level) of level m over a ground at hE
        internal static double ArrivalHeightE(int m, double hE)
        {
            double h = hE < 0.0 ? 0.0 : hE;
            double z = m == 0 ? h + LevelRefM(0) : Math.Max(LevelRefM(m), h + LevelGroundClearE);
            return z > TropopauseE ? TropopauseE : z;
        }

        internal static double SmoothStep(double a, double b, double x)
        {
            double t = (x - a) / (b - a);
            if (t <= 0.0) return 0.0;
            if (t >= 1.0) return 1.0;
            return t * t * (3.0 - 2.0 * t);
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }
    }
}
