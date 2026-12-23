using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Numerics
{
    [TestClass]
    public class NoiseHashTests
    {
        // Pinned by its NumPy twin: the lightning's schedule stands on these numbers.
        [TestMethod]
        public void TheHashKeepsItsNumbers()
        {
            Assert.AreEqual(4125564054u, NoiseHash.LowBias32(0x12345678u));
            Assert.AreEqual(2026467290u, NoiseHash.Hash3(1, 2, 3, 4u));
            Assert.AreEqual(658802264u, NoiseHash.Hash3(-5, 7, 100000, 9u));
            Assert.AreEqual(0.47182363271713257, NoiseHash.Unit(NoiseHash.Hash3(1, 2, 3, 4u)), 1e-15);
        }
    }
}
