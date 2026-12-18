using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    [TestClass]
    public class FarShareRangeTests
    {
        [TestMethod]
        public void FarShareStaysWithinSlab()
        {
            CheckSlabs(DensityFieldSliceTests.Field);
        }

        internal static void CheckSlabs(DensityFieldSlice field)
        {
            var type = field.Types[0];
            const float z = 202.772339f, height = 100f, band = 4.911831f;
            float lower = type.LowerShare * height;
            float upper = height - lower;
            float bottom = z - lower;
            float top = bottom + lower + (upper - 0.5f * type.RimKnee * upper);
            float Share(float at) => field.FarShare(type, 100f, 0f, 0.5f, at, bottom, height, 1f, 0f,
                band, 0f, out _, erosionUnit: 0f);
            Assert.AreEqual(0f, Share(top + band));
            Assert.AreEqual(0.5f, Share(top), 0.00001f);
            Assert.AreEqual(1f, Share(z));
        }

        [TestMethod]
        public void FullCloudAtMixedFootprintHasUnitCover()
        {
            CheckWitness(DensityFieldSliceTests.Field);
        }

        internal static void CheckWitness(DensityFieldSlice field)
        {
            double ut = field.AdvectionUt;
            float ray = field.RayT;
            try
            {
                field.SetAdvectionUt(600);
                foreach (float step in new[] { 0f, 20.0945663f })
                foreach (float branch in new[] { 0f, 1f })
                {
                    field.RayT = branch;
                    var sample = field.Sample(7905.47f, 6945.26758f, 202.772339f, 4.937303f,
                        step, 0.9774595f, 0.185152039f, -0.101448081f, 0f, out _);
                    Assert.IsTrue(sample.CVol <= 1f, "CVol " + sample.CVol);
                }
            }
            finally
            {
                field.SetAdvectionUt(ut);
                field.RayT = ray;
            }
        }
    }
}
