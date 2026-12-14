using System;
using AtmoSim.Core;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE KINDS OF THE SKELETON'S CATALOGUE (S0-PLAN P18 Out "LC1/LC2 with stages, anticyclones, TC (Holland + bands), MCS/squall";
    // P2-v4 4.0 point 1). Every kind is a WEATHER entity: it steers the weather state (w, wind, pressure) and is never drawn (D-FIELD-1).
    // NAMES (P18-CHECK minor item): the two extratropical kinds are named by their FRONTAL MODEL, not by the baroclinic life-cycle labels.
    // P2 101-102 lists "LC1/LC2 with Norwegian/Shapiro-Keyser stages"; whether the baroclinic life cycles LC1 / LC2 (Thorncroft, Hoskins &
    // McIntyre 1993) map onto Norwegian / Shapiro-Keyser in that order was NOT verified at a source (read attempts in P18-REPORT 0): what was
    // read (Steenburgh's lecture notes, Univ. of Utah, citing Schultz et al. 1998 and Davies et al. 1991) ties the Shapiro-Keyser T-bone and
    // fracture to downstream CONFLUENCE and the Norwegian occlusion to downstream DIFFLUENCE, with anticyclonic vs cyclonic background shear
    // as the idealised split; it states no LC1/LC2 pairing. So the code says what it builds.
    internal enum SystemKind
    {
        CycloneNorwegian = 0,
        CycloneShapiroKeyser = 1,
        SecondaryWave = 2,
        PolarLow = 3,
        SubtropicalHigh = 4,
        MigratoryHigh = 5,
        TropicalCyclone = 6,
        Mcs = 7,
        SquallLine = 8,
    }

    // THE REFERENCE VALUES OF THE SKELETON (P2-v4 3: the skeleton runs in REFERENCE-EQUIVALENT coordinates of the body's dynamicsReference;
    // physical outputs: lengths / s_h, heights / s_v, times / s_t, U = U_E s_t / s_h, w = w_E s_t / s_v). Earth reference only (S0 is Kerbin;
    // Mars and Jupiter references are WP13). Every value is a const (immutable). Its origin is named per line:
    //   [P2 n]   the plan's number (P2-v4.md line n);
    //   [OLD f]  taken over from the old generator (main 0227fc94; file:line), a look or calibration value, refitted in WP12;
    //   [CLAUDE] Claude's proposal: no source read for it (P18-REPORT section 2 lists them).
    internal static class SkeletonReference
    {
        internal const double Deg = Math.PI / 180.0;

        // ---- belts
        // the ITCZ follows 0.55 of the lagged declination [OLD Generator.cs:257]; the subtropical highs ~30 deg [P2 79-80; OLD Circulation.cs:72]
        // and the storm-track jet ~45-50 deg [P2 79-80] at 48 deg [OLD Circulation.cs:74], both shifted by 0.22 x the lagged declination
        // [OLD Generator.cs:285, 677]; the circulation lags the sun by 0.05 year [OLD BodyParams.cs:41]
        internal const double ItczSeasonFactor = 0.55;
        internal const double SubtropicalLatDeg = 30.0, JetLatDeg = 48.0, BeltSeasonFactor = 0.22;
        internal const double CirculationLagYearFraction = 0.05;
        // belt widths (rad^2) [OLD Generator.cs:1651, 1664, 1670]; the belt meander and width waves [OLD Generator.cs:1661-1671] with phase
        // speeds 3-9 m/s [OLD Generator.cs:271] taken as reference speeds
        internal const double BeltWidth2 = 0.06, SubWidth2 = 0.0256 * 1.4;
        internal const double BeltWaveSpeedMinE = 3.0, BeltWaveSpeedSpanE = 6.0;

        // ---- climatological steering wind (P2 104: a TRACK is the integral of the climatological steering field)
        // trades 7 m/s [P2 83]; storm-track steering 12 m/s at the jet latitude [CLAUDE]; poleward drift of mid-latitude systems 2 m/s and of
        // tropical systems 1.5 m/s [CLAUDE]; the rigid storm-track band from 32 deg poleward, its edge 18-32 deg, the polar fade 70-85 deg [CLAUDE]
        internal const double TradeSteerE = 7.0, StormSteerE = 12.0, PoleDriftE = 2.0, TropicDriftE = 1.5;
        internal const double RigidBandLoDeg = 18.0, RigidBandHiDeg = 32.0, PolarFadeLoDeg = 70.0, PolarFadeHiDeg = 85.0;

        // ---- climatological wind at the four I1 heights (I1Layout.WindHeightsRefM 10 / 1 000 / 3 000 / 9 000 m reference)
        // surface: trades -7 m/s at 15 deg [P2 83 "trade 7"], westerlies +7 m/s at 48 deg, polar easterlies -3 m/s at 78 deg, equatorward trade
        // component 2 m/s [CLAUDE]; jet 30 m/s at 48 deg [P2 83 "jet 30"], 12 deg wide [CLAUDE]; level factors [CLAUDE]
        internal const double JetSpeedE = 30.0, JetWidthDeg = 12.0;
        // (functions, not static arrays: an array's elements could be written; no mutable static state)
        internal static double LevelSurfaceFactor(int k) { return k == 0 ? 1.0 : (k == 1 ? 1.3 : (k == 2 ? 1.0 : 0.3)); }
        internal static double LevelJetFactor(int k) { return k == 2 ? 0.4 : (k == 3 ? 1.0 : 0.0); }

        // ---- extratropical cyclones
        // slots per hemisphere: Earth zonal wavenumber 5-8 [P2 80]; 6 slots [OLD BodyParams.cs:181]
        internal const int CycloneSlots = 6;
        // life 3-7 Earth days [P2 85] (old 4-6 days unscaled, BodyParams.cs:67-68: s_t was not applied)
        internal const double CycloneLifeMinE = 3.0 * 86400.0, CycloneLifeMaxE = 7.0 * 86400.0;
        // the scale L: log-uniform 0.26 R_E x exp(0.5261 draw) = 1 656-2 802 km reference [OLD BodyParams.cs:174, Generator.cs:313]
        internal const double CycloneScaleMinE = 0.26 * 6371000.0, CycloneScaleSpread = 0.5261;
        // empty slots 0.15, occupancy spacing 0.35 (L_i + L_j) [OLD BodyParams.cs:171]; cut-off lows 0.15 [OLD Generator.cs:314]
        internal const double CycloneEmptyShare = 0.15, CycloneSpacing = 0.35, CutOffShare = 0.15;
        // the latitude scatter 0.8 L about the jet [OLD Generator.cs:315-316], the upper clamp 74.5 deg [OLD]. THE LOWER CLAMP (P21C-A2 M2;
        // P21C-APPROACH2-CHECK 3.4; was 32 deg [CLAUDE], "so every cyclone starts inside the rigid steering band"; no plan text fixes it: P2-v4
        // 3 names only "storm tracks ~45-50 deg", S0-PLAN P18 none):
        //   surface cyclones 30 deg [SRC: Ulbrich, Leckebusch and Pinto 2009, Theor. Appl. Climatol. 96, p. 120, "Most of the SH transient
        //   activity is organized between 30 deg and 65 deg S"; Lakkis et al. 2021, Int. J. Climatol., doi:10.1002/joc.7056, "Most of the SH
        //   activity develops between 30 S and 70 S"; NH genesis latitudes (Hoskins and Hodges 2002) not reachable: unclear];
        //   cut-off lows (the head-only templates) 20 deg [SRC: Nieto et al. 2005, J. Climate 18, p. 3088, "cutoff lows southward of 20 deg"
        //   excluded for their "small probability of occurrence", main sectors 25-47.5 N (p. 3095), in NH fall the American sector's "at
        //   latitudes lower than 35 N" (p. 3097); Reboita et al. 2010, JGR 115, D17104, p. 10: three regions "covering the 15 S-50 S
        //   latitude bands"]. These are the upper-level intrusions that moisten the subtropical upper troposphere in bursts (Ryoo, Waugh and
        //   Gettelman 2008, ACP 8, p. 2647, 2649).
        //   The migratory highs keep the rigid steering band's start (RigidBandHiDeg), the reason the old clamp had.
        internal const double CycloneLatScatter = 0.8, CycloneLatMinDeg = 30.0, CutOffLatMinDeg = 20.0, CycloneLatMaxDeg = 74.5;
        // Shapiro-Keyser share of the parents [CLAUDE]
        internal const double ShapiroKeyserShare = 0.5;
        // children: polar low p 0.4 from parent age 0.2, secondary wave p 0.35 from parent age 0.4 [OLD Generator.cs:386, 400]
        internal const double PolarLowShare = 0.4, PolarLowBirthAge = 0.2, PolarLowEndAge = 0.95;
        internal const double SecondaryShare = 0.35, SecondaryBirthAge = 0.4;
        // pressure amplitude 0.025 x 101 325 Pa [OLD BodyParams.cs:166, Circulation.cs:98] x (0.85-1.4) [OLD Generator.cs:377]; front contrast
        // 4.5 K [OLD Circulation.cs:99]; slab amplitude 1.0-1.5, + 0.3 in winter [OLD Generator.cs:374-376]; envelope share 1.6 [OLD
        // SynopticTemplate.cs:20]
        // ENVELOPE AS w (P19 round 2, mass balance): weight 0.3 of the slab amplitude, core radius 1.0 L, compensating ring 2.0 L [CLAUDE;
        // the old 1.6 was a cloud-amount share, OLD SynopticTemplate.cs:20; WP12 refits]
        internal const double CyclonePressureE = 2533.0, FrontContrastK = 4.5, EnvelopeShare = 0.3, EnvelopeCoreL = 1.0, EnvelopeRingL = 2.0;
        // MASS BALANCE of w per level, snapshot and MERIDIONAL CELL (Skeleton.Balance; D-P18-2): the compensation is solved per cell of the
        // mean meridional circulation, over BalancePoints Fibonacci points, and removed where the air does not rise, with the weight
        // 1 - smoothstep(0, BalanceAscentE, w) [CLAUDE: 2 cm/s reference; the map w -> w - C weight(w) is monotone while
        // -C < BalanceAscentE / 1.5, and a cell whose raw w descends on balance gets C < 0: measured down to -0.92 cm/s ref, so 1 cm/s
        // (bound 0.67) folded the map; P18MassBalanceTests asserts the bound]. Cells (BalanceCells = 4): per hemisphere the Hadley cell from
        // the ITCZ to the subtropical edge (Vallis 2006, AOFD 11.1.3-11.1.4, p. 456-457: the Hadley cell "extends to about 30 deg", where the
        // mean meridional overturning "vanishes") and the extratropics poleward of it (Ferrel cell plus the polar cell, which Vallis calls
        // "weak and not always present": a separate polar closure over 7 % of the sphere put up to 14 cm/s of descent behind one polar
        // cyclone, measured 12-12). The edges blend over +- BalanceCellBlendDeg [CLAUDE].
        internal const int BalancePoints = 512, BalanceCells = 4;
        internal const double BalanceAscentE = 0.02, BalanceCellBlendDeg = 5.0;
        // the life window rises over 0.3 of the life and falls over the last 0.3 [OLD BodyParams.cs:192 WindowRise 0.3, Generator.cs:439]
        internal const double WindowRise = 0.3;

        // ---- anticyclones
        // subtropical highs: 3 per hemisphere [OLD BodyParams.cs:183], geometry [OLD Generator.cs:629-687]; pressure 1 500 Pa [CLAUDE]
        internal const int SubtropicalHighsPerHemisphere = 3;
        internal const double SubtropicalHighPressureE = 1500.0;
        // migratory highs in the gaps of the storm track: p 0.6, 8 deg equatorward of the jet, pressure 1 500 Pa, scale 0.8 L_min-1.2 L_max
        // [CLAUDE, NEW]
        internal const double MigratoryHighShare = 0.6, MigratoryHighLatOffsetDeg = 8.0, MigratoryHighPressureE = 1500.0;

        // ---- tropical cyclones (NEW): Holland 1980 profile [P2 46]; RMW 30-60 km reference [P2 139: 2.8-5.7 km Kerbin x 10.6]; central
        // deficit 20-80 hPa, genesis 8-20 deg, life 4-10 days, 12 longitude sectors, buckets of 10 days, genesis share 0.14 per sector and
        // bucket [CLAUDE]; bands: principal + 1-4 outer = 2-5 [D-P14-1 (3) CLAUDE]; outer band start 6-10 RMW [CLAUDE]; air density 1.15 kg/m^3
        // [CLAUDE].
        // HOLLAND B (P18 fix C1, READ): Willoughby & Rahn 2004, MWR 132, 3033-3048, p. 3040: least-squares fits of the Holland profile to 493
        // reconnaissance sorties, "The mean and standard deviation are 1.31 +- 0.36" (fit constrained to 0.5 <= B <= 2.5). The draw spans
        // the mean +- one standard deviation, 0.95-1.67. The profile form used (TropicalCyclones.HollandE) is the gradient-wind form of their
        // eqs. (1)-(4) (Holland's mass distribution exp[-(Rmax/r)^B]); Holland 1980 itself could not be read (publisher 403).
        // CROSSING ANGLE (P18 fix C1, NOT SOURCED): 15 deg stays Claude's value. Read attempts: Houze 2010 (MWR 138, 293-344, full text read:
        // band types, principal band "nearly tangent to the eyewall" at its downwind end, no angle); Willoughby, Marks & Feinberg 1984 and
        // Holland 1980 (publisher pages 403, no open copy found); Senn & Hiser 1959 (no copy found). The coordinator records it (D-P18-1).
        internal const double TcRmwMinE = 30000.0, TcRmwMaxE = 60000.0, TcDeficitMinE = 2000.0, TcDeficitMaxE = 8000.0;
        internal const double TcHollandBMean = 1.31, TcHollandBSd = 0.36, TcGenesisLatMinDeg = 8.0, TcGenesisLatMaxDeg = 20.0;
        internal const double TcLifeMinE = 4.0 * 86400.0, TcLifeMaxE = 10.0 * 86400.0, TcBucketE = 10.0 * 86400.0;
        internal const int TcSectors = 12;
        internal const double TcGenesisShare = 0.14;
        internal const int TcBandsMin = 2, TcBandsMax = 5;
        internal const double TcCrossingAngleDeg = 15.0, TcBandOuterMin = 6.0, TcBandOuterMax = 10.0, TcInflowDeg = 20.0;
        internal const double AirDensityE = 1.15;
        // TC structure [CLAUDE]: eyewall half-width 0.3 RMW; eye subsidence fading 0.3-0.8 RMW; bands from 1.5-2.5 RMW outward; secondary
        // band amplitude 0.5; band spiral length 2.5 pi; band w at the jet level 0.3; pressure taper over the last 0.3 of the reach
        internal const double TcEyewallWidth = 0.3, TcEyeIn = 0.3, TcEyeOut = 0.8, TcBandStartLo = 1.5, TcBandStartHi = 2.5;
        internal const double TcSecondaryBandAmp = 0.5, TcBandTurns = 2.5, TcBandJetShare = 0.3, TcPressureTaper = 0.3;
        // the warm core's vertical structure per wind level [CLAUDE]: 0.85 surface (friction), 1.0 BL top, 0.8 mid, -0.15 outflow at the jet
        internal static double TcLevelFactor(int k) { return k == 0 ? 0.85 : (k == 1 ? 1.0 : (k == 2 ? 0.8 : -0.15)); }

        // ---- MCS / squall lines: rows of 330 km reference [CLAUDE; old rows were 12 troposphere depths, BodyParams.cs:178], births per
        // (row, column, bucket of 12 h) [OLD BodyParams.cs:178], life 6-18 h [OLD BodyParams.cs:178, unsourced], radius 0.18-0.42 row, aspect
        // 1-1.8 [OLD BodyParams.cs:179, Generator.cs:2199], existence share 0.03 of the belt presence [CLAUDE: count calibration for ~60
        // systems]; squall-line mode 0.3 of the systems, aspect 3-5, axis across the steering [CLAUDE, NEW]
        internal const double McsRowE = 330000.0, McsBucketE = 43200.0, McsLifeMinE = 6.0 * 3600.0, McsLifeMaxE = 18.0 * 3600.0;
        internal const double McsRadiusMin = 0.18, McsRadiusMax = 0.42, McsShare = 0.03, McsLatMaxDeg = 35.0;
        internal const double SquallShare = 0.3, SquallAspectMin = 3.0, SquallAspectSpan = 2.0;

        // ---- w terms (reference m/s) [CLAUDE: orders of magnitude, no source read]: frontal / conveyor ascent per unit slab 0.03, dry slot
        // 0.05, subtropical subsidence 0.005, migratory-high subsidence 0.008, ITCZ mean ascent 0.004, MCS core 0.2, TC eyewall 1.0, bands 0.3,
        // eye -0.1; Ekman: eddy viscosity 10 m^2/s; orography: N 0.01 1/s (P2 4.T Froude rule); Coriolis cap at 12 deg [OLD Generator.cs:191].
        // D-P18-2 REFIT (Claude, against SOURCED bars, P18MassBalanceTests): the slab and ITCZ scales were 0.10 and 0.01; with them the raw
        // ascent mass flux needed a closure descent of 1.1-1.6 cm/s ref where applied, 3-5x the sourced clear-sky subsidence (Bony et al.
        // 2004, Clim. Dyn. 22, p. 74: -2 K/day at 5 K/km -> 15-20 hPa/day, "a few mm/s", PDF peak of omega500 at 10-20 hPa/day = 0.17-0.34
        // cm/s; Wood 2012, MWR 140, sect. 6c(1), p. 2406: 2-4 mm/s at the subtropical inversion; Siebesma et al. 2003, JAS 60, Table B1: -0.65 cm/s at
        // 1.5 km in the trades). 0.03 (3-4.5 cm/s in a slab: "a few cm/s" of large-scale ascent) and 0.004 bring the closure into that range;
        // the dry slot keeps 0.05 (strong dynamic descent, not part of the ascent bias). WP12 refits all of them.
        internal const double WFrontE = 0.03, WDryE = 0.05, WSubE = 0.005, WHighE = 0.008, WBeltE = 0.004, WMcsE = 0.2;
        internal const double WTcEyewallE = 1.0, WTcBandE = 0.3, WTcEyeE = -0.1;
        internal const double EkmanViscosityE = 10.0, BruntE = 0.01, CoriolisCapDeg = 12.0;
        // the three w heights (I1 "w at BL top, mid, jet"): 1 000, 5 000, 9 000 m reference [CLAUDE: BL top and jet = I1 wind levels 1 and 3]
        // as shares of an 11 km troposphere [CLAUDE]; geostrophic saturation 2 x jet [OLD Generator.cs:1350]; 25 deg friction turning and
        // 0.65 speed at the surface [OLD Generator.cs:1355-1356]
        internal static double WHeightRefM(int k) { return k == 0 ? 1000.0 : (k == 1 ? 5000.0 : 9000.0); }
        internal const double TroposphereE = 11000.0, SaturationJetFactor = 2.0, FrictionTurnDeg = 25.0, FrictionSpeed = 0.65;

        // ---- climatological surface wind shape [CLAUDE]: trades at 15 deg (10 deg wide), westerlies +7 m/s at the jet latitude (12 deg wide),
        // polar easterlies -3 m/s at 78 deg (8 deg wide), equatorward trade component 2 m/s
        internal const double TradeLatDeg = 15.0, TradeWidthDeg = 10.0, WesterlySurfaceE = 7.0, WesterlyWidthDeg = 12.0;
        internal const double PolarEasterlyE = 3.0, PolarEasterlyLatDeg = 78.0, PolarEasterlyWidthDeg = 8.0, TradeEquatorwardE = 2.0;

        // ---- PV-blob flow per wind level [CLAUDE]: cyclone weights 1 / 1 / 0.9 / 0.7 and westward tilt 0 / 0 / 0.15 L / 0.3 L; highs
        // 1 / 1 / 0.9 / 0.6
        internal static double CycloneLevelAmp(int k) { return k <= 1 ? 1.0 : (k == 2 ? 0.9 : 0.7); }
        internal static double CycloneLevelTilt(int k) { return k <= 1 ? 0.0 : (k == 2 ? 0.15 : 0.3); }
        internal static double HighLevelAmp(int k) { return k <= 1 ? 1.0 : (k == 2 ? 0.9 : 0.6); }

        // ---- MCS evaluation [CLAUDE]: cull at 4 major semi-axes; squall line's low-level core 0.3 of the across radius ahead of the line
        internal const double McsReach = 4.0, SquallLeadShare = 0.3;

        // ---- the track memo (P18 fix C2): P10-v4's RAM row "track memo <= 1 024 cells and systems x 504 steps x 24 B = 12 MB worst"
        internal const int TrackMemoEntities = 1024, TrackMemoStepsPerEntity = 504;
        internal const long TrackMemoBytes = (long)TrackMemoEntities * TrackMemoStepsPerEntity * 24L;

        // ---- reference Earth rotation (ScaleSheet's sidereal day)
        internal static double OmegaE { get { return 2.0 * Math.PI / DynamicsReferences.SiderealDayS(DynamicsReference.Earth); } }
    }

    // THE PER-BODY SKELETON RECORD (PRE-P18 step 1; P2-v4 3, I6): the scale sheet, the body's facts, the seed and P11's L0 raster, plus the
    // values derived from them. IMMUTABLE after construction (no statics, no ThreadStatic, no lazy cache): every reader on every thread sees
    // the same values. The terrain raster's arrays are copied, so a later change of the raster object does not reach the skeleton.
    internal sealed class SkeletonBody
    {
        internal readonly ScaleSheet Sheet;
        internal readonly double RadiusM;
        // the body's obliquity (rad) and year (s): seasons are the body's (Kerbin: obliquity 0, the equinox frame of P2 R17)
        internal readonly double ObliquityRad, YearS;
        internal readonly ulong Seed;
        // P11's grid-L0 raster: water share per texel (0 / 1) and h_eff (m, body); null without a raster
        internal readonly float[] Water, HEff;
        // true: every texel without raster counts as water (a body with an ocean and no raster yet; tests)
        internal readonly bool OceanWithoutRaster;

        // THE CLIMATOLOGICAL HUMIDITY TABLES (P21C: the RDF start value and the boundary layer's surface RH), keyed by the reference
        // quantities; the reference tables until D-MOD-1 keys them per body
        internal ReDefinition.Atmospheres.Moisture.ClimateTable Climate { get { return ReDefinition.Atmospheres.Moisture.ClimateTable.Reference; } }

        // derived (body units)
        internal readonly double Sh, Sv, St;
        // the minimum feature width (PRE-P18 C6): three texels of the grid level that carries the skeleton, grid L0 256^2 per face; its
        // largest equal-angle step (face centre) is (pi / 2) / 256 x R: 3.68 km on Kerbin, so 11.0 km (old: three texels of the 512 x 256
        // map, 22 km)
        internal readonly double MinWidthM;
        internal readonly double GridL0TexelM;
        // THE TC BAND WIDTH RULE (P18 fix C3): P2 R14 / 4.1 resolve TC bands as "grid L1/L2 realised detail", so the TC band forcing uses
        // three texels of grid L2 (1024^2 per face): 3 x (pi / 2) / 1024 x R = 2.76 km on Kerbin
        internal const int GridL2N = 1024;
        internal readonly double MinWidthL2M;
        // speed (m/s) and vertical speed factors: U = U_E SpeedFactor, w = w_E WFactor; times: t = t_E / s_t
        internal readonly double SpeedFactor, WFactor;
        // the subtropical highs' longitudes (rad) per hemisphere [0..n) north, [n..2n) south, from the raster's water share (construction)
        internal readonly double[] HighLongitudes;
        // the four I1 wind heights and the three w heights (m, body; reference / s_v)
        internal readonly double[] WindHeightsM, WHeightsM;

        internal SkeletonBody(ScaleSheet sheet, double radiusM, double obliquityRad, double yearS, ulong seed, TerrainRaster raster = null,
            bool oceanWithoutRaster = true)
        {
            if (sheet == null) throw new ArgumentNullException("sheet");
            if (!(radiusM > 0.0)) throw new ArgumentOutOfRangeException("radiusM");
            if (!(yearS > 0.0)) throw new ArgumentOutOfRangeException("yearS");
            if (sheet.Reference != DynamicsReference.Earth)
                throw new NotSupportedException("the S0 skeleton has the Earth dynamics reference only (Mars / Jupiter: P2 WP13)");
            Sheet = sheet;
            RadiusM = radiusM;
            ObliquityRad = obliquityRad;
            YearS = yearS;
            Seed = seed;
            OceanWithoutRaster = oceanWithoutRaster;
            Sh = sheet.Sh;
            Sv = sheet.Sv;
            St = sheet.St;
            SpeedFactor = St / Sh;
            WFactor = St / Sv;
            GridL0TexelM = 0.5 * Math.PI / L0Cube.N * radiusM;
            MinWidthM = 3.0 * GridL0TexelM;
            MinWidthL2M = 3.0 * 0.5 * Math.PI / GridL2N * radiusM;
            if (raster != null && raster.Water != null)
            {
                Water = new float[raster.Water.Length];
                for (int i = 0; i < Water.Length; i++) Water[i] = raster.Water[i];
                if (raster.HEff != null) HEff = (float[])raster.HEff.Clone();
            }
            WindHeightsM = new double[4];
            for (int k = 0; k < 4; k++) WindHeightsM[k] = WeatherState.I1Layout.WindHeightsRefM[k] / Sv;
            WHeightsM = new double[3];
            for (int k = 0; k < 3; k++) WHeightsM[k] = SkeletonReference.WHeightRefM(k) / Sv;
            HighLongitudes = BuildHighLongitudes();
        }

        // reference-equivalent time of a body time span and back
        internal double BodyTime(double referenceSeconds) { return referenceSeconds / St; }
        internal double BodyLength(double referenceM) { return referenceM / Sh; }
        internal double BodySpeed(double referenceMs) { return referenceMs * SpeedFactor; }

        // The water share (0..1) at a place: the raster's bilinear water mask; without raster OceanWithoutRaster.
        internal double WaterAt(double latRad, double lonRad)
        {
            if (Water == null) return OceanWithoutRaster ? 1.0 : 0.0;
            return L0CubeSampler.Bilinear(Water, latRad / SkeletonReference.Deg, lonRad / SkeletonReference.Deg);
        }

        // h_eff (m, body) at a place; 0 without raster
        internal double HEffAt(double latRad, double lonRad)
        {
            if (HEff == null) return 0.0;
            return L0CubeSampler.Bilinear(HEff, latRad / SkeletonReference.Deg, lonRad / SkeletonReference.Deg);
        }

        // The lagged declination (rad) at ut [OLD Generator.cs:278-282]; 0 for a body without obliquity.
        internal double DeclinationLag(double ut)
        {
            if (ObliquityRad == 0.0) return 0.0;
            double x = DMath.TwoPi * DMath.Frac(ut / YearS);
            return -ObliquityRad * DMath.Cos(x - DMath.TwoPi * SkeletonReference.CirculationLagYearFraction);
        }

        // THE SUBTROPICAL HIGHS' LONGITUDES [OLD Generator.cs:634-664, changed: P11's L0 water mask instead of MapGen's continents; computed
        // at construction, not lazily]: per hemisphere the maxima of the 30-degree water share, at least 2 pi / (n + 1) apart; evenly spread
        // where the parallel holds less than a tenth of water.
        private double[] BuildHighLongitudes()
        {
            int nh = SkeletonReference.SubtropicalHighsPerHemisphere;
            var lons = new double[2 * nh];
            for (int hemi = 0; hemi < 2; hemi++)
            {
                double lat = (hemi == 0 ? 1.0 : -1.0) * SkeletonReference.SubtropicalLatDeg * SkeletonReference.Deg;
                var share = new double[360];
                double total = 0.0;
                for (int i = 0; i < 360; i++)
                {
                    // the share over a 30-degree window of the parallel (the old moisture lookup was a smoothed land map)
                    double s = 0.0;
                    for (int q = -15; q <= 15; q += 3) s += WaterAt(lat, (i - 180 + q) * SkeletonReference.Deg);
                    share[i] = s / 11.0;
                    total += share[i];
                }
                for (int k = 0; k < nh; k++)
                {
                    int best = -1;
                    double bestV = -1.0;
                    for (int i = 0; i < 360; i++)
                    {
                        bool far = true;
                        for (int q = 0; q < k; q++)
                        {
                            double dl = DMath.Abs(DMath.WrapPi((i - 180) * SkeletonReference.Deg - lons[hemi * nh + q]));
                            if (dl < DMath.TwoPi / (nh + 1)) { far = false; break; }
                        }
                        if (far && share[i] > bestV) { bestV = share[i]; best = i; }
                    }
                    lons[hemi * nh + k] = total < 36.0 || best < 0 ? DMath.TwoPi * (k + 0.5) / nh - DMath.Pi : (best - 180) * SkeletonReference.Deg;
                }
            }
            return lons;
        }
    }
}
