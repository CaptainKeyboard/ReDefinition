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
        // AT 170 NODES (GEN-1 item 3; GENERATOR-DESIGN rev 3 5.6, check F8; RdfGrid 170 nodes per face edge, spacing 90 / 170 deg = 58.9 km
        // Earth-eq): the same structure-function run at 170 nodes (GenLookExplore step 0b (3), 3 keys) puts the low level at 0.88-0.95 of
        // the k^-2 line at 59 / 84 / 118 km (on it within W&F's own error), the mid level above it from 59 km (17.0 (60 / 59)^(1/2) = 17.1),
        // the high level from 89 km (13.9): L_eff = the node spacing for the low and mid classes, A = 17.0 x (60 / 58.9)^(1/2) = 17.16
        // (the design's "17.2"). One value for every class as before (the high level's 13.9 is named, not applied).
        internal const double ClosureA = 17.16, ClosureB = 0.95;
        // THE SATURATING CUMULUS LAW (GEN-1 item 3; GENERATOR-DESIGN rev 3 5.3, check F6, deviation from P21C's "Cu = the decoupled share of
        // the closure's low cloud"): Cu = CuSatCover (1 - exp(-x / CuSatCover)) (1 - Cb), x = the closure's cumuliform share fLs D_form.
        // Anchors as GENERATOR-DESIGN 1 / 5.3 quote them: trade-cumulus cloud cover 0.31 (0.38 with rain) [V: Nuijens et al. 2014]; cloud-
        // base cover 0.054 [V: Vogel et al. 2022]; x 0.60 maps to 0.33, x 0.30 to 0.22. [CLAUDE: the shape and C_s 0.45]
        internal const double CuSatCover = 0.45;
        // q_s's phase: the body's condensable's mixed-phase reference (Condensable.SaturationRefHpa; water: IFS Cy49r1 eqs. 7.99 / 7.101,
        // WMO-No. 8 4.B.3), the one saturation reference of the RDF and the closure (P21C-A2 F2).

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
        // the stability weight S = smoothstep(StableLoK, StableHiK, EIS) for Sc / St and the low cloud's form [CLAUDE]. (P21D, D-P21D-1..3: S
        // no longer gates the free deep drive: EIS is a predictor of marine low-cloud amount (Wood and Bretherton 2006), not a convection
        // gate; the parcel test and M(r) carry the stability and the free troposphere's dryness. NAMED INCONSISTENCY that remains: EIS takes
        // T700 from the equator's column below WtgLoDeg (the WTG blend below), the parcel test (RegimeDiagnosis.Convective) the LOCAL
        // column at 5 km; the removal does not reconcile the two columns.)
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
        // deep convection: the law smoothstep(0, CapeDeepJ, CAPE) x the moisture factor M(r) on the column relative humidity
        // r = W / W* (RegimeDiagnosis.ColumnRh), PROPORTIONAL to the source's own quantity, the mean daily rain of a column at r:
        //   M = min(1, P_d(r) / P_full), P_d = exp[a_d (r - r_d)] mm/day.
        // [SRC] Bretherton, Peters and Back 2004, J. Climate 17, 1517-1528: eq. (1) p. 1519, a_d = 15.6, r_d = 0.603 (bin-mean daily
        // SSM/I rain over 2.5 deg ocean boxes, 20S-20N, 1998-2001); P_full = 8 mm/day, their "heavily precipitating" days (p. 1521: "days
        // with P exceeding 8 mm day-1 ... should typically have 0.75 < W/W* < 0.8"; also p. 1518, Fig. 1, the regions above 8 mm/day): a
        // column of a heavily precipitating day is a FULL-DENSITY deep-convective column (D = 1 = ObjectsPerDomain) [CLAUDE: that
        // identification]. M = 1 from r = r_d + ln(8) / a_d = 0.736.
        // [CLAUDE] the law is applied beyond its fit: over land, at every latitude, and on the RDF / template column RH of this body. In cold
        // 50-70 deg columns the template's column RH gives M ~ 0.75 (P21C-R7-CHECK (a)); there the CAPE factor of the trigger's spread
        // (below) decides, not the fit of the law to cold columns.
        // (D-P21C-5 (A) / D-P21C-7: replaces the unsourced smoothstep(0.3, 0.8, RH_mid) and then the [CLAUDE] mapping P_d / (P_d + 1 mm/day),
        // which saturated: 1 399 of 1 902 alive cells at drive > 0.75, P21C-R6-CHECK 1.)
        // THE CAPE RAMP's END (P21D, P21D-DESIGN-CHECK F1; fixed before the first T0 probe): [SRC] Westermayer, Groenemeijer, Pistotnik,
        // Sausen and Faust 2017, Meteorol. Z. 26, 59-70, section 3.2 p. 62 and Fig. 4a p. 63: the relative frequency of lightning in
        // ERA-Interim environments over Europe (EUCLID 2008-2013) "increases with increasing CAPE, however only up to ~800 J kg-1. Between
        // 800 J kg-1 and 2800 J kg-1 fL is approximately constant at ~0.2"; abstract p. 59 / conclusion 1 p. 67: "CAPE of 200-400 J kg-1 is
        // sufficient". CapeDeepJ = 800 J/kg: the CAPE at which the trigger law saturates [the smoothstep's shape between 0 and 800 is
        // CLAUDE's; the source's CAPE is a 50-hPa-above-ground parcel's, ours the one-layer equivalent above, named]. (Former value 1 500
        // [CLAUDE].)
        internal const double CapeDeepJ = 800.0, DeepRhSlope = 15.6, DeepRhOnset = 0.603, DeepRainFullMmDay = 8.0;
        // THE TRIGGER OVER THE UNRESOLVED SPREAD (P21D, D-P21D-1..3): the free deep drive is the EXPECTED VALUE of the law above over a
        // bivariate Gaussian of the surface parcel's moist-static-energy excess Delta h and the column RH r about the generator's own column,
        // with class offsets, spreads and correlation from NCEP/NCAR R1 minus the generator's resolved part (ClimateTable.TriggerOceanDerived;
        // RegimeDiagnosis.DeepDrive). [SRC concept] statistical (Gaussian) cloud schemes: the share of a box where a variable exceeds its
        // threshold from the mean over the sd (Sommeria and Deardorff 1977; Mellor 1977: NOT read here, as commonly cited) [CLAUDE: applied to
        // the trigger, the bivariate form]. The Delta h integral in closed form (Gaussian partial moments, derived here; P21DTriggerTests
        // checks it against quadrature). THE r INTEGRAL: composite 5-point Gauss-Legendre [SRC: Abramowitz and Stegun 1964, Table 25.4, n = 5]
        // over the standard normal variable of r on [-TrigZMax, TrigZMax], split at 0 and at the kink of M(r) (its cap at r = DeepRhOnset +
        // ln(DeepRainFullMmDay) / DeepRhSlope), renormalised to the rule's own Gaussian mass. (Deviation from P21D-DESIGN.md 3.2's 5-node
        // Gauss-Hermite, measured before T0: against a 2-D quadrature over 400-600 random inputs the Gauss-Hermite rule erred by up to 0.10
        // in D (5 nodes; 0.023 with 20), because M's cap is a kink; the split rule by <= 9.3e-4, inside the design's own 2e-3 bar T4 (b).)
        // [CLAUDE: TrigZMax 4, the Gaussian mass beyond it 6.3e-5]
        internal static readonly double[] GlX = { -0.9061798459386640, -0.5384693101056831, 0.0, 0.5384693101056831, 0.9061798459386640 };
        internal static readonly double[] GlW = { 0.2369268850561891, 0.4786286704993665, 0.5688888888888889, 0.4786286704993665, 0.2369268850561891 };
        internal const double TrigZMax = 4.0;
        // THE PRE-REJECTION'S QUADRATURE FACTOR (WeatherCellList.MayDrive): the rule above can overshoot the exact trigger probability
        // P(Delta h' > 0) = Phi(mu / Sh) of a parcel; measured over mean -40..6 sd, |Rho| <= 0.96 and every kink position: at most a factor
        // 1.27 (P21D build log). The bound takes 2 [CLAUDE: the next integer above the measured worst case]; the table's Rho is clamped to
        // +-TrigRhoMax, the range of that measurement.
        internal const double TrigBoundFactor = 2.0, TrigRhoMax = 0.95;
        // the cumulus top's span by the buoyancy index K (CuDepthSpanE x smoothstep(-ShallowSpanK, ShallowSpanK, index)) and the low level's
        // wetness smoothstep(BlMoistLo, BlMoistHi, RH_low) of the drizzle rate [CLAUDE]. (P21C: the cumulus AMOUNT is the decoupled share of
        // the closure's low cloud; the former drive CuMax x smoothstep(-ShallowSpanK, 0, index) x (1 - S) x wetness is gone.)
        internal const double ShallowSpanK = 12.0, BlMoistLo = 0.5, BlMoistHi = 0.9;
        // Cb amounts at full drive [CLAUDE; EWH11 Cb 4 / 6 % land / ocean]. P22 round 2 (option A', D-P22-R2-1): the free Cb AMOUNT stays
        // CbFreeMax x the deep drive, floored at the steered cells' core share where a cell is (CellSteering); free Cb no longer rains (the
        // steered cells carry the free deep rain). D-P20-3 (2)'s Cb amount part stays open; exit = a like-for-like Cb comparator (EWH11 sky
        // cover vs model area), then the cells steer the Cb amount.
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
        // Cb top: CbTopMinE + CbTopSpanE x the CONDITIONAL deep drive (the law's expected value given that the parcel is triggered, P21D
        // fix F5: a triggered storm is a full storm, its top does not shrink with the trigger's probability), at most the tropopause
        // (RdfReference.TropopauseE) [CLAUDE]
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

        // ---- precipitation (mm/h, real, unscaled: C9) (P22 round 2, D-P22-R2-1 / D-P22-R2-2; design .local/work/s0/p22-round2/DESIGN.md
        // rev 3 with the checks DESIGN-CHECK.md F1-F9 and DESIGN-CHECK-REV3.md R1-R8)
        // THE CONDITIONAL RAIN RATES of tropical precipitation [SRC: Schumacher and Houze 2003, J. Climate 16, 1739-1756, Table 1 p. 1747,
        // TRMM PR 20N-20S 1998-2000]: convective land 10.2, ocean 5.8 mm/h; stratiform 1.8 mm/h (land = ocean); stratiform share of the
        // raining area 73 % (all; 75 land, 72 ocean). EARTH-INTERIM (D-REVIEW-1 (2)(b)): Earth's tropical values applied on every body and at
        // every latitude without moisture scaling; exit = scaling by the body's column moisture. Readers: the steered deep cells (core at the
        // convective rate of the anchor's surface, the stratiform ring at StratRainMmH, the ring's share of the raining area StratAreaShare),
        // the organised Cb (the convective rate of the texel's surface), and the ONE closure of NsAscentK below (its target).
        internal const double ConvRainLandMmH = 10.2, ConvRainOceanMmH = 5.8, StratRainMmH = 1.8, StratAreaShare = 0.73;
        // THE CUMULUS RAIN LAW: P_Cu = eps x E x the cumuliform share of the low cloud (Cu / (Cu + Sc + St)), E the regime's own bulk
        // evaporation (RegimeDiagnosis.Bl's latent heat flux / L_v). eps over water 0.35 [SRC value: Snodgrass, Di Girolamo and Rauber 2009,
        // J. Appl. Meteor. Climatol. 48, 464-483, abstract: 31-39 % of the wintertime ocean-surface latent heat flux returned as rain within
        // the trade-wind layer near Barbuda; CLAUDE application to every Cu-topped texel, Earth-interim]; over land 0 [CLAUDE: no source -> no
        // term; exit = a sourced land efficiency plus a soil-moisture limit in the bulk flux, RegimeDiagnosis.Bl, whose land E assumes a wet
        // surface]. Linear in the water share.
        internal const double CuRainEffOcean = 0.35, CuRainEffLand = 0.0;
        // THE Ns RAIN LAW (P2-v4 R21 kept, "rate = efficiency x condensation"; D-P22-R2-2): occurrence = the Ns share (WMO International
        // Cloud Atlas 2.3.6.1 nimbostratus: "more or less continuously falling rain or snow, which, in most cases, reaches the ground");
        // in-cloud rate r_Ns = NsAscentK x rho x dq_s(Ns base -> Ns top) x 3 600 mm/h on the body's own column (rho the air density at the Ns
        // layer's middle height). NsAscentK (m/s) stands for R21's efficiency x w_mid: CLOSED ONCE so that Earth's tropical column (NCEP/NCAR
        // R1 MAM+SON 2013-2022, 20S-20N ocean; tools/p22_ns_closure.py, tests/.../Regime/P22/ns_closure_derivation.md) gives StratRainMmH
        // (P22RainLawTests recomputes it). EARTH-INTERIM, the only bridged input of R21: the skeleton's frontal ascent at L0 is ~30x too weak
        // (R17 / WP5); exit = NsAscentK -> efficiency x w_mid once R17 / WP5 sources the frontal ascent; that exit re-validates the T1-4 Ns
        // amount (WNsE) and the T1-3 occurrence. (Replaces EffStrat 0.5 [CLAUDE] x rho0 1.0 x w_mid.)
        internal const double NsAscentK = 0.05335;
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

        // ---- physical constants: D-MOD-1 G3 moved g, c_p, R_d, kappa (the air) and L_v, R_v (the condensable) into the body's composition
        // table (BodyParameters/Composition.cs: CompositionTable, Condensable; Earth / water values unchanged)
    }
}
