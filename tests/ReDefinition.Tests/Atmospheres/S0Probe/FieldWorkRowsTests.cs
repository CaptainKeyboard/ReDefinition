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
                // stats: J computed, J requested, 1 = the loop ran, w unused (a value that must not be read)
                stats[k] = 1f; stats[k + 1] = 2f; stats[k + 2] = it > 0f ? 1f : 0f; stats[k + 3] = 7f;
            }
            FieldWorkRows r = FieldWorkRows.Reduce(steps, stats, w, h, n, slot);
            Assert.AreEqual(128, r.Threads);
            Assert.AreEqual(2.0, r.SamplesPerPx, 1e-12);
            Assert.AreEqual(1.0, r.ClearPerPx, 1e-12);
            Assert.AreEqual(3.0, r.TapsPerPx, 1e-12);
            Assert.AreEqual(1.0, r.JComputedPerPx, 1e-12);
            Assert.AreEqual(2.0, r.JRequestedPerPx, 1e-12);
            Assert.AreEqual(97.0 / 128.0, r.MarchedShare, 1e-12);
            // warps: (10) / (32 x 10), and three of 32 x 4 / 32 x 4: (10 + 384) / (320 + 384)
            Assert.AreEqual((10.0 + 384.0) / (320.0 + 384.0), r.Lanes32, 1e-12);
            // groups of 64: group 0 = warp 0 + warp 1 (10 + 128) / (64 x 10), group 1 = 256 / 256
            Assert.AreEqual((138.0 + 256.0) / (640.0 + 256.0), r.Lanes64, 1e-12);
        }

        // S0 P20 L4-2 THE LANE GATE (FieldHostRenderer): the share from the GPU's 64-bit sums (low word, carry word) and the kernel choice:
        // MarchQueue only below 0.60 (P4-v4 L4-2) in Auto, and only once a share was measured; Off / On force March / MarchQueue.
        [TestMethod]
        public void TheLaneGateCompactsOnlyBelowTheMeasuredSixtyPercent()
        {
            Assert.AreEqual(394.0 / 704.0, FieldHostRenderer.LaneShareOf(394u, 0u, 704u, 0u), 1e-15);
            // the carry words count 2^32 each
            Assert.AreEqual((5.0 + 4294967296.0) / (10.0 + 2.0 * 4294967296.0), FieldHostRenderer.LaneShareOf(5u, 1u, 10u, 2u), 1e-15);
            Assert.IsTrue(double.IsNaN(FieldHostRenderer.LaneShareOf(0u, 0u, 0u, 0u)), "nothing marched: no share");
            Assert.AreEqual(0.60, FieldHostRenderer.LaneCompactionBelow);
            FieldHostRenderer.LaneMode auto = FieldHostRenderer.LaneMode.Auto;
            Assert.IsTrue(FieldHostRenderer.UseQueue(auto, 0.344));
            Assert.IsTrue(FieldHostRenderer.UseQueue(auto, 0.5999));
            Assert.IsFalse(FieldHostRenderer.UseQueue(auto, 0.60));
            Assert.IsFalse(FieldHostRenderer.UseQueue(auto, 0.881));
            Assert.IsFalse(FieldHostRenderer.UseQueue(auto, double.NaN), "no share measured yet: March");
            Assert.IsTrue(FieldHostRenderer.UseQueue(FieldHostRenderer.LaneMode.On, 0.881));
            Assert.IsFalse(FieldHostRenderer.UseQueue(FieldHostRenderer.LaneMode.Off, 0.344));
        }
    }
}
