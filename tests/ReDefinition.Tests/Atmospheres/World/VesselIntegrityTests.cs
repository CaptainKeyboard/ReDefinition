using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.World
{
    // What 'the vessel came out whole' means to the series probes (VesselIntegrity): one that lost parts or shed debris fails.
    // Harness: tests a check of the probes, not the product.
    [TestClass, TestCategory("Harness")]
    public class VesselIntegrityTests
    {
        [TestMethod]
        public void AVesselIsIntactWithTheSamePartsAndNoNewVessel()
        {
            var before = new VesselCount { Valid = true, Parts = 64, Vessels = 1, Name = "Kerbal X" };
            string detail;
            Assert.IsTrue(VesselIntegrity.Intact(before, before, out detail), detail);
            Assert.IsFalse(VesselIntegrity.Intact(before, new VesselCount { Valid = true, Parts = 50, Vessels = 1, Name = "Kerbal X" }, out detail), "lost parts: " + detail);
            Assert.IsFalse(VesselIntegrity.Intact(before, new VesselCount { Valid = true, Parts = 64, Vessels = 6, Name = "Kerbal X" }, out detail), "debris: " + detail);
            Assert.IsFalse(VesselIntegrity.Intact(before, default(VesselCount), out detail), "not readable: " + detail);
            StringAssert.Contains(detail, "could not be read");
            Assert.IsTrue(VesselIntegrity.Intact(before, new VesselCount { Valid = true, Parts = 64, Vessels = 0, Name = "Kerbal X" }, out detail), "debris that was cleaned up is not debris");
        }
    }
}
