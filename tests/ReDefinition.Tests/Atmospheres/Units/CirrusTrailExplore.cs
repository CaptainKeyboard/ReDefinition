using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B3.3 (AKTUELLER-PLAN H): the cirrus trails made by C# on cirrus3d.py's block (384 x 192 x 48 cells of 100 x 100 x 60 m,
    // nine groups), four seeds; the numbers cirrus3d.py prints for its own seeds (cover above an optical depth of 0.05, mean optical depth,
    // the 95th percentile, the largest, the cloudy height range). Runs when UNITFIELD_OUT is set (writes cs_cirrus_s<seed>.npy).
    [TestClass]
    public class CirrusTrailExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void FourSeedsOfTrails()
        {
            string dir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            const int NX = 384, NY = 192, NZ = 48; const double D = 100.0, DZ = 60.0;
            foreach (ulong seed in new ulong[] { 1, 2, 3, 4 })
            {
                var rng = UnitRandom.For(seed, 0xC1);
                var groups = new double[9, 3];
                for (int gi = 0; gi < 9; gi++) { groups[gi, 0] = rng.Next() * NX * D; groups[gi, 1] = rng.Next() * NY * D; groups[gi, 2] = rng.Uniform(2300, 2700); }
                var puffs = new List<TrailPuff>();
                for (int gi = 0; gi < 9; gi++) CirrusTrail.Group(ref rng, groups[gi, 0], groups[gi, 1], groups[gi, 2], puffs);
                var e = new float[NX * NY * NZ];
                var watch = System.Diagnostics.Stopwatch.StartNew();
                CirrusTrail.Fill(puffs, NX, NY, NZ, D, DZ, e);
                long fillMs = watch.ElapsedMilliseconds;
                CirrusTrail.Fibres(ref rng, NX, NY, NZ, e);
                var tau = new double[NX * NY]; int lo = NZ, hi = -1;
                for (int c = 0; c < NX * NY; c++) for (int k = 0; k < NZ; k++) { float v = e[c * NZ + k]; tau[c] += v * DZ; if (v > 1e-5f) { lo = Math.Min(lo, k); hi = Math.Max(hi, k); } }
                var sorted = (double[])tau.Clone(); Array.Sort(sorted);
                double cover = 0, mean = 0; foreach (double t in tau) { if (t > 0.05) cover++; mean += t; }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "C# seed {0}: cirrus field: cover (optical depth above 0.05) {1:F2}, optical depth mean {2:F2}, p95 {3:F2}, max {4:F1}; in cloud between {5:F0} and {6:F0} m; {7} puffs, fill {8} ms",
                    seed, cover / tau.Length, mean / tau.Length, sorted[(int)(0.95 * (sorted.Length - 1))], sorted[sorted.Length - 1], (lo + 0.5) * DZ, (hi + 0.5) * DZ, puffs.Count, fillMs));
                UnitFieldExplore.WriteNpy(Path.Combine(dir, "cs_cirrus_s" + seed + ".npy"), e, NX, NY, NZ);
            }
        }
    }
}
