using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B2.3 (AKTUELLER-PLAN H): the weather's hand-down on the dumped maps: the picture (pattern seed 5) cut at the twelve-day
    // mean, split by the kinds' shares (row 757). Checked: the kinds' covers sum to the picture; their zone shares against 757's; the
    // picture's mean against the mean cover; the cumulus amount's range. Runs when KINDS_DIR and UNITFIELD_OUT are set.
    [TestClass]
    public class CloudWeatherExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheHandDownOnTheDump()
        {
            string dir = Environment.GetEnvironmentVariable("KINDS_DIR"), outDir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(outDir)) Assert.Inconclusive("A measurement run: it runs only when KINDS_DIR and UNITFIELD_OUT are set.");
            const int W = 512, H = 256, NT = 49; const double DAY = 21549.425; const long Slot0 = 557;
            Func<string, float[]> map = n => { byte[] b = File.ReadAllBytes(Path.Combine(dir, n + ".f32")); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; };
            var hist = new CoverHistory(W, H, DAY);
            var p = new PlanetPattern(W, H, 600000.0, DAY, 5);
            for (int k = NT - 1; k >= 0; k--) { hist.Put(Slot0 - k, map("t" + k + "_Coverage")); p.PutFlow(Slot0 - k, map("t" + k + "_FlowMidEast"), map("t" + k + "_FlowMidNorth")); }
            var mean = new float[W * H]; hist.Mean(mean);
            var pic = new double[W * H]; p.Picture(Slot0 * p.SlotSeconds - 1.0, pic);
            double[][] shares = KindShares.Compute(H, W, map("sky_HumidityLow"), map("sky_HumidityHigh"), map("sky_Descent"), map("sky_Uplift"), map("sky_Instability"), map("sky_CellReach"), mean);
            var cw = new CloudWeather(W, H);
            var watch = System.Diagnostics.Stopwatch.StartNew(); cw.Update(pic, mean, shares); long ms = watch.ElapsedMilliseconds;
            double maxSum = 0, sumT = 0, sumM = 0, wsum = 0, amax = 0, amean = 0;
            var zone = new double[4, KindShares.Count];
            for (int r = 43; r < 213; r++)
            {
                double lat = 90.0 + r * (-180.0 / (H - 1)), wt = Math.Cos(lat * Math.PI / 180.0);
                int z = Math.Abs(lat) < 30 ? 1 : (lat >= 30 && lat < 60 ? 2 : (lat <= -30 && lat > -60 ? 3 : -1));
                for (int c = 0; c < W; c++)
                {
                    int i = r * W + c; double s = 0;
                    for (int k = 0; k < KindShares.Count; k++) { s += cw.Cover[k][i]; zone[0, k] += wt * cw.Cover[k][i]; if (z > 0) zone[z, k] += wt * cw.Cover[k][i]; }
                    maxSum = Math.Max(maxSum, Math.Abs(s - cw.Total[i]));
                    sumT += wt * cw.Total[i]; sumM += wt * mean[i]; wsum += wt;
                    amax = Math.Max(amax, cw.CumulusAmount[i]); amean += wt * cw.CumulusAmount[i];
                }
            }
            string[] names = { "60S-60N", "tropics", "north 30-60", "south 30-60" };
            for (int z = 0; z < 4; z++)
            {
                double t = 0; for (int k = 0; k < KindShares.Count; k++) t += zone[z, k];
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-12} cumulus {1,3:F0} sheets {2,3:F0} layers {3,3:F0} deep {4,3:F0} trails {5,3:F0} %", names[z], 100 * zone[z, 0] / t, 100 * zone[z, 1] / t, 100 * zone[z, 2] / t, 100 * zone[z, 3] / t, 100 * zone[z, 4] / t));
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "kinds' covers against the picture: largest difference {0:G3}; picture's mean cover {1:F3} against the twelve-day mean {2:F3} (60S-60N); cumulus amount mean {3:F3}, largest {4:F2}; update {5} ms",
                maxSum, sumT / wsum, sumM / wsum, amean / wsum, amax, ms));
            Assert.IsTrue(maxSum < 1e-5);
            Assert.AreEqual(sumM / wsum, sumT / wsum, 0.03);
            for (int k = 0; k < KindShares.Count; k++)
            {
                var b = new byte[W * H * 4]; Buffer.BlockCopy(cw.Cover[k], 0, b, 0, b.Length); File.WriteAllBytes(Path.Combine(outDir, "cover_" + (CloudKind)k + ".f32"), b);
            }
        }
    }
}
