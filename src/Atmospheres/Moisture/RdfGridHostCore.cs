using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE ENGINE-FREE HALF OF THE GRIDDED RDF HOST (RdfGridGpu records the dispatch; this class decides it). Per call of Next: the keyframe
    // the plan hands out, the sequence's next step, the raster's snapshot pack (from the RdfSnapshotWorker on the game path, or built on the
    // calling thread without one) and, for a raster step that uploads, the TC block and the stripped staging slot as floats in reused arrays.
    // ALLOCATION-FREE IN STEADY STATE (RDF-GRID-PROD-CHECK C1; the per-frame host rule of ASampleAllocatesNothingInSteadyState): the pack
    // test is a delegate cached once (no method-group delegate per call); packs are pooled (the worker's own pack is kept until its upload
    // and handed back by Recycle, so there is no copy; without a worker a local pool); the TC block and the staging slot are filled into
    // arrays owned here. Only the synchronous path's Skeleton.At allocates (a test and player path; the game passes a worker).
    internal sealed class RdfGridHostCore
    {
        internal readonly RdfGridSequencer Sequencer;
        private readonly Skeleton.Skeleton skeleton;
        private readonly RdfSnapshotWorker worker;
        private readonly Dictionary<long, RdfPackedSnapshot> packs = new Dictionary<long, RdfPackedSnapshot>();
        private readonly Stack<RdfPackedSnapshot> pool = new Stack<RdfPackedSnapshot>();
        private readonly Func<long, bool> packReady;
        // the upload of the last raster step that carried one: TC block (TcFloat4 x 4 floats) and the slot with the TC count zeroed
        internal readonly float[] TcFloats = new float[RdfGridRaster.TcFloat4 * 4];
        internal readonly float[] StagingFloats = new float[RdfPackLayout.SlotFloats];

        internal int PackOverflows { get; private set; }

        internal RdfGridHostCore(RdfGridSequencer sequencer, Skeleton.Skeleton sk, RdfSnapshotWorker snapshotWorker)
        {
            if (sequencer == null) throw new ArgumentNullException("sequencer");
            Sequencer = sequencer;
            skeleton = sk;
            worker = snapshotWorker;
            packReady = PackReady;
        }

        internal bool HasWorker { get { return worker != null; } }

        // a cut: the sequence, the packs (back to their pools) and the worker's queue
        internal void Reset()
        {
            Sequencer.Reset();
            foreach (KeyValuePair<long, RdfPackedSnapshot> kv in packs) Release(kv.Value);
            packs.Clear();
            if (worker != null) worker.Clear();
        }

        internal static long LatticeOfRaster(long index) { return (long)Math.Round(index * RdfGrid.RasterSpacing / RdfReference.LatticeSeconds); }

        // Asks for the packs of the next `ahead` rasters of the keyframe at keyUt that the ring does not hold (the worker builds them before
        // the raster stage reaches them: no main-thread gap before a raster's first slice). No-op without a worker.
        internal void Prefetch(double keyUt, int ahead)
        {
            if (worker == null) return;
            long key = RdfGrid.KeyIndex(keyUt);
            int asked = 0;
            for (int k = 0; k < Sequencer.RastersPerKeyframe && asked < ahead; k++)
            {
                long index = key - k;
                if (Sequencer.Ring.Ready(index)) continue;
                long li = LatticeOfRaster(index);
                asked++;
                if (packs.ContainsKey(li) || worker.IsPending(li)) continue;
                worker.Request(li);
            }
        }

        // The step to dispatch for w (Kind None or WaitPack: nothing). A raster step with UploadPack has TcFloats / StagingFloats filled.
        internal RdfGridStep Next(RdfSliceWork w)
        {
            var none = new RdfGridStep();
            if (!w.Any) return none;
            Sequencer.Begin(w.KeyUt, w.Buffer);
            if (Sequencer.Complete) return none;
            RdfGridStep s = Sequencer.Next(packReady);
            if (s.Kind == RdfGridStepKind.Raster && s.UploadPack) FillUpload(s.RasterIndex);
            return s;
        }

        private bool PackReady(long index)
        {
            long li = LatticeOfRaster(index);
            if (worker != null)
            {
                RdfPackedSnapshot p;
                while (worker.TryTake(out p))
                {
                    RdfPackedSnapshot old;
                    if (packs.TryGetValue(p.Lattice, out old)) Release(old);
                    packs[p.Lattice] = p;
                }
                if (packs.ContainsKey(li)) return true;
                if (!worker.IsPending(li)) worker.Request(li);
                return false;
            }
            if (packs.ContainsKey(li)) return true;
            // no worker: built here (one per call)
            RdfPackedSnapshot own = pool.Count > 0 ? pool.Pop() : new RdfPackedSnapshot();
            RdfSnapshotWorker.Build(skeleton, li, own);
            packs[li] = own;
            return true;
        }

        private void Release(RdfPackedSnapshot p)
        {
            if (worker != null) worker.Recycle(p);
            else pool.Push(p);
        }

        private void FillUpload(long index)
        {
            long li = LatticeOfRaster(index);
            RdfPackedSnapshot p = packs[li];
            packs.Remove(li);
            if (!p.Fits) PackOverflows++;
            float[] d = p.Data;
            // the TC block (RdfGridRaster.TcBlock's layout): header (count, 0, 0, 0) then the records
            Array.Clear(TcFloats, 0, 4);
            TcFloats[0] = d[3];
            Array.Copy(d, RdfPackLayout.TcBase * 4, TcFloats, 4, RdfPackLayout.TcCap * RdfPackLayout.TcStride * 4);
            Array.Copy(d, StagingFloats, StagingFloats.Length);
            // the raster holds no TC (header float 3: the TC count)
            StagingFloats[3] = 0f;
            Release(p);
        }

        internal void Observed(int finishedCount) { Sequencer.Observed(finishedCount); }

        internal void Dispatched(RdfGridStep s) { Sequencer.Dispatched(s); }
    }
}
