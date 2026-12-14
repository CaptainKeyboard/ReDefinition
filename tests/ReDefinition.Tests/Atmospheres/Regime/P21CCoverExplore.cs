using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21C COVER PACKAGE: THE PER-BAND COVER TABLE against CALIPSO-GOCCP (D-REAL-1 (1); P2-v4 T1 "low/mid/high cover per 10-degree band
    // (CALIPSO-GOCCP classes) > 0.05 off"; P14-TARGETS T1-2 band values) AND THE MOISTURE GATE (D-P21C-1 (1); P21C-APPROACH2-CHECK F6).
    // Measurement only (category Explore, not gated); production code is read, never changed. Output: the console and, when P21C_OUT is
    // set, that file. P21C_KEYS overrides the number of key UTs (default 16).
    // THE PRODUCT MEASURED: the gridded RDF at trajectory density 1/9 (D-RDF-3), its DOUBLE reference (RdfTrace over RdfGridField over CPU
    //   rasters), upsampled to the grid-L0 texel by the production bilinear (RdfGrid.Upsample), then RegimeTexel.Diagnose at the texel
    //   centre. So the 1/9 density cover bias (D-RDF-3) is inside the numbers.
    // THE SAMPLE: per key UT, per 10-degree |lat| band and hemisphere, PerBand points uniform in AREA inside the band (sin(lat) uniform,
    //   lon uniform), each read at its grid-L0 texel (L0Cube.TexelAt). Band means are therefore area means (L0Cube texels are not equal-area).
    // THE INTERVAL (F6): the texels of one key UT are correlated (one synoptic state), so the band mean's 95 % interval is a BOOTSTRAP OVER
    //   THE KEY UTs (2 000 resamples of the keys with replacement, percentile interval). A cell PASSES on its point value (|d| <= 0.05, the
    //   P2 T1 bar); it is printed "sure" when its whole interval lies inside the bar and "sure miss" when its whole interval lies outside.
    // THE MEASURE (G3-CHECK 2): CALIPSO-GOCCP counts a profile in EVERY class in which the lidar DETECTS a cloudy bin (Chepfer et al. 2010,
    //   preprint p. 6 section 2b (i)); the lidar is "fully attenuated" below a cumulative optical depth "on the order of 3" from the top
    //   (ibid. p. 15). So the column's independent parts (Cb, Cu, the high layer, Ns or else the low and mid layers at random: the column
    //   rule's parts, G3-COVER-SPLIT 1) are enumerated; per configuration the cloudy bins are read from the top down until the cumulative
    //   in-cloud optical depth (I1 tau_E, spread evenly over each part's depth) reaches AttenuationTau; a class is cloudy if a detected
    //   cloudy bin lies in it (class bounds 3.2 / 6.5 km reference: the GOCCP page, P14 T1-2). Both ends are printed beside it (no
    //   attenuation = layer presence; full attenuation below the topmost part).
    // THE MOISTURE GATE (F6): per band and level the texel-mean RDF arrival as r = q / q_s,mix (the ONE saturation reference of the closure,
    //   IFS mixed phase) against NCEP-1's band-mean RH on the same reference, read at the level's own pressure in the code's column and
    //   blended per texel by its water share (the water-share-weighted reference). The NCEP table is the probe's own copy (NcepMix*, from
    //   rhclim2.py: NCEP-1 rhum, whose phase is water, times e_w / e_mix of the monthly T; MAM+SON 1991-2020, symmetrised), independent of
    //   the production tables. Bar +-0.05 [CLAUDE, D-P21C-1].
    [TestClass]
    public class P21CCoverExplore
    {
        private const int PerBand = 60, Bands = 9, Boot = 2000;
        // CH10 p. 15: "the lidar signal is fully attenuated below 8 km ..., meaning that the mean cloud optical depth between 8 and 17 km is
        // typically on the order of 3" [SRC]
        private const double AttenuationTau = 3.0;
        private const double ClassLowTopE = 3200.0, ClassMidTopE = 6500.0, BinE = 50.0, ColumnTopE = 12000.0;
        private const int Ci = 0, Cc = 1, Cs = 2, Ac = 3, As = 4, Ns = 5, Sc = 6, St = 7, Cu = 8, Cb = 9;
        private static readonly string[] Genus = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };
        private static readonly string[] ClassName = { "total", "low", "mid", "high" };

        // P14-TARGETS T1-2 band values (GOCCP v3.1.2 MAM+SON, symmetrised): total, low, mid, high
        private static readonly double[,] Goccp =
        {
            { 0.680, 0.271, 0.159, 0.452 }, { 0.589, 0.304, 0.112, 0.321 }, { 0.553, 0.319, 0.114, 0.256 }, { 0.651, 0.367, 0.147, 0.326 },
            { 0.751, 0.445, 0.219, 0.348 }, { 0.820, 0.523, 0.300, 0.322 }, { 0.795, 0.521, 0.320, 0.277 }, { 0.654, 0.432, 0.275, 0.220 },
            { 0.580, 0.383, 0.238, 0.174 },
        };

        // NCEP-1 RH (%) on the mixed-phase reference [level 1000..300 hPa, band 0-10..80-90], ocean / land (rhclim2.py "THE TABLE")
        private static readonly double[] NcepHpa = { 1000.0, 925.0, 850.0, 700.0, 600.0, 500.0, 400.0, 300.0 };
        private static readonly double[] NcepMixOcean =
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
        private static readonly double[] NcepMixLand =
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

        // NCEP-1 LTM q (g/kg) and T (K) at 925 and 850 hPa per band, ocean / land, MAM+SON (rhclim2.py): the low level's gate on q
        private static readonly double[] GateHpa = { 925.0, 850.0 };
        private static readonly double[,] NcepQOcean = { { 12.903, 11.717, 9.420, 7.186, 5.248, 3.775, 2.548, 1.450, 0.926 }, { 9.709, 8.175, 6.124, 4.708, 3.651, 2.765, 1.956, 1.225, 0.827 } };
        private static readonly double[,] NcepQLand = { { 14.227, 10.915, 7.868, 6.583, 5.038, 3.977, 1.767, 1.065, 0.671 }, { 11.063, 8.810, 6.444, 5.187, 3.868, 3.012, 1.394, 0.872, 0.552 } };
        private static readonly double[,] NcepTOcean = { { 294.271, 293.136, 289.729, 284.840, 278.788, 273.225, 267.801, 261.333, 256.934 }, { 290.072, 289.634, 286.865, 282.099, 276.100, 270.028, 264.874, 259.470, 255.068 } };
        private static readonly double[,] NcepTLand = { { 296.400, 298.586, 295.690, 289.149, 280.756, 274.448, 261.788, 254.952, 250.720 }, { 292.100, 293.890, 291.181, 285.071, 277.167, 271.123, 259.152, 252.261, 248.691 } };

        // the probe's own reference interpolation: linear in |lat| between band centres, clamped at 5 and 85 deg
        private static void LinearBands(double latRad, out int b0, out int b1, out double t)
        {
            double x = Math.Abs(latRad) * 180.0 / Math.PI / 10.0 - 0.5;
            x = x < 0.0 ? 0.0 : (x > Bands - 1 ? Bands - 1 : x);
            b0 = Math.Min((int)Math.Floor(x), Bands - 2);
            b1 = b0 + 1;
            t = x - b0;
        }

        // a band-centre-linear, water-blended value of a [level, band] table pair
        private static double BandTable(double[,] ocean, double[,] land, int l, double latRad, double water)
        {
            int b0, b1;
            double tb;
            LinearBands(latRad, out b0, out b1, out tb);
            Func<int, double> v = b => land[l, b] + (ocean[l, b] - land[l, b]) * Clamp01(water);
            return v(b0) + (v(b1) - v(b0)) * tb;
        }

        private static string F(double v, string fmt = "0.000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        private sealed class Row
        {
            internal int Band, Key;
            internal double LatDeg, Water, HE;
            internal readonly double[] Rh = new double[3];
            // r = q / q_s,mix per level (the moisture gate's and the closure's quantity) and NCEP's value at the same pressure and water
            internal readonly double[] R = new double[3], Ncep = new double[3];
            // the low level's gate on the diagnosis' own boundary-layer profile (F1): (q_diag - q_NCEP) / q_s,mix(T_NCEP) at 925 / 850 hPa
            // (NaN below ground), and NCEP's q / q_s,mix there; the BL column: z_i, LCL (above ground), D, r at the LCL and just below z_i
            internal readonly double[] GateD = new double[2], GateRef = new double[2], GateModel = new double[2];
            internal double ZiAg, LclAg, Decoupled, RLcl, RZi;
            // the BL column's surface-air RH (an output of the BL budget, D-P21C-3 (2)) and NCEP's ocean sigma-0.995 value there
            internal double SfcRh, SfcRhNcepOcean;
            // the EDMF moist-updraft area a_u2 (step 3)
            internal double Au;
            internal I1Record Rec;
            internal double Total;
            internal readonly double[] Lidar = new double[3], NoAtt = new double[3], FullAtt = new double[3];
            // the cell values 0 total, 1-3 lidar low / mid / high
            internal double Cell(int q) { return q == 0 ? Total : Lidar[q - 1]; }
        }

        private static int ClassOf(double zE) { return zE < ClassLowTopE ? 0 : (zE < ClassMidTopE ? 1 : 2); }

        // NCEP's RH (0..1, mixed phase) at |lat| (band centres, linear), pressure (linear between levels, clamped) and water share
        internal static double NcepRh(double latRad, double pHpa, double water)
        {
            int b0, b1, l0, l1;
            double tb, tl;
            LinearBands(latRad, out b0, out b1, out tb);
            LevelWeights(pHpa, out l0, out l1, out tl);
            Func<int, double> v = i => NcepMixLand[i] + (NcepMixOcean[i] - NcepMixLand[i]) * Clamp01(water);
            double a = v(l0 * Bands + b0) + (v(l0 * Bands + b1) - v(l0 * Bands + b0)) * tb;
            double c = v(l1 * Bands + b0) + (v(l1 * Bands + b1) - v(l1 * Bands + b0)) * tb;
            return 0.01 * (a + (c - a) * tl);
        }

        private static void LevelWeights(double p, out int l0, out int l1, out double t)
        {
            if (p >= NcepHpa[0]) { l0 = l1 = 0; t = 0.0; return; }
            for (int l = 1; l < NcepHpa.Length; l++)
                if (p >= NcepHpa[l])
                {
                    l0 = l - 1;
                    l1 = l;
                    t = (NcepHpa[l0] - p) / (NcepHpa[l0] - NcepHpa[l1]);
                    return;
                }
            l0 = l1 = NcepHpa.Length - 1;
            t = 0.0;
        }

        // the RDF's saturation q over the mixed-phase q_s at (lat, zE) in the code's column: turns the RDF's RH into r = q / q_s,mix
        internal static double RdfToMix(ReDefinition.Atmospheres.BodyParameters.BodyWeather w, double latRad, double zE)
        {
            return RdfReference.SaturationQ(w, latRad, zE) / RegimeDiagnosis.QsRef(w, w.Column.TemperatureK(latRad, zE), w.Column.PressureHpa(latRad, zE));
        }

        // THE LIDAR VIEW of one record (see the class comment). Parts: 0 Cb, 1 Cu, 2 high layer, 3 Ns, 4 low layer, 5 mid layer; the low and
        // mid layers only outside Ns (their amounts / (1 - Ns), as the column rule), the rest independent.
        internal static void LidarView(I1Record r, double sv, double tauAtt, double[] lidar, double[] noAtt, double[] fullAtt)
        {
            double[] a = r.Amount.Select(x => (double)x).ToArray();
            double ns = Clamp01(a[Ns]), outside = 1.0 - ns;
            Func<int[], double[]> layer = gs =>
            {
                double am = 0.0, b = double.MaxValue, t = double.MinValue, tau = 0.0;
                foreach (int g in gs)
                {
                    if (!(a[g] > 0.0)) continue;
                    am += a[g];
                    b = Math.Min(b, r.BaseM[g] * sv);
                    t = Math.Max(t, r.TopM[g] * sv);
                    tau += a[g] * r.TauE[g];
                }
                return am > 0.0 ? new[] { Math.Min(1.0, am), b, t, tau / am } : new[] { 0.0, 0.0, 0.0, 0.0 };
            };
            double[] hi = layer(new[] { Ci, Cc, Cs }), lo = layer(new[] { St, Sc }), mi = layer(new[] { Ac, As });
            double[] p = { Clamp01(a[Cb]), Clamp01(a[Cu]), hi[0], ns, outside > 1e-9 ? Math.Min(1.0, lo[0] / outside) : 0.0, outside > 1e-9 ? Math.Min(1.0, mi[0] / outside) : 0.0 };
            double[] pb = { r.BaseM[Cb] * sv, r.BaseM[Cu] * sv, hi[1], r.BaseM[Ns] * sv, lo[1], mi[1] };
            double[] pt = { r.TopM[Cb] * sv, r.TopM[Cu] * sv, hi[2], r.TopM[Ns] * sv, lo[2], mi[2] };
            double[] ptau = { r.TauE[Cb], r.TauE[Cu], hi[3], r.TauE[Ns], lo[3], mi[3] };
            Array.Clear(lidar, 0, 3);
            Array.Clear(noAtt, 0, 3);
            Array.Clear(fullAtt, 0, 3);
            int nb = (int)(ColumnTopE / BinE);
            var ext = new double[nb];
            for (int mask = 0; mask < 64; mask++)
            {
                bool nsOn = (mask & 8) != 0;
                if (nsOn && ((mask & 16) != 0 || (mask & 32) != 0)) continue;
                double pr = 1.0;
                for (int q = 0; q < 6; q++)
                {
                    bool on = (mask & (1 << q)) != 0;
                    if ((q == 4 || q == 5) && nsOn) continue;
                    pr *= on ? p[q] : 1.0 - p[q];
                }
                if (!(pr > 0.0)) continue;
                Array.Clear(ext, 0, nb);
                bool any = false;
                int topPart = -1;
                var seen = new bool[3];
                for (int q = 0; q < 6; q++)
                {
                    if ((mask & (1 << q)) == 0 || !(p[q] > 0.0) || !(pt[q] > pb[q])) continue;
                    any = true;
                    if (topPart < 0 || pt[q] > pt[topPart]) topPart = q;
                    double perM = ptau[q] / (pt[q] - pb[q]);
                    for (int k = 0; k < nb; k++)
                    {
                        double z0 = k * BinE, z1 = z0 + BinE;
                        double ov = Math.Min(z1, pt[q]) - Math.Max(z0, pb[q]);
                        if (ov > 0.0) ext[k] += perM * ov;
                    }
                    for (int c = 0; c < 3; c++)
                    {
                        double lo0 = c == 0 ? double.MinValue : (c == 1 ? ClassLowTopE : ClassMidTopE), hi0 = c == 0 ? ClassLowTopE : (c == 1 ? ClassMidTopE : double.MaxValue);
                        if (pt[q] > lo0 && pb[q] < hi0) seen[c] = true;
                    }
                }
                if (!any) continue;
                for (int c = 0; c < 3; c++) if (seen[c]) noAtt[c] += pr;
                fullAtt[ClassOf(pt[topPart] - 1e-6)] += pr;
                var det = new bool[3];
                double cum = 0.0;
                for (int k = nb - 1; k >= 0 && cum < tauAtt; k--)
                {
                    if (ext[k] > 0.0) det[ClassOf(k * BinE + 0.5 * BinE)] = true;
                    cum += ext[k];
                }
                for (int c = 0; c < 3; c++) if (det[c]) lidar[c] += pr;
            }
        }

        // the band mean of f and its bootstrap interval over the key UTs (percentile, 95 %)
        private static void BandStat(Row[] br, int keys, Func<Row, double> f, Random rng, out double mean, out double lo, out double hi)
        {
            var sum = new double[keys];
            var cnt = new int[keys];
            foreach (Row r in br)
            {
                sum[r.Key] += f(r);
                cnt[r.Key]++;
            }
            mean = sum.Sum() / Math.Max(1, cnt.Sum());
            var bs = new double[Boot];
            for (int b = 0; b < Boot; b++)
            {
                double s = 0.0;
                int n = 0;
                for (int k = 0; k < keys; k++)
                {
                    int j = rng.Next(keys);
                    s += sum[j];
                    n += cnt[j];
                }
                bs[b] = s / Math.Max(1, n);
            }
            Array.Sort(bs);
            lo = bs[(int)(0.025 * Boot)];
            hi = bs[(int)(0.975 * Boot) - 1];
        }

        // the mean of the defined entries (NaN when none)
        private static double GateMean(double[] v)
        {
            double s = 0.0;
            int n = 0;
            foreach (double x in v)
                if (!double.IsNaN(x))
                {
                    s += x;
                    n++;
                }
            return n > 0 ? s / n : double.NaN;
        }

        private static string Histogram(IEnumerable<double> values)
        {
            // bins of 0.1 from 0 to 1.2, the last open (>= 1.2): shares
            var h = new int[13];
            int n = 0;
            foreach (double v in values)
            {
                int i = (int)Math.Floor(v * 10.0);
                h[i < 0 ? 0 : (i > 12 ? 12 : i)]++;
                n++;
            }
            return string.Join(" ", h.Select(c => F(c / (double)Math.Max(1, n), "0.00")));
        }

        [TestMethod, TestCategory("Explore")]
        public void TheCoverPerBandAgainstGoccp()
        {
            string ke = Environment.GetEnvironmentVariable("P21C_KEYS");
            int keys = string.IsNullOrEmpty(ke) ? 16 : int.Parse(ke, CultureInfo.InvariantCulture);
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            ReDefinition.Atmospheres.BodyParameters.BodyWeather bw = b.RequiredWeather;
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double sv = b.Sv;
            double[] keyUts = P19RdfTests.KeyUts(keys, 2121);
            var rows = new List<Row>();
            var nodeSamples = new List<double[]>();
            var o = new StringBuilder();
            Action<string> W = line =>
            {
                Console.WriteLine(line);
                o.AppendLine(line);
            };
            for (int k = 0; k < keys; k++)
            {
                double ut = keyUts[k];
                var rng = new Random(2121 + k);
                var pts = new List<Row>();
                var lons = new List<double>();
                for (int bnd = 0; bnd < Bands; bnd++)
                    for (int hemi = 0; hemi < 2; hemi++)
                        for (int i = 0; i < PerBand; i++)
                        {
                            double s0 = Math.Sin(bnd * 10.0 * Math.PI / 180.0), s1 = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0);
                            double lat = Math.Asin(s0 + rng.NextDouble() * (s1 - s0)) * 180.0 / Math.PI * (hemi == 0 ? 1.0 : -1.0);
                            pts.Add(new Row { Band = bnd, Key = k, LatDeg = lat, Rec = new I1Record() });
                            lons.Add(rng.NextDouble() * 360.0 - 180.0);
                        }
                var cache = new RdfGridRasterCache(s);
                var cpu = new RdfGridCpu(s, ut, cache.Get);
                SkeletonSnapshot snap = s.At(ut);
                var nodesUsed = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
                Parallel.For(0, pts.Count, () => new SkeletonSample(), (i, ls, sc) =>
                {
                    Row r = pts[i];
                    int texel = L0Cube.TexelAt(r.LatDeg, lons[i]);
                    double la, lo;
                    P19RdfTests.Arrival(texel, out la, out lo);
                    r.Water = b.WaterAt(la, lo);
                    r.HE = Math.Max(0.0, b.HEffAt(la, lo) * sv);
                    for (int m = 0; m < 3; m++)
                    {
                        int mm = m;
                        r.Rh[m] = Clamp01(RdfGrid.Upsample(texel, bn =>
                        {
                            nodesUsed[bn] = 0;
                            return cpu.NodeDouble(bn, mm);
                        }));
                        double z = RdfReference.ArrivalHeightE(m, r.HE, b.Climate.ZiE(la, r.Water));
                        r.R[m] = r.Rh[m] * RdfToMix(bw, la, z);
                        r.Ncep[m] = NcepRh(la, bw.Column.PressureHpa(la, z), r.Water);
                    }
                    RegimeTexel.Diagnose(s, snap, la, lo, r.Rh[0], r.Rh[1], r.Rh[2], sc, r.Rec, lv);
                    // the diagnosis' boundary-layer column, rebuilt from the same inputs (sc holds the texel's skeleton sample)
                    double tAnom = sc.TAnomK, wf = Clamp01(sc.WarmFront);
                    double t0 = RegimeDiagnosis.ColumnT(bw, la, r.HE, tAnom, wf);
                    double sf = b.SpeedFactor > 0.0 ? b.SpeedFactor : 1.0;
                    double wind0 = Math.Sqrt(sc.WindE[0] * sc.WindE[0] + sc.WindN[0] * sc.WindN[0]) / sf;
                    RegimeDiagnosis.BlColumn bl = RegimeDiagnosis.Bl(bw, b.Climate, la, r.HE, r.Water, t0, tAnom, wf, r.Rh[0], r.Rh[1], wind0, 0.0, 0.0);
                    r.ZiAg = bl.ZiE - r.HE;
                    r.LclAg = bl.ZLclE - r.HE;
                    r.Decoupled = bl.Decoupled;
                    r.RLcl = bl.Ratio(Math.Min(bl.ZLclE, bl.ZiE - 1.0));
                    r.RZi = bl.Ratio(bl.ZiE - 1.0);
                    r.SfcRh = bl.SurfaceRh;
                    r.Au = bl.UpdraftArea();
                    {
                        int sb0, sb1;
                        double st;
                        LinearBands(la, out sb0, out sb1, out st);
                        r.SfcRhNcepOcean = 0.01 * (ClimateTable.SurfaceOceanPct[sb0] + (ClimateTable.SurfaceOceanPct[sb1] - ClimateTable.SurfaceOceanPct[sb0]) * st);
                    }
                    for (int g = 0; g < 2; g++)
                    {
                        double zp = RegimeDiagnosis.HeightOfPressure(bw, la, GateHpa[g]);
                        if (zp <= r.HE)
                        {
                            r.GateD[g] = r.GateRef[g] = r.GateModel[g] = double.NaN;
                            continue;
                        }
                        double tN = BandTable(NcepTOcean, NcepTLand, g, la, r.Water), qN = 1e-3 * BandTable(NcepQOcean, NcepQLand, g, la, r.Water);
                        double qsN = RegimeDiagnosis.QsRef(bw, tN, GateHpa[g]);
                        r.GateRef[g] = qN / qsN;
                        r.GateModel[g] = bl.Q(zp) / qsN;
                        r.GateD[g] = r.GateModel[g] - r.GateRef[g];
                    }
                    r.LatDeg = la * 180.0 / Math.PI;
                    r.Total = r.Rec["total_cover"];
                    LidarView(r.Rec, sv, AttenuationTau, r.Lidar, r.NoAtt, r.FullAtt);
                    return sc;
                }, sc => { });
                rows.AddRange(pts);
                // F3: the traced nodes' values (0-70 deg) for the variance-against-scale measurement
                foreach (int bn in nodesUsed.Keys)
                {
                    double nla, nlo;
                    RdfGrid.NodeLatLon(bn, out nla, out nlo);
                    if (Math.Abs(nla) > 70.0 * Math.PI / 180.0) continue;
                    nodeSamples.Add(new[] { k, nla, nlo, cpu.NodeDouble(bn, 0), cpu.NodeDouble(bn, 1), cpu.NodeDouble(bn, 2) });
                }
                Console.WriteLine("key " + k + " UT " + ut + ": rasters " + cache.Count + ", nodes traced " + cpu.NodesTracedDouble);
                cache.Clear();
            }

            W("P21C cover per band: " + rows.Count + " texels (" + keys + " key UTs, seed 2121, " + PerBand + " per band and hemisphere, area-uniform), gridded RDF 1/9 double "
              + "reference, production diagnosis; s_v " + F(sv, "0.00") + ", L_v body " + F(lv, "0") + " m; lidar attenuation tau " + F(AttenuationTau, "0.0")
              + "; 95 % intervals: bootstrap over the key UTs (" + Boot + ")");
            W("band   | total [95%]         GOCCP  d       | low [95%]           GOCCP  d       | mid [95%]           GOCCP  d       | high [95%]          GOCCP  d       | low no-att/full | mid no-att/full | Sc    St    Cu    Cb    Ns   | water");
            int pass = 0, judged = 0, sure = 0, sureMiss = 0;
            var fails = new List<string>();
            double gT = 0, gL = 0, gM = 0, gH = 0, wsum = 0;
            var brng = new Random(77);
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd).ToArray();
                bool judge = bnd < 7;
                var line = new StringBuilder(((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6));
                var v = new double[4];
                for (int q = 0; q < 4; q++)
                {
                    double mean, lo, hi;
                    int qq = q;
                    BandStat(br, keys, r => r.Cell(qq), brng, out mean, out lo, out hi);
                    v[q] = mean;
                    double g = Goccp[bnd, q], d = mean - g;
                    bool ok = Math.Abs(d) <= 0.05;
                    bool inside = lo >= g - 0.05 && hi <= g + 0.05, outside = hi < g - 0.05 || lo > g + 0.05;
                    if (judge)
                    {
                        judged++;
                        if (ok) pass++;
                        else fails.Add((bnd * 10) + "-" + (bnd * 10 + 10) + " " + ClassName[q] + " " + F(d, "+0.000;-0.000"));
                        if (inside) sure++;
                        if (outside) sureMiss++;
                    }
                    line.Append(" | " + F(mean) + " [" + F(lo) + "," + F(hi) + "] " + F(g) + " " + F(d, "+0.00;-0.00") + (ok ? (inside ? "  " : "~ ") : (outside ? "**" : "* ")));
                }
                Func<int, double> gm = gg => br.Average(r => (double)r.Rec.Amount[gg]);
                line.Append(" | " + F(br.Average(r => r.NoAtt[0]), "0.00") + " / " + F(br.Average(r => r.FullAtt[0]), "0.00") + "     | "
                            + F(br.Average(r => r.NoAtt[1]), "0.00") + " / " + F(br.Average(r => r.FullAtt[1]), "0.00") + "     | " + F(gm(Sc)) + " " + F(gm(St)) + " "
                            + F(gm(Cu)) + " " + F(gm(Cb)) + " " + F(gm(Ns)) + " | " + F(br.Average(r => r.Water), "0.00") + (judge ? "" : "  (not judged: P2 T1 70-90 'not resolved')"));
                W(line.ToString());
                double wb = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0) - Math.Sin(bnd * 10.0 * Math.PI / 180.0);
                gT += wb * v[0];
                gL += wb * v[1];
                gM += wb * v[2];
                gH += wb * v[3];
                wsum += wb;
            }
            W("  (flags: ' ' pass with the interval inside the bar, '~' pass on the point value only, '*' miss on the point value, '**' miss with the interval outside the bar)");
            W("global (band means area-weighted): total " + F(gT / wsum) + " (T1-1 0.68), low " + F(gL / wsum) + " (0.372), mid " + F(gM / wsum) + " (0.182), high " + F(gH / wsum) + " (0.329)");
            W("judged 0-70 deg: " + pass + " of " + judged + " within 0.05 (" + sure + " with the whole interval inside, " + sureMiss + " misses with the whole interval outside); misses: "
              + (fails.Count == 0 ? "none" : string.Join(", ", fails)));

            // ---- THE MOISTURE GATE: RDF r = q / q_s,mix against NCEP (mixed phase), per band and level, water-weighted per texel
            W("");
            W("MOISTURE GATE (RDF r = q/q_s,mix at the level's arrival vs NCEP-1 RH_mix at the same pressure, water-weighted; bar +-0.05):");
            W("band   | low RDF [95%]        NCEP   d       | mid RDF [95%]        NCEP   d       | high RDF [95%]       NCEP   d       | RH_rdf l/m/h (RDF's own RH)");
            int gatePass = 0, gateN = 0;
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd).ToArray();
                var line = new StringBuilder(((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6));
                for (int m = 0; m < 3; m++)
                {
                    double mean, lo, hi, nc;
                    int mm = m;
                    if (m == 0)
                    {
                        // THE LOW LEVEL ON THE DIAGNOSIS' OWN PROFILE (F1): q at the 925 and 850 hPa heights over NCEP's q_s,mix there, against
                        // NCEP's q over the same q_s (texels whose 925 / 850 hPa height is below ground skip that level)
                        Func<Row, double> model = r => GateMean(r.GateModel), refv = r => GateMean(r.GateRef);
                        Row[] ok0 = br.Where(r => !double.IsNaN(GateMean(r.GateModel))).ToArray();
                        BandStat(ok0, keys, model, brng, out mean, out lo, out hi);
                        nc = ok0.Average(refv);
                    }
                    else
                    {
                        BandStat(br, keys, r => r.R[mm], brng, out mean, out lo, out hi);
                        nc = br.Average(r => r.Ncep[mm]);
                    }
                    double d = mean - nc;
                    bool ok = Math.Abs(d) <= 0.05;
                    if (bnd < 7)
                    {
                        gateN++;
                        if (ok) gatePass++;
                    }
                    line.Append(" | " + F(mean) + " [" + F(lo) + "," + F(hi) + "] " + F(nc) + " " + F(d, "+0.00;-0.00") + (ok ? "  " : "* "));
                }
                line.Append(" | " + F(br.Average(r => r.Rh[0]), "0.00") + "/" + F(br.Average(r => r.Rh[1]), "0.00") + "/" + F(br.Average(r => r.Rh[2]), "0.00"));
                W(line.ToString());
            }
            W("moisture gate 0-70 deg: " + gatePass + " of " + gateN + " band-levels within 0.05 (low: the diagnosis' BL profile's q at 925 / 850 hPa vs NCEP q, as q / q_s,mix(T_NCEP))");
            W("  level-0 RDF arrival r (q / q_s,mix at h + 1 km in the column; inside z_i the BL air mass' q, not an RH of a height) vs NCEP there: "
              + string.Join(", ", Enumerable.Range(0, 7).Select(bb => (bb * 10) + "-" + (bb * 10 + 10) + " " + F(rows.Where(r => r.Band == bb).Average(r => r.R[0]), "0.00") + "/"
                                                                      + F(rows.Where(r => r.Band == bb).Average(r => r.Ncep[0]), "0.00"))));
            // THE OCEAN SURFACE-RH GATE (D-P21C-3 (2); P21C-LOWCLOSURE-CHECK 4): over water (texel water share > 0.5) the BL column's surface-
            // air RH, q_BL / q_s,mix(T_0), an OUTPUT of the bulk budget, against NCEP-1's sigma-0.995 ocean RH (ClimateTable.SurfaceOceanPct,
            // mixed phase; linear between band centres); bar +-0.05 [CLAUDE, as the moisture gate]
            W("OCEAN SURFACE-RH GATE (water > 0.5: model q_BL / q_s,mix(T_0) vs NCEP sigma-0.995 ocean RH; bar +-0.05):");
            int sfcPass = 0;
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Row[] bo = rows.Where(r => r.Band == bnd && r.Water > 0.5).ToArray();
                if (bo.Length == 0) continue;
                double mean, lo, hi;
                BandStat(bo, keys, r => r.SfcRh, brng, out mean, out lo, out hi);
                double nc = bo.Average(r => r.SfcRhNcepOcean), d = mean - nc;
                bool ok = Math.Abs(d) <= 0.05;
                if (bnd < 7 && ok) sfcPass++;
                W("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " n " + bo.Length + ": model " + F(mean) + " [" + F(lo) + "," + F(hi) + "] NCEP " + F(nc) + " d "
                  + F(d, "+0.00;-0.00") + (ok ? "" : " *") + (bnd < 7 ? "" : " (not judged)"));
            }
            W("ocean surface-RH gate 0-70 deg: " + sfcPass + " of 7 bands within 0.05");
            W("");
            W("BOUNDARY-LAYER COLUMN per band (means): z_i above ground, LCL above ground, decoupled share D, r at the LCL (cloud base) and just below z_i; share of texels r >= 0.95 at each");
            for (int bnd = 0; bnd < 7; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd).ToArray();
                W("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " z_i " + F(br.Average(r => r.ZiAg), "0") + " m, LCL " + F(br.Average(r => r.LclAg), "0") + " m, D "
                  + F(br.Average(r => r.Decoupled), "0.00") + ", a_u2 " + F(br.Average(r => r.Au), "0.0000") + ", r(LCL) " + F(br.Average(r => r.RLcl), "0.000") + " [>=0.95: " + F(br.Count(r => r.RLcl >= 0.95) / (double)br.Length, "0.00")
                  + "], r(z_i) " + F(br.Average(r => r.RZi), "0.000") + " [>=0.95: " + F(br.Count(r => r.RZi >= 0.95) / (double)br.Length, "0.00") + "]"
                  + "; gate 925/850 model " + F(br.Where(r => !double.IsNaN(r.GateModel[0])).DefaultIfEmpty().Average(r => r == null ? double.NaN : r.GateModel[0]), "0.00") + "/"
                  + F(br.Where(r => !double.IsNaN(r.GateModel[1])).DefaultIfEmpty().Average(r => r == null ? double.NaN : r.GateModel[1]), "0.00") + " NCEP "
                  + F(br.Where(r => !double.IsNaN(r.GateRef[0])).DefaultIfEmpty().Average(r => r == null ? double.NaN : r.GateRef[0]), "0.00") + "/"
                  + F(br.Where(r => !double.IsNaN(r.GateRef[1])).DefaultIfEmpty().Average(r => r == null ? double.NaN : r.GateRef[1]), "0.00"));
            }

            // ---- per-level histograms (0-70 deg): RH_rdf (the RDF's own RH) and r = q / q_s,mix, bins of 0.1 from 0 to 1.2 (last >= 1.2)
            W("");
            W("HISTOGRAMS per band and level, shares per bin [0,0.1) ... [1.1,1.2) [>=1.2]:");
            for (int bnd = 0; bnd < 7; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd).ToArray();
                for (int m = 0; m < 3; m++)
                {
                    int mm = m;
                    W(((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " " + new[] { "low ", "mid ", "high" }[m] + " RH_rdf " + Histogram(br.Select(r => r.Rh[mm]))
                      + " | r_mix " + Histogram(br.Select(r => r.R[mm])));
                }
            }

            // the low regimes over water: Cu-dominated (Cu > Sc + St and low cloud > 0.05) and Sc/St-dominated texels per band
            W("");
            W("low regime over water (water > 0.5): share of texels Cu-dominated / Sc+St-dominated (low cloud > 0.05)");
            for (int bnd = 0; bnd < Bands; bnd++)
            {
                Row[] br = rows.Where(r => r.Band == bnd && r.Water > 0.5).ToArray();
                if (br.Length == 0) continue;
                double cuDom = br.Count(r => r.Rec.Amount[Cu] + r.Rec.Amount[Sc] + r.Rec.Amount[St] > 0.05f && r.Rec.Amount[Cu] > r.Rec.Amount[Sc] + r.Rec.Amount[St]) / (double)br.Length;
                double scDom = br.Count(r => r.Rec.Amount[Cu] + r.Rec.Amount[Sc] + r.Rec.Amount[St] > 0.05f && r.Rec.Amount[Cu] <= r.Rec.Amount[Sc] + r.Rec.Amount[St]) / (double)br.Length;
                W("  " + ((bnd * 10) + "-" + (bnd * 10 + 10)).PadRight(6) + " n " + br.Length + ": Cu-dominated " + F(cuDom, "0.00") + ", Sc/St-dominated " + F(scDom, "0.00")
                  + "; mean EIS " + F(br.Average(r => (double)r.Rec["eis"]), "0.0") + " K, BL depth " + F(br.Average(r => (double)r.Rec["bl_depth"]) * sv, "0") + " m ref");
            }
            W("genus means (area-weighted by band): " + string.Join(", ", Enumerable.Range(0, 10).Select(g =>
            {
                double acc = 0;
                for (int bnd = 0; bnd < Bands; bnd++)
                {
                    double wb = Math.Sin((bnd + 1) * 10.0 * Math.PI / 180.0) - Math.Sin(bnd * 10.0 * Math.PI / 180.0);
                    acc += wb * rows.Where(r => r.Band == bnd).Average(r => (double)r.Rec.Amount[g]);
                }
                return Genus[g] + " " + F(acc / wsum);
            })));
            // ---- F3: THE FIELD'S VARIANCE AGAINST SCALE. Structure function D(d) = 1/2 <(r_i - r_j)^2> of the RDF node values (r = q /
            // q_s,mix, the closure's quantity) over node pairs of one key UT at great-circle distance d (Earth-eq km = angle x 6 371 km), both
            // within 0-70 deg and |dlat| <= 5 deg (to keep the zonal-mean gradient out). A k^-2 spectrum (Quaas et al. 2012 ECMWF workshop
            // pp. 95-96: exponents -1.9..-2.1) gives D growing linearly with d; a field that lacks the variance below a scale L_eff follows
            // D = c (d - d0) at d >> L_eff with d0 of the order of L_eff [CLAUDE: the definition of the field's effective scale]. Fit on the
            // bins d >= 280 km, count-weighted.
            {
                double[] edges = { 100, 140, 200, 280, 400, 560, 800, 1130, 1600 };
                int nbins = edges.Length - 1;
                var sum = new double[3, nbins];
                var cnt = new long[nbins];
                foreach (var grp in nodeSamples.GroupBy(v => (int)v[0]))
                {
                    double[][] a = grp.ToArray();
                    int n = a.Length;
                    var ux = new double[n];
                    var uy = new double[n];
                    var uz = new double[n];
                    for (int i = 0; i < n; i++)
                    {
                        double cl = Math.Cos(a[i][1]);
                        ux[i] = cl * Math.Cos(a[i][2]);
                        uy[i] = cl * Math.Sin(a[i][2]);
                        uz[i] = Math.Sin(a[i][1]);
                    }
                    double maxLat = 5.0 * Math.PI / 180.0;
                    for (int i = 0; i < n; i++)
                        for (int j = i + 1; j < n; j++)
                        {
                            if (Math.Abs(a[i][1] - a[j][1]) > maxLat) continue;
                            double c = ux[i] * ux[j] + uy[i] * uy[j] + uz[i] * uz[j];
                            double dkm = Math.Acos(Math.Max(-1.0, Math.Min(1.0, c))) * 6371.0;
                            if (dkm < edges[0] || dkm >= edges[nbins]) continue;
                            int bi = 0;
                            while (dkm >= edges[bi + 1]) bi++;
                            cnt[bi]++;
                            for (int m = 0; m < 3; m++)
                            {
                                double dr = a[i][3 + m] - a[j][3 + m];
                                sum[m, bi] += 0.5 * dr * dr;
                            }
                        }
                }
                W("");
                W("F3 FIELD VARIANCE AGAINST SCALE (RDF nodes, 0-70 deg, |dlat| <= 5 deg): D(d) = 1/2 <dr^2> per distance bin (Earth-eq km), levels low / mid / high");
                var fitL = new double[3];
                for (int m = 0; m < 3; m++)
                {
                    var line = new StringBuilder("  " + new[] { "low ", "mid ", "high" }[m] + ":");
                    double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                    for (int bi = 0; bi < nbins; bi++)
                    {
                        double dc = Math.Sqrt(edges[bi] * edges[bi + 1]);
                        double dv = cnt[bi] > 0 ? sum[m, bi] / cnt[bi] : double.NaN;
                        line.Append(" " + F(dc, "0") + ":" + F(dv, "0.00000") + "(n" + cnt[bi] + ")");
                        if (dc >= 280.0 && cnt[bi] > 0)
                        {
                            double wgt = cnt[bi];
                            sw += wgt;
                            sx += wgt * dc;
                            sy += wgt * dv;
                            sxx += wgt * dc * dc;
                            sxy += wgt * dc * dv;
                        }
                    }
                    double slope = (sw * sxy - sx * sy) / (sw * sxx - sx * sx), icept = (sy - slope * sx) / sw;
                    fitL[m] = -icept / slope;
                    line.Append(" | fit D = c (d - d0): c " + F(slope, "0.00e+0") + " per km, d0 = L_eff " + F(fitL[m], "0") + " km -> A_L = 17 sqrt(60 / L_eff) = "
                                + F(fitL[m] > 0 ? 17.0 * Math.Sqrt(60.0 / fitL[m]) : double.NaN, "0.0"));
                    W(line.ToString());
                }
            }

            string path = Environment.GetEnvironmentVariable("P21C_OUT");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, o.ToString());
        }
    }
}
