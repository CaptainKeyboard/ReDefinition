using System;

namespace AtmoSim.Core
{
    // The inputs of the weather generator for one body. Everything the weather depends on comes from here, from the seed
    // and from the height/ocean grid; there are no per-body constants in the generator code.
    public sealed class BodyParams
    {
        public string Name = "Kerbin-like";
        public double RadiusM = 600000.0;
        // Sidereal rotation period (B09 dump of KSP's Kerbin: 21549.425 s; the solar day is 21600 s).
        public double RotationPeriodS = 21549.425;
        // The orbital year in seconds (SeasonClock.YearSeconds).
        public double YearS = 9203544.6;
        // The subsolar longitude's phase (rad): the generator's sun stands over WrapPi(SunLonOffsetRad - (Omega - 2 pi / YearS) ut). 0 offline; the game sets it from its
        // own light (GeneratorBodies, PRUEFPROTOKOLL 518)
        public double SunLonOffsetRad = 0.0;
        // KSP has no axial tilt; the season phase is artificial. The generator needs a tilt as an input of the insolation.
        public double ObliquityRad = 0.4084;
        public double SolarFluxWm2 = 1361.0;
        public double SurfacePressurePa = 101325.0;
        public double GravityMs2 = 9.81;
        public double GasConstant = 287.0;
        public double Cp = 1004.0;
        // Stand-in for the KSP temperature curves (B09 samples): annual mean surface temperature, lapse rate, tropopause height.
        public double SurfaceMeanK = 288.0;
        public double LapseKPerM = 0.0065;
        public double TropopauseM = 11000.0;
        // Day-night surface temperature swing of dry land under a clear sky at the equator.
        public double DiurnalLandAmpK = 6.0;
        // P1 (planet independence): the lengths, heights and speeds of the weather's smaller structures follow the body's own scales (BodyDerived.DepthM, JetSpeed0, the deformation radius) instead of
        // fixed metres. false = the fixed numbers of the rounds before (the historical profiles Round1 to Round3 and Signed set it so that their hashes reproduce).
        public bool BodyScaledLengths = true;
        // The system radius as a share of the deformation radius (Rossby), and the bounds of the system radius as shares of the body radius.
        public double SystemRadiusFactor = 0.75, SystemRadiusMinShare = 0.12, SystemRadiusMaxShare = 0.45;
        // Measured sea-level zonal-mean temperature at |latitude| 0, 15, ..., 90 degrees (the B09 dump of KSP's temperature curves); null uses the insolation model.
        public double[] ProfileK;
        // Seasonal lag of the sea surface behind the sun, in days of the body's year fraction (0.07 = 7 % of the year).
        public double SeaSeasonLagYearFraction = 0.08;
        // Season phase of the moist belt and the jet behind the sub-solar latitude, as a fraction of the year.
        public double CirculationLagYearFraction = 0.05;

        // Ocean fraction target of the synthetic maps (the real grid of B09 replaces them).
        public double OceanFractionTarget = 0.7;
        // Ice model: freezing point of the body's liquid at zero salinity, its salinity shift per psu, the salinity of the sea.
        public double FreezeK0 = 273.15;
        public double FreezeShiftKPerPsu = -0.054;
        public double SalinityPsu = 35.0;
        // Mixed-layer depth of the sea (heat store of the ice model), metres.
        public double MixedLayerDepthM = 30.0;
        public double SeaHeatCapacityPerM3 = 4.186e6;
        // Dust and sand: lifted over dry land above the wind threshold on dusty bodies.
        public bool Dusty = false;
        public double DustWindThresholdMs = 9.0;
        // A body locked to its star: the sub-solar point stays fixed.
        public bool TidallyLocked = false;

        // Precipitation: the absolute bands below are in water-equivalent mm/h times this body factor (thin or dry atmospheres rain less).
        public double PrecipBodyFactor = 1.0;

        // Switches of the A/B runs.
        public bool WavesEnabled = true;
        public bool CellsEnabled = true;
        // Iteration 2 of the B10 proof (RESULT.md H6): slots in sectors of the parallel (a comb) instead of independent uniform longitudes. Off in the signed generator.
        public bool CombPlacement = false;
        // System generations: lifetime range in days of 86400 s (a generation of a slot lasts one period drawn once per slot).
        public double SystemLifeMinDays = 4.0; // 3.0 in the signed generator and in rounds 1 and 2 (Round2() restores it)
        public double SystemLifeMaxDays = 6.0;

        // Ocean fraction and terrain height on a regular grid; null means the synthetic maps of the seed.
        public HeightGrid Grid;

        public double Omega { get { return DMath.TwoPi / RotationPeriodS; } }
        public double DayS { get { return RotationPeriodS; } }
        public double FreezePointK { get { return FreezeK0 + FreezeShiftKPerPsu * SalinityPsu; } }

        // ---- levers of tuning round 1 (RESULT.md, TUNING ROUND 1). The values below are the round-1 values; Signed() restores the signed generator. ----
        // L1: factor on the seasonal anomaly of the insolation model (thermal inertia of the seasons). 1 = signed.
        public double SeasonalResponse = 0.40;
        // L2: ocean heat convergence (W/m2) that lifts the equilibrium of the ice-free mixed layer by flux / SeaExchangeWm2K. 0 = signed.
        public double SeaHeatFluxWm2 = 30.0;
        // L3: the snow window as a fraction of the body's year (0 = the signed 160 steps of 6 h).
        public double SnowWindowYearFraction = 40.0 / 365.25;
        // L4: share of the cloud and stratiform driver that does not depend on the temperature (0 = the signed H = h_T Hrel).
        // WOLKEN-KONZEPT F1-D8 (2026-11-29): 1, the cloud's presence by the relative-humidity proxy alone (lift saturates air at any temperature; the water it holds follows
        // the temperature through the rain rate); 0.20 up to round 7 (Round6() restores it).
        public double LiftSaturationFloor = 1.0;
        // F1-D8: the moisture source's floor over land (ha = floor + (1 - floor) sea share): 0.30, so the inland air holds enough moisture for the storm tracks' decks over the
        // continents (TUNING, no source; general knowledge: the mid-latitude storm tracks are among the cloudiest places over land as over the sea); 0.04 up to round 7. The floor
        // is the water the oceans carry inland, so it scales with the body's ocean share (full from half the surface, none on a body without water: the generator's criterion
        // 12 asks a body without ocean for a mean cover of at most 0.05).
        public double LandMoistureFloor = 0.30;
        // F1-D8: whether the floor scales with the ocean share (false up to round 7: the floor 0.04 stood everywhere).
        public bool LandFloorByWater = true;
        // Item 1a, THE COVER BUDGET (CoverBudget, konzepte/1a.md): the law's numbers per level (starting values; tuned only in the final tuning phase, INTEGRATION T),
        // the layers' overlap correlation (the meso stage's G = rho Gc + sqrt(1 - rho^2) Go with rho 0.8 couples two layers at 0.64), the shallow cumulus water per
        // instability above its threshold, the upwelling's cooling of the sea off a west coast (K, and its e-folding distance offshore, km), the stability law's weight of
        // the air-sea temperature difference (per 10 K), and the polar descent over ice land (1a: the polar caps' clear areas). All TUNING, no source read.
        public CoverBudget.Coefficients Cover = CoverBudget.Coefficients.Default;
        public double OverlapRho = 0.64;
        // (coarse calibration 11-30: 0.4, was 0.6: the daytime shallow cumulus damped the day's heating so much that the zonal means fell 3.4 K below the game's
        // curves; 5a's diurnal cycle replaces this term)
        public double ShallowCuGain = 0.4;
        // (the e-folding distance as a share of the body's radius: Earth's ~600 km of 6371 km; Kerbin's 600 km radius gives 57 km, so the cold tongue hugs the coast)
        public double UpwellingK = 4.0, UpwellingRadiusShare = 0.094;
        public double StabilityAirSeaK = 1.0;
        public double PolarDescent = 0.6;
        // the humidity short of saturation at which the stratiform rain starts under a closed deck (coarse calibration 11-30)
        public double RainSurplusOffset = 0.4;
        public double StratThreshold = 0.065; // 0.08 in round 2 (Round2() restores it), 0.075 in round 1 (Round1() restores it)
        public double CellRainThreshold = 0.02;
        // L4 (c): convergence lift of the moist belt (0 = signed) and the shift of the belt centre by a longitude wave (rad).
        public double ItczLift = 1.6; // 0.45 in round 1 (Round1() restores it)
        public double ItczWiggleRad = 0.06;
        // L5/L7: cells in the extratropics need a trigger (a front); the front term of the presence probability (0.8 = signed).
        public bool CellTrigger = true;
        public double CellFrontTerm = 0.30; // 0.35 in rounds 1 and 2 (Round2() restores it)
        // The trigger factor of the extratropics: SmoothStep(lo, hi, front strength).
        public double CellTriggerLo = 0.6, CellTriggerHi = 1.0;
        // L6: soft-saturation constant of the geostrophic wind as a multiple of the jet speed (the signed generator used max(15, 2 U_jet)); gust noise amplitude.
        public double WindSatJetFactor = 1.2;
        public double WindSatMinMs = 15.0;
        public double GustNoise = 0.25;
        // L10: systems are periodic around their parallel (images of the envelope, integer wavenumber); false = the signed generator, whose systems of small circumference have a seam at the antipode of the centre.
        public bool PeriodicSystems = true;
        // L8 (e): snow and the rain/snow type freeze at the fresh-water point (snow is fresh water); the signed generator used the freezing point of the sea (271.26 K at 35 psu).
        public bool SnowUsesFreshFreezingPoint = true;
        // L8 (f): the albedo of the melting ice follows the snow depth continuously (the signed step at 0.02 m made the ice jump when the snow crossed it).
        public bool SmoothSnowAlbedo = true;
        public double SnowFreezeK { get { return SnowUsesFreshFreezingPoint ? FreezeK0 : FreezePointK; } }
        // The snow-to-rain change of the fall type (PrecipTypeMath): the centre and the width of the logistic share of snow, in degrees C of the wet-bulb temperature (absolute: a body whose water freezes elsewhere has it in its PRECIP rule).
        public double PrecipCentreC = PrecipTypeMath.DefaultCentreC, PrecipWidthC = PrecipTypeMath.DefaultWidthC;
        // The level of precipitation (0 to 1) of a rate in mm per hour, which sets the wet-bulb offset of the type; the game fills it from the body's band table, null (the offline tool) uses PrecipTypeMath.ToolLevel.
        public Func<double, double> PrecipLevelOf;
        // true = the fixed type model of the rounds before the unification (PrecipTypeMath.LegacyFractions); the historical profiles Round1 to Round3 and Signed set it so that their hashes reproduce.
        public bool PrecipTypeLegacy = false;

        // ---- levers of tuning round 2 (RESULT.md, TUNING ROUND 2). The values below are the round-2 values; Round1() restores the round-1 generator, Signed() the signed one. ----
        // R2a: every system generation has its own tilt, curl (comma head), wavelength, widths, latitude, speed and a longitude-dependent amplitude (storm-track zones); false = the round-1 comb.
        public bool Round2Systems = true;
        // Front tilt of a generation in units of the wave phase gradient (the cold front trails equatorward and westward), range; the curl of the poleward head, range (in units of the half-length ly).
        public double SystemTiltMin = -0.30, SystemTiltMax = 0.85;
        public double SystemCurlMax = 1.0;
        // Wavelength factor range (times 3 r) of the wave number distribution; the along-track envelope in wavelengths; the share of the generations that are isolated single lows.
        public double SystemLambdaMin = 0.7, SystemLambdaMax = 1.5;
        // Zonal modulation of the system amplitude (storm-track zones, share of the amplitude) and the per-generation speed factor spread.
        public double SystemZonalAmp = 0.25, SystemSpeedSpread = 0.22; // 0.18 in round 2 (Round2() restores it)
        // R2b: the moist belt meanders and breaks (longitude-dependent position, width and strength, land/sea shift), the subtropical dry zone meanders, trade-wind cumulus fills the dry zone; false = round 1.
        public bool Round2Itcz = true;
        public double ItczMeanderScale = 0.9, ItczBreakLo = 0.05, ItczBreakHi = 0.85;
        // Cover of the trade-wind cumulus field in the dry zone (share of cloud water).
        public double FairWeatherCloud = 0.25;
        // R2c: soft onset of the stratiform rain (softplus width, in units of the driver) and rain-cell structure inside the rain areas (amplitude, 0 = none); false = round 1.
        public bool Round2Rain = true;
        public double RainSoftness = 0.04, RainCellAmp = 0.40;
        // R2d: snow melt by positive degree-days of a temperature distribution (spread in K) with a radiation term (mm per K and day per unit of mean insolation); false = round 1.
        public bool Round2Snow = true;
        public double SnowTempSpreadK = 6.0, SnowMeltRadPerUnit = 8.0;

        // ---- levers of tuning round 3 (RESULT.md, TUNING ROUND 3). The values below are the round-3 values; Round2() restores the round-2 generator. ----
        // R3a: the orientation of the front of a generation is drawn as an ANGLE from the meridian (degrees, positive = the front trails equatorward and westward) over a wide range instead of
        // a tilt range of one sign, so neighbouring systems do not share a diagonal; the systems fade toward the pole from SystemPoleFadeLo to SystemPoleFadeHi (rad of latitude).
        public bool Round3Systems = true;
        public double SystemAngleMinDeg = -55.0, SystemAngleMaxDeg = 70.0;
        // The pressure amplitude of a system as a share of the surface pressure (0.025 in the signed generator and in rounds 1 and 2), and the lifetime of a generation (3 to 6 days before).
        public double SystemAmpFraction = 0.025;
        // The steering speed of a system as a multiple of the jet speed of its latitude (1 in rounds 1 and 2).
        public double SystemSpeedFactor = 1.08;
        // Item 1b (occupancy): the share of generations left empty, and the spacing (in units of the two systems' scales) below which a generation yields to an occupied
        // one of a lower slot over their common life. Starting values of 1b, fitted offline to 3 to 5 systems per hemisphere (not tuned to the look).
        public double TemplateEmptyShare = 0.15, TemplateSpacing = 0.35;
        // the parent systems' scale L: log-uniform from TemplateScaleShare of the body radius up by the factor exp(TemplateScaleSpread) (coarse calibration 11-30: 0.26 to
        // 0.44 rad, the reference's 15 to 25 degrees of arc)
        public double TemplateScaleShare = 0.26, TemplateScaleSpread = 0.5261;
        // ITEM 9 N7 FOR THE TROPICS (step 3b, 12-01): the organised convective systems (clusters with gaps) that replace the convergence belt's smooth lift.
        // ConvSystemShare: the chance of a site's draw under the full belt; rows of ConvSystemRowDepths troposphere depths; births in buckets of
        // ConvSystemBucketS; life ConvSystemLifeMinH to ConvSystemLifeMaxH; radius ConvSystemRadiusMin to Max of the row; the core's ascent ConvSystemAmp.
        public double ConvSystemShare = 1.0, ConvSystemRowDepths = 12.0, ConvSystemBucketS = 43200.0, ConvSystemLifeMinH = 6.0, ConvSystemLifeMaxH = 18.0;
        public double ConvSystemRadiusMin = 0.18, ConvSystemRadiusMax = 0.42, ConvSystemAmp = 1.3;
        // the candidate slots of a hemisphere's storm track (each its own sector of the parallel)
        public int TemplateSlots = 6;
        // Item 1b: the subtropical highs per hemisphere (0: the zonal descent belt alone)
        public int SubtropicalHighs = 3;
        // Half-range of the latitude scatter of a generation around the jet latitude, in units of its half-length (0.6 in round 2).
        public double SystemLatScatter = 0.4;
        // The share of the front strength in the cloud and stratiform driver (0.7 in the signed generator and in rounds 1 and 2): the fronts of round 3 have a constant wavelength across them
        // and so a smaller area of strong gradient than before.
        public double FrontCloudGain = 1.15;
        // The amplitude window of a generation: 0 = sin^2 of the life phase (signed, rounds 1 and 2); above 0 a flat-topped smoothstep window rising over this share of the life.
        // (coarse calibration 11-30: a flat-topped life window, rising and falling over 0.3 of the life each, so a system is near full strength for most of its
        // life; the sin^2 window left most systems at a third of their strength at any time, PrintAmplitudes 11-30)
        public double WindowRise = 0.3;
        // Item 1a's non-ascent cloud (PRUEFPROTOKOLL 521): the share of a stable sea under its cap that holds a broken stratocumulus deck away from the upwelling (which
        // closes it toward 1), and the share of a system's cold sector over the sea that the cold air's cells cover. 0 / 0: the state before (C_total 0.32).
        public double MarineScBase = 0.5, ColdAirCells = 0.6;
        public double SystemPoleFadeLo = 1.0, SystemPoleFadeHi = 1.35;
        // R3b: mature-stage structure of a system as a function of its life phase: a cloud spiral around the low (windings grow with the age) and a dry slot (a clear wedge between
        // the cold-front band and the cloud head). Amplitudes are shares of the available moisture; the spiral radius is SpiralRadiusFactor times the half-length of the system.
        public bool MatureStructure = true;
        public double SpiralAmp = 1.0, SpiralRadiusFactor = 1.1, SpiralTurnsMin = 0.35, SpiralTurnsMax = 1.25;
        public double DrySlotDepth = 0.90, DrySlotAngleDeg = 38.0;
        public double MaturityLo = 0.30, MaturityHi = 0.70;
        // R3c: clusters of the moist belt with a common envelope (a broad longitude pattern of wavenumbers 2 and 3) and softer cores; false = the round-2 patches.
        public bool Round3Itcz = true;
        public double ItczClusterLo = -0.45, ItczClusterHi = 1.05, ItczEnvelopeLo = -0.55, ItczEnvelopeHi = 0.45, ItczOffClusterFloor = 0.12;
        // R3d: the radiation heating of the snow surface above the air temperature (K per unit of mean insolation, an enhanced degree-day model); 0 = round 2.
        public double SnowRadiativeHeatK = 6.0;
        // R3e: the snow on sea ice enters the ice integration with a memory (days): the snow of the evaluation time counts less for the steps long before it, so a quick change of the snow
        // does not move the whole integrated history; 0 = round 2 (the same snow depth for every step).
        public double IceSnowMemoryDays = 8.0;

        // ---- levers of tuning round 4 (package E43, wind by height and vertical motion). The values below are the round-4 values; Round3() restores the round-3 generator. ----
        // R4a: the wind of a height above the ground comes from HeightWind (friction layer with Ekman turning, thermal-wind veering, jet, return flow aloft, trades reversed aloft);
        // false = the round-3 profile (one speed factor for the system wind, the jet added above 40 % of the tropopause).
        public bool HeightWind = true;
        // Jet level as a share of the tropopause height, depth of the friction layer as a share of it, the turning of the wind across the friction layer (degrees, the surface wind blows
        // across the isobars toward low pressure), the veering of the system wind with height in a warm sector (backing in a cold sector), the westerlies aloft over the Hadley cell as a
        // share of the jet speed.
        public double JetHeightFactor = 0.85, BoundaryLayerFraction = 0.09, EkmanTurnDeg = 25.0, VeerDeg = 35.0, TradeAloftFraction = 0.35;

        // Diagnostic (the close-up of one system in isolation): only this slot of this hemisphere is evaluated (-1 = all). Not a lever of the proof.
        public int DebugSingleSlot = -1, DebugSingleHemisphere = 0;

        // ---- levers of tuning round 5 (package CBGEN, the life of the convective cells). The values below are the round-5 values; Round4() restores the round-4 generator. ----
        // R5a: a convective cell is born at any time of its 3-hour bucket and lives on into the next one (its life is 1 to 3 hours, so only the bucket before can still hold one): the number of
        // living cells is the same at every time of the day. false = the round-4 draw, in which a cell lives wholly inside its bucket: no cell is alive at a bucket's edges, and the area under
        // cells of strength above 0.3 swings with the bucket from 0 at its edges to 2.3 % of the globe in its middle (CbGeneratorMeasure).
        public bool StationaryCells = true;

        // ---- levers of tuning round 6 (package CELLS, the strength of the convective cells). The values below are the round-6 values; Round5() restores the round-5 generator. ----
        // R6a: the strength of a cell follows the energy of the air it grows in. The updraft of a convective cell is w = sqrt(2 CAPE) (parcel theory, buoyancy converted to
        // kinetic energy), so the strength, which stands for the updraft in units of the full-strength cell, goes with the square root of the energy: s = (E / CellEnergyFull)^(w / 2) for E below
        // CellEnergyFull, 1 above it. E is the energy index of the point on the scale of the presence probability's drivers: the buoyancy of the surface air above the trigger threshold
        // (0.9 max(0, inst - 0.35), inst = the humidity, warm-anomaly and insolation index of the surface air: land-sea, season and time of day enter through it) plus CellLiftEnergyShare times
        // the lift term (front term and convergence lift). w = CellInstabilityWeight: 1 = the physical square root, 0 = off (the strength is the footprint times the life, as in round 4), in
        // between a weaker dependence. A cell over cold sea at night is weak, a cell over warm moist land in the afternoon is full.
        public double CellInstabilityWeight = 1.0;
        // The energy at which a cell has its full strength: the buoyancy term of a moist warm surface in the afternoon, 0.9 (0.85 - 0.35) = 0.45 (inst 0.85, the humid tropics at midday).
        public double CellEnergyFull = 0.45;
        // The share of the lift term that counts as energy of the cell. Forced ascent at a front releases the energy stored in the air but does not add buoyancy, so a cell that has only the
        // lift is a shallow one: about a third of the energy of a tropical afternoon cell (literature, unverified: frontal convection CAPE a few hundred J/kg against 1000 to 3000). Tuned
        // against the rain of the fronts (E40-cells-result.md).
        public double CellLiftEnergyShare = 0.35;
        // R6b: the updraft of a full-strength cell in m/s is w = CellUpdraftScale sqrt(CellBuoyancyNumber g H), g the surface gravity and H the troposphere depth of the body (the parcel energy
        // of a column is g H times the dimensionless buoyancy: w^2 / (g H) = B). CellBuoyancyNumber is that dimensionless number: 6 m/s on a body with g H = 103 005 m2/s2 (9.81 m/s2, 10.5 km)
        // is B = 3.5e-4; CellUpdraftScale is the body's multiplier (1 = derived). It does not enter the weather (the field's window and the anvil take it, WeatherGenerator.CellUpdraftMs).
        public double CellBuoyancyNumber = 3.5e-4, CellUpdraftScale = 1.0;

        // ---- levers of tuning round 7 (rain follows the rain clouds; the owner 2026-11-28: it rains only under rain clouds, and not under every rain cloud at every time). The values
        // below are the round-7 values; Round6() restores the round-6 generator. ----
        // R7a: stratiform rain falls only from a column the lift has saturated. Until round 6 its driver began 0.04 (RainSoftness) BELOW the stratiform threshold with a skirt of
        // drizzle and reached its line 0.04 above it, which is exactly where the sky column saturates the levels above the mixed layer (SkyColumn: LiftSat01 = 1): the whole skirt rained
        // from air that holds no deep cloud (a cover of 0.1 to 0.3), on about half of a Kerbin-like body at any time. true: no rain below that saturation; above it the rate rises
        // smoothly over one RainSoftness to the line it had. false = round 6.
        public bool RainFromRainCloud = true;
        // R7b: inside the rain cloud it does not rain everywhere and always: a second drifting lattice, RainGapCells rain cells wide (the rain bands of a system; the rain cells'
        // own lattice of two troposphere depths is finer than a texel of the weather maps and only varies the rate), leaves the places dry where its value lies below this number
        // (a smooth step of +- RainCellDryEdge about it), so under one deck there are places and times without rain. 0 = none (round 6). The lattice's values are a smoothed uniform
        // noise, bunched about one half [tuning; the rain's share of the planet measured by the map sky's dump, PRUEFPROTOKOLL 421; the real one is about a tenth of the time outside
        // the convergence zones and the deserts, Trenberth and Zhang 2018, hourly data at 0.25 degrees].
        // (coarse calibration 11-30: dry share 0.33 (12-01, after step 3b took the belt's smooth rain away), was 0.66: with 1a's closed decks fewer than the old background-and-ramp decks, two thirds of dry gaps left the
        // planet's rain at 4 %; the climate test asks 5 to 25 %, Trenberth and Zhang 2018 about a tenth)
        public double RainCellDryShare = 0.33, RainCellDryEdge = 0.06, RainGapCells = 4.0;
        // R7c: the nimbostratus' base comes down with its rain (WMO International Cloud Atlas, nimbostratus): the sky column's levels inside the mixed layer are saturated where the
        // lift has saturated the column above AND the gap lattice lets rain fall (Weather.RainSheet01, a product of two smooth steps that is 1 where the first drop falls and 0 three
        // RainCellDryEdge below the dry share). So the low sheet stands where it rains, with a narrow rim; a saturated deck that does not rain is the middle and high levels' sheet
        // alone. Read only with RainFromRainCloud.

        // B (the new sky, SkyColumn): read only by SkyColumn.Derive; no existing output depends on them. All shares of the troposphere (TropopauseM).
        // Every one is a per-body lever (cfg GENERATOR { LEVERS { } }); the defaults are Earth-derived and written into Kerbin's cfg as well.
        // SkyStableShare [TUNING, per body]: the stable layer's share at the reference state (no net descent, full surface forcing): 0.18 = 2 km of an 11 km troposphere, the top of the
        // WMO low etage (surface to 2 km in all regions, ICA Table 6) taken as the typical top of the boundary layer's clouds [derived from an Earth etage, not a measured BL depth].
        // SkyDescentGain [TUNING]: the divergence at full descent over that at the reference, minus 1: 1 = doubled, Bretherton's typical range 3 to 6e-6 1/s (Atm S 547 lecture 16).
        // SkyInversionGain [TUNING]: the same for the inversion jump (descent warms the air above the layer); 1 = doubled at full descent, no source for the size.
        // SkyStableShareMin [TUNING, per body]: the floor (a surface inversion where the ground is not heated, e.g. polar night over land): 0.02 of the troposphere; no source.
        public double SkyStableShare = 0.18, SkyDescentGain = 1.0, SkyInversionGain = 1.0, SkyStableShareMin = 0.02;
        // SkyEntrainmentShare: the share of the mixed layer's air that is entrained free-tropospheric air in its steady state, lambda = w_e / (w_e + C_T V) "~ 0.3 for w_e = 0.5 cm/s and
        // C_T V = 1 cm/s" (Bretherton, Atm S 547 lecture 16, eqs. 16.37, 16.38b); the rest is air last in contact with the surface. It sets the surface air's relative humidity.
        public double SkyEntrainmentShare = 0.3;
        // SkyInversionWidth [TUNING]: the depth of the transition at the top of the mixed layer and at the edges of the convective layer, as a share of that layer's depth (the shallow
        // cumulus ramp and the humidity blends); no source. SkyFrontSurfaceWidth [TUNING]: the depth, as a share of the troposphere, over which a level passes from below to above the
        // frontal surface; no source.
        public double SkyInversionWidth = 0.2, SkyFrontSurfaceWidth = 0.08;
        // SkyShallowRampShare [TUNING, WOLKEN-KONZEPT F1-D8]: the depth of the convective layer over which the shallow cumulus share of the background rises from 0 (the inversion on
        // the base: a capped deck) to full, as a share of the mixed layer's depth; no source. The inversion's own width (0.2) made the split between cumulus and sheet a step of up
        // to 0.35 between neighbouring map texels once cold humid air saturates (PRUEFPROTOKOLL 451): a capped deck passes into a cumulus field over tens of km, not one texel.
        public double SkyShallowRampShare = 0.6;
        // SkyEntrainmentZoneShare [TUNING, WOLKEN-KONZEPT F1-D8]: the half depth, as a share of the mixed layer's depth, over which a level's humidity passes from the mixed layer's to
        // the free air's (the entrainment zone at the layer's top; general knowledge, NOT READ: 0.2 to 0.4 of the depth). It was the inversion's width (0.2); with the free air
        // saturated by the lift over a dry mixed layer, 0.2 made the low level a step of 0.49 between neighbouring texels whose layer tops differ by 0.014 of the troposphere.
        public double SkyEntrainmentZoneShare = 0.4;
        // The low, middle and high level of the humidity profile [TUNING, per body; derived from Earth]: the middles of the WMO etages in the temperate zone (low 0 to 2 km, middle 2 to
        // 7 km, high 5 to 13 km, ICA Table 6) over the top of the high etage (13 km): 1/13, 4.5/13, 9/13.
        public double SkyLevelLowShare = 1.0 / 13.0, SkyLevelMidShare = 4.5 / 13.0, SkyLevelHighShare = 9.0 / 13.0;
        // The Magnus constants of the substance that condenses in the body's air (e_s = e0 exp(a t / (b + t)), t in C): water by default, as the WMO CIMO Guide (2008) gives them. A body
        // whose clouds are of another substance states its own pair (and the temperature its t is counted from, CondensateZeroK).
        public double CondensateMagnusA = MoistAir.MagnusA, CondensateMagnusB = MoistAir.MagnusB, CondensateZeroK = MoistAir.ZeroCelsiusK;

        // The round-6 generator: every lever of round 7 (and of F1-D8, which extends it) switched off.
        public BodyParams Round6()
        {
            var p = Clone();
            p.RainFromRainCloud = false;
            p.RainCellDryShare = 0.0;
            p.LiftSaturationFloor = 0.20;
            p.LandMoistureFloor = 0.04;
            p.LandFloorByWater = false;
            // the round-6 sky column: the shallow cumulus ramp and the entrainment zone's blend were the inversion width (review of 8a1207c3)
            p.SkyShallowRampShare = p.SkyInversionWidth;
            p.SkyEntrainmentZoneShare = p.SkyInversionWidth;
            return p;
        }

        // The round-5 generator: every lever of round 6 and 7 switched off (20 000-query hash 233D55A4D9EE2E43).
        public BodyParams Round5()
        {
            var p = Round6();
            p.CellInstabilityWeight = 0.0;
            return p;
        }

        // The round-4 generator: every lever of round 5 and 6 switched off (20 000-query hash 2D072A29599D4050).
        public BodyParams Round4()
        {
            var p = Round5();
            p.StationaryCells = false;
            return p;
        }

        // The round-3 generator: every lever of round 4, 5 and 6 switched off (20 000-query hash A3F0491D2808765F).
        public BodyParams Round3()
        {
            var p = Round6();
            p.StationaryCells = false;
            p.CellInstabilityWeight = 0.0;
            p.BodyScaledLengths = false;
            p.HeightWind = false;
            p.PrecipTypeLegacy = true;
            return p;
        }

        // The round-2 generator: every lever of round 3 switched off (20 000-query hash D01F43163C7A1646).
        public BodyParams Round2()
        {
            var p = Round6();
            p.StationaryCells = false;
            p.CellInstabilityWeight = 0.0;
            p.BodyScaledLengths = false;
            p.HeightWind = false;
            p.PrecipTypeLegacy = true;
            p.Round3Systems = false; p.MatureStructure = false; p.Round3Itcz = false; p.SnowRadiativeHeatK = 0.0; p.IceSnowMemoryDays = 0.0;
            p.SystemSpeedSpread = 0.18; p.SystemLifeMinDays = 3.0; p.SystemLatScatter = 0.6; p.SystemAmpFraction = 0.025; p.SystemSpeedFactor = 1.0; p.WindowRise = 0.0; p.FrontCloudGain = 0.7; p.CellFrontTerm = 0.35; p.StratThreshold = 0.08;
            return p;
        }

        // The round-1 generator: every lever of round 2 switched off (20 000-query hash 3A3A34F462C55CAC).
        public BodyParams Round1()
        {
            var p = Round2();
            p.Round2Systems = false; p.Round2Itcz = false; p.Round2Rain = false; p.Round2Snow = false; p.ItczLift = 0.45; p.StratThreshold = 0.075;
            return p;
        }

        // The generator exactly as signed (iteration 1): every lever of round 1 at its signed value.
        public BodyParams Signed()
        {
            var p = Round2();
            p.Round2Systems = false; p.Round2Itcz = false; p.Round2Rain = false; p.Round2Snow = false;
            p.SeasonalResponse = 1.0; p.SeaHeatFluxWm2 = 0.0; p.MixedLayerDepthM = 12.0; p.SnowWindowYearFraction = 0.0; p.LiftSaturationFloor = 0.0;
            p.StratThreshold = 0.12; p.CellRainThreshold = 0.15; p.ItczLift = 0.0; p.ItczWiggleRad = 0.0; p.CellTrigger = false; p.CellFrontTerm = 0.8;
            p.WindSatJetFactor = 2.0; p.WindSatMinMs = 15.0; p.GustNoise = 0.0; p.SnowUsesFreshFreezingPoint = false; p.PeriodicSystems = false; p.SmoothSnowAlbedo = false;
            return p;
        }

        public BodyParams Clone() { return (BodyParams)MemberwiseClone(); }

        public static BodyParams KerbinLike() { return new BodyParams(); }

        // Dry, thin, cold: no oceans, dusty.
        public static BodyParams DunaLike()
        {
            return new BodyParams
            {
                Name = "Duna-like",
                RadiusM = 320000.0, RotationPeriodS = 65517.86, YearS = 17315400.14, ObliquityRad = 0.44,
                SolarFluxWm2 = 590.0, SurfacePressurePa = 6000.0, GravityMs2 = 2.94, SurfaceMeanK = 215.0, LapseKPerM = 0.0045,
                TropopauseM = 20000.0, OceanFractionTarget = 0.0, Dusty = true, DustWindThresholdMs = 10.0,
                DiurnalLandAmpK = 25.0, PrecipBodyFactor = 0.15
            };
        }

        // Thick and hot.
        public static BodyParams EveLike()
        {
            return new BodyParams
            {
                Name = "Eve-like",
                RadiusM = 700000.0, RotationPeriodS = 80500.0, YearS = 5657995.15, ObliquityRad = 0.05,
                SolarFluxWm2 = 2900.0, SurfacePressurePa = 506625.0, GravityMs2 = 16.7, SurfaceMeanK = 340.0, LapseKPerM = 0.006,
                TropopauseM = 14000.0, OceanFractionTarget = 0.7, DiurnalLandAmpK = 2.0, PrecipBodyFactor = 2.0
            };
        }

        // An ocean world.
        public static BodyParams LaytheLike()
        {
            return new BodyParams
            {
                Name = "Laythe-like",
                RadiusM = 500000.0, RotationPeriodS = 52980.88, YearS = 104661432.1, ObliquityRad = 0.1,
                SurfacePressurePa = 60795.0, GravityMs2 = 7.85, SurfaceMeanK = 290.0, LapseKPerM = 0.0055,
                TropopauseM = 9000.0, OceanFractionTarget = 0.95, DiurnalLandAmpK = 4.0, PrecipBodyFactor = 0.8
            };
        }

        // A slow rotator (rotation period ten days): a day-night circulation instead of zonal bands.
        public static BodyParams SlowRotator()
        {
            var p = KerbinLike();
            p.Name = "Slow-rotator";
            p.RotationPeriodS = 864000.0;
            p.ObliquityRad = 0.05;
            p.DiurnalLandAmpK = 20.0;
            p.OceanFractionTarget = 0.3;
            return p;
        }

        // A body without oceans (the ocean-off control of the Kerbin-like set).
        public static BodyParams NoOcean()
        {
            var p = KerbinLike();
            p.Name = "No-ocean";
            p.OceanFractionTarget = 0.0;
            return p;
        }

        // A cold body: sea ice stays all year.
        public static BodyParams ColdWorld()
        {
            var p = KerbinLike();
            p.Name = "Cold-world";
            p.SurfaceMeanK = 258.0;
            return p;
        }

        // A tidally locked body.
        public static BodyParams TidallyLockedWorld()
        {
            var p = KerbinLike();
            p.Name = "Tidally-locked";
            p.RotationPeriodS = p.YearS;
            p.TidallyLocked = true;
            p.ObliquityRad = 0.0;
            p.OceanFractionTarget = 0.5;
            return p;
        }

        // An Earth-like body with the real Earth's size and rotation (scale sanity check, not part of the gate).
        public static BodyParams EarthLike()
        {
            var p = KerbinLike();
            p.Name = "Earth-like";
            p.RadiusM = 6371000.0;
            p.RotationPeriodS = 86164.0;
            p.YearS = 31556926.0;
            return p;
        }
    }
}
