using System;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B4.2a (AKTUELLER-PLAN H): the C# light (LightTwin) against light_parity.py on the same field (UnitFieldExplore's C# field
    // of seed 1, 256 x 256 x 90 at 40 m), suns of 30 and 12 degrees: the sun's light per cell, the 360 m box mean, the later scatterings'
    // source per cell (nadir), and the levels of the first and later scatterings' pictures in the four axis views. Runs when LIGHTPARITY_DIR
    // (light_parity.py's output) and LIGHTPARITY_FIELD (the field) are set.
    [TestClass]
    public class LightTwinExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheLightOfLightParity()
        {
            string dir = Environment.GetEnvironmentVariable("LIGHTPARITY_DIR"), field = Environment.GetEnvironmentVariable("LIGHTPARITY_FIELD");
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(field)) Assert.Inconclusive("A measurement run: it runs only when LIGHTPARITY_DIR and LIGHTPARITY_FIELD are set.");
            const int N = 256, NZ = 90; const double D = 40.0;
            float[] f = ReadNpy(field); var beta = new double[f.Length]; for (int i = 0; i < f.Length; i++) beta[i] = f[i];
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double[][] means = LightTwin.Means(beta, N, N, NZ, D);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "box means {0} ms; 360 m box: largest difference {1:G3}", watch.ElapsedMilliseconds, MaxDiff(means[3], D64(Path.Combine(dir, "box360.f64")), out double _)));
            double K = 6e6 / Math.Pow(N * D, 2) * D * D * D;
            foreach (double mu0 in new[] { 0.5, 0.2 })
            {
                string tag = mu0.ToString("0.0", CultureInfo.InvariantCulture);
                watch.Restart();
                double[] light = LightTwin.Sunlight(beta, N, N, NZ, D, mu0);
                long lightMs = watch.ElapsedMilliseconds;
                double dl = MaxDiff(light, D64(Path.Combine(dir, "light_" + tag + ".f64")), out double _);
                string[] want = File.ReadAllLines(Path.Combine(dir, "levels_" + tag + ".txt"));
                double[] sun = { Math.Sqrt(1 - mu0 * mu0), 0, -mu0 };
                var sb = new StringBuilder();
                double worst = 0;
                for (int v = 0; v < 4; v++)
                {
                    watch.Restart();
                    double[] src = LightTwin.LaterSource(beta, N, N, NZ, D, mu0, v, means, light);
                    long srcMs = watch.ElapsedMilliseconds;
                    double[] dv = LightTwin.Views[v];
                    double hg = LightTwin.Hg(sun[0] * dv[0] + sun[1] * dv[1] + sun[2] * dv[2]);
                    var single = new double[beta.Length]; for (int c = 0; c < beta.Length; c++) single[c] = K * beta[c] * hg / mu0 * light[c];
                    double[] tv = LightTwin.ToViewer(beta, N, N, NZ, D, v);
                    double l1 = LightTwin.Level(single, beta, tv, D), lm = LightTwin.Level(src, beta, tv, D);
                    string[] w = want[v].Split(' ');
                    double w1 = double.Parse(w[1], CultureInfo.InvariantCulture), wm = double.Parse(w[2], CultureInfo.InvariantCulture);
                    worst = Math.Max(worst, Math.Max(Math.Abs(l1 / w1 - 1), Math.Abs(lm / wm - 1)));
                    sb.AppendFormat(CultureInfo.InvariantCulture, " | {0}: first {1:G6} / {2:G6}, later {3:G6} / {4:G6} ({5} ms)", w[0], l1, w1, lm, wm, srcMs);
                    if (v == 0)
                    {
                        double ds = MaxDiff(src, D64(Path.Combine(dir, "src_" + tag + ".f64")), out double rel);
                        sb.AppendFormat(CultureInfo.InvariantCulture, " [nadir source per cell: largest difference {0:G3}, {1:G3} of the largest source]", ds, rel);
                    }
                }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "sun mu0 {0}: light per cell largest difference {1:G3} ({2} ms){3}", tag, dl, lightMs, sb));
                Assert.IsTrue(dl < 1e-9 && worst < 1e-5, "levels off by " + worst);     // the offline levels are written with six digits
            }
        }

        private static double MaxDiff(double[] a, double[] b, out double rel)
        {
            double m = 0, big = 0;
            for (int i = 0; i < a.Length; i++) { m = Math.Max(m, Math.Abs(a[i] - b[i])); big = Math.Max(big, Math.Abs(b[i])); }
            rel = big > 0 ? m / big : 0; return m;
        }

        private static double[] D64(string path) { byte[] b = File.ReadAllBytes(path); var f = new double[b.Length / 8]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; }

        private static float[] ReadNpy(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            int hl = b[8] | (b[9] << 8), start = 10 + hl;
            var f = new float[(b.Length - start) / 4]; Buffer.BlockCopy(b, start, f, 0, f.Length * 4); return f;
        }
    }
}
