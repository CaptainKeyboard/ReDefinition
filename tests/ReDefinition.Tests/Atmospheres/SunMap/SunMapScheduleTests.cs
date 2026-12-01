using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.SunMap
{
    // Item 4 step 2's CPU half (konzepte/4.md section 3): what the fill shader refills each frame.
    [TestClass]
    public class SunMapScheduleTests
    {
        private const int N = SunMapMath.N;

        [TestMethod]
        public void AfterACutTheLevelsFillCoarseToFineWithinTheBudgetAndAreReadOnlyWhenWhole()
        {
            var s = new SunMapSchedule(7);
            s.Cut();
            var order = new List<int>();
            for (int frame = 0; frame < 200 && !Enumerable.Range(0, 7).All(s.Valid); frame++)
            {
                List<SunMapSchedule.Region> r = s.Plan(0.0, 0.0, frame * 0.016, 0.016, 0.0, 1 << 18);
                Assert.IsTrue(r.Sum(x => x.Texels) <= (1 << 18), "the budget holds in frame " + frame);
                foreach (var x in r) if (order.Count == 0 || order.Last() != x.Level) order.Add(x.Level);
                // a level is valid only once all its rows were filled
                for (int k = 0; k < 7; k++) if (s.Valid(k)) Assert.IsTrue(order.Contains(k));
            }
            Assert.IsTrue(Enumerable.Range(0, 7).All(s.Valid), "every level valid in the end");
            CollectionAssert.AreEqual(new[] { 6, 5, 4, 3, 2, 1, 0 }, order.Take(7).ToArray(), "coarse to fine");
        }

        [TestMethod]
        public void AStillFocusUnderStillCloudsRefillsOnlyAtTheAgeLimit()
        {
            var s = FilledAt(0.0, 0.0);
            double now = 1.0;
            Assert.AreEqual(0, s.Plan(0.0, 0.0, now, 0.016, 0.0, int.MaxValue).Count, "nothing to fill at 1 s");
            now = SunMapSchedule.AgeLimitS(0) + 2.0;
            List<SunMapSchedule.Region> r = s.Plan(0.0, 0.0, now, 0.016, 0.0, int.MaxValue);
            Assert.IsTrue(r.Any(x => x.Level == 0 && x.Texels == N * N), "level 0 again after its age limit");
            Assert.IsFalse(r.Any(x => x.Level == 6), "level 6 is younger than its limit (10 s)");
        }

        [TestMethod]
        public void TheCloudsCarryAQuarterTexelAndTheLevelIsFilledAgain()
        {
            var s = FilledAt(0.0, 0.0);
            // 39 m texels: 10 m/s for 0.5 s is 5 m (no refill), then a total over 9.75 m refills level 0 only
            Assert.AreEqual(0, s.Plan(0.0, 0.0, 0.5, 0.5, 10.0, int.MaxValue).Count);
            List<SunMapSchedule.Region> r = s.Plan(0.0, 0.0, 1.0, 0.5, 10.0, int.MaxValue);
            Assert.AreEqual(1, r.Count);
            Assert.AreEqual(0, r[0].Level);
        }

        [TestMethod]
        public void AMovingFocusFillsExactlyTheNewlyExposedStrips()
        {
            var s = FilledAt(0.0, 0.0);
            double t0 = SunMapMath.LevelTexelM(0);
            // three texels east and one south on level 0 (39 m texels); coarser levels may not move
            List<SunMapSchedule.Region> r = s.Plan(3.5 * t0, -0.5 * t0, 0.1, 0.016, 0.0, int.MaxValue);
            var cols = r.Where(x => x.Level == 0 && x.H == N).ToList();
            var rows = r.Where(x => x.Level == 0 && x.W == N).ToList();
            Assert.AreEqual(1, cols.Count); Assert.AreEqual(3, cols[0].W);
            Assert.AreEqual(1, rows.Count); Assert.AreEqual(1, rows[0].H);
            // the new columns are the global ones 512 .. 514 (the level spans focus - 512 .. focus + 511 texels)
            int ix, iy;
            for (int g = 512; g <= 514; g++)
            {
                SunMapMath.RingTexel(0, (g + 0.5) * t0, 0.0, out ix, out iy);
                Assert.IsTrue(ix >= cols[0].X && ix < cols[0].X + cols[0].W, "column " + g + " is in the strip");
            }
            Assert.IsTrue(r.Where(x => x.Level == 0).Sum(x => x.Texels) < N * N / 100, "a strip, not the level");
        }

        [TestMethod]
        public void ARefillByMotionGoesInBandsWithinTheBudgetAndTheLevelStaysReadable()
        {
            var s = FilledAt(0.0, 0.0);
            const int budget = 1 << 17;   // 128 rows a frame
            int frames = 0, texels = 0;
            double now = 0.0;
            // 20 m/s: level 0's quarter texel (9.75 m) passes after half a second
            for (int f = 0; f < 200; f++)
            {
                now += 0.05;
                List<SunMapSchedule.Region> r = s.Plan(0.0, 0.0, now, 0.05, 20.0, budget);
                Assert.IsTrue(r.Sum(x => x.Texels) <= budget, "frame " + f + " within the budget");
                Assert.IsTrue(s.Valid(0), "level 0 stays readable while it is refilled");
                int l0 = r.Where(x => x.Level == 0).Sum(x => x.Texels);
                if (l0 > 0) { frames++; texels += l0; }
            }
            Assert.IsTrue(texels >= N * N, "level 0 refilled at least once");
            Assert.IsTrue(frames >= 8, "in bands over " + frames + " frames, not at once");
        }

        private static SunMapSchedule FilledAt(double fu, double fv)
        {
            var s = new SunMapSchedule(7);
            s.Cut();
            for (int i = 0; i < 100 && !Enumerable.Range(0, 7).All(s.Valid); i++) s.Plan(fu, fv, 0.0, 0.0, 0.0, int.MaxValue);
            Assert.IsTrue(Enumerable.Range(0, 7).All(s.Valid));
            return s;
        }
    }
}
