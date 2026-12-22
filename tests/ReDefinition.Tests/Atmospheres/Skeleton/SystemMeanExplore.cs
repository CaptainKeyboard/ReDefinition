using System;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.SkeletonTests
{
    // D-GF-134 step 4: THE SYSTEMS' MEAN ACROSS SEEDS AND ITS COST. Kerbin (P11's home raster) with four seeds: the once-per-body cost of
    // SystemMean.Compute (.NET, the pool's workers) and the spread of the means between seeds against the model's own variability (the sd in
    // time of the per-UT zonal mean, same rows). Information only (Explore): it decides whether one canonical seed serves every save.
    [TestClass]
    public class SystemMeanExplore
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;

        [TestMethod, TestCategory("Explore")]
        public void TheSystemsMeanSpreadBetweenSeedsAndItsCost()
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            raster.Derive(sheet);
            ulong[] seeds = { 0x5EEDUL, 0x1234UL, 0xBEEFUL, 0x77777UL };
            var means = new SystemMean[seeds.Length];
            for (int s = 0; s < seeds.Length; s++)
            {
                var sw = Stopwatch.StartNew();
                var b = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, seeds[s], raster);
                sw.Stop();
                means[s] = b.SystemsMean;
                Console.WriteLine("seed " + seeds[s].ToString("X") + ": body with the systems' mean " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s (workers "
                                  + Environment.ProcessorCount + ")");
                if (s == 0)
                {
                    // the time-sd of the per-UT zonal mean at 10 m and level 2 is the model's own variability (SURFACE-WIND-CHECK (1): ~0.9-1.1 at 10 m)
                    var sk = new Skeleton(b);
                    double spacing = SystemMean.Spacing(b), sf = b.SpeedFactor;
                    foreach (int i in new[] { 7, 12, 18, 22 })
                    {
                        double m0 = 0.0, q0 = 0.0, m2 = 0.0, q2 = 0.0;
                        var z0 = new double[40];
                        var z2 = new double[40];
                        var sc = new SystemWinds.Scratch();
                        for (int t = 0; t < 40; t++)
                        {
                            SkeletonSnapshot snap = sk.Catalogue.At((t + 0.5) * spacing);
                            for (int x = 0; x < SystemMean.Longitudes; x++)
                            {
                                SystemWinds.At(b, snap, i * 2.5 * Math.PI / 180.0, -Math.PI + (x + 0.5) * 2.0 * Math.PI / SystemMean.Longitudes, sc);
                                z0[t] += sc.E[0] / sf / SystemMean.Longitudes;
                                z2[t] += sc.E[2] / sf / SystemMean.Longitudes;
                            }
                            m0 += z0[t] / 40;
                            m2 += z2[t] / 40;
                        }
                        for (int t = 0; t < 40; t++)
                        {
                            q0 += (z0[t] - m0) * (z0[t] - m0) / 40;
                            q2 += (z2[t] - m2) * (z2[t] - m2) / 40;
                        }
                        Console.WriteLine("row " + (i * 2.5).ToString("0.0") + " deg: time-sd of the zonal mean u (NH) 10 m " + Math.Sqrt(q0).ToString("0.00")
                                          + ", level 2 " + Math.Sqrt(q2).ToString("0.00") + " m/s ref");
                    }
                }
            }
            for (int k = 0; k < 4; k++)
            {
                double worst = 0.0, rms = 0.0;
                int n = 0;
                for (int s = 1; s < seeds.Length; s++)
                    for (int i = 0; i < ClimateWindRows.Rows; i++)
                    {
                        double de = means[s].East(i, k) - means[0].East(i, k), dp = means[s].Pole(i, k) - means[0].Pole(i, k);
                        double d = Math.Sqrt(de * de + dp * dp);
                        worst = Math.Max(worst, d);
                        rms += d * d;
                        n++;
                    }
                Console.WriteLine("level " + k + ": seed spread of the systems' mean (vs seed 0) rms " + Math.Sqrt(rms / n).ToString("0.000") + ", worst "
                                  + worst.ToString("0.000") + " m/s ref");
            }
            double wq = 0.0;
            for (int s = 1; s < seeds.Length; s++)
                for (int i = 0; i < ClimateWindRows.Rows; i++)
                    wq = Math.Max(wq, Math.Abs(means[s].Square0(i) - means[0].Square0(i)));
            Console.WriteLine("level 0 mean square: worst seed difference " + wq.ToString("0.00") + " m2/s2 ref");
        }
    }
}
