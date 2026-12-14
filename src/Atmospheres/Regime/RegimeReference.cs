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
        // ---- THE CLOSURE (P21C; replaces the tuned critical RH smoothstep(RHc, 1, RH) and the unsourced texel spread): ONE measured relation
        // between the grid-box total-water ratio r = q_t / q_s and the cloud fraction, C = 0.5 (1 + tanh(A (r - B))), A = 17.0, B = 0.95
        // [SRC: Wood and Field 2000, J. Atmos. Sci. 57, 1888-1898, Eq. 3; aircraft runs of 40-80 km ("approximately 80% of the runs being
        // 50-70 km"), boundary-layer and cold cloud, "the same broad relationship is found for both warm and cold cloud", q_s weighted by
        // liquid and ice]. The same in every level and every rate class (MOISTURE-RESEARCH-CHECK C11).
        // THE SCALE (P21C-A2 F3; P21C-APPROACH2-CHECK 2): W&F's A belongs to their 40-80 km boxes (L_WF 60 km, "approximately 80% of the
        // runs being 50-70 km"); the closure here acts on what the RDF field does NOT resolve, i.e. below its effective scale L_eff. MEASURED
        // on the field (P21CCoverExplore F3, 16 key UTs, structure function of the node values): the field's variance at 118-473 km lies AT
        // the k^-2 extrapolation of the W&F point (D(d) ~ 0.0022 d / 60 km; low level 0.0045 / 0.0060 / 0.0091 / 0.0128 at 118 / 167 / 237
        // / 335 km against 0.0043 / 0.0061 / 0.0087 / 0.0123; mid and high above it) and does not fall below it at any resolved scale, so
        // L_eff = the RDF node spacing, 90 deg / 85 x 6 371 km = 117.7 km Earth-eq (density 1/9, D-RDF-3; one global density for every rate
        // class). A_L = A_WF (L_WF / L_eff)^(1/2) [SRC exponent: sigma^2 ~ L for a k^-2 total-water spectrum, Quaas, Gruetzun, Schemann and
        // Weber, ECMWF workshop 2012, pp. 95-96, "mean exponents between -1.9 and -2.1"] = 17.0 x (60 / 117.7)^(1/2) = 12.14. Named: W&F's
        // fitted width contains measurement error of the same size (q_t / q_s error 0.03-0.08, W&F p. 1892), so the scaled width carries no
        // more precision than that; the field's own large-scale exponent (D ~ d^0.6 at 335-1 345 km) is shallower than k^-2, like AIRS
        // (Kahn and Teixeira 2009, abstract).
        internal const double ClosureA = 12.14, ClosureB = 0.95;
        // q_s's phase: liquid above T0K, ice below TIceK, alpha = ((T - TIceK) / (T0K - TIceK))^2 the liquid share between, e_s = alpha e_w +
        // (1 - alpha) e_i [SRC: ECMWF IFS documentation Cy49r1 Part IV, eqs. 7.99 and 7.101, p. 136-137, Tice 250.16 K, T0 273.16 K];
        // e_i = 6.112 exp(22.46 t / (272.62 + t)) hPa, t in deg C [SRC: WMO-No. 8 (2018 prelim. ed.) Vol. I ch. 4 Annex 4.B eq. 4.B.3,
        // "Ice (-65 C to 0 C)"]; e_w Bolton 1980. P21C-A2 F2: these ARE RdfReference's (the one saturation reference of the RDF and the
        // closure); the REG_ twins stay for the regime kernel's define test.
        internal const double TIceK = Moisture.RdfReference.TIceK, T0K = Moisture.RdfReference.T0K, IceB = Moisture.RdfReference.IceB, IceC = Moisture.RdfReference.IceC;

        // ---- THE BOUNDARY LAYER (P21C; G3-CHECK 4): the low level's RDF arrival is the well-mixed layer's q (RdfReference's source); the
        // diagnosis builds the q profile of RegimeDiagnosis.BlColumn and divides it by q_s at the column's T (P21C-A2 fix 3: the mixed-layer
        // parcel T of attempt 2, dry adiabat to the LCL and moist above after Wood 2012 p. 2383, describes a saturated layer and made the
        // box ratio a threshold of the LCL height).
        // THE COUPLING CRITERION: a cloud-topped boundary layer decouples "once the surface latent heat fluxes exceed a threshold that is
        // typically 50-100 W m-2" [SRC: Bretherton and Wyant 1997, J. Atmos. Sci. 54, p. 164; p. 158 "a typical subtropical CTBL will
        // decouple when surface latent heat fluxes rise to 100 W m-2 or more"]: decoupled share D = smoothstep(LhfCoupledW, LhfDecoupledW,
        // LHF); the bulk flux LHF = rho L_v C_E U (SeaQsFactor q_s(T_0) - q) [SRC: Fairall et al. 1996, JGR 101, Eq. 2b and Eq. 3 (q_s =
        // 0.98 q_sat(T_s)); C_E "1.11 x 10-3" (abstract p. 3747), "1.1 x 10-3 +- 15%" (p. 3750)]; U the skeleton's surface wind, T_0 the air
        // at the surface for T_s [CLAUDE: no sea-air difference is carried].
        internal const double LhfCoupledW = 50.0, LhfDecoupledW = 100.0, BulkCe = Moisture.RdfReference.BulkCe, SeaQsFactor = Moisture.RdfReference.SeaQsFactor;
        // THE DECOUPLED LAYER'S DRYING: q at the BL top = q_BL + alpha_q (q_FT - q_BL) [SRC: Wood and Bretherton 2004, J. Climate 17, Eq. 5;
        // Table 2 medians alpha_q: stratocumulus regions 0.18 / 0.13, trade-cumulus regions 0.32 / 0.27 -> 0.155 coupled, 0.295 decoupled,
        // blended by D]; q_FT = RH_mid x q_s at the low level's height [CLAUDE: the free troposphere just above the inversion read from the
        // mid level's RH]. The low cloud of the closure is stratiform (Sc / St) in the coupled share and cumulus in the decoupled share
        // (P20B-CHECK A3.3 / C4: the stability splits Cu from Sc; Klein and Hartmann 1993 / Wood and Bretherton 2006 cited there).
        internal const double AlphaQCoupled = 0.155, AlphaQDecoupled = 0.295;
        // ---- THE EDMF TWO-MODE CLOSURE OF THE LOW LEVEL (P21C-A2 step 3; D-P21C-3 (3); P21C-LOWCLOSURE-DESIGN 3 with the CHECK's fixes):
        // one double PDF per box, A_c = A_up f_up + A_K f_K [SRC: Neggers 2009, JAS 66, Part II eq. 4, p. 1491]: the environment
        // (diffusive) mode is the W&F closure above, weighted by A_K = 1 - A_up, A_up = EdmfUpdraftArea 0.10 the total updraft area [SRC:
        // Neggers, Koehler and Beljaars 2009, JAS 66, Part I, Table A2]; the moist-updraft mode's area a_u2 = (delta / h) / (2 p + 1), p =
        // EdmfP 2.2 [SRC: Part I eq. 15, p. 1472, "a constant of proportionality obtained from LES"], delta = min(delta_tr, delta_cl) (eq.
        // 16), delta_cl = EdmfGammaCl (z_top - z_lcl) (eq. 18, gamma 0.15 "calibrated to LES results"), delta_tr = w* / N from (g /
        // Theta_0)(d theta_v / dz)|_h delta_tr^2 = w*^2 (eq. 3, p. 1469, the gradient "over the lowest half of the cloud layer"); w* = (h B_s)
        // ^(1/3), B_s = (g / theta_v) 0.61 theta LHF / (rho L_v) [SRC: Neggers et al. 2004, MWR 132, eq. 15, p. 2528; the moisture term
        // textbook]; the sensible heat flux is 0 [CLAUDE: no sea-air temperature difference is carried; a lower bound, w* ~ B_s^(1/3)];
        // h = the LCL height above the ground and z_top = z_i [CLAUDE: substitutes for the test parcel's mixed-layer top and cloud top;
        // the mean air's LCL is biased HIGH against the test parcel's]; the updraft mode's saturated share f_up = EdmfFUp 1 [SRC-limit:
        // Part II p. 1493, for small a_u2 "the updraft PDF corresponds to a Dirac delta function and the normalized saturation deficit
        // in (6) reduces to a Heaviside step function"]; projection to cover factor 1 (P21C-LOWCLOSURE-CHECK 1.3). a_u2 is capped at A_up
        // [CLAUDE: the moist updrafts are part of the updraft area]. The updraft mode is cumulus; mid / high carry a_u = 0 (no deep-mode
        // weight is sourced) and A_up = 0 there, i.e. the same formula with the parameter at zero.
        internal const double EdmfUpdraftArea = 0.10, EdmfP = 2.2, EdmfGammaCl = 0.15, EdmfFUp = 1.0;
        // the LCL's search span above the ground (reference m) [CLAUDE: numerical; a surface RH of ~0.6 puts the LCL ~1.5 km up]
        internal const double LclSpanE = 5000.0;

        // ---- organised ascent: the share of a level's cloud that is a sheet (Cs / As) and the deep layer ascent that makes Ns [CLAUDE]:
        // reference m/s at which the share reaches 1 (the skeleton's frontal slabs reach WFrontE 0.03 m/s ref)
        internal const double WSheetE = 0.02, WNsE = 0.03;
        // Cc as a share of the non-sheet cirriform cloud [CLAUDE; EWH11 gives one cirriform group only, P14 T1-4]
        internal const double CcShare = 0.1;

        // ---- stability (EIS, Wood & Bretherton 2006, J. Climate 19, Eq. 4 p. 6428: EIS = LTS - Gamma_m^850 (z700 - LCL), Gamma_m^850 at the
        // mean of T0 and T700) [SRC]. (P21C removed the per-texel floor CF = 0.14 + 0.060 EIS: a fit to regional seasonal means of stratiform
        // cloud "Cumulus clouds are not included" (p. 6430), applied per texel over all water it overrode the coupling split.)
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
        // the cumulus top's span by the buoyancy index K (CuDepthSpanE x smoothstep(-ShallowSpanK, ShallowSpanK, index)) and the low level's
        // wetness smoothstep(BlMoistLo, BlMoistHi, RH_low) of the drizzle rate [CLAUDE]. (P21C: the cumulus AMOUNT is the decoupled share of
        // the closure's low cloud; the former drive CuMax x smoothstep(-ShallowSpanK, 0, index) x (1 - S) x wetness is gone.)
        internal const double ShallowSpanK = 12.0, BlMoistLo = 0.5, BlMoistHi = 0.9;
        // Cb amounts at full drive [CLAUDE; EWH11 Cb 4 / 6 % land / ocean]
        internal const double CbFreeMax = 0.20, CbOrgMax = 0.70;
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

        // ---- physical constants (textbook)
        internal const double G = 9.81, Cp = 1004.0, Rd = 287.0, Rv = 461.5, Lv = 2.5e6, Kappa = 0.2857;
    }
}
