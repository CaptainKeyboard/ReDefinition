using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // gf-pkg-5 item 2 THE TWIN PROOF of the large modulation (FootprintField.ModLargeGain, m' = m + b M baked into the modulation texture):
    // (1) the near scales keep their variance: the product field's g mips are untouched by the modulation bake, and the modulation's own
    //     4-40 km band m is the same texture as without M (rebaked with b = 0 from the same inputs; the difference m' - m is M alone, unit
    //     variance, uncorrelated with m);
    // (2) the mean cover per I1 cover is unchanged: the point cover P(g < ModScale Phi^-1(f) + A m') with g ~ N(0, 1) averaged over the
    //     texture's m' (the threshold law's mean, DensityFieldSlice.LocalThreshold) equals f within the sample's error for f = .1 .. .9, with
    //     and without M (each with its own ModScale);
    // (3) the local threshold's sharpening per cover: ModScale(b) / ModScale(0) on Phi^-1(f).
    [TestClass]
    public class GfPkg5ModulationTests
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private const int Points = 40000;

        private static double[] Samples(FootprintField foot)
        {
            var r = new Random(7);
            var s = new double[Points];
            for (int i = 0; i < Points; i++) s[i] = foot.ReadMod((float)(r.NextDouble() * foot.ModPeriodM), (float)(r.NextDouble() * foot.ModPeriodM), 0f);
            return s;
        }

        private static double MeanCover(double[] m, float f, float scale)
        {
            double q = scale * FootprintField.NormalQuantile(f), sum = 0.0;
            foreach (double v in m) sum += FootprintField.Phi((float)(q + FootprintField.ModAmp * v));
            return sum / m.Length;
        }

        [TestMethod]
        public void TheLargeModulationKeepsTheNearBandAndTheMeanCover()
        {
            FootprintField foot = DensityFieldSliceTests.Field.Foot;
            Assert.IsNotNull(foot.ModMips, "the product bakes the modulation texture");
            Assert.AreEqual(1f, FootprintField.ModLargeGain, "the product's b");
            Assert.IsNotNull(foot.ModLargeBandM);
            Console.WriteLine("tile " + F(foot.ModPeriodM) + " m, texel " + F(foot.ModTexelM) + " m; m band " + F(foot.ModBakeMinM) + " .. " + F(foot.ModBakeMaxM)
                              + " m, M band " + F(foot.ModLargeBandM[0]) + " .. " + F(foot.ModLargeBandM[1]) + " m; tile / M's longest wave "
                              + F(foot.ModPeriodM / foot.ModLargeBandM[1]) + ", m's short wave / texel " + F(foot.ModBakeMinM / foot.ModTexelM));
            Assert.IsTrue(foot.ModPeriodM / foot.ModLargeBandM[1] >= 5.0, "the tile holds the longest wave >= 5 times");
            Assert.IsTrue(foot.ModBakeMinM / foot.ModTexelM >= 8.0, "the short end keeps >= 8 texels per wave");
            float scaleWith = FootprintField.ModScale;
            double[] withM = Samples(foot);
            float gain = FootprintField.ModLargeGain;
            double[] noM;
            float scaleNo;
            try
            {
                FootprintField.ModLargeGain = 0f;
                foot.BakeModTexture(foot.ModBakeMaxM, foot.ModBakeMinM, foot.ModBakePeriodM, foot.ModBakeSeed, foot.ModBakeMeso);
                scaleNo = FootprintField.ModScale;
                noM = Samples(foot);
            }
            finally
            {
                FootprintField.ModLargeGain = gain;
                foot.BakeModTexture(foot.ModBakeMaxM, foot.ModBakeMinM, foot.ModBakePeriodM, foot.ModBakeSeed, foot.ModBakeMeso);
            }
            double vm = 0, vd = 0, cmd = 0, vw = 0;
            for (int i = 0; i < Points; i++)
            {
                double d = withM[i] - noM[i];
                vm += noM[i] * noM[i];
                vd += d * d;
                cmd += noM[i] * d;
                vw += withM[i] * withM[i];
            }
            vm /= Points;
            vd /= Points;
            vw /= Points;
            double corr = cmd / Points / Math.Sqrt(vm * vd);
            Console.WriteLine("var m (4-40 km band) " + F(vm) + ", var M " + F(vd) + ", corr(m, M) " + F(corr) + ", var m' " + F(vw) + " (expected 1 + b^2 = "
                              + F(FootprintField.ModVarianceTotal) + ")");
            Assert.AreEqual(1.0, vm, 0.1, "the near band's variance");
            Assert.AreEqual(1.0, vd, 0.15, "M's variance (b = 1)");
            Assert.AreEqual(0.0, corr, 0.1, "m and M independent");
            foreach (float f in new[] { 0.1f, 0.3f, 0.5f, 0.7f, 0.9f })
            {
                double cWith = MeanCover(withM, f, scaleWith), cNo = MeanCover(noM, f, scaleNo);
                double q = FootprintField.NormalQuantile(f);
                Console.WriteLine("I1 cover " + F(f) + ": mean point cover with M " + F(cWith) + ", without " + F(cNo) + "; local threshold "
                                  + F(scaleWith * q) + " vs " + F(scaleNo * q) + " (sharpening " + F(scaleWith / scaleNo - 1.0) + " of Phi^-1(f))");
                Assert.AreEqual(f, cWith, 0.02, "mean cover with M at " + f);
                Assert.AreEqual(f, cNo, 0.02, "mean cover without M at " + f);
            }
        }
    }
}
