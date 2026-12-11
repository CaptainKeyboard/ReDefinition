using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.SkeletonTests
{
    // S0 P18 MASS BALANCE OF w (P19-CHECK 3; continuity: the area-mean vertical velocity per level is ~0). 12 UTs over 240 Kerbin days x
    // 20 000 uniform points on the sphere (area-weighted, independent of the balance's own Fibonacci points), per w level: the area mean,
    // the area mean of |w|, the share rising faster than 1 cm/s reference. Bar: |area mean w| <= 0.1 x area mean |w| (coordinator).
    // Also printed: the same without the global balance (raw: the envelope fix alone).
    [TestClass]
    public class P18MassBalanceTests
    {
        [TestMethod]
        public void TheAreaMeanWIsBalancedPerLevel()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster r = P11TerrainRasterTests.HomeRaster();
            r.Derive(sheet);
            var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, r);
            var sk = new Skeleton(body);
            var rng = new Random(1812);
            var o = new SkeletonSample();
            double wf = body.WFactor;
            var mean = new double[2, 3];
            var abs = new double[2, 3];
            var up = new double[2, 3];
            int n = 0;
            for (int u = 0; u < 12; u++)
            {
                double ut = 1e7 + Math.Floor(rng.NextDouble() * 240.0 * 21549.425 / 600.0) * 600.0;
                SkeletonSnapshot snap = sk.At(ut);
                double[] comp = snap.WComp;
                for (int i = 0; i < 20000; i++)
                {
                    double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                    for (int pass = 0; pass < 2; pass++)
                    {
                        snap.WComp = pass == 0 ? null : comp;
                        sk.Sample(snap, lat, lon, o);
                        for (int k = 0; k < 3; k++)
                        {
                            double w = o.W[k] / wf;
                            mean[pass, k] += w;
                            abs[pass, k] += Math.Abs(w);
                            if (w > 0.01) up[pass, k]++;
                        }
                    }
                    n++;
                }
                snap.WComp = comp;
            }
            bool ok = true;
            for (int pass = 0; pass < 2; pass++)
                for (int k = 0; k < 3; k++)
                {
                    double m = mean[pass, k] / n, a = abs[pass, k] / n;
                    Console.WriteLine((pass == 0 ? "raw (envelope fix only)" : "balanced") + " level " + k + ": area mean w " + m.ToString("+0.00000;-0.00000", CultureInfo.InvariantCulture)
                                      + " m/s ref, mean |w| " + a.ToString("0.00000", CultureInfo.InvariantCulture) + ", ratio " + (m / a).ToString("+0.000;-0.000", CultureInfo.InvariantCulture)
                                      + ", area rising > 1 cm/s " + (100.0 * up[pass, k] / n).ToString("0.0", CultureInfo.InvariantCulture) + " %");
                    if (pass == 1 && Math.Abs(m) > 0.1 * a) ok = false;
                }
            Assert.IsTrue(ok, "|area mean w| <= 0.1 x area mean |w| on every level");
        }
    }
}
