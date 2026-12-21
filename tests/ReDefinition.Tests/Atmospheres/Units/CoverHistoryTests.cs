using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD B2.1 (AKTUELLER-PLAN H): the twelve-day mean of the cover.
    [TestClass]
    public class CoverHistoryTests
    {
        // Study: src/Atmospheres/Units is not used by product code; D-GF-89.
        [TestMethod, TestCategory("Explore")]
        public void TheMeanIsTheMeanOfTheLast49Slots()
        {
            var h = new CoverHistory(4, 2, 4.0);   // a slot is one second
            var m = new float[8]; var outp = new float[8];
            for (long s = 0; s < 60; s++)
            {
                for (int i = 0; i < 8; i++) m[i] = (s % 7) / 10f + i * 0.01f;
                h.Put(s, m);
            }
            h.Mean(outp);
            double want = 0; for (long s = 11; s < 60; s++) want += (s % 7) / 10.0;
            want /= 49;
            Assert.AreEqual(49, h.Filled);
            Assert.AreEqual(want, outp[0], 1.0 / 255);
            Assert.IsTrue(h.Has(59) && h.Has(11) && !h.Has(10));
        }

        // Against the offline mean of the 49 dumped covers (synop9.py / kinds_dump.py cover_mean.f32). Runs when KINDS_DIR is set.
        [TestMethod, TestCategory("Explore")]
        public void TheMeanOfTheDumpedCovers()
        {
            string dir = Environment.GetEnvironmentVariable("KINDS_DIR");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when KINDS_DIR is set.");
            Func<string, float[]> map = n => { byte[] b = File.ReadAllBytes(Path.Combine(dir, n + ".f32")); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; };
            var h = new CoverHistory(512, 256, 21549.425);
            for (int k = 48; k >= 0; k--) h.Put(-k, map("t" + k + "_Coverage"));
            var got = new float[512 * 256]; h.Mean(got);
            float[] want = map("cover_mean"); double max = 0;
            for (int i = 0; i < got.Length; i++) max = Math.Max(max, Math.Abs(got[i] - want[i]));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "largest difference to the offline mean {0:G3}", max));
            Assert.IsTrue(max < 1.0 / 255.0);
        }
    }
}
