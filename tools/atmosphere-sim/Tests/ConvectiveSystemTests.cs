using System;
using System.Collections.Generic;
using System.Threading;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 9 step 3 (konzepte/9.md section 8): the N7 list of organised convective systems. Purity, frozen birth values, the search reach, the density measured.
    [TestClass]
    public class ConvectiveSystemTests
    {
        public TestContext TestContext { get; set; }

        private const double Day = 21600.0;

        private static WeatherGenerator Kerbin(ulong seed = 3) { return new WeatherGenerator(BodyParams.KerbinLike(), seed); }

        private static List<ConvectiveSystem> List(WeatherGenerator g, double ut)
        {
            var l = new List<ConvectiveSystem>();
            g.Systems(ut, l);
            return l;
        }

        [TestMethod]
        public void TheTropicsHaveSystemsAndEachIsAliveAndInsideItsLife()
        {
            var g = Kerbin();
            int total = 0;
            for (int k = 0; k < 8; k++)
            {
                double ut = 1983600.0 + k * 9000.0;
                foreach (ConvectiveSystem s in List(g, ut))
                {
                    total++;
                    Assert.IsTrue(s.AgeS > 0.0 && s.AgeS < s.LifeS, "age " + s.AgeS + " of " + s.LifeS);
                    Assert.IsTrue(s.Envelope > 0.0 && s.Envelope <= 1.0);
                    Assert.IsTrue(s.Margin > 0.0 && s.PresenceAtBirth > 0.0);
                    Assert.IsTrue(Math.Abs(s.LatRad) < 1.3);
                }
            }
            Assert.IsTrue(total > 0, "no system in 8 times");
        }

        [TestMethod]
        public void ASystemsValuesAreFrozenAtBirth()
        {
            var g = Kerbin();
            double ut = 1983600.0;
            List<ConvectiveSystem> now = List(g, ut);
            Assert.IsTrue(now.Count > 0);
            List<ConvectiveSystem> later = List(g, ut + 1800.0);
            int matched = 0;
            foreach (ConvectiveSystem a in now)
                foreach (ConvectiveSystem b in later)
                {
                    if (a.Row != b.Row || a.Col != b.Col || a.Bucket != b.Bucket) continue;
                    matched++;
                    Assert.AreEqual(a.T0S, b.T0S);
                    Assert.AreEqual(a.LifeS, b.LifeS);
                    Assert.AreEqual(a.Strength, b.Strength);
                    Assert.AreEqual(a.Margin, b.Margin);
                    Assert.AreEqual(a.PresenceAtBirth, b.PresenceAtBirth);
                    Assert.AreEqual(a.RadiusM, b.RadiusM);
                    Assert.AreEqual(a.LatBirthRad, b.LatBirthRad);
                    Assert.AreEqual(a.LonBirthRad, b.LonBirthRad);
                    // it moved with its row's steering, not jumped
                    double dLon = Math.Abs(Math.IEEERemainder(b.LonRad - a.LonRad, 2.0 * Math.PI));
                    Assert.IsTrue(dLon * 600000.0 * Math.Cos(a.LatRad) < 1800.0 * 40.0, "moved " + dLon);
                }
            Assert.IsTrue(matched > 0, "no system lives across half an hour");
        }

        [TestMethod]
        public void TheListIsPureInAnyOrderAndOnAnyThread()
        {
            double[] uts = { 1983600.0, 1990000.0, 1983600.0 + 3 * Day, 1983600.0 };
            var g = Kerbin();
            var first = new List<List<ConvectiveSystem>>();
            foreach (double ut in uts) first.Add(List(g, ut));
            // another generator on another thread, the times in reverse order
            var other = new List<ConvectiveSystem>[uts.Length];
            var th = new Thread(() =>
            {
                var g2 = Kerbin();
                for (int k = uts.Length - 1; k >= 0; k--) other[k] = List(g2, uts[k]);
            });
            th.Start(); th.Join();
            for (int k = 0; k < uts.Length; k++)
            {
                Assert.AreEqual(first[k].Count, other[k].Count, "count at " + uts[k]);
                for (int q = 0; q < first[k].Count; q++)
                {
                    Assert.AreEqual(first[k][q].Row, other[k][q].Row);
                    Assert.AreEqual(first[k][q].Col, other[k][q].Col);
                    Assert.AreEqual(first[k][q].Strength, other[k][q].Strength);
                    Assert.AreEqual(first[k][q].LonRad, other[k][q].LonRad);
                }
            }
            // the samples: the same value whatever was asked before
            var g3 = Kerbin();
            double lat = 0.05, lon = 1.0, l1, m1, h1, l2, m2, h2, x, y, z;
            g3.SystemAscent(lat, lon, uts[1], out l1, out m1, out h1);
            g3.SystemAscent(-0.2, -2.0, uts[2], out x, out y, out z);
            g3.SystemAscent(lat, lon, uts[1], out l2, out m2, out h2);
            Assert.AreEqual(l1, l2); Assert.AreEqual(m1, m2); Assert.AreEqual(h1, h2);
        }

        [TestMethod]
        public void TheSearchMissesNoSystemAgainstABruteForceList()
        {
            var g = Kerbin();
            BodyParams body = BodyParams.KerbinLike();
            double a = body.RadiusM;
            double rowH = body.ConvSystemRowDepths * body.TropopauseM / a;
            for (int k = 0; k < 4; k++)
            {
                double ut = 1983600.0 + k * 15000.0;
                List<ConvectiveSystem> all = List(g, ut);
                int nonZero = 0;
                for (double lat = -1.25; lat <= 1.25; lat += 0.013)
                    for (double lon = -Math.PI; lon < Math.PI; lon += 0.017)
                    {
                        double bl = 0, bm = 0, bh = 0;
                        foreach (ConvectiveSystem s in all)
                        {
                            double cosC = Math.Cos((s.Row + 0.5) * rowH);
                            double dx = a * cosC * Math.IEEERemainder(lon - s.LonRad, 2.0 * Math.PI), dy = a * (lat - s.LatRad);
                            double ca = Math.Cos(s.AxisRad), sa = Math.Sin(s.AxisRad);
                            double px = (dx * ca + dy * sa) / (s.RadiusM * s.Aspect), py = (-dx * sa + dy * ca) * s.Aspect / s.RadiusM;
                            double r2 = px * px + py * py;
                            if (r2 > WeatherGenerator.SystemCutR2) continue;
                            double st = s.Strength * s.Envelope;
                            bl = Math.Max(bl, st * Math.Exp(-r2)); bm = Math.Max(bm, st * Math.Exp(-r2 / 1.44)); bh = Math.Max(bh, st * Math.Exp(-r2 / 2.56));
                        }
                        double l, m, h;
                        g.SystemAscent(lat, lon, ut, out l, out m, out h);
                        if (bh > 0) nonZero++;
                        Assert.AreEqual(bl, l, 1e-9, "low at " + lat + ", " + lon);
                        Assert.AreEqual(bm, m, 1e-9, "mid at " + lat + ", " + lon);
                        Assert.AreEqual(bh, h, 1e-9, "high at " + lat + ", " + lon);
                    }
                Assert.IsTrue(nonZero > 100, "the systems reach " + nonZero + " points");
            }
        }

        [TestMethod]
        public void TheDensityIsMeasured()
        {
            // the measure the owner's look calibrates (konzepte/9.md R-I17: SystemsPerMkm2; "Earth 3.5 per million km2" is quoted in E40 and NOT VERIFIED)
            var g = Kerbin();
            BodyParams body = BodyParams.KerbinLike();
            double a = body.RadiusM;
            // the area within 30 degrees of the equator
            double area = 2.0 * Math.PI * a * a * 2.0 * Math.Sin(Math.PI / 6.0);
            double n = 0; int times = 40;
            for (int k = 0; k < times; k++)
            {
                double ut = 1983600.0 + k * 7919.0;
                foreach (ConvectiveSystem s in List(g, ut))
                    if (Math.Abs(s.LatRad) < Math.PI / 6.0) n += 1;
            }
            double perMkm2 = n / times / (area / 1e12);
            TestContext.WriteLine("systems alive within 30 degrees: " + (n / times).ToString("F1") + ", per million km2: " + perMkm2.ToString("F1"));
            Assert.IsTrue(perMkm2 > 0.0 && !double.IsNaN(perMkm2));
        }
    }
}
