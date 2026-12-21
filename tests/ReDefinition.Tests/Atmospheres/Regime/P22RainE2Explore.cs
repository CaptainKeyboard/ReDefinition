using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P22 ROUND 2, E2 (D-P22-R2-2, DESIGN-CHECK-REV3.md R6): the T1-3 prediction THROUGH THE C# TWIN on the design's frozen sample (the
    // round-1 acquisition's 480 random key UTs x 1 080 texels: 9 bands x 2 hemispheres x 60, equal-area in each band; P22CoverExplore /
    // cover_player.py / predict_rev3.py): per key the player body's skeleton at the key UT (P22CatalogueExplore.PlayerSkeleton: the
    // P22 terrain cache, seed 0x5EED), the alive cell list and its pack, and per texel RegimeTexel.Diagnose with the RDF arrival RH of the
    // round-1 keyframe (its I1 record's rh bytes, 1/255). Operator (the design's): texel-mean rate >= 0.2 mm/h, 60S-60N, area-weighted per
    // band. Also T1-1 (global total cover), the per-band wet share and amount, the parts and the cell overflow. Needs the main checkout's
    // build/WeatherPlayer/p22-batch0*-keys/cover-player.f64, .local/work/s0/p22-1703/packed.npy and .local/work/s0/terrain (Inconclusive
    // without). Writes .local/work/s0/p22-round2/e2/e2.csv and e2-summary.txt (or into P22_E2_OUT).
    [TestClass]
    public class P22RainE2Explore
    {
        private const int Keys = 480, Rows = 1080, Columns = 39, PerBand = 60;
        internal const ulong TerrainKey = 0xF5FD87EF3C5688BBUL;

        private static string MainRoot()
        {
            string d = AppContext.BaseDirectory;
            while (d != null && !Directory.Exists(Path.Combine(d, ".local", "work", "s0", "p22-1703"))) d = Path.GetDirectoryName(d);
            return d;
        }

        private static Skel PlayerSkeleton(string root)
        {
            string path = TerrainRasterCache.HomeFile(Path.Combine(root, ".local", "work", "s0", "terrain"));
            if (path == null) Assert.Inconclusive("the P22 WeatherPlayer terrain cache is required");
            TerrainRasterCache.Entry entry;
            string why;
            Assert.IsTrue(TerrainRasterCache.TryLoad(path, out entry, out why), why);
            Assert.AreEqual(TerrainKey, entry.Key);
            var sheet = ScaleSheet.ForHomeBody(600000, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            entry.Raster.Derive(sheet);
            return new Skel(new SkeletonBody(sheet, 600000, 0, 9203544.6, 0x5EEDUL, entry.Raster, true, Modularity.StockBodies.Weather("Kerbin")));
        }

        private static string F(double v, string f = "0.0000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        // cover_player.py error(): eight contiguous 30-reference-day batches, ratio residuals
        private static double Se(double[] x, double[] keys, double day)
        {
            double mean = x.Average(), sum = 0.0;
            for (int b = 0; b < 8; b++)
            {
                double s = 0.0;
                for (int i = 0; i < x.Length; i++)
                    if ((int)((keys[i] - 9999600.0) / day / 30.0) == b) s += x[i] - mean;
                sum += s * s;
            }
            return Math.Sqrt(sum * 8.0 / 7.0) / x.Length;
        }

        [TestMethod, TestCategory("Explore")]
        public void PredictTheRainAreaThroughTheCSharpTwin()
        {
            string root = MainRoot();
            if (root == null) Assert.Inconclusive("the main checkout's .local/work/s0 is required");
            string build = Path.Combine(root, "build", "WeatherPlayer");
            string npy = Path.Combine(root, ".local", "work", "s0", "p22-1703", "packed.npy");
            if (!File.Exists(npy) || !File.Exists(Path.Combine(build, "p22-batch07-keys", "cover-player.f64"))) Assert.Inconclusive("round-1 sample missing");
            Skel sk = PlayerSkeleton(root);
            SkeletonBody body = sk.Body;
            double day = 86400.0 / body.St;
            double lv = CoverUnion.DecorrelationLengthM(body.Sheet);
            // the sample: rows (ut, band, lat, lon, texel, water, total cover, ...) and the packed records
            var rows = new double[Keys * Rows * Columns];
            for (int k = 0; k < 8; k++)
            {
                byte[] raw = File.ReadAllBytes(Path.Combine(build, "p22-batch" + k.ToString("00") + "-keys", "cover-player.f64"));
                Assert.AreEqual(60L * Rows * Columns * 8, raw.LongLength);
                Buffer.BlockCopy(raw, 0, rows, k * 60 * Rows * Columns * 8, raw.Length);
            }
            byte[] npyBytes = File.ReadAllBytes(npy);
            int header = Array.IndexOf(npyBytes, (byte)'\n') + 1;
            Assert.AreEqual((long)Keys * Rows * I1Layout.StrideBytes, npyBytes.LongLength - header);
            double[] area = Enumerable.Range(0, 9).Select(b => Math.Sin((b + 1) * Math.PI / 18) - Math.Sin(b * Math.PI / 18)).ToArray();
            double area60 = area.Take(6).Sum();
            var keyUt = new double[Keys];
            var wet = new double[Keys];
            var wetOld = new double[Keys];
            var cover = new double[Keys];
            var coverOld = new double[Keys];
            var rainArea = new double[Keys];
            var mmGlobe = new double[Keys];
            var bandWet = new double[6];
            var bandMm = new double[9];
            var bandMmKey = new double[9][];
            for (int b = 0; b < 9; b++) bandMmKey[b] = new double[Keys];
            var bandPartMm = new double[9, 4];
            var bandQ = new double[9];
            var bandT = new double[9];
            var partsAlone = new double[5];   // Ns+drizzle, organised Cb, cells, Cu, (all)
            var partsMm = new double[5];
            int overflowKeys = 0, maxList = 0, maxItems = 0;
            long cellsSum = 0;
            var list = new WeatherCellList(sk);
            var pack = new CellSteeringPack();
            var csv = new StringBuilder("ut,wet60,wet60_round1,cover,cover_round1,rain_area60,mm_day,cells,list,overflow\n");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int k = 0; k < Keys; k++)
            {
                double ut = rows[(long)k * Rows * Columns];
                keyUt[k] = ut;
                SkeletonSnapshot snap = sk.At(ut);
                list.At(ut, snap);
                list.Forget(ut);
                pack.Build(list, body, L0Cube.N, ut);
                if (!pack.Fits) overflowKeys++;
                maxList = Math.Max(maxList, list.Count + list.Overflow);
                maxItems = Math.Max(maxItems, pack.Items);
                cellsSum += pack.Count;
                var rate = new double[Rows];
                var tc = new double[Rows];
                var ra = new double[Rows];
                var part = new double[Rows, 4];
                var q = new double[Rows];
                var t0 = new double[Rows];
                Parallel.For(0, Rows, () => new SkeletonSample(), (i, st, sc) =>
                {
                    long o = ((long)k * Rows + i) * Columns;
                    int texel = (int)rows[o + 4];
                    long po = header + ((long)k * Rows + i) * I1Layout.StrideBytes;
                    // the sample's integrity: its amounts are the record's bytes (cover_player / predict_rev3 assert the same)
                    for (int g = 0; g < 10; g++)
                        if (Math.Abs(rows[o + 8 + g] - npyBytes[po + I1Layout.AmountOffset + g] / 255.0) > 1e-6) throw new InvalidDataException("sample / record mismatch");
                    double lat, lon;
                    P19RdfTestsArrival(texel, out lat, out lon);
                    double rhL = npyBytes[po + 107] / 255.0, rhM = npyBytes[po + 108] / 255.0, rhH = npyBytes[po + 109] / 255.0;
                    var rec = new I1Record();
                    var rain = new RainParts();
                    RegimeTexel.Diagnose(sk, snap, lat, lon, rhL, rhM, rhH, sc, rec, lv, rain, null, null, pack);
                    rate[i] = rec["precip_rate"];
                    tc[i] = rec["total_cover"];
                    ra[i] = RegimeDiagnosis.RainArea(rec.Amount, rain, CellSteering.RainThresholdMmH);
                    double[] r = rain.InCloudRate;
                    CellSteer cs = CellSteering.Gather(pack, lat, lon);
                    part[i, 0] = r[RegimeDiagnosis.Ns] * rec.Amount[RegimeDiagnosis.Ns] + r[RegimeDiagnosis.Sc] * rec.Amount[RegimeDiagnosis.Sc]
                                 + r[RegimeDiagnosis.St] * rec.Amount[RegimeDiagnosis.St];
                    part[i, 1] = r[RegimeDiagnosis.Cb] * rain.CbShare;
                    part[i, 2] = cs.ConvMmH + cs.StratMmH;
                    part[i, 3] = r[RegimeDiagnosis.Cu] * rec.Amount[RegimeDiagnosis.Cu];
                    // the column moisture of the Kerbin row: q_s at the surface air's T (the body's column at the texel, no anomaly) and T0
                    double hE = Math.Max(0.0, body.HEffAt(lat, lon) * body.Sv);
                    double tk = RegimeDiagnosis.ColumnT(body.RequiredWeather, lat, hE, 0.0, 0.0);
                    q[i] = RegimeDiagnosis.Qs(body.RequiredWeather, tk, RegimeDiagnosis.PressureHpa(body.RequiredWeather, lat, hE));
                    t0[i] = rec["t_surface"];
                    return sc;
                }, sc => { });
                double w60 = 0.0, w60old = 0.0, c = 0.0, cOld = 0.0, a60 = 0.0, mm = 0.0;
                for (int i = 0; i < Rows; i++)
                {
                    long o = ((long)k * Rows + i) * Columns;
                    int band = (int)rows[o + 1];
                    long po = header + ((long)k * Rows + i) * I1Layout.StrideBytes;
                    double oldRate = HalfToDouble(npyBytes[po + 82], npyBytes[po + 83]);
                    double wBand = area[band] / (2 * PerBand);
                    c += wBand * tc[i];
                    cOld += wBand * rows[o + 6];
                    mm += wBand * rate[i] * 24.0;
                    bandMm[band] += rate[i] * 24.0 / (2 * PerBand) / Keys;
                    bandMmKey[band][k] += rate[i] * 24.0 / (2 * PerBand);
                    for (int p = 0; p < 4; p++) bandPartMm[band, p] += part[i, p] * 24.0 / (2 * PerBand) / Keys;
                    bandQ[band] += q[i] / (2 * PerBand) / Keys;
                    bandT[band] += t0[i] / (2 * PerBand) / Keys;
                    if (band < 6)
                    {
                        double w6 = wBand / area60;
                        if (rate[i] >= 0.2) w60 += w6;
                        if (oldRate >= 0.2) w60old += w6;
                        a60 += w6 * ra[i];
                        if (rate[i] >= 0.2) bandWet[band] += 1.0 / (2 * PerBand) / Keys;
                        for (int p = 0; p < 4; p++)
                            if (part[i, p] >= 0.2) partsAlone[p] += w6 / Keys;
                    }
                    for (int p = 0; p < 4; p++) partsMm[p] += wBand * part[i, p] * 24.0 / Keys;
                }
                wet[k] = w60;
                wetOld[k] = w60old;
                cover[k] = c;
                coverOld[k] = cOld;
                rainArea[k] = a60;
                mmGlobe[k] = mm;
                csv.Append(string.Join(",", new[] { F(ut, "0"), F(w60, "0.00000"), F(w60old, "0.00000"), F(c, "0.00000"), F(cOld, "0.00000"), F(a60, "0.00000"),
                    F(mm, "0.0000"), pack.Count.ToString(CultureInfo.InvariantCulture), (list.Count + list.Overflow).ToString(CultureInfo.InvariantCulture),
                    (pack.ListOverflow + pack.ItemOverflow).ToString(CultureInfo.InvariantCulture) })).Append('\n');
                if (k % 60 == 59) Console.WriteLine("key " + (k + 1) + " / " + Keys + ", " + F(watch.Elapsed.TotalSeconds, "0") + " s");
            }
            var s = new StringBuilder();
            s.AppendLine("P22 round 2 E2 through the C# twin (480 keys x 1 080 texels; texel-mean rate >= 0.2 mm/h, 60S-60N, area-weighted)");
            s.AppendLine("T1-3 wet60 " + F(wet.Average()) + " (SE " + F(Se(wet, keyUt, day)) + ", keys " + F(wet.Min(), "0.000") + "-" + F(wet.Max(), "0.000")
                         + "); band .039-.099; round-1 records through the same operator " + F(wetOld.Average()));
            s.AppendLine("raining AREA (in-cloud >= 0.2 shares, RainArea) 60S-60N " + F(rainArea.Average()));
            s.AppendLine("T1-1 total cover " + F(cover.Average()) + " (SE " + F(Se(cover, keyUt, day)) + "); round-1 records " + F(coverOld.Average()) + "; band .63-.73");
            s.AppendLine("global amount " + F(mmGlobe.Average(), "0.00") + " mm/day; parts (mm/day): Ns+drizzle " + F(partsMm[0], "0.00") + ", organised Cb "
                         + F(partsMm[1], "0.00") + ", cells " + F(partsMm[2], "0.00") + ", Cu " + F(partsMm[3], "0.00"));
            s.AppendLine("parts alone >= 0.2 (60S-60N): Ns+drizzle " + F(partsAlone[0]) + ", organised Cb " + F(partsAlone[1]) + ", cells " + F(partsAlone[2])
                         + ", Cu " + F(partsAlone[3]));
            s.AppendLine("cells: mean alive deep " + F(cellsSum / (double)Keys, "0") + ", largest list " + maxList + " (capacity " + WeatherCellList.Capacity
                         + "), largest tile items " + maxItems + " (capacity " + CellSteeringPack.ItemCapacity + "), keys refused " + overflowKeys);
            s.AppendLine("band   wet     mm/day (SE)    Ns+dr  orgCb  cells  Cu    q_s(T0) g/kg  T0 C");
            for (int b = 0; b < 9; b++)
                s.AppendLine((10 * b).ToString("00") + "-" + (10 * b + 10).ToString("00") + "  " + (b < 6 ? F(bandWet[b]) : "  -   ") + "  " + F(bandMm[b], "0.00")
                             + " (" + F(Se(bandMmKey[b], keyUt, day), "0.00") + ")    " + F(bandPartMm[b, 0], "0.00") + "   " + F(bandPartMm[b, 1], "0.00") + "   "
                             + F(bandPartMm[b, 2], "0.00") + "   " + F(bandPartMm[b, 3], "0.00") + "  " + F(1000.0 * bandQ[b], "0.00") + "        " + F(bandT[b], "0.0"));
            // the Kerbin row (D-P22-R2-2 / R4): the band amount must not rise as the column moisture falls; the 40-50 -> 50-60 step with its
            // paired SE (the same keys)
            var d56 = Enumerable.Range(0, Keys).Select(k => bandMmKey[5][k] - bandMmKey[4][k]).ToArray();
            s.AppendLine("Kerbin row: 50-60 minus 40-50 amount " + F(d56.Average(), "0.000") + " mm/day (paired SE " + F(Se(d56, keyUt, day), "0.000") + ")");
            Console.WriteLine(s.ToString());
            // P22_E2_OUT redirects the output (a later package's before / after runs keep the round-2 record untouched)
            string outDir = Environment.GetEnvironmentVariable("P22_E2_OUT");
            if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(root, ".local", "work", "s0", "p22-round2", "e2");
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "e2.csv"), csv.ToString());
            File.WriteAllText(Path.Combine(outDir, "e2-summary.txt"), s.ToString());
        }

        private static void P19RdfTestsArrival(int texel, out double lat, out double lon)
        {
            ReDefinition.Tests.Atmospheres.MoistureTests.P19RdfTests.Arrival(texel, out lat, out lon);
        }

        private static double HalfToDouble(byte lo, byte hi)
        {
            int h = lo | (hi << 8);
            int sign = (h >> 15) & 1, exp = (h >> 10) & 0x1f, man = h & 0x3ff;
            double v = exp == 0 ? man / 1024.0 * Math.Pow(2, -14) : exp == 31 ? double.PositiveInfinity : (1.0 + man / 1024.0) * Math.Pow(2, exp - 15);
            return sign == 1 ? -v : v;
        }
    }
}
