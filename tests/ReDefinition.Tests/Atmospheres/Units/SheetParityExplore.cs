using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B3.1 (AKTUELLER-PLAN H): the C# sheet against gen5.py's sheet branch for the same sheet field, level, relief and noise
    // (sheet_parity.py writes them for the regimes mid, dense, deck). Runs when SHEETPARITY_DIRS names those folders (separated by ';').
    [TestClass]
    public class SheetParityExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheSheetGivesGen5sExtinction()
        {
            string dirs = Environment.GetEnvironmentVariable("SHEETPARITY_DIRS");
            if (string.IsNullOrEmpty(dirs)) Assert.Inconclusive("A measurement run: it runs only when SHEETPARITY_DIRS is set.");
            foreach (string dir in dirs.Split(';'))
            {
                var meta = new Dictionary<string, double>();
                foreach (string line in File.ReadAllLines(Path.Combine(dir, "meta.txt"))) { string[] p = line.Split(' '); meta[p[0]] = double.Parse(p[1], CultureInfo.InvariantCulture); }
                int n = (int)meta["N"], nz = (int)meta["NZ"];
                var g = new UnitGrid(n, n, nz, meta["D"], periodic: true);
                double[] s2 = D(dir, "s2"), q = D(dir, "q"), topW = D(dir, "top"), thickW = D(dir, "thick"), exW = D(dir, "excess");
                double max = double.NegativeInfinity; foreach (double v in s2) max = Math.Max(max, v);
                // the columns: thickness and excess from the field and the level (the relief is gen5's own here, so the top is compared as given)
                var top = new double[n * n]; var thick = new double[n * n]; var ex = new double[n * n]; var relief = new double[n * n];
                var kind = new SheetKind { ReliefM = meta["relief"], RiseM = meta["rise"], Cap = meta["cap"], Fine = meta["fine"] };
                for (int i = 0; i < relief.Length; i++) relief[i] = (topW[i] - meta["lid"]) / (kind.ReliefM * 0.5);
                SheetFill.Columns(kind, s2, q, max, meta["thick"], meta["lid"], relief, top, thick, ex);
                double colDiff = 0; for (int i = 0; i < thick.Length; i++) colDiff = Math.Max(colDiff, Math.Max(Math.Abs(thick[i] - thickW[i]), Math.Abs(ex[i] - exW[i])));
                float[] ext = F(dir, "cu_ext"), want = F(dir, "ext");
                SheetFill.Extinction(kind, g, top, thick, ex, F(dir, "coarse"), F(dir, "fine"), meta["water"], ext);
                int differ = 0, cloud = 0; double maxDiff = 0, sw = 0, sg = 0;
                for (int i = 0; i < ext.Length; i++)
                {
                    if (want[i] > 0f) cloud++;
                    if ((want[i] > 0f) != (ext[i] > 0f)) differ++;
                    maxDiff = Math.Max(maxDiff, Math.Abs(want[i] - ext[i])); sw += want[i]; sg += ext[i];
                }
                string rep = string.Format(CultureInfo.InvariantCulture, "{0}: columns largest difference {1:G3}; cloudy cells {2}, differing {3}; largest difference {4:G3} / m; mean optical depth gen5 {5:F4}, C# {6:F4}",
                    Path.GetFileName(dir), colDiff, cloud, differ, maxDiff, sw * g.D / (n * n), sg * g.D / (n * n));
                Console.WriteLine(rep);
                Assert.IsTrue(differ <= cloud / 10000 + 5 && Math.Abs(sg - sw) <= 1e-4 * sw, rep);
            }
        }

        private static double[] D(string dir, string n) { byte[] b = File.ReadAllBytes(Path.Combine(dir, n + ".f64")); var f = new double[b.Length / 8]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; }
        private static float[] F(string dir, string n) { byte[] b = File.ReadAllBytes(Path.Combine(dir, n + ".f32")); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; }
    }
}
