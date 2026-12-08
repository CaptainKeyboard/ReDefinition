using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B1.4 (AKTUELLER-PLAN H): the C# kinds' shares against kinds_dump.py (the third form of kinds_clim.py, row 757) on the same
    // maps (FlowDumpExplore's dump of the existing generator: sky_*.f32, cover_mean.f32 = the mean of 49 covers over twelve days).
    // It runs only when KINDS_DIR names that folder.
    [TestClass]
    public class KindSharesExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheSharesOfRow757()
        {
            string dir = Environment.GetEnvironmentVariable("KINDS_DIR");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when KINDS_DIR is set.");
            const int H = 256, W = 512;
            Func<string, float[]> map = n => { byte[] b = File.ReadAllBytes(Path.Combine(dir, n + ".f32")); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double[][] got = KindShares.Compute(H, W, map("sky_HumidityLow"), map("sky_HumidityHigh"), map("sky_Descent"), map("sky_Uplift"),
                                                map("sky_Instability"), map("sky_CellReach"), map("cover_mean"));
            watch.Stop();
            byte[] wb = File.ReadAllBytes(Path.Combine(dir, "shares.f64")); var want = new double[wb.Length / 8]; Buffer.BlockCopy(wb, 0, want, 0, wb.Length);
            var outb = new byte[KindShares.Count * H * W * 8];
            for (int k = 0; k < KindShares.Count; k++) Buffer.BlockCopy(got[k], 0, outb, k * H * W * 8, H * W * 8);
            File.WriteAllBytes(Path.Combine(dir, "shares_cs.f64"), outb);
            double maxDiff = 0;
            for (int k = 0; k < KindShares.Count; k++) for (int i = 0; i < H * W; i++) maxDiff = Math.Max(maxDiff, Math.Abs(got[k][i] - want[k * H * W + i]));
            var zones = new[] { Tuple.Create("global", -90.0, 90.0), Tuple.Create("tropics", -30.0, 30.0), Tuple.Create("north 30-60", 30.0, 60.0), Tuple.Create("south 30-60", -60.0, -30.0) };
            foreach (var z in zones)
            {
                var s = new double[KindShares.Count]; double t = 0;
                for (int r = 0; r < H; r++)
                {
                    double lat = 90.0 + r * (-180.0 / (H - 1));
                    bool inZone = z.Item1 == "global" || (z.Item1 == "tropics" ? Math.Abs(lat) < 30 : (z.Item2 > 0 ? lat >= 30 && lat < 60 : lat <= -30 && lat > -60));
                    if (!inZone) continue;
                    double wt = Math.Cos(lat * Math.PI / 180.0);
                    for (int c = 0; c < W; c++) for (int k = 0; k < KindShares.Count; k++) { s[k] += wt * got[k][r * W + c]; t += wt * got[k][r * W + c]; }
                }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-12} cumulus {1,3:F0} sheets {2,3:F0} layers {3,3:F0} deep {4,3:F0} trails {5,3:F0} %", z.Item1, 100 * s[0] / t, 100 * s[1] / t, 100 * s[2] / t, 100 * s[3] / t, 100 * s[4] / t));
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "largest difference to kinds_dump.py {0:G3}; {1} ms", maxDiff, watch.ElapsedMilliseconds));
            Assert.IsTrue(maxDiff < 1e-5, "largest difference " + maxDiff);
        }
    }
}
