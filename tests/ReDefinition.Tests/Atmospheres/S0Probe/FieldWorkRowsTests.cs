using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P20 R4 the work rows' reduction (FieldWorkRows.Reduce): per lattice pixel sums, and the active-lane share per 8 x 4 warp of the
    // compact interleaved dispatch (threads outside the target are idle lanes).
    [TestClass]
    public class FieldWorkRowsTests
    {
        [TestMethod]
        public void TheReductionCountsTheLatticePixelsAndTheWarpsLanes()
        {
            // 48 x 24 target, interleave 3, slot 4 (pixel offset (1, 1)): 16 x 8 lattice threads = 2 groups of 8 x 8 = 4 warps of 8 x 4
            int w = 48, h = 24, n = 3, slot = 4;
            var steps = new float[4 * w * h];
            var stats = new float[4 * w * h];
            // poison the pixels that are not this slot's lattice (they must not be read)
            for (int i = 0; i < steps.Length; i++) steps[i] = stats[i] = 1000f;
            for (int j = 0; j < 8; j++)
            for (int i = 0; i < 16; i++)
            {
                int px = n * i + 1, py = n * j + 1, k = 4 * (py * w + px);
                // warp 0 (group 0, rows 0-3): one lane at 10 iterations, the others at 0; every other warp: all lanes at 4
                bool warp0 = i < 8 && j < 4;
                float it = warp0 ? (i == 0 && j == 0 ? 10f : 0f) : 4f;
                steps[k] = 2f; steps[k + 1] = 1f; steps[k + 2] = 3f; steps[k + 3] = it;
                stats[k] = 0.5f; stats[k + 1] = 1f; stats[k + 2] = 2f; stats[k + 3] = it > 0f ? 1f : 0f;
            }
            FieldWorkRows r = FieldWorkRows.Reduce(steps, stats, w, h, n, slot);
            Assert.AreEqual(128, r.Threads);
            Assert.AreEqual(2.0, r.SamplesPerPx, 1e-12);
            Assert.AreEqual(1.0, r.ClearPerPx, 1e-12);
            Assert.AreEqual(3.0, r.TapsPerPx, 1e-12);
            Assert.AreEqual(0.5, r.SkippedPerPx, 1e-12);
            Assert.AreEqual(97.0 / 128.0, r.MarchedShare, 1e-12);
            // warps: (10) / (32 x 10), and three of 32 x 4 / 32 x 4: (10 + 384) / (320 + 384)
            Assert.AreEqual((10.0 + 384.0) / (320.0 + 384.0), r.Lanes32, 1e-12);
            // groups of 64: group 0 = warp 0 + warp 1 (10 + 128) / (64 x 10), group 1 = 256 / 256
            Assert.AreEqual((138.0 + 256.0) / (640.0 + 256.0), r.Lanes64, 1e-12);
        }
    }
}
