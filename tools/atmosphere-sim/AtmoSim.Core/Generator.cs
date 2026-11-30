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
        // The parts of CloudWater before its cap at 1.5: the humidity background (bg), the dynamic lift and fronts (stratiform, the low stratiform layer), the convective cells (0.7 x strength) plus the
        // trade-wind cumulus. CloudWater = min(1.5, sum).
        public double CloudBackground, CloudDynamic, CloudConvective;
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
        public const double CloudBgGain = 0.55, CloudBgOffset = 0.14, UpliftGain = 1.1, FrontGain = 0.7;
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
        }

        [ThreadStatic] private static Frame tl;

        private Frame GetFrame(double ut)
        {
            Frame f = tl;
            if (f == null) { f = new Frame(); tl = f; }
            if (f.Owner == this && f.Ut == ut) return f;
            f.Owner = this; f.Ut = ut; f.Ready0 = false; f.Ready1 = false;
            double eps = Body.ObliquityRad, y = Body.YearS;
            double x = DMath.TwoPi * DMath.Frac(ut / y);
            f.DLand = -eps * DMath.Cos(x);
            f.DSea = -eps * DMath.Cos(x - DMath.TwoPi * Body.SeaSeasonLagYearFraction);
            f.DLag = -eps * DMath.Cos(x - DMath.TwoPi * Body.CirculationLagYearFraction);
            f.SinDLand = DMath.Sin(f.DLand); f.CosDLand = DMath.Cos(f.DLand);
            double rate = Body.Omega - DMath.TwoPi / y;
            f.SunLon = DMath.WrapPi(-rate * ut);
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
            return f;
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

        private void SetupHemisphere(Frame f, int h)
        {
            int hs = h == 0 ? 1 : -1;
            int n = Body.WavesEnabled ? D.SlotsPerHemisphere : 0;
            double ut = f.Ut, y = Body.YearS;
            double lifeMin = Body.SystemLifeMinDays * 86400.0, lifeMax = Body.SystemLifeMaxDays * 86400.0;
            double r = D.SystemRadiusM;
            for (int j = 0; j < MaxSlots; j++)
            {
                int idx = h * MaxSlots + j;
                f.Slots[idx].Valid = false;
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

        // Positions of the active wave systems of one hemisphere at a time (for the tracker tests and the sheets).
        public int ActiveSystems(int hemi, double ut, double[] latLonAmp)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            int c = 0;
            for (int j = 0; j < MaxSlots; j++)
            {
                Slot s = f.Slots[hemi * MaxSlots + j];
                if (!s.Valid) continue;
                if (latLonAmp != null && 3 * c + 2 < latLonAmp.Length) { latLonAmp[3 * c] = s.LatC; latLonAmp[3 * c + 1] = s.LonC; latLonAmp[3 * c + 2] = s.Amp; }
                c++;
            }
            return c;
        }

        // Diagnostic: centre, amplitude, maturity (0 when the structure is off), spiral radius and the angle of the front from the meridian (degrees, positive = trailing equatorward and
        // westward) of one slot at a time; false when the slot has no active generation.
        public bool SystemInfo(int hemi, int slot, double ut, out double latRad, out double lonRad, out double ampPa, out double maturity, out double rspKm, out double frontAngleDeg)
        {
            Frame f = GetFrame(ut);
            if (hemi == 0 ? !f.Ready0 : !f.Ready1) SetupHemisphere(f, hemi);
            Slot s = f.Slots[hemi * MaxSlots + slot];
            latRad = s.LatC; lonRad = s.LonC; ampPa = s.Amp; maturity = s.Mature ? 1.0 : 0.0; rspKm = s.Rsp / 1000.0;
            double hs = hemi == 0 ? 1.0 : -1.0;
            frontAngleDeg = s.Valid ? DMath.Atan(-s.TiltT * hs) * 180.0 / DMath.Pi : 0.0;
            return s.Valid;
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
            Slot s = f.Slots[hemi * MaxSlots + slot];
            return s.Valid ? s.Amp : 0.0;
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
            int baseIdx = h * MaxSlots;
            for (int j = 0; j < MaxSlots; j++)
            {
                ref Slot s = ref f.Slots[baseIdx + j]; // a reference, not a copy of the 300-byte struct (output-preserving)
                if (!s.Valid) continue;
                double y = a * (latRad - s.LatC);
                if (s.R2)
                {
                    // Round 2 generation: asymmetric envelope (short poleward head, long equatorward tail), the phase q = K (x + Tilt y - Cv ypos^2 / 2) bends the poleward
                    // part of the front toward east (comma / occlusion); the gradient of q follows from the same expression
                    double yh = hs * y;
                    if (yh > 3.0 * s.Ly || yh < -3.0 * s.LyE) continue;
                    double xr = a * s.CosLatC * DMath.WrapPi(lonRad - s.LonC);
                    if (s.Mature) MatureTerm(ref s, xr, yh, ref spiral, ref drySlot);
                    double invLy = yh > 0.0 ? s.InvLy2 : s.InvLyE2, invLyT = yh > 0.0 ? s.InvLyT2 : s.InvLyTE2;
                    double eyr = y * y * invLy, eyTr = y * y * invLyT;
                    double sumEr = 0.0, sumExr = 0.0, sumTr = 0.0;
                    int imLo = s.Circ > 0.0 ? -1 : 0, imHi = s.Circ > 0.0 ? 1 : 0;
                    for (int im = imLo; im <= imHi; im++)
                    {
                        double xi = xr + im * s.Circ, xx = xi * xi;
                        double rr2 = xx * s.InvLx2;
                        if (rr2 < 9.0) { double e1 = DMath.Exp(-(rr2 + eyr)); sumEr += e1; sumExr += e1 * xi; }
                        double rr2T = xx * s.InvLxT2;
                        if (rr2T < 9.0) sumTr += DMath.Exp(-(rr2T + eyTr));
                    }
                    if (sumEr == 0.0 && sumTr == 0.0) continue;
                    // the curl displaces the poleward part of the front eastward by Cv ly u^2 / (1 + u^2), u = ypos / ly: bounded, with a slope of at most 0.65 Cv
                    double ypos = yh > 0.0 ? yh : 0.0;
                    double uc = ypos / s.Ly, uc2 = uc * uc, dn = 1.0 + uc2;
                    double qr = s.K * (xr + s.Tilt * y - s.Cv * s.Ly * uc2 / dn);
                    double qy = s.K * (s.Tilt - hs * s.Cv * 2.0 * uc / (dn * dn));
                    double gn = DMath.Sqrt(s.K * s.K + qy * qy);
                    double sqr = DMath.Sin(qr), cqr = DMath.Cos(qr);
                    double aeR = s.Amp * sumEr;
                    p -= aeR * cqr;
                    if (s.SepT)
                    {
                        // beyond 3.7 envelope lengths (sumTr below 1e-3) the front is below 5e-3 K: its sine, cosine and tangent are not evaluated
                        if (sumTr > 1e-3)
                        {
                        // Round 3: the front has its own phase with the tilt TiltT (same curl); the pressure wave above keeps its own
                        double qT = s.KT * (xr + s.TiltT * y - s.Cv * s.Ly * uc2 / dn);
                        double qyT = s.KT * (s.TiltT - hs * s.Cv * 2.0 * uc / (dn * dn));
                        double gnT = DMath.Sqrt(s.KT * s.KT + qyT * qyT);
                        double sqT = DMath.Sin(qT), cqT = DMath.Cos(qT);
                        double thT = DMath.TanhFast(FrontSharp * sqT);
                        tAnom += s.Bk * sumTr * thT;
                        fr += s.Bk * sumTr * FrontSharp * (1.0 - thT * thT) * DMath.Abs(cqT) * gnT;
                        if (sky) FrontTerm(s.Bk * sumTr, qT, ref fWarm, ref fCold, ref fSurf, ref fAmp);
                        }
                    }
                    else
                    {
                        double thr = DMath.TanhFast(FrontSharp * sqr);
                        tAnom += s.Bk * sumTr * thr;
                        fr += s.Bk * sumTr * FrontSharp * (1.0 - thr * thr) * DMath.Abs(cqr) * gn;
                        if (sky) FrontTerm(s.Bk * sumTr, qr, ref fWarm, ref fCold, ref fSurf, ref fAmp);
                    }
                    dpdx += s.Amp * (2.0 * s.InvLx2 * sumExr * cqr + sumEr * s.K * sqr);
                    dpdy += aeR * (2.0 * y * invLy * cqr + qy * sqr);
                    continue;
                }
                if (y > 3.0 * s.Ly || y < -3.0 * s.Ly) continue;
                double x = a * s.CosLatC * DMath.WrapPi(lonRad - s.LonC);
                if (s.Circ > 0.0)
                {
                    // periodic system (L10): the envelopes are summed over the images x, x - C, x + C; the wave is periodic because K C is a multiple of 2 pi
                    double ey = y * y * s.InvLy2, eyT = y * y * s.InvLyT2, sumE = 0.0, sumEx = 0.0, sumT = 0.0;
                    for (int im = -1; im <= 1; im++)
                    {
                        double xi = x + im * s.Circ, xx = xi * xi;
                        double r2 = xx * s.InvLx2;
                        if (r2 < 9.0) { double e1 = DMath.Exp(-(r2 + ey)); sumE += e1; sumEx += e1 * xi; }
                        double r2T = xx * s.InvLxT2;
                        if (r2T < 9.0) sumT += DMath.Exp(-(r2T + eyT));
                    }
                    if (sumE == 0.0 && sumT == 0.0) continue;
                    double qp = s.K * (x + s.Tilt * y);
                    double sqp = DMath.Sin(qp), cqp = DMath.Cos(qp);
                    double aeP = s.Amp * sumE;
                    p -= aeP * cqp;
                    double thp = DMath.TanhFast(FrontSharp * sqp);
                    tAnom += s.Bk * sumT * thp;
                    fr += s.Bk * sumT * FrontSharp * s.K * (1.0 - thp * thp) * DMath.Abs(cqp) * TiltNorm;
                    if (sky) FrontTerm(s.Bk * sumT, qp, ref fWarm, ref fCold, ref fSurf, ref fAmp);
                    dpdx += s.Amp * (2.0 * s.InvLx2 * sumEx * cqp + sumE * s.K * sqp);
                    dpdy += aeP * (2.0 * y * s.InvLy2 * cqp + s.K * s.Tilt * sqp);
                    continue;
                }
                if (x > 3.0 * s.Lx || x < -3.0 * s.Lx) continue;
                double ex = DMath.Exp(-(x * x * s.InvLx2 + y * y * s.InvLy2));
                double q = s.K * (x + s.Tilt * y);
                double sq = DMath.Sin(q), cq = DMath.Cos(q);
                double ae = s.Amp * ex;
                p -= ae * cq;
                double th = DMath.TanhFast(FrontSharp * sq);
                double exT = DMath.Exp(-(x * x * s.InvLxT2 + y * y * s.InvLyT2));
                tAnom += s.Bk * exT * th;
                fr += s.Bk * exT * FrontSharp * s.K * (1.0 - th * th) * DMath.Abs(cq) * TiltNorm;
                if (sky) FrontTerm(s.Bk * exT, q, ref fWarm, ref fCold, ref fSurf, ref fAmp);
                dpdx += ae * (2.0 * x * s.InvLx2 * cq + s.K * sq);
                dpdy += ae * (2.0 * y * s.InvLy2 * cq + s.K * s.Tilt * sq);
            }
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
            double beltLat = latRad - f.ItczLat;
            double beltW2 = 0.04, subOff = 0.0, subW2 = 0.0256;
            bool r2itcz = Body.Round2Itcz;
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
            double belt = DMath.Exp(-(beltLat * beltLat) / beltW2);
            double sub;
            {
                double e1 = (D.Cells >= 2 ? D.Edge1 : 0.55) + subOff;
                sub = DMath.Exp(-((la - e1) * (la - e1)) / subW2);
            }
            if (ssw > 0.001)
            {
                double cosAng = DMath.Clamp(sinLat * sinDs + cosLat * cosDs * cosDl, -1.0, 1.0);
                double ang = DMath.Acos(cosAng);
                double beltSs = DMath.Exp(-(ang * ang) / 0.92);
                belt = belt * (1.0 - ssw) + beltSs * ssw;
                sub *= (1.0 - ssw);
            }
            // Hrel: the relative-humidity proxy from the moisture source (lift brings air to saturation at any temperature);
            // the amount of water follows the temperature through h_T. humidity = h_T Hrel feeds the instability, dust and the profile;
            // the cloud and the stratiform rain are driven by hLift = Hrel (floor + (1 - floor) h_T) (floor 0 = the signed H).
            // the waves of the ITCZ modulate its lift and (partly) its moisture, so the belt has structure along its length
            double itczM = 1.0;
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
            double beltMoist = r2itcz ? 0.2 + 0.8 * itczM : 0.5 + 0.5 * itczM;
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
            double uplift = DMath.Min(1.4, 0.85 * lowP + 0.5 * frontN + itczU);
            double bg = DMath.Clamp(hLift * CloudBgGain - CloudBgOffset, 0.0, 1.0);
            double xdyn = hLift * (UpliftGain * uplift + Body.FrontCloudGain * frontN);
            if (spiral > 0.0 || drySlot > 0.0)
            {
                // mature systems (round 3): the cloud spiral adds to the lift, the dry slot removes cloud and rain (the sky stays clear where the dry air descends)
                if (spiral > 1.0) spiral = 1.0;
                xdyn += hLift * UpliftGain * spiral;
                double dry = 1.0 - (drySlot > 0.95 ? 0.95 : drySlot);
                xdyn *= dry; bg *= dry;
            }

            // convective cells
            double warm = tAnom > 0.0 ? DMath.Min(1.0, tAnom / D.FrontAmpK) : 0.0;
            double solar = sunSin > 0.0 ? sunSin * (1.0 - 0.6 * moist) : 0.0;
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
            double pcell = Body.CellsEnabled ? DMath.Clamp(cellFront + cellBuoyancy + cellConvergence, 0.0, 0.95) : 0.0;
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
                if (sky)
                {
                    // B: the energy as a share of a full cell, and the share of the base-to-tropopause depth the tallest tower reaches here (SkyColumn)
                    cellEnergy01 = Body.CellEnergyFull > 0.0 ? DMath.Clamp(energy / Body.CellEnergyFull, 0.0, 1.0) : (energy > 0.0 ? 1.0 : 0.0);
                    cellReach = cellEnergy01 * towerReach;
                }
            }

            double cw = bg + xdyn + 0.7 * cs;
            // B: the trade-wind cumulus water added below (a cumuliform cloud)
            double cuAdded = 0.0;
            if (r2itcz && Body.FairWeatherCloud > 0.0)
            {
                // trade-wind cumulus: a patchy field (value noise on a lattice of about 8 degrees, drifting west with the trades) that is strongest in the subtropical dry zone and
                // over moist surfaces; it adds cloud where the lift terms leave the sky clear, so the dry zone is a field of patches and not a clear line
                double amp = Body.FairWeatherCloud * (0.35 + 0.65 * sub) * ha * (1.0 - DMath.SmoothStep(0.75, 1.15, la));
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
            if (cw > 1.5) cw = 1.5;
            double pStrat;
            // R7: how far the lift has saturated the column (0 below the saturation, 1 one RainSoftness above it): the deck is closed there (the cover below).
            double deckSat = 0.0, rainSheet = 0.0;
            if (Body.RainFromRainCloud)
            {
                // R7 (rain follows the rain clouds): no stratiform rain below the lift that saturates the column (the sky column's LiftSat01 reaches 1 at StratThreshold + RainSoftness:
                // from there the levels above the mixed layer hold a deck). Above it the rate rises smoothly over one RainSoftness to the line the rounds before had, so the cores of the
                // systems rain as they did and the skirt of drizzle under thin cloud is gone. The convergence belt's extra strengthens rain that falls; it starts none.
                double sw = Body.RainSoftness;
                double zc = xdyn - (Body.StratThreshold + sw);
                pStrat = 0.0;
                // the rain bands inside the rain cloud: a lattice RainGapCells rain cells wide, drifting with the rain cells; below the dry share no rain falls. It is read where rain
                // can fall and, for the sky column, one RainSoftness before that (the low sheet's rim).
                double dryS = Body.RainCellDryShare, dryE = Body.RainCellDryEdge, ng = 1.0;
                bool gaps = dryS > 0.0 && (zc > 0.0 || (sky && zc > -sw));
                if (gaps) ng = LatticeNoise(latRad, DMath.WrapPi(lonRad - D.RainDriftMs * ut / (a * 0.7)), D.RainCellRad * Body.RainGapCells, Seed ^ 0x7D3A91C5E4B20F6DUL);
                if (zc > 0.0)
                {
                    deckSat = DMath.SmoothStep(0.0, sw, zc);
                    pStrat = StratRateMmH * (zc + sw + hLift * UpliftGain * itczRainExtra) * deckSat;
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
                // the low sheet under the rain (SkyColumn): 1 where the first drop can fall (the lift at the saturation and the lattice at the rain's onset), 0 one RainSoftness and
                // two dry edges before it
                if (sky && zc > -sw) rainSheet = DMath.SmoothStep(-sw, 0.0, zc) * (dryS > 0.0 ? DMath.SmoothStep(dryS - 3.0 * dryE, dryS - dryE, ng) : 1.0);
            }
            else if (Body.Round2Rain)
            {
                // soft onset: softplus of the driver above the threshold (a skirt of drizzle instead of an edge), then rain cells inside the rain area
                // (quadratic onset over 2 sw, exactly zero below it, so dry places stay dry and the rate is continuous with a continuous slope)
                double z = xdyn + hLift * UpliftGain * itczRainExtra - Body.StratThreshold, sw = Body.RainSoftness;
                pStrat = z <= -sw ? 0.0 : (z >= sw ? StratRateMmH * z : StratRateMmH * (z + sw) * (z + sw) / (4.0 * sw));
                if (pStrat > 0.001 && Body.RainCellAmp > 0.0)
                {
                    // rigid eastward drift with the storm track (jet speed at 45 degrees latitude), see the trade-wind cumulus above
                    double nr = LatticeNoise(latRad, DMath.WrapPi(lonRad - D.RainDriftMs * ut / (a * 0.7)), D.RainCellRad, Seed ^ 0x2A1C0E11UL);
                    pStrat *= 1.0 + Body.RainCellAmp * (2.0 * nr - 1.0);
                }
            }
            else pStrat = xdyn > Body.StratThreshold ? StratRateMmH * (xdyn - Body.StratThreshold) : 0.0;
            double pConv = cs > Body.CellRainThreshold ? ConvRateMmH * (cs - Body.CellRainThreshold) / (1.0 - Body.CellRainThreshold) : 0.0;
            // F1-D8: the dry slot's clear share of the cover (applied to the cover below). The rain stops where the slot opens the deck below half (rain falls only from a rain cloud,
            // R7a; MapSkyRainTests counts a cover of half as the rain cloud): before the precipitation's kinds and levels are made from it.
            double slotClear = Body.DrySlotClearsCover && drySlot > 0.0 ? 1.0 - (drySlot > 0.95 ? 0.95 : drySlot) : 1.0;
            if (slotClear < 1.0)
            {
                double rainKeep = DMath.SmoothStep(0.5, 1.0, slotClear);
                pStrat *= rainKeep;
                pConv *= rainKeep;
            }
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
            double hour = cosLat * cosDs * DMath.Cos(dLon - 0.5);
            double tSurfFinal = tSurf + diurnalAmp * hour;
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

            w.TempK = tAir; w.TempMeanK = tSurf - DMath.Min(Body.LapseKPerM * (alt < htrop ? alt : htrop), 0.4 * tSurf); w.SurfaceTempK = tSurfFinal; w.PressureAnomPa = p; w.Humidity = humidity; w.Uplift = uplift;
            w.FrontKPer100Km = frontK100; w.Instability = inst; w.CloudWater = cw;
            w.Coverage = 1.0 - DMath.Exp(-3.0 * cw);
            // R7: a column the lift has saturated through its depth is overcast (the cover law of the cloud water alone gave 0.3 to 0.6 there: a rain cloud with gaps to the
            // ground): the cover rises to 1 with the saturation, so the saturated bands of a system are closed decks and the rain falls from a closed sky.
            // EXPERIMENT D8 (11-29 23:xx): the deck closes over a wider ramp than the rain starts (two softnesses below the saturation up to one above it), so a shield's
            // rim spans texels and is no step of one texel (the lift in cold air is steep once the temperature no longer damps it)
            double deckCover = Body.RainFromRainCloud ? DMath.SmoothStep(-2.0 * Body.RainSoftness, Body.RainSoftness, xdyn - (Body.StratThreshold + Body.RainSoftness)) : deckSat;
            if (deckCover > 0.0) w.Coverage += (1.0 - w.Coverage) * deckCover;
            // F1-D8: the dry slot is descending dry air and clear whatever the humidity was: it takes the cover itself (the water's share above, xdyn and bg times dry, left the cover
            // law 1 - exp(-3 water) saturated once the cloud's presence no longer follows the temperature: 6 of 8 mature systems had no slot, AMatureSystemHasSpiralArmsAndADrySlot).
            if (slotClear < 1.0) w.Coverage *= slotClear;
            w.PrecipMmH = precip; w.ConvectiveShare = precip > 0.0 ? pConv * Body.PrecipBodyFactor / precip : 0.0;
            w.LayerBaseM = zb; w.LayerThicknessM = th2; w.LayerAmount = bg + xdyn; w.CellTopM = top;
            // R7: the column's stratiform layer closes with the cover (its own cover is 1 - exp(-3 amount), LayerCoupling): its amount rises to the cloud water's cap with the
            // saturation, so the layer maps read by height (EVE's layers under the cloud source Eve or Both, the own pass in a round without the map sky, the alto maps) show
            // the closed deck the field's cover shows.
            if (deckCover > 0.0 && w.LayerAmount < 1.5) w.LayerAmount += (1.5 - w.LayerAmount) * deckCover;
            w.Density3D = 0.0;
            w.WindEast = windE; w.WindNorth = windN; w.WindSpeed = wind; w.GustFactor = gust;
            w.CellPhase = cs > 0.0 ? cellPhase : 0.0; w.CellLifeS = cs > 0.0 ? cellLife : 0.0; w.HeightScale = D.HeightScale; w.CellUpdraftMs = CellUpdraftMs;
            w.CellPresence = pcell; w.CellEnergyFactor = cellFactor;
            w.CellStrength = cs; w.Dust = dust; w.SnowFrac = fs; w.SleetFrac = fl; w.RainFrac = fRain; w.OceanFraction = oc;
            w.Type = kind;

            // B (the new sky): the raw inputs of SkyColumn.Derive, only when asked for (sky); otherwise zero, and the sample costs what it did.
            if (sky)
            {
                double fn = D.FrontAmpK > 0.0 ? eqw / D.FrontAmpK : 0.0;
                w.WarmFront01 = DMath.Min(1.0, fWarm * fn);
                w.ColdFront01 = DMath.Min(1.0, fCold * fn);
                w.FrontAmp01 = DMath.Min(1.0, fAmp * fn);
                w.FrontSurfaceShare = fAmp > 0.0 ? fSurf / fAmp : 0.0;
                double highP = p > 0.0 ? DMath.Min(1.0, p / aref) : 0.0;
                double desc = highP > sub ? highP : sub;
                if (drySlot > desc) desc = drySlot;
                w.Descent01 = desc > 1.0 ? 1.0 : desc;
                // the forcing of the mixed layer's top: the sea's steady supply by the sea share, over land the day's peak insolation (the sine of the noon sun), not the hour:
                // the inversion a convective day leaves stays as the cap of the residual layer through the night (over land the daytime layer is never in a steady state,
                // Bretherton lecture 16); the hour of the day enters the cumulus through the instability. The sea share is the field's regional one (moist, 30 degrees of arc), as
                // for the land-sea contrast of the temperature: the point's own share (oc) put a step of half the layer's depth at every coast.
                double noon = sinLat * sinDs + cosLat * cosDs;
                w.Heating01 = moist + (1.0 - moist) * (noon > 0.0 ? noon : 0.0);
                double satDen = Body.StratThreshold + Body.RainSoftness;
                w.LiftSat01 = satDen > 0.0 ? DMath.Clamp(xdyn / satDen, 0.0, 1.0) : (xdyn > 0.0 ? 1.0 : 0.0);
                w.MoistureIndex = ha * hb * hc;
                w.MoistureSource = ha;
                w.CellEnergy01 = cellEnergy01;
                w.CellReach01 = cellReach;
                w.RainSheet01 = rainSheet;
                w.CloudBackground = bg;
                w.CloudDynamic = xdyn;
                w.CloudConvective = 0.7 * cs + cuAdded;
            }
            else
            {
                w.WarmFront01 = 0.0; w.ColdFront01 = 0.0; w.FrontAmp01 = 0.0; w.FrontSurfaceShare = 0.0;
                w.RainSheet01 = 0.0;
                w.Descent01 = 0.0; w.Heating01 = 0.0; w.LiftSat01 = 0.0;w.MoistureIndex = 0.0; w.MoistureSource = 0.0; w.CellEnergy01 = 0.0; w.CellReach01 = 0.0;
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

        // The updraft of a full-strength cell of this body in m/s: sqrt(B g H) times the body's multiplier (BodyParams.CellBuoyancyNumber, CellUpdraftScale), made once with the generator.
        public readonly double CellUpdraftMs;

        // Strongest cell influence at a point from the lattice cells around it (3 rows x 3 columns in the frame drifting with
        // the steering wind of the row). Cells live 1-3 hours and have a sin^2 life envelope. Round 5 (StationaryCells): a lattice cell of a 3-hour bucket is born at any time of
        // the bucket and may live on into the next one, so the cells of the bucket before are looked at too; the number of living cells is the same at every time. Round 4: the
        // cell lives wholly inside its bucket (born in the first part, so that it dies before the bucket ends), and no cell is alive at the edges of a bucket.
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
