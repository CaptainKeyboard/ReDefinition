using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.SkeletonTests
{
    // S0 P18 SUBSIDENCE (D-P18-2) MEASUREMENTS: the w budget per term and latitude band, raw and balanced, the descent distribution, and the
    // arrival RH distribution of P19's back trajectories. Explore: printed numbers for the report, no bars (the bars are in
    // P18MassBalanceTests).
    [TestClass]
    public class P18SubsidenceExplore
    {
        private static string F(double v, string f = "+0.00000;-0.00000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        [TestMethod, TestCategory("Explore")]
        public void WBudgetPerTermAndBand()
        {
            Skeleton sk = P19RdfTests.Kerbin();
            double wf = sk.Body.WFactor;
            Console.WriteLine("WFactor (w body = w ref x) " + F(wf, "0.0000") + "; s_v " + F(sk.Body.Sv, "0.00") + ", s_t " + F(sk.Body.St, "0.0000"));
            var rng = new Random(1812);
            var o = new SkeletonSample();
            const int nUt = 12, nPt = 20000;
            string[] names = { "slabs+dry", "envelope", "belts", "highs", "TC", "MCS", "Ekman", "orographic" };
            var term = new double[3, names.Length];
            var raw = new List<double>[3];
            var bal = new List<double>[3];
            var corr = new List<double>[3];
            var balX = new List<double>[3];
            var bandRaw = new double[3, 6];
            var bandBal = new double[3, 6];
            var bandA = new double[6];
            var bandTerm = new double[3, 6, names.Length];
            for (int k = 0; k < 3; k++)
            {
                raw[k] = new List<double>();
                bal[k] = new List<double>();
                corr[k] = new List<double>();
                balX[k] = new List<double>();
            }
            for (int u = 0; u < nUt; u++)
            {
                double ut = 1e7 + Math.Floor(rng.NextDouble() * 240.0 * 21549.425 / 600.0) * 600.0;
                SkeletonSnapshot snap = sk.At(ut);
                double[] comp = snap.WComp;
                Console.WriteLine("UT " + ut + " closure coefficients (m/s ref, level x cell S-polar..N-polar): " + string.Join(" | ", Enumerable.Range(0, 3).Select(k =>
                    string.Join(" ", Enumerable.Range(0, comp.Length / 3).Select(j => F(comp[k * (comp.Length / 3) + j] / wf))))));
                for (int i = 0; i < nPt; i++)
                {
                    double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                    int band = Math.Min(5, (int)(Math.Abs(lat) * 180.0 / Math.PI / 15.0));
                    bandA[band]++;
                    snap.WComp = null;
                    sk.Sample(snap, lat, lon, o);
                    var wr = new double[3];
                    for (int k = 0; k < 3; k++)
                    {
                        wr[k] = o.W[k] / wf;
                        double ek = k == 0 ? o.WEkman : (k == 1 ? 0.5 * o.WEkman : 0.0), oro = k == 0 ? o.WOrographic : (k == 1 ? 0.5 * o.WOrographic : 0.0);
                        double[] parts = { o.WFrontal[k] - o.WEnvelope[k], o.WEnvelope[k], o.WBelts[k], o.WHighs[k], o.WTc[k], o.WMcs[k], ek, oro };
                        for (int j = 0; j < parts.Length; j++)
                        {
                            term[k, j] += parts[j] / wf;
                            bandTerm[k, band, j] += parts[j] / wf;
                        }
                        raw[k].Add(wr[k]);
                        bandRaw[k, band] += wr[k];
                    }
                    snap.WComp = comp;
                    sk.Sample(snap, lat, lon, o);
                    for (int k = 0; k < 3; k++)
                    {
                        double wb = o.W[k] / wf;
                        bal[k].Add(wb);
                        if (band >= 2) balX[k].Add(wb);
                        corr[k].Add(wr[k] - wb);
                        bandBal[k, band] += wb;
                    }
                }
                snap.WComp = comp;
            }
            int n = nUt * nPt;
            for (int k = 0; k < 3; k++)
            {
                Console.WriteLine("LEVEL " + k + " (m/s ref):");
                Console.WriteLine("  raw terms: " + string.Join(", ", names.Select((s, j) => s + " " + F(term[k, j] / n))) + "; total " + F(raw[k].Average()));
                Dist("  raw     ", raw[k]);
                Dist("  balanced", bal[k]);
                Dist("  balanced |lat| > 30", balX[k]);
                double[] c = corr[k].ToArray();
                double cOn = corr[k].Where(v => v > 1e-9).DefaultIfEmpty(0.0).Average();
                Console.WriteLine("  closure correction: area mean " + F(c.Average()) + ", mean where applied " + F(cOn) + ", max " + F(c.Max())
                                  + ", applied on " + F(100.0 * c.Count(v => v > 1e-9) / c.Length, "0.0") + " % of the area");
                for (int b = 0; b < 6; b++)
                    Console.WriteLine("  band " + (15 * b) + "-" + (15 * b + 15) + " raw terms: " + string.Join(", ", names.Select((s, j) => s + " " + F(bandTerm[k, b, j] / bandA[b]))));
                Console.WriteLine("  bands 0-15..75-90 raw -> balanced: " + string.Join("; ", Enumerable.Range(0, 6).Select(b => F(bandRaw[k, b] / bandA[b]) + " -> " + F(bandBal[k, b] / bandA[b]))));
            }
        }

        private static void Dist(string label, List<double> v)
        {
            double[] s = v.ToArray();
            Array.Sort(s);
            Func<double, double> p = q => s[(int)(q * (s.Length - 1))];
            double mean = s.Average(), mabs = s.Select(Math.Abs).Average();
            Console.WriteLine(label + ": mean " + F(mean) + ", mean|w| " + F(mabs, "0.00000") + ", ratio " + F(mean / mabs, "+0.000;-0.000") + "; p01 " + F(p(0.01))
                              + " p10 " + F(p(0.1)) + " p25 " + F(p(0.25)) + " p50 " + F(p(0.5)) + " p75 " + F(p(0.75)) + " p90 " + F(p(0.9)) + " p99 " + F(p(0.99))
                              + "; rising >0 " + F(100.0 * s.Count(x => x > 0.0) / s.Length, "0.0") + " %, >1 cm/s " + F(100.0 * s.Count(x => x > 0.01) / s.Length, "0.0")
                              + " %; descending >5 mm/s " + F(100.0 * s.Count(x => x < -0.005) / s.Length, "0.0") + " %, >1 cm/s "
                              + F(100.0 * s.Count(x => x < -0.01) / s.Length, "0.0") + " %; median of descent (w<0) "
                              + F(s.Where(x => x < 0.0).DefaultIfEmpty(0.0).OrderBy(x => x).ElementAt(s.Count(x => x < 0.0) / 2)));
        }

        // the arrival RH of P19's back trajectories per level: 2 key UTs x 1 000 random L0 texels
        [TestMethod, TestCategory("Explore")]
        public void ArrivalRhDistributionPerLevel()
        {
            Skeleton s = P19RdfTests.Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St);
            var rng = new Random(77);
            var rh = new List<double>[3];
            for (int m = 0; m < 3; m++) rh[m] = new List<double>();
            foreach (double keyUt in P19RdfTests.KeyUts(2, 23))
            {
                var f = new SkeletonRdfField(s, sch, keyUt, false);
                f.Prepare();
                int[] texels = Enumerable.Range(0, 1000).Select(i => rng.Next(L0Cube.Count)).ToArray();
                var a = new double[texels.Length * 3];
                Parallel.For(0, texels.Length, i =>
                {
                    double lat, lon;
                    P19RdfTests.Arrival(texels[i], out lat, out lon);
                    for (int m = 0; m < 3; m++) a[i * 3 + m] = RdfTrace.Trace(f, sch, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m).Rh;
                });
                for (int i = 0; i < a.Length; i++) rh[i % 3].Add(a[i]);
            }
            for (int m = 0; m < 3; m++)
            {
                double[] v = rh[m].ToArray();
                Array.Sort(v);
                Func<double, double> p = q => v[(int)(q * (v.Length - 1))];
                Console.WriteLine("level " + m + " RH (n " + v.Length + "): mean " + F(v.Average(), "0.000") + "; p10 " + F(p(0.1), "0.000") + " p25 " + F(p(0.25), "0.000")
                                  + " p50 " + F(p(0.5), "0.000") + " p75 " + F(p(0.75), "0.000") + " p90 " + F(p(0.9), "0.000") + "; > 0.95 "
                                  + F(100.0 * v.Count(x => x > 0.95) / v.Length, "0.0") + " %, < 0.3 " + F(100.0 * v.Count(x => x < 0.3) / v.Length, "0.0") + " %");
            }
        }
    }
}
