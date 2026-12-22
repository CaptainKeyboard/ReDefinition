using System;
using ReDefinition.Atmospheres.BodyParameters;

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
        // THE SNAPSHOT LATTICE [CLAUDE, P19 choice C1]: every RK2 stage time of a step sits on this lattice (steps are rounded to multiples
        // of two lattice spacings), so the catalogue is built only at lattice UTs, once per lattice UT, and reused by every keyframe whose
        // window holds it. G6: the body's pack lattice (TimeBase.WeatherLattice.PackSeconds; Kerbin 150 s, the schedule's Lattice).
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
        // D-MOD-1 G2: the environment is the BODY's column (GeneratorColumn: the A3 reference column anchored at the game's daily-mean
        // surface temperature, P1-v3 2.3), no longer the Earth zonal stand-in (300 - 45 sin^2(lat) K, 6.5 K/km, 1013.25 hPa).
        // tropopause = the skeleton's troposphere (11 km) [DynamicsReferenceTable.TroposphereE, Earth reference; the column's top]; the parcel is
        // kept between h_eff and it
        internal const double TropopauseE = 11000.0;
        // D-MOD-1 G3: the saturation law is the body's CONDENSABLE's (Condensable: the Magnus fit about T0, epsilon; water = Bolton 1980 eq.
        // 10, 6.112 / 17.67 / 243.5 hPa / - / K), mixing ratio q_s = eps e_s / (p - (1 - eps) e_s).
        // THE ONE SATURATION REFERENCE (P21C-A2 F2; P21C-APPROACH2-CHECK 1.4): the RDF's condensation cap, its arrival RH, the start and
        // surface tables and the closure all use the condensable's MIXED-PHASE e_s (Condensable.SaturationRefHpa: for water the IFS Cy49r1
        // Part IV eqs. 7.99 / 7.101 blend of Bolton over water and WMO-No. 8 4.B.3 over ice between 250.16 and 273.16 K) [SRC]. Before A2 the
        // RDF saturated over WATER at every temperature and so held air at RH_i up to ~1.8 at 205 K; real cirrus relaxes to RH_i ~1.0-1.14
        // (Luo et al. 2012, J. Climate 25, p. 1343). No nucleation threshold above ice saturation is applied (none sourced here).

        // ---- sources (P2-v4 4.0 point 2 "evaporation by surface type and air-sea difference"). THE WELL-MIXED BOUNDARY LAYER (P21C;
        // G3-COVER-SPLIT V2, G3-CHECK 4): inside the boundary layer the parcel's q relaxes toward the SURFACE air's q, RH_sfc x q_s(surface)
        // (conserved q of a well-mixed layer: Wood 2012, MWR 140, p. 2383 "near-constant conserved variables, a near-dry adiabatic lapse rate
        // below cloud"), RH_sfc from ClimateTable.SurfaceRh (NCEP-1 sigma 0.995 per band, ocean / land, deserts inside the land bands) [SRC].
        // P21C-A2 F1: the source acts on the BOUNDARY-LAYER AIR MASS below z_i, the depth from ClimateTable.ZiE (per reference band and
        // surface: the GNSS radio-occultation PBL climatology, see there), not a fixed 1 500 m. The level-0 parcel below z_i IS that air mass:
        // its q is the sub-cloud mixed layer's q_BL; the vertical structure inside the layer (well mixed up to the LCL, the alpha_q drying from
        // the LCL to z_i) is the diagnosis' (RegimeDiagnosis.BlColumn), so the level-0 "RH" in the environment column is no RH of a height and
        // is never judged as one (the moisture gate reads the diagnosis' profile). The fade BlEdgeE above z_i [CLAUDE: a C1 edge]; the
        // e-folding time EvapTauE [CLAUDE: one Earth-eq day; the bulk estimate z_i / (C_E U) = 1 500 m / (1.1e-3 x 7.1 m/s) ~ 2.2 days (C_E:
        // Fairall et al. 1996, JGR 101, p. 3747; U: the trades' 10 m speed, the root of ClimateWindSource's "m2 10m" row at 15 deg, sqrt(51.1
        // m2/s2) = 7.1 m/s; the scalar-speed row this cited before is gone) is of that order].
        internal const double BlEdgeE = 500.0, EvapTauE = 86400.0;
        // THE BULK MIXED-LAYER MOISTURE BUDGET OVER WATER (P21C-A2 step 2; D-P21C-3 (2); P21C-LOWCLOSURE-CHECK 4 (B)): z_i dq/dt = C_E U
        // (SeaQsFactor q_s(SST) - q) + E (q_FT - q): the surface flux [SRC: Fairall et al. 1996, JGR 101, Eq. 2b and Eq. 3 (q_s = 0.98
        // q_sat(T_s)); C_E "1.1 x 10-3 +- 15%" (p. 3750)] and the entrainment of free-tropospheric air at the BL top [SRC: Nuijens et al.
        // 2015, JAMES 7, eq. 1-2, p. 1755, the mixed-layer budget dh/dt = E - M + w_h with E "<~ 1 cm s-1"; the VALUE EntrainmentE 0.5 cm/s
        // is the middle of that range, CLAUDE]. U = the level-0 parcel's wind (reference m/s) [CLAUDE: the BL air mass' wind for the
        // surface wind]; SST = the body column's sea-level temperature (GeneratorColumn, the game's daily mean; D-MOD-1 G2);
        // q_FT = the climatological RH just above z_i (ClimateTable.StartRh at the pressure of the BL top) x q_s there [CLAUDE: the FT air
        // the layer entrains]. Linear in q: rate k = (C_E U + E) / z_i, target q* = (C_E U SeaQsFactor q_s(SST) + E q_FT) / (C_E U + E). The
        // surface-air RH is then an OUTPUT of the budget (judged by the probe's ocean surface-RH gate against SurfaceOceanPct). OVER LAND
        // the table target with EvapTauE stays (no SST; named). A water share blends the two sources linearly in rate and flux.
        // THE ENTRAINMENT VELOCITY IS FLUX-SCALED (D-P21C-5 (B); replaces the constant EntrainmentE 0.5 cm/s of the paragraph above): the
        // zero-order-jump convective layer growing into a stratified column, E = (1 + 2A) B_0 / (N^2 z_i) [SRC: Tennekes 1973, J. Atmos.
        // Sci. 30, 558-567: the flux-ratio closure -(w'b')_zi = A B_0 with A = 0.2 and the growth of a layer into stratification; the
        // (1 + 2A) / (N^2 h) growth law is that model's quasi-steady solution (page not verified here)], with
        //   B_0 = g (1/eps - 1) C_E U dq_ref, the surface buoyancy flux of the MOISTURE flux only (1/eps - 1 = 0.61 for water)
        //   [CLAUDE simplification: the sensible-heat part g/T H/(rho c_p) is left out, since SST = the column's sea-level T gives no air-sea
        //   temperature difference. Over tropical oceans (H ~10 W/m^2, LE ~100 W/m^2) it is of the same order as the moisture part
        //   (~2.7e-4 vs ~2.0e-4 m^2/s^3, P21C-R6-CHECK 2), so B_0 and E are low by about a factor 2 there; the calibrated cover table
        //   absorbs the level], dq_ref = SeaQsFactor q_s(SST) - the climatological sea-surface q (ClimateTable.SurfaceRh ocean) [CLAUDE:
        //   the climatological deficit keeps the source linear in q, which the trace's affine composition needs],
        //   N^2 = g / StratDzE ((T_2 / T_1) (p_1 / p_2)^kappa - 1), the body column's stratification over StratDzE above z_i [CLAUDE: one
        //   kilometre], at least N2MinE [CLAUDE: N = 1e-3 1/s, a near-neutral column]. At that floor E reaches ~0.2 m/s (finite, harmless
        //   under the exponential integration, but no physical value: a body with a near-dry-adiabatic column above z_i needs its own
        //   closure; named for F10).
        // E is proportional to U like the surface flux, so their ratio does not depend on the wind: a calm layer is not dried by a fixed E
        // (P21C merge check item 1: the calm equatorial site's surface RH 0.58 at U = 0.8 m/s).
        internal const double BulkCe = 1.1e-3, SeaQsFactor = 0.98, EntrainmentA = 0.2, StratDzE = 1000.0, N2MinE = 1e-6;

        // the entrainment velocity E (reference m/s) of the flux-scaled closure (twins: RdfTraceFloat.Entrainment, HLSL RdfEntrainment):
        // ce = C_E U, qs0 = q_s(SST), rhOcean = the climatological sea-surface RH (0..1), t1 / p1 the column at the BL top, t2 / p2 StratDzE
        // higher (K, hPa)
        internal static double Entrainment(BodyWeather bw, double ce, double qs0, double rhOcean, double ziE, double t1, double p1, double t2,
            double p2)
        {
            CompositionTable a = bw.Composition;
            double n2 = a.G / StratDzE * (t2 / t1 * Math.Pow(p1 / p2, a.Kappa) - 1.0);
            if (n2 < N2MinE) n2 = N2MinE;
            double dq = (SeaQsFactor - rhOcean) * qs0;
            if (dq < 0.0) dq = 0.0;
            double b0 = a.G * (1.0 / bw.Condensable.Epsilon - 1.0) * ce * dq;
            return (1.0 + 2.0 * EntrainmentA) * b0 / (n2 * ziE);
        }

        // ---- the start value q_clim(lat, surface type, z_E, skeleton w at the origin) [P2 109]: RH_clim = the climatological RH at the
        // reference pressure of z_E (ClimateTable.StartRh, NCEP-1 MAM+SON per band and level, ocean / land) [SRC] + RhClimW tanh(w_E /
        // RhClimW0E) [CLAUDE: the origin's resolved ascent or descent, unchanged from P19], clamped [CLAUDE]
        internal const double RhClimW = 0.15, RhClimW0E = 0.02;
        internal const double RhClimMin = 0.05, RhClimMax = 0.95;

        // ---- functions (double reference; the HLSL twin has the same operations in float)

        // the environment's saturation mixing ratio (kg/kg) at (lat, zE) in the body's column (clamped to [0, TopE]) for its condensable, on
        // the one mixed-phase reference
        internal static double SaturationQ(BodyWeather w, double latRad, double zE)
        {
            GeneratorColumn c = w.Column;
            Condensable k = w.Condensable;
            double es = k.SaturationRefHpa(c.TemperatureK(latRad, zE));
            double p = c.PressureHpa(latRad, zE);
            return k.Epsilon * es / (p - (1.0 - k.Epsilon) * es);
        }

        // the float twin (RdfTraceCommon.cginc RdfQs): the column's T and ln p in float, the same operations
        internal static float SaturationQF(BodyWeather w, float lat, float zE)
        {
            GeneratorColumn c = w.Column;
            Condensable k = w.Condensable;
            float t = c.TemperatureKF(lat, zE);
            float es = k.SaturationRefHpaF(t);
            float p = Fm.Exp(c.LnPressureF(lat, zE));
            return (float)k.Epsilon * es / (p - (1f - (float)k.Epsilon) * es);
        }

        // the boundary-layer weight 0..1 of a parcel at zE above a ground at hE (reference metres)
        // ziE the boundary layer's depth there (reference m above the ground, ClimateTable.ZiE)
        internal static double BoundaryLayerWeight(double zE, double hE, double ziE)
        {
            return 1.0 - SmoothStep(ziE, ziE + BlEdgeE, zE - hE);
        }

        // THE BOUNDARY LAYER'S TABLE TARGET q (kg/kg): the surface air's q over a ground at hE (reference m), water share 0..1
        internal static double SurfaceQ(BodyWeather bw, ClimateTable c, double latRad, double hE, double water)
        {
            return c.SurfaceRh(latRad, water) * SaturationQ(bw, latRad, hE < 0.0 ? 0.0 : hE);
        }

        // THE BOUNDARY LAYER'S SOURCE (P21C-A2 step 2): the reference rate k (1/s) and the target q* (kg/kg) of the bulk budget at a place
        // over a ground at hE (reference m), water share 0..1, BL depth ziE (reference m above the ground), wind uE (reference m/s); the
        // parcel's q relaxes as q_new = q* + (q - q*) exp(-beta k dt_ref)
        internal static void BlSource(BodyWeather bw, ClimateTable c, double latRad, double hE, double water, double ziE, double uE, out double k,
            out double qStar)
        {
            double w = water < 0.0 ? 0.0 : (water > 1.0 ? 1.0 : water);
            double h = hE < 0.0 ? 0.0 : hE;
            double zTop = h + ziE;
            double pTop = bw.Column.PressureHpa(latRad, zTop);
            double qFt = c.StartRh(latRad, pTop, w) * SaturationQ(bw, latRad, zTop);
            double ce = BulkCe * uE;
            double qs0 = SaturationQ(bw, latRad, 0.0);
            double e = Entrainment(bw, ce, qs0, c.SurfaceRh(latRad, 1.0), ziE, bw.Column.TemperatureK(latRad, zTop), pTop,
                bw.Column.TemperatureK(latRad, zTop + StratDzE), bw.Column.PressureHpa(latRad, zTop + StratDzE));
            double kO = (ce + e) / ziE;
            double fO = (ce * SeaQsFactor * qs0 + e * qFt) / ziE;
            double kL = 1.0 / EvapTauE;
            double fL = kL * SurfaceQ(bw, c, latRad, hE, 0.0);
            k = w * kO + (1.0 - w) * kL;
            // no wind over pure water: no surface flux and no entrainment, the layer keeps its q (k = 0, the target is never used)
            qStar = k > 0.0 ? (w * fO + (1.0 - w) * fL) / k : 0.0;
        }

        // the start value's relative humidity at the origin: wE = the level's skeleton w there (reference m/s)
        internal static double ClimateRh(BodyWeather bw, ClimateTable c, double latRad, double zE, double water, double wE)
        {
            double r = c.StartRh(latRad, bw.Column.PressureHpa(latRad, zE), water) + RhClimW * Math.Tanh(wE / RhClimW0E);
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
