using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GPF-1 item 2 THE WEATHER CHAIN'S CPU TWINS (engine-free; the GPU parity is the player's field-chain-parity):
    //   1. the packed state of a record is what FieldI1Keyframe.FromBytes decodes from it (the field's inputs today): Cu amount, base and the
    //      pattern velocity bit for bit, the deck amount (Sc + St + Ns) exactly, the deck's weighted base / top within one half ulp;
    //   2. the bake twin keeps a uniform field uniform at every texel (interior, edge, gutter, corner) and blends linearly in time;
    //   3. the gutter halves with every level and one texture coordinate holds for every level.
    [TestClass]
    public class GpfChainTests
    {
        [TestMethod]
        public void ThePackedStateIsWhatTheReaderDecodes()
        {
            var raw = new byte[I1Layout.KeyframeBytes()];
            var rng = new Random(11);
            const int filled = 4000;
            for (int i = 0; i < filled; i++)
            {
                var r = new I1Record();
                for (int g = 0; g < I1Layout.Genera; g++)
                {
                    r.Amount[g] = rng.NextDouble() < 0.3 ? 0f : (float)rng.NextDouble() * 0.6f;
                    r.BaseM[g] = 100f + (float)rng.NextDouble() * 3000f;
                    r.TopM[g] = r.BaseM[g] + (float)rng.NextDouble() * 2000f;
                }
                r[I1Layout.HalfScalars[15]] = (float)(rng.NextDouble() * 40 - 20);
                r[I1Layout.HalfScalars[16]] = (float)(rng.NextDouble() * 40 - 20);
                r["precip_rate"] = (float)rng.NextDouble() * 5f;
                r["total_cover"] = (float)rng.NextDouble();
                I1Layout.Pack(r, raw, i * I1Layout.StrideBytes);
            }
            FieldI1Keyframe k = FieldI1Keyframe.FromBytes(raw, 600.0);
            var p = new uint[4 * filled];
            int deckUlpOver = 0;
            for (int i = 0; i < filled; i++)
            {
                FieldChainState.Pack(raw, i, p);
                Assert.AreEqual(k.CuAmount[i], FieldChainState.CuAmount(p, i), 0f, "Cu amount");
                Assert.AreEqual(k.CuBase[i], FieldChainState.CuBase(p, i), 0f, "Cu base");
                Assert.AreEqual(k.Up[i], FieldChainState.Up(p, i), 0f, "u_p");
                Assert.AreEqual(k.Vp[i], FieldChainState.Vp(p, i), 0f, "v_p");
                Assert.AreEqual(k.Total[i], FieldChainState.Total(p, i), 0f, "total cover");
                Assert.AreEqual(k.DeckAmount[i], FieldChainState.DeckAmount(p, i), 1e-6f, "deck amount (bytes summed)");
                // the reader keeps the weighted base in float; the packed state stores its half: one half ulp (<= 2 m below 4 096 m)
                float ulpBase = HalfUlp(k.DeckBase[i]), ulpTop = HalfUlp(k.DeckTop[i]);
                if (Math.Abs(k.DeckBase[i] - FieldChainState.DeckBase(p, i)) > ulpBase) deckUlpOver++;
                if (Math.Abs(k.DeckTop[i] - FieldChainState.DeckTop(p, i)) > ulpTop) deckUlpOver++;
            }
            Assert.AreEqual(0, deckUlpOver, "deck base / top within one half ulp of the reader's float");
        }

        private static float HalfUlp(float v)
        {
            float a = Math.Abs(v);
            if (a < 6.1e-5f) return 6e-8f;
            return (float)Math.Pow(2.0, Math.Floor(Math.Log(a, 2.0)) - 10.0);
        }

        // a packed n^2 cube with the same values everywhere
        private static uint[] Uniform(int n, float cu, float deck, float cuBase, float deckBase)
        {
            int c = 6 * n * n;
            var p = new uint[4 * c];
            uint x = (uint)I1Layout.UNorm8(cu) | ((uint)I1Layout.UNorm8(deck) << 8) | ((uint)I1Layout.UNorm8(0.5f) << 16);
            uint y = HalfPrecision.ToBits(cuBase) | ((uint)HalfPrecision.ToBits(deckBase) << 16);
            uint z = HalfPrecision.ToBits(deckBase + 500f);
            for (int t = 0; t < c; t++)
            {
                p[4 * t] = x;
                p[4 * t + 1] = y;
                p[4 * t + 2] = z;
                p[4 * t + 3] = 0u;
            }
            return p;
        }

        [TestMethod]
        public void TheBakeKeepsAUniformFieldUniformAndBlendsInTime()
        {
            const int n = 16;
            var a = new FieldChainBake.Fields(Uniform(n, 0.2f, 0.4f, 600f, 1200f), n);
            var b = new FieldChainBake.Fields(Uniform(n, 0.6f, 0.0f, 1000f, 1200f), n);
            var cover = new double[4];
            var height = new double[4];
            int size = FieldChainBake.Size(n);
            float cuA = 51 / 255f, cuB = 153 / 255f, deckA = 102 / 255f;
            for (int face = 0; face < 6; face++)
                foreach (int i in new[] { 0, 1, FieldChainBake.Gutter - 1, FieldChainBake.Gutter, size / 2, size - FieldChainBake.Gutter - 1, size - 1 })
                    foreach (int j in new[] { 0, FieldChainBake.Gutter, size / 2, size - 1 })
                    {
                        FieldChainBake.Texel(a, b, 0.25, 150.0, 450.0, 600000.0, n, face, i, j, cover, height);
                        double cu = 0.75 * cuA + 0.25 * cuB;
                        Assert.AreEqual(cu, cover[0], 1e-6, "Cu blended at (" + face + ", " + i + ", " + j + ")");
                        Assert.AreEqual(0.75 * deckA, cover[1], 1e-6, "deck blended");
                        Assert.AreEqual(cu * (0.75 * 600.0 + 0.25 * 1000.0), height[0], 1e-3, "premultiplied Cu base");
                        Assert.AreEqual(0.75 * deckA * 1200.0, height[1], 1e-3, "premultiplied deck base");
                    }
        }

        [TestMethod]
        public void OneTextureCoordinateHoldsForEveryLevel()
        {
            Assert.AreEqual(1, FieldChainBake.Gutter >> (FieldChainBake.Levels - 1), "a gutter texel at the coarsest level");
            foreach (int n in new[] { 256, 512 })
            {
                int size = FieldChainBake.Size(n);
                Assert.AreEqual(0, size % (1 << (FieldChainBake.Levels - 1)), "every level halves exactly");
                for (int k = 0; k < size; k += 7)
                {
                    double uv = FieldChainBake.Uv(n, FieldChainBake.Coordinate(n, k));
                    Assert.AreEqual(k + 0.5, uv * size, 1e-9, "level 0 texel centre");
                    for (int l = 1; l < FieldChainBake.Levels; l++)
                        Assert.AreEqual((k + 0.5) / (1 << l), uv * (size >> l), 1e-9, "level " + l + ": the box over level 0's texels");
                }
            }
        }

        // 4. D-GF-136: the lift top is read back from the reduction's structured buffer only (no texture readback: the player's D3D11 refused
        // the RG16F level, the format overloads log a ReadPixels error in the game), the kernel exists, and a failed read drops the bake
        // (no path swaps a front in unlifted)
        [TestMethod]
        public void TheLiftTopIsReadFromItsBufferAndAFailedReadDropsTheBake()
        {
            string root = RepoRoot.Root("src", "ReDefinition.csproj");
            string text = File.ReadAllText(Path.Combine(root, "src", "Atmospheres", "DensityField", "Chain", "FieldChainGpu.cs"));
            MatchCollection requests = Regex.Matches(text, @"AsyncGPUReadback\.Request\(([^;]*)\);");
            Assert.AreEqual(1, requests.Count, "one readback request");
            Assert.AreEqual("liftTopBuf, r => OnLiftTop(r, gen)", requests[0].Groups[1].Value, "only the lift top's buffer, read in its completion callback");
            Assert.IsFalse(Regex.IsMatch(text, @"\.done\b"), "no polled request (an AsyncGPUReadbackRequest's data live only in the frame it completes)");
            Assert.IsFalse(text.Contains("AsyncGPUReadbackRequest?"), "no request held for polling");
            Assert.IsTrue(Regex.IsMatch(text, @"if \(liftTopRead\.Error\)\s*\{[^}]*LiftReadbackFailures\+\+;[^}]*Reset\(\);[^}]*return false;"), "a failed read drops the bake");
            Assert.IsTrue(text.Contains("lifted[back] = Lifting;"), "a finished bake with a terrain chain is lifted");
            // JOINT2-CHECK F2: a failure that persists hands over to the chain-failure path (a throw caught by the host's RunChain), a read
            // that works resets the run of failures
            Assert.IsTrue(Regex.IsMatch(text, @"if \(LiftReadbackRun >= MaxLiftReadbackRun\)\s*throw new InvalidOperationException"), "the chain gives up after a run of failures");
            Assert.IsTrue(Regex.IsMatch(text, @"LiftReadbackRun = 0;\s*return Finish\(liftTopRead\.LiftMaxM"), "a read that works resets the run");
            Assert.IsTrue(FieldChainGpu.MaxLiftReadbackRun >= 2 && FieldChainGpu.MaxLiftReadbackRun <= 5, "a small number of failures in a row");
            string kernel = File.ReadAllText(Path.Combine(root, "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "ReDefinitionAtmospheresFieldChain.compute"));
            Assert.IsTrue(kernel.Contains("#pragma kernel ChainLiftTop"), "the reduction kernel");
        }

        // 5. D-GF-136 THE GENERATION RULE (LiftTopLatch): a callback of the outstanding request is taken; one of a request made before a
        // Clear (bake reset, chain disposed) or before a newer Start changes nothing; an error is held as an error with no values
        [TestMethod]
        public void OnlyTheOutstandingLiftTopRequestsCallbackIsTaken()
        {
            var l = new LiftTopLatch();
            Assert.IsFalse(l.Requested);
            int g1 = l.Start();
            Assert.IsTrue(l.IsCurrent(g1));
            Assert.IsFalse(l.Arrived, "nothing before the callback");
            Assert.IsTrue(l.Arrive(g1, false, 5996f, 2192f));
            Assert.IsTrue(l.Arrived && !l.Error);
            Assert.AreEqual(5996f, l.LiftMaxM);
            Assert.AreEqual(2192f, l.SpreadMaxM);
            // the result stays until taken, however many frames later Step looks (the defect: a poll in a later frame saw an error)
            Assert.IsTrue(l.Arrived);

            // a reset bake: its callback arrives after Clear and is ignored
            int g2 = l.Start();
            l.Clear();
            Assert.IsFalse(l.IsCurrent(g2));
            Assert.IsFalse(l.Arrive(g2, false, 1f, 1f));
            Assert.IsFalse(l.Arrived || l.Requested);

            // a newer request: the older one's late callback is ignored, the newer one's taken
            int g3 = l.Start();
            int g4 = l.Start();
            Assert.IsFalse(l.Arrive(g3, false, 7f, 7f));
            Assert.IsFalse(l.Arrived);
            Assert.IsTrue(l.Arrive(g4, true, 9f, 9f));
            Assert.IsTrue(l.Arrived && l.Error);
            Assert.AreEqual(0f, l.LiftMaxM, "no values with an error");
        }
    }
}
