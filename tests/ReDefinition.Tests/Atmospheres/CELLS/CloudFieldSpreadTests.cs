using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // Master plan 46.4, the far view's middle stage: the field's spread inside a texel of each mip level (CloudField.MipSpread), from which FieldCloud takes the
    // share of a pixel's footprint inside the clouds.
    [TestClass]
    public class CloudFieldSpreadTests
    {
        private static float[] Field(int size, Func<int, int, float> value)
        {
            var f = new float[size * size * 4];
            for (int j = 0; j < size; j++)
                for (int i = 0; i < size; i++) f[(j * size + i) * 4] = value(i, j);
            return f;
        }

        [TestMethod]
        public void ACheckerboardIsWhollySpreadInsideTheFirstMipLevel()
        {
            // 0 and 1 alternate: variance 1/4; every 2 x 2 mean is 1/2, so the whole variance lies inside a level-1 texel: sqrt(3 / 4).
            float[] a = CloudField.MipSpread(Field(8, (i, j) => (i + j) % 2), 8, 0);
            Assert.AreEqual(CloudField.SpreadLevels, a.Length);
            Assert.AreEqual(0f, a[0], 1e-6f, "a texel of the finest level holds one value");
            for (int l = 1; l < a.Length; l++) Assert.AreEqual((float)Math.Sqrt(0.75), a[l], 1e-5f, "level " + l);
        }

        [TestMethod]
        public void AnEvenFieldHasNoSpreadAndBlocksKeepTheirsUntilTheirOwnLevel()
        {
            foreach (float s in CloudField.MipSpread(Field(8, (i, j) => 0.3f), 8, 0)) Assert.AreEqual(0f, s, 1e-6f);
            // Blocks of 4 x 4 texels of 0 and 1: nothing inside a texel of the levels 0 to 2, the whole variance from level 3 on.
            float[] a = CloudField.MipSpread(Field(8, (i, j) => (i / 4 + j / 4) % 2), 8, 0);
            Assert.AreEqual(0f, a[0], 1e-6f);
            Assert.AreEqual(0f, a[1], 1e-6f);
            Assert.AreEqual(0f, a[2], 1e-6f);
            Assert.AreEqual((float)Math.Sqrt(0.75), a[3], 1e-5f);
        }

        [TestMethod]
        public void TheRealFieldsSpreadRisesFromNothingToTheRankUniformHalf()
        {
            // The rank-uniform field has the variance 1 / 12: its coarsest levels spread over mean +- 0.5, and the share of a footprint inside {u < f} is then f itself.
            // (The living field's rank, Phi(G), WOLKEN-KONZEPT F4: the same statistics as the ranked field before.)
            float[] field = CloudField.RankOf(CloudField.BuildLife(CloudField.Seed, 256), 256);
            float[] a = CloudField.MipSpread(field, 256, 0);
            Assert.AreEqual(0f, a[0], 1e-6f);
            for (int l = 1; l < a.Length; l++) Assert.IsTrue(a[l] >= a[l - 1] - 1e-6f, "the spread does not fall with the level (" + l + ")");
            Assert.AreEqual(0.5f, a[a.Length - 1], 0.02f);
        }

        [TestMethod]
        public void TheLivingGradientsSizeIsTheOldBoxMeanSizeOfTheRanksGradient()
        {
            // WOLKEN-KONZEPT F4: the rank's gradient the domes are made of. Before: the 7-pixel box's mean of |grad u| (u the rank); now phi(G) sqrt(|box mean of
            // grad G|^2 + the box's lost variance). Their ratio over the field: near 1 on the median, within a band (the domes keep their size).
            const int n = 256;
            CloudField.Living f = CloudField.Living.Build(n);
            double px = CloudField.TileM / n;
            var raw = new double[n * n];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    double ux = (CloudField.Phi(f.F1[(j * n + (i + 1) % n) * 4]) - CloudField.Phi(f.F1[(j * n + (i + n - 1) % n) * 4])) / (2.0 * px) * 1000.0;
                    double uy = (CloudField.Phi(f.F1[(((j + 1) % n) * n + i) * 4]) - CloudField.Phi(f.F1[(((j + n - 1) % n) * n + i) * 4])) / (2.0 * px) * 1000.0;
                    raw[j * n + i] = Math.Sqrt(ux * ux + uy * uy);
                }
            var ratios = new System.Collections.Generic.List<double>();
            for (int j = 3; j < n - 3; j += 3)
                for (int i = 3; i < n - 3; i += 3)
                {
                    double old = 0.0;
                    for (int dj = -3; dj <= 3; dj++)
                        for (int di = -3; di <= 3; di++) old += raw[(j + dj) * n + i + di];
                    old /= 49.0;
                    int k = (j * n + i) * 4;
                    double inv = 1.0 / Math.Sqrt(1.0 + f.BoxLossG);
                    double now = CloudField.Density(f.F1[k] * inv) * inv * Math.Sqrt(f.F1[k + 1] * f.F1[k + 1] + f.F1[k + 2] * f.F1[k + 2] + CloudField.MeanSizeShare * f.BoxLoss);
                    // where the domes are made: near a cloud's edge for the shares of the weather (u between 0.16 and 0.84); deep in a cloud or in the clear the
                    // distance is clamped anyway
                    if (old > 1e-6 && Math.Abs(f.F1[k]) < 1.0) ratios.Add(now / old);
                }
            ratios.Sort();
            double median = ratios[ratios.Count / 2], p10 = ratios[ratios.Count / 10], p90 = ratios[ratios.Count * 9 / 10];
            Assert.IsTrue(median > 0.9 && median < 1.15 && p10 > 0.6 && p90 < 1.45, "new over old: median " + median + ", 10 % " + p10 + ", 90 % " + p90);
        }

        [TestMethod]
        public void ALevelsMeanOfGIsTheRanksMeanThroughItsResidualVariance()
        {
            // WOLKEN-KONZEPT F4: for a Gaussian G the mean of Phi(G) over a texel of mean m and residual variance w is Phi(m / sqrt(1 + w)) (the shader's fv.x).
            float[] life = CloudField.BuildLife(CloudField.Seed, 256);
            float[] g = CloudField.MipSpread(life, 256, 0);
            int n = 256, level = 3, box = 1 << level;
            double worst = 0.0;
            for (int bj = 0; bj < n / box; bj += 5)
                for (int bi = 0; bi < n / box; bi += 5)
                {
                    double m = 0.0, rank = 0.0;
                    for (int j = 0; j < box; j++)
                        for (int i = 0; i < box; i++)
                        {
                            double v = life[((bj * box + j) * n + bi * box + i) * 4];
                            m += v;
                            rank += CloudField.Phi(v);
                        }
                    m /= box * box;
                    rank /= box * box;
                    double w = g[level] * g[level] / 3.0;
                    worst = Math.Max(worst, Math.Abs(CloudField.Phi(m / Math.Sqrt(1.0 + w)) - rank));
                }
            Assert.IsTrue(worst < 0.08, "the rank's mean over a level-3 texel from G's mean, worst " + worst);
        }
    }
}
