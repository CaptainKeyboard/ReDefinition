using System;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE DEGREE (unit conversion only; not a reference value, the same on every body).
    internal static class SkeletonUnits
    {
        internal const double Deg = Math.PI / 180.0;
    }

    // THE SKELETON'S STRUCTURE AND BUDGETS (the same on every body; not reference physics) [CLAUDE: structural, D-MOD-1 G1]:
    // the mass-balance cells per level (4 = the pack layout's RdfPackLayout.BalanceLevelFloats; per hemisphere the Hadley cell and the
    // extratropics, D-P18-2) and the balance points; the track memo (P10-v4's RAM row "track memo <= 1 024 cells and systems x 504 steps
    // x 24 B = 12 MB worst").
    internal static class SkeletonLayout
    {
        internal const int BalancePoints = 512, BalanceCells = 4;
        internal const int TrackMemoEntities = 1024, TrackMemoStepsPerEntity = 504;
        internal const long TrackMemoBytes = (long)TrackMemoEntities * TrackMemoStepsPerEntity * 24L;
    }

    // THE REFERENCE TABLE OF A DYNAMICS REFERENCE (D-MOD-1 G1; P1-v3 2.8 "I6(body) = Resolve(Facts(body), ReferenceTables, Override)",
    // P2-v4 3 and R33: the skeleton runs in REFERENCE-EQUIVALENT coordinates of the body's dynamicsReference; physical outputs: lengths / s_h,
    // heights / s_v, times / s_t, U = U_E s_t / s_h, w = w_E s_t / s_v). One immutable instance per reference, held by SkeletonBody (Ref) and
    // passed to every skeleton function; nothing reads a static value. On the GPU the same values travel as the float4 array _RdfDyn
    // (GpuPack, names GpuNames; RdfSkeleton.cginc maps SR_<name> onto it).
    // Only the Earth table exists (Mars and Jupiter are P2 WP13 content; For refuses them by name). The Earth values are the former
    // SkeletonReference constants unchanged (Kerbin output bit-identical, ModSnapshotTests). Origin per line:
    //   [P2 n]   the plan's number (P2-v4.md line n) [SRC-plan];
    //   [OLD f]  taken over from the old generator (main 0227fc94; file:line), a look or calibration value, refitted in WP12;
    //   [SRC]    a sourced value, the source named;
    //   [CLAUDE] Claude's proposal: no source read for it (P18-REPORT section 2 lists them).
    internal sealed class DynamicsReferenceTable
    {
        internal readonly DynamicsReference Reference;

        // ---- belts
        // the ITCZ follows 0.55 of the lagged declination [OLD Generator.cs:257]; the subtropical highs ~30 deg [P2 79-80; OLD Circulation.cs:72]
        // and the storm-track jet ~45-50 deg [P2 79-80] at 48 deg [OLD Circulation.cs:74], both shifted by 0.22 x the lagged declination
        // [OLD Generator.cs:285, 677]; the circulation lags the sun by 0.05 year [OLD BodyParams.cs:41]
        internal readonly double ItczSeasonFactor;
        internal readonly double SubtropicalLatDeg, JetLatDeg, BeltSeasonFactor;
        internal readonly double CirculationLagYearFraction;
        // belt widths (rad^2) [OLD Generator.cs:1651, 1664, 1670]; the belt meander and width waves [OLD Generator.cs:1661-1671] with phase
        // speeds 3-9 m/s [OLD Generator.cs:271] taken as reference speeds
        internal readonly double BeltWidth2, SubWidth2;
        internal readonly double BeltWaveSpeedMinE, BeltWaveSpeedSpanE;

        // ---- climatological steering wind (P2 104: a TRACK is the integral of the climatological steering field)
        // trades 7 m/s [P2 83]; poleward drift of mid-latitude systems 2 m/s and of tropical systems 1.5 m/s [CLAUDE]; the rigid storm-track band
        // from 32 deg poleward, its edge 18-32 deg, the polar fade 70-85 deg [CLAUDE].
        // The storm-track pattern speed (GENERATOR-DESIGN 5.1 medium (E'), section 8 item 1 "the steering pattern speed from the table's
        // level-2 westerly"): the table's own climatological east wind at the steering level StormSteerLevel (wind level 2, 3 km reference,
        // ~700 hPa [R: the usual steering level]) at JetLatDeg (ClimateEastE; Earth 7 x 1.0 + 30 x 0.4 = 19 m/s), no separate constant.
        // Before (E') it was a separate 12 m/s [CLAUDE].
        internal readonly double TradeSteerE, PoleDriftE, TropicDriftE;
        internal const int StormSteerLevel = 2;
        internal double StormSteerE { get { return ClimateEastE(StormSteerLevel, JetLatDeg, JetLatDeg); } }
        internal readonly double RigidBandLoDeg, RigidBandHiDeg, PolarFadeLoDeg, PolarFadeHiDeg;

        // ---- climatological wind at the four I1 heights (I1Layout.WindHeightsRefM 10 / 1 000 / 3 000 / 9 000 m reference)
        // jet 30 m/s at 48 deg [P2 83 "jet 30"], 12 deg wide [CLAUDE]; level factors [CLAUDE] (LevelSurfaceFactor, LevelJetFactor)
        internal readonly double JetSpeedE, JetWidthDeg;
        private readonly double[] levelSurface, levelJet;

        // ---- extratropical cyclones
        // slots per hemisphere: Earth zonal wavenumber 5-8 [P2 80]; 6 slots [OLD BodyParams.cs:181]
        internal readonly int CycloneSlots;
        // life 3-7 Earth days [P2 85] (old 4-6 days unscaled, BodyParams.cs:67-68: s_t was not applied)
        internal readonly double CycloneLifeMinE, CycloneLifeMaxE;
        // the scale L: log-uniform 0.26 R_E x exp(0.5261 draw) = 1 656-2 802 km reference [OLD BodyParams.cs:174, Generator.cs:313]
        internal readonly double CycloneScaleMinE, CycloneScaleSpread;
        // empty slots 0.15, occupancy spacing 0.35 (L_i + L_j) [OLD BodyParams.cs:171]; cut-off lows 0.15 [OLD Generator.cs:314]
        internal readonly double CycloneEmptyShare, CycloneSpacing, CutOffShare;
        // the latitude scatter 0.8 L about the jet [OLD Generator.cs:315-316], the upper clamp 74.5 deg [OLD]. THE LOWER CLAMP (P21C-A2 M2;
        // P21C-APPROACH2-CHECK 3.4; was 32 deg [CLAUDE], "so every cyclone starts inside the rigid steering band"; no plan text fixes it: P2-v4
        // 3 names only "storm tracks ~45-50 deg", S0-PLAN P18 none):
        //   surface cyclones 30 deg [SRC: Ulbrich, Leckebusch and Pinto 2009, Theor. Appl. Climatol. 96, p. 120, "Most of the SH transient
        //   activity is organized between 30 deg and 65 deg S"; Lakkis et al. 2021, Int. J. Climatol., doi:10.1002/joc.7056, "Most of the SH
        //   activity develops between 30 S and 70 S"; NH genesis latitudes (Hoskins and Hodges 2002) not reachable: unclear];
        //   cut-off lows (the head-only templates) 20 deg [SRC: Nieto et al. 2005, J. Climate 18, p. 3088, "cutoff lows southward of 20 deg"
        //   excluded for their "small probability of occurrence", main sectors 25-47.5 N (p. 3095), in NH fall the American sector's "at
        //   latitudes lower than 35 N" (p. 3097); Reboita et al. 2010, JGR 115, D17104, p. 10: three regions "covering the 15 S-50 S
        //   latitude bands"]: the upper-level intrusions that moisten the subtropical upper troposphere in bursts (Ryoo, Waugh and Gettelman
        //   2008, ACP 8, pp. 2647, 2649).
        //   The migratory highs keep the rigid steering band's start (RigidBandHiDeg), the reason the old clamp had.
        internal readonly double CycloneLatScatter, CycloneLatMinDeg, CutOffLatMinDeg, CycloneLatMaxDeg;
        // Shapiro-Keyser share of the parents [CLAUDE]
        internal readonly double ShapiroKeyserShare;
        // children: polar low p 0.4 from parent age 0.2, secondary wave p 0.35 from parent age 0.4 [OLD Generator.cs:386, 400]
        internal readonly double PolarLowShare, PolarLowBirthAge, PolarLowEndAge;
        internal readonly double SecondaryShare, SecondaryBirthAge;
        // pressure amplitude 0.025 x 101 325 Pa [OLD BodyParams.cs:166, Circulation.cs:98]; front contrast 4.5 K [OLD Circulation.cs:99];
        // ENVELOPE AS w (P19 round 2, mass balance): weight 0.3 of the slab amplitude, core radius 1.0 L, compensating ring 2.0 L [CLAUDE;
        // the old 1.6 was a cloud-amount share, OLD SynopticTemplate.cs:20; WP12 refits]
        internal readonly double CyclonePressureE, FrontContrastK, EnvelopeShare, EnvelopeCoreL, EnvelopeRingL;
        // MASS BALANCE of w per level, snapshot and meridional cell (Skeleton.Balance; D-P18-2): the closure weight
        // 1 - smoothstep(0, BalanceAscentE, w) [CLAUDE: 2 cm/s reference, P18MassBalanceTests asserts the fold bound]; the cell edges blend
        // over +- BalanceCellBlendDeg [CLAUDE] (cells: Vallis 2006, AOFD 11.1.3-11.1.4, p. 456-457 [SRC]; count: SkeletonLayout)
        internal readonly double BalanceAscentE, BalanceCellBlendDeg;
        // the life window rises over 0.3 of the life and falls over the last 0.3 [OLD BodyParams.cs:192 WindowRise 0.3, Generator.cs:439]
        internal readonly double WindowRise;

        // ---- anticyclones
        // subtropical highs: 3 per hemisphere [OLD BodyParams.cs:183], geometry [OLD Generator.cs:629-687]; pressure 1 500 Pa [CLAUDE]
        internal readonly int SubtropicalHighsPerHemisphere;
        internal readonly double SubtropicalHighPressureE;
        // migratory highs in the gaps of the storm track: p 0.6, 8 deg equatorward of the jet, pressure 1 500 Pa [CLAUDE, NEW]
        internal readonly double MigratoryHighShare, MigratoryHighLatOffsetDeg, MigratoryHighPressureE;

        // ---- tropical cyclones (NEW): Holland 1980 profile [P2 46]; RMW 30-60 km reference [P2 139]; central deficit 20-80 hPa, genesis
        // 8-20 deg, life 4-10 days, 12 longitude sectors, buckets of 10 days, genesis share 0.14 [CLAUDE]; bands 2-5 [D-P14-1 (3) CLAUDE];
        // outer band start 6-10 RMW [CLAUDE]; air density 1.15 kg/m^3 [CLAUDE].
        // HOLLAND B [SRC: Willoughby & Rahn 2004, MWR 132, 3033-3048, p. 3040, "The mean and standard deviation are 1.31 +- 0.36"].
        // CROSSING ANGLE 15 deg [CLAUDE, NOT SOURCED; D-P18-1].
        internal readonly double TcRmwMinE, TcRmwMaxE, TcDeficitMinE, TcDeficitMaxE;
        internal readonly double TcHollandBMean, TcHollandBSd, TcGenesisLatMinDeg, TcGenesisLatMaxDeg;
        internal readonly double TcLifeMinE, TcLifeMaxE, TcBucketE;
        internal readonly int TcSectors;
        internal readonly double TcGenesisShare;
        internal readonly int TcBandsMin, TcBandsMax;
        internal readonly double TcCrossingAngleDeg, TcBandOuterMin, TcBandOuterMax, TcInflowDeg;
        internal readonly double AirDensityE;
        // TC structure [CLAUDE]: eyewall half-width 0.3 RMW; eye subsidence fading 0.3-0.8 RMW; bands from 1.5-2.5 RMW outward; secondary
        // band amplitude 0.5; band spiral length 2.5 pi; band w at the jet level 0.3; pressure taper over the last 0.3 of the reach
        internal readonly double TcEyewallWidth, TcEyeIn, TcEyeOut, TcBandStartLo, TcBandStartHi;
        internal readonly double TcSecondaryBandAmp, TcBandTurns, TcBandJetShare, TcPressureTaper;
        // the warm core's vertical structure per wind level [CLAUDE]: 0.85 surface (friction), 1.0 BL top, 0.8 mid, -0.15 outflow (TcLevelFactor)
        private readonly double[] tcLevel;

        // ---- MCS / squall lines: rows of 330 km reference [CLAUDE], buckets of 12 h, life 6-18 h [OLD BodyParams.cs:178, unsourced], radius
        // 0.18-0.42 row [OLD BodyParams.cs:179], existence share 0.03 [CLAUDE]; squall-line mode 0.3, aspect 3-5 [CLAUDE, NEW]
        internal readonly double McsRowE, McsBucketE, McsLifeMinE, McsLifeMaxE;
        internal readonly double McsRadiusMin, McsRadiusMax, McsShare, McsLatMaxDeg;
        internal readonly double SquallShare, SquallAspectMin, SquallAspectSpan;

        // ---- w terms (reference m/s) [CLAUDE: orders of magnitude; D-P18-2 refit against Bony et al. 2004, Wood 2012, Siebesma et al. 2003
        // (SkeletonBody history)]; Ekman eddy viscosity 10 m^2/s; orography N 0.01 1/s (P2 4.T Froude rule); Coriolis cap at 12 deg
        // [OLD Generator.cs:191]
        internal readonly double WFrontE, WDryE, WSubE, WHighE, WBeltE, WMcsE;
        internal readonly double WTcEyewallE, WTcBandE, WTcEyeE;
        // the cold-front band's ascent at the mid and high levels (GEN-1 item 1, GENERATOR-DESIGN 5.1 (G), D-GF-64): 0.050 m/s ref, the smallest
        // of {0.045 .. 0.060} for which the P0 prediction gives >= 70 % of the mature templates a core median >= 4 cm/s (76.6 %, median 4.61 cm/s)
        // [ADAPT: Madonna et al. 2014, 600 hPa in 48 h as the minimum Lagrangian mean, ~4-5 cm/s]; level 0 keeps WFrontE
        internal readonly double WBandE;
        internal readonly double EkmanViscosityE, BruntE, CoriolisCapDeg;
        // the three w heights 1 000, 5 000, 9 000 m reference [CLAUDE: BL top and jet = I1 wind levels 1 and 3] (WHeightRefM) as shares of an
        // 11 km troposphere [CLAUDE]; geostrophic saturation 2 x jet [OLD Generator.cs:1350]; 25 deg friction turning and 0.65 speed at the
        // surface [OLD Generator.cs:1355-1356]
        private readonly double[] wHeight;
        internal readonly double TroposphereE, SaturationJetFactor, FrictionTurnDeg, FrictionSpeed;

        // ---- climatological surface wind shape [CLAUDE]: trades at 15 deg (10 deg wide), westerlies +7 m/s at the jet latitude (12 deg wide),
        // polar easterlies -3 m/s at 78 deg (8 deg wide), equatorward trade component 2 m/s
        internal readonly double TradeLatDeg, TradeWidthDeg, WesterlySurfaceE, WesterlyWidthDeg;
        internal readonly double PolarEasterlyE, PolarEasterlyLatDeg, PolarEasterlyWidthDeg, TradeEquatorwardE;

        // ---- PV-blob flow per wind level [CLAUDE]: cyclone weights 1 / 1 / 0.9 / 0.7 and westward tilt 0 / 0 / 0.15 L / 0.3 L; highs
        // 1 / 1 / 0.9 / 0.6 (CycloneLevelAmp, CycloneLevelTilt, HighLevelAmp)
        private readonly double[] cycloneAmp, cycloneTilt, highAmp;

        // ---- MCS evaluation [CLAUDE]: cull at 4 major semi-axes; squall line's low-level core 0.3 of the across radius ahead of the line
        internal readonly double McsReach, SquallLeadShare;

        // ---- the reference's rotation (rad/s) from its sidereal day (ScaleSheet's DynamicsReferences [SRC: NASA NSSDCA])
        internal readonly double OmegaE;

        // the level functions (k = wind level 0..3, or w level 0..2); the arrays are private copies, so no caller can write them
        internal double LevelSurfaceFactor(int k) { return levelSurface[k]; }
        internal double LevelJetFactor(int k) { return levelJet[k]; }
        internal double TcLevelFactor(int k) { return tcLevel[k]; }
        internal double WHeightRefM(int k) { return wHeight[k]; }
        internal double CycloneLevelAmp(int k) { return cycloneAmp[k]; }
        internal double CycloneLevelTilt(int k) { return cycloneTilt[k]; }
        internal double HighLevelAmp(int k) { return highAmp[k]; }

        // THE CLIMATOLOGICAL EAST WIND (reference m/s) at wind level k, |latitude| absLatDeg (deg) and jet latitude jetDeg (deg): the trades,
        // the surface westerly and the polar easterly times the level's surface factor, plus the jet times the level's jet factor. The one
        // definition behind Skeleton.ClimateWind (season-shifted jet) and StormSteerE (the steering level at JetLatDeg).
        internal double ClimateEastE(int k, double absLatDeg, double jetDeg)
        {
            double t = (absLatDeg - TradeLatDeg) / TradeWidthDeg, w = (absLatDeg - jetDeg) / WesterlyWidthDeg;
            double p = (absLatDeg - PolarEasterlyLatDeg) / PolarEasterlyWidthDeg;
            double u0 = -TradeSteerE * AtmoSim.Core.DMath.Exp(-t * t) + WesterlySurfaceE * AtmoSim.Core.DMath.Exp(-w * w)
                        - PolarEasterlyE * AtmoSim.Core.DMath.Exp(-p * p);
            double jw = (absLatDeg - jetDeg) / JetWidthDeg;
            double jet = JetSpeedE * AtmoSim.Core.DMath.Exp(-jw * jw);
            return LevelSurfaceFactor(k) * u0 + LevelJetFactor(k) * jet;
        }

        // The table of a dynamics reference. Earth only; Mars and Jupiter are refused by name (P2 WP13 brings their rows; R33).
        internal static DynamicsReferenceTable For(DynamicsReference reference)
        {
            if (reference == DynamicsReference.Earth) return Earth;
            throw new NotSupportedException("no " + reference + " dynamics reference table yet (P2 WP13): the generator refuses this body");
        }

        internal static bool Exists(DynamicsReference reference) { return reference == DynamicsReference.Earth; }

        // the Earth table (immutable; the former SkeletonReference values)
        internal static readonly DynamicsReferenceTable Earth = new DynamicsReferenceTable(DynamicsReference.Earth);

        private DynamicsReferenceTable(DynamicsReference reference)
        {
            if (reference != DynamicsReference.Earth) throw new NotSupportedException(reference.ToString());
            Reference = reference;
            ItczSeasonFactor = 0.55;
            SubtropicalLatDeg = 30.0;
            JetLatDeg = 48.0;
            BeltSeasonFactor = 0.22;
            CirculationLagYearFraction = 0.05;
            // GEN-1 item 4 (GENERATOR-DESIGN rev 3, 5.4 minimal A): the ITCZ's e-folding half-width 4.0 deg [CLAUDE] = (4 deg in rad)^2;
            // before it 0.06 (14.0 deg, FWHM 23.4 deg) [OLD Generator.cs:1651]
            BeltWidth2 = 0.0049;
            SubWidth2 = 0.0256 * 1.4;
            BeltWaveSpeedMinE = 3.0;
            BeltWaveSpeedSpanE = 6.0;
            TradeSteerE = 7.0;
            PoleDriftE = 2.0;
            TropicDriftE = 1.5;
            RigidBandLoDeg = 18.0;
            RigidBandHiDeg = 32.0;
            PolarFadeLoDeg = 70.0;
            PolarFadeHiDeg = 85.0;
            JetSpeedE = 30.0;
            JetWidthDeg = 12.0;
            levelSurface = new[] { 1.0, 1.3, 1.0, 0.3 };
            levelJet = new[] { 0.0, 0.0, 0.4, 1.0 };
            CycloneSlots = 6;
            CycloneLifeMinE = 3.0 * 86400.0;
            CycloneLifeMaxE = 7.0 * 86400.0;
            CycloneScaleMinE = 0.26 * 6371000.0;
            CycloneScaleSpread = 0.5261;
            CycloneEmptyShare = 0.15;
            CycloneSpacing = 0.35;
            CutOffShare = 0.15;
            CycloneLatScatter = 0.8;
            CycloneLatMinDeg = 30.0;
            CutOffLatMinDeg = 20.0;
            CycloneLatMaxDeg = 74.5;
            ShapiroKeyserShare = 0.5;
            PolarLowShare = 0.4;
            PolarLowBirthAge = 0.2;
            PolarLowEndAge = 0.95;
            SecondaryShare = 0.35;
            SecondaryBirthAge = 0.4;
            CyclonePressureE = 2533.0;
            FrontContrastK = 4.5;
            EnvelopeShare = 0.3;
            EnvelopeCoreL = 1.0;
            EnvelopeRingL = 2.0;
            BalanceAscentE = 0.02;
            BalanceCellBlendDeg = 5.0;
            WindowRise = 0.3;
            SubtropicalHighsPerHemisphere = 3;
            SubtropicalHighPressureE = 1500.0;
            MigratoryHighShare = 0.6;
            MigratoryHighLatOffsetDeg = 8.0;
            MigratoryHighPressureE = 1500.0;
            TcRmwMinE = 30000.0;
            TcRmwMaxE = 60000.0;
            TcDeficitMinE = 2000.0;
            TcDeficitMaxE = 8000.0;
            TcHollandBMean = 1.31;
            TcHollandBSd = 0.36;
            TcGenesisLatMinDeg = 8.0;
            TcGenesisLatMaxDeg = 20.0;
            TcLifeMinE = 4.0 * 86400.0;
            TcLifeMaxE = 10.0 * 86400.0;
            TcBucketE = 10.0 * 86400.0;
            TcSectors = 12;
            TcGenesisShare = 0.14;
            TcBandsMin = 2;
            TcBandsMax = 5;
            TcCrossingAngleDeg = 15.0;
            TcBandOuterMin = 6.0;
            TcBandOuterMax = 10.0;
            TcInflowDeg = 20.0;
            AirDensityE = 1.15;
            TcEyewallWidth = 0.3;
            TcEyeIn = 0.3;
            TcEyeOut = 0.8;
            TcBandStartLo = 1.5;
            TcBandStartHi = 2.5;
            TcSecondaryBandAmp = 0.5;
            TcBandTurns = 2.5;
            TcBandJetShare = 0.3;
            TcPressureTaper = 0.3;
            tcLevel = new[] { 0.85, 1.0, 0.8, -0.15 };
            McsRowE = 330000.0;
            McsBucketE = 43200.0;
            McsLifeMinE = 6.0 * 3600.0;
            McsLifeMaxE = 18.0 * 3600.0;
            McsRadiusMin = 0.18;
            McsRadiusMax = 0.42;
            // GEN-1 item 4 (5.4 minimal B): the acceptance share x belt0 normalised by the belt's area, 0.03 x (14.0 / 4.0) = 0.105, so the
            // narrower ITCZ keeps the alive-cell count (D-P21-4 band 840-1 800)
            McsShare = 0.105;
            McsLatMaxDeg = 35.0;
            SquallShare = 0.3;
            SquallAspectMin = 3.0;
            SquallAspectSpan = 2.0;
            WFrontE = 0.03;
            WBandE = 0.050;
            WDryE = 0.05;
            WSubE = 0.005;
            WHighE = 0.008;
            // GEN-1 item 4 (5.4 minimal A; D-GF-60): x 1.75 against the old 0.004. INTERIM value, chosen from two measured points by the
            // gates; not derived; the derivation is open. The design's x 3.5 (14.0 / 4.0, the old w integral) missed P22 T1-3 (60S-60N rain
            // fraction 0.109, bar 0.099) and P21D band share 10-20 deg (1.304 x WWLLN, bar 1.30); x 1.75 gave 0.068 and 1.226 (3-key means:
            // tropical rain 0.090 against 0.083 before). Why x 3.5 misses is not shown. Evidence: .local/work/s0/global-feed/genlook/item4/
            // (WBELTE-EVIDENCE.md, wbelt007/, after/, base/).
            WBeltE = 0.007;
            WMcsE = 0.2;
            WTcEyewallE = 1.0;
            WTcBandE = 0.3;
            WTcEyeE = -0.1;
            EkmanViscosityE = 10.0;
            BruntE = 0.01;
            CoriolisCapDeg = 12.0;
            wHeight = new[] { 1000.0, 5000.0, 9000.0 };
            TroposphereE = 11000.0;
            SaturationJetFactor = 2.0;
            FrictionTurnDeg = 25.0;
            FrictionSpeed = 0.65;
            TradeLatDeg = 15.0;
            TradeWidthDeg = 10.0;
            WesterlySurfaceE = 7.0;
            WesterlyWidthDeg = 12.0;
            PolarEasterlyE = 3.0;
            PolarEasterlyLatDeg = 78.0;
            PolarEasterlyWidthDeg = 8.0;
            TradeEquatorwardE = 2.0;
            cycloneAmp = new[] { 1.0, 1.0, 0.9, 0.7 };
            cycloneTilt = new[] { 0.0, 0.0, 0.15, 0.3 };
            highAmp = new[] { 1.0, 1.0, 0.9, 0.6 };
            McsReach = 4.0;
            SquallLeadShare = 0.3;
            OmegaE = 2.0 * Math.PI / DynamicsReferences.SiderealDayS(reference);
        }

        // ---------------------------------------------------------------- the GPU copy (_RdfDyn, RdfSkeleton.cginc)

        // The values the HLSL reads, in this order; RdfSkeleton.cginc defines SR_<name> as RDF_D(index) (P19's define test compares the
        // indices). A trailing digit names a level function's level (LevelSurfaceFactor1 = LevelSurfaceFactor(1)). A const list (the
        // skeleton holds no static array, P18's purity test): GpuNames returns a fresh copy.
        private const string GpuNameList =
            "ItczSeasonFactor,SubtropicalLatDeg,JetLatDeg,BeltSeasonFactor,BeltWidth2,SubWidth2,RigidBandLoDeg,RigidBandHiDeg,"
            + "PolarFadeLoDeg,PolarFadeHiDeg,TradeSteerE,JetSpeedE,JetWidthDeg,AirDensityE,TcEyewallWidth,TcEyeIn,"
            + "TcEyeOut,TcBandStartLo,TcBandStartHi,TcSecondaryBandAmp,TcBandTurns,TcBandJetShare,TcInflowDeg,TcPressureTaper,"
            + "EnvelopeCoreL,EnvelopeRingL,BalanceAscentE,BalanceCellBlendDeg,McsReach,SquallLeadShare,WFrontE,WDryE,"
            + "WSubE,WHighE,WBeltE,WTcEyewallE,WTcBandE,WTcEyeE,EkmanViscosityE,BruntE,"
            + "CoriolisCapDeg,SaturationJetFactor,TradeLatDeg,TradeWidthDeg,WesterlySurfaceE,WesterlyWidthDeg,PolarEasterlyE,PolarEasterlyLatDeg,"
            + "PolarEasterlyWidthDeg,TradeEquatorwardE,FrictionTurnDeg,FrictionSpeed,LevelSurfaceFactor0,LevelSurfaceFactor1,LevelSurfaceFactor2,LevelSurfaceFactor3,"
            + "LevelJetFactor0,LevelJetFactor1,LevelJetFactor2,LevelJetFactor3,CycloneLevelAmp1,CycloneLevelAmp2,CycloneLevelAmp3,CycloneLevelTilt1,"
            + "CycloneLevelTilt2,CycloneLevelTilt3,HighLevelAmp1,HighLevelAmp2,HighLevelAmp3,TcLevelFactor0,TcLevelFactor1,TcLevelFactor2,"
            + "TcLevelFactor3,WBandE";

        internal static string[] GpuNames { get { return GpuNameList.Split(','); } }

        // float4 count of _RdfDyn (the HLSL array size; RdfSkeleton.cginc RDF_DYN_FLOAT4)
        internal const int GpuFloat4 = 19;

        // the value of a GpuNames entry (double)
        internal double GpuValue(string name)
        {
            char last = name[name.Length - 1];
            if (last >= '0' && last <= '9')
            {
                int k = last - '0';
                switch (name.Substring(0, name.Length - 1))
                {
                    case "LevelSurfaceFactor": return LevelSurfaceFactor(k);
                    case "LevelJetFactor": return LevelJetFactor(k);
                    case "CycloneLevelAmp": return CycloneLevelAmp(k);
                    case "CycloneLevelTilt": return CycloneLevelTilt(k);
                    case "HighLevelAmp": return HighLevelAmp(k);
                    case "TcLevelFactor": return TcLevelFactor(k);
                }
                // a field whose name ends in a digit (BeltWidth2, SubWidth2)
            }
            System.Reflection.FieldInfo f = typeof(DynamicsReferenceTable).GetField(name,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (f == null) throw new ArgumentException("no table value " + name, "name");
            return Convert.ToDouble(f.GetValue(this), System.Globalization.CultureInfo.InvariantCulture);
        }

        // the GPU copy: GpuFloat4 x 4 floats, (float) of each value in GpuNames order, zero-padded
        internal float[] GpuPack()
        {
            var c = new float[GpuFloat4 * 4];
            string[] names = GpuNames;
            for (int i = 0; i < names.Length; i++) c[i] = (float)GpuValue(names[i]);
            return c;
        }
    }
}
