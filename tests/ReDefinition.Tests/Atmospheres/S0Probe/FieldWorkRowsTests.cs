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
                // stats: J computed, J requested, 1 = the loop ran, w the ray's d_c (SAV-1: 7 m, the 0-30 km band)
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

        // SAV-1 item 0 (b) THE BAND SHARE: stats.w carries the ray's d_c (m, MARCH_FAR clear); pixels, iterations and samples split into
        // 0-30 / 30-100 / 100-300 / > 300 km and clear; the far bound beyond 100 km by the iteration share; a picture without d_c (an older
        // bundle: w 0) gives no band rows
        [TestMethod]
        public void TheBandSplitSortsTheRaysByTheirCloudDistance()
        {
            Assert.AreEqual(0, FieldWorkRows.BandOf(29999.0));
            Assert.AreEqual(1, FieldWorkRows.BandOf(30000.0));
            Assert.AreEqual(2, FieldWorkRows.BandOf(150000.0));
            Assert.AreEqual(3, FieldWorkRows.BandOf(300000.0));
            Assert.AreEqual(FieldWorkRows.ClearBand, FieldWorkRows.BandOf(1e30));
            Assert.AreEqual(FieldWorkRows.ClearBand, FieldWorkRows.BandOf(double.NaN));
            // 8 x 8 target, cell 1 (every pixel): 64 rays, a quarter each at 10 km (2 iterations), 50 km (2), 200 km (4), clear (8)
            int w = 8, h = 8;
            var steps = new float[4 * w * h];
            var stats = new float[4 * w * h];
            float[] dc = { 10000f, 50000f, 200000f, 1e30f };
            float[] it = { 2f, 2f, 4f, 8f };
            for (int i = 0; i < w * h; i++)
            {
                int q = i % 4;
                steps[4 * i] = it[q];
                steps[4 * i + 3] = it[q];
                stats[4 * i + 2] = 1f;
                stats[4 * i + 3] = dc[q];
            }
            FieldWorkRows r = FieldWorkRows.Reduce(steps, stats, w, h, 1, 0);
            Assert.IsTrue(r.BandsMeasured);
            Assert.AreEqual(0.25, r.BandPixelShare(0), 1e-12);
            Assert.AreEqual(0.0, r.BandPixelShare(3), 1e-12);
            Assert.AreEqual(2.0 / 16.0, r.BandIterationShare(0), 1e-12);
            Assert.AreEqual(4.0 / 16.0, r.BandIterationShare(2), 1e-12);
            Assert.AreEqual(8.0 / 16.0, r.BandIterationShare(FieldWorkRows.ClearBand), 1e-12);
            Assert.AreEqual(4.0 / 16.0, r.BandSampleShare(2), 1e-12);
            Assert.AreEqual(2.5, r.BandMarchMs(2, 10.0), 1e-12);
            Assert.AreEqual(2.5, r.FarMarchMs(10.0, false), 1e-12, "beyond 100 km: the 200 km quarter");
            Assert.AreEqual(7.5, r.FarMarchMs(10.0, true), 1e-12, "with the clear rays");
            var rows = new System.Collections.Generic.Dictionary<string, double>();
            r.Each("p.", (k, v) => rows[k] = v);
            Assert.AreEqual(1.0, rows["p.work.band.measured"]);
            Assert.AreEqual(0.5, rows["p.work.band.clear.iter_share"], 1e-12);
            // no d_c in the picture: no band rows
            for (int i = 0; i < w * h; i++) stats[4 * i + 3] = 0f;
            FieldWorkRows old = FieldWorkRows.Reduce(steps, stats, w, h, 1, 0);
            Assert.IsFalse(old.BandsMeasured);
            Assert.IsTrue(double.IsNaN(old.BandIterationShare(0)));
            Assert.IsTrue(double.IsNaN(old.FarMarchMs(10.0, false)));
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
