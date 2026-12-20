using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // GF-BUGS-4 REBIND FIX (D-GF-53 open point): every texture upload of the start is cut into 64 KiB pieces (StagedUpload) that a divisible
    // StagedStart step runs as many per frame as fit the headroom. The pieces cover every texel of every level and slice exactly once, the
    // merged copies of any range stay rectangular and contiguous, and in the heavy views' headrooms (h 0.13 / 0.5 / 2 ms) no start frame goes
    // beyond h except a frame holding one allocation step (a render texture or buffer is one object, not split).
    [TestClass]
    public class GfRebindSplitStepsTests
    {
        private struct Tex
        {
            internal string Name;
            internal int W, H, D, Levels, TexelBytes;
            internal bool Volume;
        }

        // the start's textures (FieldHostRenderer.BindSteps, FieldChainBinding.StageTerrain) and two odd sizes
        private static IEnumerable<Tex> Textures()
        {
            yield return new Tex { Name = "foot", W = 2048, H = 2048, D = 1, Levels = 12, TexelBytes = 8 };
            yield return new Tex { Name = "mod", W = 1024, H = 1024, D = 1, Levels = 11, TexelBytes = 2 };
            yield return new Tex { Name = "billow", W = 128, H = 128, D = 128, Levels = 8, TexelBytes = 4, Volume = true };
            yield return new Tex { Name = "stbn", W = 64, H = 64, D = 32, Levels = 1, TexelBytes = 4, Volume = true };
            yield return new Tex { Name = "map", W = 1024, H = 1024, D = 1, Levels = 1, TexelBytes = 4 };
            yield return new Tex { Name = "ceiling", W = 512, H = 512, D = 1, Levels = 1, TexelBytes = 16 };
            int side = FieldChainBake.Size(512);
            yield return new Tex { Name = "terrain", W = side, H = side, D = 6, Levels = FieldChainBake.Levels, TexelBytes = 4 };
            yield return new Tex { Name = "odd volume", W = 300, H = 200, D = 5, Levels = 9, TexelBytes = 4, Volume = true };
            yield return new Tex { Name = "wide rows", W = 20000, H = 3, D = 2, Levels = 1, TexelBytes = 16 };
        }

        private static int Depth(Tex t, int k) { return t.Volume ? StagedUpload.Side(t.D, k) : t.D; }

        // marks a piece's texels in its level's hit array after checking its geometry against its Start / Texels
        private static void Mark(Tex t, StagedUpload.Piece q, int[][] hit, string what)
        {
            int w = StagedUpload.Side(t.W, q.Level), h = StagedUpload.Side(t.H, q.Level), d = Depth(t, q.Level);
            Assert.AreEqual(w, q.Width, what);
            Assert.AreEqual(h, q.Height, what);
            Assert.IsTrue(q.Elements >= 1 && q.Element >= 0 && q.Element + q.Elements <= d, what + " slices");
            Assert.IsTrue(q.Rows >= 1 && q.Y >= 0 && q.Y + q.Rows <= h, what + " rows");
            if (q.Elements > 1) Assert.IsTrue(q.Y == 0 && q.Rows == h, what + ": a stack holds whole slices");
            Assert.AreEqual((long)q.Element * w * h + (long)q.Y * w, q.Start, what + " start");
            Assert.AreEqual((long)q.Elements * q.Rows * w, q.Texels, what + " texels");
            for (long i = q.Start; i < q.Start + q.Texels; i++) hit[q.Level][i]++;
        }

        private static int[][] Hits(Tex t)
        {
            var hit = new int[t.Levels][];
            for (int k = 0; k < t.Levels; k++) hit[k] = new int[(long)StagedUpload.Side(t.W, k) * StagedUpload.Side(t.H, k) * Depth(t, k)];
            return hit;
        }

        private static void AssertOnce(int[][] hit, string what)
        {
            for (int k = 0; k < hit.Length; k++)
                for (int i = 0; i < hit[k].Length; i++)
                    if (hit[k][i] != 1) Assert.Fail(what + ": level " + k + " texel " + i + " written " + hit[k][i] + " times");
        }

        [TestMethod]
        public void ThePiecesCoverEveryTexelOnceWithinTheUnit()
        {
            foreach (Tex t in Textures())
            {
                List<StagedUpload.Piece> plan = StagedUpload.Plan(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes);
                int[][] hit = Hits(t);
                foreach (StagedUpload.Piece q in plan)
                {
                    Mark(t, q, hit, t.Name);
                    long bytes = q.Texels * t.TexelBytes;
                    // one row may exceed the unit only when a single row is larger than it
                    Assert.IsTrue(bytes <= StagedUpload.UnitBytes || (q.Rows == 1 && q.Elements == 1 && (long)q.Width * t.TexelBytes > StagedUpload.UnitBytes),
                        t.Name + " piece of " + bytes + " B");
                }
                AssertOnce(hit, t.Name);
                long total = FieldHostRenderer.LevelBytes(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes);
                Assert.AreEqual(total, StagedUpload.Bytes(plan, t.TexelBytes), t.Name + " bytes");
                Console.WriteLine(t.Name + ": " + (total / 1048576.0).ToString("0.00") + " MB in " + plan.Count + " pieces");
            }
        }

        // the scheduler hands a divisible step ranges of any length; each range's merged copies are rectangles of contiguous data and the
        // ranges together write every texel once
        [TestMethod]
        public void MergedCopiesOfAnyRangesCoverEveryTexelOnce()
        {
            var rnd = new Random(53);
            foreach (Tex t in Textures())
            {
                List<StagedUpload.Piece> plan = StagedUpload.Plan(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes);
                for (int round = 0; round < 3; round++)
                {
                    int[][] hit = Hits(t);
                    int first = 0, ops = 0;
                    while (first < plan.Count)
                    {
                        int count = Math.Min(plan.Count - first, round == 0 ? 1 : 1 + rnd.Next(round == 1 ? 8 : 64));
                        List<StagedUpload.Piece> merged = StagedUpload.Ops(plan, first, count);
                        long texels = 0;
                        foreach (StagedUpload.Piece op in merged)
                        {
                            Mark(t, op, hit, t.Name + " op");
                            texels += op.Texels;
                        }
                        long want = 0;
                        for (int i = first; i < first + count; i++) want += plan[i].Texels;
                        Assert.AreEqual(want, texels, t.Name + " range texels");
                        ops += merged.Count;
                        first += count;
                    }
                    AssertOnce(hit, t.Name + " round " + round);
                    if (round == 0) Assert.AreEqual(plan.Count, ops, "single pieces are single copies");
                }
            }
            // whole rows of one slice join; whole slices join into a stack
            List<StagedUpload.Piece> foot = StagedUpload.Plan(2048, 2048, 1, false, 1, 8);
            List<StagedUpload.Piece> one = StagedUpload.Ops(foot, 0, 5);
            Assert.AreEqual(1, one.Count);
            Assert.AreEqual(20, one[0].Rows);
            List<StagedUpload.Piece> billow = StagedUpload.Plan(128, 128, 128, true, 1, 4);
            Assert.AreEqual(128, billow.Count, "a level-0 slice is one 64 KiB piece");
            List<StagedUpload.Piece> stack = StagedUpload.Ops(billow, 3, 7);
            Assert.AreEqual(1, stack.Count);
            Assert.AreEqual(3, stack[0].Element);
            Assert.AreEqual(7, stack[0].Elements);
        }

        // ---------------------------------------------------------------- the scheduler with divisible steps

        private sealed class Model
        {
            internal readonly double[] Clock = new double[1];
            internal readonly StagedStart Start;
            internal readonly List<int[]> Ranges = new List<int[]>();
            internal int Pieces;
            // what ran in the frame (alloc, step, units)
            internal readonly List<string> Ran = new List<string>();

            internal Model()
            {
                Start = new StagedStart { NowMs = () => Clock[0] };
            }

            // an allocation step of mb (its run takes its estimate)
            internal readonly List<double> AllocMs = new List<double>();

            internal void AddAlloc(string name, double mb)
            {
                double ms = StagedStart.EstimateMs(mb);
                AllocMs.Add(ms);
                Start.Add("alloc." + name, () =>
                {
                    Clock[0] += ms;
                    Ran.Add("alloc");
                }, mb);
            }

            internal void AddStep(string name, double mb)
            {
                double ms = StagedStart.EstimateMs(mb);
                Start.Add(name, () =>
                {
                    Clock[0] += ms;
                    Ran.Add("step");
                }, mb);
            }

            // a texture: its allocation, its pieces (a divisible step; each run takes the estimate of its range), its bind
            internal void AddTexture(Tex t)
            {
                List<StagedUpload.Piece> plan = StagedUpload.Plan(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes);
                AddAlloc(t.Name, FieldHostRenderer.LevelBytes(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes) / 1048576.0);
                int offset = Pieces;
                Pieces += plan.Count;
                Start.AddUnits(t.Name + "_upload", plan.Count, StagedUpload.UnitMb, (a, c) =>
                {
                    Clock[0] += StagedStart.StepBaseMs + c * StagedUpload.UnitMb * StagedStart.MsPerMb;
                    Ranges.Add(new[] { offset + a, c });
                    Ran.Add("units");
                });
                AddStep(t.Name, 0.0);
            }
        }

        [TestMethod]
        public void HeavyViewHeadroomsHoldEveryStartFrameExceptLoneAllocations()
        {
            foreach (double h in new[] { 0.13, 0.5, 2.0 })
            {
                var m = new Model();
                m.AddStep("renderer.begin", 0.0);
                foreach (Tex t in Textures())
                    if (t.Name != "odd volume" && t.Name != "wide rows") m.AddTexture(t);
                m.AddAlloc("light_volume#0", 24.0);
                m.AddAlloc("light_volume#1", 24.0);
                m.AddStep("renderer.light", 0.0);
                // the generator's buffer tables in 64 KiB plain steps (RdfGridGpu.StageTable, RegimeI1Gpu latlon, rdf.arrival)
                for (int i = 0; i < 40; i++) m.AddStep("generator.rdf.water#" + i, StagedUpload.UnitMb);
                int frames = 0, overFrames = 0, loneAlloc = 0;
                double frameMax = 0.0;
                while (!m.Start.Done)
                {
                    m.Ran.Clear();
                    double spent = m.Start.RunFrame(h, null);
                    frames++;
                    if (spent > h + 1e-9)
                    {
                        // over h only as one lone allocation step
                        Assert.AreEqual(1, m.Ran.Count, "h " + h + ": a frame over h ran " + string.Join(",", m.Ran));
                        Assert.AreEqual("alloc", m.Ran[0], "h " + h + ": only an allocation may stand above h");
                        loneAlloc++;
                        overFrames++;
                    }
                    else frameMax = Math.Max(frameMax, spent);
                }
                // every piece ran once, in order
                int next = 0;
                foreach (int[] r in m.Ranges)
                {
                    Assert.AreEqual(next, r[0], "h " + h + ": the pieces run in order without gaps or repeats");
                    next += r[1];
                }
                Assert.AreEqual(m.Pieces, next);
                Assert.IsTrue(frameMax <= h + 1e-9);
                Console.WriteLine("h " + h.ToString("0.00") + " ms: " + frames + " start frames (" + m.Pieces + " pieces), frame max " + frameMax.ToString("0.000")
                                  + " ms besides " + loneAlloc + " lone allocation frames");
                int above = 0;
                foreach (double a in m.AllocMs)
                    if (a > h) above++;
                Assert.AreEqual(above, overFrames, "h " + h + ": exactly the allocations above h stand alone above it");
            }
        }

        [TestMethod]
        public void UnitsThatFitTakeTheBaseOnceAndStopAtTheEnd()
        {
            double u = StagedUpload.UnitMb * StagedStart.MsPerMb;
            Assert.AreEqual(1, StagedStart.UnitsThatFit(0.13, u, 1000), "one 64 KiB piece fits the lowest pose");
            Assert.AreEqual(7, StagedStart.UnitsThatFit(0.5, u, 1000));
            Assert.AreEqual(31, StagedStart.UnitsThatFit(2.0, u, 1000));
            Assert.AreEqual(5, StagedStart.UnitsThatFit(2.0, u, 5));
            Assert.AreEqual(0, StagedStart.UnitsThatFit(0.05, u, 5));
            Assert.AreEqual(5, StagedStart.UnitsThatFit(double.PositiveInfinity, u, 5));
            // a further start in the tick (firstAlways false) takes units only within the budget; the first start always one
            var clock = new double[1];
            var ranges = new List<int[]>();
            var s = new StagedStart { NowMs = () => clock[0] };
            s.AddUnits("u", 10, StagedUpload.UnitMb, (a, c) =>
            {
                clock[0] += StagedStart.StepBaseMs + c * u;
                ranges.Add(new[] { a, c });
            });
            Assert.AreEqual(0.0, s.RunFrame(0.1, null, false));
            Assert.AreEqual(0, ranges.Count);
            s.RunFrame(0.0, null);
            Assert.AreEqual(1, ranges[0][1], "the tick's first start moves on by one piece");
            s.RunFrame(0.5, null);
            Assert.AreEqual(7, ranges[1][1]);
            s.RunAll();
            Assert.AreEqual(2, ranges[2][1]);
            Assert.IsTrue(s.Done);
            Assert.AreEqual(1, s.Count, "a divisible step is one step");
        }
    }
}
