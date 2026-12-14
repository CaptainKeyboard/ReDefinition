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
        // levels are I1's three w heights, SkeletonReference.WHeightRefM 1 000 / 5 000 / 9 000 m]: the low level arrives at the BL top above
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
        // tropopause = the skeleton's troposphere (11 km) [SkeletonReference.TroposphereE]; the parcel is kept between h_eff and it
        internal const double TropopauseE = 11000.0;
        // saturation vapour pressure over water, Bolton 1980 (MWR 108, 1046-1053) eq. 10: e_w = 6.112 exp(17.67 T_c / (T_c + 243.5)) hPa
        // [SRC, textbook form]; mixing ratio q_s = eps e_s / (p - (1 - eps) e_s), eps 0.622 [SRC]
        internal const double BoltonA = 6.112, BoltonB = 17.67, BoltonC = 243.5, Epsilon = 0.622;
        // THE ONE SATURATION REFERENCE (P21C-A2 F2; P21C-APPROACH2-CHECK 1.4): the RDF's condensation cap, its arrival RH, the start and
        // surface tables and the closure all use the SAME mixed-phase e_s = alpha e_w + (1 - alpha) e_i, alpha = ((T - TIceK) / (T0K -
        // TIceK))^2 the liquid share, liquid above T0K, ice below TIceK [SRC: ECMWF IFS documentation Cy49r1 Part IV, eqs. 7.99 and 7.101,
        // p. 136-137, Tice 250.16 K, T0 273.16 K]; e_i = 6.112 exp(22.46 t / (272.62 + t)) hPa, t in deg C [SRC: WMO-No. 8 (2018 prelim.
        // ed.) Vol. I ch. 4 Annex 4.B eq. 4.B.3, "Ice (-65 C to 0 C)"]. Before A2 the RDF saturated over WATER at every temperature and so
        // held air at RH_i up to ~1.8 at 205 K; real cirrus relaxes to RH_i ~1.0-1.14 (Luo et al. 2012, J. Climate 25, p. 1343). No
        // nucleation threshold above ice saturation is applied (none sourced here).
        internal const double TIceK = 250.16, T0K = 273.16, IceB = 22.46, IceC = 272.62;

        // ---- sources (P2-v4 4.0 point 2 "evaporation by surface type and air-sea difference"). THE WELL-MIXED BOUNDARY LAYER (P21C;
        // G3-COVER-SPLIT V2, G3-CHECK 4): inside the boundary layer the parcel's q relaxes toward the SURFACE air's q, RH_sfc x q_s(surface)
        // (conserved q of a well-mixed layer: Wood 2012, MWR 140, p. 2383 "near-constant conserved variables, a near-dry adiabatic lapse rate
        // below cloud"), RH_sfc from ClimateTable.SurfaceRh (NCEP-1 sigma 0.995 per band, ocean / land, deserts inside the land bands) [SRC].
        // P21C-A2 F1: the source acts on the BOUNDARY-LAYER AIR MASS below z_i, the depth from ClimateTable.ZiE (per reference band and
        // surface: the GNSS radio-occultation PBL climatology, see there), not a fixed 1 500 m. The level-0 parcel below z_i IS that air mass:
        // its q is the sub-cloud mixed layer's q_BL; the vertical structure inside the layer (well mixed up to the LCL, the alpha_q drying from
        // the LCL to z_i) is the diagnosis' (RegimeDiagnosis.BlColumn), so the level-0 "RH" in the environment column is no RH of a height and
        // is never judged as one (the moisture gate reads the diagnosis' profile). The fade BlEdgeE above z_i [CLAUDE: a C1 edge]; the
        // e-folding time EvapTauE [CLAUDE: one Earth-eq day; the bulk estimate z_i / (C_E U) = 1 500 m / (1.1e-3 x 7 m/s) ~ 2.3 days (C_E:
        // Fairall et al. 1996, JGR 101, p. 3747) is of that order].
        internal const double BlEdgeE = 500.0, EvapTauE = 86400.0;
        // THE BULK MIXED-LAYER MOISTURE BUDGET OVER WATER (P21C-A2 step 2; D-P21C-3 (2); P21C-LOWCLOSURE-CHECK 4 (B)): z_i dq/dt = C_E U
        // (SeaQsFactor q_s(SST) - q) + E (q_FT - q): the surface flux [SRC: Fairall et al. 1996, JGR 101, Eq. 2b and Eq. 3 (q_s = 0.98
        // q_sat(T_s)); C_E "1.1 x 10-3 +- 15%" (p. 3750)] and the entrainment of free-tropospheric air at the BL top [SRC: Nuijens et al.
        // 2015, JAMES 7, eq. 1-2, p. 1755, the mixed-layer budget dh/dt = E - M + w_h with E "<~ 1 cm s-1"; the VALUE EntrainmentE 0.5 cm/s
        // is the middle of that range, CLAUDE]. U = the level-0 parcel's wind (reference m/s) [CLAUDE: the BL air mass' wind for the
        // surface wind]; SST = the column's surface temperature (RdfReference.SurfaceTemperatureK; the body's surface T after D-MOD-1);
        // q_FT = the climatological RH just above z_i (ClimateTable.StartRh at the pressure of the BL top) x q_s there [CLAUDE: the FT air
        // the layer entrains]. Linear in q: rate k = (C_E U + E) / z_i, target q* = (C_E U SeaQsFactor q_s(SST) + E q_FT) / (C_E U + E). The
        // surface-air RH is then an OUTPUT of the budget (judged by the probe's ocean surface-RH gate against SurfaceOceanPct). OVER LAND
        // the table target with EvapTauE stays (no SST; named). A water share blends the two sources linearly in rate and flux.
        internal const double BulkCe = 1.1e-3, SeaQsFactor = 0.98, EntrainmentE = 5.0e-3;

        // ---- the start value q_clim(lat, surface type, z_E, skeleton w at the origin) [P2 109]: RH_clim = the climatological RH at the
        // reference pressure of z_E (ClimateTable.StartRh, NCEP-1 MAM+SON per band and level, ocean / land) [SRC] + RhClimW tanh(w_E /
        // RhClimW0E) [CLAUDE: the origin's resolved ascent or descent, unchanged from P19], clamped [CLAUDE]
        internal const double RhClimW = 0.15, RhClimW0E = 0.02;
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

        // the liquid share alpha of the mixed-phase reference (IFS eq. 7.101)
        internal static double LiquidShare(double tK)
        {
            if (tK <= TIceK) return 0.0;
            if (tK >= T0K) return 1.0;
            double u = (tK - TIceK) / (T0K - TIceK);
            return u * u;
        }

        // the mixed-phase saturation vapour pressure (hPa) at T (K): alpha e_w + (1 - alpha) e_i (IFS eq. 7.99)
        internal static double EsMix(double tK)
        {
            double tc = tK - 273.15;
            double ew = BoltonA * Math.Exp(BoltonB * tc / (tc + BoltonC));
            double ei = BoltonA * Math.Exp(IceB * tc / (tc + IceC));
            double a = LiquidShare(tK);
            return a * ew + (1.0 - a) * ei;
        }

        // the environment's saturation mixing ratio (kg/kg) at (lat, zE), on the one mixed-phase reference
        internal static double SaturationQ(double latRad, double zE)
        {
            double es = EsMix(TemperatureK(latRad, zE));
            double p = PressureHpa(latRad, zE);
            return Epsilon * es / (p - (1.0 - Epsilon) * es);
        }

        // the boundary-layer weight 0..1 of a parcel at zE above a ground at hE (reference metres)
        // ziE the boundary layer's depth there (reference m above the ground, ClimateTable.ZiE)
        internal static double BoundaryLayerWeight(double zE, double hE, double ziE)
        {
            return 1.0 - SmoothStep(ziE, ziE + BlEdgeE, zE - hE);
        }

        // THE BOUNDARY LAYER'S SOURCE TARGET q (kg/kg): the surface air's q over a ground at hE (reference m), water share 0..1
        internal static double SurfaceQ(ClimateTable c, double latRad, double hE, double water)
        {
            return c.SurfaceRh(latRad, water) * SaturationQ(latRad, hE < 0.0 ? 0.0 : hE);
        }

        // THE BOUNDARY LAYER'S SOURCE (P21C-A2 step 2): the reference rate k (1/s) and the target q* (kg/kg) of the bulk budget at a place
        // over a ground at hE (reference m), water share 0..1, BL depth ziE (reference m above the ground), wind uE (reference m/s); the
        // parcel's q relaxes as q_new = q* + (q - q*) exp(-beta k dt_ref)
        internal static void BlSource(ClimateTable c, double latRad, double hE, double water, double ziE, double uE, out double k, out double qStar)
        {
            double w = water < 0.0 ? 0.0 : (water > 1.0 ? 1.0 : water);
            double h = hE < 0.0 ? 0.0 : hE;
            double zTop = h + ziE;
            double qFt = c.StartRh(latRad, PressureHpa(latRad, zTop), w) * SaturationQ(latRad, zTop);
            double ce = BulkCe * uE;
            double kO = (ce + EntrainmentE) / ziE;
            double fO = (ce * SeaQsFactor * SaturationQ(latRad, 0.0) + EntrainmentE * qFt) / ziE;
            double kL = 1.0 / EvapTauE;
            double fL = kL * SurfaceQ(c, latRad, hE, 0.0);
            k = w * kO + (1.0 - w) * kL;
            qStar = (w * fO + (1.0 - w) * fL) / k;
        }

        // the start value's relative humidity at the origin: wE = the level's skeleton w there (reference m/s)
        internal static double ClimateRh(ClimateTable c, double latRad, double zE, double water, double wE)
        {
            double r = c.StartRh(latRad, PressureHpa(latRad, zE), water) + RhClimW * Math.Tanh(wE / RhClimW0E);
            return r < RhClimMin ? RhClimMin : (r > RhClimMax ? RhClimMax : r);
        }

        // THE LOW LEVEL ARRIVES INSIDE THE BOUNDARY LAYER (P21C-A2 fix 1): the level-0 parcel is the BL air mass (BlEdgeE comment), so it
        // arrives at BlArrivalShare x z_i above the ground [CLAUDE: the middle of the layer], not at a fixed h + 1 km. With the fixed height
        // the parcel left the layer where z_i fell below 1 km (60-70 deg land, z_i 680 m) and the low cover switched from BL air to free-
        // tropospheric air within a few degrees: a straight zonal edge near 60 N (P21C-A2 maps). Now the arrival moves continuously with z_i.
        internal const double BlArrivalShare = 0.5;

        // the arrival height (reference m above sea level) of level m over a ground at hE; ziE the BL depth there (ClimateTable.ZiE)
        internal static double ArrivalHeightE(int m, double hE, double ziE)
        {
            double h = hE < 0.0 ? 0.0 : hE;
            double z = m == 0 ? h + BlArrivalShare * ziE : Math.Max(LevelRefM(m), h + LevelGroundClearE);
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
