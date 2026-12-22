using System;
using AtmoSim.Core;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;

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

    // THE PER-BODY SKELETON RECORD (PRE-P18 step 1; P2-v4 3, I6): the scale sheet, the body's facts, the seed and P11's L0 raster, plus the
    // values derived from them, and the dynamics reference table (D-MOD-1 G1: every reference value the skeleton reads comes from Ref).
    // IMMUTABLE after construction (no statics, no ThreadStatic, no lazy cache): every reader on every thread sees the same values. The
    // terrain raster's arrays are copied, so a later change of the raster object does not reach the skeleton.
    internal sealed class SkeletonBody
    {
        internal readonly ScaleSheet Sheet;
        // the body's dynamics reference table (D-MOD-1 G1; DynamicsReferenceTable.For(Sheet.Reference))
        internal readonly DynamicsReferenceTable Ref;
        // the body's I6 generator record (D-MOD-1 G2: the A3 column); null on the skeleton-only path (the RDF and the regime refuse it)
        internal readonly BodyWeather Weather;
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
        internal readonly ClimateTable Climate;

        // derived (body units)
        internal readonly double Sh, Sv, St;
        // G6: the body's weather time lattice (snapshot packs, rasters, keyframes, classes) in reference-equivalent time
        internal readonly TimeBase.WeatherLattice Lattice;
        // the minimum feature width (PRE-P18 C6): three texels of the grid level that carries the skeleton, grid L0 256^2 per face; its
        // largest equal-angle step (face centre) is (pi / 2) / 256 x R: 3.68 km on Kerbin, so 11.0 km (old: three texels of the 512 x 256
        // map, 22 km).
        // D-GF-39 (12-20): THE SKELETON'S OWN TEXEL. The skeleton's lengths (this width and the orographic slope's difference step,
        // Skeleton.Sample / RdfSkeleton.cginc / I1Regime.cginc via RdfPack c[8]) stay on the calibrated 256 grid (SkeletonGridN) when grid L0
        // goes to 512 (D-GF-33): a resolution switch is no physics change. Measured: the 512 slope step moved the cell balance to its fold
        // bound (240 UTs: guard acted 4 times, smallest coefficient -0.01320 vs fold -0.01333; with the 256 step: 0 times).
        internal readonly double MinWidthM;
        internal const int SkeletonGridN = 256;
        internal readonly double SkeletonTexelM;
        // the real grid-L0 texel (the RDF step tolerance, the regime's texels)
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
        // THE CLIMATOLOGICAL WIND at the four I1 heights (D-GF-123): the reference's sourced zonal mean on the body's column, minus the systems'
        // climatological mean (D-GF-134; ClimateWindRows, SystemMean)
        internal readonly ClimateWindRows Wind;
        // the systems' climatological mean the rows remove (computed at construction unless given: SystemMeanStore)
        internal readonly SystemMean SystemsMean;

        // THE STORM-TRACK PATTERN SPEED (reference m/s; GENERATOR-DESIGN 5.1 (E'), section 8 item 1 "the steering pattern speed from the table's
        // level-2 westerly"): the climatological east wind at the steering level DynamicsReferenceTable.StormSteerLevel (wind level 2, 3 km
        // reference, ~700 hPa) at the annual jet latitude. Kerbin: the NCEP 700 hPa zonal mean near its maximum, ~11.4 m/s (was 19 from the
        // [CLAUDE] level factors before D-GF-123).
        internal double StormSteerE
        {
            get
            {
                double e, p;
                Wind.AtSourced(DynamicsReferenceTable.StormSteerLevel, Ref.JetLatDeg, Ref.JetLatDeg, Ref.JetLatDeg, out e, out p);
                return e;
            }
        }

        internal SkeletonBody(ScaleSheet sheet, double radiusM, double obliquityRad, double yearS, ulong seed, TerrainRaster raster = null,
            bool oceanWithoutRaster = true, BodyWeather weather = null, SystemMean systemMean = null)
        {
            if (sheet == null) throw new ArgumentNullException("sheet");
            if (!(radiusM > 0.0)) throw new ArgumentOutOfRangeException("radiusM");
            if (!(yearS > 0.0)) throw new ArgumentOutOfRangeException("yearS");
            // Mars / Jupiter: no table yet, refused by name (P2 WP13)
            Ref = DynamicsReferenceTable.For(sheet.Reference);
            // G3: a body the generator refuses (no table for its composition yet) never gets a skeleton for the RDF / regime
            if (weather != null && weather.Refusal != null) throw new NotSupportedException("the generator refuses this body: " + weather.Refusal);
            Weather = weather;
            Climate = weather == null ? ClimateTable.Reference : new ClimateTable(() => new DeepClimate(this));
            Sheet = sheet;
            RadiusM = radiusM;
            ObliquityRad = obliquityRad;
            YearS = yearS;
            Seed = seed;
            OceanWithoutRaster = oceanWithoutRaster;
            Sh = sheet.Sh;
            Sv = sheet.Sv;
            St = sheet.St;
            Lattice = new TimeBase.WeatherLattice(St);
            SpeedFactor = St / Sh;
            WFactor = St / Sv;
            GridL0TexelM = 0.5 * Math.PI / L0Cube.N * radiusM;
            SkeletonTexelM = 0.5 * Math.PI / SkeletonGridN * radiusM;
            MinWidthM = 3.0 * SkeletonTexelM;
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
            for (int k = 0; k < 3; k++) WHeightsM[k] = Ref.WHeightRefM(k) / Sv;
            Wind = new ClimateWindRows(Ref, weather == null ? null : weather.Column);
            HighLongitudes = BuildHighLongitudes();
            Dsst = BuildEastBasinDsst(this);
            DsstPacked = PackHalves(Dsst);
            // THE SYSTEMS' MEAN (D-GF-134): last, because the catalogue reads the finished body (its steering reads the SOURCED rows only)
            SystemsMean = systemMean ?? SystemMean.Compute(this, new SkeletonCatalogue(this, SystemMean.CanonicalBodyIndex));
            Wind = Wind.WithSystemMean(SystemsMean);
        }

        // THE EAST-BASIN SEA-SURFACE TEMPERATURE ANOMALY (GEN-1 item 3; GENERATOR-DESIGN rev 3 5.3 medium, checks F12 / R8): per grid-L0
        // texel (L0Cube order, K; 0 on land and outside the band; null without a raster), built here at construction (the game builds the
        // body on a pool thread, S0FieldHost.PrepareGenerator). The cold coastal upwelling seas west of the continents in the subtropics:
        // dSST = -DsstAmpK exp(-d_E / DsstOffDeg) g(|lat|), d_E the distance (longitude degrees) east along the parallel to the next land,
        // 0 where no land lies within DsstSpanDeg. g is a smooth band tied to the body's own subtropical-high latitude phi_H
        // (Belts.HighLatitude at declination 0, D-P21D-6 / D-BODY-1): 0 at phi_H - DsstLoDeg, 1 at phi_H - DsstPeakDeg, 0 at phi_H +
        // DsstHiDeg (Earth reference phi_H 30: 10 / 22.5 / 35 deg). [CLAUDE: A 4 K, L_off 9 deg, the band; exit: an OISST zonal-anomaly fit.]
        // The regime reads it ONLY in the column's fading anomaly term (RegimeDiagnosis.Diagnose: tAnom + dSST, ColumnT fades it to 0 at
        // RegimeReference.AnomTopE), so T700 stays and EIS rises by ~-dSST (R8 a; a column-wide offset would leave EIS unchanged).
        internal readonly float[] Dsst;
        // the GPU's copy (3.1 MB at grid L0 512): two halves per uint, texel 2k in the low 16 bits, 2k + 1 in the high (RdfSkeleton.cginc
        // RdfCubeRead f16tof32); Dsst holds exactly these half values, so the CPU and GPU read the same field; null without a raster
        internal readonly uint[] DsstPacked;

        // IEEE 754 binary16 for the anomaly's range (|v| <= 65504): round to nearest even; |v| below the smallest normal half (6.1e-5) -> 0
        internal static ushort FloatToHalf(float v)
        {
            if (!(Math.Abs(v) >= 6.103515625e-05f)) return 0;
            uint b = BitConverter.ToUInt32(BitConverter.GetBytes(Math.Max(-65504f, Math.Min(65504f, v))), 0);
            uint sign = (b >> 16) & 0x8000u;
            int exp = (int)((b >> 23) & 0xffu) - 127 + 15;
            uint mant = b & 0x7fffffu, m = mant >> 13, rest = mant & 0x1fffu;
            if (rest > 0x1000u || (rest == 0x1000u && (m & 1u) != 0u))
            {
                m++;
                if (m == 0x400u)
                {
                    m = 0u;
                    exp++;
                }
            }
            return (ushort)(sign | ((uint)exp << 10) | m);
        }

        internal static float HalfToFloat(ushort h)
        {
            uint exp = (uint)(h >> 10) & 0x1fu, mant = (uint)h & 0x3ffu, sign = (uint)(h & 0x8000) << 16;
            if (exp == 0u) return 0f;
            uint b = sign | ((exp - 15u + 127u) << 23) | (mant << 13);
            return BitConverter.ToSingle(BitConverter.GetBytes(b), 0);
        }

        internal static uint[] PackHalves(float[] v)
        {
            if (v == null) return null;
            var p = new uint[(v.Length + 1) / 2];
            for (int i = 0; i < v.Length; i++) p[i >> 1] |= (uint)FloatToHalf(v[i]) << (16 * (i & 1));
            return p;
        }
        internal const double DsstAmpK = 4.0, DsstOffDeg = 9.0, DsstSpanDeg = 25.0, DsstLoDeg = 20.0, DsstPeakDeg = 7.5, DsstHiDeg = 5.0;
        // the parallel's sampling step (deg) of the land scan; the texels read the scan's grid bilinearly
        internal const double DsstStepDeg = 0.25;

        // the anomaly's band weight g at an absolute latitude (deg) for the subtropical-high latitude phiHDeg
        internal static double DsstBand(double absLatDeg, double phiHDeg)
        {
            double lo = phiHDeg - DsstLoDeg, pk = phiHDeg - DsstPeakDeg, hi = phiHDeg + DsstHiDeg;
            if (absLatDeg <= lo || absLatDeg >= hi) return 0.0;
            double t = absLatDeg < pk ? (absLatDeg - lo) / (pk - lo) : (hi - absLatDeg) / (hi - pk);
            return t * t * (3.0 - 2.0 * t);
        }

        // the anomaly (K) at a place: the raster's bilinear read; 0 without a raster
        internal double DsstAt(double latRad, double lonRad)
        {
            if (Dsst == null) return 0.0;
            return L0CubeSampler.Bilinear(Dsst, latRad / SkeletonUnits.Deg, lonRad / SkeletonUnits.Deg);
        }

        // the raster: per hemisphere a scan grid of the band's parallels at DsstStepDeg (rows) x DsstStepDeg (longitudes), the distance east
        // to the next land by one backward sweep per row over the row taken twice (wrap); on land nodes the value of d_E = 0 (so a coastal
        // water texel reads the coast's value, not a mix with 0); then every water texel in the band reads the grid bilinearly (land
        // texels 0). Rows and texel rows in parallel (pure per row; deterministic).
        internal static float[] BuildEastBasinDsst(SkeletonBody b)
        {
            if (b.Water == null) return null;
            double phiH = Math.Abs(Belts.HighLatitude(b, 1, 0.0)) / SkeletonUnits.Deg;
            double lo = Math.Max(0.0, phiH - DsstLoDeg), hi = Math.Min(90.0, phiH + DsstHiDeg);
            int r0 = (int)Math.Floor(lo / DsstStepDeg), r1 = (int)Math.Ceiling(hi / DsstStepDeg);
            int rows = r1 - r0 + 1, nLon = (int)Math.Round(360.0 / DsstStepDeg), span = (int)Math.Round(DsstSpanDeg / DsstStepDeg);
            var grid = new float[2 * rows * nLon];
            System.Threading.Tasks.Parallel.For(0, 2 * rows, k =>
            {
                int hemi = k / rows, r = k % rows;
                double absLat = (r0 + r) * DsstStepDeg;
                double g = DsstBand(absLat, phiH);
                if (!(g > 0.0)) return;
                double lat = (hemi == 0 ? absLat : -absLat) * SkeletonUnits.Deg;
                var land = new bool[nLon];
                for (int c = 0; c < nLon; c++) land[c] = b.WaterAt(lat, (-180.0 + c * DsstStepDeg) * SkeletonUnits.Deg) < 0.5;
                int next = int.MaxValue / 2;
                for (int q = 2 * nLon - 1; q >= 0; q--)
                {
                    int c = q % nLon;
                    if (land[c]) next = q;
                    if (q >= nLon) continue;
                    int d = next - q;
                    grid[k * nLon + c] = d > span ? 0f : (float)(-DsstAmpK * Math.Exp(-d * DsstStepDeg / DsstOffDeg) * g);
                }
            });
            var dsst = new float[L0Cube.Count];
            System.Threading.Tasks.Parallel.For(0, L0Cube.Faces * L0Cube.N, fr =>
            {
                for (int col = 0; col < L0Cube.N; col++)
                {
                    int i = fr * L0Cube.N + col;
                    if (!(b.Water[i] > 0.5f)) continue;
                    double latDeg, lonDeg;
                    L0Cube.LatLon(i, out latDeg, out lonDeg);
                    double a = Math.Abs(latDeg);
                    if (a <= lo || a >= hi) continue;
                    double fy = a / DsstStepDeg - r0, fx = (lonDeg + 180.0) / DsstStepDeg;
                    int y0 = Math.Max(0, Math.Min(rows - 2, (int)Math.Floor(fy)));
                    double ty = Math.Max(0.0, Math.Min(1.0, fy - y0));
                    int x0 = (int)Math.Floor(fx);
                    double tx = fx - x0;
                    x0 = ((x0 % nLon) + nLon) % nLon;
                    int x1 = (x0 + 1) % nLon, row = (latDeg >= 0.0 ? 0 : rows) + y0;
                    double v0 = grid[row * nLon + x0] * (1.0 - tx) + grid[row * nLon + x1] * tx;
                    double v1 = grid[(row + 1) * nLon + x0] * (1.0 - tx) + grid[(row + 1) * nLon + x1] * tx;
                    // stored at half precision: the GPU reads the same values from the half-packed buffer (DsstPacked)
                    dsst[i] = HalfToFloat(FloatToHalf((float)(v0 * (1.0 - ty) + v1 * ty)));
                }
            });
            return dsst;
        }

        // the body's generator column (G2); the RDF and the regime need it, the skeleton alone does not
        internal GeneratorColumn Column { get { return RequiredWeather.Column; } }

        // the body's I6 generator record; the RDF and the regime need it (column G2, composition G3)
        internal BodyWeather RequiredWeather
        {
            get
            {
                if (Weather == null) throw new InvalidOperationException("the body has no I6 generator record (BodyWeather): no RDF and no regime");
                return Weather;
            }
        }

        // reference-equivalent time of a body time span and back
        internal double BodyTime(double referenceSeconds) { return referenceSeconds / St; }
        internal double BodyLength(double referenceM) { return referenceM / Sh; }
        internal double BodySpeed(double referenceMs) { return referenceMs * SpeedFactor; }

        // The water share (0..1) at a place: the raster's bilinear water mask; without raster OceanWithoutRaster.
        internal double WaterAt(double latRad, double lonRad)
        {
            if (Water == null) return OceanWithoutRaster ? 1.0 : 0.0;
            return L0CubeSampler.Bilinear(Water, latRad / SkeletonUnits.Deg, lonRad / SkeletonUnits.Deg);
        }

        // h_eff (m, body) at a place; 0 without raster
        internal double HEffAt(double latRad, double lonRad)
        {
            if (HEff == null) return 0.0;
            return L0CubeSampler.Bilinear(HEff, latRad / SkeletonUnits.Deg, lonRad / SkeletonUnits.Deg);
        }

        // The lagged declination (rad) at ut [OLD Generator.cs:278-282]; 0 for a body without obliquity.
        internal double DeclinationLag(double ut)
        {
            if (ObliquityRad == 0.0) return 0.0;
            double x = DMath.TwoPi * DMath.Frac(ut / YearS);
            return -ObliquityRad * DMath.Cos(x - DMath.TwoPi * Ref.CirculationLagYearFraction);
        }

        // THE SUBTROPICAL HIGHS' LONGITUDES [OLD Generator.cs:634-664, changed: P11's L0 water mask instead of MapGen's continents; computed
        // at construction, not lazily]: per hemisphere the maxima of the 30-degree water share, at least 2 pi / (n + 1) apart; evenly spread
        // where the parallel holds less than a tenth of water.
        private double[] BuildHighLongitudes()
        {
            int nh = Ref.SubtropicalHighsPerHemisphere;
            var lons = new double[2 * nh];
            for (int hemi = 0; hemi < 2; hemi++)
            {
                double lat = (hemi == 0 ? 1.0 : -1.0) * Ref.SubtropicalLatDeg * SkeletonUnits.Deg;
                var share = new double[360];
                double total = 0.0;
                for (int i = 0; i < 360; i++)
                {
                    // the share over a 30-degree window of the parallel (the old moisture lookup was a smoothed land map)
                    double s = 0.0;
                    for (int q = -15; q <= 15; q += 3) s += WaterAt(lat, (i - 180 + q) * SkeletonUnits.Deg);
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
                            double dl = DMath.Abs(DMath.WrapPi((i - 180) * SkeletonUnits.Deg - lons[hemi * nh + q]));
                            if (dl < DMath.TwoPi / (nh + 1)) { far = false; break; }
                        }
                        if (far && share[i] > bestV) { bestV = share[i]; best = i; }
                    }
                    lons[hemi * nh + k] = total < 36.0 || best < 0 ? DMath.TwoPi * (k + 0.5) / nh - DMath.Pi : (best - 180) * SkeletonUnits.Deg;
                }
            }
            return lons;
        }
    }
}
