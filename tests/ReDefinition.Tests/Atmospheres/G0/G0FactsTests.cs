using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.G0
{
    // The quantities the G0 probe derives from P1-v3 WP1's facts: the WMO tropopause, the pressure's e-folding height, the ideal scale height,
    // the 0 C level. Harness: tests the game-run test harness, not the product.
    [TestClass, TestCategory("Harness")]
    public class G0FactsTests
    {
        private static void Profile(double lapseBelow, double tropopauseM, double topM, out List<double> z, out List<double> t)
        {
            z = new List<double>();
            t = new List<double>();
            for (double h = 0; h <= topM; h += 1000.0)
            {
                z.Add(h);
                t.Add(h <= tropopauseM ? 300.0 - lapseBelow * h / 1000.0 : 300.0 - lapseBelow * tropopauseM / 1000.0);
            }
        }

        [TestMethod]
        public void TheTropopauseIsTheFirstLevelWhereTheLapseStaysAtTwoKelvinPerKilometre()
        {
            List<double> z, t;
            Profile(6.5, 11000.0, 30000.0, out z, out t);
            Assert.AreEqual(11000.0, G0Facts.Tropopause(z, t), 1e-9);
        }

        [TestMethod]
        public void AShortIsothermalLayerIsNoTropopause()
        {
            List<double> z, t;
            Profile(6.5, 30000.0, 30000.0, out z, out t);
            // An isothermal layer of 1 km at 5 km, then the lapse goes on: the 2 km above do not hold.
            for (int i = 0; i < z.Count; i++)
            {
                if (z[i] == 6000.0) t[i] = t[i - 1];
                if (z[i] > 6000.0) t[i] += 6.5;
            }
            Assert.IsTrue(double.IsNaN(G0Facts.Tropopause(z, t)));
        }

        [TestMethod]
        public void ANearlyIsothermalSurfaceLayerIsNotTheTropopause()
        {
            // Duna's mean game profile from K-G0 full (12-04), first 25 km: 0.2 and 0.9 K/km near the ground, then a troposphere.
            double[] k = { 234.913, 234.713, 233.851, 232.442, 230.531, 228.162, 225.381, 222.231, 218.759, 215.008, 211.024, 206.851, 202.534,
                           198.118, 193.647, 189.167, 184.723, 180.358, 176.118, 172.048, 168.193, 164.597, 161.304, 158.361, 155.811 };
            var z = new List<double>();
            for (int i = 0; i < k.Length; i++) z.Add(i * 1000.0);
            double t = G0Facts.Tropopause(z, k);
            Assert.AreNotEqual(0.0, t, "the plain rule's answer for this profile");
            // The profile has no level with a lapse of 2 K/km or less above its troposphere within 25 km.
            Assert.IsTrue(double.IsNaN(t), "got " + t);
        }

        [TestMethod]
        public void ThePressureFoldsToOneOverEAtTheScaleHeight()
        {
            var z = new List<double>();
            var p = new List<double>();
            for (double h = 0; h <= 30000.0; h += 100.0)
            {
                z.Add(h);
                p.Add(101.325 * Math.Exp(-h / 5600.0));
            }
            Assert.AreEqual(5600.0, G0Facts.ScaleHeightFromPressure(z, p), 1.0);
            Assert.IsTrue(double.IsNaN(G0Facts.ScaleHeightFromPressure(new[] { 0.0, 100.0 }, new[] { 1.0, 0.9 })));
        }

        [TestMethod]
        public void TheIdealScaleHeightIsRTOverMg()
        {
            Assert.AreEqual(8.314 * 288.0 / (0.02896 * 9.81), G0Facts.ScaleHeightIdeal(8.314, 288.0, 0.02896, 9.81), 1e-9);
            Assert.IsTrue(double.IsNaN(G0Facts.ScaleHeightIdeal(8.314, 288.0, 0.0, 9.81)));
        }

        [TestMethod]
        public void TheZeroCelsiusLevelIsInterpolatedBetweenSamples()
        {
            var z = new List<double> { 0, 100, 200, 300 };
            var t = new List<double> { 274.15, 273.65, 273.15 - 0.5, 272.0 };
            Assert.AreEqual(150.0, G0Facts.FirstAtOrBelow(z, t, 273.15), 1e-9);
            Assert.AreEqual(0.0, G0Facts.FirstAtOrBelow(z, new List<double> { 270, 260, 250, 240 }, 273.15));
            Assert.IsTrue(double.IsNaN(G0Facts.FirstAtOrBelow(z, new List<double> { 300, 299, 298, 297 }, 273.15)));
        }
    }
}
