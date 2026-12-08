using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B1.1 (AKTUELLER-PLAN H): the C# fill of the cumulus units against gen5.py for the SAME domes and the SAME noise
    // (.local/work/von-null/scripts/unit_parity.py writes them). It runs only when UNITPARITY_DIR names that output.
    [TestClass]
    public class UnitParityExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheFillGivesGen5sExtinction()
        {
            string dir = Environment.GetEnvironmentVariable("UNITPARITY_DIR");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITPARITY_DIR is set.");
            var meta = new Dictionary<string, double>();
            foreach (string line in File.ReadAllLines(Path.Combine(dir, "meta.txt")))
            {
                string[] p = line.Split(' ');
                meta[p[0]] = double.Parse(p[1], CultureInfo.InvariantCulture);
            }
            int n = (int)meta["N"], nz = (int)meta["NZ"];
            var g = new UnitGrid(n, n, nz, meta["D"], periodic: true);
            double[] puts = ReadDoubles(Path.Combine(dir, "puts.f64"));
            var domes = new List<UnitSphere>(puts.Length / 8);
            for (int i = 0; i < puts.Length; i += 8)
                domes.Add(new UnitSphere { Remnant = puts[i] > 0.5, X = puts[i + 1], Y = puts[i + 2], Z = puts[i + 3], R = puts[i + 4], Vs = puts[i + 5], ShX = puts[i + 6], ShY = puts[i + 7] });
            float[] coarse = ReadFloats(Path.Combine(dir, "coarse.f32")), fine = ReadFloats(Path.Combine(dir, "fine.f32")), want = ReadFloats(Path.Combine(dir, "ext.f32"));
            float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
            var watch = System.Diagnostics.Stopwatch.StartNew();
            UnitFill.Put(g, domes, qf, qr);
            UnitFill.Extinction(g, qf, qr, coarse, fine, meta["lcl"], ext, meta["w0"], meta["wexp"]);
            watch.Stop();
            int cloudWant = 0, cloudGot = 0, cloudDiffer = 0, off = 0; double maxDiff = 0, sumWant = 0, sumGot = 0;
            for (int i = 0; i < ext.Length; i++)
            {
                bool a = want[i] > 0f, b = ext[i] > 0f;
                if (a) cloudWant++;
                if (b) cloudGot++;
                if (a != b) cloudDiffer++;
                double d = Math.Abs(want[i] - ext[i]);
                if (d > 1e-5 + 1e-4 * Math.Abs(want[i])) off++;
                maxDiff = Math.Max(maxDiff, d); sumWant += want[i]; sumGot += ext[i];
            }
            double cell = g.D, columns = (double)n * n;
            string report = string.Format(CultureInfo.InvariantCulture,
                "domes {0}; cloudy cells gen5 {1}, C# {2}, differing {3}; cells off by more than 1e-4 relative {4}; largest difference {5:G3} / m; mean optical depth gen5 {6:F4}, C# {7:F4}; fill {8} ms",
                domes.Count, cloudWant, cloudGot, cloudDiffer, off, maxDiff, sumWant * cell / columns, sumGot * cell / columns, watch.ElapsedMilliseconds);
            Console.WriteLine(report);
            Assert.IsTrue(cloudDiffer <= cloudWant / 10000 + 5, report);
            Assert.IsTrue(Math.Abs(sumGot - sumWant) <= 1e-4 * sumWant, report);
        }

        private static float[] ReadFloats(string path)
        {
            byte[] b = File.ReadAllBytes(path); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f;
        }

        private static double[] ReadDoubles(string path)
        {
            byte[] b = File.ReadAllBytes(path); var f = new double[b.Length / 8]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f;
        }
    }
}
