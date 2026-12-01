using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Field
{
    // Item 3 step 3 (konzepte/3.md 3.1, 3.3, acceptance M1): the height law's twin against its definition and against sampling.
    [TestClass]
    public class HeightLawTests
    {
        private static readonly double[] Shares = { 0.1, 0.3, 0.6, 0.9, 1.0 };

        [TestMethod]
        public void TheInsideThresholdIsTheHeightLawsExactInverse()
        {
            var rng = new Random(3);
            double worst = 0.0;
            foreach (double kc in new[] { 0.3, 0.6 })
                foreach (double f in Shares)
                {
                    double zf = HeightLaw.Zf(f, f), a = 0.8, gC = 1.1;
                    for (int i = 0; i < 2000; i++)
                    {
                        double g = zf - 4.0 * rng.NextDouble();
                        double hv = HeightLaw.Eta(g, zf, kc, a, gC);
                        if (hv <= 1e-6 || hv >= 0.999) continue;
                        worst = Math.Max(worst, Math.Abs(HeightLaw.ZStar(hv, zf, kc, a, gC) - g));
                    }
                }
            Assert.IsTrue(worst < 1e-6, "z*(eta(G)) = G, worst " + worst);
        }

        [TestMethod]
        public void TheSlopeOfTheThresholdIsItsDerivative()
        {
            double zf = HeightLaw.Zf(0.6, 0.6), kc = 0.4, a = 0.9, gC = 1.0;
            foreach (double hv in new[] { 0.1, 0.3, 0.5, 0.7, 0.9 })
            {
                double h = 1e-5, num = (HeightLaw.ZStar(hv + h, zf, kc, a, gC) - HeightLaw.ZStar(hv - h, zf, kc, a, gC)) / (2 * h);
                Assert.AreEqual(num, HeightLaw.ZStarSlope(hv, kc, a, gC), 1e-4 * Math.Max(1.0, Math.Abs(num)), "at hv " + hv);
            }
        }

        // a(f) normalises the class: the mean top share of the clouded area is m_c at every share (M1: within 3 %).
        [TestMethod]
        public void TheClassTableKeepsTheMeanTopAtEveryShare()
        {
            foreach (double kc in new[] { 0.3, 0.6 })
            {
                const double mC = 0.5;
                double[] table = HeightLaw.BuildTable(kc, mC);
                foreach (double f in Shares)
                {
                    double a = HeightLaw.A(table, f);
                    double mean = HeightLaw.MeanInside(f, kc, a);
                    Assert.AreEqual(mC, mean, 0.03 * mC, "k_c " + kc + ", f " + f + ": mean top " + mean);
                }
            }
        }

        // The shader's table a(f, k_c, m_c): the trilinear lookup keeps the mean top within 3 % of m_c between the nodes.
        [TestMethod]
        public void TheShadersTableKeepsTheMeanTopBetweenItsNodes()
        {
            float[] t = HeightLaw.BuildTable3();
            var rng = new Random(17);
            double worst = 0.0; string at = "";
            for (int n = 0; n < 300; n++)
            {
                double f = 0.05 + 0.95 * rng.NextDouble(), kc = Math.Exp(Math.Log(0.06) + rng.NextDouble() * Math.Log(3.5 / 0.06)), mc = 0.27 + 0.46 * rng.NextDouble();
                double mean = HeightLaw.MeanInside(f, kc, HeightLaw.A3(t, f, kc, mc));
                double rel = Math.Abs(mean - mc) / mc;
                if (rel > worst) { worst = rel; at = "f " + f.ToString("0.000") + ", k_c " + kc.ToString("0.00") + ", m_c " + mc.ToString("0.00") + ": " + mean.ToString("0.000"); }
            }
            Console.WriteLine("the table's worst relative error of the mean top: " + worst.ToString("0.000") + " at " + at);
            Assert.IsTrue(worst < 0.03, "worst " + worst + " at " + at);
        }

        // M1 (konzepte/3.md section 6) on a field tile: no 0.02 H band holds more than 8 % of the clouded area (today's heap: 88 % in one band at f = 1);
        // p90 - p10 >= 0.3 H; the share of the area inside is the weather's.
        [TestMethod]
        public void TheTopsSpreadOverHeightWithoutAPlateau()
        {
            const int size = 128;
            double[] g = CloudField.Gaussian(size, 50000.0, -3.0, 400.0, 20000.0, 11u, 0.0);
            double mean = g.Average(), sd = Math.Sqrt(g.Select(x => (x - mean) * (x - mean)).Average());
            for (int i = 0; i < g.Length; i++) g[i] = (g[i] - mean) / sd;
            foreach (double kc in new[] { 0.3, 0.6 })
            {
                double[] table = HeightLaw.BuildTable(kc, 0.5);
                foreach (double f in Shares)
                {
                    double zf = HeightLaw.Zf(f, f), a = HeightLaw.A(table, f);
                    var tops = g.Where(x => x < zf).Select(x => HeightLaw.Eta(x, zf, kc, a, 1.0)).OrderBy(x => x).ToArray();
                    double share = tops.Length / (double)g.Length;
                    Assert.AreEqual(Math.Min(f, 0.998), share, 0.05, "k_c " + kc + ", f " + f + ": the inside share");
                    var bands = new int[50];
                    foreach (double t in tops) bands[Math.Min(49, (int)(t / 0.02))]++;
                    double most = bands.Max() / (double)tops.Length;
                    double p10 = tops[(int)(0.1 * (tops.Length - 1))], p90 = tops[(int)(0.9 * (tops.Length - 1))];
                    Console.WriteLine("k_c " + kc + ", f " + f + ": the most area in one 0.02 band " + most.ToString("0.000") + ", p90 - p10 " + (p90 - p10).ToString("0.00"));
                    Assert.IsTrue(most <= 0.08, "k_c " + kc + ", f " + f + ": a plateau, " + most + " of the area in one band");
                    Assert.IsTrue(p90 - p10 >= 0.3, "k_c " + kc + ", f " + f + ": p90 - p10 " + (p90 - p10));
                }
            }
        }

        // FieldInsideMean against sampling (item 3 step 3: within 0.02): G ~ N(m, w) in a footprint, the bulges move the surface by N(0, sigmaB) in hv.
        [TestMethod]
        public void TheInsideMeanMatchesSamplingWithBulges()
        {
            var rng = new Random(7);
            double worst = 0.0;
            foreach (double f in new[] { 0.3, 0.6, 0.9 })
                foreach (double w in new[] { 0.05, 0.3, 1.0 })
                    foreach (double hv in new[] { 0.1, 0.3, 0.5, 0.7 })
                    {
                        double kc = 0.4, a = 0.9, gC = 1.0, sigmaB = 0.05, m = 0.2;
                        double zf = HeightLaw.Zf(f, f);
                        int inside = 0; const int n = 40000;
                        for (int i = 0; i < n; i++)
                        {
                            double gs = m + Math.Sqrt(w) * Normal(rng);
                            double top = gs < zf ? HeightLaw.Eta(gs, zf, kc, a, gC) + sigmaB * Normal(rng) : double.NegativeInfinity;
                            if (top > hv) inside++;
                        }
                        double mc = inside / (double)n, cf = HeightLaw.InsideMean(hv, m, w, sigmaB, zf, kc, a, gC);
                        worst = Math.Max(worst, Math.Abs(mc - cf));
                    }
            Console.WriteLine("FieldInsideMean against sampling: worst " + worst.ToString("0.0000"));
            Assert.IsTrue(worst < 0.02, "worst " + worst);
        }

        // T_span against sampled columns (item 3 step 3: within 0.02): the footprint's columns at G ~ N(m, w), each exp(-sn H eta / mu) inside, 1 outside.
        [TestMethod]
        public void TheSpanTransmittanceMatchesSampledColumns()
        {
            var rng = new Random(9);
            double worst = 0.0; string where = "";
            foreach (double f in new[] { 0.3, 0.6, 0.9 })
                foreach (double w in new[] { 0.05, 0.3, 1.0 })
                    foreach (double tauH in new[] { 0.5, 3.0, 20.0 })
                        foreach (double mu in new[] { 1.0, 0.5 })
                        {
                            double kc = 0.4, a = 0.9, gC = 1.0, m = 0.0, heightM = 1000.0, sigmaN = tauH / heightM;
                            double zf = HeightLaw.Zf(f, f);
                            double sum = 0.0; const int n = 40000;
                            for (int i = 0; i < n; i++)
                            {
                                double gs = m + Math.Sqrt(w) * Normal(rng);
                                sum += gs < zf ? Math.Exp(-sigmaN * heightM * HeightLaw.Eta(gs, zf, kc, a, gC) / mu) : 1.0;
                            }
                            double alpha, cf = HeightLaw.SpanTransmittance(m, w, zf, kc, a, gC, sigmaN, heightM, mu, 0.05, out alpha);
                            double d = Math.Abs(sum / n - cf);
                            if (d > worst) { worst = d; where = "f " + f + ", w " + w + ", tau H " + tauH + ", mu " + mu + ": sampled " + (sum / n).ToString("0.000") + ", closed " + cf.ToString("0.000"); }
                        }
            Console.WriteLine("T_span against sampled columns: worst " + worst.ToString("0.0000") + " at " + where);
            Assert.IsTrue(worst < 0.02, "worst " + worst + " at " + where);
        }

        private static double Normal(Random r)
        {
            double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }
    }
}
