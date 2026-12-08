using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B1.2 (AKTUELLER-PLAN H): a whole field made by the C# code alone (its own noise, its own units) in the sparse regime of
    // PRUEFPROTOKOLL 759 (10 km at 40 m, base 520 m, lid 2250 m, cumulus cover 0.17 counted as gen5.py counts it), written as .npy so that
    // the offline yardstick scripts (realunits.py, realshape.py) measure it against the real clouds and against row 759. The placement
    // here is the offline regime's (units added until the cover is reached); the build's placement by amount is checked in B1.3.
    // It runs only when UNITFIELD_OUT names a directory.
    [TestClass]
    public class UnitFieldExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void SparseFieldsForTheYardstick()
        {
            string dir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            Directory.CreateDirectory(dir);
            string seedList = Environment.GetEnvironmentVariable("UNITFIELD_SEEDS");
            int[] seeds = string.IsNullOrEmpty(seedList) ? new[] { 1, 5, 7 } : Array.ConvertAll(seedList.Split(','), int.Parse);
            foreach (int seed in seeds)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                float[] ext = Sparse(seed, out int units, out int domes);
                WriteNpy(Path.Combine(dir, "cs_sparse_s" + seed + ".npy"), ext, 256, 256, 90);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "seed {0}: {1} units, {2} domes, {3} ms", seed, units, domes, watch.ElapsedMilliseconds));
            }
        }

        // The domes of single units by radius, against the same numbers printed by the offline unit() (the dome count and the top
        // above the base before the depth law and the lean; 300 units each).
        [TestMethod, TestCategory("Explore")]
        public void SingleUnitsAgainstGen5()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNITFIELD_OUT"))) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            foreach (double r in new[] { 150.0, 300.0, 400.0, 600.0 })
            {
                var rng = UnitRandom.For(3, (long)r); var list = new List<UnitSphere>(); double n = 0, top = 0; int full = 0;
                for (int u = 0; u < 3000 && full < 300; u++)
                {
                    list.Clear();
                    CumulusUnit.Build(ref rng, 0, 0, r, 520.0, 1e9, 0.0, list);
                    if (list[0].Remnant) continue;
                    double vs = list[0].Vs, t = double.NegativeInfinity;
                    foreach (UnitSphere s in list) t = Math.Max(t, (s.Z - 520.0) / vs + s.R);
                    n += list.Count; top += t; full++;
                }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "CS r {0}: domes {1:F1}, top above base {2:F0} m (before the depth law)", r, n / full, top / full));
            }
        }

        // BUILD CHECK B3.1: the regimes with a sheet (gen5.py REGIMES mid, dense, deck), made by C# alone; gen5's own fields of the same
        // seeds are made by sheet_fields.py, and field_measures.py measures both. Runs when UNITFIELD_OUT is set.
        [TestMethod, TestCategory("Explore")]
        public void SheetRegimesForTheYardstick()
        {
            string dir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            var regimes = new[]
            {
                Tuple.Create("mid", 0.12, 0.30, 380.0, 0.16, 520.0, 2150.0),
                Tuple.Create("dense", 0.0, 0.73, 330.0, 0.11, 520.0, 2230.0),
                Tuple.Create("deck", 0.10, 0.92, 520.0, 0.16, 1250.0, 2600.0),
            };
            foreach (var r in regimes)
                foreach (int seed in new[] { 11, 12, 13, 14 })
                {
                    float[] ext = Regime(seed, r.Item2, r.Item3, r.Item4, r.Item5, r.Item6, r.Item7, out float[] coarse, out float[] fine);
                    WriteNpy(Path.Combine(dir, "cs_" + r.Item1 + "_s" + seed + ".npy"), ext, 256, 256, 90);
                }
        }

        // BUILD CHECK B3.2: deep convection's high sheet as measured (772), made by C# alone on 512 x 512 x 80 cells of 200 m (gen5 had
        // 480 x 480; the noise is a 256 block tiled twice each way), for anvil_measures.py. Runs when UNITFIELD_OUT is set.
        [TestMethod, TestCategory("Explore")]
        public void AnvilSheetsForTheYardstick()
        {
            string dir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            const int N = 512, NZ = 80; const double D = 200.0;
            foreach (int seed in new[] { 1, 2, 3 })
            {
                SpectralNoise.Pair(256, 256, NZ, (ulong)seed, out float[] c256, out float[] f256, 1.0);
                var coarse = new float[N * N * NZ]; var fine = new float[N * N * NZ];
                for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) { Array.Copy(c256, ((i % 256) * 256 + j % 256) * NZ, coarse, (i * N + j) * NZ, NZ); Array.Copy(f256, ((i % 256) * 256 + j % 256) * NZ, fine, (i * N + j) * NZ, NZ); }
                var g = new UnitGrid(N, N, NZ, D, periodic: true);
                SheetKind kind = SheetKind.Anvil;
                double[] s2 = SpectralNoise.Make2(N, N, kind.FieldSlope + 1.0, (ulong)seed);
                var sorted = (double[])s2.Clone(); Array.Sort(sorted);
                double qv = sorted[(int)Math.Round(0.8 * (sorted.Length - 1))], max = sorted[sorted.Length - 1];
                var q = new double[N * N]; for (int i = 0; i < q.Length; i++) q[i] = qv;
                var rng = UnitRandom.For((ulong)seed, 0x7E1F); var wn = new double[N * N]; for (int i = 0; i < wn.Length; i++) wn[i] = rng.Normal();
                double[] relief = KindShares.Gauss(wn, N, N, 4.0); for (int i = 0; i < relief.Length; i++) relief[i] /= 0.07;
                var top = new double[N * N]; var thick = new double[N * N]; var ex = new double[N * N];
                SheetFill.Columns(kind, s2, q, max, 2600.0, 11700.0, relief, top, thick, ex);
                var ext = new float[N * N * NZ];
                SheetFill.Extinction(kind, g, top, thick, ex, coarse, fine, 0.003, ext);
                WriteNpy(Path.Combine(dir, "cs_anvil_s" + seed + ".npy"), ext, N, N, NZ);
            }
        }

        // A field of one regime: cumulus by cover as the offline regime placed it (none if cuCover is 0), then the sheet.
        internal static float[] Regime(int seed, double cuCover, double shCover, double shThick, double shWater, double lcl, double inv, out float[] coarse, out float[] fine)
        {
            const int N = 256, NZ = 90; const double D = 40.0;
            float[] ext = cuCover > 0 ? Sparse(seed, out int u, out int dc, cuCover, lcl, inv) : new float[N * N * NZ];
            var g = new UnitGrid(N, N, NZ, D, periodic: true);
            SpectralNoise.Pair(N, N, NZ, (ulong)seed, out coarse, out fine, 1.0);
            SheetKind kind = SheetKind.Low;
            double[] s2 = SpectralNoise.Make2(N, N, kind.FieldSlope + 1.0, (ulong)seed);
            var sorted = (double[])s2.Clone(); Array.Sort(sorted);
            double qv = sorted[(int)Math.Min(sorted.Length - 1, Math.Round((1.0 - shCover) * (sorted.Length - 1)))], max = sorted[sorted.Length - 1];
            var q = new double[N * N]; for (int i = 0; i < q.Length; i++) q[i] = qv;
            var rng = UnitRandom.For((ulong)seed, 0x7E1F);
            var wn = new double[N * N]; for (int i = 0; i < wn.Length; i++) wn[i] = rng.Normal();
            double[] relief = KindShares.Gauss(wn, N, N, 4.0); for (int i = 0; i < relief.Length; i++) relief[i] /= 0.07;
            var top = new double[N * N]; var thick = new double[N * N]; var ex = new double[N * N];
            SheetFill.Columns(kind, s2, q, max, shThick, inv, relief, top, thick, ex);
            SheetFill.Extinction(kind, g, top, thick, ex, coarse, fine, shWater, ext);
            return ext;
        }

        internal static float[] Sparse(int seed, out int units, out int domesCount, double cover = 0.17, double lcl = 520.0, double inv = 2250.0)
        {
            const int N = 256, NZ = 90; const double D = 40.0, rmin = 50.0, rmax = 700.0, slope = 1.8;
            var g = new UnitGrid(N, N, NZ, D, periodic: true);
            ulong s = (ulong)seed;
            // UNITFIELD_KMIN: the lowest wave of the coarse noise per block side (gen5.py: 1, the default here, so the parity with gen5 holds)
            string km = Environment.GetEnvironmentVariable("UNITFIELD_KMIN");
            SpectralNoise.Pair(N, N, NZ, s, out float[] coarse, out float[] fine, string.IsNullOrEmpty(km) ? 1.0 : double.Parse(km, CultureInfo.InvariantCulture));
            // UNITFIELD_NOISE: a directory with gen5.py's coarse.f32 / fine.f32 (unit_parity.py) to use instead; UNITFIELD_SAVENOISE: write the C# noise beside the fields
            string pyNoise = Environment.GetEnvironmentVariable("UNITFIELD_NOISE");
            if (!string.IsNullOrEmpty(pyNoise))
            {
                coarse = ReadFloats(Path.Combine(pyNoise, "coarse.f32")); fine = ReadFloats(Path.Combine(pyNoise, "fine.f32"));
            }
            string save = Environment.GetEnvironmentVariable("UNITFIELD_SAVENOISE");
            if (!string.IsNullOrEmpty(save) && seed == 1)
            {
                WriteNpy(Path.Combine(save, "cs_coarse.npy"), coarse, N, N, NZ); WriteNpy(Path.Combine(save, "cs_fine.npy"), fine, N, N, NZ);
            }
            // the placement intensity: exp(1.6 x a smoothed white noise of 38 cells, scaled to unit variance)
            var rng = UnitRandom.For(s, 77);
            var white = new double[N * N];
            for (int i = 0; i < white.Length; i++) white[i] = rng.Normal();
            double[] sm = GaussWrap(white, N, 38.0);
            double m = 0, v = 0; foreach (double x in sm) { m += x; v += x * x; }
            m /= sm.Length; double sd = Math.Sqrt(v / sm.Length - m * m);
            var cdf = new double[N * N]; double acc = 0;
            for (int i = 0; i < cdf.Length; i++) { acc += Math.Exp(1.6 * (sm[i] - m) / sd); cdf[i] = acc; }
            float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g);
            var domes = new List<UnitSphere>();
            units = 0; domesCount = 0;
            while (true)
            {
                for (int u = 0; u < 40; u++)
                {
                    double r = Math.Min(rmin * Math.Pow(1.0 - rng.Next(), -1.0 / slope), rmax);
                    int p = Array.BinarySearch(cdf, rng.Next() * acc); if (p < 0) p = ~p; if (p >= cdf.Length) p = cdf.Length - 1;
                    double cx = (p / N + rng.Next()) * D, cy = (p % N + rng.Next()) * D;
                    domes.Clear();
                    CumulusUnit.Build(ref rng, cx, cy, r, lcl, inv, 0.0, domes);
                    UnitFill.Put(g, domes, qf, qr);
                    units++; domesCount += domes.Count;
                }
                int covered = 0;
                for (int c = 0; c < N * N; c++)
                {
                    for (int k = 0; k < NZ; k++)
                    {
                        int idx = c * NZ + k;
                        if (qf[idx] > -0.3f || qr[idx] + 0.8 * (coarse[idx] + 0.45 * fine[idx]) / Math.Sqrt(1.2) > 0.0) { covered++; break; }
                    }
                }
                if (covered >= cover * 1.25 * N * N || units > 20000) break;
            }
            var ext = new float[g.Count];
            UnitFill.Extinction(g, qf, qr, coarse, fine, lcl, ext);
            return ext;
        }

        // scipy.ndimage.gaussian_filter with mode 'wrap' (truncate 4).
        internal static double[] GaussWrap(double[] a, int n, double sigma)
        {
            int rad = (int)(4.0 * sigma + 0.5);
            var w = new double[2 * rad + 1]; double s = 0;
            for (int i = -rad; i <= rad; i++) { w[i + rad] = Math.Exp(-0.5 * i * i / (sigma * sigma)); s += w[i + rad]; }
            for (int i = 0; i < w.Length; i++) w[i] /= s;
            var t = new double[a.Length]; var o = new double[a.Length];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    double acc = 0; for (int q = -rad; q <= rad; q++) acc += w[q + rad] * a[i * n + (((j + q) % n) + n) % n]; t[i * n + j] = acc;
                }
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    double acc = 0; for (int q = -rad; q <= rad; q++) acc += w[q + rad] * t[((((i + q) % n) + n) % n) * n + j]; o[i * n + j] = acc;
                }
            return o;
        }

        private static float[] ReadFloats(string path)
        {
            byte[] b = File.ReadAllBytes(path); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f;
        }

        internal static void WriteNpy(string path, float[] data, int a, int b, int c)
        {
            string header = "{'descr': '<f4', 'fortran_order': False, 'shape': (" + a + ", " + b + ", " + c + "), }";
            int total = 10 + header.Length + 1; int pad = (64 - total % 64) % 64;
            header = header + new string(' ', pad) + "\n";
            using (var f = new FileStream(path, FileMode.Create))
            {
                f.Write(new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0 }, 0, 8);
                f.WriteByte((byte)(header.Length & 0xFF)); f.WriteByte((byte)(header.Length >> 8));
                byte[] h = Encoding.ASCII.GetBytes(header); f.Write(h, 0, h.Length);
                var bytes = new byte[data.Length * 4]; Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length); f.Write(bytes, 0, bytes.Length);
            }
        }
    }
}
