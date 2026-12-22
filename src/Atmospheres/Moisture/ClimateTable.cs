using System;
using System.Threading.Tasks;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE CLIMATOLOGICAL HUMIDITY TABLES OF THE COVER PACKAGE (S0 P21C; D-REAL-1 (1)): the RDF start value at the trajectory origin and the
    // boundary layer's surface relative humidity, as REFERENCE TABLES keyed by the reference quantities (|latitude| band, pressure of the
    // reference column, surface type). A body reads them through SkeletonBody.Climate (body-parameter access; D-MOD-1 will key them per body,
    // no body name appears here). Every value [SRC]:
    //   NCEP/NCAR Reanalysis 1 long-term monthly means 1991-2020 (Kalnay et al. 1996, BAMS 77; NOAA PSL files
    //   ncep.reanalysis.derived/pressure/rhum.mon.ltm.1991-2020.nc, variable rhum, levels 1000-300 hPa; surface/rhum.sig995.mon.ltm.1991-2020.nc;
    //   mask ncep.reanalysis/surface/land.nc, land > 0.5), computed for P21C (script scratch rhclim.py, P21C-REPORT): MAM+SON mean (the
    //   equinox form of P2 R17), cos-latitude area weights, 10-degree |lat| bands, hemispheres symmetrised (mean of N and S), ocean and land
    //   separately. Pressure levels raw (below-ground points are the reanalysis' own extrapolation). Limitation named by the source: NCEP-1
    //   humidity is a class-B variable, "the model also has a very strong influence on the analysis value" (Kalnay et al. 1996).
    //   Cross-checks: ocean surface RH "mean of 0.8 and a standard deviation of 0.07" (Wood and Bretherton 2006, J. Climate 19, p. 6428);
    //   "75%-80% over most oceans ... 70%-80% over most land areas except for deserts and high terrain, where RH is 30%-60%" (Dai 2006,
    //   J. Climate 19, abstract p. 3589); subtropical 500 hPa zonal-mean RH 26 % (Galewsky et al. 2005 p. 3362, P14 T1-20): the table gives
    //   29.1 % at 20-30 deg (all surfaces).
    // HLSL twin: RdfTraceCommon.cginc RdfStartRh / RdfSurfaceRh (static const tables; P21C's define test compares every entry).
    internal sealed class ClimateTable
    {
        internal const int Bands = 9, Levels = 8;
        // the pressure levels (hPa) of the start-value table, surface first
        internal static readonly double[] LevelHpa = { 1000.0, 925.0, 850.0, 700.0, 600.0, 500.0, 400.0, 300.0 };

        // ON THE ONE SATURATION REFERENCE (P21C-A2 F2): every RH here is q / q_s,mix (Condensable.SaturationRefHpa). NCEP-1's rhum is RH over WATER
        // (measured for A2, rhclim2.py: in the warm levels and at the tropical 300 hPa rhum equals the RH over water of the same LTM q and T
        // within 1-2 %, the mixed-phase RH of them differs by +17 %); each monthly grid value is carried to the mixed-phase reference by
        // e_w(T) / e_mix(T) of NCEP's monthly LTM air temperature at the same level (air.mon.ltm.1991-2020, air.sig995.mon.ltm.1991-2020),
        // then averaged as before. This keeps NCEP's mean of RH: the RH of the LTM q and T instead is biased high by up to +9 % at 300 hPa
        // 40-60 deg (rhclim2.py). Warm levels (T >= 273.16 K) are unchanged.
        // start-value RH (%) [level, band] over ocean and land (MAM+SON, NCEP-1 rhum x e_w / e_mix)
        internal static readonly double[] StartOceanPct =
        {
            81.464, 81.125, 80.938, 81.641, 85.129, 87.369, 88.072, 85.560, 82.217,
            76.371, 74.987, 74.276, 76.397, 82.071, 86.792, 82.343, 73.268, 68.444,
            68.982, 59.848, 52.948, 54.648, 62.676, 74.070, 76.380, 73.569, 73.657,
            50.147, 38.911, 33.407, 41.892, 56.180, 69.674, 73.575, 72.720, 70.279,
            42.634, 33.012, 30.445, 41.241, 57.372, 70.526, 73.169, 70.415, 64.910,
            39.432, 30.369, 32.153, 46.623, 63.034, 72.485, 72.181, 68.814, 60.139,
            36.186, 32.916, 40.417, 54.132, 65.078, 67.048, 61.268, 52.639, 40.463,
            60.641, 57.599, 64.822, 73.118, 71.424, 57.598, 42.762, 29.583, 18.429,
        };

        internal static readonly double[] StartLandPct =
        {
            83.297, 57.838, 48.539, 57.327, 73.082, 85.589, 81.596, 72.481, 65.508,
            74.741, 53.255, 45.435, 54.525, 70.082, 82.250, 78.111, 68.487, 61.289,
            69.523, 51.452, 44.028, 50.613, 63.172, 73.467, 72.596, 67.174, 56.780,
            63.417, 52.427, 41.562, 41.418, 52.296, 66.666, 65.536, 62.665, 51.638,
            54.439, 43.140, 35.554, 38.525, 53.061, 68.269, 65.975, 57.458, 48.868,
            48.149, 29.699, 27.717, 37.685, 55.776, 69.448, 66.736, 57.423, 48.400,
            44.076, 27.667, 28.481, 41.369, 59.283, 67.583, 61.574, 48.367, 39.049,
            62.786, 42.685, 42.352, 53.517, 62.522, 59.467, 41.521, 26.984, 16.645,
        };

        // near-surface RH (%) per band, sigma 0.995 (~40 m; NCEP-1 has no 2 m RH: its 2 m q is the lowest layer's), MAM+SON, x e_w / e_mix
        // of air.sig995
        internal static readonly double[] SurfaceOceanPct = { 80.910, 80.294, 79.815, 80.847, 84.632, 87.285, 88.896, 88.867, 87.911 };
        internal static readonly double[] SurfaceLandPct = { 83.622, 57.888, 48.671, 57.754, 73.350, 86.174, 86.023, 78.867, 70.915 };

        // THE BOUNDARY LAYER'S DEPTH z_i (m above the surface) per band, ocean / land (P21C-A2 F1), MAM+SON. Source: the NASA GES DISC
        // GNSS radio-occultation PBL climatology GPSROZPBLS v2 (COSMIC + TerraSAR-X + KOMPSAT-5 + PAZ, 2006-2019, 2 x 2 deg seasonal, DOI
        // 10.5067/DKDMKV7IOB1P; algorithm paper Kalmus et al. 2022, Remote Sens. Environ. 276, 113037). The gridded file needs an Earthdata
        // login and was NOT reachable here, so the values are [SRC-FIG]: READ OFF Kalmus et al. 2022 Fig. 4 (p. 6, the product's MAM and
        // SON maps) by inverting the Robinson projection and the colour bar per 2-degree cell, NCEP land mask (land > 0.5, cells whose
        // +-2.5 deg neighbours are of one type), cos-lat band means, N and S averaged; digitising error ~+-30 m ocean, ~+-100 m land, land
        // 10-30 deg slightly low (colour bar clips at 3 000 m). 70-90 deg: the 70-90 value for both bands. WHAT z_i IS: the height of the
        // minimum of dN/dz, mostly the hydrolapse; over the trades the top of the decoupled trade-wind layer (Chan and Wood 2013, JGR 118,
        // p. 12 428 para 34), i.e. the top of the whole BL including its cloud layer. Cross-check: "PBL depths are lowest (<1 km) over high
        // latitudes and highest (~2 km) over the subtropics and tropical trades, with additional minima (~1.4 km) over the maritime
        // continent and over the cold eastern subtropical oceans" (Chan and Wood 2013, p. 12 427 para 32). Known biases: high where the PBL
        // is below 500 m; ship radiosondes 77 m higher on average (Kalmus et al. 2022, pp. 3-4, 7).
        internal static readonly double[] ZiOceanM = { 1620.0, 1730.0, 1730.0, 1580.0, 1360.0, 1250.0, 1080.0, 700.0, 700.0 };
        internal static readonly double[] ZiLandM = { 1770.0, 2400.0, 2200.0, 1740.0, 1500.0, 1320.0, 680.0, 380.0, 380.0 };

        // THE CALIBRATED COVER THRESHOLD B of the one closure C = 0.5 (1 + tanh(A (r - B))) per height class (0 low, 1 mid, 2 high) and band,
        // [class x Bands + band] (D-P21C-4: the closure is calibrated against CALIPSO-GOCCP; this AMENDS the rule "never a tuned critical RH"
        // for P21C by owner decision). [SRC: CALIPSO-GOCCP v3.1.2 MAM+SON band means (P14-TARGETS T1-2) via the derivation script
        // P21CCalibrateExplore]: the script inverts the closure per band and class so that the long-term mean cover in the GOCCP lidar view
        // (P21CCoverExplore.LidarView) matches GOCCP, on its own sample (16 key UTs, seed 4242; the validation probe uses seed 2121). A (the
        // slope, RegimeReference.ClosureA) stays the measured scale value; only the threshold is fitted. C1 across bands like every table
        // here; the same value in every rate class. The derivation's start: W&F's 0.95 everywhere. THE TARGETS: the low threshold is fitted to
        // GOCCP's TOTAL cover (attenuation-free), mid and high to the lidar-view mid and high cover; the lidar low is reported, not fitted
        // (with HRW01's mean tau on every upper layer the emulated lidar sees no low cloud under any upper cloud; fitting it forced a total of
        // 0.99 at 40-70 deg). Derivation run 2026-12-15 (p21c/cal_derivation_r7.txt, the script at 01d30cbe with B <= 1.30 low and B <= 1.00
        // mid / high): largest residual 0.028 (14 iterations); the mid and high bounds 1.00 are active at 0-10 deg.
        // RE-DERIVED 2026-12-21 for GEN-1 item 3 (GENERATOR-DESIGN rev 3 5.3 order: the east-basin dSST, the saturating Cu law and ClosureA
        // 17.16 in place; the same script, sample and bounds; the traced RH cached per key, genlook/gen1-low/cal/cal_derivation_gen1.txt):
        // total = GOCCP in every band (judged against the D-P21C-4 DONE criterion +-0.1 per band), largest residual 0.049 (the high class
        // at 0-10 deg, B at its bound 1.00, and at 80-90); the low threshold at 10-20 deg falls to 0.378 (was 0.828): the saturated Cu no
        // longer fills the trade band, the fit raises the low closure's fraction there.
        // RE-FITTED 2026-12-21 for D-GF-64 (3) "Kalibrierung glaetten" (amends D-P21C-4): the nodes are read through the MONOTONE latitude
        // curve (CoverBMonotone) per texel, and fitted as one curve per class with a first-difference smoothness penalty lambda 0.01 on
        // neighbouring nodes; the LOW class to GOCCP's total within the tolerance 0.05 (half the DONE criterion +-0.1), mid and high exactly
        // (P21C_CAL_START=derived P21C_CAL_SMOOTH=0.01 P21C_CAL_LOW_TOL=0.05 P21C_CAL_TOL=0; the same sample, cache genlook/gen1-low/cal/rh;
        // log cal/cal_monotone_lowtol005_l0.01.txt, converged after 25 iterations). Total vs GOCCP per band 0-90: +0.025 -0.051 -0.015
        // +0.003 +0.024 +0.003 -0.002 +0.013 +0.001 (largest 0.051). The low step 0-10 -> 10-20 deg is gone (0.626 / 0.635, was 0.760 /
        // 0.378, whose fit without the penalty through this curve went to 0.892 / 0.341); mid keeps 0.946 -> 0.661 (its GOCCP shape).
        // RE-FITTED 2026-12-21 on joint1 after GEN-1 item 1 levers (E') + (F) (GEN1-ITEM1-KINEMATIC 8 step 1: N1c moved). N1c with the
        // previous table on the merged tree: total vs GOCCP +0.081 -0.118 +0.003 +0.104 +0.069 -0.037 -0.118 -0.079 -0.031 (three bands
        // over +-0.1; (F)'s high-level floor lifts the 30-50 deg lidar high to 0.51 / 0.53 against 0.33 / 0.35). The same recipe and sample
        // (P21C_CAL_START=derived = the previous table, P21C_CAL_SMOOTH=0.01 P21C_CAL_LOW_TOL=0.05 P21C_CAL_TOL=0 P21C_CAL_MAXITER=40; new
        // cache genlook/joint1-refit/cal/rh; log cal/coverb_refit.txt, converged at a node change 0.0016): total vs GOCCP +0.060 -0.058
        // -0.014 -0.014 +0.008 -0.012 -0.026 -0.016 -0.025 (largest 0.060); high 0-10 deg at its bound 1.00 (+0.126 lidar high there).
        internal static readonly double[] CoverBDerived =
        {
            0.8188, 0.6231, 0.6947, 0.8204, 0.8644, 0.7899, 0.7085, 0.7161, 0.6353,
            0.9638, 0.5951, 0.3256, 0.4154, 0.5950, 0.4015, 0.3719, 0.5487, 0.5290,
            1.0000, 0.4422, 0.3691, 0.7546, 0.9408, 0.8079, 0.9461, 0.5616, 0.3000,
        };

        // THE DEEP TRIGGER'S UNRESOLVED SPREAD (P21D, D-P21D-1..3; RegimeDiagnosis.DeepDrive), rows [row x Bands + band]: 0 Oh (class offset of
        // the parcel's moist-static-energy excess Delta h, J/kg), 1 Sh (its sd, J/kg), 2 Or (class offset of the column RH r = W / W*), 3 Sr
        // (its sd), 4 Rho (the correlation of Delta h and r); over ocean and land (water share blends them like every table here).
        // [SRC data] NCEP/NCAR Reanalysis 1 (Kalnay et al. 1996, BAMS 77; NOAA PSL), 4xdaily, MAM+SON 2013-2022, by tools/p21d_trigger_spread.py
        // (its log tests/ReDefinition.Tests/Atmospheres/Regime/P21D/spread_derivation.txt): anomalies about each grid point's smooth seasonal
        // climatology (the seasonal march removed) plus the point's stationary offset from its latitude row's class mean, per hemisphere and
        // season, then folded (the hemispheric mean difference removed); 2.5-degree grid (no mesoscale variance: an under-estimate, named).
        // [CLAUDE] MINUS THE GENERATOR'S OWN PART (P21D-DESIGN-CHECK F3 / F4): Sh^2 = max(0, Sh_R1^2 - Sh_gen^2), Sr likewise; Oh = Oh_R1 -
        // Oh_gen, Or likewise. P21DProbeExplore.TheGeneratorsOwnTriggerSpread measures these offsets and standard deviations on Kerbin
        // (P21D/skeleton_spread.txt), including within-class terrain differences. Where resolved variance exceeds the R1 estimate, zero
        // extra variance leaves that excess intact. Rho uses the total R1 correlation. The Gaussian approximation misses skew. MAM+SON is
        // the equinox form (P2 R17) for every body in S0 (per-season tables: seasons backlog).
        internal static readonly double[] TriggerOceanDerived =
        {
            -5451.3, -5214.7, -2408.4, -347.7, 711.8, 1875.1, 2215.6, 3260.6, 599.5,
            2421.3, 5554.0, 6809.4, 6086.7, 6173.0, 6020.0, 7430.7, 8296.0, 6752.9,
            -0.0268, -0.0493, -0.0448, -0.0469, -0.0200, -0.0170, -0.0134, 0.0182, 0.0370,
            0.0901, 0.1051, 0.1315, 0.1610, 0.1801, 0.1805, 0.2263, 0.2561, 0.2503,
            0.4090, 0.5475, 0.5917, 0.4670, 0.3488, 0.3078, 0.5013, 0.5230, 0.5489,
        };

        internal static readonly double[] TriggerLandDerived =
        {
            6458.3, 2946.5, 421.3, -981.4, -1437.0, -3052.1, -3187.9, -2335.6, -627.2,
            0.0, 5911.3, 9009.3, 7760.5, 7741.2, 7278.5, 6644.1, 7082.5, 7211.2,
            0.0448, 0.0155, 0.0105, 0.0215, 0.0018, 0.0109, 0.0179, -0.0497, -0.0388,
            0.0778, 0.1096, 0.1660, 0.1893, 0.1803, 0.1801, 0.2358, 0.3608, 0.3727,
            0.3634, 0.6347, 0.5507, 0.3745, 0.3512, 0.3075, 0.3980, 0.4869, 0.5142,
        };

        internal struct TriggerSpread
        {
            internal double Oh, Sh, Or, Sr, Rho;
            internal bool HasClimateRate;
            internal double ClimateRate;
        }

        private readonly Lazy<DeepClimate> deep;
        private readonly Lazy<Task<DeepClimate>> preparation;
        internal DeepClimate Convection => deep?.Value;
        internal Task<DeepClimate> PrepareConvection() => preparation?.Value;

        internal ClimateTable(Func<DeepClimate> createDeep) : this(CoverBDerived)
        {
            deep = new Lazy<DeepClimate>(createDeep);
            // Both GPU hosts request this same body-only calculation. The
            // worker owns its skeleton and never touches Unity resources.
            preparation = new Lazy<Task<DeepClimate>>(() => Task.Run(() => deep.Value));
        }

        // The raw spread remains available for setup and the bivariate
        // reference tests. Both the drive and its rejection bound use this one.
        internal TriggerSpread DeepSpread(double latRad, double water)
        {
            var s = Spread(latRad, water);
            var c = Convection;
            if (c == null) return s;
            BandW b = BandWeights(latRad);
            s.Oh += DeepClimate.Interpolate(c.Offset, b);
            s.HasClimateRate = true;
            s.ClimateRate = c.Conditional(b, Math.Max(0, Math.Min(1, water)));
            return s;
        }

        // the trigger's spread at a latitude over a surface of water share `water`
        internal TriggerSpread Spread(double latRad, double water)
        {
            BandW b = BandWeights(latRad);
            return new TriggerSpread
            {
                Oh = Bands4(triggerOcean, triggerLand, 0, b, water), Sh = Math.Max(0.0, Bands4(triggerOcean, triggerLand, Bands, b, water)),
                Or = Bands4(triggerOcean, triggerLand, 2 * Bands, b, water), Sr = Math.Max(0.0, Bands4(triggerOcean, triggerLand, 3 * Bands, b, water)),
                Rho = Math.Max(-1.0, Math.Min(1.0, Bands4(triggerOcean, triggerLand, 4 * Bands, b, water))),
            };
        }

        // this table's trigger spread (the derived one, or a test's)
        private readonly double[] triggerOcean = TriggerOceanDerived, triggerLand = TriggerLandDerived;

        // a table with the derived cover thresholds and a given trigger spread (tests and the probe only)
        internal ClimateTable(double[] triggerOceanTable, double[] triggerLandTable) : this(CoverBDerived)
        {
            if (triggerOceanTable == null || triggerOceanTable.Length != 5 * Bands || triggerLandTable == null || triggerLandTable.Length != 5 * Bands)
                throw new ArgumentException("5 x " + Bands + " trigger rows");
            triggerOcean = triggerOceanTable;
            triggerLand = triggerLandTable;
        }

        // this table's cover thresholds (the derived ones, or a candidate's during the derivation)
        private readonly double[] coverB;

        internal ClimateTable() : this(CoverBDerived) { }

        // a table with candidate cover thresholds (the derivation script only)
        internal ClimateTable(double[] coverThresholds)
        {
            if (coverThresholds == null || coverThresholds.Length != 3 * Bands) throw new ArgumentException("3 x " + Bands + " thresholds", "coverThresholds");
            coverB = coverThresholds;
        }

        // the reference tables (Earth); D-MOD-1 keys them per body
        internal static readonly ClimateTable Reference = new ClimateTable();

        // THE ONE BODY-ACCESS KEY of every table here (P21C-A2 F8; P21C-APPROACH2-CHECK 4 "body-generic"): the tables are Earth's, keyed by
        // the REFERENCE-EQUIVALENT latitude, i.e. the place in the reference circulation (Hadley cell, subtropical high, storm track) that a
        // body latitude corresponds to. The skeleton builds its belts at the reference latitudes by construction (P2-v4 3 "belts ... are
        // the dynamics reference's"), so for every body today this is |latitude|. D-MOD-1 redirects THIS function (and its HLSL twin
        // RdfReferenceLat) when a body's belts move (another rotation rate: fraction of the Hadley width, distance from the jet); no other
        // code here reads a latitude.
        internal static double ReferenceLatitudeRad(double latRad) { return Math.Abs(latRad); }

        internal static float ReferenceLatitudeRadF(float latRad) { return Math.Abs(latRad); }

        // ---- lookups. IN THE REFERENCE LATITUDE: C1-CONTINUOUS (P21C-A2 fix 2): Catmull-Rom through the band centres (5, 15, ..., 85
        // deg), the bands MIRRORED at the equator and the pole (band -1 = band 0, -2 = 1; 9 = 8, 10 = 7), so the value has zero slope at
        // both (a zonal field symmetric about them) and no kink anywhere [CLAUDE: the interpolation; the band means are the sources']. The
        // former linear-between-centres form, clamped beyond 5 and 85 deg, put slope breaks at every centre; where the RDF field is
        // saturated (the Antarctic plateau) only these table functions of latitude remained and drew zonal stripes (P21C-A2 maps).
        // Catmull-Rom may overshoot a band mean by a few per cent between steep neighbours (named). In pressure: linear between levels
        // (clamped above 300 hPa and below 1000 hPa). Water share 0..1 blends land and ocean linearly.

        // the four band indices and their Catmull-Rom weights at a reference latitude
        internal struct BandW
        {
            internal int I0, I1, I2, I3;
            internal double W0, W1, W2, W3;
        }

        internal static int MirrorBand(int k) { return k < 0 ? -1 - k : (k > Bands - 1 ? 2 * Bands - 1 - k : k); }

        internal static BandW BandWeights(double latRad)
        {
            double x = ReferenceLatitudeRad(latRad) * 180.0 / Math.PI / 10.0 - 0.5;
            double xc = x < -0.5 ? -0.5 : (x > Bands - 0.5 ? Bands - 0.5 : x);
            int i = (int)Math.Floor(xc);
            double t = xc - i, t2 = t * t, t3 = t2 * t;
            return new BandW
            {
                I0 = MirrorBand(i - 1), I1 = MirrorBand(i), I2 = MirrorBand(i + 1), I3 = MirrorBand(i + 2),
                W0 = 0.5 * (-t3 + 2.0 * t2 - t), W1 = 0.5 * (3.0 * t3 - 5.0 * t2 + 2.0), W2 = 0.5 * (-3.0 * t3 + 4.0 * t2 + t), W3 = 0.5 * (t3 - t2),
            };
        }

        // a [band] table pair at the band weights (offset: the level's row start)
        private static double Bands4(double[] ocean, double[] land, int offset, BandW b, double water)
        {
            return b.W0 * Blend(ocean, land, offset + b.I0, water) + b.W1 * Blend(ocean, land, offset + b.I1, water) + b.W2 * Blend(ocean, land, offset + b.I2, water)
                   + b.W3 * Blend(ocean, land, offset + b.I3, water);
        }

        internal static void LevelWeights(double pHpa, out int l0, out int l1, out double t)
        {
            if (pHpa >= LevelHpa[0])
            {
                l0 = l1 = 0;
                t = 0.0;
                return;
            }
            for (int l = 1; l < Levels; l++)
            {
                if (pHpa >= LevelHpa[l])
                {
                    l0 = l - 1;
                    l1 = l;
                    t = (LevelHpa[l0] - pHpa) / (LevelHpa[l0] - LevelHpa[l1]);
                    return;
                }
            }
            l0 = l1 = Levels - 1;
            t = 0.0;
        }

        private static double Blend(double[] ocean, double[] land, int i, double water)
        {
            double w = water < 0.0 ? 0.0 : (water > 1.0 ? 1.0 : water);
            return land[i] + (ocean[i] - land[i]) * w;
        }

        // the climatological RH (0..1) at the reference pressure pHpa over a surface of water share `water`
        internal double StartRh(double latRad, double pHpa, double water)
        {
            int l0, l1;
            double tl;
            BandW b = BandWeights(latRad);
            LevelWeights(pHpa, out l0, out l1, out tl);
            double a = Bands4(StartOceanPct, StartLandPct, l0 * Bands, b, water), c = Bands4(StartOceanPct, StartLandPct, l1 * Bands, b, water);
            return 0.01 * (a + (c - a) * tl);
        }

        // the near-surface RH (0..1)
        internal double SurfaceRh(double latRad, double water)
        {
            return 0.01 * Bands4(SurfaceOceanPct, SurfaceLandPct, 0, BandWeights(latRad), water);
        }

        // the boundary layer's depth z_i (reference m above the ground) over a surface of water share `water`
        internal double ZiE(double latRad, double water)
        {
            return Bands4(ZiOceanM, ZiLandM, 0, BandWeights(latRad), water);
        }

        // the calibrated cover threshold B of height class cls (0 low, 1 mid, 2 high) at a latitude: MONOTONE in latitude between the band
        // nodes (D-GF-64 (3), amends D-P21C-4; CoverBMonotone)
        internal double CoverB(double latRad, int cls) { return CoverBMonotone(coverB, cls * Bands, latRad); }

        // THE COVER THRESHOLD'S LATITUDE CURVE (D-GF-64 (3) "Kalibrierung glätten"): a MONOTONE C1 cubic Hermite through the band nodes at
        // the band centres (5, 15, ..., 85 deg), the nodes mirrored at the equator and the pole like BandWeights (zero slope there), tangents
        // the harmonic mean of the neighbouring secants (Fritsch and Butland 1984, SIAM J. Sci. Stat. Comput. 5, 300-304; 0 where the secants
        // differ in sign or one is 0, which keeps |m| <= 2 min|secant| inside the Fritsch-Carlson monotonicity region). [CLAUDE: the choice]
        // Why not Catmull-Rom (the other tables' BandWeights): it is linear in the nodes but OVERSHOOTS them between steep neighbours; with the
        // fitted low nodes 0.760 / 0.378 it put B = 0.808 at the equator, above every node, and a forced 100 km core at the equator saw B
        // 0.81 .. 0.58. The monotone curve never leaves the range of the two nodes it joins, is flat between mirrored equal nodes (|lat| <
        // 5 deg, > 85 deg) and is C1. Why not piecewise-linear: slope breaks at every node (the P21C-A2 fix-2 stripes). The nodes are fitted
        // through this curve, per texel (P21CCalibrateExplore), with a smoothness penalty on neighbouring nodes.
        internal static double CoverBMonotone(double[] table, int offset, double latRad)
        {
            double x = ReferenceLatitudeRad(latRad) * 180.0 / Math.PI / 10.0 - 0.5;
            double xc = x < -0.5 ? -0.5 : (x > Bands - 0.5 ? Bands - 0.5 : x);
            int i = (int)Math.Floor(xc);
            double u = xc - i;
            double v0 = table[offset + MirrorBand(i - 1)], v1 = table[offset + MirrorBand(i)], v2 = table[offset + MirrorBand(i + 1)],
                v3 = table[offset + MirrorBand(i + 2)];
            double dm = v1 - v0, d0 = v2 - v1, dp = v3 - v2;
            double m1 = dm * d0 > 0.0 ? 2.0 * dm * d0 / (dm + d0) : 0.0, m2 = d0 * dp > 0.0 ? 2.0 * d0 * dp / (d0 + dp) : 0.0;
            double u2 = u * u, u3 = u2 * u;
            return v1 * (2.0 * u3 - 3.0 * u2 + 1.0) + m1 * (u3 - 2.0 * u2 + u) + v2 * (-2.0 * u3 + 3.0 * u2) + m2 * (u3 - u2);
        }

        // the float twin (HLSL RdfCoverB): the same operations in float
        internal static float CoverBMonotoneF(double[] table, int offset, float latRad)
        {
            float x = ReferenceLatitudeRadF(latRad) * (180f / Fm.Pi) / 10f - 0.5f;
            float xc = Fm.Clamp(x, -0.5f, Bands - 0.5f);
            int i = (int)Math.Floor(xc);
            float u = xc - i;
            float v0 = (float)table[offset + MirrorBand(i - 1)], v1 = (float)table[offset + MirrorBand(i)], v2 = (float)table[offset + MirrorBand(i + 1)],
                v3 = (float)table[offset + MirrorBand(i + 2)];
            float dm = v1 - v0, d0 = v2 - v1, dp = v3 - v2;
            float m1 = dm * d0 > 0f ? 2f * dm * d0 / (dm + d0) : 0f, m2 = d0 * dp > 0f ? 2f * d0 * dp / (d0 + dp) : 0f;
            float u2 = u * u, u3 = u2 * u;
            return v1 * (2f * u3 - 3f * u2 + 1f) + m1 * (u3 - 2f * u2 + u) + v2 * (-2f * u3 + 3f * u2) + m2 * (u3 - u2);
        }

        // THE WARP TIER'S EMULATOR CALIBRATION (P2-v4 6 "EMULATOR CALIBRATION of the full gridded RDF"; WarpTier.cs SkeletonMoisture OPEN):
        // the tier's RH is the skeleton's moisture template (no trajectories), whose distribution per band and level is too DRY and too
        // NARROW against the full classes' gridded RDF: measured on Kerbin (8 key UTs, 4 320 grid-L0 texels) the template's mean RH lay
        // 0.10-0.25 below the RDF's at the low level, its spread was 1/2-1/9 of the RDF's at mid and high, and the tier's total cover was
        // 0.44 against the full classes' 0.66 (0-10 deg: 0.05 against 0.59, Cu 0.02 against 0.40). THE CORRECTION: VARIANCE SCALING of
        // the template onto the full method's distribution per band, level and surface, RH' = gain RH + offset with gain = sd_full /
        // sd_tier and offset = mean_full - gain mean_tier, so mean and variance of the corrected RH equal the RDF's [SRC method: Teutschbein
        // and Seibert 2012, J. Hydrol. 456-457, 12-29, "variance scaling"; the values are fitted against the double gridded RDF
        // (RdfGridCpu) by the derivation script P21TierCalibrateExplore (seed 3131, 8 key UTs, 30 area-uniform points per band and
        // hemisphere; ocean = water share >= 0.5; a surface class under 20 texels takes the band's pooled fit: 80-90 deg ocean)]. Clamped
        // to [0, 1]. Validated on 4 other Kerbin key UTs (global cover 0.42 -> 0.59 against 0.64) and on Laythe (0.61 -> 0.78 against
        // 0.82). Rows [row x Bands + band]: rows 0-2 the gain of level 0 / 1 / 2, rows 3-5 the offset; ocean and land blended by the water
        // share like every table here. Only the tier reads it (the cell list's deep drive keeps the plain template, SkeletonMoisture).
        // HLSL twin: RdfTraceCommon.cginc RDF_TierOcean / RDF_TierLand / RdfTierRh.
        // RE-FITTED 2026-12-21 on joint1 after GEN-1 item 1 levers (E') + (F) and the CoverB re-fit above (GEN1-ITEM1-KINEMATIC 8, D-GF-115):
        // the same script, seeds 3131 / 3232 / 3333, samples and MinSurface, new cache genlook/joint1-refit/tier/rh (log tier/tier_refit.txt).
        // RE-FITTED 2026-12-22 on wind-table (D-GF-123 / D-GF-127 / D-GF-134: the sourced wind rows, the systems' mean removed, the clipped
        // line trough, the flux's sourced mean square): the same script, seeds 3131 / 3232 / 3333, samples and MinSurface, fresh cache
        // genlook/wind-table-split/tier/rh (log tier/tier_refit.txt). Global cover after: Kerbin fit 0.633 vs 0.671, validation 0.569 vs
        // 0.667, Laythe 0.752 vs 0.775. P21WarpTierTests (seed 3434): calibrated global gap -0.061, largest band gap 0.134 (before this
        // table on the same tree's first commit: -0.065 / 0.139).
        internal static readonly double[] TierRhOcean =
        {
            2.4623, 2.8020, 2.4358, 2.4154, 1.9311, 1.7049, 2.1682, 4.1727, 2.3082,
            5.0116, 3.4596, 2.6356, 3.3162, 3.8999, 3.7943, 4.1696, 4.3782, 4.5406,
            4.7425, 2.3254, 1.9364, 2.7452, 2.7849, 2.5800, 3.3273, 4.0199, 3.8022,
            -0.9903, -1.0525, -0.7276, -0.7781, -0.5392, -0.4809, -0.8732, -2.3648, -0.7283,
            -1.2923, -0.7065, -0.4641, -0.8812, -1.4869, -1.8135, -2.1684, -2.2424, -1.6844,
            -1.7139, -0.6723, -0.6677, -1.0684, -1.0203, -0.6507, -0.7029, -0.6932, -0.4112,
        };

        internal static readonly double[] TierRhLand =
        {
            0.9361, 1.3492, 1.6448, 1.5880, 1.1842, 1.3951, 1.5001, 2.0415, 2.3082,
            2.9944, 3.9857, 3.3964, 3.5729, 3.8179, 3.4857, 4.4148, 5.2067, 4.5406,
            3.0380, 2.2420, 2.4503, 3.2697, 3.3956, 2.7634, 3.2521, 4.2265, 3.8022,
            0.2649, 0.0692, -0.0438, -0.0478, 0.0861, -0.1810, -0.3040, -0.6234, -0.7283,
            -0.6737, -0.9277, -0.6073, -0.7748, -1.3271, -1.5748, -2.2609, -2.2743, -1.6844,
            -0.8898, -0.4159, -0.5048, -0.9165, -1.2888, -0.8438, -0.7369, -0.6718, -0.4112,
        };

        // the tier's RH of level m (0..1) from the template's: gain x RH + offset at the latitude and water share, clamped to [0, 1]
        internal static double TierRh(double[] ocean, double[] land, double latRad, double water, int m, double rh)
        {
            BandW b = BandWeights(latRad);
            double r = Bands4(ocean, land, m * Bands, b, water) * rh + Bands4(ocean, land, (Levels3 + m) * Bands, b, water);
            return r < 0.0 ? 0.0 : (r > 1.0 ? 1.0 : r);
        }

        private const int Levels3 = 3;

        // the float twin of the derived table (HLSL RdfCoverB)
        internal static float CoverBF(float latRad, int cls) { return CoverBMonotoneF(CoverBDerived, cls * Bands, latRad); }

        // ---- float twins (the HLSL's operations: float tables, the same weights in float)

        internal struct BandWF
        {
            internal int I0, I1, I2, I3;
            internal float W0, W1, W2, W3;
        }

        internal static BandWF BandWeightsF(float latRad)
        {
            float x = ReferenceLatitudeRadF(latRad) * (180f / Fm.Pi) / 10f - 0.5f;
            float xc = Fm.Clamp(x, -0.5f, Bands - 0.5f);
            int i = (int)Math.Floor(xc);
            float t = xc - i, t2 = t * t, t3 = t2 * t;
            return new BandWF
            {
                I0 = MirrorBand(i - 1), I1 = MirrorBand(i), I2 = MirrorBand(i + 1), I3 = MirrorBand(i + 2),
                W0 = 0.5f * (-t3 + 2f * t2 - t), W1 = 0.5f * (3f * t3 - 5f * t2 + 2f), W2 = 0.5f * (-3f * t3 + 4f * t2 + t), W3 = 0.5f * (t3 - t2),
            };
        }

        private static float Bands4F(double[] ocean, double[] land, int offset, BandWF b, float water)
        {
            float w = Fm.Clamp(water, 0f, 1f);
            float v0 = (float)land[offset + b.I0] + ((float)ocean[offset + b.I0] - (float)land[offset + b.I0]) * w;
            float v1 = (float)land[offset + b.I1] + ((float)ocean[offset + b.I1] - (float)land[offset + b.I1]) * w;
            float v2 = (float)land[offset + b.I2] + ((float)ocean[offset + b.I2] - (float)land[offset + b.I2]) * w;
            float v3 = (float)land[offset + b.I3] + ((float)ocean[offset + b.I3] - (float)land[offset + b.I3]) * w;
            return b.W0 * v0 + b.W1 * v1 + b.W2 * v2 + b.W3 * v3;
        }

        internal static float ZiF(float latRad, float water) { return Bands4F(ZiOceanM, ZiLandM, 0, BandWeightsF(latRad), water); }

        internal static float StartRhF(float latRad, float pHpa, float water)
        {
            int l0, l1;
            float tl;
            BandWF b = BandWeightsF(latRad);
            LevelWeightsF(pHpa, out l0, out l1, out tl);
            float a = Bands4F(StartOceanPct, StartLandPct, l0 * Bands, b, water), c = Bands4F(StartOceanPct, StartLandPct, l1 * Bands, b, water);
            return 0.01f * (a + (c - a) * tl);
        }

        internal static float SurfaceRhF(float latRad, float water) { return 0.01f * Bands4F(SurfaceOceanPct, SurfaceLandPct, 0, BandWeightsF(latRad), water); }

        internal static void LevelWeightsF(float pHpa, out int l0, out int l1, out float t)
        {
            if (pHpa >= (float)LevelHpa[0])
            {
                l0 = l1 = 0;
                t = 0f;
                return;
            }
            for (int l = 1; l < Levels; l++)
            {
                if (pHpa >= (float)LevelHpa[l])
                {
                    l0 = l - 1;
                    l1 = l;
                    t = ((float)LevelHpa[l0] - pHpa) / ((float)LevelHpa[l0] - (float)LevelHpa[l1]);
                    return;
                }
            }
            l0 = l1 = Levels - 1;
            t = 0f;
        }
    }
}
