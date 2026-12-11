using System;
using AtmoSim.Core;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE KINDS OF THE SKELETON'S CATALOGUE (S0-PLAN P18 Out "LC1/LC2 with stages, anticyclones, TC (Holland + bands), MCS/squall";
    // P2-v4 4.0 point 1). Every kind is a WEATHER entity: it steers the weather state (w, wind, pressure) and is never drawn (D-FIELD-1).
    internal enum SystemKind
    {
        CycloneLc1 = 0,
        CycloneLc2 = 1,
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
        // the latitude scatter 0.8 L about the jet, latitude clamp [OLD Generator.cs:315-316; the lower clamp raised from 20 to 32 deg so every
        // cyclone starts inside the rigid steering band, CLAUDE]
        internal const double CycloneLatScatter = 0.8, CycloneLatMinDeg = 32.0, CycloneLatMaxDeg = 74.5;
        // LC2 (Shapiro-Keyser) share of the parents [CLAUDE]
        internal const double Lc2Share = 0.5;
        // children: polar low p 0.4 from parent age 0.2, secondary wave p 0.35 from parent age 0.4 [OLD Generator.cs:386, 400]
        internal const double PolarLowShare = 0.4, PolarLowBirthAge = 0.2, PolarLowEndAge = 0.95;
        internal const double SecondaryShare = 0.35, SecondaryBirthAge = 0.4;
        // pressure amplitude 0.025 x 101 325 Pa [OLD BodyParams.cs:166, Circulation.cs:98] x (0.85-1.4) [OLD Generator.cs:377]; front contrast
        // 4.5 K [OLD Circulation.cs:99]; slab amplitude 1.0-1.5, + 0.3 in winter [OLD Generator.cs:374-376]; envelope share 1.6 [OLD
        // SynopticTemplate.cs:20]
        internal const double CyclonePressureE = 2533.0, FrontContrastK = 4.5, EnvelopeShare = 1.6;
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
        // deficit 20-80 hPa, Holland B 1.0-2.5, genesis 8-20 deg, life 4-10 days, 12 longitude sectors, buckets of 10 days, genesis share 0.14
        // per sector and bucket [CLAUDE]; bands: principal + 1-4 outer = 2-5 [D-P14-1 (3) CLAUDE]; crossing angle 15 deg [CLAUDE, open: P14
        // left it open]; outer band start 6-10 RMW [CLAUDE]; air density 1.15 kg/m^3 [CLAUDE]
        internal const double TcRmwMinE = 30000.0, TcRmwMaxE = 60000.0, TcDeficitMinE = 2000.0, TcDeficitMaxE = 8000.0;
        internal const double TcHollandBMin = 1.0, TcHollandBMax = 2.5, TcGenesisLatMinDeg = 8.0, TcGenesisLatMaxDeg = 20.0;
        internal const double TcLifeMinE = 4.0 * 86400.0, TcLifeMaxE = 10.0 * 86400.0, TcBucketE = 10.0 * 86400.0;
        internal const int TcSectors = 12;
        internal const double TcGenesisShare = 0.14;
        internal const int TcBandsMin = 2, TcBandsMax = 5;
        internal const double TcCrossingAngleDeg = 15.0, TcBandOuterMin = 6.0, TcBandOuterMax = 10.0, TcInflowDeg = 20.0;
        internal const double AirDensityE = 1.15;

        // ---- MCS / squall lines: rows of 330 km reference [CLAUDE; old rows were 12 troposphere depths, BodyParams.cs:178], births per
        // (row, column, bucket of 12 h) [OLD BodyParams.cs:178], life 6-18 h [OLD BodyParams.cs:178, unsourced], radius 0.18-0.42 row, aspect
        // 1-1.8 [OLD BodyParams.cs:179, Generator.cs:2199], existence share 0.03 of the belt presence [CLAUDE: count calibration for ~60
        // systems]; squall-line mode 0.3 of the systems, aspect 3-5, axis across the steering [CLAUDE, NEW]
        internal const double McsRowE = 330000.0, McsBucketE = 43200.0, McsLifeMinE = 6.0 * 3600.0, McsLifeMaxE = 18.0 * 3600.0;
        internal const double McsRadiusMin = 0.18, McsRadiusMax = 0.42, McsShare = 0.03, McsLatMaxDeg = 35.0;
        internal const double SquallShare = 0.3, SquallAspectMin = 3.0, SquallAspectSpan = 2.0;

        // ---- w terms (reference m/s) [CLAUDE: orders of magnitude, no source read]: frontal / conveyor ascent per unit slab 0.10, dry slot
        // 0.05, subtropical subsidence 0.005, migratory-high subsidence 0.008, ITCZ mean ascent 0.01, MCS core 0.2, TC eyewall 1.0, bands 0.3,
        // eye -0.1; Ekman: eddy viscosity 10 m^2/s; orography: N 0.01 1/s (P2 4.T Froude rule); Coriolis cap at 12 deg [OLD Generator.cs:191]
        internal const double WFrontE = 0.10, WDryE = 0.05, WSubE = 0.005, WHighE = 0.008, WBeltE = 0.01, WMcsE = 0.2;
        internal const double WTcEyewallE = 1.0, WTcBandE = 0.3, WTcEyeE = -0.1;
        internal const double EkmanViscosityE = 10.0, BruntE = 0.01, CoriolisCapDeg = 12.0;
        // the three w heights (I1 "w at BL top, mid, jet"): 1 000, 5 000, 9 000 m reference [CLAUDE: BL top and jet = I1 wind levels 1 and 3]
        // as shares of an 11 km troposphere [CLAUDE]; geostrophic saturation 2 x jet [OLD Generator.cs:1350]; 25 deg friction turning and
        // 0.65 speed at the surface [OLD Generator.cs:1355-1356]
        internal static double WHeightRefM(int k) { return k == 0 ? 1000.0 : (k == 1 ? 5000.0 : 9000.0); }
        internal const double TroposphereE = 11000.0, SaturationJetFactor = 2.0, FrictionTurnDeg = 25.0, FrictionSpeed = 0.65;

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

        // derived (body units)
        internal readonly double Sh, Sv, St;
        // the minimum feature width (PRE-P18 C6): three texels of the grid level that carries the skeleton, grid L0 256^2 per face; its
        // largest equal-angle step (face centre) is (pi / 2) / 256 x R: 3.68 km on Kerbin, so 11.0 km (old: three texels of the 512 x 256
        // map, 22 km)
        internal readonly double MinWidthM;
        internal readonly double GridL0TexelM;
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
