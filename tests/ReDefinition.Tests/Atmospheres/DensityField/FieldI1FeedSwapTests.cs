using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.Stub;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // gf-pkg-6 (APPLY-COST-ANALYSIS fixes 1 and 2b): the swap's two frames start no worker job (FieldI1Feed.SwapWindow), and the CPU
    // map's bytes are copied in row slices during the staging and flipped in at the swap (FieldI1Feed.CopyRows, SliceRows,
    // FieldWeatherMap.ExchangeBytes): the field's map afterwards holds exactly the bytes the one 4 MB copy gave.
    [TestClass]
    public class FieldI1FeedSwapTests
    {
        [TestMethod]
        public void TheSwapWindowIsTheAppliedFrameAndTheNext()
        {
            Assert.IsTrue(FieldI1Feed.SwapWindow(100, 100));
            Assert.IsTrue(FieldI1Feed.SwapWindow(101, 100));
            Assert.IsFalse(FieldI1Feed.SwapWindow(102, 100));
            Assert.IsFalse(FieldI1Feed.SwapWindow(99, 100));
            Assert.IsFalse(FieldI1Feed.SwapWindow(1, int.MinValue / 2), "no apply yet");
        }

        [TestMethod]
        public void SlicedCopyEqualsTheWholeCopy()
        {
            foreach (int n in new[] { 1024, 1000, 64, 17 })
            {
                int rowBytes = n * 4;
                var src = new byte[n * rowBytes];
                new Random(n).NextBytes(src);
                var whole = new byte[src.Length];
                Buffer.BlockCopy(src, 0, whole, 0, src.Length);
                var sliced = new byte[src.Length];
                for (int k = 0; k < sliced.Length; k++) sliced[k] = 0xCD;
                int rows = 0, steps = 0, slice = FieldI1Feed.SliceRows(n);
                while (rows < n)
                {
                    rows += FieldI1Feed.CopyRows(src, sliced, rowBytes, rows, slice);
                    steps++;
                }
                Assert.AreEqual(n, rows);
                Assert.IsTrue(steps <= FieldI1Feed.MapBackSlices, n + ": " + steps + " slices");
                CollectionAssert.AreEqual(whole, sliced, "grid " + n);
                Assert.AreEqual(0, FieldI1Feed.CopyRows(src, sliced, rowBytes, n, slice), "nothing past the last row");
            }
        }

        // a stage cut short (the swap comes before every slice): the rest is copied at the swap, the result is the same
        [TestMethod]
        public void APartialStageCompletedAtTheSwapEqualsTheWholeCopy()
        {
            const int n = 256, rowBytes = n * 4;
            var src = new byte[n * rowBytes];
            new Random(7).NextBytes(src);
            var back = new byte[src.Length];
            int rows = 0;
            for (int s = 0; s < 5; s++) rows += FieldI1Feed.CopyRows(src, back, rowBytes, rows, FieldI1Feed.SliceRows(n));
            rows += FieldI1Feed.CopyRows(src, back, rowBytes, rows, n - rows);
            Assert.AreEqual(n, rows);
            CollectionAssert.AreEqual(src, back);
        }

        // the flip: the map holds the staged bytes, the old array comes back as the next back map
        [TestMethod]
        public void TheFlipHandsTheStagedBytesToTheMap()
        {
            FieldWeatherMap map = FieldWeatherMap.Build(32, 1000f);
            byte[] old = map.Rgba;
            var staged = new byte[old.Length];
            new Random(3).NextBytes(staged);
            byte[] back = map.ExchangeBytes(staged);
            Assert.AreSame(old, back);
            Assert.AreSame(staged, map.Rgba);
            float[] s = new float[4];
            map.Sample(map.OriginXM + 0.5f * map.TexelM, map.OriginYM + 0.5f * map.TexelM, s);
            Assert.AreEqual(staged[0] / 255f, s[0], 1e-6f, "the map samples the flipped bytes");
            Assert.ThrowsException<ArgumentException>(() => map.ExchangeBytes(new byte[3]));
        }
    }
}
