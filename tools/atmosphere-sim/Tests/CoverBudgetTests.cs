using System;
using System.Diagnostics;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 1a step 1 (konzepte/1a.md section 8): the cover budget's law and its union.
    [TestClass]
    public class CoverBudgetTests
    {
        // P(G1 > 0, G2 > 0) for a correlation rho is 1/4 + asin(rho) / (2 pi) (Sheppard), so two layers at 0.5 cover 1 - that.
        private static double TwoHalfLayers(double rho) { return 1.0 - (0.25 + Math.Asin(rho) / (2.0 * Math.PI)); }

        [TestMethod]
        public void PhiAndProbitAreAccurate()
        {
            Assert.AreEqual(0.5, CoverBudget.PhiExact(0.0), 1e-7);
            Assert.AreEqual(0.841344746, CoverBudget.PhiExact(1.0), 1e-7);
            Assert.AreEqual(0.022750132, CoverBudget.PhiExact(-2.0), 1e-7);
            for (double x = -7.5; x <= 7.5; x += 0.013) Assert.AreEqual(CoverBudget.PhiExact(x), CoverBudget.Phi(x), 2e-6, "table at " + x);
            for (double p = 0.002; p <= 0.998; p += 0.0037) Assert.AreEqual(p, CoverBudget.PhiExact(CoverBudget.Probit(p)), 1e-7, "probit at " + p);
        }

        [TestMethod]
        public void NoAscentNoCloudAtAnyMoistureOrDescent()
        {
            var k = CoverBudget.Coefficients.Default;
            for (int level = 0; level < 3; level++)
                for (double m = 0.0; m <= 3.0; m += 0.25)
                    for (double d = 0.0; d <= 1.0; d += 0.25)
                        Assert.AreEqual(0.0, CoverBudget.LevelFraction(k, level, m, d, 0.0), 0.0, "level " + level + " M " + m + " D " + d);
        }

        [TestMethod]
        public void FractionIsMonotoneAndSaturatesAtTheLevelsAscent()
        {
            var k = CoverBudget.Coefficients.Default;
            for (int level = 0; level < 3; level++)
            {
                double prev = 0.0;
                for (double a = 0.0; a <= 1.2; a += 0.01)
                {
                    double f = CoverBudget.LevelFraction(k, level, 1.0, 0.0, a);
                    Assert.IsTrue(f >= prev - 1e-12, "monotone at level " + level + " A " + a);
                    prev = f;
                }
                Assert.AreEqual(1.0, CoverBudget.LevelFraction(k, level, 1.0, 0.0, k.ASat(level)), 1e-12, "saturated at ASat, level " + level);
                Assert.AreEqual(0.0, CoverBudget.Fraction(k, level, k.Rhc(level)), 0.0, "0 at RHc, level " + level);
                // descent dries: the same ascent gives less cloud
                Assert.IsTrue(CoverBudget.LevelFraction(k, level, 1.0, 0.5, 0.3) < CoverBudget.LevelFraction(k, level, 1.0, 0.0, 0.3), "descent, level " + level);
            }
        }

        [TestMethod]
        public void UnionMatchesTheTwoLayerCheckValues()
        {
            var f = new[] { 0.5, 0.5 };
            Assert.AreEqual(0.6024, TwoHalfLayers(0.8), 1e-4);
            Assert.AreEqual(0.6395, TwoHalfLayers(0.64), 1e-4);
            foreach (double rho in new[] { 0.2, 0.5, 0.64, 0.8, 0.9, 0.95 })
            {
                double c = CoverBudget.Union(f, 2, rho);
                Console.WriteLine("rho " + rho + ": union " + c.ToString("F5") + " exact " + TwoHalfLayers(rho).ToString("F5"));
                Assert.AreEqual(TwoHalfLayers(rho), c, 2e-3, "rho " + rho);
            }
            Assert.AreEqual(0.75, CoverBudget.Union(f, 2, 0.0), 1e-12, "random overlap");
        }

        [TestMethod]
        public void UnionMatchesMonteCarloAndStaysBetweenMaxAndRandom()
        {
            var rnd = new Random(1234);
            var f = new double[4];
            double worst = 0.0;
            // 24 trials of 40k samples: the Monte Carlo noise (sd about 0.0025) is below the 0.01 tolerance; the quadrature's own accuracy is
            // checked exactly by the two-layer values above, so this test only guards the n > 2 product and the bounds.
            for (int trial = 0; trial < 24; trial++)
            {
                int n = 2 + trial % 3;
                for (int k = 0; k < n; k++) f[k] = rnd.NextDouble();
                double rho = new[] { 0.3, 0.64, 0.8, 0.95 }[trial % 4];
                double c = CoverBudget.Union(f, n, rho);
                // Monte Carlo of the same model
                const int samples = 40000;
                int inside = 0;
                double sa = Math.Sqrt(rho), sb = Math.Sqrt(1.0 - rho);
                var t = new double[n];
                for (int k = 0; k < n; k++) t[k] = CoverBudget.Probit(f[k]);
                for (int s = 0; s < samples; s++)
                {
                    double x = Gauss(rnd);
                    bool any = false;
                    for (int k = 0; k < n && !any; k++) any = sa * x + sb * Gauss(rnd) < t[k];
                    if (any) inside++;
                }
                double mc = (double)inside / samples;
                worst = Math.Max(worst, Math.Abs(mc - c));
                double maxF = 0, open = 1;
                for (int k = 0; k < n; k++) { maxF = Math.Max(maxF, f[k]); open *= 1 - f[k]; }
                Assert.IsTrue(c >= maxF - 1e-12 && c <= 1 - open + 1e-12, "bounds, trial " + trial);
                Assert.AreEqual(mc, c, 1e-2, "trial " + trial + " n " + n + " rho " + rho);
            }
            Console.WriteLine("worst |union - Monte Carlo| " + worst.ToString("F5"));
        }

        [TestMethod]
        public void UnionOfAGlobeOfFourLevelsIsCheap()
        {
            var f = new double[4];
            var rnd = new Random(7);
            const int texels = 512 * 256;
            var sw = Stopwatch.StartNew();
            double acc = 0;
            for (int i = 0; i < texels; i++)
            {
                for (int k = 0; k < 4; k++) f[k] = rnd.NextDouble() < 0.3 ? 0.0 : rnd.NextDouble();
                acc += CoverBudget.Union(f, 4, 0.64);
            }
            sw.Stop();
            Console.WriteLine("union over " + texels + " texels x 4 levels: " + sw.ElapsedMilliseconds + " ms (mean " + (acc / texels).ToString("F3") + ")");
            Assert.IsTrue(sw.ElapsedMilliseconds < 120, "union too slow for the map round (48 ms measured 11-30 with the tables)");
        }

        private static double Gauss(Random r)
        {
            double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }
    }
}
