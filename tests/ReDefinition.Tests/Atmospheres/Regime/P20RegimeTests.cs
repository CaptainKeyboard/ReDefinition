using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
    // inside the namespace: a referenced game assembly has a global-namespace Trajectory
    using ReDefinition.Atmospheres.Advection;

    // S0 P20a THE REGIME DIAGNOSIS ON THE GENERATOR (S0-PLAN P20 Out "10 genera amount / base / top / tau_E, precipitation with rain / snow
    // fraction, fog") AND P19'S TWO OPEN BARS WHERE THEY MATTER (S0-PLAN P20 ADDED 12-12, D-P19-3): parity CPU vs GPU <= 0.01 PER CLOUD
    // AMOUNT (P2 T2), here as the float twin's prediction (the GPU run is the player's p20-amount-parity), and the step accuracy judged by its
    // effect on the amounts. Kerbin with the home raster (P11), s_v 3.5. One fixture: 3 key UTs x 600 texels, the double RDF (production
    // schedule), the float twin of the GPU trace, and the halved schedule at exact UTs (the step-doubling reference).
    [TestClass]
    public class P20RegimeTests
    {
        private const int KeyCount = 3, PerKey = 600;

        private sealed class Fixture
        {
            internal double[] KeyUt;
            internal int[] Texel;
            internal double[] Dbl, Flt, Half; // RH per (key x PerKey + i) x 3 + level
            internal I1Record[] RecDbl, RecFlt, RecHalf;
            internal RainParts[] RateDbl; // the rain breakdown (in-cloud rates per genus) of RecDbl
        }

        private static Fixture fixture;
        private static readonly object Gate = new object();

        private static Fixture Build()
        {
            lock (Gate)
            {
                if (fixture != null) return fixture;
                Skeleton s = P19RdfTests.Kerbin();
                SkeletonBody b = s.Body;
                RdfSchedule sch = RdfSchedule.GridL0(b.St), half = sch.Halved();
                float[] bc = RdfPack.Body(b);
                double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
                var f = new Fixture { KeyUt = P19RdfTests.KeyUts(KeyCount, 2020), Texel = new int[KeyCount * PerKey] };
                int n = KeyCount * PerKey;
                f.Dbl = new double[n * 3];
                f.Flt = new double[n * 3];
                f.Half = new double[n * 3];
                f.RecDbl = new I1Record[n];
                f.RecFlt = new I1Record[n];
                f.RecHalf = new I1Record[n];
                f.RateDbl = new RainParts[n];
                var rng = new Random(2020);
                for (int i = 0; i < n; i++) f.Texel[i] = rng.Next(L0Cube.Count);
                for (int k = 0; k < KeyCount; k++)
                {
                    double keyUt = f.KeyUt[k];
                    int mt, mh, mc, mm;
                    bool of;
                    float[] slots = P19RdfTests.PackKeyframe(s, sch, keyUt, out mt, out mh, out mc, out mm, out of);
                    Assert.IsFalse(of);
                    var dbl = new SkeletonRdfField(s, sch, keyUt, false);
                    var refr = new SkeletonRdfField(s, half, keyUt, true);
                    dbl.Prepare();
                    refr.Prepare();
                    var flt = new RdfTraceFloat(b, slots, bc, sch, RdfKeyframePlan.LatticeOf(keyUt));
                    SkeletonSnapshot snap = s.At(keyUt);
                    int kk = k;
                    Parallel.For(0, PerKey, j =>
                    {
                        int i = kk * PerKey + j;
                        double lat, lon;
                        P19RdfTests.Arrival(f.Texel[i], out lat, out lon);
                        for (int m = 0; m < 3; m++)
                        {
                            f.Dbl[i * 3 + m] = RdfTrace.Trace(dbl, sch, b.Sv, b.St, b.RadiusM, lat, lon, m).Rh;
                            f.Half[i * 3 + m] = RdfTrace.Trace(refr, half, b.Sv, b.St, b.RadiusM, lat, lon, m).Rh;
                            float oLat, oLon;
                            int extra;
                            f.Flt[i * 3 + m] = flt.Trace((float)lat, (float)lon, m, out oLat, out oLon, out extra);
                        }
                        var scratch = new SkeletonSample();
                        f.RecDbl[i] = new I1Record();
                        f.RecFlt[i] = new I1Record();
                        f.RecHalf[i] = new I1Record();
                        f.RateDbl[i] = new RainParts();
                        RegimeTexel.Diagnose(s, snap, lat, lon, f.Dbl[i * 3], f.Dbl[i * 3 + 1], f.Dbl[i * 3 + 2], scratch, f.RecDbl[i], lv, f.RateDbl[i]);
                        RegimeTexel.Diagnose(s, snap, lat, lon, f.Flt[i * 3], f.Flt[i * 3 + 1], f.Flt[i * 3 + 2], scratch, f.RecFlt[i], lv);
                        RegimeTexel.Diagnose(s, snap, lat, lon, f.Half[i * 3], f.Half[i * 3 + 1], f.Half[i * 3 + 2], scratch, f.RecHalf[i], lv);
                    });
                }
                return fixture = f;
            }
        }

        private static readonly string[] Names = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

        private static string F(double v, string fmt = "0.0000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        // the per-quantity differences between two record sets: the 10 amounts, the total cover, the precipitation rate (mm/h)
        internal static double[][] Differences(I1Record[] a, I1Record[] b)
        {
            var d = new double[12][];
            for (int q = 0; q < 12; q++) d[q] = new double[a.Length];
            for (int i = 0; i < a.Length; i++)
            {
                for (int g = 0; g < 10; g++) d[g][i] = Math.Abs(a[i].Amount[g] - b[i].Amount[g]);
                d[10][i] = Math.Abs(a[i]["total_cover"] - b[i]["total_cover"]);
                d[11][i] = Math.Abs(a[i]["precip_rate"] - b[i]["precip_rate"]);
            }
            return d;
        }

        internal static string Table(double[][] d, out double maxAmount)
        {
            var lines = new List<string>();
            maxAmount = 0.0;
            for (int q = 0; q < 12; q++)
            {
                double[] s = (double[])d[q].Clone();
                Array.Sort(s);
                string name = q < 10 ? Names[q] : (q == 10 ? "total" : "precip mm/h");
                lines.Add("  " + name + ": max " + F(s[s.Length - 1]) + ", p99 " + F(s[(int)(0.99 * (s.Length - 1))]) + ", mean " + F(s.Average(), "0.000000")
                          + ", > 0.01: " + s.Count(v => v > 0.01) + ", > 0.05: " + s.Count(v => v > 0.05));
                if (q < 11) maxAmount = Math.Max(maxAmount, s[s.Length - 1]);
            }
            return string.Join(Environment.NewLine, lines);
        }

        // the column cover of the genera whose layer reaches into GOCCP class c (0: below 3.2 km Earth, 1: 3.2-6.5, 2: above 6.5)
        internal static double ClassCover(I1Record r, int c, double sv, double lvBody)
        {
            double lo = c == 0 ? double.MinValue : (c == 1 ? 3200.0 : 6500.0), hi = c == 0 ? 3200.0 : (c == 1 ? 6500.0 : double.MaxValue);
            var a = new double[10];
            var b = new double[10];
            var t = new double[10];
            for (int g = 0; g < 10; g++)
            {
                b[g] = r.BaseM[g];
                t[g] = r.TopM[g];
                double be = r.BaseM[g] * sv, te = r.TopM[g] * sv;
                a[g] = te > lo && be < hi ? r.Amount[g] : 0.0;
            }
            return OverlapRule.ColumnCoverRef(a, b, t, lvBody);
        }

        // ================================================================ the diagnosis itself

        // bounds, consistency and purity of every record; the global means beside the sourced targets (information: T1 is P22's)
        [TestMethod]
        public void TheDiagnosisIsBoundedConsistentAndPure()
        {
            Fixture f = Build();
            int n = f.RecDbl.Length;
            var mean = new double[10];
            double total = 0.0, rainArea = 0.0, rainAll = 0.0, rainMeanCount = 0.0;
            int lowLat = 0;
            var cls = new double[3];
            Skeleton sk0 = P19RdfTests.Kerbin();
            double sv = sk0.Body.Sv, lvBody = CoverUnion.DecorrelationLengthM(sk0.Body.Sheet);
            for (int i = 0; i < n; i++)
            {
                I1Record r = f.RecDbl[i];
                double maxA = 0.0;
                for (int g = 0; g < 10; g++)
                {
                    Assert.IsTrue(r.Amount[g] >= 0f && r.Amount[g] <= 1f, "amount in [0, 1]");
                    Assert.IsTrue(r.TopM[g] > r.BaseM[g], "top above base " + Names[g]);
                    Assert.IsTrue(r.BaseM[g] >= r["h_eff"] - 1e-3f, "base above the effective ground " + Names[g]);
                    Assert.IsTrue(r.Amount[g] == 0f ? r.TauE[g] == 0f : r.TauE[g] > 0f, "tau with amount " + Names[g]);
                    mean[g] += r.Amount[g] / n;
                    maxA = Math.Max(maxA, r.Amount[g]);
                }
                float tc = r["total_cover"];
                Assert.IsTrue(tc >= maxA - 1e-5 && tc <= 1f + 1e-6, "total cover between the largest genus and 1");
                float rate = r["precip_rate"];
                Assert.IsTrue(rate >= 0f && !float.IsNaN(rate), "rate >= 0");
                if (rate > 0f)
                    Assert.AreEqual(1.0, r["rain_fraction"] + r["snow_fraction"] + r["sleet_fraction"], 1e-5, "type fractions sum to 1");
                Assert.IsTrue(r["fog_visibility"] > 0f && r["fog_top"] >= r["h_eff"] - 1e-3f, "fog");
                total += tc / n;
                double lat, lon;
                P19RdfTests.Arrival(f.Texel[i], out lat, out lon);
                if (Math.Abs(lat) <= Math.PI / 3.0)
                {
                    lowLat++;
                    // P20a R2 F3: the raining AREA of the texel (TZ18's quantity), not "the texel mean rate >= 0.2"
                    rainArea += RegimeDiagnosis.RainArea(r.Amount, f.RateDbl[i], 0.2);
                    if (rate >= 0.2f) rainMeanCount++;
                }
                rainAll += rate / n;
                for (int c = 0; c < 3; c++) cls[c] += ClassCover(r, c, sv, lvBody) / n;
            }
            Console.WriteLine("global means over " + n + " texels (3 key UTs), double RDF, closure A " + F(RegimeReference.ClosureA, "0.0") + " / B "
                              + F(RegimeReference.ClosureB, "0.00") + " (Wood and Field 2000):");
            Console.WriteLine("  " + string.Join(", ", Enumerable.Range(0, 10).Select(g => Names[g] + " " + F(mean[g], "0.000"))));
            Console.WriteLine("  total cover " + F(total, "0.000") + " (P14 T1-1: 0.68 +- 0.05)");
            Console.WriteLine("  GOCCP classes (genera reaching < 3.2 / 3.2-6.5 / > 6.5 km Earth, each class's column cover, NOT lidar-attenuated from above): low "
                              + F(cls[0], "0.000") + ", mid " + F(cls[1], "0.000") + ", high " + F(cls[2], "0.000") + " (P14 T1-2 MAM+SON global: 0.372 / 0.182 / 0.329)");
            Console.WriteLine("  rain AREA fraction >= 0.2 mm/h in-cloud, 60S-60N " + F(rainArea / lowLat, "0.000") + " (P14 T1-3: 0.069, at 2.6 km pixels); round-1 metric "
                              + "(texels with mean >= 0.2) " + F(rainMeanCount / lowLat, "0.000") + "; mean rate " + F(rainAll, "0.000") + " mm/h");
            Console.WriteLine("  EWH11 land / ocean (%): St 5/13, Sc 12/22, Cu 5/13, Cb 4/6, Ns 5/5, As 4/6, Ac 17/18, high 22/12");
            // purity: the same inputs give the same bits
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonSnapshot snap = s.At(f.KeyUt[0]);
            double lv = CoverUnion.DecorrelationLengthM(s.Body.Sheet);
            var scratch = new SkeletonSample();
            for (int i = PerKey - 1; i >= 0; i -= 13)
            {
                double lat, lon;
                P19RdfTests.Arrival(f.Texel[i], out lat, out lon);
                var r = new I1Record();
                RegimeTexel.Diagnose(s, snap, lat, lon, f.Dbl[i * 3], f.Dbl[i * 3 + 1], f.Dbl[i * 3 + 2], scratch, r, lv);
                var bytesA = new byte[I1Layout.StrideBytes];
                var bytesB = new byte[I1Layout.StrideBytes];
                I1Layout.Pack(r, bytesA, 0);
                I1Layout.Pack(f.RecDbl[i], bytesB, 0);
                CollectionAssert.AreEqual(bytesB, bytesA, "the same record bits");
            }
        }

        // THE CHECKER'S COLUMN (D-MOD-1 G2): the P20A-CHECK tables below were computed on the former generator stand-in column (T_s = 300 -
        // 45 sin^2(lat) K, 6.5 K/km to 11 km, 1013.25 hPa barometric with exponent 5.2559). The generator now reads the body's A3 column; these
        // FORMULA tests keep the checker's column as a fixed test input (sampled on GeneratorColumn's grid), so their bars stay the checker's.
        internal static BodyWeather CheckerColumn()
        {
            Func<double, double> ts = la => 300.0 - 45.0 * Math.Sin(la) * Math.Sin(la);
            Func<double, double, double> t = (la, z) => ts(la) - 0.0065 * Math.Max(0.0, Math.Min(11000.0, z));
            return BodyWeather.FromColumn(GeneratorColumn.FromFunctions(t, (la, z) => 1013.25 * Math.Pow(t(la, z) / ts(la), 5.2559), 11000.0));
        }

        // Bourgouin's thresholds on synthetic profiles (the paper's three cases) and the column functions
        [TestMethod]
        public void BourgouinTypesFollowThePapersAreas()
        {
            double rain, snow, sleet;
            BodyWeather c = CheckerColumn();
            // a cold column (60 deg, -12 K anomaly): snow
            RegimeDiagnosis.PrecipType(c, 60.0 * Math.PI / 180.0, 0.0, -12.0, 0.0, out rain, out snow, out sleet);
            Assert.AreEqual(1.0, snow, 1e-9, "cold column: snow");
            // a warm column (equator): rain
            RegimeDiagnosis.PrecipType(c, 0.0, 0.0, 0.0, 0.0, out rain, out snow, out sleet);
            Assert.AreEqual(1.0, rain, 1e-9, "warm column: rain");
            // a warm nose over a cold surface layer: freezing rain / ice pellets somewhere in a sweep of the anomaly
            bool sawSleet = false;
            for (double la = 40.0; la <= 55.0; la += 2.5)
                for (double a = -20.0; a <= 0.0; a += 0.5)
                {
                    RegimeDiagnosis.PrecipType(c, la * Math.PI / 180.0, 0.0, a, 1.0, out rain, out snow, out sleet);
                    Assert.AreEqual(1.0, rain + snow + sleet, 1e-9);
                    if (sleet > 0.0) sawSleet = true;
                }
            Assert.IsTrue(sawSleet, "a warm front over cold air gives the sleet-freezing class");
            // a surface just above 0 C: the area grows with the warm layer's depth; snow below 5.6 J/kg (a very shallow warm layer)
            double latFrz = Math.Asin(Math.Sqrt((300.0 - 273.15) / 45.0));
            RegimeDiagnosis.PrecipType(c, latFrz - 0.002, 0.0, 0.0, 0.0, out rain, out snow, out sleet);
            Assert.IsTrue(snow > 0.5, "a shallow warm surface layer does not melt the snow: snow " + F(snow));
            // EIS: positive in the subtropics under the WTG free troposphere, the LCL raises nothing above the 700 hPa level
            double eisSub = RegimeDiagnosis.Eis(c, 28.0 * Math.PI / 180.0, 0.0, c.Column.SurfaceTemperatureK(28.0 * Math.PI / 180.0), 0.8, 0.0, 0.0);
            double eisEq = RegimeDiagnosis.Eis(c, 0.0, 0.0, c.Column.SurfaceTemperatureK(0.0), 0.8, 0.0, 0.0);
            Console.WriteLine("EIS equator " + F(eisEq, "0.00") + " K, 28 deg " + F(eisSub, "0.00") + " K");
            Assert.IsTrue(eisSub > eisEq + 2.0, "the subtropics are more stable than the equator");
            double eis55 = RegimeDiagnosis.Eis(c, 55.0 * Math.PI / 180.0, 0.0, c.Column.SurfaceTemperatureK(55.0 * Math.PI / 180.0), 0.8, 0.0, 0.0);
            Assert.IsTrue(eis55 > 0.0, "the mid-latitude EIS is positive (WB06: the North Atlantic is stable): " + F(eis55, "0.00"));
        }

        // ================================================================ P20a R2: the check's defects as tests that fail on the round-1 code

        // F1 (P20A-CHECK D1): Gamma_m of WB06 Eq. 5 is the moist-adiabatic POTENTIAL-temperature gradient. Its value at two temperatures
        // from the printed formula, and the EIS table the checker computed on the reference column (RH0 0.8, sea level, no anomaly): the
        // round-1 temperature lapse rate gave -7.15 / -10.03 / -11.45 K at 45 / 60 / 75 deg and fails every row but 28 deg.
        [TestMethod]
        public void TheEisFollowsWoodAndBretherton2006Eq5()
        {
            BodyWeather earth = CheckerColumn();
            foreach (double t in new[] { 270.0, 290.0 })
            {
                double q = RegimeDiagnosis.Qs(earth, t, 850.0);
                double eq5 = 9.81 / 1004.0 * (1.0 - (1.0 + 2.5e6 * q / (287.0 * t)) / (1.0 + 2.5e6 * 2.5e6 * q / (1004.0 * 461.5 * t * t)));
                Assert.AreEqual(eq5, RegimeDiagnosis.MoistThetaGradient(earth, t, 850.0), 1e-12, "Eq. 5 at " + t + " K");
                Assert.IsTrue(eq5 > 0.0 && eq5 < 9.81 / 1004.0, "a potential-temperature gradient between 0 and g / cp");
            }
            var lat = new[] { 0.0, 28.0, 45.0, 60.0, 75.0 };
            var want = new[] { -3.93, 7.28, 2.52, 5.40, 6.83 };
            BodyWeather c = CheckerColumn();
            for (int k = 0; k < lat.Length; k++)
            {
                double la = lat[k] * Math.PI / 180.0;
                double eis = RegimeDiagnosis.Eis(c, la, 0.0, c.Column.SurfaceTemperatureK(la), 0.8, 0.0, 0.0);
                Console.WriteLine("EIS at " + lat[k] + " deg: " + F(eis, "0.00") + " K (checker WB06 Eq. 4/5: " + F(want[k], "0.00") + ")");
                Assert.AreEqual(want[k], eis, 0.06, "EIS at " + lat[k] + " deg");
            }
        }

        // F2 (P20A-CHECK D2): the shares of one level are disjoint; the check's example texel (fL 0.5: St 0.1 / Sc 0.4; fM 0.4: As 0.2 / Ac
        // 0.2; fH 0.3: Cs 0.15 / Cc 0.015 / Ci 0.135; reference metres, L_v 2 000 m) has total 0.686 (round 1: 0.531); a level alone gives
        // its fraction; Ns and Cb do not chain through the other layers; the float twin (HLSL order) equals the double rule.
        [TestMethod]
        public void TheColumnCoverCombinesTheSharesOfALevel()
        {
            var a = new double[10];
            var b = new double[10];
            var t = new double[10];
            Action<int, double, double, double> set = (g, am, bs, tp) =>
            {
                a[g] = am;
                b[g] = bs;
                t[g] = tp;
            };
            set(RegimeDiagnosis.St, 0.10, 400, 800);
            set(RegimeDiagnosis.Sc, 0.40, 600, 1000);
            set(RegimeDiagnosis.As, 0.20, 3500, 5800);
            set(RegimeDiagnosis.Ac, 0.20, 3300, 3900);
            set(RegimeDiagnosis.Cs, 0.15, 7000, 9500);
            set(RegimeDiagnosis.Cc, 0.015, 7000, 7500);
            set(RegimeDiagnosis.Ci, 0.135, 8000, 9800);
            double total = OverlapRule.ColumnCoverRef(a, b, t, 2000.0);
            Console.WriteLine("check example: " + F(total, "0.0000") + " (genus layers as round 1: " + F(OverlapRule.TotalCoverRef(a, b, t, 2000.0), "0.0000") + ")");
            Assert.AreEqual(0.686, total, 0.0005, "the check's example texel");
            var low = new double[10];
            low[RegimeDiagnosis.St] = 0.1;
            low[RegimeDiagnosis.Sc] = 0.4;
            Assert.AreEqual(0.5, OverlapRule.ColumnCoverRef(low, b, t, 2000.0), 1e-12, "the low level alone is its fraction");
            var high = new double[10];
            high[RegimeDiagnosis.Cs] = 0.15;
            high[RegimeDiagnosis.Cc] = 0.015;
            high[RegimeDiagnosis.Ci] = 0.135;
            Assert.AreEqual(0.3, OverlapRule.ColumnCoverRef(high, b, t, 2000.0), 1e-12, "the high level alone is its fraction");
            // Ns = 0.3 of fL 0.5 / fM 0.4: low 0.2, mid 0.1 outside it; Cb 0.1 as its own column
            var d = (double[])a.Clone();
            d[RegimeDiagnosis.Ns] = 0.3;
            d[RegimeDiagnosis.St] = 0.04;
            d[RegimeDiagnosis.Sc] = 0.16;
            d[RegimeDiagnosis.As] = 0.05;
            d[RegimeDiagnosis.Ac] = 0.05;
            d[RegimeDiagnosis.Cb] = 0.1;
            var bd = (double[])b.Clone();
            var td = (double[])t.Clone();
            bd[RegimeDiagnosis.Ns] = 900;
            td[RegimeDiagnosis.Ns] = 6000;
            bd[RegimeDiagnosis.Cb] = 500;
            td[RegimeDiagnosis.Cb] = 11000;
            double withNs = OverlapRule.ColumnCoverRef(d, bd, td, 2000.0);
            Assert.IsTrue(withNs >= 0.5 && withNs <= 1.0 - 0.9 * 0.5 * 0.7, "Ns + low covers at least fL; Cb random with the rest: " + F(withNs));
            // float twin = double rule on random texels
            var rng = new Random(686);
            double worst = 0.0;
            for (int k = 0; k < 20000; k++)
            {
                var ad = new double[10];
                var bd2 = new double[10];
                var td2 = new double[10];
                var af = new float[10];
                var bf = new float[10];
                var tf = new float[10];
                for (int g = 0; g < 10; g++)
                {
                    ad[g] = rng.NextDouble() < 0.4 ? 0.0 : 0.25 * rng.NextDouble();
                    bd2[g] = 3000.0 * rng.NextDouble();
                    td2[g] = bd2[g] + 50.0 + 2000.0 * rng.NextDouble();
                    af[g] = (float)ad[g];
                    bf[g] = (float)bd2[g];
                    tf[g] = (float)td2[g];
                    ad[g] = af[g];
                    bd2[g] = bf[g];
                    td2[g] = tf[g];
                }
                worst = Math.Max(worst, Math.Abs(OverlapRule.ColumnCover(af, bf, tf, 571.4f) - OverlapRule.ColumnCoverRef(ad, bd2, td2, 571.4f)));
            }
            Assert.IsTrue(worst <= 1e-5, "float twin within 1e-5: " + worst);
            string hlsl = System.IO.File.ReadAllText(System.IO.Path.Combine(ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests.RepoRoot(), "unity", "Assets",
                "ReDefinitionAtmospheres", "Shaders", "I1Shared.cginc"));
            StringAssert.Contains(hlsl, "float I1ColumnCover(");
        }

        // F3 (P20A-CHECK, TZ18): the rain area is the raining SHARE of a texel. A texel with 3 % Cb at 10 mm/h in-cloud rains on 0.03 of
        // its area (round 1 counted it as 1, its mean 0.3 mm/h being >= 0.2); drizzle below the threshold rains on nothing.
        [TestMethod]
        public void TheRainAreaIsTheRainingShareOfTheTexel()
        {
            var am = new float[10];
            var rate = new double[10];
            am[RegimeDiagnosis.Cb] = 0.03f;
            rate[RegimeDiagnosis.Cb] = 10.0;
            am[RegimeDiagnosis.Sc] = 0.6f;
            rate[RegimeDiagnosis.Sc] = 0.03;
            Assert.AreEqual(0.03, RegimeDiagnosis.RainArea(am, rate, 0.2), 1e-6);
            am[RegimeDiagnosis.Ns] = 0.2f;
            rate[RegimeDiagnosis.Ns] = 1.5;
            Assert.AreEqual(1.0 - 0.97 * 0.8, RegimeDiagnosis.RainArea(am, rate, 0.2), 1e-6);
        }

        // C4 (P20A-CHECK 4): the texels whose total cover moves by > 0.05 between the production and the halved schedule, classified by the
        // equivalent displacement |d cover| / |grad cover| (texels; the gradient from the production cover one texel east / west / north /
        // south): <= 0.5 texel = a sub-texel shift of a sharp edge (benign, P2 T2's position bar judges it); > 0.5 = a trajectory branch flip.
        [TestMethod]
        public void TheStepAccuracyOutliersAreClassified()
        {
            Fixture f = Build();
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            RdfSchedule sch = RdfSchedule.GridL0(b.St);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double step = b.GridL0TexelM / b.RadiusM;
            int edge = 0, flip = 0;
            var lines = new List<string>();
            for (int k = 0; k < KeyCount; k++)
            {
                var field = new SkeletonRdfField(s, sch, f.KeyUt[k], false);
                field.Prepare();
                SkeletonSnapshot snap = s.At(f.KeyUt[k]);
                var idx = Enumerable.Range(k * PerKey, PerKey).Where(i => Math.Abs(f.RecDbl[i]["total_cover"] - f.RecHalf[i]["total_cover"]) > 0.05).ToArray();
                var disp = new double[idx.Length];
                var why = new string[idx.Length];
                RdfSchedule half = sch.Halved();
                var refr = new SkeletonRdfField(s, half, f.KeyUt[k], true);
                refr.Prepare();
                Parallel.For(0, idx.Length, q =>
                {
                    int i = idx[q];
                    double lat, lon;
                    P19RdfTests.Arrival(f.Texel[i], out lat, out lon);
                    var c = new double[4];
                    var sc = new SkeletonSample();
                    var rec = new I1Record();
                    for (int nb = 0; nb < 4; nb++)
                    {
                        double la = lat + (nb == 2 ? step : (nb == 3 ? -step : 0.0));
                        double lo = lon + (nb == 0 ? step / Math.Cos(lat) : (nb == 1 ? -step / Math.Cos(lat) : 0.0));
                        var rh = new double[3];
                        for (int m = 0; m < 3; m++) rh[m] = RdfTrace.Trace(field, sch, b.Sv, b.St, b.RadiusM, la, lo, m).Rh;
                        RegimeTexel.Diagnose(s, snap, la, lo, rh[0], rh[1], rh[2], sc, rec, lv);
                        c[nb] = rec["total_cover"];
                    }
                    double g = Math.Sqrt(Math.Pow(0.5 * (c[0] - c[1]), 2) + Math.Pow(0.5 * (c[2] - c[3]), 2));
                    double dc = Math.Abs(f.RecDbl[i]["total_cover"] - f.RecHalf[i]["total_cover"]);
                    disp[q] = g > 1e-9 ? dc / g : double.PositiveInfinity;
                    // the level with the largest RH change: its origin apart horizontally (texel) and vertically (m ref)
                    int lm = 0;
                    for (int m = 1; m < 3; m++)
                        if (Math.Abs(f.Dbl[i * 3 + m] - f.Half[i * 3 + m]) > Math.Abs(f.Dbl[i * 3 + lm] - f.Half[i * 3 + lm])) lm = m;
                    RdfResult pa = RdfTrace.Trace(field, sch, b.Sv, b.St, b.RadiusM, lat, lon, lm);
                    RdfResult pb = RdfTrace.Trace(refr, half, b.Sv, b.St, b.RadiusM, lat, lon, lm);
                    why[q] = "level " + lm + ": origins " + F(Sphere.Distance(pa.Origin, pb.Origin, b.RadiusM) / b.GridL0TexelM, "0.000") + " texel, "
                             + F(Math.Abs(pa.OriginZE - pb.OriginZE), "0") + " m apart in height";
                });
                for (int q = 0; q < idx.Length; q++)
                {
                    if (disp[q] <= 0.5) edge++;
                    else flip++;
                    int i = idx[q];
                    lines.Add("   texel " + f.Texel[i] + " key " + f.KeyUt[k] + ": d total " + F(f.RecDbl[i]["total_cover"] - f.RecHalf[i]["total_cover"], "+0.000;-0.000")
                              + ", equivalent displacement " + F(disp[q], "0.00") + " texel, dRH " + F(f.Dbl[i * 3] - f.Half[i * 3], "+0.000;-0.000") + " / "
                              + F(f.Dbl[i * 3 + 1] - f.Half[i * 3 + 1], "+0.000;-0.000") + " / " + F(f.Dbl[i * 3 + 2] - f.Half[i * 3 + 2], "+0.000;-0.000")
                              + "; " + why[q]);
                }
            }
            Console.WriteLine("step-accuracy outliers (|d total| > 0.05): " + (edge + flip) + "; sub-texel edge shift (<= 0.5 texel) " + edge + ", branch flip (> 0.5) " + flip);
            foreach (string l in lines) Console.WriteLine(l);
        }

        // ================================================================ P19's bars where they matter (D-P19-3)

        // THE PARITY PER CLOUD AMOUNT, PREDICTED (P2 T2 "parity > 0.01 per amount"; D-P19-1: a MAXIMUM): the float twin of the GPU trace
        // against the double twin, both diagnosed by the same double diagnosis (the diagnosis' own HLSL twin is P20b's). The real GPU
        // half is the player's p20-amount-parity.
        [TestMethod]
        public void ThePredictedParityPerAmountIsWithinTheBar()
        {
            Fixture f = Build();
            double max;
            string t = Table(Differences(f.RecDbl, f.RecFlt), out max);
            double rhMax = 0.0;
            for (int i = 0; i < f.Dbl.Length; i++) rhMax = Math.Max(rhMax, Math.Abs(f.Dbl[i] - f.Flt[i]));
            Console.WriteLine("predicted parity (float twin vs double), " + f.RecDbl.Length + " texels, RH max " + F(rhMax, "0.000000") + ":");
            Console.WriteLine(t);
            Assert.IsTrue(max <= 0.01, "every amount and the total cover within 0.01; max " + F(max));
        }

        // THE STEP ACCURACY JUDGED BY ITS EFFECT ON THE AMOUNTS (D-P19-3; information, no plan bar on amounts): production schedule vs the
        // halved schedule at exact UTs. Asserted only: finite; the numbers go to the report.
        [TestMethod]
        public void TheStepAccuracyEffectOnTheAmountsIsMeasured()
        {
            Fixture f = Build();
            double max;
            string t = Table(Differences(f.RecDbl, f.RecHalf), out max);
            var rh = new double[3];
            for (int i = 0; i < f.Dbl.Length; i++) rh[i % 3] = Math.Max(rh[i % 3], Math.Abs(f.Dbl[i] - f.Half[i]));
            Console.WriteLine("step accuracy: production vs halved schedule, " + f.RecDbl.Length + " texels; RH max low / mid / high "
                              + string.Join(" / ", rh.Select(v => F(v, "0.000"))) + ":");
            Console.WriteLine(t);
            // the global means move by (P14 T1 tolerance 0.05 per genus)
            var dm = new double[11];
            for (int i = 0; i < f.RecDbl.Length; i++)
            {
                for (int g = 0; g < 10; g++) dm[g] += (f.RecDbl[i].Amount[g] - f.RecHalf[i].Amount[g]) / f.RecDbl.Length;
                dm[10] += (f.RecDbl[i]["total_cover"] - f.RecHalf[i]["total_cover"]) / f.RecDbl.Length;
            }
            Console.WriteLine("  mean shift (production - halved): " + string.Join(", ", Enumerable.Range(0, 10).Select(g => Names[g] + " " + F(dm[g], "+0.0000;-0.0000")))
                              + ", total " + F(dm[10], "+0.0000;-0.0000"));
            Assert.IsFalse(double.IsNaN(max));
        }
    }
}
