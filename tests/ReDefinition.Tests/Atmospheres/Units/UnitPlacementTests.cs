using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD B1.3 (AKTUELLER-PLAN H): the placement's own rules, fast (a made-up volume table).
    // Study: src/Atmospheres/Units is not used by product code; D-GF-89.
    [TestClass, TestCategory("Explore")]
    public class UnitPlacementTests
    {
        private static UnitVolume Table() =>
            new UnitVolume(new double[] { 50, 100, 200, 400, 700 }, new double[] { 2e3, 1.5e4, 1.4e5, 1.6e6, 7e6 }, new double[] { 1e3, 6e3, 4e4, 3e5, 1e6 });

        [TestMethod]
        public void TheCoverTableGivesItsOwnPoints()
        {
            for (int i = 0; i < CoverAmount.Amounts.Length; i++)
            {
                Assert.AreEqual(CoverAmount.Amounts[i], CoverAmount.Amount(CoverAmount.CumulusCover[i], false), 1e-9);
                Assert.AreEqual(CoverAmount.Amounts[i], CoverAmount.Amount(CoverAmount.DeepCover[i], true), 1e-9);
            }
            Assert.AreEqual(0.0, CoverAmount.Amount(0.0, false));
            Assert.AreEqual(16.0, CoverAmount.Amount(0.999, false), 1e-9);    // capped at four times the last point
            double prev = 0;
            for (double c = 0.01; c < 0.95; c += 0.01) { double a = CoverAmount.Amount(c, false); Assert.IsTrue(a > prev, "not rising at cover " + c); prev = a; }
        }

        [TestMethod]
        public void ARegionIsTheSameWhicheverTilesAreAskedFirst()
        {
            var p = new CumulusPlacement(Table(), 99);
            Func<double, double, double> amount = (x, y) => 0.5 + 0.4 * Math.Sin(x / 3000.0);
            var whole = new List<PlacedUnit>(); p.Units(0, 0, 6000, 6000, amount, whole);
            var parts = new List<PlacedUnit>(); p.Units(3000, 0, 6000, 6000, amount, parts); p.Units(0, 0, 3000, 6000, amount, parts);
            Assert.AreEqual(whole.Count, parts.Count);
            var seeds = new HashSet<ulong>(); foreach (PlacedUnit u in whole) seeds.Add(u.Seed);
            foreach (PlacedUnit u in parts) Assert.IsTrue(seeds.Contains(u.Seed));
        }

        [TestMethod]
        public void TheExpectedVolumeMeetsTheAmountAndTheBoundHolds()
        {
            UnitVolume t = Table();
            var p = new CumulusPlacement(t, 7);
            double a = 0.02;   // thin: the bound of 0.3 x a x pi x (3 km)^2 = 1.7e5 m^2 caps every larger unit
            double cap = CumulusPlacement.ShareBound * a * Math.PI * 9e6;
            var units = new List<PlacedUnit>(); p.Units(0, 0, 100000, 100000, (x, y) => a, units);
            double v = 0;
            var rng = new UnitRandom(5);
            foreach (PlacedUnit u in units)
            {
                Assert.IsTrue(t.Of(u.R, false) <= cap * 1.0001 || u.R <= p.MinRadius + 1e-9, "bound broken at r " + u.R);
                v += rng.Next() < CumulusUnit.RemnantShare ? t.Of(u.R, true) : t.Of(u.R, false);
            }
            double made = v / 1e10;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} units, amount made {1:F4} asked {2:F4}", units.Count, made, a));
            Assert.AreEqual(a, made, 0.1 * a);
        }
    }
}
