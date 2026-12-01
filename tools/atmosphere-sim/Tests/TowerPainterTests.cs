using System;
using System.Collections.Generic;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 9 step 4.2 (konzepte/9.md section 6: "A tower's summed share is constant within 10 % while it crosses texels"): the area-share painter.
    [TestClass]
    public class TowerPainterTests
    {
        private const double A = 600000.0;
        private const int W = 512, H = 256;

        private static double CoveredAreaM2(float[] share)
        {
            double sum = 0.0, dLat = Math.PI / H, dLon = 2.0 * Math.PI / W;
            for (int y = 0; y < H; y++)
            {
                double latTop = 0.5 * Math.PI - y * dLat;
                double area = A * A * dLon * (Math.Sin(latTop) - Math.Sin(latTop - dLat));
                for (int x = 0; x < W; x++) sum += share[y * W + x] * area;
            }
            return sum;
        }

        private static ConvectiveTower Tower(double lat, double lon, double radiusM, double envelope = 1.0)
        {
            return new ConvectiveTower { LatRad = lat, LonRad = lon, RadiusM = radiusM, Envelope = envelope, Strength = 1.0, LifeS = 3600.0, AgeS = 1800.0 };
        }

        [TestMethod]
        public void ATowersSummedShareIsItsDiscWhereverItStands()
        {
            var share = new float[W * H];
            double r = 4500.0, disc = Math.PI * r * r;
            double lo = double.MaxValue, hi = 0.0;
            // across two texels in 40 steps, at the equator and at 30 degrees
            foreach (double lat0 in new[] { 0.0, 0.52 })
                for (int k = 0; k < 40; k++)
                {
                    double lon = 0.3 + k * (2.0 * 2.0 * Math.PI / W) / 40.0, lat = lat0 + k * (Math.PI / H) / 40.0;
                    TowerPainter.Paint(new List<ConvectiveTower> { Tower(lat, lon, r) }, A, W, H, share);
                    double ratio = CoveredAreaM2(share) / disc;
                    lo = Math.Min(lo, ratio); hi = Math.Max(hi, ratio);
                    for (int i = 0; i < share.Length; i++) Assert.IsTrue(share[i] >= 0f && share[i] <= 1f);
                }
            Assert.IsTrue(lo > 0.95 && hi < 1.05, "the summed share over the disc ran from " + lo + " to " + hi);
        }

        [TestMethod]
        public void ATowerGrowsFromNothingAndTwoTowersJoinAsAUnion()
        {
            var share = new float[W * H];
            TowerPainter.Paint(new List<ConvectiveTower> { Tower(0.1, 0.2, 4500.0, 0.0) }, A, W, H, share);
            Assert.AreEqual(0.0, CoveredAreaM2(share), 1e-6);
            TowerPainter.Paint(new List<ConvectiveTower> { Tower(0.1, 0.2, 4500.0, 0.25) }, A, W, H, share);
            Assert.AreEqual(0.25 * Math.PI * 4500.0 * 4500.0, CoveredAreaM2(share), 0.05 * 0.25 * Math.PI * 4500.0 * 4500.0);
            // two towers on one spot cover no more than one texel's whole
            TowerPainter.Paint(new List<ConvectiveTower> { Tower(0.1, 0.2, 20000.0), Tower(0.1, 0.2, 20000.0) }, A, W, H, share);
            float most = 0f;
            foreach (float v in share) most = Math.Max(most, v);
            Assert.IsTrue(most <= 1f && most > 0.99f);
        }
    }
}
