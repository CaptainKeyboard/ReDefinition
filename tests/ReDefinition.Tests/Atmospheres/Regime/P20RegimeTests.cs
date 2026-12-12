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
                        RegimeTexel.Diagnose(s, snap, lat, lon, f.Dbl[i * 3], f.Dbl[i * 3 + 1], f.Dbl[i * 3 + 2], scratch, f.RecDbl[i], lv);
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

        // ================================================================ the diagnosis itself

        // bounds, consistency and purity of every record; the global means beside the sourced targets (information: T1 is P22's)
        [TestMethod]
        public void TheDiagnosisIsBoundedConsistentAndPure()
        {
            Fixture f = Build();
            int n = f.RecDbl.Length;
            var mean = new double[10];
            double total = 0.0, rainArea = 0.0, rainAll = 0.0;
            int lowLat = 0;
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
                    if (rate >= 0.2f) rainArea++;
                }
                rainAll += rate / n;
            }
            Console.WriteLine("global means over " + n + " texels (3 key UTs), double RDF:");
            Console.WriteLine("  " + string.Join(", ", Enumerable.Range(0, 10).Select(g => Names[g] + " " + F(mean[g], "0.000"))));
            Console.WriteLine("  total cover " + F(total, "0.000") + " (P14 T1-1: 0.68 +- 0.05); rain area >= 0.2 mm/h 60S-60N " + F(rainArea / lowLat, "0.000")
                              + " (P14 T1-3: 0.069, at 2.6 km pixels); mean rate " + F(rainAll, "0.000") + " mm/h");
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

        // Bourgouin's thresholds on synthetic profiles (the paper's three cases) and the column functions
        [TestMethod]
        public void BourgouinTypesFollowThePapersAreas()
        {
            double rain, snow, sleet;
            // a cold column (60 deg, -12 K anomaly): snow
            RegimeDiagnosis.PrecipType(60.0 * Math.PI / 180.0, 0.0, -12.0, 0.0, out rain, out snow, out sleet);
            Assert.AreEqual(1.0, snow, 1e-9, "cold column: snow");
            // a warm column (equator): rain
            RegimeDiagnosis.PrecipType(0.0, 0.0, 0.0, 0.0, out rain, out snow, out sleet);
            Assert.AreEqual(1.0, rain, 1e-9, "warm column: rain");
            // a warm nose over a cold surface layer: freezing rain / ice pellets somewhere in a sweep of the anomaly
            bool sawSleet = false;
            for (double la = 40.0; la <= 55.0; la += 2.5)
                for (double a = -20.0; a <= 0.0; a += 0.5)
                {
                    RegimeDiagnosis.PrecipType(la * Math.PI / 180.0, 0.0, a, 1.0, out rain, out snow, out sleet);
                    Assert.AreEqual(1.0, rain + snow + sleet, 1e-9);
                    if (sleet > 0.0) sawSleet = true;
                }
            Assert.IsTrue(sawSleet, "a warm front over cold air gives the sleet-freezing class");
            // a surface just above 0 C: the area grows with the warm layer's depth; snow below 5.6 J/kg (a very shallow warm layer)
            double latFrz = Math.Asin(Math.Sqrt((RdfReference.TsEquatorK - 273.15) / RdfReference.TsContrastK));
            RegimeDiagnosis.PrecipType(latFrz - 0.002, 0.0, 0.0, 0.0, out rain, out snow, out sleet);
            Assert.IsTrue(snow > 0.5, "a shallow warm surface layer does not melt the snow: snow " + F(snow));
            // EIS: positive in the subtropics under the WTG free troposphere, the LCL raises nothing above the 700 hPa level
            double eisSub = RegimeDiagnosis.Eis(28.0 * Math.PI / 180.0, 0.0, RdfReference.SurfaceTemperatureK(28.0 * Math.PI / 180.0), 0.8, 0.0, 0.0);
            double eisEq = RegimeDiagnosis.Eis(0.0, 0.0, RdfReference.SurfaceTemperatureK(0.0), 0.8, 0.0, 0.0);
            Console.WriteLine("EIS equator " + F(eisEq, "0.00") + " K, 28 deg " + F(eisSub, "0.00") + " K");
            Assert.IsTrue(eisSub > eisEq + 2.0, "the subtropics are more stable than the equator");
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
