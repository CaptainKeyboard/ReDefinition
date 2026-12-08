using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B4.3a (AKTUELLER-PLAN H): the coarse fill (UnitSplat) against the fine 40 m fill of the same units averaged over the coarse
    // cells: cumulus placed against an amount of 0.5 on a periodic 10.24 km block (base 520, lid 2250 m), cells of 160, 640 and 2560 m; the
    // mean (the conserved amount) and the correlation of the cells and of the columns' optical depth. Also the naive coarse fill (the
    // units sampled at the coarse cell centres), the way 729 found wrong. Runs when UNITFIELD_OUT is set (a measurement run).
    [TestClass]
    public class GradingExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheCoarseFillAgainstTheFineMean()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNITFIELD_OUT"))) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            const int N = 256, NZ = 64; const double D = 40.0, lcl = 520.0, inv = 2250.0;
            UnitVolume vol = UnitVolume.Compute(lcl, inv);
            foreach (ulong seed in new ulong[] { 1, 2, 3 })
            {
                var g = new UnitGrid(N, N, NZ, D, periodic: true);
                var p = new CumulusPlacement(vol, seed);
                var placed = new List<PlacedUnit>(); p.Units(0, 0, N * D, N * D, (x, y) => 0.5, placed);
                var units = new List<KeyValuePair<double, List<UnitSphere>>>();
                float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), fine = new float[g.Count];
                foreach (PlacedUnit u in placed)
                {
                    var domes = new List<UnitSphere>(); var rng = new UnitRandom(u.Seed);
                    CumulusUnit.Build(ref rng, u.X, u.Y, u.R, lcl, inv, 0.0, domes);
                    UnitFill.Put(g, domes, qf, qr); units.Add(new KeyValuePair<double, List<UnitSphere>>(u.R, domes));
                }
                SpectralNoise.Pair(N, N, NZ, seed, out float[] co, out float[] fi);
                UnitFill.Extinction(g, qf, qr, co, fi, lcl, fine);
                foreach (int f in new[] { 4, 16, 64 })
                {
                    int n = N / f, nz = Math.Max(1, NZ / f); double cd = D * f;
                    var mean = new double[n * n * nz];
                    for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < NZ; k++)
                        mean[((i / f) * n + j / f) * nz + Math.Min(nz - 1, k / f)] += fine[(i * N + j) * NZ + k] / (double)(f * f * (NZ / nz));
                    var cg = new UnitGrid(n, n, nz, cd, periodic: true);
                    var splat = new float[cg.Count];
                    UnitSplat.Fill(cg, units, vol, splat);
                    // the naive one: the units' domes at the coarse cells' centres, with that grid's own noise
                    float[] nqf = UnitFill.Empty(cg), nqr = UnitFill.Empty(cg), naive = new float[cg.Count];
                    foreach (var u in units) UnitFill.Put(cg, u.Value, nqf, nqr);
                    SpectralNoise.Pair(n, n, nz, seed, out float[] nco, out float[] nfi);
                    UnitFill.Extinction(cg, nqf, nqr, nco, nfi, lcl, naive);
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "seed {0}, cells of {1} m: conserved fill: mean {2:F2} of the fine mean, cells correlate {3:F2}, columns {4:F2} | naive: mean {5:F2}, cells {6:F2}, columns {7:F2}",
                        seed, cd, Ratio(splat, mean), Corr(splat, mean), Corr(Col(splat, n, nz), Col(mean, n, nz)), Ratio(naive, mean), Corr(naive, mean), Corr(Col(naive, n, nz), Col(mean, n, nz))));
                }
            }
        }

        private static double Ratio(float[] a, double[] b) { double s = 0, t = 0; for (int i = 0; i < a.Length; i++) { s += a[i]; t += b[i]; } return s / t; }
        private static double[] Col(float[] a, int n, int nz) { var c = new double[n * n]; for (int i = 0; i < n * n; i++) for (int k = 0; k < nz; k++) c[i] += a[i * nz + k]; return c; }
        private static double[] Col(double[] a, int n, int nz) { var c = new double[n * n]; for (int i = 0; i < n * n; i++) for (int k = 0; k < nz; k++) c[i] += a[i * nz + k]; return c; }
        private static double Corr(float[] a, double[] b) { var d = new double[a.Length]; for (int i = 0; i < a.Length; i++) d[i] = a[i]; return Corr(d, b); }
        private static double Corr(double[] a, double[] b)
        {
            double ma = 0, mb = 0; for (int i = 0; i < a.Length; i++) { ma += a[i]; mb += b[i]; }
            ma /= a.Length; mb /= b.Length; double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++) { sab += (a[i] - ma) * (b[i] - mb); saa += (a[i] - ma) * (a[i] - ma); sbb += (b[i] - mb) * (b[i] - mb); }
            return saa > 0 && sbb > 0 ? sab / Math.Sqrt(saa * sbb) : double.NaN;
        }
    }
}
