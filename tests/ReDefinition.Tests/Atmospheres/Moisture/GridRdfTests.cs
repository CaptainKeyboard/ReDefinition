using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.MoistureTests
{
    using ReDefinition.Atmospheres.Advection;

    // THE GRIDDED-SKELETON RDF IN PRODUCTION (D-RDF-1, D-RDF-3): rasters (area-mean w, fp16, 600 s, ring), the gridded trace (P19 physics
    // unchanged over the rasters + the analytic TC term), trajectory density 1/9 with the bilinear upsample, the in-time split. Twins: the
    // double reference (RdfTrace over RdfGridField) and the float twin of the GPU (RdfGridTraceFloat) over the SAME rasters. Bars:
    //   parity in COUNT FORM per quantity (D-RDF-3 b): share of texels with |float - double| > 0.01 <= 0.1 %, mean <= 0.001, max reported;
    //   purity: same seed and UT -> bitwise the same, in any request order; the split: bit-identical to the unsplit trace in any pattern;
    //   accuracy against the ANALYTIC double RDF (the test reference) with GRID-RDF-REPORT step 1's statistics; the bars are the measured
    //     values of this configuration (DENSITY-RDF-OUTPUT.txt, rows "C64 wmean 1/9 RH", 12-12) at their printed precision;
    //   the step criterion (P2-v4 4.1 / T2) on the gridded field: <= 0.25 texel on 10 000 arrivals per level, as P19's analytic test.
    [TestClass]
    public class GridRdfTests
    {
        // the GPU scene's key UTs (P19 / P20 / rdf-grid-gates): the C# parity prediction runs at the same UTs and texels
        internal static readonly double[] SceneUts = { 12445200.0, 10231800.0, 12362400.0 };
        private static readonly string[] Genus = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

        private static string F(double v, string fmt = "0.000") { return double.IsNaN(v) ? "-" : v.ToString(fmt, CultureInfo.InvariantCulture); }

        private static uint Bits(float f) { return BitConverter.ToUInt32(BitConverter.GetBytes(f), 0); }

        // ================================================================ halves, defines, lint

        [TestMethod]
        public void TheHalfConversionRoundsToNearestEven()
        {
            // every finite half survives the round trip
            for (int h = 0; h < 65536; h++)
            {
                if ((h & 0x7C00) == 0x7C00) continue;
                float f = RdfGrid.FromHalf((ushort)h);
                Assert.AreEqual(h, RdfGrid.ToHalf(f), "half " + h.ToString("X4"));
            }
            // random floats: the nearest half, ties to the even mantissa
            var rng = new Random(16);
            for (int i = 0; i < 200000; i++)
            {
                float f = (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Pow(2.0, rng.NextDouble() * 40.0 - 26.0));
                ushort h = RdfGrid.ToHalf(f);
                double v = RdfGrid.FromHalf(h);
                double up = RdfGrid.FromHalf((ushort)(h + 1)), dn = h % 0x8000 == 0 ? v : RdfGrid.FromHalf((ushort)(h - 1));
                double e = Math.Abs(f - v);
                if (Math.Abs(f) < 65504.0)
                {
                    Assert.IsTrue(e <= Math.Abs(f - up) + 1e-30 && e <= Math.Abs(f - dn) + 1e-30, "nearest half of " + f.ToString("R", CultureInfo.InvariantCulture));
                    if (e == Math.Abs(f - up) && e > 0) Assert.AreEqual(0, h & 1, "tie to even");
                }
            }
            // the scales hold the ranges: w x 1000 (mm/s), |zeta| x 1e4
            Assert.AreEqual(0.0012f, RdfGrid.FromHalf(RdfGrid.ToHalf(0.0012f * RdfGrid.ScaleW)) * RdfGrid.InvScaleW, 1e-6f);
            Assert.AreEqual(4e-5f, RdfGrid.FromHalf(RdfGrid.ToHalf(4e-5f * RdfGrid.ScaleZeta)) * RdfGrid.InvScaleZeta, 1e-8f);
        }

        private static string Shader(string file)
        {
            return File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", file));
        }

        private static double Define(string text, string name)
        {
            Match m = Regex.Match(text, @"#define\s+" + name + @"\s+(-?[0-9.]+)\s*$", RegexOptions.Multiline);
            Assert.IsTrue(m.Success, name + " missing");
            return double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        [TestMethod]
        public void TheGridShaderDefinesEqualTheCpuConstants()
        {
            string g = Shader("ReDefinitionAtmospheresRdfGrid.compute");
            Assert.AreEqual(RdfGrid.RasterN, Define(g, "RDF_GridRasterN"));
            Assert.AreEqual(RdfGrid.SubPoints, Define(g, "RDF_GridSubPoints"));
            Assert.AreEqual(RdfGrid.NodeN, Define(g, "RDF_GridNodeN"));
            Assert.AreEqual(RdfGridRaster.TcFloat4, Define(g, "RDF_GridTcFloat4"));
            Assert.AreEqual(RdfGridGpu.StateFloat4, Define(g, "RDF_GridStateFloat4"));
            Assert.AreEqual(RdfGridTraceFloat.PhaseDone, Define(g, "RDF_GridPhaseDone"));
            Assert.AreEqual(RdfGridTraceFloat.Guard, Define(g, "RDF_GridGuard"));
            // G6: the raster lattice is the body's (the kernel's _GridSpacing from RdfGridLayout), no compile-time spacing
            Assert.IsFalse(g.Contains("#define GR_SPACING") || g.Contains("#define GR_INV_SPACING"), "no fixed 600 s raster lattice in the kernel");
            Assert.IsTrue(g.Contains("_GridSpacing"));
            Assert.AreEqual(Bits(RdfGrid.LocateScale(RdfGrid.RasterN)), Bits((float)Define(g, "GR_LOCATE_SCALE")), "2 n / pi as the same float");
            Assert.AreEqual(Bits(RdfGrid.LocateOffset(RdfGrid.RasterN)), Bits((float)Define(g, "GR_LOCATE_OFFSET")));
            Assert.AreEqual(Bits(RdfGrid.ScaleW), Bits((float)Define(g, "GR_SCALE_W")));
            Assert.AreEqual(Bits(RdfGrid.ScaleZeta), Bits((float)Define(g, "GR_SCALE_ZETA")));
            Assert.AreEqual(Bits(RdfGrid.InvScaleW), Bits((float)Define(g, "GR_INV_SCALE_W")));
            Assert.AreEqual(Bits(RdfGrid.InvScaleZeta), Bits((float)Define(g, "GR_INV_SCALE_ZETA")));
            Assert.AreEqual(RdfPackLayout.TcCap * RdfPackLayout.TcStride + 1, RdfGridRaster.TcFloat4);
            // the production path is the gridded kernel; the analytic GPU kernel is gone (D-GF-38)
            Assert.IsFalse(File.Exists(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders",
                "ReDefinitionAtmospheresRdf.compute")));
            foreach (string file in new[] { "RdfTraceCommon.cginc", "ReDefinitionAtmospheresRdfGrid.compute" })
            {
                string code = Regex.Replace(Regex.Replace(Shader(file), @"/\*.*?\*/", " ", RegexOptions.Singleline), @"//[^\n]*", " ");
                Assert.AreEqual(0, Regex.Matches(code, @"\b(asin|acos|atan|atan2)\s*\(").Count, file + ": a bare arc intrinsic");
                Assert.IsTrue(Regex.Matches(code, @"\bRdfAtan2\s*\(").Count >= 2, file + ": the arcs go through RdfAtan2");
            }
        }

        // ================================================================ the ring and the sequence (engine-free)

        private static TimeRecord Time(double ut, RateClass c, CutReason cut = CutReason.None)
        {
            return new TimeRecord { WeatherUt = ut, RateClass = c, PrefetchClass = c, Cut = cut };
        }

        // drives RdfKeyframePlan (one slice) + RdfGridSequencer as RdfGridGpu does, with every pack ready and every trace read at once;
        // returns the new rasters (pack uploads) per completed keyframe UT
        private static Dictionary<double, int> Drive(RdfKeyframePlan plan, RdfGridSequencer seq, double ut, RateClass c, int frames, List<RdfGridStepKind> kinds = null)
        {
            var uploads = new Dictionary<double, int>();
            int current = 0;
            for (int f = 0; f < frames; f++)
            {
                RdfSliceWork w = plan.Update(Time(ut, c));
                if (!w.Any) break;
                seq.Begin(w.KeyUt, w.Buffer);
                RdfGridStep s = seq.Next(i => true);
                if (kinds != null && (kinds.Count == 0 || kinds[kinds.Count - 1] != s.Kind)) kinds.Add(s.Kind);
                if (s.Kind == RdfGridStepKind.Raster && s.UploadPack) current++;
                seq.Dispatched(s);
                if (s.Kind == RdfGridStepKind.Trace) seq.Observed(RdfGrid.Trajectories);
                if (seq.Complete)
                {
                    plan.Completed(w);
                    uploads[w.KeyUt] = current;
                    current = 0;
                }
            }
            return uploads;
        }

        [TestMethod]
        public void TheRingHoldsTheWindowAndTwoToTheNNewRastersPerClassNKeyframe()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            int per = RdfGrid.RastersPerKeyframe(sch);
            Assert.AreEqual((int)Math.Ceiling(sch.Window / 600.0) + 1, per);
            Assert.AreEqual(per + 2 * 8 + RdfGrid.RingMargin, RdfGrid.RingSize(sch), "the window + (Held - 1) x 2^3 + the G6 margin (137 on Kerbin)");
            Console.WriteLine("schedule window " + sch.Window + " s: " + per + " rasters per keyframe, ring " + RdfGrid.RingSize(sch) + " rasters, "
                              + F(RdfGrid.RingSize(sch) * (double)RdfGrid.RasterHalves * 2.0 / 1048576.0, "0.0") + " MB fp16");
            for (int n = 0; n < 4; n++)
            {
                var plan = new RdfKeyframePlan(WeatherLattice.Reference, 1, 1);
                var seq = new RdfGridSequencer(sch);
                double dk = 600.0 * (1 << n);
                double ut = 1e9 + 0.25 * dk;
                // cold start: the three held keyframes
                Dictionary<double, int> cold = Drive(plan, seq, ut, (RateClass)n, 100000);
                Assert.AreEqual(3, cold.Count);
                Assert.AreEqual(per + 2 * (1 << n), cold.Values.Sum(), "cold start: the union of the three windows");
                // steady state: every next keyframe needs exactly 2^n new rasters
                for (int step = 1; step <= 6; step++)
                {
                    Dictionary<double, int> next = Drive(plan, seq, ut + step * dk, (RateClass)n, 100000);
                    Assert.AreEqual(1, next.Count, "one new keyframe per class step");
                    Assert.AreEqual(1 << n, next.Values.Single(), "class R" + n + ": 2^n new rasters per keyframe");
                }
            }
            // a class change keeps the rasters a new keyframe shares (R3 -> R0 -> R2), nothing outside the ring's span is needed
            {
                var plan = new RdfKeyframePlan(WeatherLattice.Reference, 1, 1);
                var seq = new RdfGridSequencer(sch);
                double ut = 2e9;
                Drive(plan, seq, ut, RateClass.R3, 100000);
                Dictionary<double, int> r0 = Drive(plan, seq, ut, RateClass.R0, 100000);
                Assert.IsTrue(r0.Values.Sum() <= 3, "R0 after R3: the 600 s keyframes inside R3's span reuse its rasters");
                Drive(plan, seq, ut + 2400.0, RateClass.R2, 100000);
            }
        }

        // GPF-1-ITEM1-CHECK F1 / F3: a trace step's estimate counts only the entries below the round's active upper bound (no-op slices ~0),
        // and the slice size is latched per round (a TraceSlice changed mid-round neither skips nor doubles entries)
        [TestMethod]
        public void TheTraceSliceIsLatchedPerRoundAndItsEstimateCountsLiveEntries()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var seq = new RdfGridSequencer(sch, 1, 2, 400000, 32);
            seq.Begin(3e8, 0);
            RdfGridStep s;
            do
            {
                s = seq.Next(i => true);
                seq.Dispatched(s);
            } while (s.Kind != RdfGridStepKind.Trace);
            int t3 = RdfGrid.Trajectories, sl = RdfGridSequencer.DefaultTraceSlice;
            Assert.AreEqual(0, s.First);
            Assert.AreEqual(sl, s.Count);
            Assert.AreEqual(sl * 4.0 * RdfGridSequencer.TraceMsPerEntryIteration, seq.EstimateMs(s), 1e-12, "a full slice x 4 iterations");
            // mid-round change: the round keeps its latched size
            seq.TraceSlice = 1000;
            var covered = new List<int> { s.First };
            for (int k = 0; k < 20; k++)
            {
                s = seq.Next(i => true);
                Assert.AreEqual(sl, s.Count, "latched slice size");
                covered.Add(s.First);
                double est = seq.EstimateMs(s);
                int live = Math.Max(0, Math.Min(s.Count, t3 - s.First));
                Assert.AreEqual(live * (double)s.Budget * RdfGridSequencer.TraceMsPerEntryIteration, est, 1e-12, "live entries only");
                seq.Dispatched(s);
                if (s.RoundEnd) break;
            }
            CollectionAssert.AreEqual(Enumerable.Range(0, (t3 + sl - 1) / sl).Select(k => k * sl).ToArray(), covered.ToArray(), "every entry once");
            // the next round takes the new size
            s = seq.Next(i => true);
            Assert.AreEqual(1000, s.Count);
        }

        [TestMethod]
        public void TheKeyframeSequenceIsRastersInitTraceUpsample()
        {
            RdfSchedule sch = RdfSchedule.GridL0(P19RdfTests.Kerbin().Body.St);
            var seq = new RdfGridSequencer(sch, 1, 2, 1000000, 15);
            // D-GF-97: the players' path (no pot) cuts a raster into the fewest equal steps within the dispatch bar
            int per = RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity);
            Assert.IsTrue(per >= 1);
            double key = 3e8;
            seq.Begin(key, 0);
            // a missing pack: wait, nothing dispatched
            RdfGridStep s = seq.Next(i => false);
            Assert.AreEqual(RdfGridStepKind.WaitPack, s.Kind);
            Assert.AreEqual(WeatherLattice.Reference.KeyIndex(key), s.RasterIndex);
            var kinds = new List<RdfGridStepKind>();
            int rasterSteps = 0, traceSteps = 0, rounds = 0, slicesInRound = 0;
            var budgets = new List<int>();
            var roundSlices = new List<int>();
            int t3 = RdfGrid.Trajectories, sl = RdfGridSequencer.DefaultTraceSlice;
            for (int f = 0; f < 100000 && !seq.Complete; f++)
            {
                s = seq.Next(i => true);
                if (kinds.Count == 0 || kinds[kinds.Count - 1] != s.Kind) kinds.Add(s.Kind);
                if (s.Kind == RdfGridStepKind.Raster)
                {
                    rasterSteps++;
                    Assert.AreEqual(rasterSteps % per == 1 % per, s.UploadPack, "the pack is uploaded before a raster's first slice only");
                    Assert.IsTrue(seq.EstimateMs(s) <= RdfGridSequencer.DispatchBarMs + 1e-12, "every raster step within the dispatch bar");
                }
                seq.Dispatched(s);
                if (s.Kind == RdfGridStepKind.Trace)
                {
                    traceSteps++;
                    budgets.Add(s.Budget);
                    // GPF-1 item 1 (D-GF-33): slice k of a round covers list entries [k x TraceSlice, (k + 1) x TraceSlice)
                    Assert.AreEqual(slicesInRound * sl, s.First, "slice " + slicesInRound + " of round " + rounds);
                    Assert.AreEqual(sl, s.Count);
                    slicesInRound++;
                    if (s.RoundEnd)
                    {
                        roundSlices.Add(slicesInRound);
                        slicesInRound = 0;
                        rounds++;
                        // the asynchronous read: a third finished after each round
                        seq.Observed(Math.Min(t3, rounds * t3 / 3));
                        seq.Observed(5); // an older (lower) read changes nothing
                    }
                }
            }
            Assert.IsTrue(seq.Complete);
            CollectionAssert.AreEqual(new[] { RdfGridStepKind.Raster, RdfGridStepKind.Init, RdfGridStepKind.Trace, RdfGridStepKind.Upsample }, kinds.ToArray());
            Assert.AreEqual(per * RdfGrid.RastersPerKeyframe(sch), rasterSteps);
            // the rounds' slices cover the active upper bound: ceil(active / TraceSlice) with a third finished per round
            CollectionAssert.AreEqual(new[] { (t3 + sl - 1) / sl, (t3 - t3 / 3 + sl - 1) / sl, (t3 - 2 * t3 / 3 + sl - 1) / sl }, roundSlices.ToArray());
            Assert.AreEqual(roundSlices.Sum(), traceSteps);
            // budget = clamp(iteration budget / min(active, TraceSlice), 1, 15): 1e6 / 100 000 = 10 in every full round
            foreach (int b in budgets) Assert.AreEqual(Math.Max(1, Math.Min(15, 1000000 / sl)), b, "budget per trajectory and slice");
            // a slice larger than the list: one dispatch per round over the whole list (the pre-GPF-1 pattern), budget 1e6 / active
            var whole = new RdfGridSequencer(sch, 1, 2, 1000000, 15) { TraceSlice = int.MaxValue / 2 };
            whole.Begin(key, 0);
            var wholeBudgets = new List<int>();
            for (int f = 0; f < 100000 && !whole.Complete; f++)
            {
                RdfGridStep w = whole.Next(i => true);
                whole.Dispatched(w);
                if (w.Kind != RdfGridStepKind.Trace) continue;
                Assert.IsTrue(w.RoundEnd, "one slice per round");
                Assert.AreEqual(0, w.First);
                wholeBudgets.Add(w.Budget);
                whole.Observed(Math.Min(t3, wholeBudgets.Count * t3 / 3));
            }
            CollectionAssert.AreEqual(new[] { Math.Max(1, Math.Min(15, 1000000 / t3)), Math.Max(1, Math.Min(15, 1000000 / (t3 - t3 / 3))),
                Math.Max(1, Math.Min(15, 1000000 / (t3 - 2 * t3 / 3))) }, wholeBudgets.ToArray());
            // the slices cover every item once
            int total = 0;
            for (int k = 0; k < 4; k++)
            {
                int first, len;
                RdfGridSequencer.SliceRange(3 * RdfGrid.RasterTexels, 4, k, out first, out len);
                Assert.AreEqual(total, first);
                total += len;
            }
            Assert.AreEqual(3 * RdfGrid.RasterTexels, total);
            // the next keyframe: only the new raster, the rest of the window is in the ring
            seq.Begin(key + 600.0, 1);
            int uploads = 0;
            for (int f = 0; f < 100000 && !seq.Complete; f++)
            {
                s = seq.Next(i => true);
                if (s.Kind == RdfGridStepKind.Raster && s.UploadPack) uploads++;
                seq.Dispatched(s);
                if (s.Kind == RdfGridStepKind.Trace) seq.Observed(RdfGrid.Trajectories);
            }
            Assert.AreEqual(1, uploads);
            // an interrupted raster whose pack left the staging slot restarts from slice 0 with a new upload
            seq.Begin(key + 1200.0, 2);
            s = seq.Next(i => true);
            seq.Dispatched(s);
            seq.Begin(key + 6000.0, 0);
            s = seq.Next(i => true);
            Assert.IsTrue(s.UploadPack);
            seq.Dispatched(s);
            seq.Begin(key + 1200.0, 2);
            s = seq.Next(i => true);
            Assert.IsTrue(s.UploadPack && s.First == 0, "restarted with its pack");
            // a cut drops the ring
            seq.Reset();
            Assert.IsFalse(seq.Ring.Ready(WeatherLattice.Reference.KeyIndex(key)));
        }

        // ================================================================ rasters

        [TestMethod]
        public void TheRasterHoldsTheAreaMeanOfWAndTheCentreWind()
        {
            Skeleton s = P19RdfTests.Kerbin();
            long index = WeatherLattice.Reference.KeyIndex(SceneUts[0]);
            SkeletonSnapshot snap = s.At(index * WeatherLattice.Reference.KeyframeSeconds);
            RdfGridRaster r = RdfGridRaster.Build(s, snap, index);
            Assert.IsFalse(r.Overflow);
            SkeletonSnapshot noTc = RdfGridRaster.WithoutTcs(snap);
            var o = new SkeletonSample();
            var rng = new Random(3);
            int differ = 0, n = 0;
            for (int i = 0; i < 400; i++)
            {
                int face = rng.Next(6), row = rng.Next(-1, RdfGrid.RasterN + 1), col = rng.Next(-1, RdfGrid.RasterN + 1), m = rng.Next(3);
                double sum = 0.0, we = 0, wn = 0, wc = 0;
                Vec3d pc = new Vec3d();
                for (int a = 0; a < 3; a++)
                for (int b = 0; b < 3; b++)
                {
                    Vec3d p = RdfGrid.CubeDir(face, RdfGrid.RasterN, col + RdfGridRaster.SubOffset(a), row + RdfGridRaster.SubOffset(b));
                    double lat, lon, e, nn, w;
                    RdfGrid.LatLonOf(p, out lat, out lon);
                    s.Sample(noTc, lat, lon, o);
                    SkeletonRdfField.LevelValues(o, m, out e, out nn, out w);
                    sum += w;
                    if (a == 1 && b == 1)
                    {
                        we = e;
                        wn = nn;
                        wc = w;
                        pc = p;
                    }
                }
                int bb = RdfGridRaster.Base(m, face, row, col);
                Assert.AreEqual(RdfGrid.ToHalf((float)(sum / 9.0) * RdfGrid.ScaleW), r.Halves[bb + 2], "w is the plain mean of the 9 sub-points");
                Vec3d v = Sphere.Tangent(pc, we, wn);
                Assert.AreEqual(RdfGrid.ToHalf((float)Vec3d.Dot(v, RdfGrid.FE1[face])), r.Halves[bb], "wind E1 at the centre");
                Assert.AreEqual(RdfGrid.ToHalf((float)Vec3d.Dot(v, RdfGrid.FE2[face])), r.Halves[bb + 1], "wind E2 at the centre");
                if (RdfGrid.ToHalf((float)wc * RdfGrid.ScaleW) != r.Halves[bb + 2]) differ++;
                n++;
            }
            Console.WriteLine("area-mean w differs from the centre point value in " + differ + " of " + n + " texels");
            Assert.IsTrue(differ > n / 4, "the raster's w is an area mean, not the point value");
            // the TC records ride along (count in float 0), the raster itself holds no TC
            Assert.AreEqual(snap.Systems.Count(y => y.Kind == SystemKind.TropicalCyclone), (int)r.TcPack[0]);
            Assert.AreEqual(r.Tcs.Length, (int)r.TcPack[0]);
        }

        // one key's rasters, shared by the split and purity tests of this class (built once)
        private static RdfGridRasterCache sharedCache;
        private static readonly object SharedGate = new object();

        private static RdfGridRasterCache Shared()
        {
            lock (SharedGate) return sharedCache ?? (sharedCache = new RdfGridRasterCache(P19RdfTests.Kerbin()));
        }

        // ================================================================ the in-time split and purity

        [TestMethod]
        public void TheSplitTraceIsBitIdenticalToTheUnsplitTraceInAnySplitPattern()
        {
            Skeleton s = P19RdfTests.Kerbin();
            var cpu = new RdfGridCpu(s, SceneUts[0], Shared().Get);
            var rng = new Random(88);
            int[] nodes = Enumerable.Range(0, 300).Select(i => rng.Next(RdfGrid.NodeCount)).ToArray();
            long iterations = 0;
            int maxIter = 0, differ = 0;
            var lockObj = new object();
            Parallel.For(0, nodes.Length, i =>
            {
                var r = new Random(1000 + i);
                for (int m = 0; m < 3; m++)
                {
                    float la, lo;
                    cpu.Arrival(nodes[i], out la, out lo);
                    float whole = cpu.Float.Trace(la, lo, m);
                    // patterns: 1 iteration per dispatch; random 1..9; 64; a state copied between "dispatches" (the GPU buffer round trip)
                    foreach (int pattern in new[] { 0, 1, 2, 3 })
                    {
                        RdfGridTraceFloat.State st;
                        cpu.Float.Init(out st, la, lo, m);
                        int calls = 0;
                        while (true)
                        {
                            int budget = pattern == 0 ? 1 : (pattern == 1 ? r.Next(1, 10) : (pattern == 2 ? 64 : r.Next(1, 300)));
                            RdfGridTraceFloat.State copy = st;
                            bool done = cpu.Float.Advance(ref copy, m, budget);
                            st = copy;
                            calls++;
                            if (done) break;
                            Assert.IsTrue(calls < 100000);
                        }
                        lock (lockObj)
                        {
                            if (Bits(st.Rh) != Bits(whole)) differ++;
                            if (pattern == 0)
                            {
                                iterations += st.Iter;
                                maxIter = Math.Max(maxIter, st.Iter);
                            }
                        }
                    }
                }
            });
            Console.WriteLine("split vs unsplit over " + nodes.Length + " nodes x 3 levels x 4 patterns: " + differ + " differ bitwise; iterations per trajectory mean "
                              + F(iterations / (3.0 * nodes.Length), "0.0") + ", max " + maxIter);
            Assert.AreEqual(0, differ, "the split trace is bit-identical in every pattern");
            Assert.IsTrue(iterations / (3.0 * nodes.Length) > 150, "the trajectories did span many dispatches");
        }

        [TestMethod]
        public void TheGriddedRdfIsPureInAnyRequestOrder()
        {
            Skeleton s = P19RdfTests.Kerbin();
            long key = WeatherLattice.Reference.KeyIndex(SceneUts[0]);
            // rasters: two caches, built forward one by one and backward in parallel
            var a = new RdfGridRasterCache(s);
            var b = new RdfGridRasterCache(s);
            long[] idx = Enumerable.Range(0, 10).Select(k => key - 11 * k).ToArray();
            foreach (long i in idx) a.Get(i);
            Parallel.ForEach(idx.Reverse(), i => b.Get(i));
            int rasterDiffer = 0;
            foreach (long i in idx)
            {
                RdfGridRaster x = a.Get(i), y = b.Get(i);
                for (int h = 0; h < x.Halves.Length; h++) if (x.Halves[h] != y.Halves[h]) rasterDiffer++;
                for (int t = 0; t < x.TcPack.Length; t++) if (Bits(x.TcPack[t]) != Bits(y.TcPack[t])) rasterDiffer++;
            }
            Assert.AreEqual(0, rasterDiffer, "a raster is a pure function of its snapshot");
            // the trace: two CPU keyframes over the shared rasters, texels asked in opposite orders and threads, levels reversed
            var c1 = new RdfGridCpu(s, SceneUts[0], Shared().Get);
            var c2 = new RdfGridCpu(s, SceneUts[0], Shared().Get);
            var rng = new Random(41);
            int[] texels = Enumerable.Range(0, 300).Select(i => rng.Next(L0Cube.Count)).ToArray();
            var d1 = new double[texels.Length * 3];
            var f1 = new float[texels.Length * 3];
            for (int i = 0; i < texels.Length; i++)
                for (int m = 0; m < 3; m++)
                {
                    d1[3 * i + m] = c1.TexelDouble(texels[i], m);
                    f1[3 * i + m] = c1.TexelFloat(texels[i], m);
                }
            var d2 = new double[texels.Length * 3];
            var f2 = new float[texels.Length * 3];
            Parallel.For(0, texels.Length, j =>
            {
                int i = texels.Length - 1 - j;
                for (int m = 2; m >= 0; m--)
                {
                    f2[3 * i + m] = c2.TexelFloat(texels[i], m);
                    d2[3 * i + m] = c2.TexelDouble(texels[i], m);
                }
            });
            int differ = 0;
            for (int k = 0; k < d1.Length; k++)
            {
                if (BitConverter.DoubleToInt64Bits(d1[k]) != BitConverter.DoubleToInt64Bits(d2[k])) differ++;
                if (Bits(f1[k]) != Bits(f2[k])) differ++;
            }
            Console.WriteLine("purity: " + idx.Length + " rasters built twice (0 halves differ); " + texels.Length + " texels x 3 levels in two orders: " + differ
                              + " values differ bitwise; nodes traced " + c1.NodesTracedDouble);
            Assert.AreEqual(0, differ, "same seed and UT give bitwise the same result in any request order");
        }

        // ================================================================ parity in count form (the float twin predicts the GPU)

        private static void Diagnose(Skeleton s, SkeletonSnapshot snap, double lat, double lon, double r0, double r1, double r2, double lv, SkeletonSample sc,
            double[] into)
        {
            var rec = new I1Record();
            RegimeTexel.Diagnose(s, snap, lat, lon, Clamp01(r0), Clamp01(r1), Clamp01(r2), sc, rec, lv);
            for (int g = 0; g < 10; g++) into[g] = rec.Amount[g];
            into[10] = rec["total_cover"];
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        [TestMethod]
        public void TheFloatTwinMeetsTheCountFormParityBar()
        {
            Skeleton s = P19RdfTests.Kerbin();
            double lv = CoverUnion.DecorrelationLengthM(s.Body.Sheet);
            // the scene's texels: seed 20 over grid L0, the same for every key (rdf-grid-gates; formerly also the removed p20-amount-parity)
            var rng = new Random(20);
            int[] texels = Enumerable.Range(0, 4096).Select(i => rng.Next(L0Cube.Count)).ToArray();
            // quantities: RH low / mid / high, the ten genera, total cover
            var d = new List<double>[14];
            for (int q = 0; q < 14; q++) d[q] = new List<double>();
            var nodeD = new List<double>();
            foreach (double ut in SceneUts)
            {
                var cache = new RdfGridRasterCache(s);
                var cpu = new RdfGridCpu(s, ut, cache.Get);
                SkeletonSnapshot snap = s.At(ut);
                var row = new double[texels.Length][];
                Parallel.For(0, texels.Length, () => new SkeletonSample(), (i, ls, sc) =>
                {
                    double la, lo;
                    L0Cube.LatLon(texels[i], out la, out lo);
                    la *= Math.PI / 180.0;
                    lo *= Math.PI / 180.0;
                    var rd = new double[3];
                    var rf = new double[3];
                    for (int m = 0; m < 3; m++)
                    {
                        rd[m] = cpu.TexelDouble(texels[i], m);
                        rf[m] = cpu.TexelFloat(texels[i], m);
                    }
                    var ad = new double[11];
                    var af = new double[11];
                    Diagnose(s, snap, la, lo, rd[0], rd[1], rd[2], lv, sc, ad);
                    Diagnose(s, snap, la, lo, rf[0], rf[1], rf[2], lv, sc, af);
                    var r = new double[14];
                    for (int m = 0; m < 3; m++) r[m] = Math.Abs(rf[m] - rd[m]);
                    for (int q = 0; q < 11; q++) r[3 + q] = Math.Abs(af[q] - ad[q]);
                    row[i] = r;
                    return sc;
                }, sc => { });
                foreach (double[] r in row)
                    for (int q = 0; q < 14; q++) d[q].Add(r[q]);
                int[] nodes = RdfGrid.NodesFor(texels);
                foreach (int nd in nodes)
                    for (int m = 0; m < 3; m++) nodeD.Add(Math.Abs(cpu.NodeFloat(nd, m) - cpu.NodeDouble(nd, m)));
                Console.WriteLine("key UT " + ut + ": " + nodes.Length + " nodes, rasters " + cache.Count);
            }
            string[] names = { "rh_level0", "rh_level1", "rh_level2" };
            bool ok = true;
            for (int q = 0; q < 14; q++)
            {
                string nm = q < 3 ? names[q] : (q < 13 ? Genus[q - 3] : "total_cover");
                double[] v = d[q].ToArray();
                double share = v.Count(x => x > 0.01) / (double)v.Length, mean = v.Average(), max = v.Max();
                Console.WriteLine("parity " + nm.PadRight(12) + " n " + v.Length + ": share > 0.01 " + F(100.0 * share, "0.000") + " % (" + v.Count(x => x > 0.01)
                                  + "), mean " + F(mean, "0.000000") + ", max " + F(max, "0.0000"));
                if (share > 0.001 || mean > 0.001) ok = false;
            }
            Console.WriteLine("node parity (RH, n " + nodeD.Count + "): share > 0.01 " + F(100.0 * nodeD.Count(x => x > 0.01) / nodeD.Count, "0.000") + " %, mean "
                              + F(nodeD.Average(), "0.000000") + ", max " + F(nodeD.Max(), "0.0000"));
            Assert.IsTrue(ok, "D-RDF-3 (b): per quantity share of texels > 0.01 <= 0.1 % and mean <= 0.001");
        }

        // ================================================================ accuracy against the analytic double RDF (the test reference)

        private enum Kind { Random, Patch, Tc }

        private sealed class Pt
        {
            internal int Key, PatchId, Pi, Pj;
            internal Kind Kind;
            internal double Lat, Lon, RRmw;
            internal readonly double[] Rdf = new double[3], Grid = new double[3];
            internal readonly double[] ARdf = new double[11], AGrid = new double[11];
        }

        private const int PatchN = 20;
        private const double PatchStepM = 2600.0;
        private static readonly double[] PatchLats = { -50.0, -25.0, -5.0, 10.0, 35.0, 60.0 };
        private static readonly double[] HistEdges = { 0.0, 1e-6, 0.05, 0.2, 0.5, 0.8, 1.0 + 1e-9 };

        // GridRdfExplore / GridRdfDensityExplore's construction and RNG use (the same points as the measured bars)
        private static List<Pt> PatchPoints(int key, Random rng, double radius)
        {
            var l = new List<Pt>();
            for (int pid = 0; pid < PatchLats.Length; pid++)
            {
                double lat0 = PatchLats[pid] * Math.PI / 180.0, lon0 = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                Vec3d c = RdfTrace.FromLatLonRad(lat0, lon0);
                Vec3d e = Sphere.East(c), nn = Sphere.North(c);
                for (int i = 0; i < PatchN; i++)
                for (int j = 0; j < PatchN; j++)
                {
                    Vec3d p = (c + e * ((i - PatchN / 2) * PatchStepM / radius) + nn * ((j - PatchN / 2) * PatchStepM / radius)).Normalized();
                    double la, lo;
                    RdfGrid.LatLonOf(p, out la, out lo);
                    l.Add(new Pt { Key = key, Kind = Kind.Patch, PatchId = pid, Pi = i, Pj = j, Lat = la, Lon = lo });
                }
            }
            return l;
        }

        private static List<Pt> TcPoints(int key, SkeletonSnapshot snap, double radius, int maxTcs)
        {
            var l = new List<Pt>();
            int used = 0;
            foreach (SkeletonSystem y in snap.Systems.Where(y => y.Kind == SystemKind.TropicalCyclone).OrderByDescending(y => y.Tc.W))
            {
                if (used >= maxTcs || y.Tc.W < 0.5) break;
                used++;
                TropicalCycloneState tc = y.Tc;
                Vec3d c = RdfTrace.FromLatLonRad(tc.LatC, tc.LonC);
                foreach (double rr in new[] { 0.5, 1.0, 1.5, 2.0, 3.0, 4.0, 5.0, 6.0 })
                    for (int k = 0; k < 16; k++)
                    {
                        double brg = 2.0 * Math.PI * (k + 0.5 * (rr % 1.0 == 0.0 ? 0 : 1)) / 16.0;
                        Vec3d dir = Sphere.Tangent(c, Math.Sin(brg), Math.Cos(brg));
                        Vec3d p = Sphere.Move(c, dir, rr * tc.RmwM, radius);
                        double la, lo;
                        RdfGrid.LatLonOf(p, out la, out lo);
                        l.Add(new Pt { Key = key, Kind = Kind.Tc, Lat = la, Lon = lo, RRmw = rr });
                    }
            }
            return l;
        }

        private static double Pct(IEnumerable<double> v, double q)
        {
            double[] a = v.OrderBy(x => x).ToArray();
            return a[(int)Math.Floor(q * (a.Length - 1))];
        }

        private static double Corr(double[] a, double[] b)
        {
            double ma = a.Average(), mb = b.Average(), sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                sab += (a[i] - ma) * (b[i] - mb);
                saa += (a[i] - ma) * (a[i] - ma);
                sbb += (b[i] - mb) * (b[i] - mb);
            }
            return sab / Math.Sqrt(saa * sbb + 1e-30);
        }

        private static double Sd(IEnumerable<double> v)
        {
            double[] a = v.ToArray();
            double mu = a.Average();
            return Math.Sqrt(a.Sum(x => (x - mu) * (x - mu)) / a.Length);
        }

        private static double[] Hist(IEnumerable<double> v)
        {
            double[] a = v.ToArray();
            var h = new double[HistEdges.Length - 1];
            foreach (double x in a)
                for (int k = 0; k < h.Length; k++)
                    if (x >= HistEdges[k] && x < HistEdges[k + 1])
                    {
                        h[k]++;
                        break;
                    }
            for (int k = 0; k < h.Length; k++) h[k] /= a.Length;
            return h;
        }

        // A BAR AT THE PRINTED PRECISION: the value rounded to `digits` decimals must not be worse than the measured one
        private sealed class Bars
        {
            internal readonly List<string> Failed = new List<string>();
            internal int Count;

            private static double R(double x, int digits) { return Math.Round(x, digits, MidpointRounding.AwayFromZero); }

            // smaller is better (an error)
            internal void AtMost(string name, double value, double bar, int digits)
            {
                Count++;
                bool ok = R(value, digits) <= bar + 1e-12;
                Console.WriteLine("  " + (ok ? "ok  " : "FAIL") + " " + name + ": " + F(value, "0.0000") + " <= " + F(bar, "0.000"));
                if (!ok) Failed.Add(name + " " + F(value, "0.0000") + " > " + F(bar, "0.000"));
            }

            // larger is better (a correlation)
            internal void AtLeast(string name, double value, double bar, int digits)
            {
                Count++;
                bool ok = R(value, digits) >= bar - 1e-12;
                Console.WriteLine("  " + (ok ? "ok  " : "FAIL") + " " + name + ": " + F(value, "0.0000") + " >= " + F(bar, "0.000"));
                if (!ok) Failed.Add(name + " " + F(value, "0.0000") + " < " + F(bar, "0.000"));
            }

            // two-sided against the reference: |value - reference| no larger than the measured |bar - reference| (printed values)
            internal void Near(string name, double value, double reference, double barValue, double refPrinted, int digits)
            {
                Count++;
                double allowed = Math.Abs(barValue - refPrinted);
                bool ok = Math.Abs(R(value, digits) - R(reference, digits)) <= allowed + 1e-9;
                Console.WriteLine("  " + (ok ? "ok  " : "FAIL") + " " + name + ": " + F(value, "0.0000") + " vs reference " + F(reference, "0.0000") + " (measured offset "
                                  + F(allowed, "0.000") + ")");
                if (!ok) Failed.Add(name + " " + F(value, "0.0000") + " vs " + F(reference, "0.0000") + " beyond " + F(allowed, "0.000"));
            }
        }

        // per level: bias, corr, mean |d|, p99 |d|, s.d. ratio of the grid against the RDF
        private static void LevelStats(List<Pt> set, int m, out double bias, out double corr, out double mad, out double p99, out double sd)
        {
            double[] a = set.Select(p => p.Grid[m]).ToArray(), r = set.Select(p => p.Rdf[m]).ToArray();
            double[] ad = a.Zip(r, (x, y) => Math.Abs(x - y)).ToArray();
            bias = a.Average() - r.Average();
            corr = Corr(a, r);
            mad = ad.Average();
            p99 = Pct(ad, 0.99);
            sd = Sd(a) / Sd(r);
        }

        // THE BARS (DENSITY-RDF-OUTPUT.txt, "C64 wmean 1/9 RH" against RDF, 12-12; GRID-RDF-REPORT step 1's statistics)
        // RANDOM per level: bias, corr, mean |d|, p99 |d|, s.d. ratio
        private static readonly double[,] RandomBars = { { -0.004, 0.97, 0.023, 0.20, 1.00 }, { 0.007, 0.98, 0.037, 0.26, 0.99 }, { 0.003, 0.98, 0.022, 0.24, 0.99 } };
        private const double RandomTotal = 0.388, RandomTotalRdf = 0.395, RandomTotalD = 0.035, RandomTotalP99 = 0.53;
        private static readonly double[] BandBars = { 0.73, 0.26, 0.09, 0.21, 0.45, 0.67, 0.50, 0.42, 0.10 };
        private static readonly double[] BandRdf = { 0.72, 0.29, 0.11, 0.23, 0.45, 0.67, 0.49, 0.42, 0.11 };
        private static readonly double[] HistBars = { 0.033, 0.014, 0.019, 0.033, 0.026, 0.009, 0.021, 0.017, 0.021, 0.017 };
        private static readonly double[,] TcBars = { { -0.019, 0.85, 0.032, 0.12, 0.81 }, { -0.007, 0.86, 0.027, 0.30, 0.89 }, { -0.021, 0.80, 0.090, 0.42, 0.80 } };
        private static readonly double[,] PatchBars = { { 0.000, 0.96, 0.026, 0.18, 0.98 }, { 0.006, 0.97, 0.051, 0.33, 0.97 }, { -0.003, 0.98, 0.023, 0.24, 0.95 } };
        private const double PatchTotal = 0.413, PatchTotalRdf = 0.430, PatchTotalD = 0.070, PatchTotalP99 = 0.70;
        // structure functions at lags 2.6 / 10.4 / 41.6 km (steps 1 / 4 / 16), RH low | mid | high | cover; and the RDF's
        private static readonly double[,] SfBars = { { 0.011, 0.041, 0.122 }, { 0.022, 0.080, 0.213 }, { 0.013, 0.050, 0.147 }, { 0.027, 0.090, 0.205 } };
        private static readonly double[,] SfRdf = { { 0.021, 0.055, 0.131 }, { 0.042, 0.110, 0.238 }, { 0.017, 0.060, 0.157 }, { 0.051, 0.129, 0.251 } };

        [TestMethod]
        public void TheGriddedRdfMeetsTheAnalyticRegressionBars()
        {
            Skeleton s = P19RdfTests.Kerbin();
            SkeletonBody b = s.Body;
            RdfSchedule sch = RdfSchedule.GridL0(b.St);
            double lv = CoverUnion.DecorrelationLengthM(b.Sheet);
            double[] keyUts = P19RdfTests.KeyUts(3, 2020);
            var keys = keyUts.ToList();
            var tcKeys = new List<double>();
            foreach (double u in keys)
                if (s.At(u).Systems.Any(y => y.Kind == SystemKind.TropicalCyclone && y.Tc.W >= 0.5)) tcKeys.Add(u);
            if (tcKeys.Count < 2)
                foreach (double u in P19RdfTests.KeyUts(60, 777))
                {
                    if (tcKeys.Count >= 2) break;
                    if (s.At(u).Systems.Count(y => y.Kind == SystemKind.TropicalCyclone && y.Tc.W >= 0.5) >= 1)
                    {
                        tcKeys.Add(u);
                        if (!keys.Contains(u)) keys.Add(u);
                    }
                }
            var pts = new List<Pt>();
            var rngT = new Random(2020);
            var rngP = new Random(77);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int key = 0; key < keys.Count; key++)
            {
                double keyUt = keys[key];
                var dbl = new SkeletonRdfField(s, sch, keyUt, false);
                dbl.Prepare();
                SkeletonSnapshot snap = dbl.SnapshotAt(keyUt);
                var kp = new List<Pt>();
                if (key < keyUts.Length)
                {
                    for (int i = 0; i < 600; i++)
                    {
                        double la, lo;
                        P19RdfTests.Arrival(rngT.Next(L0Cube.Count), out la, out lo);
                        kp.Add(new Pt { Key = key, Kind = Kind.Random, Lat = la, Lon = lo });
                    }
                    kp.AddRange(PatchPoints(key, rngP, b.RadiusM));
                }
                if (tcKeys.Contains(keyUt)) kp.AddRange(TcPoints(key, snap, b.RadiusM, 2));
                var cache = new RdfGridRasterCache(s);
                var cpu = new RdfGridCpu(s, keyUt, cache.Get);
                Parallel.ForEach(kp, () => new SkeletonSample(), (p, ls, sc) =>
                {
                    Vec3d pv = RdfTrace.FromLatLonRad(p.Lat, p.Lon);
                    for (int m = 0; m < 3; m++)
                    {
                        p.Rdf[m] = RdfTrace.Trace(dbl, sch, b.Sv, b.St, b.RadiusM, p.Lat, p.Lon, m).Rh;
                        int mm = m;
                        p.Grid[m] = RdfGrid.UpsampleAt(pv, nd => cpu.NodeDouble(nd, mm));
                    }
                    Diagnose(s, snap, p.Lat, p.Lon, p.Rdf[0], p.Rdf[1], p.Rdf[2], lv, sc, p.ARdf);
                    Diagnose(s, snap, p.Lat, p.Lon, p.Grid[0], p.Grid[1], p.Grid[2], lv, sc, p.AGrid);
                    return sc;
                }, sc => { });
                pts.AddRange(kp);
                Console.WriteLine("key " + key + " UT " + keyUt + ": " + kp.Count + " points, " + cpu.NodesTracedDouble + " node trajectories, rasters " + cache.Count + "; "
                                  + F(watch.Elapsed.TotalSeconds, "0") + " s");
            }
            var bars = new Bars();
            // ---- RANDOM
            List<Pt> rnd = pts.Where(p => p.Kind == Kind.Random).ToList();
            Console.WriteLine("RANDOM (" + rnd.Count + "): per level bias, corr, mean |d|, p99 |d|, s.d. ratio against the analytic RDF");
            for (int m = 0; m < 3; m++)
            {
                double bias, corr, mad, p99, sd;
                LevelStats(rnd, m, out bias, out corr, out mad, out p99, out sd);
                bars.AtMost("random level " + m + " |bias|", Math.Abs(bias), Math.Abs(RandomBars[m, 0]), 3);
                bars.AtLeast("random level " + m + " corr", corr, RandomBars[m, 1], 2);
                bars.AtMost("random level " + m + " mean |d|", mad, RandomBars[m, 2], 3);
                bars.AtMost("random level " + m + " p99 |d|", p99, RandomBars[m, 3], 2);
                bars.AtMost("random level " + m + " |1 - s.d. ratio|", Math.Abs(1.0 - sd), Math.Abs(1.0 - RandomBars[m, 4]), 2);
            }
            double totG = rnd.Average(p => p.AGrid[10]), totR = rnd.Average(p => p.ARdf[10]);
            double[] dTot = rnd.Select(p => Math.Abs(p.AGrid[10] - p.ARdf[10])).ToArray();
            bars.Near("random total cover", totG, totR, RandomTotal, RandomTotalRdf, 3);
            bars.AtMost("random |d total| mean", dTot.Average(), RandomTotalD, 3);
            bars.AtMost("random |d total| p99", Pct(dTot, 0.99), RandomTotalP99, 2);
            for (int bd = 0; bd < 9; bd++)
            {
                List<Pt> idx = rnd.Where(p => Math.Abs(p.Lat) * 180.0 / Math.PI >= 10 * bd && Math.Abs(p.Lat) * 180.0 / Math.PI < 10 * (bd + 1)).ToList();
                bars.Near("random band " + (10 * bd) + "-" + (10 * bd + 10) + " cover", idx.Average(p => p.AGrid[10]), idx.Average(p => p.ARdf[10]), BandBars[bd], BandRdf[bd], 2);
            }
            for (int g = 0; g < 10; g++)
            {
                double l1 = Hist(rnd.Select(p => p.AGrid[g])).Zip(Hist(rnd.Select(p => p.ARdf[g])), (x, y) => Math.Abs(x - y)).Sum();
                bars.AtMost("random histogram L1 " + Genus[g], l1, HistBars[g], 3);
            }
            Console.WriteLine("  genus means grid | RDF: " + string.Join(" ", Enumerable.Range(0, 10).Select(g => Genus[g] + " " + F(rnd.Average(p => p.AGrid[g])) + "|"
                                                                                                              + F(rnd.Average(p => p.ARdf[g])))));
            // ---- TC
            List<Pt> tcs = pts.Where(p => p.Kind == Kind.Tc).ToList();
            Console.WriteLine("TC (" + tcs.Count + ")");
            Assert.IsTrue(tcs.Count >= 256, "the TC sample exists");
            for (int m = 0; m < 3; m++)
            {
                double bias, corr, mad, p99, sd;
                LevelStats(tcs, m, out bias, out corr, out mad, out p99, out sd);
                bars.AtLeast("TC level " + m + " corr", corr, TcBars[m, 1], 2);
                bars.AtMost("TC level " + m + " mean |d|", mad, TcBars[m, 2], 3);
                bars.AtMost("TC level " + m + " p99 |d|", p99, TcBars[m, 3], 2);
                bars.AtMost("TC level " + m + " |bias|", Math.Abs(bias), Math.Abs(TcBars[m, 0]), 3);
            }
            // ---- PATCH
            List<Pt> pat = pts.Where(p => p.Kind == Kind.Patch).ToList();
            Console.WriteLine("PATCH (" + pat.Count + ")");
            for (int m = 0; m < 3; m++)
            {
                double bias, corr, mad, p99, sd;
                LevelStats(pat, m, out bias, out corr, out mad, out p99, out sd);
                bars.AtLeast("patch level " + m + " corr", corr, PatchBars[m, 1], 2);
                bars.AtMost("patch level " + m + " mean |d|", mad, PatchBars[m, 2], 3);
                bars.AtMost("patch level " + m + " p99 |d|", p99, PatchBars[m, 3], 2);
            }
            double[] dPat = pat.Select(p => Math.Abs(p.AGrid[10] - p.ARdf[10])).ToArray();
            bars.Near("patch total cover", pat.Average(p => p.AGrid[10]), pat.Average(p => p.ARdf[10]), PatchTotal, PatchTotalRdf, 3);
            bars.AtMost("patch |d total| mean", dPat.Average(), PatchTotalD, 3);
            bars.AtMost("patch |d total| p99", Pct(dPat, 0.99), PatchTotalP99, 2);
            var grid = pat.ToDictionary(p => (p.Key * 100 + p.PatchId) * 10000 + p.Pi * 100 + p.Pj);
            int[] lags = { 1, 4, 16 };
            for (int q = 0; q < 4; q++)
                for (int li = 0; li < lags.Length; li++)
                {
                    double sumG = 0, sumR = 0;
                    int cnt = 0;
                    foreach (Pt p in pat)
                        foreach (int k in new[] { 0, 1 })
                        {
                            int ii = p.Pi + (k == 0 ? lags[li] : 0), jj = p.Pj + (k == 1 ? lags[li] : 0);
                            if (ii >= PatchN || jj >= PatchN) continue;
                            Pt o = grid[(p.Key * 100 + p.PatchId) * 10000 + ii * 100 + jj];
                            sumG += Math.Abs((q < 3 ? o.Grid[q] : o.AGrid[10]) - (q < 3 ? p.Grid[q] : p.AGrid[10]));
                            sumR += Math.Abs((q < 3 ? o.Rdf[q] : o.ARdf[10]) - (q < 3 ? p.Rdf[q] : p.ARdf[10]));
                            cnt++;
                        }
                    bars.Near("structure " + (q < 3 ? "RH level " + q : "cover") + " lag " + F(lags[li] * PatchStepM / 1000.0, "0.0") + " km", sumG / cnt, sumR / cnt,
                        SfBars[q, li], SfRdf[q, li], 3);
                }
            var mid = pat.GroupBy(p => p.Key * 10 + p.PatchId).Select(g => Math.Abs(g.Average(p => p.Grid[1] - p.Rdf[1]))).ToArray();
            Console.WriteLine("  per-patch |mid RH bias|: mean " + F(mid.Average(), "0.0000") + ", max " + F(mid.Max(), "0.000") + " (measured 0.0132 / 0.066)");
            bars.AtMost("patch mean |mid bias|", mid.Average(), 0.0132, 4);
            bars.AtMost("patch max |mid bias|", mid.Max(), 0.066, 3);
            Console.WriteLine(bars.Count + " bars, " + bars.Failed.Count + " missed; " + F(watch.Elapsed.TotalSeconds, "0") + " s");
            Assert.AreEqual(0, bars.Failed.Count, "regression bars missed: " + string.Join("; ", bars.Failed));
        }

        // ================================================================ the step criterion on the gridded field (P2-v4 4.1 / T2)

        // REPLACES P19's TheStepDoublingErrorIsWithinAQuarterTexelOn10000ArrivalsPerLevel, which measured the ANALYTIC field (now only the
        // test reference): the production trace runs over the rasters, so the same bar, sample, key UTs and Richardson estimate apply to the
        // gridded field. It reads by age only (no lattice stages), so the halved schedule runs over the same field. The bar is P19-OPEN
        // (D-P19-3): measured 12-13 max 0.306 / 0.470 / 0.119 texel, 2 of 30 000 above 0.25, at the same TC-core arrivals as the analytic
        // test (key UT 11 688 000; extra vortex substeps 78 / 110).
        [TestMethod]
        public void TheGriddedStepDoublingErrorIsWithinAQuarterTexelOn10000ArrivalsPerLevel()
        {
            Skeleton s = P19RdfTests.Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St), half = sch.Halved();
            double texel = s.Body.GridL0TexelM;
            const int groups = 8, perLevel = 10000;
            var rng = new Random(4711);
            var err = new double[3][];
            for (int m = 0; m < 3; m++) err[m] = new double[perLevel];
            var where = new string[3][];
            for (int m = 0; m < 3; m++) where[m] = new string[perLevel];
            double[] uts = P19RdfTests.KeyUts(groups, 29);
            long evaluations = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int g = 0; g < groups; g++)
            {
                var cache = new RdfGridRasterCache(s);
                var field = new RdfGridField(s, sch, uts[g], cache.Get);
                int per = perLevel / groups;
                int[] texels = Enumerable.Range(0, per).Select(i => rng.Next(L0Cube.Count)).ToArray();
                int gg = g;
                var ev = new long[per];
                Parallel.For(0, per, i =>
                {
                    double lat, lon;
                    P19RdfTests.Arrival(texels[i], out lat, out lon);
                    for (int m = 0; m < 3; m++)
                    {
                        RdfResult a = RdfTrace.Trace(field, sch, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m);
                        RdfResult r = RdfTrace.Trace(field, half, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m);
                        ev[i] += a.Evaluations;
                        err[m][gg * per + i] = 4.0 / 3.0 * Sphere.Distance(a.Origin, r.Origin, s.Body.RadiusM) / texel;
                        where[m][gg * per + i] = "arrival " + F(lat * 180.0 / Math.PI, "0.00") + " / " + F(lon * 180.0 / Math.PI, "0.00") + ", key UT " + uts[gg]
                                                 + ", extra substeps " + a.ExtraSubsteps + " / " + r.ExtraSubsteps;
                    }
                });
                evaluations += ev.Sum();
            }
            var max = new double[3];
            for (int m = 0; m < 3; m++)
            {
                double[] e = (double[])err[m].Clone();
                Array.Sort(e);
                max[m] = e[e.Length - 1];
                Console.WriteLine("level " + m + ": gridded step-doubling error (texels, Richardson 4/3) max " + F(max[m], "0.0000") + ", p99 "
                                  + F(e[(int)(0.99 * (e.Length - 1))], "0.0000") + ", median " + F(e[e.Length / 2], "0.00000") + "; above 0.25: "
                                  + err[m].Count(v => v > RdfReference.StepDoublingBarTexels));
                foreach (int k in Enumerable.Range(0, perLevel).OrderByDescending(k => err[m][k]).Take(3))
                    Console.WriteLine("   " + F(err[m][k], "0.000") + " texel: " + where[m][k]);
            }
            Console.WriteLine("production RK2 evaluations per trajectory " + F(evaluations / (3.0 * perLevel), "0.0") + "; " + F(watch.Elapsed.TotalSeconds, "0") + " s");
            Assert.IsTrue(max.All(v => v <= RdfReference.StepDoublingBarTexels), "every arrival <= 0.25 texel; max per level "
                                                                                  + string.Join(" / ", max.Select(v => F(v, "0.000"))));
        }
    }
}
