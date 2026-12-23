using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.C23
{
    // The opacity law of the orbit picture (OrbitPicture.PictureAlpha), which EVE's 2D layers and the own shell show.
    [TestClass]
    public class OrbitPictureLawTests
    {
        // The correlation of the picture's alpha with the coverage map of a field whose precipitation level rises with its coverage above rainFrom
        // (rain falls out of thick cloud).
        private static double PictureCorrelation(double rainFrom)
        {
            int w = 128, h = 64;
            var cov = new double[w * h];
            var alpha = new double[w * h];
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    double c = 0.5 + 0.5 * Math.Sin(i * 0.21) * Math.Cos(j * 0.37) + 0.2 * Math.Sin(i * 0.9 + j * 0.4);
                    c = Math.Max(0.0, Math.Min(1.0, c));
                    double level = c > rainFrom ? (c - rainFrom) / (1.0 - rainFrom) : 0.0;
                    cov[j * w + i] = c;
                    alpha[j * w + i] = OrbitPicture.PictureAlpha((float)c, (float)level);
                }
            double mc = 0, ma = 0;
            for (int i = 0; i < cov.Length; i++) { mc += cov[i]; ma += alpha[i]; }
            mc /= cov.Length;
            ma /= cov.Length;
            double sxy = 0, sxx = 0, syy = 0;
            for (int i = 0; i < cov.Length; i++)
            {
                sxy += (cov[i] - mc) * (alpha[i] - ma);
                sxx += (cov[i] - mc) * (cov[i] - mc);
                syy += (alpha[i] - ma) * (alpha[i] - ma);
            }
            return sxy / Math.Sqrt(sxx * syy);
        }

        [TestMethod]
        public void TheOrbitPicturesOpacityLawTracksThePrecipitationMoreThanTheCoverageMap()
        {
            // The law of the picture (faint 0.35 where nothing falls, full from Moderate) encodes the precipitation: on a field whose rain comes
            // out of the thickest tenth of the cloud the picture's alpha correlates 0.80 with the coverage map, on one whose rain comes out of nearly
            // half of the cloud 0.92. The brief's gate (0.95) is not met by this law; a faint opacity of 0.75 meets it on both fields (0.97, 0.99:
            // OrbitPicture.FaintOpacity, which C23's test FlurriesAreFaintAndTheSwirlStartsAtModerate pins below 0.5).
            double typical = PictureCorrelation(0.85), wet = PictureCorrelation(0.55);
            Assert.IsTrue(typical > 0.78 && typical < 0.83, "correlation " + typical);
            Assert.IsTrue(wet > 0.9 && wet < 0.95, "correlation " + wet);
            Assert.AreEqual(0f, OrbitPicture.PictureAlpha(0f, 1f), 0f);
        }
    }
}
