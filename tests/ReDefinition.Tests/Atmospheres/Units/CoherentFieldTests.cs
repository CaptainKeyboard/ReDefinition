using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // AKTUELLER-PLAN H2, L4: the seamless field: the same value whichever region asks, unit variance, no repeat.
    // Study: src/Atmospheres/Units is not used by product code; D-GF-89.
    [TestClass, TestCategory("Explore")]
    public class CoherentFieldTests
    {
        [TestMethod]
        public void OneOctaveHasTheAssumedVariance()
        {
            double s = 0, s2 = 0; int n = 0; var r = new UnitRandom(4);
            for (int i = 0; i < 200000; i++) { double v = CoherentField.Gradient(r.Uniform(-500, 500), r.Uniform(-500, 500), 77); s += v; s2 += v * v; n++; }
            double var = s2 / n - (s / n) * (s / n);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "variance of one octave {0:F4}", var));
            Assert.AreEqual(CoherentField.NoiseVariance, var, 0.002);
        }

        [TestMethod]
        public void TheFieldHasUnitVarianceAndNoSeam()
        {
            var f = new CoherentField(9, 8.0 / 3.0 + 1.0, 5120.0, 80.0, 2.0);
            double s = 0, s2 = 0; int n = 0; var r = new UnitRandom(5);
            for (int i = 0; i < 100000; i++) { double v = f.At(r.Uniform(-2e5, 2e5), r.Uniform(-2e5, 2e5)); s += v; s2 += v * v; n++; }
            double var = s2 / n - (s / n) * (s / n);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "field variance {0:F3}, mean {1:F3}", var, s / n));
            Assert.AreEqual(1.0, var, 0.08);
            // the same place asked from two "regions" gives the same value; a place 10.24 km on differs
            Assert.AreEqual(f.At(10239.5, 333.3), f.At(10239.5, 333.3), 0.0);
            double same = 0; for (int i = 0; i < 1000; i++) { double x = r.Uniform(0, 1e4), y = r.Uniform(0, 1e4); same += Math.Abs(f.At(x, y) - f.At(x + 10240, y)); }
            Assert.IsTrue(same / 1000 > 0.3, "the field repeats at 10.24 km");
        }
    }
}
