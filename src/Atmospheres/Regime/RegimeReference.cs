namespace ReDefinition.Atmospheres.Regime
{
    // THE CONSTANTS OF THE REGIME DIAGNOSIS (S0-PLAN P20 "10 genera amount / base / top / tau_E, precipitation with rain / snow fraction,
    // fog"; P2-v4 4.0 point 3, 4.2 R8 / R17 / R21, I1). Reference-equivalent (Earth) units unless named "body"; body heights = reference /
    // s_v. Origin per line:
    //   [SRC]     read at the source, the source named (P14-TARGETS rows or the P20 reading);
    //   [PORT]    taken over from the old generator (PRE-P18-OLD-WEATHER-CHECK P20 row), with its old status (coarse calibration);
    //   [CLAUDE]  Claude's proposal, no source: refitted in WP12 and judged by T1 (P22), like P18 / P19's constants.
    // Every value is a const (no mutable static). The HLSL twin of the diagnosis is P20b's; it will carry the same names as #define REG_<name>.
    internal static class RegimeReference
    {
        // ---- the RH -> amount closure per level (low 1 km above h_eff, mid 5 km, high 9 km: RdfReference's levels) [PORT: CoverBudget.Fraction,
        // smoothstep(RHc, 1, RH); the ported RHc 0.72 / 0.60 / 0.50 were "coarse calibration" on the old humidity law. CLAUDE: ONE step on
        // the RDF humidity of P19 after the R2 fixes (P20A-CHECK F4; ported values: total 0.363, GOCCP classes low / mid / high 0.206 /
        // 0.204 / 0.212 against 0.372 / 0.182 / 0.329): low and high lowered toward their class targets, mid kept; refitted in WP12]
        internal const double RhcLow = 0.60, RhcMid = 0.60, RhcHigh = 0.40;
        internal static double Rhc(int level) { return level == 0 ? RhcLow : (level == 1 ? RhcMid : RhcHigh); }

        // ---- organised ascent: the share of a level's cloud that is a sheet (Cs / As) and the deep layer ascent that makes Ns [CLAUDE]:
        // reference m/s at which the share reaches 1 (the skeleton's frontal slabs reach WFrontE 0.03 m/s ref)
        internal const double WSheetE = 0.02, WNsE = 0.03;
        // Cc as a share of the non-sheet cirriform cloud [CLAUDE; EWH11 gives one cirriform group only, P14 T1-4]
        internal const double CcShare = 0.1;

        // ---- stability (EIS, Wood & Bretherton 2006, J. Climate 19, Eq. 4 p. 6428: EIS = LTS - Gamma_m^850 (z700 - LCL), Gamma_m^850 at the
        // mean of T0 and T700) [SRC]; LOW CLOUD AND EIS: "CF = a + b x EIS, where a = 0.14 +- 0.06 and b = 0.060 +- 0.010 K-1" (p. 6431, ocean
        // stratus regions) [SRC]; ITS PER-TEXEL USE as the floor of the low stratiform amount over all water x the BL wetness is a Claude
        // application of a fit to regional / seasonal means [CLAUDE]
        internal const double WbA = 0.14, WbB = 0.060;
        // the stability weight S = smoothstep(StableLoK, StableHiK, EIS) for Sc / St and the suppression of convection [CLAUDE]
        internal const double StableLoK = 2.0, StableHiK = 8.0;
        // the St share of the low stratiform cloud: StShareMax x smoothstep(StLoK, StHiK, EIS) [CLAUDE; EWH11 ocean St 13 / Sc 22]
        internal const double StShareMax = 0.4, StLoK = 2.0, StHiK = 8.0;
        // the free troposphere under the weak temperature gradient (concept: Sobel, Nilsson and Polvani 2001, not read here) [CLAUDE]: below
        // WtgLoDeg the 700 hPa temperature is the equator's column's, blending to the local column at WtgHiDeg
        internal const double WtgLoDeg = 25.0, WtgHiDeg = 40.0;
        // the LCL: 125 m per K of dewpoint depression (Lawrence 2005, BAMS 86, as commonly quoted; NOT read here) [CLAUDE until read]
        internal const double LclPerK = 125.0;

        // ---- convection (moist static energy, textbook: h = cp T + g z + Lv q)
        // CAPE-equivalent = g (dT / T_m) x CapeDepthE, dT the surface parcel's excess over the saturated environment at the mid level after
        // the moist-adiabatic factor [CLAUDE: a one-layer estimate, named "equivalent"]
        internal const double CapeDepthE = 5000.0;
        // deep convection: drive smoothstep(0, CapeDeepJ, CAPE) x smoothstep(MidMoistLo, MidMoistHi, RH_mid) [CLAUDE]
        internal const double CapeDeepJ = 1500.0, MidMoistLo = 0.3, MidMoistHi = 0.8;
        // shallow cumulus: smoothstep(-ShallowSpanK, 0, buoyancy index K) x (1 - S) x smoothstep(BlMoistLo, BlMoistHi, RH_low) [CLAUDE]
        internal const double ShallowSpanK = 12.0, BlMoistLo = 0.5, BlMoistHi = 0.9;
        // amounts at full drive [CLAUDE; EWH11 Cu 5 / 13, Cb 4 / 6 % land / ocean]
        internal const double CuMax = 0.30, CbFreeMax = 0.20, CbOrgMax = 0.70;
        // organised deep convection from the skeleton's MCS / squall / TC ascent at the mid level: full at WOrgE m/s ref [CLAUDE]
        internal const double WOrgE = 0.05;
        // anvil cirrus per unit of Cb amount (Ci added, capped by the clear high sky) [CLAUDE; P20b's cell list sets the anvil band proper]
        internal const double AnvilPerCb = 1.5;

        // ---- bases above the effective ground, land / ocean (EWH11 Table 1, p. 5917, "Base height (meters above surface)") [SRC]:
        // St 500 / 400, Sc 1000 / 600, Cu 1100 / 600, Cb 1000 / 500
        internal const double StBaseLand = 500.0, StBaseOcean = 400.0, ScBaseLand = 1000.0, ScBaseOcean = 600.0;
        internal const double CuBaseLand = 1100.0, CuBaseOcean = 600.0, CbBaseLand = 1000.0, CbBaseOcean = 500.0;
        // layer depths and the mid / high heights (above sea level, inside the CALIPSO-GOCCP class bounds 3.2 / 6.5 km of P14 T1-2) [CLAUDE]
        internal const double StDepthE = 400.0, ScDepthE = 400.0, CuDepthMinE = 500.0, CuDepthSpanE = 1500.0;
        internal const double NsBaseE = 900.0, NsTopE = 6000.0;
        internal const double AcBaseE = 3300.0, AcTopE = 3900.0, AsBaseE = 3500.0, AsTopE = 5800.0;
        internal const double CcBaseE = 7000.0, CcTopE = 7500.0, CsBaseE = 7000.0, CsTopE = 9500.0, CiBaseE = 8000.0, CiTopE = 9800.0;
        // Cb top: CbTopMinE + CbTopSpanE x the deep drive, at most the tropopause (RdfReference.TropopauseE) [CLAUDE]
        internal const double CbTopMinE = 6000.0, CbTopSpanE = 5000.0;
        // mid / high layers keep this clearance above the effective ground [CLAUDE; RdfReference.LevelGroundClearE]
        internal const double GroundClearE = 1000.0;
        // the boundary-layer depth where no Sc / St / Cu top sets it [CLAUDE]
        internal const double BlDepthDefaultE = 1000.0;

        // ---- in-cloud optical depth per genus: the MEAN tau of Hahn, Rossow and Warren 2001, J. Climate 14, Table 3 p. 19, "all" cases,
        // land / ocean (D-P14-1 (4); P14 T1-5) [SRC]: Ci 5 / 4 (Ci, Cc, Cs: the cirriform group), Ac/As 9 / 5, Ns 24 / 19, Cb 11 / 6, Cu 6 / 4,
        // Sc 11 / 7, St 18 / 12. Linear in the water share. tau is unchanged by the extinction rule E-a (D9-TEXT).
        internal static void TauLandOcean(int genus, out double land, out double ocean)
        {
            switch (genus)
            {
                case 0: case 1: case 2: land = 5.0; ocean = 4.0; return;
                case 3: case 4: land = 9.0; ocean = 5.0; return;
                case 5: land = 24.0; ocean = 19.0; return;
                case 6: land = 11.0; ocean = 7.0; return;
                case 7: land = 18.0; ocean = 12.0; return;
                case 8: land = 6.0; ocean = 4.0; return;
                default: land = 11.0; ocean = 6.0; return;
            }
        }

        // ---- precipitation (mm/h, real, unscaled: C9)
        // stratiform: EffStrat x rho0 x dq_s(Ns base -> top) x w_mid+ x 3 600 x Ns [CLAUDE: efficiency; the condensation is textbook]
        internal const double EffStrat = 0.5, AirDensity0 = 1.0;
        // in-cloud convective rates: Cb CbRainMmH x the mid-level moisture; Cu congestus CuShowerMmH x the deep drive [CLAUDE]
        internal const double CbRainMmH = 10.0, CuShowerMmH = 2.0;
        // drizzle from Sc / St: DrizzleMmH x the low-level wetness (below P14's 0.2 mm/h rain threshold by construction) [CLAUDE]
        internal const double DrizzleMmH = 0.03;

        // ---- precipitation type: Bourgouin 2000, Wea. Forecasting 15, 583-592, read 12-12 [SRC]:
        // area = cp Tbar ln(theta_top / theta_bottom) (Eq. 2, p. 586; OUR READING: T - 273.15 K, the area between the 0 C isotherm and the
        // profile as the text defines it); one surface positive area: snow PA < 5.6, mix 5.6-13.2, rain > 13.2 J/kg (Eq. 5, p. 588); a warm
        // layer aloft over a surface negative area: ice pellets NA > 66 + 0.66 PA, freezing rain NA < 46 + 0.66 PA, mix between (Eq. 4, p. 587);
        // a warm layer aloft below 2 J/kg melts nothing (p. 588); NA > 600 J/kg: snow (p. 590). Inside the mix zones the fractions are linear
        // [CLAUDE: the paper names the zone, not the split].
        internal const double BgSnowPa = 5.6, BgRainPa = 13.2, BgAloftMinPa = 2.0, BgIpA = 66.0, BgFzraA = 46.0, BgSlope = 0.66, BgSnowNa = 600.0;
        // the profile: the skeleton's thermal anomaly at the surface fading to 0 at AnomTopE; a warm-front nose WarmNoseK x WarmFront centred at
        // WarmNoseZE with half-width WarmNoseWE above a surface cooled by half of it [CLAUDE]; layer step and top of the type integration
        internal const double AnomTopE = 3000.0, WarmNoseK = 10.0, WarmNoseZE = 1200.0, WarmNoseWE = 600.0, ProfileDzE = 100.0, ProfileTopE = 6000.0;

        // ---- fog (P2-v4 R21: radiation, advection and frontal fog; fog top and visibility V, unscaled) [CLAUDE unless named]
        // RH_low thresholds; advection fog over water under a warm anomaly (K); radiation fog over land in light wind (m/s ref) and clear sky,
        // times the night's share of the day (S0 stubs the diurnal cycle, WP8: daily mean 0.5)
        internal const double FogRhLo = 0.95, FogRadRhLo = 0.92, FogWarmK = 3.0, FogCalmE = 3.0, FogNightShare = 0.5;
        // fog depth (reference m, height rule / s_v) and visibility: WMO fog = visibility below 1 km (WMO vocabulary) [SRC for the 1 km];
        // 100 m at a full fog index, 50 km without fog [CLAUDE]
        internal const double FogDepthE = 200.0, FogVisOnsetM = 1000.0, FogVisDenseM = 100.0, ClearVisM = 50000.0;

        // ---- the closure's texel mean: 5-point Gauss-Legendre over RH +- sqrt(3) x spread [PORT: CoverBudget.LevelFractionMean]
        internal static readonly double[] GlX = { -0.9061798459386640, -0.5384693101056831, 0.0, 0.5384693101056831, 0.9061798459386640 };
        internal static readonly double[] GlW = { 0.2369268850561891, 0.4786286704993665, 0.5688888888888889, 0.4786286704993665, 0.2369268850561891 };

        // ---- physical constants: D-MOD-1 G3 moved g, c_p, R_d, kappa (the air) and L_v, R_v (the condensable) into the body's composition
        // table (BodyParameters/Composition.cs: CompositionTable, Condensable; Earth / water values unchanged)
    }
}
