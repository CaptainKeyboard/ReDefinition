using System;
using System.Collections.Generic;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 9 step 4.1 (konzepte/9.md section 3 "Children"): the towers of the convective systems.
    [TestClass]
    public class ConvectiveTowerTests
    {
        public TestContext TestContext { get; set; }

        private static WeatherGenerator Kerbin() { return new WeatherGenerator(BodyParams.KerbinLike(), 3); }

        private static List<ConvectiveTower> Towers(WeatherGenerator g, double ut)
        {
            var l = new List<ConvectiveTower>();
            g.Towers(ut, l, new List<ConvectiveSystem>());
            return l;
        }

        private static string Id(ConvectiveTower t) { return t.SystemRow + "/" + t.SystemCol + "/" + t.SystemBucket + "/" + t.Generation + "/" + t.Index; }

        [TestMethod]
        public void EverySystemHasAtMostAboutSixteenTowersAliveAndEachIsInsideItsLife()
        {
            var g = Kerbin();
            int total = 0, most = 0;
            for (int k = 0; k < 12; k++)
            {
                var per = new Dictionary<string, int>();
                foreach (ConvectiveTower t in Towers(g, 1983600.0 + k * 5003.0))
                {
                    total++;
                    Assert.IsTrue(t.AgeS > 0.0 && t.AgeS < t.LifeS);
                    Assert.IsTrue(t.LifeS >= WeatherGenerator.ChildLifeMinS && t.LifeS <= WeatherGenerator.ChildLifeMinS + WeatherGenerator.ChildLifeSpanS);
                    Assert.IsTrue(t.Envelope > 0.0 && t.Envelope <= 1.0 && t.Strength > 0.0 && t.RadiusM > 0.0);
                    string sys = t.SystemRow + "/" + t.SystemCol + "/" + t.SystemBucket;
                    int c; per.TryGetValue(sys, out c); per[sys] = c + 1;
                    if (c + 1 > most) most = c + 1;
                }
            }
            TestContext.WriteLine("towers over 12 times: " + total + ", most alive in one system: " + most);
            Assert.IsTrue(total > 0);
            Assert.IsTrue(most <= 16, "most alive in one system " + most);
        }

        [TestMethod]
        public void TheLineageStaysBoundedAndATowerStandsStillInItsSystemsFrame()
        {
            var g = Kerbin();
            double a = BodyParams.KerbinLike().RadiusM;
            double ut = 1983600.0;
            var systems = new List<ConvectiveSystem>();
            g.Systems(ut, systems);
            var byId = new Dictionary<string, ConvectiveSystem>();
            foreach (ConvectiveSystem s in systems) byId[s.Row + "/" + s.Col + "/" + s.Bucket] = s;
            var later = new Dictionary<string, ConvectiveTower>();
            foreach (ConvectiveTower t in Towers(g, ut + 300.0)) later[Id(t)] = t;
            int moved = 0;
            foreach (ConvectiveTower t in Towers(g, ut))
            {
                ConvectiveSystem s = byId[t.SystemRow + "/" + t.SystemCol + "/" + t.SystemBucket];
                double dn = a * (t.LatRad - s.LatRad), de = a * Math.Cos(s.LatRad) * Math.IEEERemainder(t.LonRad - s.LonRad, 2 * Math.PI);
                double bound = WeatherGenerator.LineageDepth * WeatherGenerator.OutflowShare * s.RadiusM * 1.0001;
                Assert.IsTrue(Math.Sqrt(dn * dn + de * de) <= bound, "a tower " + Math.Sqrt(dn * dn + de * de) + " m from its centre, bound " + bound);
                ConvectiveTower u;
                if (!later.TryGetValue(Id(t), out u)) continue;
                // the system moved; the tower's offset from it did not
                double dLon = Math.IEEERemainder(u.LonRad - t.LonRad, 2 * Math.PI);
                Assert.AreEqual(t.LatRad, u.LatRad, 1e-12);
                moved++;
                Assert.IsTrue(Math.Abs(dLon) * a < 300.0 * 40.0, "a tower jumped " + dLon * a + " m in 5 min");
            }
            Assert.IsTrue(moved > 0);
        }

        [TestMethod]
        public void ATowersStrengthRisesFromNothingAndTheListIsPure()
        {
            var g = Kerbin();
            double ut = 1990000.0;
            List<ConvectiveTower> first = Towers(g, ut), again = Towers(new WeatherGenerator(BodyParams.KerbinLike(), 3), ut);
            Assert.AreEqual(first.Count, again.Count);
            for (int k = 0; k < first.Count; k++) { Assert.AreEqual(Id(first[k]), Id(again[k])); Assert.AreEqual(first[k].Strength, again[k].Strength); }
            // a tower's strength at its first seconds is near nothing (no pop)
            foreach (ConvectiveTower t in first)
            {
                List<ConvectiveTower> atBirth = Towers(g, t.BirthS + 1.0);
                foreach (ConvectiveTower b in atBirth)
                    if (Id(b) == Id(t)) Assert.IsTrue(b.Strength < 1e-4, "a tower born with strength " + b.Strength);
            }
        }
    }
}
