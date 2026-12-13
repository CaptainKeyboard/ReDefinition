using System;

namespace ReDefinition.Atmospheres.Moisture
{
    internal enum RdfGridStepKind
    {
        None = 0,
        // a raster's snapshot pack is not there yet (the host asks its worker); nothing is dispatched
        WaitPack,
        Raster,
        Init,
        Trace,
        Upsample,
    }

    // ONE DISPATCH of the gridded keyframe build (at most one per frame; P2-v4 8 "<= 0.5 ms any frame")
    internal struct RdfGridStep
    {
        internal RdfGridStepKind Kind;
        // Raster / WaitPack: the raster index and its ring slot; UploadPack: the host uploads the raster's pack (TC records + the stripped
        // slot) before this dispatch
        internal long RasterIndex;
        internal int RingSlot;
        internal bool UploadPack;
        // the item range [First, First + Count) (raster items, trajectories or grid-L0 texels)
        internal int First, Count;
        // Trace: loop iterations per trajectory in this dispatch
        internal int Budget;
        // Raster: the slice is INTERLEAVED, items First, First + Stride, First + 2 Stride, ... (Count of them). A raster's cost is not
        // uniform over its texels (texels near many systems cost more; rdf-grid-gates 12-13: contiguous slices 0.59-0.67 ms where the
        // steady mean is 0.16 ms, with 6 and with 12 slices alike), so every slice takes every Stride-th item and carries an equal share
        // of the expensive regions. Every texel is computed independently, so the result does not depend on the slicing.
        internal int Stride;
    }

    // THE RASTER RING (engine-free): slot = raster index mod Size; per slot the index it holds and the raster slices dispatched for it. A
    // raster is READY when all its slices are dispatched (GPU order: every later dispatch sees it).
    internal sealed class RdfRasterRing
    {
        internal readonly int Size, Slices;
        private readonly long[] held;
        private readonly int[] done;

        internal RdfRasterRing(int size, int slices)
        {
            if (size < 1 || slices < 1) throw new ArgumentOutOfRangeException("size");
            Size = size;
            Slices = slices;
            held = new long[size];
            done = new int[size];
            Reset();
        }

        internal void Reset()
        {
            for (int i = 0; i < Size; i++)
            {
                held[i] = long.MinValue;
                done[i] = 0;
            }
        }

        internal int SlotOf(long index) { return RdfGrid.RingSlot(index, Size); }

        internal bool Ready(long index)
        {
            int s = SlotOf(index);
            return held[s] == index && done[s] >= Slices;
        }

        // the slices already dispatched for index (-1: the slot holds another raster or nothing)
        internal int SlicesDone(long index)
        {
            int s = SlotOf(index);
            return held[s] == index ? done[s] : -1;
        }

        internal long HeldAt(int slot) { return held[slot]; }

        internal void Begin(long index)
        {
            int s = SlotOf(index);
            held[s] = index;
            done[s] = 0;
        }

        internal void SliceDone(long index)
        {
            int s = SlotOf(index);
            if (held[s] == index && done[s] < Slices) done[s]++;
        }
    }

    // THE KEYFRAME BUILD SEQUENCE of the gridded RDF (engine-free; RdfGridGpu runs it). For the keyframe RdfKeyframePlan hands out (a plan
    // made with ONE slice: the whole keyframe is one work item, Completed once the sequence ends):
    //   1. every raster of the keyframe's window that the ring does not hold READY: its pack (worker) is uploaded, then RasterSlices
    //      dispatches over its 3 x RasterTexels items; one raster at a time (one staging slot);
    //   2. Init over all trajectories (InitSlices dispatches);
    //   3. Trace rounds over all trajectories, each <= Budget iterations per trajectory, Budget = clamp(IterationBudget / active, 1,
    //      MaxIterations) with active = trajectories not yet seen finished (the host's asynchronous read of the finished counter);
    //      until the counter reads all finished (a later read can only be higher; dispatches after the end are no-ops);
    //   4. Upsample over grid L0 (UpsampleSlices dispatches); then the keyframe is complete.
    // PURITY: the dispatch pattern (slices, budgets, read latency, interruptions) never changes a result: rasters are functions of their
    // snapshot, every trace iteration a function of the stored state, the upsample of the node values.
    internal sealed class RdfGridSequencer
    {
        // [CLAUDE] defaults, to be set from the rdf-grid-gates timing (each dispatch <= 0.5 ms); none of them changes a result. Basis: a point
        // raster measured 0.12 ms GPU (P2-v4 8), the area-mean raster evaluates 9 sub-points (~1.1 ms, not timed) -> 6 slices ~0.18 ms; the
        // keyframe measured 28.1 ms for ~41 M trajectory iterations (~0.69 ns each) -> 500 000 iterations ~0.35 ms per dispatch; the cap on
        // iterations per trajectory bounds the latency-bound tail rounds (few active trajectories).
        internal const int DefaultRasterSlices = 6, DefaultInitSlices = 1, DefaultUpsampleSlices = 2;
        internal const int DefaultIterationBudget = 500000, DefaultMaxIterations = 32;

        private enum Stage
        {
            Idle,
            Rasters,
            Init,
            Trace,
            Upsample,
            Complete,
        }

        internal readonly RdfSchedule Schedule;
        internal readonly RdfRasterRing Ring;
        internal readonly int RastersPerKeyframe, InitSlices, UpsampleSlices;
        // the trace's dispatch pattern; may change at any time (never a result: the split is pure)
        internal int IterationBudget, MaxIterations;
        private Stage stage = Stage.Idle;
        private double keyUt = double.NaN;
        private int buffer = -1;
        private long keyIndex;
        private int slice, finished;
        // the raster whose pack is in the staging slot (long.MinValue: none)
        private long staged = long.MinValue;

        internal RdfGridSequencer(RdfSchedule schedule, int rasterSlices = DefaultRasterSlices, int initSlices = DefaultInitSlices,
            int upsampleSlices = DefaultUpsampleSlices, int iterationBudget = DefaultIterationBudget, int maxIterations = DefaultMaxIterations)
        {
            if (initSlices < 1 || upsampleSlices < 1 || iterationBudget < 1 || maxIterations < 1) throw new ArgumentOutOfRangeException("initSlices");
            Schedule = schedule;
            RastersPerKeyframe = RdfGrid.RastersPerKeyframe(schedule);
            Ring = new RdfRasterRing(RdfGrid.RingSize(schedule), rasterSlices);
            InitSlices = initSlices;
            UpsampleSlices = upsampleSlices;
            IterationBudget = iterationBudget;
            MaxIterations = maxIterations;
        }

        internal double KeyUt { get { return keyUt; } }
        internal int Buffer { get { return buffer; } }
        internal bool Complete { get { return stage == Stage.Complete; } }
        internal bool Tracing { get { return stage == Stage.Trace; } }
        internal int Finished { get { return finished; } }

        // the item range of slice s of n over count items
        // slice s of n over count items, interleaved: items s, s + n, s + 2n, ... (every item in exactly one slice)
        internal static void InterleavedRange(int count, int n, int s, out int first, out int len, out int stride)
        {
            first = s;
            stride = n;
            len = s < count ? (count - s + n - 1) / n : 0;
        }

        internal static void SliceRange(int count, int n, int s, out int first, out int len)
        {
            first = (int)((long)count * s / n);
            len = (int)((long)count * (s + 1) / n) - first;
        }

        // Drops everything (a cut): the ring and the current keyframe
        internal void Reset()
        {
            Ring.Reset();
            stage = Stage.Idle;
            keyUt = double.NaN;
            buffer = -1;
            staged = long.MinValue;
        }

        // The keyframe to build (from RdfKeyframePlan.Update); a different one restarts the sequence (built rasters are kept)
        internal void Begin(double ut, int buf)
        {
            if (ut == keyUt && buf == buffer && stage != Stage.Idle) return;
            keyIndex = RdfGrid.KeyIndex(ut);
            keyUt = ut;
            buffer = buf;
            stage = Stage.Rasters;
            slice = 0;
            finished = 0;
        }

        // The host's read of the finished counter after some trace dispatch of THIS keyframe's current init (monotone)
        internal void Observed(int finishedCount)
        {
            if (stage == Stage.Trace && finishedCount > finished) finished = Math.Min(finishedCount, RdfGrid.Trajectories);
        }

        // The next dispatch (None: nothing to do). packReady(index): the host has the raster's pack.
        internal RdfGridStep Next(Func<long, bool> packReady)
        {
            var w = new RdfGridStep();
            switch (stage)
            {
                case Stage.Rasters:
                {
                    for (int k = 0; k < RastersPerKeyframe; k++)
                    {
                        long index = keyIndex - k;
                        if (Ring.Ready(index)) continue;
                        w.RasterIndex = index;
                        w.RingSlot = Ring.SlotOf(index);
                        int done = Ring.SlicesDone(index);
                        if (done <= 0 || staged != index)
                        {
                            // a new raster (or one whose pack left the staging slot): upload its pack, slice 0
                            if (!packReady(index))
                            {
                                w.Kind = RdfGridStepKind.WaitPack;
                                return w;
                            }
                            w.UploadPack = true;
                            done = 0;
                        }
                        w.Kind = RdfGridStepKind.Raster;
                        InterleavedRange(3 * RdfGrid.RasterTexels, Ring.Slices, done, out w.First, out w.Count, out w.Stride);
                        return w;
                    }
                    stage = Stage.Init;
                    slice = 0;
                    goto case Stage.Init;
                }
                case Stage.Init:
                    w.Kind = RdfGridStepKind.Init;
                    SliceRange(RdfGrid.Trajectories, InitSlices, slice, out w.First, out w.Count);
                    return w;
                case Stage.Trace:
                {
                    if (finished >= RdfGrid.Trajectories)
                    {
                        stage = Stage.Upsample;
                        slice = 0;
                        goto case Stage.Upsample;
                    }
                    int active = RdfGrid.Trajectories - finished;
                    w.Kind = RdfGridStepKind.Trace;
                    w.First = 0;
                    w.Count = RdfGrid.Trajectories;
                    w.Budget = Math.Max(1, Math.Min(MaxIterations, IterationBudget / Math.Max(1, active)));
                    return w;
                }
                case Stage.Upsample:
                    w.Kind = RdfGridStepKind.Upsample;
                    SliceRange(ReDefinition.Atmospheres.BodyParameters.L0Cube.Count, UpsampleSlices, slice, out w.First, out w.Count);
                    return w;
                default:
                    return w;
            }
        }

        // The host dispatched step w (in the order Next gave it)
        internal void Dispatched(RdfGridStep w)
        {
            switch (w.Kind)
            {
                case RdfGridStepKind.Raster:
                    if (w.UploadPack)
                    {
                        Ring.Begin(w.RasterIndex);
                        staged = w.RasterIndex;
                    }
                    Ring.SliceDone(w.RasterIndex);
                    break;
                case RdfGridStepKind.Init:
                    if (stage != Stage.Init) return;
                    if (++slice >= InitSlices)
                    {
                        stage = Stage.Trace;
                        finished = 0;
                    }
                    break;
                case RdfGridStepKind.Upsample:
                    if (stage != Stage.Upsample) return;
                    if (++slice >= UpsampleSlices) stage = Stage.Complete;
                    break;
            }
        }
    }
}
