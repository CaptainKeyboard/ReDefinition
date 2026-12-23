using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.TimeBase;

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

            // the run cost of a divisible step's frame run (fixed + per unit; default the static estimate)
            internal double RunFixedMs = StagedStart.StepBaseMs, RunUnitMs = StagedUpload.UnitMb * StagedStart.MsPerMb;

            internal Model()
            {
                Start = new StagedStart { NowMs = () => Clock[0], Costs = new UploadCostModel() };
            }

            // L1: a session-cache hit - the target step finds the texture (its estimate stays the allocation's, its run ~0), the pieces are
            // skipped, the bind step binds it
            internal void AddCachedTexture(Tex t)
            {
                List<StagedUpload.Piece> plan = StagedUpload.Plan(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes);
                Start.Add("hit." + t.Name, () => Ran.Add("hit"), FieldHostRenderer.LevelBytes(t.W, t.H, t.D, t.Volume, t.Levels, t.TexelBytes) / 1048576.0);
                Start.AddUnits(t.Name + "_upload", plan.Count, StagedUpload.UnitMb, (a, c) => Assert.Fail("a cached texture's pieces ran"), () => true);
                AddStep(t.Name, 0.0);
            }

            // L1: a cached light volume (an allocation step's estimate, run ~0)
            internal void AddCachedAlloc(string name, double mb)
            {
                Start.Add("hit." + name, () => Ran.Add("hit"), mb);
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
                    Clock[0] += RunFixedMs + c * RunUnitMs;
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
            var s = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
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

        // ---------------------------------------------------------------- GF-BUGS-4 split check fixes

        // F1: two starts in one tick (the host's order terrain -> generator); the first stops inside a divisible step (Next stands still), so
        // the second is a FURTHER start and runs only within the budget left - before the fix it took its first step regardless
        [TestMethod]
        public void TwoStartsInOneTickTheSecondNeedsTheBudgetWhileTheFirstIsInsideAnUpload()
        {
            const double h = 0.13;
            var clock = new double[1];
            double u = StagedUpload.UnitMb * StagedStart.MsPerMb;
            var terrain = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
            terrain.AddUnits("chain.terrain_upload", 130, StagedUpload.UnitMb, (a, c) => clock[0] += StagedStart.StepBaseMs + c * u);
            var gen = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
            int genRan = 0;
            for (int i = 0; i < 5; i++)
                gen.Add("generator.rdf.water#" + i, () =>
                {
                    clock[0] += StagedStart.EstimateMs(StagedUpload.UnitMb);
                    genRan++;
                }, StagedUpload.UnitMb);
            int ticks = 0;
            while (!terrain.Done || !gen.Done)
            {
                bool ran = false;
                double budget = h;
                int nextBefore = terrain.Next;
                double a = StagedStart.RunInTick(terrain, budget, null, ref ran);
                budget = Math.Max(0.0, budget - a);
                if (!terrain.Done && a > 0.0)
                {
                    Assert.AreEqual(nextBefore, terrain.Next, "inside the upload Next stands still");
                    Assert.IsTrue(ran, "but the tick knows a start ran (Progress)");
                }
                int genBefore = genRan;
                double b = StagedStart.RunInTick(gen, budget, null, ref ran);
                Assert.IsTrue(a + b <= h + 1e-9, "tick " + ticks + ": " + a.ToString("0.000") + " + " + b.ToString("0.000") + " ms above h");
                if (a > 0.0) Assert.AreEqual(genBefore, genRan, "a further start's 0.11 ms step does not fit the 0.0175 ms left");
                ticks++;
                Assert.IsTrue(ticks < 1000);
            }
            Assert.AreEqual(5, genRan);
            Assert.AreEqual(130 + 5, ticks, "the generator moves on once the terrain upload is done");
            // the old judgement (Next) would have let the generator run in the first tick: Next did not move
            var probe = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
            probe.AddUnits("x", 3, StagedUpload.UnitMb, (a, c) => clock[0] += StagedStart.StepBaseMs + c * u);
            long p0 = probe.Progress;
            probe.RunFrame(h, null);
            Assert.AreEqual(0, probe.Next);
            Assert.AreEqual(p0 + 1, probe.Progress);
        }

        // F3: a divisible step whose units have nothing to do (one-step fallback or a cache hit) ends at once: no frames of no-op units, the
        // frame's run goes to the next step
        [TestMethod]
        public void ASkippedUploadEndsAtOnce()
        {
            var clock = new double[1];
            var s = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
            bool oneStep = false;
            var ran = new List<string>();
            s.Add("target", () =>
            {
                oneStep = true;
                ran.Add("target");
            });
            s.AddUnits("upload", 690, StagedUpload.UnitMb, (a, c) => Assert.Fail("no-op units ran"), () => oneStep);
            s.Add("bind", () =>
            {
                clock[0] += 0.05;
                ran.Add("bind");
            });
            s.RunFrame(0.13, null);
            CollectionAssert.AreEqual(new[] { "target", "bind" }, ran, "one frame: target, the skipped upload, the bind");
            Assert.IsTrue(s.Done);
            Assert.AreEqual(1, s.Frames);
            Assert.AreEqual(3, s.Progress);
            // a skip as the frame's first item keeps the frame's first run owed: the next step runs even without budget
            var t = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
            int bound = 0;
            t.AddUnits("upload", 10, StagedUpload.UnitMb, (a, c) => Assert.Fail(), () => true);
            t.Add("bind", () => bound++, 5.0);
            t.RunFrame(0.0, null);
            Assert.AreEqual(1, bound);
        }

        // F5: the upload runs' fixed and per-unit ms are learned from the measured runs (decaying least squares per group), within bounds
        [TestMethod]
        public void TheUploadCostIsLearnedFromMeasuredRunsWithinBounds()
        {
            double u0 = StagedUpload.UnitMb * StagedStart.MsPerMb;
            var m = new UploadCostModel();
            double f, u;
            m.Estimate("g", u0, out f, out u);
            Assert.AreEqual(StagedStart.StepBaseMs, f, 1e-12, "no runs: the static estimate");
            Assert.AreEqual(u0, u, 1e-12);
            // varied counts: fixed 0.2 ms (a native create per piece, F5's worry), 0.1 ms per unit (above the static 0.0625: R4 learns upward only)
            for (int i = 0; i < 60; i++)
            {
                int n = 1 + i % 7;
                m.Observe("g", u0, n, 0.2 + 0.1 * n);
            }
            m.Estimate("g", u0, out f, out u);
            Assert.AreEqual(0.1, u, 1e-6);
            Assert.AreEqual(0.2, f, 1e-6);
            Assert.AreEqual(0, StagedStart.UnitsThatFit(0.13, f, u, 100), "a run that costs more than h fits nowhere: only a start's owed first run takes one");
            // one count only (h 0.13: one piece per frame): the per-unit ms stays static, the fixed part takes the measured rest
            var one = new UploadCostModel();
            for (int i = 0; i < 20; i++) one.Observe("g", u0, 1, 0.3);
            one.Estimate("g", u0, out f, out u);
            Assert.AreEqual(u0, u, 1e-12);
            Assert.AreEqual(0.3, f + u, 1e-9, "the measured one-piece run");
            // bounds: per unit within [1, 4] x static (split check rev 2 R4: never below the static rate until k20b frame ms show it safe),
            // fixed within [0, 1] ms
            Assert.AreEqual(1.0, UploadCostModel.UnitFactorMin, "R4: the learned per-unit ms never goes below the static rate");
            var cheap = new UploadCostModel();
            for (int i = 0; i < 60; i++) cheap.Observe("g", u0, 1 + i % 9, 0.001 * (1 + i % 9));
            cheap.Estimate("g", u0, out f, out u);
            Assert.AreEqual(UploadCostModel.UnitFactorMin * u0, u, 1e-12);
            Assert.AreEqual(u0, u, 1e-12);
            Assert.AreEqual(0.0, f, 1e-12);
            var dear = new UploadCostModel();
            for (int i = 0; i < 200; i++) dear.Observe("g", u0, 1 + i % 9, 5.0 + 2.0 * (1 + i % 9));
            dear.Estimate("g", u0, out f, out u);
            Assert.AreEqual(UploadCostModel.UnitFactorMax * u0, u, 1e-12);
            Assert.IsTrue(f <= UploadCostModel.FixedMsMax + 1e-12);
            // one hitch (a 30 ms GC pause) moves the model by at most its clip (4 x the estimate) at weight ~1/50
            var calm = new UploadCostModel();
            for (int i = 0; i < 100; i++) calm.Observe("g", u0, 1 + i % 5, 0.05 + u0 * (1 + i % 5));
            double f0, uu0;
            calm.Estimate("g", u0, out f0, out uu0);
            calm.Observe("g", u0, 3, 30.0);
            calm.Estimate("g", u0, out f, out u);
            Assert.IsTrue(f + 3 * u < 1.2 * (f0 + 3 * uu0), "a hitch: " + (f + 3 * u).ToString("0.000") + " vs " + (f0 + 3 * uu0).ToString("0.000") + " ms");
            Assert.IsTrue(f < f0 + 0.1);
            // groups are separate
            Assert.AreEqual(0, calm.Runs("other"));
        }

        // split check rev 2 R5: RunAll (the player's binds, the capture replay) does not feed the cost model; framed runs do
        [TestMethod]
        public void RunAllDoesNotFeedTheCostModel()
        {
            var clock = new double[1];
            var costs = new UploadCostModel();
            var all = new StagedStart { NowMs = () => clock[0], Costs = costs };
            all.AddUnits("r5_upload#0", 700, StagedUpload.UnitMb, (a, c) => clock[0] += 0.01 * c);
            all.RunAll();
            Assert.IsTrue(all.Done);
            Assert.AreEqual(0, costs.Runs("r5_upload"), "RunAll observed nothing");
            var framed = new StagedStart { NowMs = () => clock[0], Costs = costs };
            framed.AddUnits("r5_upload#1", 3, StagedUpload.UnitMb, (a, c) => clock[0] += 0.1 * c);
            while (!framed.Done) framed.RunFrame(0.0, null);
            Assert.AreEqual(3, costs.Runs("r5_upload"), "each framed run observed once");
        }

        // F5 / L3 in the scheduler: runs cheaper or dearer than the static estimate are learned; once learned no run goes above h (except a
        // start's first run that alone costs more than h)
        [TestMethod]
        public void TheSchedulerFollowsTheLearnedCost()
        {
            Tex foot = Textures().First(t => t.Name == "foot");
            foreach (double h in new[] { 0.13, 0.5, 2.0 })
                foreach (double[] cost in new[] { new[] { 0.02, 0.02 }, new[] { 0.05, 0.0625 }, new[] { 0.09, 0.1 } })
                {
                    var m = new Model { RunFixedMs = cost[0], RunUnitMs = cost[1] };
                    m.AddTexture(foot);
                    int frames = 0, over = 0, learnedOver = 0;
                    while (!m.Start.Done)
                    {
                        m.Ran.Clear();
                        double spent = m.Start.RunFrame(h, null);
                        frames++;
                        if (spent > h + 1e-9)
                        {
                            over++;
                            bool single = m.Ranges.Count > 0 && m.Ranges[m.Ranges.Count - 1][1] == 1 && m.Ran.Count == 1;
                            bool alloc = m.Ran.Count == 1 && m.Ran[0] == "alloc";
                            // after the first MinRuns runs: only a lone allocation or a lone piece dearer than h stands above h
                            if (m.Start.Costs.Runs("foot_upload") > UploadCostModel.MinRuns + 1 && !alloc && !(single && cost[0] + cost[1] > h))
                                learnedOver++;
                        }
                    }
                    Console.WriteLine("h " + h.ToString("0.00") + ", run " + cost[0] + " + " + cost[1] + " ms/piece: " + frames + " frames (" + over + " above h)");
                    Assert.AreEqual(0, learnedOver, "h " + h + " cost " + cost[0] + "/" + cost[1] + ": frames above h after learning");
                }
        }

        // L1: the fingerprint keys the session cache: the same bake the same key; another parameter, another level count or other data
        // another key
        [TestMethod]
        public void TheFingerprintFollowsTheData()
        {
            var rnd = new Random(7);
            ushort[][] a = { new ushort[4 * 64 * 64], new ushort[4 * 32 * 32], new ushort[4] };
            foreach (ushort[] l in a)
                for (int i = 0; i < l.Length; i++) l[i] = (ushort)rnd.Next(65536);
            ushort[][] b = { (ushort[])a[0].Clone(), (ushort[])a[1].Clone(), (ushort[])a[2].Clone() };
            int n = StagedUpload.FingerprintSamples;
            long ka = StagedUpload.Fingerprint(a, n, 64, 3, 1.5);
            Assert.AreEqual(ka, StagedUpload.Fingerprint(b, n, 64, 3, 1.5), "equal data and parameters: equal key");
            Assert.AreNotEqual(ka, StagedUpload.Fingerprint(b, n, 64, 3, 1.25), "a bake parameter");
            Assert.AreNotEqual(ka, StagedUpload.Fingerprint(new[] { b[0], b[1] }, n, 64, 3, 1.5), "the level count");
            b[2][1] ^= 1;
            Assert.AreNotEqual(ka, StagedUpload.Fingerprint(b, n, 64, 3, 1.5), "a small level is read whole");
            b[2][1] ^= 1;
            // a re-bake with another seed changes every texel of level 0
            for (int i = 0; i < b[0].Length; i++) b[0][i] = (ushort)(b[0][i] * 31 + 7);
            Assert.AreNotEqual(ka, StagedUpload.Fingerprint(b, n, 64, 3, 1.5), "another bake");
            // the light volumes' key: no data, the size only
            Assert.AreEqual(StagedUpload.Fingerprint<byte>(null, 0, 128, 64, 4.0), StagedUpload.Fingerprint<byte>(null, 0, 128, 64, 4.0));
            Assert.AreNotEqual(StagedUpload.Fingerprint<byte>(null, 0, 128, 64, 4.0), StagedUpload.Fingerprint<byte>(null, 0, 128, 32, 4.0));
            // the cost: the session-cached textures' fingerprints read ~30 000 elements
            var foot = new ushort[12][];
            for (int k = 0; k < 12; k++) foot[k] = new ushort[4 * Math.Max(1, 2048 >> k) * Math.Max(1, 2048 >> k)];
            var w = System.Diagnostics.Stopwatch.StartNew();
            for (int r = 0; r < 10; r++) StagedUpload.Fingerprint(foot, n, 2048, 12);
            Console.WriteLine("footprint field fingerprint: " + (w.Elapsed.TotalMilliseconds / 10).ToString("0.000") + " ms");
        }

        // THE REBIND AFTER L1 + L3 (the report's numbers): the body-independent textures (STBN, footprint field, modulation, billow) and the
        // light volumes come from the session cache; the body-dependent ones (map, ceiling, terrain chain) and the generator's 64 KiB steps
        // (the split check's ~270 chunks) repeat. Rows per h: start frames before (no cache) and after, at the static estimate and at a
        // learned cheaper piece (L3: no native create per piece; 0.02 + 0.03 ms is an ASSUMED value - the k20b rows measure the real one).
        // The cache cases: none; ANOTHER BODY (a rebind always goes to another body, S0BodyBinding; the footprint field and its modulation are
        // baked from the body's sheet - DensityFieldSlice: SingleCellWidthM, OrganisedLengthM - so only the billow volume, the STBN and the
        // light volumes hit); SAME BAKES (all four body-independent-by-key textures hit: a body whose sheet gives the same bakes).
        [TestMethod]
        public void RebindFramesAfterTheSessionCache()
        {
            var cases = new[]
            {
                new KeyValuePair<string, HashSet<string>>("no cache", null),
                new KeyValuePair<string, HashSet<string>>("L1 another body", new HashSet<string> { "billow", "stbn" }),
                new KeyValuePair<string, HashSet<string>>("L1 same bakes", new HashSet<string> { "foot", "mod", "billow", "stbn" }),
            };
            foreach (double h in new[] { 0.13, 0.5, 2.0 })
            {
                var rows = new List<string>();
                foreach (KeyValuePair<string, HashSet<string>> cs in cases)
                    foreach (double[] cost in new[] { new[] { StagedStart.StepBaseMs, StagedUpload.UnitMb * StagedStart.MsPerMb }, new[] { 0.02, 0.03 } })
                    {
                        HashSet<string> cached = cs.Value;
                        bool cache = cached != null;
                        var m = new Model { RunFixedMs = cost[0], RunUnitMs = cost[1] };
                        m.AddStep("renderer.begin", 0.0);
                        foreach (Tex t in Textures())
                        {
                            if (t.Name == "odd volume" || t.Name == "wide rows") continue;
                            if (cache && cached.Contains(t.Name)) m.AddCachedTexture(t);
                            else m.AddTexture(t);
                        }
                        for (int i = 0; i < 2; i++)
                            if (cache) m.AddCachedAlloc("light_volume#" + i, 24.0);
                            else m.AddAlloc("light_volume#" + i, 24.0);
                        m.AddStep("renderer.light", 0.0);
                        for (int i = 0; i < 270; i++) m.AddStep("generator.chunk#" + i, StagedUpload.UnitMb);
                        int frames = 0;
                        double frameMax = 0.0;
                        while (!m.Start.Done)
                        {
                            m.Ran.Clear();
                            double spent = m.Start.RunFrame(h, null);
                            frames++;
                            if (!(m.Ran.Count == 1 && m.Ran[0] == "alloc")) frameMax = Math.Max(frameMax, spent);
                        }
                        Assert.IsTrue(frameMax <= h + 1e-9 || cost[0] + cost[1] > h, "h " + h + ": a frame of " + frameMax.ToString("0.000") + " ms");
                        rows.Add(cs.Key + ", run " + cost[0].ToString("0.00") + " + " + cost[1].ToString("0.0000") + " ms/piece: " + frames
                                 + " frames = " + (frames / 50.0).ToString("0.0") + " s at 50 fps");
                    }
                Console.WriteLine("h " + h.ToString("0.00") + " ms: " + string.Join(" | ", rows));
            }
        }
    }
}
