using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P10 (M2 unit-cost kernels; P9-v4 3.4): the kernel table against the compute source, the pixel counts, the rotated order, the
    // arithmetic of a unit cost, the kernels' data (BC4 blocks, 30 % occupancy in blobs, the layer's weights, U5's walk) and the M2 cell's
    // place in the K1 list and its time bound. Each test names what it decides.
    [TestClass]
    public class P10UnitCostTests
    {
        private static string RepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            return dir;
        }

        private static string Compute()
        {
            return File.ReadAllText(Path.Combine(RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "G0UnitCost.compute"));
        }

        [TestMethod]
        public void TheTablesKernelsAreTheComputesKernelsInOrder()
        {
            var pragmas = new List<string>();
            foreach (Match m in Regex.Matches(Compute(), @"^\s*#pragma\s+kernel\s+(\w+)\s*$", RegexOptions.Multiline)) pragmas.Add(m.Groups[1].Value);
            CollectionAssert.AreEqual(G0UnitTable.Kernels, pragmas.ToArray(), "G0UnitTable.Kernels = the #pragma kernel lines, no keywords");
            Assert.AreEqual(G0UnitTable.Kernels.Length, G0UnitTable.Ids.Length);
            Assert.AreEqual(G0UnitTable.Kernels.Length, G0UnitTable.Units.Length);
            Assert.AreEqual(G0UnitTable.Kernels.Length, G0UnitTable.PlanNs.Length);
            Assert.AreEqual(G0UnitTable.Kernels.Length, G0UnitTable.PlanSource.Length);
            Assert.AreEqual(new HashSet<string>(G0UnitTable.Ids).Count, G0UnitTable.Ids.Length, "unique row ids");
            Assert.AreEqual("Empty", G0UnitTable.Kernels[G0UnitTable.EmptyIndex]);
            // S0-PLAN P10: U1c, U1i (R8 + BC4), U2, U3, U4, U5, empty
            foreach (string id in new[] { "u1c_r8", "u1c_bc4a", "u1i_r8", "u1i_bc4a", "u2", "u3", "u4", "u5", "empty" })
                CollectionAssert.Contains(G0UnitTable.Ids, id);
            Assert.IsTrue(G0UnitTable.UsesBc4(Array.IndexOf(G0UnitTable.Ids, "u1c_bc4a")) && G0UnitTable.UsesBc4(Array.IndexOf(G0UnitTable.Ids, "u1i_bc4a")));
            Assert.IsFalse(G0UnitTable.UsesBc4(Array.IndexOf(G0UnitTable.Ids, "u1c_r8")));
        }

        [TestMethod]
        public void EveryKernelWritesTheR16FOutputOnceAndBoundsItsThreads()
        {
            string src = Compute();
            Assert.IsTrue(Regex.IsMatch(src, @"RWTexture2D<float>\s+_UcOut;"), "the one output, a single float channel (R16F on the host)");
            foreach (string k in G0UnitTable.Kernels)
            {
                Match m = Regex.Match(src, @"void " + k + @"\(uint3 id : SV_DispatchThreadID\)\s*\{(?<body>.*?)\n\}", RegexOptions.Singleline);
                Assert.IsTrue(m.Success, k + "'s body");
                string body = m.Groups["body"].Value;
                Assert.AreEqual(1, Regex.Matches(body, @"_UcOut\[id\.xy\]\s*=").Count, k + " writes once");
                Assert.IsTrue(body.TrimStart().StartsWith("if (UcOutside(id.xy)) return;", StringComparison.Ordinal), k + " returns outside the pixels first");
                if (k != "Empty") Assert.IsTrue(body.Contains("UC_SAMPLES"), k + " does 64 units");
            }
        }

        [TestMethod]
        public void ThePixelCountsAreC2sAndLeverL5s()
        {
            G0UnitResolution[] r = G0UnitTable.Resolutions;
            Assert.AreEqual(4, r.Length);
            Assert.AreEqual(1920 * 1080, r[0].Pixels, "D-S0-BASE's native 1080p first");
            Assert.AreEqual(1.64e6, r[1].Pixels, 0.005e6, "Medium 1440p internal 1707 x 960");
            Assert.AreEqual(0.92e6, r[2].Pixels, 0.005e6, "Low 1280 x 720 (P8-v3)");
            Assert.AreEqual(853 * 480, r[3].Pixels, "L5");
            Assert.AreEqual(1707 / 8 + 1, G0UnitTable.Groups(1707), "groups cover a width that is no multiple of 8");
            Assert.AreEqual(240, G0UnitTable.Groups(1920));
        }

        [TestMethod]
        public void TheMarkersFitTheSamplersSegmentsAndTheOrderRotates()
        {
            Assert.IsTrue(G0UnitTable.SlotCount <= G0Sampler.SegmentSlots, "slot 0 + one per kernel within G0Sampler's 16 segment ids");
            int n = G0UnitTable.Kernels.Length;
            var at = new int[n, n];
            for (int f = 0; f < n; f++)
            {
                int[] o = G0UnitTable.Order(f);
                Assert.AreEqual(n, new HashSet<int>(o).Count, "a frame runs every kernel once");
                for (int j = 0; j < n; j++) at[o[j], j]++;
            }
            for (int k = 0; k < n; k++)
                for (int j = 0; j < n; j++)
                    Assert.AreEqual(1, at[k, j], "over " + n + " frames each kernel stands once at each place");
            CollectionAssert.AreEqual(G0UnitTable.Order(3), G0UnitTable.Order(3 + n));
            CollectionAssert.AreEqual(G0UnitTable.Order(-1), G0UnitTable.Order(n - 1));
        }

        [TestMethod]
        public void AUnitCostIsTheKernelMinusTheEmptyOverPixelsTimes64()
        {
            G0UnitResolution r = G0UnitTable.Resolutions[0];
            var ms = new List<double>[G0UnitTable.Kernels.Length];
            ms[0] = new List<double> { 0.10, 0.10, 0.12, 0.08 };
            ms[1] = new List<double> { 1.10, 1.10, 1.12, 1.08 };
            G0UnitResult[] res = G0UnitTable.Evaluate(r, ms);
            Assert.AreEqual(0.10, res[0].MeanMs, 1e-12);
            Assert.AreEqual(1.10, res[1].MeanMs, 1e-12);
            Assert.AreEqual(1.0e6 / (1920.0 * 1080.0 * 64.0), res[1].NsPerSample, 1e-12, "1 ms over 2.07 M px x 64 = 7.5 ps");
            Assert.AreEqual(4, res[1].Frames);
            Assert.AreEqual(1.10, res[1].MedianMs, 1e-12, "the median of 1.08, 1.10, 1.10, 1.12 (index n/2)");
            Assert.IsTrue(double.IsNaN(res[2].MeanMs) && double.IsNaN(res[2].NsPerSample) && res[2].Frames == 0, "a kernel that did not run");
            var active = new bool[G0UnitTable.Kernels.Length];
            active[0] = active[1] = true;
            Assert.AreEqual(4, G0UnitTable.MinFrames(res, active));
            var seg = new double[16];
            for (int i = 0; i < seg.Length; i++) seg[i] = double.NaN;
            seg[G0UnitTable.Slot(0)] = 0.1;
            Assert.IsFalse(G0UnitTable.Complete(seg, active), "kernel 1's segment missing");
            seg[G0UnitTable.Slot(1)] = 1.1;
            Assert.IsTrue(G0UnitTable.Complete(seg, active));
            Assert.IsFalse(G0UnitTable.Complete(null, active));
            Assert.AreEqual("S0.m2.u1c_r8.1920x1080.ns_per_sample", G0UnitTable.Row("S0.m2.", 1, r, "ns_per_sample"));
        }

        [TestMethod]
        public void TheBc4BlocksDecodeToTheVolumeWithinTheBlocksStep()
        {
            byte[] v = G0UnitData.Volume();
            Assert.AreEqual(128 * 128 * 128, v.Length);
            CollectionAssert.AreEqual(v, G0UnitData.Volume(), "deterministic");
            byte[] blocks = G0UnitData.Bc4Volume(v);
            Assert.AreEqual(128 * 128 * 128 / 2, blocks.Length, "BC4: 4 bits per texel, 1 MiB");
            int n = G0UnitData.N, worst = 0;
            for (int z = 0; z < n; z += 7)
                for (int by = 0; by < n / 4; by++)
                    for (int bx = 0; bx < n / 4; bx++)
                    {
                        int at = z * G0UnitData.Bc4SliceBytes + (by * (n / 4) + bx) * 8;
                        int lo = 255, hi = 0;
                        for (int t = 0; t < 16; t++)
                        {
                            int x = v[bx * 4 + (t & 3) + n * (by * 4 + (t >> 2) + n * z)];
                            lo = Math.Min(lo, x);
                            hi = Math.Max(hi, x);
                        }
                        for (int t = 0; t < 16; t++)
                        {
                            int x = v[bx * 4 + (t & 3) + n * (by * 4 + (t >> 2) + n * z)];
                            int e = Math.Abs(G0UnitData.DecodeTexel(blocks, at, t) - x);
                            Assert.IsTrue(e <= (hi - lo) / 14 + 1, "texel error " + e + " in a block of range " + (hi - lo));
                            worst = Math.Max(worst, e);
                        }
                    }
            Assert.IsTrue(worst > 0, "the blocks are lossy (the encoder did not copy the bytes)");
            // a flat block decodes exactly
            var flat = new byte[16];
            for (int i = 0; i < 16; i++) flat[i] = 77;
            var one = new byte[8];
            G0UnitData.EncodeBlock(flat, one, 0);
            for (int t = 0; t < 16; t++) Assert.AreEqual(77, G0UnitData.DecodeTexel(one, 0, t));
        }

        [TestMethod]
        public void TheVolumeUsesTheRangeAndTheLayerIsBounded()
        {
            byte[] v = G0UnitData.Volume();
            double sum = 0.0, ss = 0.0;
            foreach (byte b in v)
            {
                sum += b;
                ss += b * (double)b;
            }
            double mean = sum / v.Length, sd = Math.Sqrt(ss / v.Length - mean * mean);
            Assert.IsTrue(mean > 60 && mean < 200 && sd > 10, "mean " + mean + ", sd " + sd);
            float[] w, b2;
            G0UnitData.Layer(out w, out b2);
            Assert.AreEqual(256, w.Length, "16 x 16");
            Assert.AreEqual(16, b2.Length);
            foreach (float x in w) Assert.IsTrue(Math.Abs(x) <= 0.25f);
            // the compute's constants: 64 + 4 float4 = 1 088 B (G0-UNITCOST-TODO "cbuffer 1.1 KB")
            StringAssert.Contains(Compute(), "float4 _UcW[64];");
            StringAssert.Contains(Compute(), "float4 _UcB[4];");
        }

        [TestMethod]
        public void TheOccupancyIsThirtyPercentInBlobsAndU5MixesFetchesAndJumps()
        {
            int occupied;
            byte[] occ = G0UnitData.Occupancy(G0UnitData.OccupiedShare, out occupied);
            Assert.AreEqual(32 * 32 * 32, occ.Length);
            Assert.AreEqual((int)Math.Round(0.3 * 32768), occupied);
            Assert.AreEqual(0.3, G0UnitData.Share(occ), 1.0 / 32768.0);
            // blobs, not salt: most occupied cells have an occupied face neighbour (periodic)
            int withNeighbour = 0, n = G0UnitData.OccN;
            for (int z = 0; z < n; z++)
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        if (occ[x + n * (y + n * z)] == 0) continue;
                        bool any = occ[(x + 1) % n + n * (y + n * z)] > 0 || occ[(x + n - 1) % n + n * (y + n * z)] > 0
                                   || occ[x + n * ((y + 1) % n + n * z)] > 0 || occ[x + n * ((y + n - 1) % n + n * z)] > 0
                                   || occ[x + n * (y + n * ((z + 1) % n))] > 0 || occ[x + n * (y + n * ((z + n - 1) % n))] > 0;
                        if (any) withNeighbour++;
                    }
            Assert.IsTrue(withNeighbour > 0.9 * occupied, withNeighbour + " of " + occupied + " occupied cells touch another");
            foreach (G0UnitResolution r in G0UnitTable.Resolutions)
            {
                double share = G0UnitData.U5FetchShare(occ, r.Width, r.Height, 16);
                Console.WriteLine("U5 fetch share at " + r.Label + ": " + share);
                Assert.IsTrue(share > 0.2 && share < 0.98, r.Label + ": U5's steps mix fetches and jumps (" + share + ")");
            }
        }

        [TestMethod]
        public void TheM2CellIsBuiltInTheMenuAndItsCapsKeepItsPlannedSeconds()
        {
            List<S0Cell> cells = S0Cells.K1();
            int i = cells.FindIndex(c => c.Id == "menu.m2_kernels");
            Assert.IsTrue(i >= 0);
            S0Cell m2 = cells[i];
            Assert.AreEqual(S0CellKind.UnitKernels, m2.Kind);
            Assert.IsTrue(m2.Built);
            Assert.AreEqual("P10", m2.Owner);
            Assert.IsNull(m2.ViewId, "no view: the kernels touch no field");
            Assert.AreEqual(S0Purpose.Record, m2.Purpose);
            Assert.IsTrue(cells.FindIndex(c => c.Kind == S0CellKind.DummyCalibrate) < i && i < cells.FindIndex(c => c.Id == "scene.spacecenter"),
                "in the main menu after the calibration");
            // the caps bound the cell: the four windows' caps + 4 x 30 warm frames + the textures' set-up (a few s)
            Assert.AreEqual(120.0 * 1920 * 1080 / (1920 * 1080 + 1707 * 960 + 1280 * 720 + 853 * 480), G0UnitTable.CapSeconds(G0UnitTable.Resolutions[0]), 1e-9,
                "1920x1080 gets its pixel share of 120 s");
            Assert.AreEqual(G0UnitTable.MinCapSeconds, G0UnitTable.CapSeconds(G0UnitTable.Resolutions[3]), "853x480 at the floor");
            double bound = G0UnitTable.CapSecondsSum() + 20.0;
            Assert.IsTrue(bound <= m2.PlannedSeconds, "cap-derived " + bound + " s within the planned " + m2.PlannedSeconds + " s");
            Assert.AreEqual(150.0, m2.PlannedSeconds, "K1's sizing unchanged (D-P11-1: ~950 s < 1 005 s)");
        }
    }
}
