using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // A3 (field-host audit 2026-12-21 H1 / H5; DESIGN-GPU-FIELD rev 4 B2, B8, D-GF-54): the warp tier's start is a staged start (its uploads in
    // StagedUpload pieces, run over frames within the start budget like the generator's), the worst frame after a rate-class change is
    // recorded (ClassChangeWatch), and the producers' GPU work outside the dispatches - the generator's keyframe cell / pack uploads and
    // raster pack upload, the tier's state upload, the chain's mips and lift level copies - is estimated by its bytes and booked.
    [TestClass]
    public class GfWarpStartBookingTests
    {
        private sealed class Step
        {
            internal string Name;
            internal double Mb;
        }

        // the tier's staged steps as the game's start makes them (grid 256, the held states, no I1 records), recorded without running
        private static List<Step> TierSteps(int gridN = 256)
        {
            var steps = new List<Step>();
            WarpTierGpu.StageSteps((n, a, mb) => steps.Add(new Step { Name = n, Mb = mb }), null, null, null, gridN, WarpTierPlan.Held, false);
            return steps;
        }

        [TestMethod]
        public void TheWarpTierStartIsStagedAndItsLatLonUploadIsCutIntoUnits()
        {
            List<Step> steps = TierSteps();
            int texels = WarpTierGrid.Count(256);
            List<Step> pieces = steps.Where(s => s.Name.StartsWith("warp_tier.latlon#", StringComparison.Ordinal)).ToList();
            // 6 x 256^2 texels x 8 B = 3 MB in 64 KiB pieces (before: one SetData in the first W frame)
            Assert.AreEqual((int)Math.Ceiling(texels * 8.0 / StagedUpload.UnitBytes), pieces.Count);
            foreach (Step p in pieces) Assert.IsTrue(p.Mb <= StagedUpload.UnitMb + 1e-12, p.Name + " " + p.Mb);
            Assert.AreEqual(texels * 8.0 / 1048576.0, pieces.Sum(p => p.Mb), 1e-9);
            Assert.AreEqual(WarpTierPlan.Held, steps.Count(s => s.Name.StartsWith("warp_tier.state#", StringComparison.Ordinal)));
            Assert.AreEqual("warp_tier.slot", steps[0].Name);
            Assert.AreEqual("warp_tier.cells", steps[steps.Count - 1].Name);
            // every step in the warp_tier group (StartLog rows host_tick_start_*.warp_tier.*)
            foreach (Step s in steps) Assert.IsTrue(s.Name.StartsWith("warp_tier.", StringComparison.Ordinal), s.Name);
        }

        [TestMethod]
        public void TheWarpTierStartRunsOverFramesWithinTheStartBudget()
        {
            List<Step> steps = TierSteps();
            var clock = new double[1];
            var ran = new List<string>();
            // each step costs its estimate (StagedStart.EstimateMs: the k20b upload rate)
            double total = steps.Sum(s => StagedStart.EstimateMs(s.Mb));
            double largest = steps.Max(s => StagedStart.EstimateMs(s.Mb));
            // the heaviest view's headroom (rev 4 B1: lowest pose h ~0.13 ms) and a light one
            foreach (double budget in new[] { 0.13, 2.0 })
            {
                clock[0] = 0.0;
                ran.Clear();
                var s2 = new StagedStart { NowMs = () => clock[0], Costs = new UploadCostModel() };
                foreach (Step s in steps)
                {
                    Step k = s;
                    s2.Add(k.Name, () =>
                    {
                        clock[0] += StagedStart.EstimateMs(k.Mb);
                        ran.Add(k.Name);
                    }, k.Mb);
                }
                var log = new StartLog();
                int frames = 0;
                while (!s2.Done && frames < 10000)
                {
                    double spent = s2.RunFrame(budget, log);
                    frames++;
                    // a frame stays within the budget, or holds one step alone (the start always moves on)
                    Assert.IsTrue(spent <= budget + 1e-9 || spent <= largest + 1e-9, "frame " + frames + ": " + spent + " ms at budget " + budget);
                }
                Assert.IsTrue(s2.Done);
                CollectionAssert.AreEqual(steps.Select(s => s.Name).ToList(), ran);
                Assert.IsTrue(log.FrameMaxMs < total, "the start is spread: longest frame " + log.FrameMaxMs + " of " + total + " ms");
                Assert.IsTrue(frames > 1);
            }
        }

        [TestMethod]
        public void TheWorstFrameOfAClassChangeIsRecordedInItsWindowOnly()
        {
            var w = new ClassChangeWatch();
            // a steady R0: no change, nothing recorded (a hitch outside any window is not this row's)
            for (int i = 0; i < 10; i++) w.Frame(RateClass.R0, i == 5 ? 90.0 : 16.0, 1.0);
            Assert.AreEqual(0, w.Changes);
            Assert.IsTrue(double.IsNaN(w.FrameMaxMs));
            // the change into W: its tick 40 ms (the start's work), the frame it held ends at the next tick (45 ms); the frame that ended
            // AT the change tick (80 ms) belongs to the frame before the change
            w.Frame(RateClass.W, 80.0, 40.0);
            w.Frame(RateClass.W, 45.0, 2.0);
            for (int i = 0; i < ClassChangeWatch.Window - 1; i++) w.Frame(RateClass.W, 17.0, 1.0);
            // past the window
            w.Frame(RateClass.W, 120.0, 30.0);
            Assert.AreEqual(1, w.Changes);
            Assert.AreEqual(1, w.ChangesToW);
            Assert.AreEqual(45.0, w.FrameMaxMs, 1e-12);
            Assert.AreEqual(45.0, w.ToWFrameMaxMs, 1e-12);
            Assert.AreEqual(40.0, w.TickMaxMs, 1e-12);
            Assert.AreEqual("R0 -> W", w.Last);
            // a change down: its window counts in FrameMaxMs, not in the into-W row
            w.ResetRows();
            w.Frame(RateClass.R0, 16.0, 1.0);
            w.Frame(RateClass.R0, 60.0, 1.0);
            Assert.AreEqual(1, w.Changes);
            Assert.AreEqual(0, w.ChangesToW);
            Assert.AreEqual(60.0, w.FrameMaxMs, 1e-12);
            Assert.IsTrue(double.IsNaN(w.ToWFrameMaxMs));
            Assert.AreEqual(60.0, w.FrameMaxMsAll, 1e-12);
        }

        [TestMethod]
        public void TheChainBooksItsMipsAndLiftCopiesOnceEachInTheBandThatRecordsThem()
        {
            const int n = 512;
            int size = FieldChainBake.Size(n);
            int rows = 64;
            // walk a whole bake with Step's band rule (FieldChainGpu.Step: bake faces, then every lift level's faces) and sum the copies
            // the prediction names per band
            long sum = 0;
            int mipBands = 0, copyBands = 0;
            int bakeSlice = 0, bakeRow = 0, liftLevel = 0, liftSlice = 0, liftRow = 0;
            const int group = 8;
            long want = Math.Max(group, ((long)rows + group - 1) / group * group);
            while (true)
            {
                long b = FieldChainGpu.StepCopyBytes(size, rows, bakeSlice, bakeRow, liftLevel, liftSlice, liftRow);
                if (bakeSlice >= FieldChainGpu.Slices && liftLevel >= FieldChainBake.Levels)
                {
                    Assert.AreEqual(0L, b);
                    break;
                }
                sum += b;
                if (bakeSlice < FieldChainGpu.Slices)
                {
                    if (b > 0) mipBands++;
                    bakeRow += (int)Math.Min(want, size - bakeRow);
                    if (bakeRow >= size)
                    {
                        bakeRow = 0;
                        bakeSlice++;
                    }
                }
                else
                {
                    if (b > 0) copyBands++;
                    int s = size >> liftLevel;
                    long wantL = Math.Max(group, (long)(want / FieldChainGpu.LiftCostRatio) / group * group);
                    liftRow += (int)Math.Min(wantL, s - liftRow);
                    if (liftRow >= s)
                    {
                        liftRow = 0;
                        liftSlice++;
                    }
                    if (liftSlice >= FieldChainGpu.Slices)
                    {
                        liftSlice = 0;
                        liftLevel++;
                    }
                }
            }
            long lifts = 0;
            for (int l = 0; l < FieldChainBake.Levels; l++) lifts += FieldChainGpu.LiftCopyBytes(size, l);
            Assert.AreEqual(1, mipBands);
            Assert.AreEqual(FieldChainBake.Levels, copyBands);
            Assert.AreEqual(FieldChainGpu.MipBytes(size) + lifts, sum);
            // the mips of two 6 x 576^2 RGBAHalf arrays: levels 1..5 read four parents and write one texel, 8 B each
            long mip = 0;
            for (int l = 1; l < FieldChainBake.Levels; l++) mip += 6L * (size >> l) * (size >> l) * 8 * 5;
            Assert.AreEqual(2 * mip, FieldChainGpu.MipBytes(size));
            // booked as GPU ms at the bandwidth the mix estimate assumes
            Assert.AreEqual(FieldChainGpu.MipBytes(size) / FieldChainFeed.GpuBytesPerMs, FieldChainFeed.GpuMs(FieldChainGpu.MipBytes(size)), 1e-15);
            // not a bake: nothing
            Assert.AreEqual(0L, FieldChainGpu.StepCopyBytes(size, rows, -1, 0, 0, 0, 0));
        }

        [TestMethod]
        public void TheGeneratorsAndTheTiersUploadsAreBookedByTheirBytes()
        {
            // the keyframe's cell list: its cells (two float4 each) and the used index
            var pack = new CellSteeringPack { Count = 300, Items = 700 };
            long cells = 2L * 300 * 16 + (CellSteeringPack.Tiles + 1L + 700) * 4;
            Assert.AreEqual(cells, pack.UploadBytes);
            Assert.AreEqual(cells / 1048576.0 * StagedStart.MsPerMb, GeneratorI1Host.CellsUploadMs(pack), 1e-15);
            Assert.IsTrue(pack.UploadBytes <= CellSteeringPack.MaxUploadBytes);
            // the snapshot's slot
            Assert.AreEqual(RdfPackLayout.SlotFloat4 * 16 / 1048576.0 * StagedStart.MsPerMb, GeneratorI1Host.PackUploadMs, 1e-15);
            // the raster pack: with the raster step that uploads it, nothing on the other steps
            var raster = new RdfGridStep { Kind = RdfGridStepKind.Raster, UploadPack = true };
            Assert.AreEqual(StagedStart.UploadMs(RdfGridHostCore.PackUploadBytes), RdfGridHostCore.UploadMs(raster), 1e-15);
            Assert.IsTrue(RdfGridHostCore.UploadMs(raster) > 0.0);
            raster.UploadPack = false;
            Assert.AreEqual(0.0, RdfGridHostCore.UploadMs(raster));
            Assert.AreEqual(0.0, RdfGridHostCore.UploadMs(new RdfGridStep { Kind = RdfGridStepKind.Trace }));
            // the tier's state: slot, heads and the cell list, or the empty index when the list does not fit
            long slotHeads = ((long)RdfPackLayout.SlotFloat4 + RdfPackLayout.TemplateCap) * 16;
            Assert.AreEqual(slotHeads + cells, WarpTierHost.StateUploadBytes(pack, true));
            Assert.AreEqual(slotHeads + (CellSteeringPack.Tiles + 1L) * 4, WarpTierHost.StateUploadBytes(pack, false));
        }

        [TestMethod]
        public void ABookedUploadThatDoesNotFitWhatThePotHasLeftWaits()
        {
            var pot = new BackgroundGpuPot();
            double t = 0.0;
            // a heavy view: h = 20 - 0.05 - 19.85 = 0.1 ms, B 0.1 once the ramp has risen
            for (int i = 0; i < 200; i++)
            {
                t += 0.02;
                pot.BeginFrame(19.85, t);
            }
            Assert.AreEqual(0.1, pot.B, 1e-9);
            // the fullest cell list (0.13 ms) does not fit: refused, nothing booked (GeneratorI1Host.StepOnce holds it back before the upload)
            var big = new CellSteeringPack { Count = CellSteeringPack.CellCapacity, Items = CellSteeringPack.ItemCapacity };
            double ms = GeneratorI1Host.CellsUploadMs(big);
            Assert.IsTrue(ms > pot.Left());
            Assert.IsFalse(pot.TrySpend(ms));
            Assert.AreEqual(0.0, pot.Spent, 1e-12);
            // the snapshot's slot (0.016 ms) fits and is booked
            Assert.IsTrue(pot.TrySpend(GeneratorI1Host.PackUploadMs));
            Assert.AreEqual(GeneratorI1Host.PackUploadMs, pot.Spent, 1e-12);
        }
    }
}
