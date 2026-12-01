using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Field
{
    // PRUEFPROTOKOLL 498: the far composite's cover E[Phi((z_f - m) / sqrt w)] equals f only if w is G's TRUE residual variance inside a texel of the level
    // (1 - the variance of the level's means). The shader's _FieldW comes from CloudField.MipSpread's even spread (v = a^2 / 3). This prints both per level and
    // the cover the composite then gives for f 0.3 and 0.45 (m drawn from the level's means).
    [TestClass]
    public class FieldResidualExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheShadersResidualAgainstTheFieldsOwn()
        {
            CloudField.Living field = CloudField.Living.Build();
            int n = field.N;
            float[] g = new float[n * n];
            for (int i = 0; i < g.Length; i++) g[i] = field.F1[4 * i];
            float[] spread = CloudField.MipSpread(field.F1, n, 0);
            for (int level = 0; level < 11; level++)
            {
                int b = 1 << level, m = n / b;
                var means = new double[m * m];
                double vMeans = 0.0;
                for (int y = 0; y < m; y++)
                    for (int x = 0; x < m; x++)
                    {
                        double s = 0.0;
                        for (int yy = 0; yy < b; yy++)
                            for (int xx = 0; xx < b; xx++) s += g[(y * b + yy) * n + x * b + xx];
                        means[y * m + x] = s / (b * b);
                        vMeans += means[y * m + x] * means[y * m + x];
                    }
                vMeans /= m * m;
                double wTrue = 1.0 - vMeans, wShader = spread[level] * spread[level] / 3.0;
                string covers = "";
                foreach (double f in new[] { 0.3, 0.45 })
                {
                    double zf = CloudShapeModel.Probit(f), sumT = 0.0, sumS = 0.0;
                    foreach (double mm in means)
                    {
                        sumT += CloudField.Phi((zf - mm) / Math.Sqrt(Math.Max(wTrue, 1e-6)));
                        sumS += CloudField.Phi((zf - mm) / Math.Sqrt(Math.Max(wShader, 1e-6)));
                    }
                    covers += " f " + f + ": " + (sumT / means.Length).ToString("0.000") + " / " + (sumS / means.Length).ToString("0.000");
                }
                Console.WriteLine("level " + level + " (" + (100.0 * b).ToString("0") + " m): w true " + wTrue.ToString("0.000") + ", shader " + wShader.ToString("0.000") + ";" + covers + " (true w / shader w)");
            }
        }
    }
}
