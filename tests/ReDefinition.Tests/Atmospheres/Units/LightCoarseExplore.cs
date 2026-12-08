using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B4.3c (AKTUELLER-PLAN H): the light at coarse cells. The C# field of 766 (40 m) and the same field averaged to 160 m and
    // 640 m cells; LightTwin at each (boxes below a cell = the cell; the later source x (cell / 40 m)^3); the levels of the first and the
    // later scatterings' pictures in the four axis views against the 40 m ones, two suns. Runs when LIGHTPARITY_FIELD names the field.
    [TestClass]
    public class LightCoarseExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheLightOfCoarseCells()
        {
            string fields = Environment.GetEnvironmentVariable("LIGHTPARITY_FIELD");
            if (string.IsNullOrEmpty(fields)) Assert.Inconclusive("A measurement run: it runs only when LIGHTPARITY_FIELD is set (one field or several, ';').");
            bool fractionTry = Environment.GetEnvironmentVariable("LIGHTCOARSE_FRACTION") == "1";
            foreach (string field in fields.Split(';')) { Console.WriteLine(Path.GetFileName(field) + ":"); One(field, fractionTry); }
        }

        private static void One(string field, bool fractionTry)
        {
            const int N = 256, NZ = 88; const double D = 40.0;
            byte[] raw = File.ReadAllBytes(field); int hl = raw[8] | (raw[9] << 8);
            var f = new float[(raw.Length - 10 - hl) / 4]; Buffer.BlockCopy(raw, 10 + hl, f, 0, f.Length * 4);
            var beta = new double[N * N * NZ];
            for (int c = 0; c < N * N; c++) for (int k = 0; k < NZ; k++) beta[c * NZ + k] = f[c * 90 + k];
            foreach (double mu0 in new[] { 0.5, 0.2 })
            {
                double[] ref1 = null, refm = null;
                foreach (int s in new[] { 1, 4, 16 })
                {
                    int n = N / s, nz = NZ / s; double d = D * s;
                    var b = new double[n * n * nz];
                    for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < nz * s; k++)
                        b[((i / s) * n + j / s) * nz + k / s] += beta[(i * N + j) * NZ + k] / (s * s * s);
                    double[][] means = LightTwin.Means(b, n, n, nz, d);
                    double[] light = LightTwin.Sunlight(b, n, n, nz, d, mu0);
                    double K = 6e6 / Math.Pow(n * d, 2) * d * d * d;
                    double[] sun = { Math.Sqrt(1 - mu0 * mu0), 0, -mu0 };
                    var l1 = new double[4]; var lm = new double[4];
                    for (int v = 0; v < 4; v++)
                    {
                        double[] dv = LightTwin.Views[v];
                        double hg = LightTwin.Hg(sun[0] * dv[0] + sun[1] * dv[1] + sun[2] * dv[2]);
                        var single = new double[b.Length]; for (int c = 0; c < b.Length; c++) single[c] = K * b[c] * hg / mu0 * light[c];
                        double[] tv = LightTwin.ToViewer(b, n, n, nz, d, v);
                        l1[v] = LightTwin.Level(single, b, tv, d);
                        lm[v] = LightTwin.Level(LightTwin.LaterSource(b, n, n, nz, d, mu0, v, means, light), b, tv, d);
                    }
                    if (s == 1) { ref1 = l1; refm = lm; }
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "sun mu0 {0}, cells of {1} m: first / later scattering against 40 m, views nadir / sun behind / from the left / into the sun: {2:F2} {3:F2} {4:F2} {5:F2} | {6:F2} {7:F2} {8:F2} {9:F2}",
                        mu0, d, l1[0] / ref1[0], l1[1] / ref1[1], l1[2] / ref1[2], l1[3] / ref1[3], lm[0] / refm[0], lm[1] / refm[1], lm[2] / refm[2], lm[3] / refm[3]));
                    if (s == 1 || !fractionTry) continue;
                    // THE CLOUD FRACTION IN THE CELL (a try): the attenuation as if the mean extinction sat in the cloudy fraction f of the cell,
                    // T = (1 - f) + f exp(-(mean / f) d), i.e. an effective extinction -ln T / d for every optical depth; the scattering by the mean
                    var fr = new double[n * n * nz];
                    for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < nz * s; k++)
                        if (beta[(i * N + j) * NZ + k] > 1e-4) fr[((i / s) * n + j / s) * nz + k / s] += 1.0 / (s * s * s);
                    var be = new double[b.Length];
                    for (int c = 0; c < b.Length; c++) { double fc = Math.Max(fr[c], 1e-6), t = (1 - fc) + fc * Math.Exp(-b[c] / fc * d); be[c] = -Math.Log(Math.Max(t, 1e-300)) / d; }
                    double[] lightE = LightTwin.Sunlight(be, n, n, nz, d, mu0);
                    double[][] meansE = LightTwin.Means(be, n, n, nz, d);
                    var e1 = new double[4]; var em = new double[4];
                    for (int v = 0; v < 4; v++)
                    {
                        double[] dv = LightTwin.Views[v];
                        double hg = LightTwin.Hg(sun[0] * dv[0] + sun[1] * dv[1] + sun[2] * dv[2]);
                        double[] tv = LightTwin.ToViewer(be, n, n, nz, d, v);
                        var single = new double[b.Length]; var later = LightTwin.LaterSource(be, n, n, nz, d, mu0, v, meansE, lightE);
                        for (int c = 0; c < b.Length; c++)
                        {
                            single[c] = K * b[c] * hg / mu0 * lightE[c];
                            if (be[c] > 0) later[c] *= b[c] / be[c];      // the network's source scales with the extinction it was given; the scattering is the mean's
                        }
                        e1[v] = LevelWith(single, be, tv, d); em[v] = LevelWith(later, be, tv, d);
                    }
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "      with the cloud fraction: first {0:F2} {1:F2} {2:F2} {3:F2} | later {4:F2} {5:F2} {6:F2} {7:F2}",
                        e1[0] / ref1[0], e1[1] / ref1[1], e1[2] / ref1[2], e1[3] / ref1[3], em[0] / refm[0], em[1] / refm[1], em[2] / refm[2], em[3] / refm[3]));
                }
            }
        }

        // Level with the step weight of the attenuating extinction (the source's own weight (1 - exp(-b d)) / (b d) on the effective b).
        private static double LevelWith(double[] source, double[] att, double[] tv, double d) => LightTwin.Level(source, att, tv, d);
    }
}
