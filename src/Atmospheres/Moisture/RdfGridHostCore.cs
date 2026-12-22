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

        // THE KEYFRAME'S OWN SNAPSHOT for the regime pass (P20b: the diagnosis samples the skeleton EXACTLY per texel at the keyframe UT,
        // D-REAL-1): the full slot of the snapshot at the key UT (TC count kept), copied when the keyframe's newest raster uploads it or when
        // asked (KeyPackReady); KeyPackLattice says whose it is.
        internal readonly float[] KeyPackFloats = new float[RdfPackLayout.SlotFloats];
        internal long KeyPackLattice { get; private set; } = long.MinValue;
        private long wantKey = long.MinValue;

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

        // G6: a raster step is PacksPerKeyframe pack steps on every body
        // the pack lattice index of a key UT (the schedule's lattice)
        private long PackOf(double keyUt) { return (long)Math.Round(keyUt / Sequencer.Schedule.Lattice); }

        internal static long LatticeOfRaster(long index) { return index * TimeBase.WeatherLattice.PacksPerKeyframe; }

        // Asks for the packs of the next `ahead` rasters of the keyframe at keyUt that the ring does not hold (the worker builds them before
        // the raster stage reaches them: no main-thread gap before a raster's first slice). No-op without a worker.
        internal void Prefetch(double keyUt, int ahead)
        {
            if (worker == null) return;
            long key = RdfGrid.KeyIndex(keyUt, Sequencer.Schedule);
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
        // D-GF-49: maxMs the most the step may cost by its estimate (the host's pot); a larger step is not handed out (Deferred, before its
        // pack is filled: the sequencer's Next is idempotent until Dispatched, so the same step comes again). D-GF-97: a raster step is cut to
        // what maxMs allows (RdfGridSequencer.RasterStepMaxMs, within the dispatch bar), so it is held back only when not one item fits
        internal RdfGridStep Next(RdfSliceWork w, double maxMs = double.PositiveInfinity)
        {
            var none = new RdfGridStep();
            Deferred = false;
            if (!w.Any) return none;
            long keyLattice = PackOf(w.KeyUt);
            if (KeyPackLattice != keyLattice) wantKey = keyLattice;
            Sequencer.Begin(w.KeyUt, w.Buffer);
            Sequencer.RasterStepMaxMs = maxMs;
            if (Sequencer.Complete) return none;
            RdfGridStep s = Sequencer.Next(packReady);
            // joint1 (D-GF-97 with A3 H5): a step that uploads its pack is cut to what maxMs leaves after the upload, else a step cut to the
            // full maxMs would be deferred on its upload every time (Next is idempotent until Dispatched: asked again with the smaller cap)
            if (s.Kind == RdfGridStepKind.Raster && s.UploadPack && StepMs(s) > maxMs)
            {
                Sequencer.RasterStepMaxMs = maxMs - UploadMs(s);
                s = Sequencer.Next(packReady);
            }
            if (s.Kind != RdfGridStepKind.None && s.Kind != RdfGridStepKind.WaitPack && StepMs(s) > maxMs)
            {
                Deferred = true;
                return none;
            }
            if (s.Kind == RdfGridStepKind.Raster && s.UploadPack) FillUpload(s.RasterIndex);
            return s;
        }

        // the last Next held its step back: it did not fit maxMs
        internal bool Deferred { get; private set; }

        // A3 H5 (rev 4 B2): the raster pack's upload (RdfGridGpu.Upload: the TC records and the stripped slot, SetData on the main thread)
        // is part of its raster step's cost; booked with the step at the measured upload rate (StagedStart.UploadMs)
        internal const long PackUploadBytes = ((long)RdfGridRaster.TcFloat4 + RdfPackLayout.SlotFloat4) * 16;

        internal static double UploadMs(RdfGridStep s)
        {
            return s.Kind == RdfGridStepKind.Raster && s.UploadPack ? DensityField.Host.StagedStart.UploadMs(PackUploadBytes) : 0.0;
        }

        // a step's estimate with its upload (the host books this, RdfGridHostCore.Next defers on it)
        internal double StepMs(RdfGridStep s) { return Sequencer.EstimateMs(s) + UploadMs(s); }

        private bool PackReady(long index) { return HavePack(LatticeOfRaster(index)); }

        // the pack of lattice index li is in the table (taken from the worker, or built here without one); false: asked for, not there yet
        private bool HavePack(long li)
        {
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

        // The full snapshot slot of the keyframe at keyUt is in KeyPackFloats (true), or asked for (false; the worker builds it). Kept in the
        // pack table until the keyframe's newest raster uploads it (no second build).
        internal bool KeyPackReady(double keyUt)
        {
            long li = PackOf(keyUt);
            if (KeyPackLattice == li) return true;
            wantKey = li;
            if (!HavePack(li)) return false;
            CopyKeyPack(packs[li]);
            return true;
        }

        private void CopyKeyPack(RdfPackedSnapshot p)
        {
            Array.Copy(p.Data, KeyPackFloats, KeyPackFloats.Length);
            KeyPackLattice = p.Lattice;
            KeyPackFits = p.Fits;
        }

        // whether the key snapshot fitted the caps (a refused regime pass otherwise, never a truncated one)
        internal bool KeyPackFits { get; private set; }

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
            if (li == wantKey && KeyPackLattice != li) CopyKeyPack(p);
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
