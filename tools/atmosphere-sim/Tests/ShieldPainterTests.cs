using System;
using System.Collections.Generic;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 9 step 4.2b (konzepte/9.md section 3 "Shield" and section 6's acceptances): the anvil discs of the systems' children and their soft union.
    [TestClass]
    public class ShieldPainterTests
    {
        public TestContext TestContext { get; set; }

        private const int W = 512, H = 256;

        private static WeatherGenerator Kerbin() { return new WeatherGenerator(BodyParams.KerbinLike(), 3); }

        private static List<AnvilDisc> Discs(WeatherGenerator g, double ut)
        {
            var l = new List<AnvilDisc>();
            g.AnvilDiscs(ut, l, new List<ConvectiveSystem>());
            return l;
        }

        [TestMethod]
        public void EveryDiscIsInsideItsLawAndTheShieldsAreThere()
        {
            var g = Kerbin();
            List<AnvilDisc> discs = Discs(g, 1983600.0);
            var towers = new List<ConvectiveTower>();
            g.Towers(1983600.0, towers, new List<ConvectiveSystem>());
            Assert.IsTrue(discs.Count > towers.Count, "the discs outlive their towers: " + discs.Count + " discs, " + towers.Count + " towers");
            double rMin = double.MaxValue, rMax = 0.0;
            foreach (AnvilDisc d in discs)
            {
                Assert.IsTrue(d.Weight > 0.0 && d.Weight <= 1.0);
                Assert.IsTrue(d.RadiusM > 0.0);
                rMin = Math.Min(rMin, d.RadiusM); rMax = Math.Max(rMax, d.RadiusM);
            }
            var share = new float[W * H];
            int drawn = ShieldPainter.Paint(discs, g.Body.RadiusM, W, H, share);
            double covered = 0.0;
            foreach (float v in share) { Assert.IsTrue(v >= 0f && v <= 1f); covered += v; }
            TestContext.WriteLine(discs.Count + " discs (" + towers.Count + " towers alive), radius " + (rMin / 1000).ToString("F1") + " to " + (rMax / 1000).ToString("F1")
                + " km, drawn " + drawn + ", shield texels (summed share) " + covered.ToString("F0"));
            Assert.IsTrue(covered > 0.0);
        }

        [TestMethod]
        public void TheShieldChangesLittleBetweenTwoRounds()
        {
            // section 6: "Shield cover changes < 5 % per round at a birth or a death": the map round is about 1 s of game time without warp; at 10 s (the map
            // smoothness test's step) the largest change of a texel stays below 0.05
            var g = Kerbin();
            var a = new float[W * H];
            var b = new float[W * H];
            double worst = 0.0;
            for (int k = 0; k < 6; k++)
            {
                double ut = 1983600.0 + k * 7919.0;
                ShieldPainter.Paint(Discs(g, ut), g.Body.RadiusM, W, H, a);
                ShieldPainter.Paint(Discs(g, ut + 10.0), g.Body.RadiusM, W, H, b);
                for (int i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
            }
            TestContext.WriteLine("the largest change of a texel in 10 s: " + worst.ToString("F4"));
            Assert.IsTrue(worst < 0.05, "a shield texel changed " + worst + " in 10 s");
        }

        [TestMethod]
        public void TwoDiscsMergeAndADiscWithNoWeightDrawsNothing()
        {
            var share = new float[W * H];
            ShieldPainter.Paint(new List<AnvilDisc> { new AnvilDisc { LatRad = 0.1, LonRad = 0.2, RadiusM = 30000.0, Weight = 0.0 } }, 600000.0, W, H, share);
            foreach (float v in share) Assert.AreEqual(0f, v);
            // two discs of 30 km whose centres are 1.2 radii apart: the texel midway is covered (the union closes the gap, section 6: "merge below a spacing of 1.2")
            double dLon = 1.2 * 30000.0 / 600000.0;
            ShieldPainter.Paint(new List<AnvilDisc>
            {
                new AnvilDisc { LatRad = 0.0, LonRad = 0.2, RadiusM = 30000.0, Weight = 1.0 },
                new AnvilDisc { LatRad = 0.0, LonRad = 0.2 + dLon, RadiusM = 30000.0, Weight = 1.0 }
            }, 600000.0, W, H, share);
            double midLon = 0.2 + 0.5 * dLon;
            int x = (int)Math.Floor((midLon + Math.PI) / (2.0 * Math.PI / W)), y = H / 2 - 1;
            Assert.IsTrue(share[y * W + x] > 0.9f, "midway " + share[y * W + x]);
        }

        [TestMethod, TestCategory("Bench")]
        public void TheShieldsPaintInAFewMilliseconds()
        {
            var g = Kerbin();
            var share = new float[W * H];
            List<AnvilDisc> discs = Discs(g, 1983600.0);
            ShieldPainter.Paint(discs, g.Body.RadiusM, W, H, share);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int k = 0; k < 5; k++) { discs = Discs(g, 1983600.0 + k); ShieldPainter.Paint(discs, g.Body.RadiusM, W, H, share); }
            double ms = sw.Elapsed.TotalMilliseconds / 5.0;
            TestContext.WriteLine(discs.Count + " discs: " + ms.ToString("F1") + " ms a round (the discs and the painting)");
            Assert.IsTrue(ms < 30.0, "a shield round took " + ms + " ms");
        }
    }
}
