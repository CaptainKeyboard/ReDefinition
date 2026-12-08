using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B2.2 (AKTUELLER-PLAN H): the planet's pattern on the dumped twelve days of the existing generator's mid flow
    // (FlowDumpExplore: t48 .. t0, a quarter day apart; t0 taken as the slot 557), five seeds; the picture soft-cut at the twelve-day mean
    // cover (B2.1) written as pattern_s<seed>.npy (1 x 170 x 512, rows 43..212) for eval_multi.py (EVAL_BG=2), the measure of rows 693 /
    // 702 / 707. Runs only when KINDS_DIR (the dump) and UNITFIELD_OUT are set.
    [TestClass]
    public class PlanetPatternExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void FiveSeedsOnTheDumpedFlow()
        {
            string dir = Environment.GetEnvironmentVariable("KINDS_DIR"), outDir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(outDir)) Assert.Inconclusive("A measurement run: it runs only when KINDS_DIR and UNITFIELD_OUT are set.");
            const int W = 512, H = 256, NT = 49; const double DAY = 21549.425; const long Slot0 = 557;
            Func<string, float[]> map = n => { byte[] b = File.ReadAllBytes(Path.Combine(dir, n + ".f32")); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; };
            float[] mean = map("cover_mean");
            foreach (ulong seed in new ulong[] { 1, 2, 3, 4, 5 })
            {
                var p = new PlanetPattern(W, H, 600000.0, DAY, seed);
                for (int k = NT - 1; k >= 0; k--) p.PutFlow(Slot0 - k, map("t" + k + "_FlowMidEast"), map("t" + k + "_FlowMidNorth"));
                double t0 = Slot0 * p.SlotSeconds;
                Assert.IsTrue(p.CanPicture(t0 - 1.0));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var pic = new double[W * H]; p.Picture(t0 - 1.0, pic);
                long ms = watch.ElapsedMilliseconds;
                var cover = new float[W * H]; PlanetPattern.SoftCut(pic, mean, cover);
                var rows = new float[170 * W]; Array.Copy(cover, 43 * W, rows, 0, 170 * W);
                UnitFieldExplore.WriteNpy(Path.Combine(outDir, "pattern_s" + seed + ".npy"), rows, 1, 170, W);
                var praw = new float[W * H]; for (int i = 0; i < praw.Length; i++) praw[i] = (float)pic[i];
                UnitFieldExplore.WriteNpy(Path.Combine(outDir, "wound_s" + seed + ".npy"), praw, 1, H, W);
                watch.Restart(); p.Picture(t0 - 1.0, pic, 1); long one = watch.ElapsedMilliseconds;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "seed {0}: a picture {1} ms on all cores, {2} ms on one", seed, ms, one));
            }
        }
    }
}
