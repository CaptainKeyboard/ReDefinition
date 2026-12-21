using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD B2.4 (AKTUELLER-PLAN H): the pattern is a function of the seed, the time and the flow's history only, so a save holds nothing of
    // it: a second instance fed the same history (as after a load, the generator's past rendered again) gives the same picture.
    // Study: src/Atmospheres/Units is not used by product code; D-GF-89.
    [TestClass, TestCategory("Explore")]
    public class PlanetPatternTests
    {
        private static void Feed(PlanetPattern p, long first, long last, int w, int h)
        {
            for (long s = first; s <= last; s++)
            {
                var e = new float[w * h]; var n = new float[w * h];
                for (int r = 0; r < h; r++)
                    for (int c = 0; c < w; c++)
                    {
                        double lat = Math.PI / 2 - (r + 0.5) / h * Math.PI;
                        e[r * w + c] = (float)(15.0 * Math.Cos(lat) + 5.0 * Math.Sin(2 * Math.PI * c / w + 0.3 * s));
                        n[r * w + c] = (float)(4.0 * Math.Sin(4 * Math.PI * c / w - 0.2 * s) * Math.Cos(lat));
                    }
                p.PutFlow(s, e, n);
            }
        }

        [TestMethod]
        public void ASecondInstanceGivesTheSamePicture()
        {
            const int W = 64, H = 32; const double DAY = 21549.425;
            var a = new PlanetPattern(W, H, 600000.0, DAY, 9);
            var b = new PlanetPattern(W, H, 600000.0, DAY, 9);
            Feed(a, 0, 40, W, H); Feed(b, 6, 40, W, H);          // b holds only what a picture needs (as after a load)
            double t = 40 * a.SlotSeconds - 100.0;
            Assert.IsTrue(a.CanPicture(t) && b.CanPicture(t));
            var pa = new double[W * H]; var pb = new double[W * H];
            a.Picture(t, pa, 2); b.Picture(t, pb, 3);
            for (int i = 0; i < pa.Length; i++) Assert.AreEqual(pa[i], pb[i], 1e-12);
            var c = new PlanetPattern(W, H, 600000.0, DAY, 10); Feed(c, 6, 40, W, H);
            var pc = new double[W * H]; c.Picture(t, pc, 2);
            double d = 0; for (int i = 0; i < pa.Length; i++) d += Math.Abs(pa[i] - pc[i]);
            Assert.IsTrue(d / pa.Length > 0.1, "another seed must give another pattern");
        }

        [TestMethod]
        public void TheSoftCutKeepsTheAmountsMean()
        {
            var rng = new UnitRandom(3); const int n = 20000;
            var p = new double[n]; for (int i = 0; i < n; i++) p[i] = rng.Normal();
            foreach (double a in new[] { 0.1, 0.5, 0.8 })
            {
                var amount = new float[n]; for (int i = 0; i < n; i++) amount[i] = (float)a;
                var cover = new float[n]; PlanetPattern.SoftCut(p, amount, cover);
                double m = 0; for (int i = 0; i < n; i++) m += cover[i]; m /= n;
                Assert.AreEqual(a, m, 0.02, "amount " + a);
            }
        }
    }
}
