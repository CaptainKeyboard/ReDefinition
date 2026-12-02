using System;
using System.Collections.Generic;

namespace AtmoSim.Core
{
    // One convective cell of the generator's lattice at a time (WeatherGenerator.Cells): the numbers the point version draws it from. At distance r from the centre the cell's strength is
    // Strength exp(-r^2 / RadiusM^2) (the strongest cell wins where footprints overlap).
    public struct ConvectiveCell
    {
        public double LatRad, LonRad;
        // The e-folding radius of the footprint (m): 3.4 to 6 km on a body with a 15 km lattice.
        public double RadiusM;
        // The strength at the centre, 0 to 1: the life envelope times the ramp of the presence margin times the factor of the energy term.
        public double Strength;
        // The age as a share of the life (0 birth, 1 death), the life and the age in seconds.
        public double Phase, LifeS, AgeS;
        // The draw of the cell's top (0 to 1) and the top it gives (m above the surface; the generator's Weather.CellTopM at the cell).
        public double Tower, TopM;
        // The presence probability at the centre and the energy factor there.
        public double Presence, EnergyFactor;
        // The convective rain rate at the centre (mm/h, with the body's factor on the bands) and its level on the 0 to 1 scale of the precipitation maps (Level01).
        public double RainMmH, RainLevel;
        // B (the new sky; only from Cells(..., sky: true), else 0): the cell's energy as a share of a full cell (at the centre), and the top of its tower from the field: base
        // (SkyColumn at the centre) plus the depth to the tropopause times the energy share and the life stage (SkyColumn.CellTopShare), as a share of the troposphere and in m.
        // TopM above stays the random draw it was.
        public double Energy01, TopShare, TopPhysM;
    }

    // One organised convective system (item 9 N7, konzepte/9.md section 3; WeatherGenerator.Systems): its values FROZEN AT BIRTH (place and time) and its place now.
    // A system of row Row and column Col is born in the birth bucket Bucket at T0S; it moves with its row's steering wind (V_sys = the steering; the downshear
    // propagation c_p of the concept is not built). Ascent per level at the place: Strength x env(age) x exp(-r2 / k), k = 1 (low), 1.44 (middle), 2.56 (high),
    // r2 the ellipse distance (RadiusM along the axis AxisRad times Aspect, across it divided by Aspect).
    public struct ConvectiveSystem
    {
        public long Row, Col, Bucket;
        // The birth: time (s), place (rad), the belt's presence there and then (the existence draw lies below it), and the margin (presence - draw)
        public double T0S, LatBirthRad, LonBirthRad, PresenceAtBirth, Margin;
        public double LifeS, RadiusM, AxisRad, Aspect;
        // The strength at birth: the core's ascent (ConvSystemAmp x the draw) times the ramp of the birth margin (no life envelope)
        public double Strength;
        // At the time asked: the centre (rad), the age (s) and the life envelope (0 to 1)
        public double LatRad, LonRad, AgeS, Envelope;
    }

    // One tower (a child) of an organised convective system (item 9 N7 step 4.1, konzepte/9.md "Children"; WeatherGenerator.Towers). Generation g of its system is
    // born at T0 + g x the system's generation step; a child lives 30 to 60 min with a sin^2 envelope; its place is the system's centre plus the outflow offsets of
    // its last three generations (the lineage), fixed in the system's co-moving frame.
    public struct ConvectiveTower
    {
        // its system (row, column, birth bucket), its generation and index in it
        public long SystemRow, SystemCol, SystemBucket;
        public int Generation, Index;
        public double BirthS, LifeS, AgeS, Envelope;
        public double LatRad, LonRad;
        // the tower's radius (m) and its strength now (the system's strength at the child's birth x the child's draw x its envelope)
        public double RadiusM, Strength;
    }

    // One anvil disc of a child at the tropopause (item 9 step 4.2b, WeatherGenerator.AnvilDiscs): its centre carried by the anvil level's wind, its radius by
    // the outflow law, its weight (0 to 1) rising over the child's first quarter and thinning over its debris time.
    public struct AnvilDisc
    {
        public double LatRad, LonRad, RadiusM, Weight;
    }

    public enum PrecipKind { None = 0, Rain = 1, Sleet = 2, Snow = 3, Dust = 4 }

    public enum PrecipLevel { None = 0, Flurries = 1, Light = 2, Moderate = 3, Heavy = 4, Blizzard = 5 }

    // One evaluation of the generator. Plain data; filled by WeatherGenerator.Sample.
    public struct Weather
    {
        public double TempK, TempMeanK, SurfaceTempK, PressureAnomPa, Humidity, Uplift, FrontKPer100Km, Instability;
        public double CloudWater, Coverage, PrecipMmH, ConvectiveShare, Density3D;
        public double WindEast, WindNorth, WindSpeed, GustFactor;
        public double CellStrength, Dust, SnowFrac, SleetFrac, RainFrac, OceanFraction;
        public PrecipKind Type;
        // Vertical profile parameters of the column (for the local 3D window): stratiform layer base/thickness/amount, cell top.
        public double LayerBaseM, LayerThicknessM, LayerAmount, CellTopM;
        // Round 4 (E43): the life phase (0 birth, 1 death) and the life span in seconds of the strongest cell at the point (0, 0 where there is none).
        public double CellPhase, CellLifeS;
        // P1: the factor on the fixed heights of the column (BodyDerived.HeightScale; 0 in a Weather that was not made by Sample reads as 1).
        public double HeightScale;
        // Round 6 (CELLS): the updraft of a full-strength cell of the body in m/s (WeatherGenerator.CellUpdraftMs; 0 in a Weather that was not made by Sample: no tower updraft).
        public double CellUpdraftMs;
        // Round 6 (CELLS): the presence probability of a convective cell at the point (the draw of a lattice cell passes where it exceeds the cell's own number) and the factor of the energy term on
        // the strength (0 where the probability is below 0.02: no cell is looked for).
        public double CellPresence, CellEnergyFactor;
        // B (the new sky): the raw inputs of SkyColumn.Derive, filled by Sample(..., sky: true) only (0 otherwise). No existing output reads them.
        // The fronts, continuous in space and time (blended over the systems by their temperature envelopes, WeatherGenerator.FrontTerm): WarmFront01 / ColdFront01 the nearness to a
        // warm / cold front (the envelope's amplitude as a share of the body's front amplitude, times 1 at the front falling to 0 at the warm-sector centre and the cold-air centre);
        // FrontAmp01 the envelopes' amplitude; FrontSurfaceShare the height of the frontal surface over the point as a share of the troposphere (0 at the front and in the warm air, rising
        // to 1 over the quarter wavelength into the cold air: ahead of a warm front, behind a cold front).
        public double WarmFront01, ColdFront01, FrontAmp01, FrontSurfaceShare;
        // Descent01: large-scale descent 0 to 1 (high pressure, the subtropical descent, the dry slot); Heating01: the forcing of the mixed layer's top 0 to 1 (1 over sea, the noon sun
        // over land); LiftSat01: how far the dynamic cloud driver is toward the stratiform rain onset (1 = saturated low stratiform layer); MoistureIndex: Hrel, the generator's moisture index (the moisture
        // source times the belt's moistening times the subtropical drying; above 1 in the moist belt: an index, not a relative humidity; Humidity above is h_T Hrel); MoistureSource: its
        // first factor, the surface's supply of water (0.04 dry land to 1 sea); CellEnergy01: the cell energy over CellEnergyFull (0 where no cell is looked for); CellReach01: that energy
        // times the largest life stage x footprint of the cells around (SkyColumn.CellStage; the share of the depth from base to tropopause the tallest tower reaches at the point).
        public double Descent01, Heating01, LiftSat01, MoistureIndex, MoistureSource, CellEnergy01, CellReach01;
        // sky only: how far the air below a rain cloud is moistened by its rain (0 to 1; 1 where stratiform rain can fall: the nimbostratus' low sheet, round 7)
        public double RainSheet01;
        // Item 5a: the dawn fog weight, 0 to 1 (land, calm, clear, the second half of the night, gone as the day heats; konzepte/5a.md 3.2)
        public double FogDawn01;
        // The parts of CloudWater before its cap at 1.5: the humidity background (bg), the dynamic lift and fronts (stratiform, the low stratiform layer), the convective cells (0.7 x strength) plus the
        // trade-wind cumulus. CloudWater = min(1.5, sum).
        public double CloudBackground, CloudDynamic, CloudConvective;
        // Item 1a, THE COVER BUDGET (CoverBudget; every sample): the ascent reaching each level (AscentLow/Mid/High, 0 to about 1.4), the levels' relative humidity and cloud
        // fraction (RhBudgetLow/Mid/High, LevelLow/Mid/High 0 to 1, the low one including the inversion stratocumulus), the cumuliform fraction, the inversion stability 0 to 1
        // (the lower troposphere's stability: descent plus the air over a colder sea), the sea surface temperature (K) and the column's opaque cover (the union without the high level).
        // Coverage is the union of all four (C_total).
        public double AscentLow, AscentMid, AscentHigh, RhBudgetLow, RhBudgetMid, RhBudgetHigh, LevelLow, LevelMid, LevelHigh, CumuliformFraction, Stability01, SeaTempK, CoverOpaque;
        // Item 1b: the kind of the middle sheet (0 altocumulus, 0.5 altostratus translucidus, 1 altostratus opacus) and of the high sheet (0 cirrus, 1 cirrostratus), from the
        // synoptic templates (0 where no template sets them); the cold sector (0..1, 5a's open cells).
        public double MidSheetKind, HighSheetKind, ColdSector01;
        // N1 (the flow field): the parts of the ground wind the wind of every height is made of (WeatherGenerator.WindAt): the pressure systems' wind (FlowSysE/N), the cells'
        // zonal-mean circulation with the hemisphere sign applied (FlowZonE/N), the low-level flow toward the sub-solar point (FlowSsE/N), the sector's warmth -1 to 1, the
        // shifted absolute latitude, the season's lag and the hemisphere sign. Filled by every Sample; not in the hash.
        public double FlowSysE, FlowSysN, FlowZonE, FlowZonN, FlowSsE, FlowSsN, FlowWarmth, FlowLa, FlowDLag;
        public int FlowHs;

        // Cloud density (0..1.5) at an altitude of this column: a stratiform layer with a sin^2 profile plus towering cells.
        public double DensityAt(double altM)
        {
            double strat = StratDensityAt(altM);
            double s = HeightScale > 0.0 ? HeightScale : 1.0;
            double cellD = CellStrength * DMath.SmoothStep(300.0 * s, 1500.0 * s, altM) * (1.0 - DMath.SmoothStep(CellTopM - 1500.0 * s, CellTopM, altM));
            double d = strat + 0.9 * cellD;
            return d > 1.5 ? 1.5 : d;
        }

        // The stratiform part of DensityAt: the sin^2 layer of the column.
        public double StratDensityAt(double altM)
        {
            if (altM > LayerBaseM && altM < LayerBaseM + LayerThicknessM)
            {
                double sv = DMath.Sin(DMath.Pi * (altM - LayerBaseM) / LayerThicknessM);
                return LayerAmount * sv * sv;
            }
            return 0.0;
        }
    }

    // The deterministic synoptic weather generator: a pure function of (body, seed, position, altitude, UT). No state, no
    // checkpoints. The only caches are per-thread and hold values that are themselves pure functions of the UT.
    // Technique references: Held-Hou and Rhines scalings for the circulation numbers, the Stefan law for ice (SurfaceLayer.cs),
    // degree-day melt, the wet-bulb snow fraction of plan 09 section 3.5.
    public sealed class WeatherGenerator
    {
        // Coefficients of the cloud and rain proxies (CW = bg + X + cell part; P = kP max(0, X - c1) + kC cell).
        public const double UpliftGain = 1.1, FrontGain = 0.7;
        // the cover budget's level list (per thread: samples run on several workers)
        [ThreadStatic] private static double[] UnionScratch;
        // The stratiform threshold and the cell rain threshold are BodyParams (levers L4; the signed values are 0.12 and 0.15).
        public const double StratRateMmH = 4.0, ConvRateMmH = 12.0;
        public const double CellHourBucketS = 10800.0;
        // Phase speed (m/s) of the equatorial waves that modulate the ITCZ lift: westward.
        public const double ItczWaveSpeedMs = 6.0;
        public const int MaxSlots = 8;
        // The convergence lift that the cloud sees; a larger BodyParams.ItczLift (round 2) adds rain only.
        public const double ItczCloudLiftMax = 0.7;
        // Round 2: wave numbers of the travelling longitude waves that shape the moist belt, the subtropical dry zone and the clusters of the belt.
        public const int WaveCount = 14;
        private static readonly int[] WaveK = { 1, 2, 3, 4, 5, 6, 8, 11, 2, 3, 5, 3, 4, 7 };
        public const double FrontSharp = 1.6;
        private static readonly double[] LevelAnchors = { 0.04, 0.2, 0.4, 0.6, 0.8 };
        public const double FrontTilt = 0.45;
        public const double FrontEnvelopeAlong = 0.45, FrontEnvelopeAcross = 1.28;
        private const double TiltNorm = 1.0966090; // sqrt(1 + FrontTilt^2)

        public readonly BodyParams Body;
        public readonly BodyDerived D;
        public readonly ulong Seed;
        public readonly HeightGrid Grid;
        private readonly double a, fcrit;
        private readonly double fx0;

        // The body is read at construction and during every Sample (the per-thread frame cache is keyed on the generator and the UT):
        // treat a BodyParams instance as immutable once it has been handed to a generator; make a Clone to vary a switch.
        public WeatherGenerator(BodyParams body, ulong seed)
        {
            Body = body; Seed = seed; D = new BodyDerived(body);
            a = body.RadiusM;
            CellUpdraftMs = body.CellUpdraftScale * DMath.Sqrt(body.CellBuoyancyNumber * body.GravityMs2 * body.TropopauseM);
            // item 9's systems: the row height (rad) and the rows a sample looks at: a system reaches sqrt(cut) x its largest radius x the largest aspect (1.8) rows
            // from its centre, which lies within 0.35 rows of its row's centre (plus the half row of the sample's own place)
            systemRowH = body.ConvSystemRowDepths * body.TropopauseM / a;
            systemReach = (int)Math.Ceiling(DMath.Sqrt(SystemCutR2) * body.ConvSystemRadiusMax * SystemAspectMax + 0.85);
            systemsOn = body.ConvSystemShare > 0.0 && body.ItczLift > 0.0 && systemRowH > 1.2 / SystemRowLimit;
            Grid = body.Grid ?? MapGen.Continents(180, 90, body.OceanFractionTarget, seed);
            fcrit = 2.0 * body.Omega * 0.20791169081775934; // f at 12 degrees: the Coriolis cap near the equator
            fx0 = fcrit * fcrit;
        }

        // ---- per-UT frame (cached per thread) -----------------------------------------------------------------------------

        private struct Slot
        {
            public bool Valid;
            public double LatC, LonC, CosLatC, K, InvLx2, InvLy2, InvLxT2, InvLyT2, Lx, Ly, Tilt, Amp, Bk;
            // Circumference of the slot's parallel (m) where the system is periodic around the body (L10, PeriodicSystems), else 0.
            public double Circ;
            // Round 2 (BodyParams.Round2Systems): curl of the poleward head (eastward displacement in half-lengths), the equatorward envelope (own half-length) and the flag of the individual generation.
            public bool R2;
            public double Cv, LyE, InvLyE2, InvLyTE2;
            // Round 3 (BodyParams.Round3Systems): the front has its own tilt TiltT (SepT), independent of the tilt of the pressure wave.
            public bool SepT;
            public double TiltT, KT;
            // Round 3 (BodyParams.MatureStructure): the mature-stage structure of the system as a function of its life phase. Rsp: radius of the spiral (m); SpW: winding angle at Rsp (rad);
            // SpPhi0: phase of the spiral arm; SpGain, DsGain: strength of the spiral and the dry slot (0 in the first part of the life); DsAx, DsAy: axis of the dry slot in the frame
            // (east, poleward) of the system.
            public bool Mature;
            public double Rsp, SpW, SpPhi0, SpGain, DsGain, DsAx, DsAy;
        }

        private sealed class Frame
        {
            public WeatherGenerator Owner;
            public double Ut = double.NaN;
            public double DLand, DSea, DLag, SinDLand, CosDLand, SunLon, ItczLat, PhW, Ph3, Ph5;
            // Round 2: phases of the travelling waves of the moist belt, the dry zone and the clusters (rad, include the drift), see WavePhase.
            public readonly double[] Wp = new double[WaveCount];
            public bool Ready0, Ready1;
            public readonly Slot[] Slots = new Slot[2 * MaxSlots];
            // Item 1b: the synoptic templates per slot (the parent, a polar comma, a secondary wave)
            public readonly SynopticTemplate.System[] Tmpl = new SynopticTemplate.System[2 * MaxSlots * TemplatesPerSlot];
        }

        public const int TemplatesPerSlot = 3;
        [ThreadStatic] private static SynopticTemplate.Output TemplateScratch;
        [ThreadStatic] private static double[] TemplateHashes;

        [ThreadStatic] private static Frame tl;

        private Frame GetFrame(double ut)
        {
            Frame f = tl;
            if (f == null) { f = new Frame(); tl = f; }
            if (f.Owner == this && f.Ut == ut) return f;
            FillFrame(f, ut);
            return f;
        }

        // The frame's time terms (no hemisphere set up; SetupHemisphere does that on demand). Also for a frame of its own (the systems' births, item 9 step 3), so the
        // thread's sample frame is not overwritten.
        private void FillFrame(Frame f, double ut)
        {
            f.Owner = this; f.Ut = ut; f.Ready0 = false; f.Ready1 = false;
            double eps = Body.ObliquityRad, y = Body.YearS;
            double x = DMath.TwoPi * DMath.Frac(ut / y);
            f.DLand = -eps * DMath.Cos(x);
            f.DSea = -eps * DMath.Cos(x - DMath.TwoPi * Body.SeaSeasonLagYearFraction);
            f.DLag = -eps * DMath.Cos(x - DMath.TwoPi * Body.CirculationLagYearFraction);
            f.SinDLand = DMath.Sin(f.DLand); f.CosDLand = DMath.Cos(f.DLand);
            double rate = Body.Omega - DMath.TwoPi / y;
            f.SunLon = DMath.WrapPi(Body.SunLonOffsetRad - rate * ut);
            f.ItczLat = 0.55 * f.DLag;
            // the waves of the ITCZ: wavenumbers 2 (belt centre), 3 and 5 (lift), travelling west at D.ItczWaveMs (a share of the jet speed; ItczWaveSpeedMs of the historical profiles), phases from the seed
            ulong hw = Hash.Of(Seed, 0, 0, 21);
            double drift = D.ItczWaveMs * ut / a;
            f.PhW = DMath.TwoPi * Hash.Draw(hw, 0) + 2.0 * drift;
            f.Ph3 = DMath.TwoPi * Hash.Draw(hw, 1) + 3.0 * drift;
            f.Ph5 = DMath.TwoPi * Hash.Draw(hw, 2) + 5.0 * drift;
            if (Body.Round2Itcz)
            {
                // each wave has a seeded phase and a seeded phase speed of 3 to 9 m/s, westward for the belt waves and either way for the cluster waves
                ulong hq = Hash.Of(Seed, 0, 0, 33);
                for (int k = 0; k < WaveCount; k++)
                {
                    double u = Hash.Draw(hq, k), v = Hash.Draw(hq, 40 + k);
                    double speed = 3.0 + 6.0 * v;
                    if (k >= 8 && u > 0.5) speed = -speed;
                    f.Wp[k] = DMath.TwoPi * u + WaveK[k] * speed * ut / a;
                }
            }
        }

        public double DeclinationLag(double ut)
        {
            double x = DMath.TwoPi * DMath.Frac(ut / Body.YearS);
            return -Body.ObliquityRad * DMath.Cos(x - DMath.TwoPi * Body.CirculationLagYearFraction);
        }

        // Jet latitude (rad, positive) and speed of a hemisphere (+1 north, -1 south) at a time: poleward and weaker in summer.
        public double JetLatitude(int hemiSign, double ut) { return D.JetLat0 + 0.22 * hemiSign * DeclinationLag(ut); }

        public double JetSpeed(int hemiSign, double ut)
        {
            double s = DMath.Clamp(hemiSign * DeclinationLag(ut) / 0.4084, -1.0, 1.0);
            return D.JetSpeed0 * (1.0 - 0.3 * s);
        }

        // Item 1b: one generation's track, a pure function of (hemisphere, slot, generation): its life, its start, the absolute latitude of its triple point, its
        // longitude at mid-life, its angular speed and its scale, plus whether it is a cut-off low; false when the slot is off.
        private bool TemplateTrack(int h, int j, double gen, out double life, out double off, out double tm, out double latAbs, out double lonMid, out double omega,
            out double scale, out bool headOnly, out bool empty)
        {
            life = off = tm = latAbs = lonMid = omega = scale = 0.0; headOnly = false; empty = true;
            int hs = h == 0 ? 1 : -1;
            ulong hj = Hash.Of(Seed, h * 64 + j, 0, 11);
            double lifeMin = Body.SystemLifeMinDays * 86400.0, lifeMax = Body.SystemLifeMaxDays * 86400.0;
            life = lifeMin + (lifeMax - lifeMin) * Hash.Draw(hj, 0);
            off = Hash.Draw(hj, 1) * life;
            ulong hg = Hash.Of(Seed, h * 64 + j, (long)gen, 12);
            tm = off + (gen + 0.5) * life;
            double dLag = -Body.ObliquityRad * DMath.Cos(DMath.TwoPi * (DMath.Frac(tm / Body.YearS) - Body.CirculationLagYearFraction));
            double s = DMath.Clamp(hs * dLag / 0.4084, -1.0, 1.0);
            double uj = D.JetSpeed0 * (1.0 - 0.3 * s) * Body.SystemSpeedFactor * (1.0 + Body.SystemSpeedSpread * (2.0 * Hash.Draw(hg, 13) - 1.0));
            double jetLat = D.JetLat0 + 0.22 * hs * dLag;
            // the scale: log-uniform 0.17 to 0.35 rad of arc (100 to 210 km on Kerbin; 1b: the look's proportions, not the deformation radius)
            // (coarse calibration 11-30, owner "Ja, grob kalibrieren": the reference's systems span 15 to 25 degrees of arc (1b step 1), so 0.26 to 0.44 rad;
            // the concept's start 0.17 to 0.35 left the storm tracks mostly clear)
            scale = a * Body.TemplateScaleShare * DMath.Exp(Body.TemplateScaleSpread * Hash.Draw(hg, 20));
            headOnly = Hash.Draw(hg, 33) < 0.15;
            latAbs = jetLat + (Hash.Draw(hg, 1) * 2.0 - 1.0) * 0.8 * scale / a - (headOnly ? 0.14 + 0.12 * Hash.Draw(hg, 34) : 0.0);
            latAbs = DMath.Clamp(latAbs, 0.35, 1.3);
            // the systems of a storm track travel together (a family): one angular speed for the hemisphere with a small spread, each slot in its own sector of the
            // parallel, jittered by 60 % of the sector, so they do not run through one another over their lives (a speed spread of 22 % let them pass each other
            // within a life and the occupancy test removed most of them)
            int nSlots = Body.TemplateSlots > 0 ? Body.TemplateSlots : D.SlotsPerHemisphere;
            // (the family's speed is the height-wind model's pattern speed at the jet's latitude, the one source of truth the layer coupling builds on: E43 R3)
            double omegaRef = HeightWind.PatternDriftMs(D, Body, D.JetLat0) * (1.0 - 0.3 * s) / (a * DMath.Cos(D.JetLat0));
            // (the spread is kept small: over a life of 5 days at 20 m/s a system travels about 8600 km, so 1 % moves it by at most about 90 km against its neighbours)
            omega = omegaRef * (1.0 + 0.01 * (2.0 * Hash.Draw(hg, 14) - 1.0));
            lonMid = DMath.WrapPi(DMath.TwoPi * (j + 0.5 + 0.6 * (Hash.Draw(hg, 0) - 0.5)) / nSlots + omegaRef * tm);
            empty = Hash.Draw(hg, 35) < Body.TemplateEmptyShare;
            return true;
        }

        // Item 1b (occupancy): whether a generation yields to an occupied generation of a lower slot that comes within s0 (L_i + L_j) of it at any of 8 times of their
        // common life. Pure (the lower slots' own yielding is not followed: an occupied lower generation blocks whether or not it yields itself).
        private bool TemplateYields(int h, int j, double gen)
        {
            double lifeJ, offJ, tmJ, latJ, lonJ, omJ, scJ; bool hoJ, emJ;
            TemplateTrack(h, j, gen, out lifeJ, out offJ, out tmJ, out latJ, out lonJ, out omJ, out scJ, out hoJ, out emJ);
            double t0 = tmJ - 0.5 * lifeJ, t1 = tmJ + 0.5 * lifeJ;
            for (int i = 0; i < j; i++)
            {
                double lifeI, offI, tmI, latI, lonI, omI, scI; bool hoI, emI;
                TemplateTrack(h, i, 0.0, out lifeI, out offI, out tmI, out latI, out lonI, out omI, out scI, out hoI, out emI);
                double g0 = DMath.Floor((t0 - offI) / lifeI), g1 = DMath.Floor((t1 - offI) / lifeI);
                for (double gi = g0; gi <= g1; gi += 1.0)
                {
                    TemplateTrack(h, i, gi, out lifeI, out offI, out tmI, out latI, out lonI, out omI, out scI, out hoI, out emI);
                    if (emI) continue;
                    double c0 = DMath.Max(t0, tmI - 0.5 * lifeI), c1 = DMath.Min(t1, tmI + 0.5 * lifeI);
                    if (c1 <= c0) continue;
                    double reach = Body.TemplateSpacing * (scI + scJ);
                    for (int k = 0; k < 8; k++)
                    {
                        double t = c0 + (k + 0.5) / 8.0 * (c1 - c0);
                        double lj = lonJ + omJ * (t - tmJ), li = lonI + omI * (t - tmI);
                        double cosd = DMath.Sin(latJ) * DMath.Sin(latI) + DMath.Cos(latJ) * DMath.Cos(latI) * DMath.Cos(DMath.WrapPi(lj - li));
                        if (DMath.Acos(DMath.Clamp(cosd, -1.0, 1.0)) * a < reach) return true;
                    }
                }
            }
            return false;
        }

        // Item 1b: the templates of one slot's generation at the frame's time: the parent (or a cut-off low), a polar comma in its cold sector (probability 0.4) and a
        // secondary wave on its band (probability 0.35, a wave born in the parent's second half). u: the life phase, w: the life window.
        private void BuildTemplates(Frame f, int h, int j, int idx, double gen, double u, double w)
        {
            double life, off, tm, latAbs, lonMid, omega, scale; bool headOnly, empty;
            TemplateTrack(h, j, gen, out life, out off, out tm, out latAbs, out lonMid, out omega, out scale, out headOnly, out empty);
            if (empty || TemplateYields(h, j, gen)) return;
            int hs = h == 0 ? 1 : -1;
            ulong hg = Hash.Of(Seed, h * 64 + j, (long)gen, 12);
            var hh = TemplateHashes ?? (TemplateHashes = new double[12]);
            for (int k = 0; k < 12; k++) hh[k] = Hash.Draw(hg, 21 + k);
            double lon = DMath.WrapPi(lonMid + omega * (f.Ut - tm));
            // (coarse calibration 11-30: 1.0 to 1.5, was 0.7 to 1.2: the bands and heads saturate the column and the rain falls from them)
            double ampCloud = 1.0 + 0.5 * Hash.Draw(hg, 36);
            double winter = DMath.Clamp(-hs * f.DLag / 0.4084, 0.0, 1.0);   // the storm amplitude is stronger in the hemisphere's winter (1b section 5)
            ampCloud *= 1.0 + 0.3 * winter;
            double pAmp = D.PressureAmpPa * (0.85 + 0.55 * Hash.Draw(hg, 2)), bk = D.FrontAmpK * (0.8 + 0.5 * Hash.Draw(hg, 5));
            double clip = D.Edge1 - 0.2618;
            int t0 = idx * TemplatesPerSlot;
            var parent = SynopticTemplate.Build(hs, hs * latAbs, lon, scale, u, w, hh, ampCloud, pAmp, bk, clip, headOnly, a, hg);
            f.Tmpl[t0] = parent;
            if (headOnly || !parent.Valid) return;
            // a polar comma in the cold sector: 0.25 to 0.4 of the parent, behind the band (frame: along the band 0.3 Lc, 4 to 8 band widths into the cold air)
            // (its presence and growth by the life phase alone: the gate on the stages' weight switched it on and off within an hour, and the stages' blend grew it
            // within a few hours, 0.136 of the amplitude per hour after the coarse calibration, AmplitudeChangePerHourAtHandOverIsSmall 11-30)
            if (Hash.Draw(hg, 37) < 0.4 && u > 0.2)
            {
                double along = 0.3 * parent.Lc, n = -(4.0 + 4.0 * Hash.Draw(hg, 38)) * parent.Wc;
                double fx = along * -parent.SinTc + n * parent.CosTc, fy = along * -parent.CosTc + n * -parent.SinTc;
                double clat, clon;
                SynopticTemplate.FrameToLatLon(parent, a, fx, fy, out clat, out clon);
                for (int k = 0; k < 12; k++) hh[k] = Hash.Draw(hg, 41 + k);
                // (at least four times the map's smallest feature: a smaller comma would only alias on the 7.4 km maps)
                double cs = DMath.Max(scale * (0.25 + 0.15 * Hash.Draw(hg, 39)), 4.0 * SynopticTemplate.MinWidthM(a));
                // (grows over 0.3 of the life, about a day or more, and fades with the parent's decay stage)
                double wc = w * DMath.SmoothStep(0.2, 0.5, u) * (1.0 - DMath.SmoothStep(0.8, 0.95, u));
                f.Tmpl[t0 + 1] = SynopticTemplate.Build(hs, clat, clon, cs, 0.45, wc, hh, 0.8 * ampCloud, 0.3 * pAmp, 0.3 * bk, clip, false, a, hg ^ 0xC0AA11UL);
            }
            // a secondary wave on the band, born in the parent's second half: it chains the frontal zone into the next wave
            if (Hash.Draw(hg, 40) < 0.35 && u > 0.4)
            {
                double along = (0.7 + 0.2 * Hash.Draw(hg, 53)) * parent.Lc;
                double fx = along * -parent.SinTc, fy = along * -parent.CosTc - parent.Kappa * along * along * 0.0;
                double clat, clon;
                SynopticTemplate.FrameToLatLon(parent, a, fx, fy, out clat, out clon);
                for (int k = 0; k < 12; k++) hh[k] = Hash.Draw(hg, 54 + k);
                double uc = DMath.Clamp((u - 0.4) * 1.2, 0.0, 0.5);
                // (the wave grows over a quarter of the parent's life, about a day: a secondary wave develops within a day, and nothing pops)
                double wc = w * DMath.SmoothStep(0.4, 0.65, u);
                f.Tmpl[t0 + 2] = SynopticTemplate.Build(hs, clat, clon, 0.6 * scale, uc, wc, hh, 0.9 * ampCloud, 0.5 * pAmp, 0.6 * bk, clip, false, a, hg ^ 0x5EC0DDUL);
            }
        }

        private void SetupHemisphere(Frame f, int h)
        {
            int hs = h == 0 ? 1 : -1;
            // (item 1b: the candidate slots are the templates' own number, not the old deformation-radius count)
            int n = Body.WavesEnabled ? (Body.TemplateSlots > 0 ? Math.Min(MaxSlots, Body.TemplateSlots) : D.SlotsPerHemisphere) : 0;
            double ut = f.Ut, y = Body.YearS;
            double lifeMin = Body.SystemLifeMinDays * 86400.0, lifeMax = Body.SystemLifeMaxDays * 86400.0;
            double r = D.SystemRadiusM;
            for (int j = 0; j < MaxSlots; j++)
            {
                int idx = h * MaxSlots + j;
                f.Slots[idx].Valid = false;
                for (int c = 0; c < TemplatesPerSlot; c++) f.Tmpl[idx * TemplatesPerSlot + c].Valid = false;
                if (j >= n || D.WaveGate <= 0.0) continue;
                // diagnostic switch for the close-up of one system (the other slots are off, the slot keeps its own hash): the generator with this switch set is not a generator of the proof
                if (Body.DebugSingleSlot >= 0 && (j != Body.DebugSingleSlot || h != Body.DebugSingleHemisphere)) continue;
                ulong hj = Hash.Of(Seed, h * 64 + j, 0, 11);
                double life = lifeMin + (lifeMax - lifeMin) * Hash.Draw(hj, 0);
                double off = Hash.Draw(hj, 1) * life;
                double tt = ut - off;
                double gen = DMath.Floor(tt / life);
                double u = tt / life - gen;
                double sw = DMath.Sin(DMath.Pi * u);
                // the amplitude window of a generation: sin^2 (signed), or (round 3, WindowRise > 0) a flat-topped window that rises over the first WindowRise of the life and falls over the last:
                // both have zero slope at the hand-over, the change in one hour stays below 0.5 % of the amplitude for WindowRise 0.35 and a life of 3 days
                double w = Body.WindowRise > 0.0 ? DMath.SmoothStep(0.0, Body.WindowRise, u) * DMath.SmoothStep(1.0, 1.0 - Body.WindowRise, u) : sw * sw;
                if (w < 1e-3) continue;
                ulong hg = Hash.Of(Seed, h * 64 + j, (long)gen, 12);
                double tm = off + (gen + 0.5) * life;
                double dLag = -Body.ObliquityRad * DMath.Cos(DMath.TwoPi * (DMath.Frac(tm / y) - Body.CirculationLagYearFraction));
                double s = DMath.Clamp(hs * dLag / 0.4084, -1.0, 1.0);
                double uj = D.JetSpeed0 * (1.0 - 0.3 * s);
                double jetLat = D.JetLat0 + 0.22 * hs * dLag;
                bool r2on = Body.Round2Systems;
                double r2 = r2on ? 0.6 + 0.7 * Hash.Draw(hg, 4) : 0.8 + 0.4 * Hash.Draw(hg, 4);
                double ly = 1.25 * r * r2;
                // Round 2: the poleward half-length is shorter than the equatorward one (the comma has a short head and a long tail), the latitude scatter is wider
                double lyP = r2on ? ly * (0.70 + 0.30 * Hash.Draw(hg, 12)) : ly;
                double lyE = r2on ? ly * (1.00 + 0.25 * Hash.Draw(hg, 11)) : ly;
                double latAbs = DMath.Clamp(jetLat + (Hash.Draw(hg, 1) * 2.0 - 1.0) * (r2on ? Body.SystemLatScatter : 0.5) * ly / a, 0.35, 1.35);
                double cosC = DMath.Cos(latAbs);
                double lon0 = (Hash.Draw(hg, 0) * 2.0 - 1.0) * DMath.Pi;
                // Comb placement (RESULT.md H6, iteration 2, switch BodyParams.CombPlacement): the longitude of slot j of n at mid-life lies in the sector j of the parallel,
                // jittered by 60 % of the sector width, in a frame that moves with the nominal angular jet speed, so the systems of one hemisphere do not overlap by chance.
                double comb = DMath.TwoPi * (j + 0.5 + 0.6 * (Hash.Draw(hg, 0) - 0.5)) / n;
                double omegaRef = D.JetSpeed0 / (a * DMath.Cos(D.JetLat0));
                double r1;
                if (r2on) { double d8 = Hash.Draw(hg, 8); r1 = Body.SystemLambdaMin + (Body.SystemLambdaMax - Body.SystemLambdaMin) * (0.3 * d8 + 0.7 * d8 * d8); }
                else r1 = 0.85 + 0.4 * Hash.Draw(hg, 3);
                double lambda = 3.0 * r * r1;
                // L10 (PeriodicSystems): a system on a small parallel wraps around the body; its envelope is summed over the images and the wavelength is an integer
                // fraction of the circumference, so the field has no seam at the antipode of the centre (the signed generator showed a straight edge there at high latitude).
                double circ = DMath.TwoPi * a * cosC;
                if (Body.PeriodicSystems && circ < 3.6 * lambda)
                {
                    // only the systems whose envelope reaches the antipode with a noticeable amplitude (parallels shorter than 3.6 wavelengths, poleward of about 53 degrees) change their wavelength
                    double nw = DMath.Floor(circ / lambda + 0.5);
                    if (nw < 1.0) nw = 1.0;
                    lambda = circ / nw;
                }
                double lx = (r2on ? (0.45 + 0.50 * Hash.Draw(hg, 9)) : 0.9) * lambda;
                double gate = w * D.WaveGate;
                var sl = new Slot();
                sl.Valid = true;
                sl.LatC = hs * latAbs; sl.CosLatC = cosC;
                double ujEff = r2on ? uj * Body.SystemSpeedFactor * (1.0 + Body.SystemSpeedSpread * (2.0 * Hash.Draw(hg, 13) - 1.0)) : uj;
                sl.LonC = Body.CombPlacement
                    ? DMath.WrapPi(comb + omegaRef * ut + (uj / (a * cosC) - omegaRef) * (ut - tm))
                    : DMath.WrapPi(lon0 + ujEff * (ut - tm) / (a * cosC));
                sl.K = DMath.TwoPi / lambda; sl.Lx = lx; sl.Ly = lyP; sl.Circ = Body.PeriodicSystems ? circ : 0.0;
                sl.InvLx2 = 1.0 / (lx * lx); sl.InvLy2 = 1.0 / (lyP * lyP);
                // the temperature anomaly (fronts) has a narrower envelope along the track and a longer one across: one dominant front per system
                double lxT = (r2on ? 0.30 + 0.20 * Hash.Draw(hg, 10) : FrontEnvelopeAlong) * lambda, lyT = (r2on ? 1.7 : FrontEnvelopeAcross) * lyP;
                sl.InvLxT2 = 1.0 / (lxT * lxT); sl.InvLyT2 = 1.0 / (lyT * lyT);
                sl.Tilt = FrontTilt * hs;
                double zon = 1.0;
                if (r2on)
                {
                    // tilt (the cold front trails equatorward and westward: x grows poleward), curl of the poleward head (the front bends toward east around the low),
                    // equatorward envelope, and the zonal modulation of the amplitude (storm-track zones; the phases belong to the hemisphere and the seed, not to the generation)
                    sl.R2 = true;
                    sl.Tilt = -(Body.SystemTiltMin + (Body.SystemTiltMax - Body.SystemTiltMin) * Hash.Draw(hg, 6)) * hs;
                    sl.TiltT = sl.Tilt;
                    if (Body.Round3Systems)
                    {
                        // Round 3: the front (the temperature and cloud band) has its own angle from the meridian, drawn over a wide range (the tilt is its tangent), so neighbouring systems
                        // rarely share one diagonal; the pressure wave keeps the tilt range of round 2 (a wide tilt of the pressure wave makes several minima inside one system)
                        double ang = (Body.SystemAngleMinDeg + (Body.SystemAngleMaxDeg - Body.SystemAngleMinDeg) * Hash.Draw(hg, 17)) * (DMath.Pi / 180.0);
                        sl.TiltT = -(DMath.Sin(ang) / DMath.Cos(ang)) * hs;
                        sl.SepT = true;
                        // the wavenumber along x shrinks with the tilt so that the wavelength ACROSS the front stays 3 r r1: a steep front would otherwise carry a wave train of
                        // parallel stripes (the gradient of the phase is KT sqrt(1 + tilt^2) = K)
                        sl.KT = sl.K / DMath.Sqrt(1.0 + sl.TiltT * sl.TiltT);
                    }
                    sl.Cv = Body.SystemCurlMax * Hash.Draw(hg, 7);
                    // the pressure low stays compact on the equatorward side (one clear minimum), the front (temperature) tail is long
                    double lyTe = 1.7 * lyP * (1.0 + 0.3 * Hash.Draw(hg, 11));
                    sl.LyE = lyTe; sl.InvLyE2 = 1.0 / (lyE * lyE); sl.InvLyTE2 = 1.0 / (lyTe * lyTe);
                    ulong hz = Hash.Of(Seed, h, 0, 31);
                    double lc = sl.LonC;
                    zon = DMath.Clamp(1.0 + Body.SystemZonalAmp * (0.7 * DMath.Sin(2.0 * lc + DMath.TwoPi * Hash.Draw(hz, 0)) + 0.5 * DMath.Sin(3.0 * lc + DMath.TwoPi * Hash.Draw(hz, 1))), 0.55, 1.6);
                }
                if (r2on && Body.MatureStructure)
                {
                    // Round 3: spiral and dry slot as a function of the life phase u of the generation (0 at birth, 1 at death). The spiral winds up with the age; both are
                    // absent in the first part of the life (the system is a wave) and fade with the amplitude window at the end.
                    double mat = DMath.SmoothStep(Body.MaturityLo, Body.MaturityHi, u);
                    if (mat > 0.0)
                    {
                        double tiltEff = -sl.TiltT * hs; // the front lies at x = tiltEff * (poleward distance)
                        double phiCf = DMath.Atan2(-1.0, -tiltEff);
                        double phiS = phiCf - (Body.DrySlotAngleDeg * (0.8 + 0.4 * Hash.Draw(hg, 16))) * (DMath.Pi / 180.0);
                        double turns = Body.SpiralTurnsMin + (Body.SpiralTurnsMax - Body.SpiralTurnsMin) * DMath.SmoothStep(0.15, 0.85, u) * (0.75 + 0.5 * Hash.Draw(hg, 14));
                        sl.Mature = true;
                        sl.Rsp = Body.SpiralRadiusFactor * ly;
                        sl.SpW = DMath.TwoPi * turns;
                        // the arm passes 40 degrees clockwise of the dry-slot axis at 0.7 of the spiral radius (the arm bounds the slot on the side away from the cold front)
                        sl.SpPhi0 = phiS - 40.0 * (DMath.Pi / 180.0) + 0.7 * sl.SpW + (Hash.Draw(hg, 15) - 0.5) * 0.6;
                        double gm = mat * sw * D.WaveGate;
                        sl.SpGain = Body.SpiralAmp * gm; sl.DsGain = Body.DrySlotDepth * gm;
                        sl.DsAx = DMath.Cos(phiS); sl.DsAy = DMath.Sin(phiS);
                    }
                }
                sl.Amp = D.PressureAmpPa * (r2on ? 0.85 + 0.55 * Hash.Draw(hg, 2) : 0.6 + 0.6 * Hash.Draw(hg, 2)) * gate * zon;
                sl.Bk = D.FrontAmpK * (r2on ? 0.8 + 0.5 * Hash.Draw(hg, 5) : 0.7 + 0.5 * Hash.Draw(hg, 5)) * gate * zon;
                f.Slots[idx] = sl;
                BuildTemplates(f, h, j, idx, gen, u, w);
            }
            // Item 1b, the family: each band runs to the triple point of the system in the sector to its west (the storm track's frontal zone as one chain)
            if (n > 1)
            {
                for (int j = 0; j < n; j++)
                {
                    int tp = (h * MaxSlots + j) * TemplatesPerSlot, tw = (h * MaxSlots + (j + n - 1) % n) * TemplatesPerSlot;
                    if (!f.Tmpl[tp].Valid || !f.Tmpl[tw].Valid || f.Tmpl[tw].HeadOnly) continue;
                    double qx, qy;
                    SynopticTemplate.LatLonToFrame(f.Tmpl[tp], a, f.Tmpl[tw].LatT, f.Tmpl[tw].LonT, out qx, out qy);
                    SynopticTemplate.ChainTo(ref f.Tmpl[tp], qx, qy, DMath.SmoothStep(0.0, 0.3, f.Tmpl[tw].Amp));
                }
            }
            if (h == 0) f.Ready0 = true; else f.Ready1 = true;
        }

        // B: one system's front at a point, added to the blends of Sample (sky only). amp: the system's temperature envelope (K); q: its front phase, the front lies where sin(q) = 0.
        // The phase distance to the nearest zero, |d| / (pi / 2) = u, runs 0 at the front to 1 at the warm-sector centre and the cold-air centre, where the nearest zero changes from one
        // front to the other: every blended term is built so that it is the same on both sides there (nearness 1 - u is 0, the frontal surface u is 1), so nothing jumps.
        // n even: the anomaly rises along the gradient of q, i.e. eastward, the direction the systems move, so cold air follows: a cold front, the cold side behind it (d < 0);
        // n odd: a warm front, the cold side ahead of it (d > 0). The frontal surface rises over the cold side from the ground at the front to the troposphere's top at the
        // cold-air centre [PROPOSAL: the field's own geometry, no slope constant].
        private static void FrontTerm(double amp, double q, ref double warm, ref double cold, ref double surface, ref double ampSum)
        {
            if (!(amp > 0.0)) return;
            double nf = DMath.Floor(q / DMath.Pi + 0.5);
            double d = q - nf * DMath.Pi;
            double u = (d < 0.0 ? -d : d) / DMath.HalfPi;
            if (u > 1.0) u = 1.0;
            bool coldFront = (((long)nf) & 1L) == 0L;
            if (coldFront) cold += amp * (1.0 - u); else warm += amp * (1.0 - u);
            bool coldSide = coldFront ? d < 0.0 : d > 0.0;
            if (coldSide) surface += amp * u;
            ampSum += amp;
        }

        // Cheap deterministic arc tangent (five-term minimax polynomial, error 1e-5 rad) and cosine (series to r^10, error below 1e-4) for the look of the mature structure,
        // which needs neither full precision nor the 16-term series of DMath; only + - * / and Floor, so the result is the same on every platform.
        private static double FastAtan2(double y, double x)
        {
            double ax = x < 0.0 ? -x : x, ay = y < 0.0 ? -y : y;
            if (ax == 0.0 && ay == 0.0) return 0.0;
            bool swap = ay > ax;
            double z = swap ? ax / ay : ay / ax, z2 = z * z;
            double a = z * (0.99986600 + z2 * (-0.33029950 + z2 * (0.18014100 + z2 * (-0.08513300 + z2 * 0.02083510))));
            if (swap) a = DMath.HalfPi - a;
            if (x < 0.0) a = DMath.Pi - a;
            return y < 0.0 ? -a : a;
        }

        private static double FastCos(double v)
        {
            double r = v - DMath.TwoPi * DMath.Floor(v * (1.0 / DMath.TwoPi) + 0.5);
            if (r < 0.0) r = -r;
            double sign = 1.0;
            if (r > DMath.HalfPi) { r = DMath.Pi - r; sign = -1.0; }
            double r2 = r * r;
            return sign * (1.0 + r2 * (-0.5 + r2 * (1.0 / 24.0 + r2 * (-1.0 / 720.0 + r2 * (1.0 / 40320.0 - r2 * (1.0 / 3628800.0))))));
        }

        // Round 3: the cloud spiral and the dry slot of a mature system at a point (x east, yh poleward of the system centre, metres). sp accumulates the spiral (an arm winding
        // cyclonically inward, in the frame where the hemisphere mirror is the same formula); ds takes the strongest dry-slot value.
        private static void MatureTerm(ref Slot s, double x, double yh, ref double sp, ref double ds)
        {
            double rs = s.Rsp, r2 = x * x + yh * yh;
            if (r2 >= 2.25 * rs * rs) return;
            double rn = DMath.Sqrt(r2) / rs;
            double psi = FastAtan2(yh, x) + s.SpW * rn - s.SpPhi0;
            double arm = 0.5 + 0.5 * FastCos(psi);
            arm = arm * arm * arm;
            double renv = (0.35 + 0.65 * DMath.SmoothStep(0.0, 0.3, rn)) * (1.0 - DMath.SmoothStep(0.5, 1.5, rn));
            sp += s.SpGain * renv * arm;
            // the lanes between the arms are drier than the arms (a spiral needs clear lanes to be seen): the dry factor of the lane grows with the radius inside the spiral disc
            double lane = s.DsGain * 0.9 * renv * (1.0 - arm) * DMath.SmoothStep(0.15, 0.6, rn);
            if (lane > ds) ds = lane;
            double along = (x * s.DsAx + yh * s.DsAy) / rs;
            if (along > 0.02)
            {
                // the dry slot: a wedge that opens away from the centre, soft edges and a rounded tip
                double perp = DMath.Abs(-x * s.DsAy + yh * s.DsAx) / rs;
                double hw = 0.14 + 0.30 * along;
                double wedge = 1.0 - DMath.SmoothStep(0.2, 1.15, perp / hw);
                double radial = DMath.SmoothStep(0.0, 0.45, along) * (1.0 - DMath.SmoothStep(0.8, 1.5, along));
                double d = s.DsGain * wedge * radial;
                if (d > ds) ds = d;
            }
        }

        // Item 1b: the subtropical highs. Their longitudes per hemisphere are the maxima of the 30-degree ocean share along the parallel (one scan per body, cached;
        // evenly spread on a body without ocean). Each is a descent ellipse: semi-axes 0.35 of the 30-degree circumference over their number, and 0.45 of that across;
        // the maximum sits 0.3 of the semi-axis east of the centre; the latitude follows the season (28 to 34 degrees plus 0.22 x the declination's lag).
        private double[] highLon;

        private double[] HighLongitudes()
        {
            var cached = highLon;
            if (cached != null) return cached;
            int nh = Body.SubtropicalHighs;
            var lons = new double[2 * nh];
            for (int hemi = 0; hemi < 2; hemi++)
            {
                double lat = (hemi == 0 ? 1.0 : -1.0) * 0.5236;
                var share = new double[360];
                for (int i = 0; i < 360; i++) share[i] = Body.Grid != null ? Body.Grid.MoistAt(lat, (i - 180) * DMath.Pi / 180.0) : 0.5;
                double total = 0.0; for (int i = 0; i < 360; i++) total += share[i];
                for (int k = 0; k < nh; k++)
                {
                    int best = -1; double bestV = -1.0;
                    for (int i = 0; i < 360; i++)
                    {
                        bool far = true;
                        for (int q = 0; q < k; q++)
                        {
                            double dl = DMath.Abs(DMath.WrapPi((i - 180) * DMath.Pi / 180.0 - lons[hemi * nh + q]));
                            if (dl < DMath.TwoPi / (nh + 1)) { far = false; break; }
                        }
                        if (far && share[i] > bestV) { bestV = share[i]; best = i; }
                    }
                    lons[hemi * nh + k] = total < 36.0 || best < 0 ? DMath.TwoPi * (k + 0.5) / nh - DMath.Pi : (best - 180) * DMath.Pi / 180.0;
                }
            }
            highLon = lons;
            return lons;
        }

        // (12-01: the highs of BOTH hemispheres at the signed latitude: taken from the sample's hemisphere alone, the two hemispheres' highs, whose latitudes
        // differ with the season (0.22 dLag), met the equator with different values, a step of the descent along it; the owner's red box on ref-cmp-1)
        private double HighsAt(double latRad, double lonRad, double dLag)
        {
            int nh = Body.SubtropicalHighs;
            var lons = HighLongitudes();
            double ax = 0.35 * DMath.TwoPi * a * DMath.Cos(0.5236) / nh, ay = 0.45 * ax;
            double sum = 0.0;
            for (int hemi = 0; hemi < 2; hemi++)
            {
                double hs = hemi == 0 ? 1.0 : -1.0;
                double latH = hs * (0.5236 + 0.22 * hs * dLag);
                for (int k = 0; k < nh; k++)
                {
                    double dx = DMath.WrapPi(lonRad - lons[hemi * nh + k]) * a * DMath.Cos(latRad) - 0.3 * ax;
                    double dy = (latRad - latH) * a;
                    double e = dx * dx / (ax * ax) + dy * dy / (ay * ay);
                    if (e < 9.0) sum += DMath.Exp(-e);
                }
            }
            return sum > 1.0 ? 1.0 : sum;
        }

        // Item 1b diagnostic: the synoptic templates of one hemisphere at a time: parents, polar commas, secondary waves (any argument may be null).
        public int TemplateCount(int hemi, double ut, out int commas, out int waves)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            int parents = 0; commas = 0; waves = 0;
            for (int j = 0; j < MaxSlots; j++)
            {
                int t0 = (hemi * MaxSlots + j) * TemplatesPerSlot;
                if (f.Tmpl[t0].Valid && f.Tmpl[t0].Amp > 0.05) parents++;
                if (f.Tmpl[t0 + 1].Valid && f.Tmpl[t0 + 1].Amp > 0.05) commas++;
                if (f.Tmpl[t0 + 2].Valid && f.Tmpl[t0 + 2].Amp > 0.05) waves++;
            }
            return parents;
        }

        // Item 1b diagnostic: each template's low-level ascent at a point (index slot x 3 + part); found the templates' steps of 11-30.
        public void DebugTemplateAscents(double latRad, double lonRad, double ut, double[] into)
        {
            Frame f = GetFrame(ut);
            int hemi = latRad >= 0.0 ? 0 : 1;
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            for (int k = 0; k < MaxSlots * TemplatesPerSlot && k < into.Length; k++)
            {
                var o = new SynopticTemplate.Output(); o.Clear();
                SynopticTemplate.Evaluate(f.Tmpl[hemi * MaxSlots * TemplatesPerSlot + k], a, latRad, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref o);
                into[k] = o.AscentLow;
            }
        }

        // Item 1b diagnostic: the cloud amplitude of every template of one hemisphere at a time, by its index (slot x 3 + parent / comma / wave; 0 where none).
        public void TemplateAmplitudes(int hemi, double ut, double[] into)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            for (int k = 0; k < MaxSlots * TemplatesPerSlot && k < into.Length; k++)
            {
                var t = f.Tmpl[hemi * MaxSlots * TemplatesPerSlot + k];
                into[k] = t.Valid ? t.Amp : 0.0;
            }
        }

        // The ascent's variation at a sample from its four neighbours half a texel away: per axis the larger one-sided difference, then the length of the pair.
        private static double Spread(double c, double e, double w, double n, double s)
        {
            double dx = DMath.Max(DMath.Abs(e - c), DMath.Abs(w - c)), dy = DMath.Max(DMath.Abs(n - c), DMath.Abs(s - c));
            return DMath.Sqrt(dx * dx + dy * dy);
        }

        // ITEM 5a, the day's heat at a place (konzepte/5a.md 3.2): h the hour angle (h > 0 afternoon), h0 the sunrise's; Q(h) = sinLat sinDs (h - h0) +
        // cosLat cosDs (sin h - sin h0), the integral of the sun's height since sunrise; DayHeat01 = Q(h) / Q(-h0) by day, 1 after sunset until midnight,
        // 0 from midnight to sunrise; polar night 0, polar day the integral over the whole day.
        public static double DayHeat01(double sinLat, double cosLat, double sinDs, double cosDs, double h)
        {
            h = DMath.WrapPi(h);
            double tanProd = cosLat > 1e-9 && cosDs > 1e-9 ? (sinLat / cosLat) * (sinDs / cosDs) : (sinLat * sinDs > 0.0 ? 1e9 : -1e9);
            double c = -tanProd;
            if (c >= 1.0) return 0.0;                         // polar night
            double h0 = c <= -1.0 ? -DMath.Pi : -DMath.Acos(c);
            double a = sinLat * sinDs, b = cosLat * cosDs, sinH0 = DMath.Sin(h0);
            double full = a * (-2.0 * h0) + b * (-2.0 * sinH0);
            if (!(full > 1e-12)) return 0.0;
            if (h <= h0) return 0.0;
            if (h >= -h0) return 1.0;
            return DMath.Clamp((a * (h - h0) + b * (DMath.Sin(h) - sinH0)) / full, 0.0, 1.0);
        }

        // ITEM 5a: the land's thermal drive, sqrt(DayHeat01) x sunSin^0.5 with a smooth lower end under a sun height of 0.1 (konzepte/5a.md 3.2)
        public static double LandDrive(double dayHeat, double sunSin)
        {
            return sunSin > 0.0 ? DMath.Sqrt(dayHeat) * DMath.Sqrt(sunSin) * DMath.SmoothStep(0.0, 0.1, sunSin) : 0.0;
        }

        // ITEM 5a: the daily mean of min(1, 1.25 x the land's thermal drive) at the equinox on the equator (DiurnalTests measures it: 0.312; 30 degrees in
        // summer 0.357, in winter 0.205, 45 degrees at the equinox 0.263)
        public const double LandDriveMean = 0.312;

        // ITEM 5a, n(h): the share of the night gone (0 at sunset, 1 at sunrise; 1 by day; polar night 0.5, no dawn).
        public static double NightShareGone(double sinLat, double cosLat, double sinDs, double cosDs, double h)
        {
            h = DMath.WrapPi(h);
            double tanProd = cosLat > 1e-9 && cosDs > 1e-9 ? (sinLat / cosLat) * (sinDs / cosDs) : (sinLat * sinDs > 0.0 ? 1e9 : -1e9);
            double c = -tanProd;
            if (c >= 1.0) return 0.5;
            if (c <= -1.0) return 1.0;
            double h0 = -DMath.Acos(c);
            if (h >= h0 && h <= -h0) return 1.0;
            double x = h < h0 ? h + DMath.TwoPi : h;           // from sunset -h0 to the next sunrise h0 + 2 pi
            return DMath.Clamp((x + h0) / (2.0 * (DMath.Pi + h0)), 0.0, 1.0);
        }

        // ITEM 5a, the shape of the day's surface temperature, -1 to 1 (konzepte/5a.md 3.2): -1 at sunrise h0, rising as -cos to +1 at 15:00 local (h = pi/4),
        // then falling as a cosine through the evening and the night to -1 at the next sunrise. Polar night and polar day: 0 (no daily swing to speak of).
        public static double DiurnalShape(double sinLat, double cosLat, double sinDs, double cosDs, double h)
        {
            h = DMath.WrapPi(h);
            double tanProd = cosLat > 1e-9 && cosDs > 1e-9 ? (sinLat / cosLat) * (sinDs / cosDs) : (sinLat * sinDs > 0.0 ? 1e9 : -1e9);
            double c = -tanProd;
            if (c >= 1.0 || c <= -1.0) return 0.0;
            double h0 = -DMath.Acos(c);
            const double hp = DMath.Pi / 4.0;
            if (hp <= h0 + 0.1) return 0.0;
            if (h >= h0 && h <= hp) return -DMath.Cos(DMath.Pi * (h - h0) / (hp - h0));
            double x = h < h0 ? h + DMath.TwoPi : h;
            return DMath.Cos(DMath.Pi * (x - hp) / (h0 + DMath.TwoPi - hp));
        }

        // Positions of the active systems of one hemisphere at a time (for the tracker tests, the forecast's system list and the sheets): since item 1b the parent
        // template of each slot, at its triple point (the low's centre), with its pressure amplitude (Pa). The slot's old wave is no longer drawn by the field.
        public int ActiveSystems(int hemi, double ut, double[] latLonAmp)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            int c = 0;
            for (int j = 0; j < MaxSlots; j++)
            {
                SynopticTemplate.System t = f.Tmpl[(hemi * MaxSlots + j) * TemplatesPerSlot];
                if (!t.Valid) continue;
                if (latLonAmp != null && 3 * c + 2 < latLonAmp.Length) { latLonAmp[3 * c] = t.LatT; latLonAmp[3 * c + 1] = t.LonT; latLonAmp[3 * c + 2] = t.PAmp; }
                c++;
            }
            return c;
        }

        // A slot's parent template at a time (for the probe's choice of a time with a vortex in view): its triple point (rad), scale L (m), the comma head's winding
        // (rad; 0 in the wave stage) and its radius (m). False where the slot has none.
        // cloudAmp: the template's cloud amplitude times its life window (a system in decay winds fully but holds little cloud); headShare: its head's stage weight
        // (mature + occluded + decay; the decay part alone fades the head).
        public bool SystemHead(int hemi, int slot, double ut, out double latT, out double lonT, out double scaleM, out double windingRad, out double headRadiusM,
            out double cloudAmp, out double decayShare)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            SynopticTemplate.System t = f.Tmpl[(hemi * MaxSlots + slot) * TemplatesPerSlot];
            latT = t.LatT; lonT = t.LonT; scaleM = t.L; windingRad = t.PhiMax; headRadiusM = t.Rh; cloudAmp = t.Amp; decayShare = t.GD;
            return t.Valid;
        }

        public const int SlotsPerHemisphere = MaxSlots;

        // The sine of the sun's elevation at a place and time, as the generator's day sees it (Sample's sunSin)
        public double SunSinAt(double latRad, double lonRad, double ut)
        {
            Frame f = GetFrame(ut);
            return DMath.Sin(latRad) * f.SinDLand + DMath.Cos(latRad) * f.CosDLand * DMath.Cos(f.SunLon - lonRad);
        }

        // A census of one hemisphere's template slots at a time (a calibration measure, PRUEFPROTOKOLL 511): the slots in use, the generations empty by their draw,
        // those that yield to an occupied lower slot, those between two generations (window below 1e-3), and the windows' sum of the ones drawn.
        public void TemplateCensus(int h, double ut, out int slots, out int empty, out int yielded, out int between, out double windowSum)
        {
            slots = Body.WavesEnabled ? (Body.TemplateSlots > 0 ? Math.Min(MaxSlots, Body.TemplateSlots) : D.SlotsPerHemisphere) : 0;
            empty = yielded = between = 0; windowSum = 0.0;
            double lifeMin = Body.SystemLifeMinDays * 86400.0, lifeMax = Body.SystemLifeMaxDays * 86400.0;
            for (int j = 0; j < slots; j++)
            {
                ulong hj = Hash.Of(Seed, h * 64 + j, 0, 11);
                double life = lifeMin + (lifeMax - lifeMin) * Hash.Draw(hj, 0);
                double off = Hash.Draw(hj, 1) * life;
                double tt = ut - off;
                double gen = DMath.Floor(tt / life);
                double u = tt / life - gen;
                double sw = DMath.Sin(DMath.Pi * u);
                double w = Body.WindowRise > 0.0 ? DMath.SmoothStep(0.0, Body.WindowRise, u) * DMath.SmoothStep(1.0, 1.0 - Body.WindowRise, u) : sw * sw;
                if (w < 1e-3) { between++; continue; }
                double lifeT, offT, tmT, latT, lonT, omT, scT; bool hoT, emT;
                TemplateTrack(h, j, gen, out lifeT, out offT, out tmT, out latT, out lonT, out omT, out scT, out hoT, out emT);
                if (emT) { empty++; continue; }
                if (TemplateYields(h, j, gen)) { yielded++; continue; }
                windowSum += w;
            }
        }

        // The scale L (m) of a slot's parent template at a time, 0 where the slot has none.
        public double SystemScaleM(int hemi, int slot, double ut)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            SynopticTemplate.System t = f.Tmpl[(hemi * MaxSlots + slot) * TemplatesPerSlot];
            return t.Valid ? t.L : 0.0;
        }

        // The parent systems' shortest and longest scale L (m) on this body (TemplateScaleShare, TemplateScaleSpread).
        public double SystemScaleMinM => a * Body.TemplateScaleShare;
        public double SystemScaleMaxM => a * Body.TemplateScaleShare * DMath.Exp(Body.TemplateScaleSpread);

        // Diagnostic: centre, amplitude, maturity (0 when the structure is off), spiral radius and the angle of the front from the meridian (degrees, positive = trailing equatorward and
        // westward) of one slot at a time; false when the slot has no active generation.
        public bool SystemInfo(int hemi, int slot, double ut, out double latRad, out double lonRad, out double ampPa, out double maturity, out double rspKm, out double frontAngleDeg)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            // (item 1b: the slot's parent template: its triple point, pressure amplitude, the mature and older stages' weight, the comma head's radius, and the
            // cold-front band's angle from the meridian, tc less the frame's rotation in both hemispheres, the frame being mirrored in the south)
            SynopticTemplate.System t = f.Tmpl[(hemi * MaxSlots + slot) * TemplatesPerSlot];
            latRad = t.LatT; lonRad = t.LonT; ampPa = t.PAmp; maturity = t.GM + t.GO + t.GD; rspKm = t.Rh / 1000.0;
            frontAngleDeg = t.Valid ? (DMath.Atan2(t.SinTc, t.CosTc) - t.Rot) * 180.0 / DMath.Pi : 0.0;
            return t.Valid;
        }

        // Diagnostic: the pressure anomaly (Pa, before the equator fade) of one slot at a point, and whether the point lies inside the cut-off box of the slot (3 x the envelope lengths).
        public double DebugSlotPressure(int hemi, int slot, double latRad, double lonRad, double ut, out bool inside, out double xKm, out double yKm, out double lxKm, out double lyKm)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            Slot s = f.Slots[hemi * MaxSlots + slot];
            inside = false; xKm = yKm = lxKm = lyKm = 0.0;
            if (!s.Valid) return 0.0;
            double y = a * (latRad - s.LatC), x = a * s.CosLatC * DMath.WrapPi(lonRad - s.LonC);
            xKm = x / 1000.0; yKm = y / 1000.0; lxKm = s.Lx / 1000.0; lyKm = s.Ly / 1000.0;
            inside = !(y > 3.0 * s.Ly || y < -3.0 * s.Ly || x > 3.0 * s.Lx || x < -3.0 * s.Lx);
            if (!inside) return 0.0;
            double ex = DMath.Exp(-(x * x * s.InvLx2 + y * y * s.InvLy2));
            return -s.Amp * ex * DMath.Cos(s.K * (x + s.Tilt * y));
        }

        // The pressure amplitude (Pa) of one slot at a time, 0 where the slot has no active generation. For the hand-over (popping) measurement.
        public double SlotAmplitude(int hemi, int slot, double ut)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            // (item 1b: the slot's parent template, as ActiveSystems)
            SynopticTemplate.System t = f.Tmpl[(hemi * MaxSlots + slot) * TemplatesPerSlot];
            return t.Valid ? t.PAmp : 0.0;
        }

        // The period (seconds) and phase offset of a slot: generation n spans [off + n life, off + (n + 1) life).
        public void SlotTiming(int hemi, int slot, out double lifeS, out double offsetS)
        {
            ulong hj = Hash.Of(Seed, hemi * 64 + slot, 0, 11);
            lifeS = Body.SystemLifeMinDays * 86400.0 + (Body.SystemLifeMaxDays - Body.SystemLifeMinDays) * 86400.0 * Hash.Draw(hj, 0);
            offsetS = Hash.Draw(hj, 1) * lifeS;
        }

        // ---- climatology --------------------------------------------------------------------------------------------------

        // Air temperature at the surface from latitude, season, land/sea and time of day only (no weather systems).
        public double ClimateTemperature(double latRad, double lonRad, double ut)
        {
            Frame f = GetFrame(ut);
            return ClimateInner(f, latRad, DMath.Sin(latRad), DMath.Cos(latRad), lonRad, Grid.MoistAt(latRad, lonRad));
        }

        // Annual-mean profile (measured where the body has one) plus the seasonal anomaly of the insolation model, amplified over land.
        private double ClimateInner(Frame f, double latRad, double sinLat, double cosLat, double lon, double oc)
        {
            double dT = f.DLand + oc * (f.DSea - f.DLand);
            double sinD = DMath.Sin(dT);
            double annModel = D.ClimateK(sinLat, 0.0);
            double t = D.ClimateK(sinLat, sinD);
            double ann = D.HasProfile ? D.AnnualK(latRad, sinLat) : annModel;
            double landW = 1.0 - oc;
            return ann + (t - annModel) * ((1.0 + 0.15 * landW) * Body.SeasonalResponse);
        }

        // ---- the point evaluation ---------------------------------------------------------------------------------------

        // sky: also fill the raw inputs of the new sky (the B fields of Weather; SkyColumn.Derive). Without it those fields are 0 and the sample costs what it did.
        public void Sample(double latRad, double lonRad, double altM, double ut, out Weather w, bool sky = false)
        {
            Frame f = GetFrame(ut);
            int h = latRad >= 0.0 ? 0 : 1;
            int hs = h == 0 ? 1 : -1;
            if (h == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, h);

            double sinLat = DMath.Sin(latRad), cosLat = DMath.Cos(latRad);
            double la = hs * latRad;
            double oc, moist;
            Grid.Lookup(latRad, lonRad, out oc, out moist);
            // The land/sea contrast of the temperature uses the smoothed ocean share (the regional scale of the contrast, 30 degrees of arc):
            // a coast line is not a front.
            double tClim = ClimateInner(f, latRad, sinLat, cosLat, lonRad, moist);

            // wave systems of this hemisphere
            double p = 0, tAnom = 0, fr = 0, dpdx = 0, dpdy = 0, spiral = 0, drySlot = 0;
            // B (only with sky): the fronts, blended over the systems by their temperature envelopes (FrontTerm)
            double fWarm = 0, fCold = 0, fSurf = 0, fAmp = 0;
            // Item 1b: the synoptic templates of this hemisphere (the parents and their children): ascent per level, the dry slot and the sectors' drying aloft, the
            // fronts, the kinds of the sheets, and the pressure and temperature (the wind and the front strength only)
            // the convergence belt and the subtropical descent (before the templates: the descent cuts the systems' envelope, PRUEFPROTOKOLL 538)
            double belt, sub, itczM;
            BeltTerms(f, latRad, lonRad, la, sinLat, cosLat, moist, out belt, out sub, out itczM);
            // (linear in the descent: a smooth step 0.25-0.75 of it gave the storm tracks' rain 0.14-0.21 but steepened the cut's edge, LowStratiformAmount
            // 0.082 in 10 s, PRUEFPROTOKOLL 539)
            double envCut = DMath.Min(1.0, sub);
            var tOut = TemplateScratch;
            tOut.Clear(envCut);
            // (12-01, the owner's red box on ref-cmp-1: a hemisphere's templates hand over to the other's across the equator, own weight
            // smoothstep(-0.1, 0.1, |lat|), the other's its complement, so both sides of the equator see the same blend; taken from the sample's hemisphere
            // alone, a system's parts that reach across the equator (its dry slot, its sectors, its pressure, which the equator fade eqwT does not cover)
            // ended on the equator: a straight edge along it on the maps. Within 30 degrees at first: the map round 313 ms against the gate's 300.)
            int tBase = h * MaxSlots * TemplatesPerSlot;
            int nT = MaxSlots * TemplatesPerSlot;
            bool blendEq = la < 0.1;
            int tOtherBase = (1 - h) * nT;
            if (blendEq && (h == 0 ? !f.Ready1 : !f.Ready0)) SetupHemisphere(f, 1 - h);
            double wOwn = DMath.SmoothStep(-0.1, 0.1, la);
            for (int jj = 0; jj < nT; jj++)
            {
                ref SynopticTemplate.System ts = ref f.Tmpl[tBase + jj];
                if (!ts.Valid) continue;
                SynopticTemplate.Evaluate(ts, a, latRad, sinLat, cosLat, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref tOut);
            }
            if (blendEq)
            {
                var tOther = new SynopticTemplate.Output(); tOther.Clear(envCut);
                for (int jj = 0; jj < nT; jj++)
                {
                    ref SynopticTemplate.System ts = ref f.Tmpl[tOtherBase + jj];
                    if (!ts.Valid) continue;
                    SynopticTemplate.Evaluate(ts, a, latRad, sinLat, cosLat, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref tOther);
                }
                tOut.BlendAcrossEquator(tOther, wOwn);
            }
            TemplateScratch = tOut;
            p = tOut.P; tAnom = tOut.TAnom; dpdx = tOut.DpdE; dpdy = tOut.DpdN;
            drySlot = tOut.Descent;
            double frontNear = tOut.ColdFront > tOut.WarmFront ? tOut.ColdFront : tOut.WarmFront;
            fr = frontNear * D.FrontRefKPer100Km * 1e-5;
            fWarm = tOut.WarmFront; fCold = tOut.ColdFront; fAmp = frontNear; fSurf = 0.0;
            // the systems of a hemisphere fade to zero at the equator (they are evaluated only for their own hemisphere, so no jump at latitude 0)
            double eqw = DMath.SmoothStep(0.0, 0.2, la);
            // Round 2: the systems fade out toward the pole (above 70 degrees the wave pattern of a small parallel is a fan of radial lines, which no real system shows)
            // Round 3: the fade starts earlier (SystemPoleFadeLo to SystemPoleFadeHi): the radial streaks of the south pole came from systems on parallels too small for their size
            if (Body.Round2Systems) eqw *= Body.Round3Systems ? 1.0 - DMath.SmoothStep(Body.SystemPoleFadeLo, Body.SystemPoleFadeHi, la) : 1.0 - DMath.SmoothStep(1.2, 1.45, la);
            p *= eqw; tAnom *= eqw; fr *= eqw; dpdx *= eqw; dpdy *= eqw; spiral *= eqw; drySlot *= eqw;
            double frontK100 = fr * 1e5;
            double frontN = DMath.Min(1.0, frontK100 / D.FrontRefKPer100Km);

            // sub-solar geometry (needed by the day-night regime and the sun elevation)
            double sinDs = f.SinDLand, cosDs = f.CosDLand;
            double dLon = f.SunLon - lonRad;
            double cosDl = DMath.Cos(dLon);
            double sunSin = sinLat * sinDs + cosLat * cosDs * cosDl;
            double ssw = D.SubSolarWeight;

            double tSurf = tClim + tAnom;
            // humidity proxy
            double e = DMath.Exp(0.07 * (tSurf - Body.SurfaceMeanK));
            double hT = e / (1.0 + e);
            bool r2itcz = Body.Round2Itcz;
            double beltMoist = r2itcz ? 0.2 + 0.8 * itczM : 0.5 + 0.5 * itczM;
            // Hrel: the relative-humidity proxy from the moisture source (lift brings air to saturation at any temperature);
            // the amount of water follows the temperature through h_T. humidity = h_T Hrel feeds the instability, dust and the profile;
            // the cloud and the stratiform rain are driven by hLift = Hrel (floor + (1 - floor) h_T) (floor 0 = the signed H).
            // ha: the surface's moisture source (0.04 over the driest land, the round-7 line); haLift: the moisture the lift works on, with the land floor of F1-D8 (the oceans' water
            // carried inland to the storm tracks' decks). The floor acts on the cloud driver only: in the surface humidity (the humidity map, read as the relative humidity by the fog
            // rule's dew-point spread, the instability, the moisture index) it put the coastal tropics at 0.91 and daytime fog on the whole launch site (PRUEFPROTOKOLL 452).
            double landFloor = Body.LandMoistureFloor * (Body.LandFloorByWater && Body.Grid != null ? DMath.SmoothStep(0.0, 0.5, Body.Grid.WaterShare) : 1.0);
            // (the lift's floor goes to 0 on a body without water: the surface's 0.04 left a dry world's cover at 0.058 with the temperature no longer damping the lift, criterion 12)
            double ha = 0.04 + 0.96 * moist, haLift = landFloor + (1.0 - landFloor) * moist;
            double hb = Body.ItczLift > 0.0 ? 1.0 + 1.2 * belt * beltMoist : 1.0 + 1.2 * belt, hc = 1.0 - 0.55 * sub;
            double humidity = DMath.Clamp(hT * ha * hb * hc, 0.0, 1.0);
            double hLift = Body.LiftSaturationFloor == 0.0 ? humidity
                : DMath.Clamp(haLift * hb * hc * (Body.LiftSaturationFloor + (1.0 - Body.LiftSaturationFloor) * hT), 0.0, 1.0);

            // uplift, cloud water, rain
            double aref = 0.8 * D.PressureAmpPa;
            double lowP = p < 0.0 ? DMath.Min(1.0, -p / aref) : 0.0;
            // the cloud sees the convergence lift up to 0.7; the part above it (round 2) only makes the rain of the clusters more intense, so the cloud does not saturate into hard-edged patches
            double itczLiftCloud = Body.ItczLift > ItczCloudLiftMax ? ItczCloudLiftMax : Body.ItczLift;
            double itczU = Body.ItczLift > 0.0 && belt > 0.02 ? itczLiftCloud * belt * itczM : 0.0;
            double itczRainExtra = Body.ItczLift > ItczCloudLiftMax && belt > 0.02 ? (Body.ItczLift - ItczCloudLiftMax) * belt * itczM : 0.0;
            // the bulk lift (the profile's thickness and the cells' convergence term read it)
            double uplift = DMath.Min(1.4, 0.85 * lowP + 0.5 * frontN + itczU);
            // Item 1a, THE COVER BUDGET (CoverBudget; konzepte/1a.md, INTEGRATION I7): the cloud comes from the ascent each level receives and the descent that dries it; no
            // background floor, no deck ramp, no humidity boost (they closed the column over half the globe, PRUEFPROTOKOLL 461/462). The ascent until item 1b's templates: only
            // deep lows lift (a smooth step of the low's depth), plus the fronts, the convergence belt and a mature system's spiral; the dry slot removes the ascent and descends.
            // Item 1b: the ascent per level is the synoptic templates' (the largest slab over each level), times the dry slot's clearing; the convergence belt adds
            // its lift until item 9's clusters take the tropics over (an interim, named)
            double eqwT = DMath.SmoothStep(0.0, 0.2, la);
            double keep = 1.0 - (drySlot > 0.95 ? 0.95 : drySlot);
            // (step 3b, 12-01: the convergence belt lifts through its organised convective systems, item 9 N7: clusters with gaps, where the belt and its cluster
            // patches make them likely; the belt's own smooth lift into the levels is gone, PRUEFPROTOKOLL 465. The belt's bulk lift above (uplift) stays for the
            // cells' convergence term and the profile.)
            // (step 3, 12-01: a system's existence is its birth's, not the sample's presence: it is whole wherever it reaches)
            double sysL, sysM, sysH;
            ConvectiveSystems(latRad, lonRad, ut, out sysL, out sysM, out sysH);
            double asc = DMath.Min(1.4, tOut.AscentLow * eqwT * keep + sysL);
            double ascMid = DMath.Min(1.4, tOut.AscentMid * eqwT * keep + sysM);
            // (12-01, PRUEFPROTOKOLL 522: the rain's surplus reads the raining parts' ascent; the systems' broad weak ascent makes cloud, not rain)
            // (PRUEFPROTOKOLL 532: and the envelope's ascent at its rain share, damped by the subtropical descent: the cyclone's wide shield rains lightly over much
            // of the storm track (Ellis et al. 2009: above 0.2 of the time poleward of 40), the subtropics stay dry)
            // (the envelope's ascent is cut by the subtropical descent already, Output.EnvelopeCut)
            double envRain = SynopticTemplate.EnvelopeRainShare * tOut.EnvelopeAscentMid;
            double ascMidRain = DMath.Min(1.4, DMath.Max(tOut.RainAscentMid, envRain) * eqwT * keep + sysM);
            // the descent, in every sample (a high, the subtropical descent, the dry slot, and the polar descent over ice land: the caps' clear areas, 1a section 3)
            // (1b F7: the pressure never feeds the descent; the descent is the named parts: the subtropical descent, the dry slot, the polar descent)
            double desc = sub;
            if (drySlot > desc) desc = drySlot;
            if (Body.PolarDescent > 0.0)
            {
                // (the regional land share, not the point's: a coast is no step of the descent)
                double dPol = Body.PolarDescent * DMath.SmoothStep(1.2217, 1.4835, la) * (1.0 - moist);
                if (dPol > desc) desc = dPol;
            }
            if (desc > 1.0) desc = 1.0;
            double moistIdx = ha * hb * hc;
            // (12-01, PRUEFPROTOKOLL 526: the water the LIFTED air holds, with the land floor's sea water carried inland: the budget's ascent term scales by it)
            double moistLift = haLift * hb * hc;

            // convective cells
            double warm = tAnom > 0.0 ? DMath.Min(1.0, tAnom / D.FrontAmpK) : 0.0;
            // ITEM 5a STEP 1, THE DIURNAL CYCLE (konzepte/5a.md 3.2, R-I16's sign): the ground's heat since sunrise, DayHeat01 = Q(h) / Q(-h0) (the day's
            // integral of the sun's height so far), and the thermal drive ConvForcing01 = sqrt(DayHeat01) x sunSin^0.5 over land: it peaks after noon (the
            // cumulus of the afternoon), not at noon as the sun's height alone did; over the sea the drive stays the sun's (no diurnal land heating).
            double dayHeat = DayHeat01(sinLat, cosLat, sinDs, cosDs, -dLon);
            // (sunSin^0.5 has an infinite slope at sunset: the cumulus at 50 degrees went from 0.032 to 0 in 20 s, SkyColumnTests; the smooth lower end lets them
            // fade over the last half hour of the sun's height under 0.1)
            double landForcing = LandDrive(dayHeat, sunSin);
            double convForcing = moist * (sunSin > 0.0 ? sunSin : 0.0) + (1.0 - moist) * landForcing;
            double solar = convForcing * (1.0 - 0.6 * moist);
            double inst = DMath.Clamp(1.3 * humidity + 0.3 * warm + 0.25 * solar - 0.3, 0.0, 1.0);
            // convective initiation in the storm-track latitudes needs a trigger (lift along a front); free convection in the Hadley cell,
            // on bodies without a storm track and in the sub-solar regime (L5)
            double trig = 1.0, frontCell = frontN;
            if (Body.CellTrigger)
            {
                double free = 1.0 - DMath.SmoothStep(D.Edge1 - 0.1, D.Edge1 + 0.15, la);
                if (ssw > free) free = ssw;
                double ft = DMath.SmoothStep(Body.CellTriggerLo, Body.CellTriggerHi, frontN);
                trig = free + (1.0 - free) * ft;
                frontCell = frontN * ft;
            }
            // the three drivers of the presence probability: the front, the buoyancy of the surface air above the trigger threshold, the convergence lift (the sum keeps its order)
            double cellFront = Body.CellFrontTerm * frontCell, cellBuoyancy = trig * 0.9 * DMath.Max(0.0, inst - 0.35), cellConvergence = trig * 0.3 * uplift;
            // (5a step 1: over land the buoyancy is the day's heating: most in the afternoon, a night share of 0.3 for the convection that outlives the day; the
            // fronts' and the convergence's cells keep no hour)
            // (the day REDISTRIBUTES the land's convection: the hour-free term was the day's mean, so the drive is divided by its daily mean at the equinox on the
            // equator, LandDriveMean; the seasons and the latitudes keep their own means below or above it)
            double landDay = DMath.Min(1.0, 1.25 * landForcing) / LandDriveMean;
            cellBuoyancy *= moist + (1.0 - moist) * (0.3 + 0.7 * landDay);
            double pcell = Body.CellsEnabled ? DMath.Clamp(cellFront + cellBuoyancy + cellConvergence, 0.0, 0.95) : 0.0;
            // Item 1b: no storms under a high's descent over land (the deserts are clear by the sinking air, not by their dryness alone)
            pcell *= 1.0 - desc * (1.0 - oc);
            double cs = 0.0, tower = 0.0;
            double cellPhase = 0.0, cellLife = 0.0;
            double cellFactor = 0.0;
            double cellEnergy01 = 0.0, cellReach = 0.0;
            if (pcell > 0.02)
            {
                double energy = cellBuoyancy + Body.CellLiftEnergyShare * (cellFront + cellConvergence);
                cellFactor = CellEnergyFactor(energy);
                double towerReach;
                cs = CellStrength(latRad, lonRad, ut, pcell, sky, out tower, out cellPhase, out cellLife, out towerReach) * cellFactor;
                // the energy as a share of a full cell, and the share of the base-to-tropopause depth the tallest tower reaches here (SkyColumn; 1a's high level reads it too)
                cellEnergy01 = Body.CellEnergyFull > 0.0 ? DMath.Clamp(energy / Body.CellEnergyFull, 0.0, 1.0) : (energy > 0.0 ? 1.0 : 0.0);
                cellReach = cellEnergy01 * towerReach;
            }

            // the cumuliform water before the trade cumulus: the cells
            double cw = 0.7 * cs;
            // B: the trade-wind cumulus water added below (a cumuliform cloud)
            double cuAdded = 0.0;
            if (r2itcz && Body.FairWeatherCloud > 0.0)
            {
                // trade-wind cumulus: a patchy field (value noise on a lattice of about 8 degrees, drifting west with the trades) that is strongest in the subtropical dry zone and
                // over moist surfaces; it adds cloud where the lift terms leave the sky clear, so the dry zone is a field of patches and not a clear line
                double amp = Body.FairWeatherCloud * (0.35 + 0.65 * sub) * ha * (1.0 - DMath.SmoothStep(0.75, 1.15, la));
                // (5a step 1: the trades' cumulus is the sea's; over land the same patches are the day's fair-weather cumulus and follow the thermal drive, by the
                // point's own land share: the cumulus field of a summer day ends at the coast)
                amp *= oc + (1.0 - oc) * landDay;
                if (amp > 0.01 && cw < 0.25)
                {
                    // the pattern turns rigidly (one angular speed for all latitudes: the speed of the trades at 25 degrees); a drift that follows 1 / cos(latitude) would shear it into stripes
                    double lonD = DMath.WrapPi(lonRad + D.TradeDriftMs * ut / (a * 0.9));
                    double nz = 0.5 * (LatticeNoise(latRad, lonD, D.TradePatchRad1, Seed ^ 0xFA17C0DEUL) + LatticeNoise(latRad + 0.031, DMath.WrapPi(lonD + 0.7), D.TradePatchRad2, Seed ^ 0x51DE0A11UL));
                    double cu = amp * DMath.SmoothStep(0.25, 0.80, nz);
                    cuAdded = cu * (1.0 - DMath.Min(1.0, cw / 0.25));
                    cw += cuAdded;
                }
            }
            // ---- Item 1a: the levels, the column and the rain from ONE law (CoverBudget) ----
            var kc = Body.Cover;
            // the sectors dry the middle and high levels only (1b: the warm sector's and the cold sector's air aloft)
            double descMid = DMath.Max(desc, tOut.DryMid * eqwT), descHigh = DMath.Max(desc, tOut.DryHigh * eqwT);
            // the high level: the templates' high slabs, or the outflow of the cells around (the tower's reach times their presence; item 9's shields take this over)
            // (the outflow reads the cells' energy share, not their tower reach: CellStrength fills the reach only for sky samples, and the cover must not depend on the flag)
            double ascHigh = DMath.Max(tOut.AscentHigh * eqwT * keep, sysH), outflow = pcell * cellEnergy01;
            if (outflow > ascHigh) ascHigh = outflow;
            // Item 1b, N8: the jet's cirrus: a band equatorward of the jet axis with a sharp poleward edge (three texels), strongest where the systems are deep (the
            // pressure's departure); it lies on the high level only
            {
                // (12-01, PRUEFPROTOKOLL 468: the axis meanders, waves 3 and 5 of 2 to 4 degrees drifting east with the jet; on the parallel itself its sharp
                // poleward edge was a straight east-west line on the maps, and with the pressure's gate on its sides a box; edge two minimum widths, as the
                // budget's saturation compresses it)
                ulong hjet = Hash.Of(Seed, h, 0, 47);
                double om = D.JetSpeed0 / (a * DMath.Cos(D.JetLat0));
                double jetLa = D.JetLat0 + 0.22 * hs * f.DLag + 0.06 * DMath.Sin(3.0 * (lonRad - 0.7 * om * ut) + DMath.TwoPi * Hash.Draw(hjet, 0))
                    + 0.035 * DMath.Sin(5.0 * (lonRad - 0.9 * om * ut) + DMath.TwoPi * Hash.Draw(hjet, 1));
                double dj = (jetLa - la) * a, wj = 200000.0 * a / 600000.0, edgeW = 2.0 * SynopticTemplate.MinWidthM(a);
                if (dj > 0.0 && dj < 3.0 * wj)
                {
                    double jet = 0.6 * DMath.SmoothStep(0.0, 0.3, DMath.Abs(p) / D.PressureAmpPa) * DMath.SmoothStep(0.0, edgeW, dj) * DMath.Exp(-(dj / wj) * (dj / wj)) * eqwT;
                    if (jet > ascHigh) ascHigh = jet;
                }
            }
            // the levels' fractions as the texel's means over the ascent's spread inside a map texel (the templates' ascent gradient by one-sided differences half a
            // texel east and north; CoverBudget.LevelFractionMean)
            double sL = 0.0, sM = 0.0, sH = 0.0;
            // (only where a template or a convective system gives ascent: elsewhere the spread is 0 and the extra evaluations are skipped)
            if (tOut.AscentLow + tOut.AscentMid + tOut.AscentHigh + sysL + sysM + sysH > 1e-4)
            {
                double texel = DMath.TwoPi * a / 512.0, dd = 0.5 * texel;
                var oE = new SynopticTemplate.Output(); oE.Clear(envCut);
                var oN = new SynopticTemplate.Output(); oN.Clear(envCut);
                var oW = new SynopticTemplate.Output(); oW.Clear(envCut);
                var oS = new SynopticTemplate.Output(); oS.Clear(envCut);
                double hLat = dd / a, hLon = dd / (a * DMath.Max(cosLat, 0.05));
                double sinN = DMath.Sin(latRad + hLat), cosN = DMath.Cos(latRad + hLat), sinS = DMath.Sin(latRad - hLat), cosS = DMath.Cos(latRad - hLat);
                var pE = new SynopticTemplate.Output(); pE.Clear(envCut);
                var pN = new SynopticTemplate.Output(); pN.Clear(envCut);
                var pW = new SynopticTemplate.Output(); pW.Clear(envCut);
                var pS = new SynopticTemplate.Output(); pS.Clear(envCut);
                for (int pass = 0; pass < (blendEq ? 2 : 1); pass++)
                {
                    int b0 = pass == 0 ? tBase : tOtherBase;
                    for (int jj = 0; jj < nT; jj++)
                    {
                        ref SynopticTemplate.System ts = ref f.Tmpl[b0 + jj];
                        if (!ts.Valid) continue;
                        // (every template in reach, the slabs alone: a choice of templates (the argmax, or those near the maximum) switched the spread from one sample to
                        // the next, steps of 0.14 to 0.32 of the sheet's share in 10 s, 12-01; the neighbours' maxima must be the true ones)
                        if (pass == 0)
                        {
                            SynopticTemplate.Evaluate(ts, a, latRad, sinLat, cosLat, lonRad + hLon, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref oE, true);
                            SynopticTemplate.Evaluate(ts, a, latRad, sinLat, cosLat, lonRad - hLon, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref oW, true);
                            SynopticTemplate.Evaluate(ts, a, latRad + hLat, sinN, cosN, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref oN, true);
                            SynopticTemplate.Evaluate(ts, a, latRad - hLat, sinS, cosS, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref oS, true);
                        }
                        else
                        {
                            SynopticTemplate.Evaluate(ts, a, latRad, sinLat, cosLat, lonRad + hLon, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref pE, true);
                            SynopticTemplate.Evaluate(ts, a, latRad, sinLat, cosLat, lonRad - hLon, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref pW, true);
                            SynopticTemplate.Evaluate(ts, a, latRad + hLat, sinN, cosN, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref pN, true);
                            SynopticTemplate.Evaluate(ts, a, latRad - hLat, sinS, cosS, lonRad, Body.SkyLevelLowShare, Body.SkyLevelMidShare, Body.SkyLevelHighShare, ref pS, true);
                        }
                    }
                }
                if (blendEq)
                {
                    oE.BlendAcrossEquator(pE, wOwn); oW.BlendAcrossEquator(pW, wOwn); oN.BlendAcrossEquator(pN, wOwn); oS.BlendAcrossEquator(pS, wOwn);
                }
                // per axis the larger of the two one-sided differences (11-30: one side only, east and north, missed an edge on the west or south side of the sample, so a
                // band's edge of a texel stayed a step in the maps: 0.08 of the middle level's share in 10 s at 16 S, TheSkyMapsLeaveTheOtherMaps...)
                // the convective systems' ascent at the four neighbours (step 3b: their edges are as steep as the templates')
                double eL = 0, eM = 0, eH = 0, wL = 0, wM = 0, wH = 0, nL = 0, nM = 0, nH = 0, xL = 0, xM = 0, xH = 0;
                // (only where a system reaches the place: beyond the anvil's cut, e^-6, the neighbours hold at most that much; the timing gate 12-01)
                if (sysL + sysM + sysH > 1e-3)
                {
                    ConvectiveSystems(latRad, lonRad + hLon, ut, out eL, out eM, out eH);
                    ConvectiveSystems(latRad, lonRad - hLon, ut, out wL, out wM, out wH);
                    ConvectiveSystems(latRad + hLat, lonRad, ut, out nL, out nM, out nH);
                    ConvectiveSystems(latRad - hLat, lonRad, ut, out xL, out xM, out xH);
                }
                double k = eqwT * keep;
                double g = texel / (dd * 3.4641016151377544);   // |grad A| x texel / sqrt(12), from differences over dd
                sL = g * Spread(tOut.AscentLow * k + sysL, oE.AscentLow * k + eL, oW.AscentLow * k + wL, oN.AscentLow * k + nL, oS.AscentLow * k + xL);
                sM = g * Spread(tOut.AscentMid * k + sysM, oE.AscentMid * k + eM, oW.AscentMid * k + wM, oN.AscentMid * k + nM, oS.AscentMid * k + xM);
                sH = g * Spread(DMath.Max(tOut.AscentHigh * k, sysH), DMath.Max(oE.AscentHigh * k, eH), DMath.Max(oW.AscentHigh * k, wH), DMath.Max(oN.AscentHigh * k, nH),
                    DMath.Max(oS.AscentHigh * k, xH));
            }
            double fLow = CoverBudget.LevelFractionMean(kc, CoverBudget.Low, moistIdx, desc, asc, sL, moistLift);
            double fMid = CoverBudget.LevelFractionMean(kc, CoverBudget.Mid, moistIdx, descMid, ascMid, sM, moistLift);
            double fHigh = CoverBudget.LevelFractionMean(kc, CoverBudget.High, moistIdx, descHigh, ascHigh, sH, moistLift);
            // the sea's temperature: the zonal sea, cooled off a west coast by upwelling (the eastern side of a basin, in the subtropics; 5a's Sst, built in 1a by C3)
            double sstDef = 0.0;
            if (Body.UpwellingK > 0.0 && oc > 0.0 && sub > 0.0 && Body.Grid != null)
            {
                double xM = Body.Grid.EastLandAt(latRad, lonRad) * (DMath.Pi / 180.0) * a * cosLat;
                sstDef = Body.UpwellingK * DMath.Exp(-xM / (Body.UpwellingRadiusShare * a)) * sub;
            }
            // the lower troposphere's stability (ONE law, A3: 5a's LTS proxy): the descent plus the warmer air over a colder sea; the inversion stratocumulus is the low sheet
            // under a stable cap over the sea (the subtropical highs' eastern flanks), the same law that sets 5a's closed cells
            double stab = DMath.SmoothStep(0.0, 1.0, desc + Body.StabilityAirSeaK * sstDef / 10.0);
            // (1a: S_inv = descent x sea x cool: only a COOL sea holds the deck; the warm western basins under the same descent carry trade cumulus, 5a)
            // (coarse calibration 11-30: and the cold sea: moist air over a cold sea lies under a stable cap and makes the polar stratus decks; without it the polar
            // caps were wholly clear)
            // (12-01, PRUEFPROTOKOLL 467: and mostly in the systems' cold sectors, the cold air streaming over the sea (the cold-air outbreaks' stratocumulus); by
            // the sea's temperature alone it was one uniform sheet with a straight latitude edge, which the reference never shows)
            double coldSea = DMath.SmoothStep(279.0, 269.0, tSurf) * (0.1 + 0.9 * tOut.ColdSector);
            // (12-01, PRUEFPROTOKOLL 520-521: 1a's C_total was 0.32 against 0.60-0.70: the sea's stratocumulus stood only off the upwelling coasts and over seas
            // colder than 279 K. Now (1) under a stable cap over ANY sea a broken deck of Body.MarineScBase, closed toward the upwelling's cool water, and (2) in the
            // systems' cold sectors over the sea the cold air's cells (the reference's southern ocean: wide textured fields behind the fronts) at Body.ColdAirCells)
            double scStable = DMath.SmoothStep(0.3, 0.8, stab) * (Body.MarineScBase + (1.0 - Body.MarineScBase) * DMath.SmoothStep(0.5, 2.5, sstDef));
            double fSc = oc * DMath.Max(DMath.Max(scStable, 0.8 * coldSea), Body.ColdAirCells * tOut.ColdSector * eqwT);
            // (5a step 1: the marine deck thins in the afternoon as the sun decouples it, thick at dawn; the 0.25 is not read at a source)
            fSc *= 1.0 - 0.25 * landForcing;
            if (fSc > fLow) fLow = fSc;
            // the cumuliform fraction from its water (cells, trade cumulus, and the shallow cumulus the instability drives where the air does not sink)
            // (5a step 1: over land the shallow cumulus are the day's heating's own clouds: their water follows the thermal drive, none by night, most in the
            // afternoon; over the sea they stay (the sea's supply has no day); 1.25 x the drive is 1 near its afternoon peak; the point's land share)
            double shallowW = Body.ShallowCuGain * DMath.Max(0.0, inst - 0.35) * DMath.Min(1.0, moistIdx) * (1.0 - desc)
                * (oc + (1.0 - oc) * landDay);
            double wCu = cw + shallowW;
            double fCu = 1.0 - DMath.Exp(-3.0 * wCu);
            // the column: the union of the levels' inside sets with the drawn layers' overlap (R-I15); opaque without the high veils
            var levels = UnionScratch ?? (UnionScratch = new double[4]);
            levels[0] = fLow; levels[1] = fMid; levels[2] = fCu; levels[3] = fHigh;
            double coverOpaque = CoverBudget.Union(levels, 3, Body.OverlapRho);
            double coverTotal = CoverBudget.Union(levels, 4, Body.OverlapRho);
            levels[2] = fHigh;
            double stratCover = CoverBudget.Union(levels, 3, Body.OverlapRho);
            cw = coverTotal >= 0.989 ? 1.5 : DMath.Min(1.5, -DMath.Log(1.0 - coverTotal) / 3.0);
            double pStrat;
            // the rain: falls only from a closed low-and-mid deck (R7), at a rate by the middle level's surplus of humidity over saturation (the ascent beyond what saturates it)
            // (coarse calibration 11-30: the deck counts as closed from 0.75 of the texel, the texel mean of a deck with rifts)
            double closedDeck = DMath.SmoothStep(0.75, 0.9, DMath.Min(fLow, fMid));
            double rMid = kc.R0Mid * DMath.Min(1.0, moistIdx) * (1.0 - desc);
            // (coarse calibration 11-30: the rain starts a little before the middle level's full saturation, RainSurplusOffset of humidity, so a closed deck rains over
            // most of its area as the game's climate tests ask: 5 to 25 % of the planet, 4 to 25 % in the cold season)
            double surplus = rMid + (1.0 - kc.R0Mid) / kc.ASatMid * ascMidRain - 1.0 + Body.RainSurplusOffset;
            double deckSat = closedDeck, rainSheet = 0.0;
            {
                double sw = Body.RainSoftness;
                double zc = closedDeck > 0.0 ? surplus : -1.0;
                pStrat = 0.0;
                // the rain bands inside the rain cloud: a lattice RainGapCells rain cells wide, drifting with the rain cells; below the dry share no rain falls. It is read where rain
                // falls.
                double dryS = Body.RainCellDryShare, dryE = Body.RainCellDryEdge, ng = 1.0;
                bool gaps = dryS > 0.0 && zc > 0.0;
                if (gaps) ng = LatticeNoise(latRad, DMath.WrapPi(lonRad - D.RainDriftMs * ut / (a * 0.7)), D.RainCellRad * Body.RainGapCells, Seed ^ 0x7D3A91C5E4B20F6DUL);
                if (zc > 0.0)
                {
                    pStrat = StratRateMmH * (zc + hLift * UpliftGain * itczRainExtra) * closedDeck * DMath.SmoothStep(0.0, sw, zc);
                    // EXPERIMENT D8 (11-29 23:xx): the rate follows the water the air holds (cold air: a closed deck, little rain)
                    pStrat *= 0.2 + 0.8 * hT;
                    if (gaps) pStrat *= DMath.SmoothStep(dryS - dryE, dryS + dryE, ng);
                    if (pStrat > 0.001 && Body.RainCellAmp > 0.0)
                    {
                        // the rain cells (the drifting lattice of round 2) vary the rate
                        double nr = LatticeNoise(latRad, DMath.WrapPi(lonRad - D.RainDriftMs * ut / (a * 0.7)), D.RainCellRad, Seed ^ 0x2A1C0E11UL);
                        pStrat *= 1.0 + Body.RainCellAmp * (2.0 * nr - 1.0);
                    }
                }
                // the low sheet under the rain (SkyColumn): the closed deck where the first drop can fall, 0 one RainSoftness before it. Not the rain lattice's dry gaps
                // (11-30, B-1): their rims are a kilometre or two wide, under a texel, and with 1a's rain over 40 % of the decks they put steps into the low level's
                // humidity (0.13 in 13 s at 30 N, TheHumidityProfileIsContinuous...); the gaps are the rain's, the deck above them stays closed.
                // (its rim over 0.3 of surplus, not one RainSoftness: with 1a's amplitudes up to 1.5 a band's three-texel edge sweeps 0.04 of surplus past a place in
                // half a minute, a rim of half a kilometre, 0.13 of the low level's humidity in 13 s at 30 N)
                // (and as the texel's share of the deck, min(low, middle), not through the rain's gate: that gate, 0.75 to 0.9 of the texel, amplifies the levels' change
                // tenfold, and a gate of 0.45 to 0.9 still threefold; the sheet raised the low level's humidity map by 0.27 and 0.11 in 10 s at 16 S, B-1)
                // (12-01, PRUEFPROTOKOLL 523, 534: the rim over 0.6 of surplus: with the templates' envelope at 1.2 the deck is closed beyond the band, and a rim of 0.3
                // lay on it at the band's edge: the low humidity changed by 0.085 to 0.104 in 10 s of UT, the slew allows 0.08)
                if (sky && surplus > -0.6) rainSheet = DMath.Min(fLow, fMid) * DMath.SmoothStep(-0.6, 0.0, surplus);
            }
            double pConv = cs > Body.CellRainThreshold ? ConvRateMmH * (cs - Body.CellRainThreshold) / (1.0 - Body.CellRainThreshold) : 0.0;
            // (1a, R7: rain only from a rain cloud) a shower needs its cumulus over the place: no rain where the cumuliform fraction is a few percent
            pConv *= DMath.SmoothStep(0.05, 0.15, fCu);
            double precip = (pStrat + pConv) * Body.PrecipBodyFactor;

            // wind
            double rho = Body.SurfacePressurePa / (Body.GasConstant * tSurf);
            double f0 = 2.0 * Body.Omega * sinLat;
            double fe = f0 / (f0 * f0 + fx0);
            double ug = -dpdy / rho * fe, vg = dpdx / rho * fe;
            {
                // soft saturation of the geostrophic wind (gradient-wind balance bounds it): vmax = twice the jet speed, at least 15 m/s
                double vgm = DMath.Sqrt(ug * ug + vg * vg);
                if (vgm > 1e-9)
                {
                    double vsat = DMath.Max(Body.WindSatMinMs, Body.WindSatJetFactor * D.JetSpeed0);
                    double sc = vsat * DMath.Tanh(vgm / vsat) / vgm;
                    ug *= sc; vg *= sc;
                }
            }
            const double cr = 0.9063, sr = 0.4226; // 25 degrees of surface turning toward low pressure
            double us = 0.65 * (cr * ug - hs * sr * vg), vs = 0.65 * (hs * sr * ug + cr * vg);
            double laShift = la - 0.22 * hs * f.DLag;
            if (laShift < 0.0) laShift = 0.0;
            double uz, vz;
            D.SurfaceCirculation(laShift > DMath.HalfPi ? DMath.HalfPi : laShift, out uz, out vz);
            double alt = altM < 0.0 ? 0.0 : altM;
            double htrop = Body.TropopauseM;
            double windE, windN;
            // N1: the parts every height's wind is made of (WindAt); the same numbers both branches use
            double flowSsE = 0.0, flowSsN = 0.0;
            if (ssw > 0.001)
            {
                flowSsE = 6.0 * ssw * cosDs * DMath.Sin(dLon);
                flowSsN = 6.0 * ssw * (cosLat * sinDs - sinLat * cosDs * cosDl);
            }
            double flowWarm = tAnom / D.FrontAmpK;
            flowWarm = flowWarm > 1.0 ? 1.0 : (flowWarm < -1.0 ? -1.0 : flowWarm);
            w.FlowSysE = us; w.FlowSysN = vs; w.FlowZonE = uz; w.FlowZonN = hs * vz; w.FlowSsE = flowSsE; w.FlowSsN = flowSsN;
            w.FlowWarmth = flowWarm; w.FlowLa = la; w.FlowDLag = f.DLag; w.FlowHs = hs;
            if (Body.HeightWind)
            {
                // Round 4 (E43): the wind of the height `alt` above the ground from HeightWind (friction layer, thermal wind, jet, return flow aloft)
                double ssE = 0.0, ssN = 0.0;
                if (ssw > 0.001)
                {
                    ssE = 6.0 * ssw * cosDs * DMath.Sin(dLon);
                    ssN = 6.0 * ssw * (cosLat * sinDs - sinLat * cosDs * cosDl);
                }
                double warmS = tAnom / D.FrontAmpK;
                warmS = warmS > 1.0 ? 1.0 : (warmS < -1.0 ? -1.0 : warmS);
                HeightWind.Wind(D, Body, alt, hs, la, f.DLag, us, vs, uz, hs * vz, warmS, ssE, ssN, out windE, out windN);
            }
            else
            {
                windE = us + uz; windN = vs + hs * vz;
                if (ssw > 0.001)
                {
                    double eastC = cosDs * DMath.Sin(dLon);
                    double northC = cosLat * sinDs - sinLat * cosDs * cosDl;
                    double vss = 6.0 * ssw;
                    windE += vss * eastC; windN += vss * northC;
                }
                double zr = DMath.Min(1.0, alt / (0.5 * htrop));
                double windScale = 1.0 + 1.2 * zr;
                windE *= windScale; windN *= windScale;
                if (alt > 0.4 * htrop && ssw < 0.5)
                {
                    double jl = D.JetLat0 + 0.22 * hs * f.DLag;
                    double jp = DMath.Exp(-((la - jl) * (la - jl)) / 0.09);
                    windE += D.JetSpeed0 * (1.0 - 0.3 * DMath.Clamp(hs * f.DLag / 0.4084, -1.0, 1.0)) * jp * DMath.SmoothStep(0.4 * htrop, htrop, alt);
                }
            }
            double wind = DMath.Sqrt(windE * windE + windN * windN);
            double gust = 1.0 + 0.5 * cs + 0.3 * frontN;
            if (Body.GustNoise > 0.0)
            {
                // time-correlated gusts (L6): value noise in time with a correlation of 30 minutes, hashed per coarse cell of about 25 km (the gust factor only;
                // the mean wind is not touched), growing with the wind so a calm point has no gusts
                double gt = ut / 1800.0;
                double gi = DMath.Floor(gt), gu = gt - gi;
                long gl = (long)DMath.Floor(latRad / D.GustCellRad), gn = (long)DMath.Floor(lonRad * cosLat / D.GustCellRad);
                double g0 = Hash.Unit(Hash.Of(Seed ^ 0x6057600DUL, gl, gn, (long)gi)), g1 = Hash.Unit(Hash.Of(Seed ^ 0x6057600DUL, gl, gn, (long)gi + 1));
                double gs = gu * gu * (3.0 - 2.0 * gu);
                gust += Body.GustNoise * (g0 + (g1 - g0) * gs) * DMath.Min(1.0, wind / 8.0);
            }

            // temperature: diurnal term, then altitude
            double diurnalAmp = Body.DiurnalLandAmpK * (1.0 - 0.7 * moist) * (1.0 - 0.5 * DMath.Min(1.0, 1.0 - DMath.Exp(-3.0 * cw)));
            // (5a step 1, R-I16's sign: the former cos(dLon - 0.5) peaked near 10:00 local; the day's curve now has its minimum at sunrise and its maximum
            // near 15:00, konzepte/5a.md 3.2)
            double hour = cosLat * cosDs * DiurnalShape(sinLat, cosLat, sinDs, cosDs, -dLon);
            double tSurfFinal = tSurf + diurnalAmp * hour;
            // (5a step 1: the air's vapour does not follow the hour, its dew point stays: the relative humidity rises as the air cools at night (Magnus, WMO
            // CIMO Guide 2008, as HeightModel), so the fog rule's dew-point spread closes toward sunrise and opens in the afternoon)
            double tmC = tSurf - 273.15, tfC = tSurfFinal - 273.15;
            double humidityAtHour = DMath.Min(1.0, humidity * DMath.Exp(17.62 * (tmC / (243.12 + tmC) - tfC / (243.12 + tfC))));
            double drop = Body.LapseKPerM * (alt < htrop ? alt : htrop);
            if (drop > 0.4 * tSurfFinal) drop = 0.4 * tSurfFinal;
            double tAir = tSurfFinal - drop;

            // precipitation type by wet-bulb temperature
            double fs = 0, fl = 0, fRain = 0;
            PrecipKind kind = PrecipKind.None;
            if (precip > 0.0)
            {
                // the same definition the frame driver draws with (PrecipTypeMath)
                if (Body.PrecipTypeLegacy) PrecipTypeMath.LegacyFractions(tAir, Body.SnowFreezeK, out fs, out fl, out fRain);
                else
                {
                    double typeLevel = Body.PrecipLevelOf != null ? Body.PrecipLevelOf(precip) : PrecipTypeMath.ToolLevel;
                    PrecipTypeMath.Fractions(tAir, typeLevel, Body.PrecipCentreC, Body.PrecipWidthC, out fs, out fl, out fRain);
                }
                kind = PrecipTypeMath.Dominant(fs, fl, fRain);
            }
            double dust = 0.0;
            if (Body.Dusty)
            {
                double dry = 1.0 - DMath.SmoothStep(0.1, 0.4, humidity);
                dust = DMath.SmoothStep(0.8 * Body.DustWindThresholdMs, 1.3 * Body.DustWindThresholdMs, wind) * dry * (1.0 - oc);
                if (dust > 0.3 && precip <= 0.0) kind = PrecipKind.Dust;
            }

            // vertical profile for the 3D window
            double zb = D.HeightScale * (600.0 + 1200.0 * (1.0 - humidity));
            double th2 = D.HeightScale * (1200.0 + 3500.0 * DMath.Min(1.2, uplift));
            double top = 0.35 * htrop + 0.65 * htrop * tower;

            w.TempK = tAir; w.TempMeanK = tSurf - DMath.Min(Body.LapseKPerM * (alt < htrop ? alt : htrop), 0.4 * tSurf); w.SurfaceTempK = tSurfFinal; w.PressureAnomPa = p; w.Humidity = humidityAtHour; w.Uplift = uplift;
            w.FrontKPer100Km = frontK100; w.Instability = inst; w.CloudWater = cw;
            // Item 1a: the cover is the budget's union (C_total); the stratiform layer's amount is its union written in the layer's own cover law 1 - exp(-3 amount) (LayerCoupling),
            // so the layer maps read by height show the same sheets the column has
            w.Coverage = coverTotal; w.CoverOpaque = coverOpaque;
            w.PrecipMmH = precip; w.ConvectiveShare = precip > 0.0 ? pConv * Body.PrecipBodyFactor / precip : 0.0;
            w.LayerBaseM = zb; w.LayerThicknessM = th2; w.CellTopM = top;
            w.LayerAmount = stratCover >= 0.989 ? 1.5 : DMath.Min(1.5, -DMath.Log(1.0 - stratCover) / 3.0);
            w.AscentLow = asc; w.AscentMid = ascMid; w.AscentHigh = ascHigh;
            // (the texel means, as the levels' fractions: B-1)
            w.RhBudgetLow = CoverBudget.HumidityMean(kc, CoverBudget.Low, moistIdx, desc, asc, sL, moistLift);
            w.RhBudgetMid = CoverBudget.HumidityMean(kc, CoverBudget.Mid, moistIdx, descMid, ascMid, sM, moistLift);
            w.RhBudgetHigh = CoverBudget.HumidityMean(kc, CoverBudget.High, moistIdx, descHigh, ascHigh, sH, moistLift);
            w.LevelLow = fLow; w.LevelMid = fMid; w.LevelHigh = fHigh; w.CumuliformFraction = fCu;
            w.Stability01 = stab; w.SeaTempK = tSurf - sstDef;
            w.MidSheetKind = tOut.MidSheetKind; w.HighSheetKind = tOut.HighSheetKind; w.ColdSector01 = tOut.ColdSector * eqwT;
            w.Descent01 = desc; w.MoistureIndex = moistIdx;
            w.Density3D = 0.0;
            w.WindEast = windE; w.WindNorth = windN; w.WindSpeed = wind; w.GustFactor = gust;
            w.CellPhase = cs > 0.0 ? cellPhase : 0.0; w.CellLifeS = cs > 0.0 ? cellLife : 0.0; w.HeightScale = D.HeightScale; w.CellUpdraftMs = CellUpdraftMs;
            w.CellPresence = pcell; w.CellEnergyFactor = cellFactor;
            w.CellStrength = cs; w.Dust = dust; w.SnowFrac = fs; w.SleetFrac = fl; w.RainFrac = fRain; w.OceanFraction = oc;
            w.Type = kind;

            // B (the new sky): the raw inputs of SkyColumn.Derive, only when asked for (sky); otherwise zero, and the sample costs what it did.
            if (sky)
            {
                // (item 1b: the templates' nearness is 0..1 already, not a temperature envelope in K)
                double fn = eqw;
                w.WarmFront01 = DMath.Min(1.0, fWarm * fn);
                w.ColdFront01 = DMath.Min(1.0, fCold * fn);
                w.FrontAmp01 = DMath.Min(1.0, fAmp * fn);
                w.FrontSurfaceShare = fAmp > 0.0 ? fSurf / fAmp : 0.0;
                // the forcing of the mixed layer's top: the sea's steady supply by the sea share, over land the day's peak insolation (the sine of the noon sun), not the hour:
                // the inversion a convective day leaves stays as the cap of the residual layer through the night (over land the daytime layer is never in a steady state,
                // Bretherton lecture 16); the hour of the day enters the cumulus through the instability. The sea share is the field's regional one (moist, 30 degrees of arc), as
                // for the land-sea contrast of the temperature: the point's own share (oc) put a step of half the layer's depth at every coast.
                double noon = sinLat * sinDs + cosLat * cosDs;
                w.Heating01 = moist + (1.0 - moist) * (noon > 0.0 ? noon : 0.0);
                // LiftSat01: the closed rain deck (1a; the old lift ramp is gone)
                w.LiftSat01 = closedDeck;
                w.MoistureSource = ha;
                w.CellEnergy01 = cellEnergy01;
                w.CellReach01 = cellReach;
                w.RainSheet01 = rainSheet;
                // 5a step 1, the dawn fog weight (konzepte/5a.md 3.2): radiation fog over land under a clear, calm sky in the second half of the night, at its most
                // at sunrise and gone as the day heats; the fog rule's share is multiplied by max(this, the rain's fog)
                // (n(h), the share of the night gone, carries it from 0 at sunset to 1 at sunrise. The concept's
                // 1 - sqrt(DayHeat01) left 0.29 at noon; a radiation fog lifts within two to three hours after sunrise, so the weight ends at 0.15 of the day's
                // heat, about 09:00 at the equinox, PRUEFPROTOKOLL 478)
                // (by night n(h) alone, by day the morning's heat alone: DayHeat01 jumps from 1 to 0 at midnight, and with both factors the weight jumped there)
                double fogHour = sunSin >= 0.0 ? 1.0 - DMath.SmoothStep(0.0, 0.15, dayHeat) : NightShareGone(sinLat, cosLat, sinDs, cosDs, -dLon);
                w.FogDawn01 = (1.0 - oc) * DMath.SmoothStep(3.0, 1.0, wind) * (1.0 - coverTotal) * fogHour;
                // the old parts of the cloud water, kept as views of the budget: no background, the stratiform amount, the cumuliform water
                w.CloudBackground = 0.0;
                w.CloudDynamic = w.LayerAmount;
                w.CloudConvective = wCu;
            }
            else
            {
                w.WarmFront01 = 0.0; w.ColdFront01 = 0.0; w.FrontAmp01 = 0.0; w.FrontSurfaceShare = 0.0;
                w.RainSheet01 = 0.0; w.FogDawn01 = 0.0;
                w.Heating01 = 0.0; w.LiftSat01 = 0.0; w.MoistureSource = 0.0; w.CellEnergy01 = 0.0; w.CellReach01 = 0.0;
                w.CloudBackground = 0.0; w.CloudDynamic = 0.0; w.CloudConvective = 0.0;
            }
            // last: DensityAt needs every field assigned (it reads only the layer and cell fields above)
            w.Density3D = w.DensityAt(alt);
        }

        // N1 (the flow field): the whole wind (east, north, m/s) at a height above the ground of the column a Sample made, from the parts it kept (Weather.Flow*): the same wind
        // Sample gives at that height (the pressure systems, the cells' circulation, the jet, the sub-solar flow), without a second Sample.
        public void WindAt(ref Weather w, double altM, out double east, out double north)
        {
            double alt = altM < 0.0 ? 0.0 : altM;
            if (Body.HeightWind)
            {
                HeightWind.Wind(D, Body, alt, w.FlowHs, w.FlowLa, w.FlowDLag, w.FlowSysE, w.FlowSysN, w.FlowZonE, w.FlowZonN, w.FlowWarmth, w.FlowSsE, w.FlowSsN, out east, out north);
                return;
            }
            double htrop = Body.TropopauseM;
            double e = w.FlowSysE + w.FlowZonE + w.FlowSsE, n = w.FlowSysN + w.FlowZonN + w.FlowSsN;
            double windScale = 1.0 + 1.2 * DMath.Min(1.0, alt / (0.5 * htrop));
            e *= windScale; n *= windScale;
            if (alt > 0.4 * htrop && D.SubSolarWeight < 0.5)
            {
                double la = w.FlowLa, hs = w.FlowHs;
                double jl = D.JetLat0 + 0.22 * hs * w.FlowDLag;
                double jp = DMath.Exp(-((la - jl) * (la - jl)) / 0.09);
                e += D.JetSpeed0 * (1.0 - 0.3 * DMath.Clamp(hs * w.FlowDLag / 0.4084, -1.0, 1.0)) * jp * DMath.SmoothStep(0.4 * htrop, htrop, alt);
            }
            east = e; north = n;
        }

        // The large-scale wind of a height at a point: the zonal-mean circulation, the jet and the sub-solar flow without the wind of the pressure systems (round 4, E43).
        // It is smooth in space and time; the drift of a layer of clouds follows it. A body with the round-3 profile (HeightWind off) gets the round-3 formula without systems.
        public void MeanWind(double latRad, double lonRad, double altM, double ut, out double east, out double north)
        {
            Frame f = GetFrame(ut);
            int hs = latRad >= 0.0 ? 1 : -1;
            double la = hs * latRad;
            double laShift = la - 0.22 * hs * f.DLag;
            if (laShift < 0.0) laShift = 0.0;
            double uz, vz;
            D.SurfaceCirculation(laShift > DMath.HalfPi ? DMath.HalfPi : laShift, out uz, out vz);
            double ssw = D.SubSolarWeight;
            double ssE = 0.0, ssN = 0.0;
            if (ssw > 0.001)
            {
                double sinLat = DMath.Sin(latRad), cosLat = DMath.Cos(latRad);
                double dLon = f.SunLon - lonRad;
                ssE = 6.0 * ssw * f.CosDLand * DMath.Sin(dLon);
                ssN = 6.0 * ssw * (cosLat * f.SinDLand - sinLat * f.CosDLand * DMath.Cos(dLon));
            }
            double alt = altM < 0.0 ? 0.0 : altM;
            if (Body.HeightWind)
            {
                HeightWind.Wind(D, Body, alt, hs, la, f.DLag, 0.0, 0.0, uz, hs * vz, 0.0, ssE, ssN, out east, out north);
                return;
            }
            double htrop = Body.TropopauseM;
            double e = uz + ssE, n = hs * vz + ssN;
            double windScale = 1.0 + 1.2 * DMath.Min(1.0, alt / (0.5 * htrop));
            e *= windScale; n *= windScale;
            if (alt > 0.4 * htrop && ssw < 0.5)
            {
                double jl = D.JetLat0 + 0.22 * hs * f.DLag;
                double jp = DMath.Exp(-((la - jl) * (la - jl)) / 0.09);
                e += D.JetSpeed0 * (1.0 - 0.3 * DMath.Clamp(hs * f.DLag / 0.4084, -1.0, 1.0)) * jp * DMath.SmoothStep(0.4 * htrop, htrop, alt);
            }
            east = e; north = n;
        }

        // ---- smooth periodic value noise (round 2) ------------------------------------------------------------------------

        // Value noise on a lattice of latitude rows of cellRad height; row j has floor(2 pi cos(lat_j) / cellRad) cells (at least 3) around the body, so the noise is
        // periodic in longitude and has no seam. lonRad must lie in [-pi, pi). Smoothstep interpolation, values in [0, 1).
        public static double LatticeNoise(double latRad, double lonRad, double cellRad, ulong key)
        {
            double fy = latRad / cellRad - 0.5;
            double jf = DMath.Floor(fy);
            long j0 = (long)jf;
            double ty = fy - jf; ty = ty * ty * (3.0 - 2.0 * ty);
            double v0 = RowNoise(j0, lonRad, cellRad, key), v1 = RowNoise(j0 + 1, lonRad, cellRad, key);
            return v0 + (v1 - v0) * ty;
        }

        public double DebugFairNoise(double latRad, double lonRad, double ut)
        {
            double lonD = DMath.WrapPi(lonRad + D.TradeDriftMs * ut / (a * 0.9));
            return 0.5 * (LatticeNoise(latRad, lonD, D.TradePatchRad1, Seed ^ 0xFA17C0DEUL) + LatticeNoise(latRad + 0.031, DMath.WrapPi(lonD + 0.7), D.TradePatchRad2, Seed ^ 0x51DE0A11UL));
        }

        private static double RowNoise(long j, double lonRad, double cellRad, ulong key)
        {
            double latc = (j + 0.5) * cellRad;
            long n = (long)DMath.Floor(DMath.TwoPi * DMath.Cos(latc) / cellRad);
            if (n < 3) n = 3;
            double fx = (lonRad + DMath.Pi) / DMath.TwoPi * n;
            double fl = DMath.Floor(fx);
            double tx = fx - fl; tx = tx * tx * (3.0 - 2.0 * tx);
            long ia = ((long)fl % n + n) % n, ib = ia + 1 == n ? 0 : ia + 1;
            // one mixing step per lattice point (the noise needs no avalanche guarantee beyond that)
            ulong hj = key + (ulong)j * 0x9E3779B97F4A7C15UL;
            double a0 = Hash.Unit(Hash.Mix(hj + (ulong)ia * 0xC2B2AE3D27D4EB4FUL)), b0 = Hash.Unit(Hash.Mix(hj + (ulong)ib * 0xC2B2AE3D27D4EB4FUL));
            return a0 + (b0 - a0) * tx;
        }

        // ---- convective cells ---------------------------------------------------------------------------------------------

        // The factor of the energy index on a cell's strength (round 5, CellInstabilityWeight): (E / CellEnergyFull)^(w / 2), 1 from CellEnergyFull on. The updraft of a cell is
        // sqrt(2 CAPE) and the strength stands for the updraft in units of the full cell, so w = 1 is the square root of the energy.
        public double CellEnergyFactor(double energy)
        {
            double weight = Body.CellInstabilityWeight;
            if (!(weight > 0.0) || !(Body.CellEnergyFull > 0.0)) return 1.0;
            double x = energy / Body.CellEnergyFull;
            if (x >= 1.0) return 1.0;
            if (x <= 0.0) return 0.0;
            return weight == 1.0 ? DMath.Sqrt(x) : DMath.Pow(x, 0.5 * weight);
        }

        // The convergence belt and the subtropical descent at a place for a frame's time (Sample's terms; also read at a convective system's birth place and time,
        // item 9 step 3): belt, the belt's presence (0 to 1); sub, the subtropical descent; itczM, the belt's cluster modulation (1 off the belt).
        private void BeltTerms(Frame f, double latRad, double lonRad, double la, double sinLat, double cosLat, double moist, out double belt, out double sub, out double itczM)
        {
            double ssw = D.SubSolarWeight;
            bool r2itcz = Body.Round2Itcz;
            double beltLat = latRad - f.ItczLat;
            double beltW2 = 0.04, subOff = 0.0, subW2 = 0.0256;
            if (r2itcz)
            {
                // Round 2: the belt meanders (four travelling longitude waves, up to 9 degrees), shifts further toward the summer hemisphere over land (monsoon), and varies in width;
                // the subtropical dry zone meanders too and is wider
                double sc = Body.ItczMeanderScale;
                // the waves are evaluated where they matter: the belt within 51 degrees of its mean latitude (its widest Gaussian is below 0.005 there), the dry zone equatorward of 75 degrees (outside, both terms are below 1e-3)
                double dl = beltLat < 0.0 ? -beltLat : beltLat;
                if (dl < 0.9)
                {
                    double mer = sc * (0.060 * DMath.Sin(lonRad + f.Wp[0]) + 0.045 * DMath.Sin(2.0 * lonRad + f.Wp[1]) + 0.032 * DMath.Sin(3.0 * lonRad + f.Wp[2]) + 0.022 * DMath.Sin(4.0 * lonRad + f.Wp[3]));
                    beltLat -= mer + 0.9 * f.ItczLat * (1.0 - moist);
                    double wm = DMath.Clamp(1.0 + 0.40 * DMath.Sin(3.0 * lonRad + f.Wp[11]) + 0.25 * DMath.Sin(5.0 * lonRad + f.Wp[4]), 0.55, 1.6);
                    beltW2 = 0.06 * wm * wm;
                }
                else beltLat = 9.0;
                if (la < 1.3)
                {
                    subOff = sc * (0.08 * DMath.Sin(2.0 * lonRad + f.Wp[8]) + 0.06 * DMath.Sin(3.0 * lonRad + f.Wp[9]) + 0.04 * DMath.Sin(5.0 * lonRad + f.Wp[10]));
                    subW2 = 0.0256 * (1.4 + 0.5 * DMath.Sin(4.0 * lonRad + f.Wp[12]));
                }
                else subW2 = 0.0256 * 1.4;
            }
            else if (Body.ItczWiggleRad != 0.0) beltLat -= Body.ItczWiggleRad * DMath.Sin(2.0 * lonRad + f.PhW);
            belt = DMath.Exp(-(beltLat * beltLat) / beltW2);
            {
                double e1 = (D.Cells >= 2 ? D.Edge1 : 0.55) + subOff;
                sub = DMath.Exp(-((la - e1) * (la - e1)) / subW2);
            }
            // Item 1b: the subtropical descent is the cells of the highs over the oceans, not a zonal belt (the land between them, the deserts, is cleared by their
            // flanks and by the cell suppression below; the eastern flank over a cool sea holds 1a's inversion stratocumulus)
            if (Body.SubtropicalHighs > 0 && D.Cells >= 2) sub = DMath.Max(0.4 * sub, HighsAt(latRad, lonRad, f.DLag));
            if (ssw > 0.001)
            {
                double cosAng = DMath.Clamp(sinLat * f.SinDLand + cosLat * f.CosDLand * DMath.Cos(f.SunLon - lonRad), -1.0, 1.0);
                double ang = DMath.Acos(cosAng);
                double beltSs = DMath.Exp(-(ang * ang) / 0.92);
                belt = belt * (1.0 - ssw) + beltSs * ssw;
                sub *= (1.0 - ssw);
            }
            // the waves of the ITCZ modulate its lift and (partly) its moisture, so the belt has structure along its length
            itczM = 1.0;
            if (Body.ItczLift > 0.0 && belt > 0.02)
            {
                if (r2itcz)
                {
                    // clusters: five travelling waves, slanted against the belt axis, make the convergence zone a chain of patches with breaks between them
                    double sCl = 0.50 * DMath.Sin(3.0 * lonRad + 2.5 * beltLat / 0.2 + f.Wp[2]) + 0.35 * DMath.Sin(5.0 * lonRad - 2.0 * beltLat / 0.2 + f.Wp[4])
                        + 0.25 * DMath.Sin(8.0 * lonRad + 3.0 * beltLat / 0.2 + f.Wp[6]) + 0.15 * DMath.Sin(11.0 * lonRad + f.Wp[7]) + 0.20 * DMath.Sin(7.0 * lonRad - 3.5 * beltLat / 0.2 + f.Wp[13]);
                    if (Body.Round3Itcz)
                    {
                        // Round 3: the patches sit inside clusters with a common envelope (a broad pattern of wavenumbers 2 and 3, 60 to 90 degrees of longitude), the transition of a patch is wide
                        // (a soft core, no pearl) and between the clusters only a weak remainder of the patches stays
                        double sEnv = 0.6 * DMath.Sin(2.0 * lonRad + f.Wp[1]) + 0.4 * DMath.Sin(3.0 * lonRad + f.Wp[11]);
                        double env = DMath.SmoothStep(Body.ItczEnvelopeLo, Body.ItczEnvelopeHi, sEnv);
                        double patch = DMath.SmoothStep(Body.ItczClusterLo, Body.ItczClusterHi, sCl);
                        itczM = env * (0.35 + 0.65 * patch) + (1.0 - env) * Body.ItczOffClusterFloor * patch;
                    }
                    else itczM = DMath.SmoothStep(Body.ItczBreakLo, Body.ItczBreakHi, sCl);
                }
                else itczM = DMath.Clamp(0.45 + 0.55 * (0.6 * DMath.Sin(3.0 * lonRad + f.Ph3) + 0.4 * DMath.Sin(5.0 * lonRad + f.Ph5)), 0.0, 1.0);
            }
        }

        // The updraft of a full-strength cell of this body in m/s: sqrt(B g H) times the body's multiplier (BodyParams.CellBuoyancyNumber, CellUpdraftScale), made once with the generator.
        public readonly double CellUpdraftMs;

        // Strongest cell influence at a point from the lattice cells around it (3 rows x 3 columns in the frame drifting with
        // the steering wind of the row). Cells live 1-3 hours and have a sin^2 life envelope. Round 5 (StationaryCells): a lattice cell of a 3-hour bucket is born at any time of
        // the bucket and may live on into the next one, so the cells of the bucket before are looked at too; the number of living cells is the same at every time. Round 4: the
        // cell lives wholly inside its bucket (born in the first part, so that it dies before the bucket ends), and no cell is alive at the edges of a bucket.
        // ITEM 9 N7 FOR THE TROPICS (konzepte/9.md section 3, step 3b of the building order, 12-01): the organised convective systems, the clusters of the
        // convergence zone with gaps between them (owner-ref full-disk-africa: the tropics are separate clusters and scattered cumulus, not a sheet; PRUEFPROTOKOLL
        // 465). Sites on rows ConvSystemRowDepths troposphere depths high that co-move with the row's steering wind, as the cells' lattice; one draw per site and
        // birth bucket of ConvSystemBucketS: a system exists where the draw lies below the belt's presence at its birth place and time (SystemPresence; its
        // strength ramped over that margin). Life 6 to 18 h with a quarter-life rise and fall; an ellipse of 0.18 to 0.42 of the row, at a hashed angle and aspect.
        // Its ascent per level (into 1a's budget, I7): the low level from the towers' core, the middle level a wider core (the trailing stratiform), the high
        // level the widest (the anvil shield). The largest system wins per level. A pure function of the place and the time.
        // ITEM 9 STEP 3 (the N7 list, 12-01): every value of a system is FROZEN AT BIRTH: it exists where its draw lies below the belt's presence at its birth place
        // and time (until then at the sample's place and time, so a system was cut wherever the belt's presence fell below its draw: an edge across it), and its
        // strength's ramp is the birth margin's. Until then a sample looked at the 3 x 3 sites around it, so a system wider than a site and a half (a radius of up to
        // 0.42 rows x an aspect of 1.8, cut at r2 = 15.4: up to 3 rows from its centre) ended on the search square's straight edges.
        // THE SEARCH COSTS NOTHING PER TIME (12-01, PRUEFPROTOKOLL 504): a system moves with its row's steering, so in its row's co-moving frame it stands still. Per
        // row the systems of the buckets that can live at a time sit in a column index of that frame (SystemRowAt: per bucket and row, made once and shared by the
        // threads; the births per bucket and row likewise, RowBirthsOf). A sample looks at the rows in reach and in each at its own co-moving column only. (A first
        // version kept the systems alive at ONE time in a grid per thread and rebuilt it for every new time: the surface layer's series, a sample per site and
        // 6-hour step, rebuilt it for every sample, and after the gate's 28-day jump the map worker took tens of seconds; the weather maps did not settle.)
        // The children (towers), the disc-union shields and the overshooting tops are 9's step 4; until then the towers are the cells' lattice.
        private void ConvectiveSystems(double lat, double lon, double ut, out double aL, out double aM, out double aH)
        {
            aL = aM = aH = 0.0;
            if (!systemsOn) return;
            double rowH = systemRowH;
            long j0 = (long)DMath.Floor(lat / rowH);
            long bucketF = (long)DMath.Floor(ut / Body.ConvSystemBucketS);
            for (long j = j0 - systemReach; j <= j0 + systemReach; j++)
            {
                double latC = (j + 0.5) * rowH;
                if (latC > SystemLatMax || latC < -SystemLatMax) continue;
                SystemRow row = SystemRowAt(bucketF, j);
                if (row.Count == 0) continue;
                double lonL = DMath.WrapPi(lon - row.Rate * ut);
                int col = (int)DMath.Floor((lonL + DMath.Pi) / row.DLon);
                if (col >= row.Nj) col = row.Nj - 1;
                if (col < 0) col = 0;
                for (int q = row.ColStart[col], qe = row.ColStart[col + 1]; q < qe; q++)
                {
                    SystemEntry e = row.Items[row.ColItems[q]];
                    double age = ut - e.T0S;
                    if (age <= 0.0 || age >= e.LifeS) continue;
                    double dx = a * row.CosC * DMath.WrapPi(lonL - e.LonL), dy = a * (lat - e.Lat);
                    double px = (dx * e.Ca + dy * e.Sa) * e.InvAlong, py = (-dx * e.Sa + dy * e.Ca) * e.InvAcross;
                    double r2 = px * px + py * py;
                    // (the anvil's Gaussian is below e^-6 beyond r2 = 6 x 2.56)
                    if (r2 > SystemCutR2) continue;
                    double u = age / e.LifeS;
                    double s = e.Strength * DMath.SmoothStep(0.0, 0.25, u) * (1.0 - DMath.SmoothStep(0.75, 1.0, u));
                    double l = s * DMath.Exp(-r2), m = s * DMath.Exp(-r2 / 1.44), hh = s * DMath.Exp(-r2 / 2.56);
                    if (l > aL) aL = l;
                    if (m > aM) aM = m;
                    if (hh > aH) aH = hh;
                }
            }
        }

        public const double SystemCutR2 = 15.4;
        // the largest aspect of a system's ellipse (1 + 0.8 x a draw), the rows' latitude limit, and the most rows a body's systems may have on either side of the
        // equator (a smaller row height leaves the systems off: the index's keys hold the row in 16 bits)
        private const double SystemAspectMax = 1.8, SystemLatMax = 1.2;
        private const int SystemRowLimit = 30000;
        private readonly double systemRowH;
        private readonly int systemReach;
        private readonly bool systemsOn;

        // The systems' ascent per level at a place (what Sample adds to 1a's budget): for tests and the offline measures
        public void SystemAscent(double latRad, double lonRad, double ut, out double low, out double mid, out double high)
        {
            ConvectiveSystems(latRad, lonRad, ut, out low, out mid, out high);
        }

        // The presence of organised convection the belt gives at a place (Sample's pSys; the systems' existence draw lies below ConvSystemShare times it at birth)
        private double SystemPresence(double belt, double itczM)
        {
            return Body.ItczLift > 0.0 && belt > 0.02 ? belt * (0.4 + 0.6 * itczM) : 0.0;
        }

        // One system of a row in the row's co-moving frame (its frozen values and the numbers of the sample's ellipse test)
        private struct SystemEntry
        {
            public double T0S, LifeS, Lat, LonL, Ca, Sa, InvAlong, InvAcross, Strength;
        }

        // The births of one bucket in one row: a slot of a thread's table, overwritten when another (bucket, row) maps to it. Its arrays only grow (a sample
        // allocates nothing once the slots have their sizes: C25's ASampleAllocatesNothingInSteadyState)
        private sealed class RowBirths
        {
            public WeatherGenerator Owner;
            public long Key = long.MinValue;
            public int Count;
            public ConvectiveSystem[] Born = new ConvectiveSystem[8];
            // (each one's co-moving longitude LonL is its site's centre; its place at time t is LonL + Rate t)
            public SystemEntry[] Entries = new SystemEntry[8];
        }

        // The systems of one row that can be alive in the birth bucket bucketF (born in bucketF - backs .. bucketF), indexed by the co-moving column whose span
        // their cut ellipse's bounding circle reaches: a slot of a thread's table, like RowBirths
        private sealed class SystemRow
        {
            public WeatherGenerator Owner;
            public long Key = long.MinValue;
            public double Rate, DLon, CosC;
            public int Nj, Count;
            public SystemEntry[] Items = new SystemEntry[8];
            public ConvectiveSystem[] Systems = new ConvectiveSystem[8];
            public int[] ColStart = new int[8], ColItems = new int[16], Lo = new int[8], N = new int[8], Cursor = new int[8];
        }

        // each thread's tables (direct-mapped by the key; the work is per thread, so no lock and nothing shared). DESIGN (PRUEFPROTOKOLL 504, 505): nothing in them
        // depends on the time asked, only on the bucket, so a caller that walks through times (the surface layer's series) rebuilds a slot only per new bucket.
        // (the series of a surface site walks about 60 buckets x 9 rows; the next site walks the same keys, so the tables hold that many and more; a slot of a row
        // without systems keeps its first small arrays)
        private const int RowSlotBits = 12, BirthSlotBits = 12;
        [ThreadStatic] private static SystemRow[] rowTable;
        [ThreadStatic] private static RowBirths[] birthTable;
        [ThreadStatic] private static Frame birthFrame;

        private static long SystemKey(long bucket, long row) { return bucket * 65536L + (row + 32768L); }

        private static int SlotOf(long key, int bits) { return (int)(unchecked((ulong)key * 0x9E3779B97F4A7C15UL) >> (64 - bits)); }

        // The co-moving column index of a row for the birth bucket bucketF (valid until the thread asks for another row that maps to the same slot)
        private SystemRow SystemRowAt(long bucketF, long j)
        {
            long key = SystemKey(bucketF, j);
            SystemRow[] table = rowTable;
            if (table == null) { table = new SystemRow[1 << RowSlotBits]; rowTable = table; }
            int slot = SlotOf(key, RowSlotBits);
            SystemRow row = table[slot];
            if (row == null) { row = new SystemRow(); table[slot] = row; }
            if (row.Owner == this && row.Key == key) return row;
            BuildSystemRow(bucketF, j, key, row);
            return row;
        }

        // the array with room for `need` elements, its contents kept (the same array where it has the room)
        private static T[] Grown<T>(T[] array, int need)
        {
            if (array.Length >= need) return array;
            var grown = new T[Math.Max(need, 2 * array.Length)];
            Array.Copy(array, grown, array.Length);
            return grown;
        }

        private void BuildSystemRow(long bucketF, long j, long key, SystemRow row)
        {
            double rowH = systemRowH;
            double latC = (j + 0.5) * rowH;
            double cosC = DMath.Cos(latC);
            long nj = (long)DMath.Floor(DMath.TwoPi * cosC / rowH);
            if (nj < 1) nj = 1;
            // (the key last: a failure part way leaves the slot unmatched)
            row.Owner = null;
            row.CosC = cosC; row.Nj = (int)nj; row.DLon = DMath.TwoPi / nj;
            row.Rate = RowSteerMs(latC < 0 ? -latC : latC) / (a * cosC);
            // (a system born at the end of bucket b - k ends before bucket b's start once (k - 1) buckets exceed the longest life: k = 1 + floor(life / bucket))
            int backs = 1 + (int)DMath.Floor(Body.ConvSystemLifeMaxH * 3600.0 / Body.ConvSystemBucketS);
            int count = 0;
            for (int back = 0; back <= backs; back++)
            {
                // (copied at once: the next bucket's births may take the same slot of the births table)
                RowBirths rb = RowBirthsOf(bucketF - back, j);
                row.Items = Grown(row.Items, count + rb.Count);
                row.Systems = Grown(row.Systems, count + rb.Count);
                for (int k = 0; k < rb.Count; k++) { row.Items[count] = rb.Entries[k]; row.Systems[count] = rb.Born[k]; count++; }
            }
            row.Count = count;
            int nCols = row.Nj;
            row.ColStart = Grown(row.ColStart, nCols + 1);
            Array.Clear(row.ColStart, 0, nCols + 1);
            row.Lo = Grown(row.Lo, count);
            row.N = Grown(row.N, count);
            // the columns each reaches: the cut ellipse's bounding circle, its major semi-axis (radius x aspect) times sqrt(cut), as a co-moving longitude span (the x
            // distance is a cosC dlon with the row's cos, as the sample measures it)
            double cut = DMath.Sqrt(SystemCutR2);
            for (int k = 0; k < count; k++)
            {
                double hw = cut * row.Systems[k].RadiusM * row.Systems[k].Aspect / (a * cosC);
                if (hw >= DMath.Pi) { row.Lo[k] = 0; row.N[k] = nCols; }
                else
                {
                    double lonL = row.Items[k].LonL;
                    int i0 = (int)DMath.Floor((lonL - hw + DMath.Pi) / row.DLon), i1 = (int)DMath.Floor((lonL + hw + DMath.Pi) / row.DLon);
                    row.Lo[k] = i0; row.N[k] = Math.Min(nCols, i1 - i0 + 1);
                }
                for (int q = 0; q < row.N[k]; q++) row.ColStart[(((row.Lo[k] + q) % nCols) + nCols) % nCols + 1]++;
            }
            for (int c = 0; c < nCols; c++) row.ColStart[c + 1] += row.ColStart[c];
            row.ColItems = Grown(row.ColItems, row.ColStart[nCols]);
            row.Cursor = Grown(row.Cursor, nCols);
            Array.Copy(row.ColStart, row.Cursor, nCols);
            for (int k = 0; k < count; k++)
                for (int q = 0; q < row.N[k]; q++) row.ColItems[row.Cursor[(((row.Lo[k] + q) % nCols) + nCols) % nCols]++] = k;
            row.Key = key;
            row.Owner = this;
        }

        private RowBirths RowBirthsOf(long bucket, long j)
        {
            long key = SystemKey(bucket, j);
            RowBirths[] table = birthTable;
            if (table == null) { table = new RowBirths[1 << BirthSlotBits]; birthTable = table; }
            int slot = SlotOf(key, BirthSlotBits);
            RowBirths rb = table[slot];
            if (rb == null) { rb = new RowBirths(); table[slot] = rb; }
            if (rb.Owner == this && rb.Key == key) return rb;
            BuildRowBirths(bucket, j, key, rb);
            return rb;
        }

        // The organised convective systems alive at a time (item 9 N7; the systems the samples read): added to `into` (not cleared), with their centres, ages and
        // life envelopes at ut. Returns the number added.
        // placeUt: the time the centres are given at (NaN: ut; the anvil discs ask for the systems alive at the debris window's start, placed at the time asked)
        public int Systems(double ut, List<ConvectiveSystem> into, double placeUt = double.NaN)
        {
            double tPlace = double.IsNaN(placeUt) ? ut : placeUt;
            if (into == null || !systemsOn) return 0;
            long bucketF = (long)DMath.Floor(ut / Body.ConvSystemBucketS);
            int added = 0;
            long jMin = (long)DMath.Floor(-SystemLatMax / systemRowH) - 1, jMax = (long)DMath.Floor(SystemLatMax / systemRowH) + 1;
            for (long j = jMin; j <= jMax; j++)
            {
                double latC = (j + 0.5) * systemRowH;
                if (latC > SystemLatMax || latC < -SystemLatMax) continue;
                SystemRow row = SystemRowAt(bucketF, j);
                for (int k = 0; k < row.Count; k++)
                {
                    SystemEntry e = row.Items[k];
                    double age = ut - e.T0S;
                    if (age <= 0.0 || age >= e.LifeS) continue;
                    double u = age / e.LifeS;
                    ConvectiveSystem sy = row.Systems[k];
                    sy.AgeS = age;
                    sy.Envelope = DMath.SmoothStep(0.0, 0.25, u) * (1.0 - DMath.SmoothStep(0.75, 1.0, u));
                    sy.LatRad = e.Lat;
                    sy.LonRad = DMath.WrapPi(e.LonL + row.Rate * tPlace);
                    into.Add(sy);
                    added++;
                }
            }
            return added;
        }

        // ---- item 9 step 4.1: the children (towers) of the systems ---------------------------------------------------------------------------------------
        // (konzepte/9.md section 3 "Children": generations over the whole life, a 15 to 25 min step, each child 30 to 60 min with a sin^2 envelope; the cluster
        // lineage: a child's parent is drawn from the generation before, its place the system's centre plus the outflow offsets of its last three generations, so
        // the lineage stays bounded; at most about 16 alive. The LINE mode (on the gust front along an axis) needs the shear and the front at birth: 4.1b.)
        public const double ChildStepMinS = 900.0, ChildStepSpanS = 600.0, ChildLifeMinS = 1800.0, ChildLifeSpanS = 1800.0;
        // (at most 3 a generation: a child lives up to 60 min plus 0.3 steps, so up to 5 generations of a 15-min step live at once, 15 children: the concept's
        // "about 16")
        public const int ChildrenMax = 3, LineageDepth = 3;
        // the outflow step of a generation as a share of the system's radius (three steps reach about one radius: the towers stay in the core)
        public const double OutflowShare = 0.35;

        private ulong SystemHash(long row, long col, long bucket) { return Hash.Of(Seed ^ 0x70E35C11UL, row, col, bucket); }

        // The system's life envelope at a share u of its life
        private static double SystemEnvelope(double u) { return u <= 0.0 || u >= 1.0 ? 0.0 : DMath.SmoothStep(0.0, 0.25, u) * (1.0 - DMath.SmoothStep(0.75, 1.0, u)); }

        // The number of children generation g has: 1 to ChildrenMax by the system's envelope at the generation's time
        private int ChildCount(ConvectiveSystem sy, ulong hs, double step, long g)
        {
            double env = SystemEnvelope((g + 0.5) * step / sy.LifeS);
            if (env <= 0.0) return 0;
            int n = 1 + (int)DMath.Floor((ChildrenMax - 1) * env + Hash.Draw(Hash.Of(hs, g, 0, 1), 0));
            return n > ChildrenMax ? ChildrenMax : n;
        }

        // The towers of the systems alive at ut, added to `into` (not cleared); `systems` is a scratch list (cleared). Returns the number added.
        public int Towers(double ut, List<ConvectiveTower> into, List<ConvectiveSystem> systems)
        {
            if (into == null || systems == null) return 0;
            systems.Clear();
            Systems(ut, systems);
            int added = 0;
            for (int s = 0; s < systems.Count; s++) added += TowersOf(systems[s], ut, into);
            return added;
        }

        private int TowersOf(ConvectiveSystem sy, double ut, List<ConvectiveTower> into)
        {
            ulong hs = SystemHash(sy.Row, sy.Col, sy.Bucket);
            double step = ChildStepMinS + ChildStepSpanS * Hash.Draw(hs, 0);
            double age = ut - sy.T0S;
            long gLast = (long)DMath.Floor(age / step);
            long gMax = (long)DMath.Floor(sy.LifeS / step);
            if (gLast > gMax) gLast = gMax;
            // (a child of generation g is born within 0.3 steps after g x step and lives at most ChildLifeMinS + ChildLifeSpanS)
            long gFirst = (long)DMath.Floor((age - ChildLifeMinS - ChildLifeSpanS - 0.3 * step) / step);
            if (gFirst < 0) gFirst = 0;
            double outflow = OutflowShare * sy.RadiusM;
            double cosLat = DMath.Cos(sy.LatRad);
            int added = 0;
            for (long g = gFirst; g <= gLast; g++)
            {
                int n = ChildCount(sy, hs, step, g);
                for (int i = 0; i < n; i++)
                {
                    ulong hc = Hash.Of(hs, g, i, 2);
                    double birth = sy.T0S + (g + 0.3 * Hash.Draw(hc, 0)) * step;
                    double life = ChildLifeMinS + ChildLifeSpanS * Hash.Draw(hc, 1);
                    double a0 = ut - birth;
                    if (a0 <= 0.0 || a0 >= life) continue;
                    double sa = DMath.Sin(DMath.Pi * a0 / life);
                    double env = sa * sa;
                    // the lineage: the outflow offsets of this child and its parents, LineageDepth generations at most
                    double east = 0.0, north = 0.0;
                    long gg = g; int ii = i;
                    for (int k = 0; k < LineageDepth && gg >= 0; k++)
                    {
                        ulong hl = Hash.Of(hs, gg, ii, 3);
                        double dir = DMath.TwoPi * Hash.Draw(hl, 0), len = outflow * (0.6 + 0.4 * Hash.Draw(hl, 1));
                        east += len * DMath.Cos(dir); north += len * DMath.Sin(dir);
                        if (gg == 0) break;
                        int np = ChildCount(sy, hs, step, gg - 1);
                        if (np <= 0) break;
                        ii = (int)DMath.Floor(Hash.Draw(hl, 2) * np);
                        if (ii >= np) ii = np - 1;
                        gg--;
                    }
                    double envBirth = SystemEnvelope((birth - sy.T0S) / sy.LifeS);
                    into.Add(new ConvectiveTower
                    {
                        SystemRow = sy.Row, SystemCol = sy.Col, SystemBucket = sy.Bucket, Generation = (int)g, Index = i,
                        BirthS = birth, LifeS = life, AgeS = a0, Envelope = env,
                        LatRad = sy.LatRad + north / a, LonRad = DMath.WrapPi(sy.LonRad + east / (a * DMath.Max(cosLat, 1e-3))),
                        RadiusM = 0.3 * D.CellLatticeM * (0.75 + 0.5 * Hash.Draw(hc, 2)),
                        Strength = sy.Strength * envBirth * (0.7 + 0.3 * Hash.Draw(hc, 3)) * env
                    });
                    added++;
                }
            }
            return added;
        }

        // ---- item 9 step 4.2b: the shields, the soft union of the children's carried anvil discs (konzepte/9.md "Shield") --------------------------------------------
        // Each child that reached the anvil base spreads a disc at the tropopause: radius r_c x (1 + (sqrt(1 + w tau / d) - 1)) (AnvilMap's outflow law, volume kept:
        // pi R^2 d = pi r^2 (d + w tau)), tau the time since the child stood at a quarter of its life (its top at the anvil base), w its peak updraft (the body's
        // full-strength updraft x its peak strength), d the sheet's depth; the disc's centre is carried by the anvil level's wind against the steering (the layer rate
        // of the anvil height, HeightWind.LayerRate, the one definition the layer maps use). The disc outlives the child by a debris time of 1 to 3 h (hashed per
        // child), thinning by a smooth step. Its weight rises over the child's first quarter, so nothing jumps at a birth or a death.
        public const double AnvilDebrisMinS = 3600.0, AnvilDebrisSpanS = 7200.0;
        // the sheet's depth as a share of the troposphere (about 2 km on the Earth; NOT VERIFIED at a source, the AnvilMap cfg's anvil type spans a similar band)
        public const double AnvilDepthShare = 0.18;
        // the anvil level as a share of the troposphere (the outflow spreads just below the tropopause)
        public const double AnvilHeightShare = 0.9;

        // The anvil discs of the systems alive at ut or within the longest debris time before it, added to `into` (not cleared); `systems` is a scratch list
        // (cleared). A system lives 6 to 18 h, longer than the debris window, so every system alive inside the window is alive at its start or at ut.
        public int AnvilDiscs(double ut, List<AnvilDisc> into, List<ConvectiveSystem> systems)
        {
            if (into == null || systems == null) return 0;
            systems.Clear();
            Systems(ut, systems);
            int nowCount = systems.Count;
            Systems(ut - AnvilDebrisMinS - AnvilDebrisSpanS, systems, ut);
            int added = 0;
            double shear = HeightWind.LayerRate(D, Body, AnvilHeightShare * Body.TropopauseM);
            double depth = AnvilDepthShare * Body.TropopauseM;
            for (int s = 0; s < systems.Count; s++)
            {
                ConvectiveSystem sy = systems[s];
                bool dup = false;
                if (s >= nowCount)
                    for (int q = 0; q < nowCount && !dup; q++) dup = systems[q].Row == sy.Row && systems[q].Col == sy.Col && systems[q].Bucket == sy.Bucket;
                if (dup) continue;
                added += AnvilsOf(sy, ut, shear, depth, into);
            }
            return added;
        }

        private int AnvilsOf(ConvectiveSystem sy, double ut, double shearRadS, double depthM, List<AnvilDisc> into)
        {
            ulong hs = SystemHash(sy.Row, sy.Col, sy.Bucket);
            double step = ChildStepMinS + ChildStepSpanS * Hash.Draw(hs, 0);
            double age = ut - sy.T0S;
            long gMax = (long)DMath.Floor(sy.LifeS / step);
            long gLast = (long)DMath.Floor(age / step);
            if (gLast > gMax) gLast = gMax;
            long gFirst = (long)DMath.Floor((age - ChildLifeMinS - ChildLifeSpanS - AnvilDebrisMinS - AnvilDebrisSpanS - 0.3 * step) / step);
            if (gFirst < 0) gFirst = 0;
            double outflow = OutflowShare * sy.RadiusM;
            // the system's centre at ut (its row's co-moving frame; AnvilDiscs asks Systems for it at ut also for the debris window's systems)
            double latC = sy.LatRad, lonC = sy.LonRad;
            double cosLat = DMath.Cos(latC);
            double fullW = CellUpdraftMs;
            int added = 0;
            for (long g = gFirst; g <= gLast; g++)
            {
                int n = ChildCount(sy, hs, step, g);
                for (int i = 0; i < n; i++)
                {
                    ulong hc = Hash.Of(hs, g, i, 2);
                    double birth = sy.T0S + (g + 0.3 * Hash.Draw(hc, 0)) * step;
                    double life = ChildLifeMinS + ChildLifeSpanS * Hash.Draw(hc, 1);
                    double a0 = ut - birth;
                    double debris = AnvilDebrisMinS + AnvilDebrisSpanS * Hash.Draw(hc, 4);
                    if (a0 <= 0.0 || a0 >= life + debris) continue;
                    double tau = a0 - 0.25 * life;
                    double weight = DMath.SmoothStep(0.0, 0.25 * life, a0) * (1.0 - DMath.SmoothStep(life, life + debris, a0));
                    if (weight <= 0.0) continue;
                    double east = 0.0, north = 0.0;
                    long gg = g; int ii = i;
                    for (int k = 0; k < LineageDepth && gg >= 0; k++)
                    {
                        ulong hl = Hash.Of(hs, gg, ii, 3);
                        double dir = DMath.TwoPi * Hash.Draw(hl, 0), len = outflow * (0.6 + 0.4 * Hash.Draw(hl, 1));
                        east += len * DMath.Cos(dir); north += len * DMath.Sin(dir);
                        if (gg == 0) break;
                        int np = ChildCount(sy, hs, step, gg - 1);
                        if (np <= 0) break;
                        ii = (int)DMath.Floor(Hash.Draw(hl, 2) * np);
                        if (ii >= np) ii = np - 1;
                        gg--;
                    }
                    double envBirth = SystemEnvelope((birth - sy.T0S) / sy.LifeS);
                    double rc = 0.3 * D.CellLatticeM * (0.75 + 0.5 * Hash.Draw(hc, 2));
                    double w = fullW * sy.Strength * envBirth * (0.7 + 0.3 * Hash.Draw(hc, 3));
                    double ratio = tau > 0.0 && w > 0.0 && depthM > 0.0 ? 1.0 + (DMath.Sqrt(1.0 + w * tau / depthM) - 1.0) : 1.0;
                    double carried = tau > 0.0 ? shearRadS * tau : 0.0;
                    into.Add(new AnvilDisc
                    {
                        LatRad = latC + north / a,
                        LonRad = DMath.WrapPi(lonC + east / (a * DMath.Max(cosLat, 1e-3)) + carried),
                        RadiusM = rc * ratio,
                        Weight = weight
                    });
                    added++;
                }
            }
            return added;
        }

        // The births of bucket `bucket` in row j: per site of the row a system or none, with its frozen values
        private void BuildRowBirths(long bucket, long j, long key, RowBirths into)
        {
            Frame bf = birthFrame;
            if (bf == null) { bf = new Frame(); birthFrame = bf; }
            into.Owner = null;
            into.Count = 0;
            double ls = Body.ConvSystemRowDepths * Body.TropopauseM;
            double rowH = systemRowH;
            double bucketS = Body.ConvSystemBucketS;
            double bucketStartS = bucket * bucketS;
            double lifeMin = Body.ConvSystemLifeMinH * 3600.0, lifeSpan = (Body.ConvSystemLifeMaxH - Body.ConvSystemLifeMinH) * 3600.0;
            {
                double latC = (j + 0.5) * rowH;
                double latAbs = latC < 0 ? -latC : latC;
                double cosC = DMath.Cos(latC);
                long nj = (long)DMath.Floor(DMath.TwoPi * cosC / rowH);
                if (nj < 1) nj = 1;
                double dlon = DMath.TwoPi / nj;
                double steer = RowSteerMs(latAbs);
                for (long ci = 0; latAbs <= SystemLatMax && ci < nj; ci++)
                {
                    ulong hs = Hash.Of(Seed ^ 0x5157E3A7UL, j, ci, bucket);
                    double draw = Hash.Draw(hs, 0);
                    // (the presence is at most 1: a draw above the share cannot exist; saves the birth frame for most sites)
                    if (draw >= Body.ConvSystemShare) continue;
                    double t0 = bucketStartS + bucketS * Hash.Draw(hs, 2);
                    // the birth place: the site's centre in its row's co-moving frame, at the birth time in the body's longitude
                    double cLonL = -DMath.Pi + (ci + 0.5 + 0.7 * (Hash.Draw(hs, 3) - 0.5)) * dlon;
                    double cLat = latC + 0.7 * (Hash.Draw(hs, 4) - 0.5) * rowH;
                    double lon0 = DMath.WrapPi(cLonL + steer * t0 / (a * cosC));
                    if (!(bf.Owner == this && bf.Ut == t0)) FillFrame(bf, t0);
                    double oc0, moist0;
                    Grid.Lookup(cLat, lon0, out oc0, out moist0);
                    double belt0, sub0, itczM0;
                    BeltTerms(bf, cLat, lon0, cLat < 0 ? -cLat : cLat, DMath.Sin(cLat), DMath.Cos(cLat), moist0, out belt0, out sub0, out itczM0);
                    double pres = SystemPresence(belt0, itczM0);
                    double margin = Body.ConvSystemShare * pres - draw;
                    if (margin <= 0.0) continue;
                    var sy = new ConvectiveSystem
                    {
                        Row = j, Col = ci, Bucket = bucket,
                        T0S = t0, LatBirthRad = cLat, LonBirthRad = lon0, PresenceAtBirth = pres, Margin = margin,
                        LifeS = lifeMin + lifeSpan * Hash.Draw(hs, 1),
                        RadiusM = ls * (Body.ConvSystemRadiusMin + (Body.ConvSystemRadiusMax - Body.ConvSystemRadiusMin) * Hash.Draw(hs, 5)),
                        // the ellipse: aspect 1 to 1.8 at a hashed angle (a cluster is seldom round)
                        AxisRad = DMath.Pi * Hash.Draw(hs, 6), Aspect = 1.0 + 0.8 * Hash.Draw(hs, 7),
                        Strength = Body.ConvSystemAmp * (0.75 + 0.5 * Hash.Draw(hs, 8)) * DMath.SmoothStep(0.0, 0.1, margin),
                        LatRad = cLat, LonRad = lon0
                    };
                    into.Born = Grown(into.Born, into.Count + 1);
                    into.Entries = Grown(into.Entries, into.Count + 1);
                    into.Born[into.Count] = sy;
                    into.Entries[into.Count] = new SystemEntry
                    {
                        T0S = sy.T0S, LifeS = sy.LifeS, Lat = cLat, LonL = cLonL, Ca = DMath.Cos(sy.AxisRad), Sa = DMath.Sin(sy.AxisRad),
                        InvAlong = 1.0 / (sy.RadiusM * sy.Aspect), InvAcross = sy.Aspect / sy.RadiusM, Strength = sy.Strength
                    };
                    into.Count++;
                }
            }
            into.Key = key;
            into.Owner = this;
        }

        // The zonal steering wind of a row (m/s) at |latitude| latAbs (rad), from the body's table (the cells' and the systems' rows move with it)
        private double RowSteerMs(double latAbs)
        {
            double idx = latAbs * (180.0 / DMath.Pi) * 2.0;
            int i0t = (int)idx; if (i0t > 179) i0t = 179;
            double tt = idx - i0t;
            return D.SteerMs[i0t] * (1.0 - tt) + D.SteerMs[i0t + 1] * tt;
        }

        private double CellStrength(double lat, double lon, double ut, double pcell, bool sky, out double tower, out double phase, out double life, out double towerReach)
        {
            double lc = D.CellLatticeM;
            double rowH = lc / a;
            double bucketF = DMath.Floor(ut / CellHourBucketS);
            long j0 = (long)DMath.Floor(lat / rowH);
            bool stationary = Body.StationaryCells;
            double best = 0.0, bestTower = 0.0, bestPhase = 0.0, bestLife = 0.0, bestReach2 = 0.0;
            for (int dj = -1; dj <= 1; dj++)
            {
                long j = j0 + dj;
                double latC = (j + 0.5) * rowH;
                double latAbs = latC < 0 ? -latC : latC;
                if (latAbs > 1.40) continue;
                double cosC = DMath.Cos(latC);
                long nj = (long)DMath.Floor(DMath.TwoPi * cosC / rowH);
                if (nj < 1) nj = 1;
                double dlon = DMath.TwoPi / nj;
                // steering wind of the row from the table
                double idx = latAbs * (180.0 / DMath.Pi) * 2.0;
                int i0t = (int)idx; if (i0t > 179) i0t = 179;
                double tt = idx - i0t;
                double steer = D.SteerMs[i0t] * (1.0 - tt) + D.SteerMs[i0t + 1] * tt;
                double shift = DMath.WrapPi(steer * ut / (a * cosC));
                double lonL = DMath.WrapPi(lon - shift);
                double fi = DMath.Floor((lonL + DMath.Pi) / dlon);
                for (int di = -1; di <= 1; di++)
                {
                    long i = (long)fi + di;
                    long ci = ((i % nj) + nj) % nj;
                    // the bucket of the draw (round 5: this one and the one before; a cell of the bucket before has 1 to 3 hours of life and starts in its 3 hours)
                    for (int back = 0; back < (stationary ? 2 : 1); back++)
                    {
                        double bucketStartS = (bucketF - back) * CellHourBucketS;
                        ulong hc = Hash.Of(Seed ^ 0xC311C311UL, j, ci, (long)(bucketF - back));
                        double u1 = Hash.Draw(hc, 0);
                        double margin = pcell - u1;
                        if (margin <= 0.0) continue;
                        double dur = 3600.0 + 7200.0 * Hash.Draw(hc, 1);
                        double start = (stationary ? CellHourBucketS : CellHourBucketS - dur) * Hash.Draw(hc, 2);
                        double age = ut - (bucketStartS + start);
                        if (age <= 0.0 || age >= dur) continue;
                        double sa = DMath.Sin(DMath.Pi * age / dur);
                        double env = sa * sa;
                        double jx = (Hash.Draw(hc, 3) * 2.0 - 1.0) * 0.3, jy = (Hash.Draw(hc, 4) * 2.0 - 1.0) * 0.3;
                        double rad = 0.3 * lc * (0.75 + 0.5 * Hash.Draw(hc, 5));
                        double cLon = -DMath.Pi + (ci + 0.5 + jx) * dlon;
                        double cLat = latC + jy * rowH;
                        double dx = a * cosC * DMath.WrapPi(lonL - cLon);
                        double dy = a * (lat - cLat);
                        double r2 = (dx * dx + dy * dy) / (rad * rad);
                        if (r2 > 9.0) continue;
                        double ex = DMath.Exp(-r2), ramp = DMath.SmoothStep(0.0, 0.1, margin);
                        double c = env * ex * ramp;
                        if (c > best) { best = c; bestTower = Hash.Draw(hc, 6); bestPhase = age / dur; bestLife = dur; }
                        if (sky)
                        {
                            // B: the reach of the tallest tower over all cells here, sqrt(env) ex ramp (SkyColumn.CellStage), kept squared so the root is taken once (a maximum of
                            // continuous terms, so it does not jump where the strongest cell changes)
                            double er = ex * ramp, reach2 = env * er * er;
                            if (reach2 > bestReach2) bestReach2 = reach2;
                        }
                    }
                }
            }
            tower = bestTower; phase = bestPhase; life = bestLife; towerReach = sky && bestReach2 > 0.0 ? DMath.Sqrt(bestReach2) : 0.0;
            return best;
        }

        // The living convective cells of the whole body at a time (round 6): the lattice cells of CellStrength, one entry each, with their own centre, radius, strength and age. A pure function
        // of the seed, the body and the time (the same hash draws as the point version), so the list and the point samples describe the same cells. The strength is the cell's at its centre:
        // life envelope x the ramp of its margin x the factor of the energy term, with the presence taken at the centre (the point version takes it at the sample point; the two differ only
        // where the presence changes quickly over a cell's width). Cells weaker than minStrength are left out. Returns the number added to `into` (which is not cleared).
        // sky: also fill the cells' B fields (Energy01, TopShare, TopPhysM); without it they are 0 and the list costs what it did.
        public int Cells(double ut, List<ConvectiveCell> into, double minStrength = 0.0, bool sky = false)
        {
            if (!Body.CellsEnabled || into == null) return 0;
            double lc = D.CellLatticeM;
            double rowH = lc / a;
            double bucketF = DMath.Floor(ut / CellHourBucketS);
            bool stationary = Body.StationaryCells;
            int added = 0;
            long jMin = (long)DMath.Floor(-1.40 / rowH) - 1, jMax = (long)DMath.Floor(1.40 / rowH) + 1;
            for (long j = jMin; j <= jMax; j++)
            {
                double latC = (j + 0.5) * rowH;
                double latAbs = latC < 0 ? -latC : latC;
                if (latAbs > 1.40) continue;
                double cosC = DMath.Cos(latC);
                long nj = (long)DMath.Floor(DMath.TwoPi * cosC / rowH);
                if (nj < 1) nj = 1;
                double dlon = DMath.TwoPi / nj;
                double idx = latAbs * (180.0 / DMath.Pi) * 2.0;
                int i0t = (int)idx; if (i0t > 179) i0t = 179;
                double tt = idx - i0t;
                double steer = D.SteerMs[i0t] * (1.0 - tt) + D.SteerMs[i0t + 1] * tt;
                double shift = DMath.WrapPi(steer * ut / (a * cosC));
                for (long ci = 0; ci < nj; ci++)
                {
                    for (int back = 0; back < (stationary ? 2 : 1); back++)
                    {
                        double bucketStartS = (bucketF - back) * CellHourBucketS;
                        ulong hc = Hash.Of(Seed ^ 0xC311C311UL, j, ci, (long)(bucketF - back));
                        double u1 = Hash.Draw(hc, 0);
                        if (u1 >= 0.95) continue;
                        double dur = 3600.0 + 7200.0 * Hash.Draw(hc, 1);
                        double start = (stationary ? CellHourBucketS : CellHourBucketS - dur) * Hash.Draw(hc, 2);
                        double age = ut - (bucketStartS + start);
                        if (age <= 0.0 || age >= dur) continue;
                        double sa = DMath.Sin(DMath.Pi * age / dur);
                        double env = sa * sa;
                        double jx = (Hash.Draw(hc, 3) * 2.0 - 1.0) * 0.3, jy = (Hash.Draw(hc, 4) * 2.0 - 1.0) * 0.3;
                        double rad = 0.3 * lc * (0.75 + 0.5 * Hash.Draw(hc, 5));
                        double cLat = latC + jy * rowH;
                        double cLon = DMath.WrapPi(-DMath.Pi + (ci + 0.5 + jx) * dlon + shift);
                        Weather w;
                        Sample(cLat, cLon, 0.0, ut, out w, sky);
                        double margin = w.CellPresence - u1;
                        if (w.CellPresence <= 0.02 || margin <= 0.0) continue;
                        double strength = env * DMath.SmoothStep(0.0, 0.1, margin) * w.CellEnergyFactor;
                        if (!(strength > minStrength) || !(strength > 0.0)) continue;
                        double rain = strength > Body.CellRainThreshold ? ConvRateMmH * (strength - Body.CellRainThreshold) / (1.0 - Body.CellRainThreshold) * Body.PrecipBodyFactor : 0.0;
                        double topShare = 0.0;
                        if (sky)
                        {
                            SkyColumn column;
                            SkyColumn.Derive(Body, ref w, out column);
                            topShare = SkyColumn.CellTopShare(column.BaseShare, w.CellEnergy01, SkyColumn.CellStage(env));
                        }
                        into.Add(new ConvectiveCell
                        {
                            RainMmH = rain, RainLevel = Level01(rain),
                            LatRad = cLat, LonRad = cLon, RadiusM = rad, Strength = strength, Phase = age / dur, LifeS = dur, AgeS = age, Tower = Hash.Draw(hc, 6),
                            TopM = 0.35 * Body.TropopauseM + 0.65 * Body.TropopauseM * Hash.Draw(hc, 6), Presence = w.CellPresence, EnergyFactor = w.CellEnergyFactor,
                            Energy01 = sky ? w.CellEnergy01 : 0.0, TopShare = topShare, TopPhysM = topShare * Body.TropopauseM
                        });
                        added++;
                    }
                }
            }
            return added;
        }

        // ---- levels -------------------------------------------------------------------------------------------------------

        // The level scale 0..1 from the rate by the signed absolute bands (anchors 0.04, 0.2, 0.4, 0.6, 0.8 at the band edges, 1.0 at twice the last).
        public double Level01(double precipMmH)
        {
            double[] b = D.BandsMmH;
            if (precipMmH < b[0]) return 0.0;
            double[] lv = LevelAnchors;
            for (int i = 0; i < 4; i++)
                if (precipMmH < b[i + 1]) return lv[i] + (lv[i + 1] - lv[i]) * (precipMmH - b[i]) / (b[i + 1] - b[i]);
            double top = 2.0 * b[4];
            return precipMmH >= top ? 1.0 : 0.8 + 0.2 * (precipMmH - b[4]) / (top - b[4]);
        }

        public PrecipLevel LevelOf(double precipMmH, PrecipKind kind, double windMs)
        {
            double l = Level01(precipMmH);
            if (l < 0.04) return PrecipLevel.None;
            if (l < 0.2) return PrecipLevel.Flurries;
            if (l < 0.4) return PrecipLevel.Light;
            if (l < 0.6) return PrecipLevel.Moderate;
            if (l < 0.8 || kind != PrecipKind.Snow || windMs < 15.6) return PrecipLevel.Heavy;
            return PrecipLevel.Blizzard;
        }

        // A hash of the numeric result for the determinism tests.
        public static ulong HashOf(ref Weather w, ulong h)
        {
            h = Hash.Fold(h, w.TempK); h = Hash.Fold(h, w.PressureAnomPa); h = Hash.Fold(h, w.Humidity); h = Hash.Fold(h, w.CloudWater);
            h = Hash.Fold(h, w.PrecipMmH); h = Hash.Fold(h, w.WindEast); h = Hash.Fold(h, w.WindNorth); h = Hash.Fold(h, w.CellStrength);
            h = Hash.Fold(h, w.FrontKPer100Km); h = Hash.Fold(h, (double)(int)w.Type);
            return h;
        }
    }
}
