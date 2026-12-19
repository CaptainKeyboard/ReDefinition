using System;
using System.Globalization;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P20b THE GAME PATH OF THE GRIDDED RDF HOST (RDF-GRID-PROD-CHECK C1; D-P20-1): the engine-free half of RdfGridGpu (RdfGridHostCore)
    // driven with the RdfSnapshotWorker as the game drives it, keyframe after keyframe on the 600 s lattice.
    [TestClass]
    public class P20bHostTests
    {
        // ONE KEYFRAME through the core as RdfGridGpu.Step does (one step per frame; a trace step is observed finished at once, the stand-in
        // for the GPU counter's asynchronous read); returns the frames it took and counts the frames that waited for a pack
        private static int RunKeyframe(RdfGridHostCore core, double keyUt, int buffer, ref int waits, ref int uploads)
        {
            var w = new RdfSliceWork { Any = true, Buffer = buffer, KeyUt = keyUt, Slice = 0, First = 0, Count = 1 };
            int frames = 0;
            while (!core.Sequencer.Complete || core.Sequencer.KeyUt != keyUt)
            {
                frames++;
                if (frames > 200000) throw new InvalidOperationException("keyframe did not complete");
                core.Prefetch(keyUt, PrefetchAhead);
                RdfGridStep s = core.Next(w);
                if (s.Kind == RdfGridStepKind.WaitPack)
                {
                    waits++;
                    Thread.Sleep(1);
                    continue;
                }
                if (s.Kind == RdfGridStepKind.None) continue;
                if (s.UploadPack) uploads++;
                core.Dispatched(s);
                if (s.Kind == RdfGridStepKind.Trace) core.Observed(RdfGrid.Trajectories);
            }
            return frames;
        }

        private const int PrefetchAhead = 8;

        // C1: "RdfGridGpu.Step allocation-free per frame: a cached int[4] for _GridDispatch, a cached Func<long, bool> for PackReady, one cached
        // readback callback, per-raster TcBlock into a reused array, packs pooled". The engine side (int[4], ids, callback) has no allocation
        // left by construction; this test runs everything that decides and feeds a dispatch on the calling thread (sequence, pack test, worker
        // requests and takes, the TC block and staging copy, the pool) over steady keyframes (one new raster each) and asserts that the
        // calling thread allocates NOTHING. The worker's own Skeleton.At allocates on its thread (not the game's main thread).
        [TestMethod]
        public void TheGridHostAllocatesNothingPerStepInSteadyState()
        {
            Skel s = P19RdfTests.Kerbin();
            var own = new Skel(s.Body);
            double key0 = P19RdfTests.KeyUts(1, 31)[0];
            using (var worker = new RdfSnapshotWorker(own))
            {
                var core = new RdfGridHostCore(new RdfGridSequencer(RdfSchedule.GridL0(s.Body.St)), null, worker);
                int waits = 0, uploads = 0, k = 0;
                // warm-up: the cold keyframe (every raster) and three steady ones (pools, queues and the pack table reach their sizes)
                for (; k < 4; k++) RunKeyframe(core, key0 + k * WeatherLattice.Reference.KeyframeSeconds, k % RdfKeyframePlan.Held, ref waits, ref uploads);
                Assert.AreEqual(core.Sequencer.RastersPerKeyframe + 3, uploads, "cold keyframe uploads every raster, a steady one exactly one");
                int coldWaits = waits;
                waits = uploads = 0;
                int frames = 0;
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int n = 0; n < 6; n++, k++)
                    frames += RunKeyframe(core, key0 + k * WeatherLattice.Reference.KeyframeSeconds, k % RdfKeyframePlan.Held, ref waits, ref uploads);
                long after = GC.GetAllocatedBytesForCurrentThread();
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "steady: 6 keyframes, {0} steps, {1} uploads, {2} frames waited for a pack (cold keyframe: {3}); allocated on the calling thread {4} bytes",
                    frames, uploads, waits, coldWaits, after - before));
                Assert.AreEqual(6, uploads, "one new raster per steady keyframe");
                Assert.AreEqual(0L, after - before, "no allocation per step in steady state");
                Assert.AreEqual(0, core.PackOverflows);
            }
        }

        // the core's upload equals RdfGridRaster.TcBlock and the stripped slot of the pack (what RdfGridGpu uploaded before C1)
        [TestMethod]
        public void TheGridHostUploadsTheSameBlockAsBefore()
        {
            Skel s = P19RdfTests.Kerbin();
            var core = new RdfGridHostCore(new RdfGridSequencer(RdfSchedule.GridL0(s.Body.St)), s, null);
            double key = P19RdfTests.KeyUts(1, 37)[0];
            RdfGridStep st = core.Next(new RdfSliceWork { Any = true, Buffer = 0, KeyUt = key, Count = 1 });
            Assert.AreEqual(RdfGridStepKind.Raster, st.Kind);
            Assert.IsTrue(st.UploadPack);
            var p = new RdfPackedSnapshot();
            RdfSnapshotWorker.Build(s, RdfGridHostCore.LatticeOfRaster(st.RasterIndex), p);
            CollectionAssert.AreEqual(RdfGridRaster.TcBlock(p.Data, 0), core.TcFloats, "TC block");
            var slot = (float[])p.Data.Clone();
            slot[3] = 0f;
            CollectionAssert.AreEqual(slot, core.StagingFloats, "staging slot without its TC count");
        }
    }
}
