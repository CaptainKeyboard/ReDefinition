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
        // Trace (GPF-1 item 1, D-GF-33): [First, First + Count) is a slice of the round's input work list (entries, not trajectory ids);
        // RoundEnd: the round's last slice (the host swaps the lists after it)
        internal bool RoundEnd;
    }

    // THE RASTER RING (engine-free): slot = raster index mod Size; per slot the index it holds and the raster ITEMS dispatched for it (a
    // cursor: the steps of one raster may differ in size, D-GF-97). A raster is READY when all its Items are dispatched (GPU order: every
    // later dispatch sees it).
    internal sealed class RdfRasterRing
    {
        // the items of one raster: 3 levels x RasterTexels (the kernel RdfGridRaster's item range)
        internal const int Items = 3 * RdfGrid.RasterTexels;
        internal readonly int Size;
        private readonly long[] held;
        private readonly int[] done;

        internal RdfRasterRing(int size)
        {
            if (size < 1) throw new ArgumentOutOfRangeException("size");
            Size = size;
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
            return held[s] == index && done[s] >= Items;
        }

        // the items already dispatched for index (-1: the slot holds another raster or nothing)
        internal int ItemsDone(long index)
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

        // a step over [first, first + count) of index was dispatched (the steps of a raster come in item order)
        internal void StepDone(long index, int first, int count)
        {
            int s = SlotOf(index);
            if (held[s] == index && first == done[s]) done[s] = Math.Min(Items, first + Math.Max(0, count));
        }
    }

    // THE KEYFRAME BUILD SEQUENCE of the gridded RDF (engine-free; RdfGridGpu runs it). For the keyframe RdfKeyframePlan hands out (a plan
    // made with ONE slice: the whole keyframe is one work item, Completed once the sequence ends):
    //   1. every raster of the keyframe's window that the ring does not hold READY: its pack (worker) is uploaded, then steps over its
    //      3 x RasterTexels items, each as large as RasterStepMaxMs and the dispatch bar allow by the raster cost model (D-GF-97 / 98; one
    //      rule on every path); one raster at a time (one staging slot);
    //   2. Init over all trajectories (InitSlices dispatches);
    //   3. Trace rounds over the ACTIVE trajectories (RdfGridGpu's compacted work list; the step's First / Count name the whole set and
    //      are not read by the trace), each <= Budget iterations per trajectory, Budget = clamp(IterationBudget / active, 1,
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
        // P21 (D-P21-6 (1)): after MOD's column read (keyframe 28.1 -> 33.8 ms measured, p21-t2g) a 500 000-iteration dispatch reached
        // 0.517 ms; the budget is scaled by 28.1 / 33.8 (416 000) and rounded down to 400 000 [CLAUDE] for margin under 0.5 ms
        // D-GF-49 (draft B4): init 1 -> 4 slices so a step stays <= B / 4 at B 0.5 ms (0.083 ms est.) and fits the lowest pose's B ~0.13 ms.
        // (D-GF-49 also cut the raster 6 -> 24 slices on a model that took slicing as free; D-GF-97 replaces the fixed count: RasterStepMs)
        internal const int DefaultInitSlices = 4, DefaultUpsampleSlices = 2;
        // the slice counts the step costs below were measured at
        internal const int MeasuredInitSlices = 1, MeasuredUpsampleSlices = 2;
        internal const int DefaultIterationBudget = 400000, DefaultMaxIterations = 32;
        // [PLAN P2-v4 8] THE DISPATCH BAR: no generator dispatch above 0.5 ms GPU, cold or steady (the players' i1.gpu.dispatch_max_ms and
        // rdfgrid.gpu.dispatch_max_ms bars); every step's estimate stays within it, whatever the caller's budget. ONE step rule for every
        // path (D-GF-98 revised: fewer, larger raster steps on a first load bought nothing - 3 steps 2.024 ms, 6 steps 2.013 ms per raster).
        // Steps are SIZED below it by the measured run-to-run spread of their maxima, per kind (RasterStepTargetMs, DefaultTraceSlice)
        internal const double DispatchBarMs = 0.5;
        // GPF-1 item 1 (D-GF-33): a round over the active work list runs in SLICES of at most TraceSlice list entries; the budget per
        // trajectory is IterationBudget / min(active, TraceSlice) (4 at full slices). Measured at 532 512 trajectories (rdf-res-cost,
        // gpf1-512-rdfcost2): one whole-list pass of one iteration per trajectory took up to 1.42 ms (the 192 B state read and written per
        // pass); slices of 100 000 x 4 iterations measured keyframe 160.7 ms (trace 149.8 ms in 576 dispatches, max 0.546 ms;
        // gpf1-512-rdfcost3).
        // THE SLICE (D-GF-98, sizing below the bar by the measured spread): the trace dispatch maximum of a full slice (4 iterations) in the
        // two barred scenes (game-like load), as ms per entry-iteration (the slice changed between the runs), 12 repeats:
        //   p20b cold / steady:  0ae21b89 (89 285) 0.5079 / 0.5095; bc21b984 (89 285) 0.4985 / 0.5055; 73bfc0da (87 706) 0.4966 / 0.5079;
        //                        916fdbe4 (85 002) 0.4922 / 0.4905
        //   rdf-grid-gates:      0ae21b89 (89 285) 0.5079; bc21b984 (89 285) 0.5089; 916fdbe4 (85 002) cold 0.5077 / steady 0.4902
        // -> rates 1.3958e-6 .. 1.4932e-6: spread max / min = 1.0698, mean 1.4330e-6. The slice puts the MEAN within bar / spread:
        // floor(0.5 / 1.0698 / (4 x 1.4330e-6)) = 81 542 (at the highest rate 0.487 ms). Note: 85 002 lowered the maxima only ~2 % against
        // 89 285 (-4.8 % entries), so a fixed part may take some of the reduction; the next run shows it
        internal const int TraceFullSliceIterations = 4;
        internal static readonly double[] TraceMaxMsRepeats = { 0.5079, 0.5095, 0.4985, 0.5055, 0.4966, 0.5079, 0.4922, 0.4905, 0.5079, 0.5089, 0.5077, 0.4902 };
        internal static readonly int[] TraceEntriesRepeats = { 89285, 89285, 89285, 89285, 87706, 87706, 85002, 85002, 89285, 89285, 85002, 85002 };
        internal static readonly double TraceRateMeanMs = MeanRate(), TraceSpread = MaxRate() / MinRate();
        internal static readonly int DefaultTraceSlice = (int)(DispatchBarMs / TraceSpread / (TraceFullSliceIterations * TraceRateMeanMs));

        private static double RateOf(int i) { return TraceMaxMsRepeats[i] / (TraceFullSliceIterations * (double)TraceEntriesRepeats[i]); }

        private static double MeanRate()
        {
            double s = 0.0;
            for (int i = 0; i < TraceMaxMsRepeats.Length; i++) s += RateOf(i);
            return s / TraceMaxMsRepeats.Length;
        }

        private static double MaxRate()
        {
            double m = 0.0;
            for (int i = 0; i < TraceMaxMsRepeats.Length; i++) m = Math.Max(m, RateOf(i));
            return m;
        }

        private static double MinRate()
        {
            double m = double.MaxValue;
            for (int i = 0; i < TraceMaxMsRepeats.Length; i++) m = Math.Min(m, RateOf(i));
            return m;
        }
        internal int TraceSlice = DefaultTraceSlice;
        // the round's slice size, iteration budget and active upper bound, latched at its first slice (GPF-1-ITEM1-CHECK F3: a TraceSlice
        // changed mid-round must not skip or double list entries); the round's cursor (the next list entry)
        private int roundCursor, roundBudget, roundSliceSize = 1;
        internal int RoundActive { get; private set; }
        // D-GF-49 (rev 4 B4): the largest estimated ms of the NEXT trace step (the host's pot: <= B / 4 and <= what is left); a step takes
        // entries = floor(TraceStepMaxMs / (budget x TraceMsPerEntryIteration)), at least the floor's entries, at most the round's slice
        // size. The cursor walks the list, so a size changed between steps of a round neither skips nor doubles entries (the iteration
        // budget stays latched per round). Infinity: full slices (the players)
        internal double TraceStepMaxMs = double.PositiveInfinity;
        // [CLAUDE] GF-BUGS-4 check F5: the floor in ESTIMATED MS, not entries (rev 4 B4 "floor 4 500 (~0.025 ms)": 4 317 entries at budget
        // 4, 539 in a tail round's budget 32, at D-GF-98's trace estimate), so a floor step costs the same in every round; dispatch overhead unmeasured (check R13 / F12)
        internal const double MinTraceStepMs = 0.025;
        // the floor the host allows (<= MinTraceStepMs and <= the spender's whole share of B: a floor step never exceeds B and never stalls
        // a keyframe at a small B); a floor step has at least one entry
        internal double TraceStepFloorMs = MinTraceStepMs;

        // the floor's entries at an iteration budget (at least one; its estimate never above the floor ms)
        internal int TraceFloorEntries(int budget)
        {
            double floorMs = Math.Max(0.0, Math.Min(MinTraceStepMs, TraceStepFloorMs));
            return (int)Math.Max(1.0, Math.Floor(floorMs / (Math.Max(1, budget) * TraceMsPerEntryIteration) + 1e-9));
        }

        // GPF-1-ITEM1-CHECK F1: the ESTIMATED GPU ms of a step, so the host can dispatch several steps per frame inside its budget (one step per
        // frame made a 512 keyframe ~650 frames: R0 kept pace only to ~46x at 50 fps). [MEASURED] rdf-res-cost gpf1-512-rdfcost3 (512):
        // init 0.33, upsample 0.04 ms. Trace (D-GF-98, the current kernel): the step ESTIMATE is the highest measured rate of the repeats
        // above (0.5077 ms at 85 002 entries x 4, rdf-grid-gates cold on 916fdbe4: 1.4932e-6 ms per entry-iteration, state traffic included;
        // the GPF-1 figure was 1.4e-6); entries past the round's active upper bound cost nothing
        internal const double InitStepMs = 0.33, UpsampleStepMs = 0.04;
        internal static readonly double TraceMsPerEntryIteration = MaxRate();

        // D-GF-97 / D-GF-98 THE RASTER COST MODEL, fitted to EVERY measured point (A4500, raster 128, the generator code of joint1, GEN-1
        // included; rdf-res-cost rc.key.raster_ms / rc.cold.raster_ms, the mean GPU ms of one whole raster):
        //   3 steps 2.024 (73bfc0da) | 4 steps 1.933 (0ae21b89) | 6 steps 2.006 (bc21b984), 2.013 (73bfc0da) | 24 steps 3.782 (joint1 5def16eb)
        //   (atmo/s0 5732ca13 before GEN-1: 24 steps 3.58; older code, not in the fit)
        // From 3 to 6 steps the raster costs the same within 4.5 % (no trend: 3 steps is not cheaper than 6); at 24 steps it is 1.9 x. So a
        // raster is WORK-BOUND at few steps, W = the mean of the 3-6 points (1.994 ms), and DISPATCH-BOUND at many, where every dispatch costs
        // at least one partial wave d = 3.782 / 24 = 0.1576 ms: RasterMs(n) = max(W, n x d) (the two meet at n ~12.7; no point measured
        // between 6 and 24). The model claims no gain from fewer than ~12 steps, because none was measured. (D-GF-97's linear n x o + W fits
        // claimed 1.84 ms at 3 steps; measured 2.024.)
        internal static readonly int[] RasterMeanSteps = { 3, 4, 6, 6, 24 };
        internal static readonly double[] RasterMeanMs = { 2.024, 1.933, 2.006, 2.013, 3.782 };
        // the work-bound and the per-dispatch part (derived from the points above)
        internal static readonly double RasterWorkMs = MeanOfFewSteps(),
            RasterDispatchMs = RasterMeanMs[RasterMeanMs.Length - 1] / RasterMeanSteps[RasterMeanSteps.Length - 1];
        //   the STEP MAXIMUM (p20b-i1-parity, the bar i1.gpu.dispatch_max_ms is taken there; game-like load, after the clock ramp), share =
        //   1 / steps, the RASTER kind's cold maximum per run: 24 steps 0.220 (joint1, no load) | 6 steps 0.4803 (bc21b984) | 4 steps 0.655
        //   (0ae21b89) | 3 steps 0.8457 (73bfc0da): least squares max = oMax + WMax x share -> oMax 0.127 ms, WMax 2.137 ms; a step's
        //   ESTIMATE (as every step estimate here, a maximum: the pot's booking and the bar). (916fdbe4 fitted 0.4985 at 6 steps: that row
        //   was the trace, not the raster)
        internal static readonly double[] RasterMaxShare = { 1.0 / 24, 1.0 / 6, 1.0 / 4, 1.0 / 3 };
        internal static readonly double[] RasterMaxMs = { 0.220, 0.4803, 0.655, 0.8457 };
        internal static readonly double RasterWorkMaxMs = MaxSlope(), RasterDispatchMaxMs = MaxIntercept();
        //   THE SIZING TARGET (D-GF-98): the 6-step raster maximum repeated in the barred scenes (game-like load): p20b cold / steady
        //   bc21b984 0.4803 / 0.4022, 73bfc0da steady 0.4002, 916fdbe4 0.4782 / 0.3942, rdf-grid-gates 916fdbe4 0.3932 -> spread max / min
        //   = 1.2215; a raster step is sized so the fit stays within bar / spread = 0.409 ms -> 8 steps (est. 0.400 ms; cost flat to ~12.7)
        internal static readonly double[] RasterStepMaxRepeats = { 0.4803, 0.4022, 0.4002, 0.4782, 0.3942, 0.3932 };
        internal static readonly double RasterSpread = Max(RasterStepMaxRepeats) / Min(RasterStepMaxRepeats);
        internal static readonly double RasterStepTargetMs = DispatchBarMs / RasterSpread;

        private static double Max(double[] v)
        {
            double m = double.MinValue;
            foreach (double x in v) m = Math.Max(m, x);
            return m;
        }

        private static double Min(double[] v)
        {
            double m = double.MaxValue;
            foreach (double x in v) m = Math.Min(m, x);
            return m;
        }

        private static double MeanOfFewSteps()
        {
            double s = 0.0;
            int n = 0;
            for (int i = 0; i < RasterMeanSteps.Length; i++)
                if (RasterMeanSteps[i] <= 6)
                {
                    s += RasterMeanMs[i];
                    n++;
                }
            return s / n;
        }

        private static double MaxSlope()
        {
            double mx = 0.0, my = 0.0;
            for (int i = 0; i < RasterMaxShare.Length; i++)
            {
                mx += RasterMaxShare[i] / RasterMaxShare.Length;
                my += RasterMaxMs[i] / RasterMaxShare.Length;
            }
            double sxy = 0.0, sxx = 0.0;
            for (int i = 0; i < RasterMaxShare.Length; i++)
            {
                sxy += (RasterMaxShare[i] - mx) * (RasterMaxMs[i] - my);
                sxx += (RasterMaxShare[i] - mx) * (RasterMaxShare[i] - mx);
            }
            return sxy / sxx;
        }

        private static double MaxIntercept()
        {
            double mx = 0.0, my = 0.0;
            for (int i = 0; i < RasterMaxShare.Length; i++)
            {
                mx += RasterMaxShare[i] / RasterMaxShare.Length;
                my += RasterMaxMs[i] / RasterMaxShare.Length;
            }
            return my - MaxSlope() * mx;
        }

        // the estimated (maximum) GPU ms of a raster step over count items
        internal static double RasterStepMs(int count)
        {
            return RasterDispatchMaxMs + RasterWorkMaxMs * Math.Max(0, count) / RdfRasterRing.Items;
        }

        // the most items one raster step may take within ms (0: not even one item fits)
        internal static int RasterItemsWithin(double ms)
        {
            if (!(ms > RasterDispatchMaxMs)) return 0;
            if (double.IsInfinity(ms)) return RdfRasterRing.Items;
            return (int)Math.Min(RdfRasterRing.Items, Math.Floor((ms - RasterDispatchMaxMs) / RasterWorkMaxMs * RdfRasterRing.Items + 1e-9));
        }

        // THE SLICE COUNT FROM THE BUDGET: the dispatches a whole raster takes when every step may cost capMs (and at most the sizing target
        // bar / spread, RasterStepTargetMs): the fewest that fit, equal in size (0: no step fits)
        internal static int RasterDispatchesWithin(double capMs)
        {
            int fit = RasterItemsWithin(Math.Min(capMs, RasterStepTargetMs));
            return fit < 1 ? 0 : (RdfRasterRing.Items + fit - 1) / fit;
        }

        // the mean GPU ms of one raster built in n dispatches: work-bound W at few steps, one partial wave d per dispatch at many
        internal static double RasterMs(int dispatches) { return Math.Max(RasterWorkMs, dispatches * RasterDispatchMs); }

        // the size of the next raster step: the most the step may cost (the host's pot: what the frame has left; infinity: the players),
        // always within the sizing target (bar / measured spread). Set before Next (RdfGridHostCore.Next); never changes a result (the raster
        // is pure per item)
        internal double RasterStepMaxMs = double.PositiveInfinity;

        // the items of the next step of a raster with `left` items to go: the rest cut into the fewest equal steps that fit the cap (one
        // item when none fits: the host then defers it, its estimate is above the cap)
        internal int RasterStepItems(int left)
        {
            int fit = RasterItemsWithin(Math.Min(RasterStepMaxMs, RasterStepTargetMs));
            if (fit < 1) return Math.Min(1, left);
            int n = (left + fit - 1) / fit;
            return (left + n - 1) / n;
        }

        internal double EstimateMs(RdfGridStep s)
        {
            switch (s.Kind)
            {
                case RdfGridStepKind.Raster: return RasterStepMs(s.Count);
                // linear in the items of a slice (the measured slice max scaled by the slice counts)
                case RdfGridStepKind.Init: return InitStepMs * MeasuredInitSlices / InitSlices;
                case RdfGridStepKind.Upsample: return UpsampleStepMs * MeasuredUpsampleSlices / UpsampleSlices;
                case RdfGridStepKind.Trace:
                {
                    int entries = Math.Max(0, Math.Min(s.Count, RoundActive - s.First));
                    return entries * (double)s.Budget * TraceMsPerEntryIteration;
                }
                default: return 0.0;
            }
        }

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

        internal RdfGridSequencer(RdfSchedule schedule, int initSlices = DefaultInitSlices, int upsampleSlices = DefaultUpsampleSlices,
            int iterationBudget = DefaultIterationBudget, int maxIterations = DefaultMaxIterations)
        {
            if (initSlices < 1 || upsampleSlices < 1 || iterationBudget < 1 || maxIterations < 1) throw new ArgumentOutOfRangeException("initSlices");
            Schedule = schedule;
            RastersPerKeyframe = RdfGrid.RastersPerKeyframe(schedule);
            Ring = new RdfRasterRing(RdfGrid.RingSize(schedule));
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
            keyIndex = RdfGrid.KeyIndex(ut, Schedule);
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
                        int done = Ring.ItemsDone(index);
                        if (done <= 0 || staged != index)
                        {
                            // a new raster (or one whose pack left the staging slot): upload its pack, item 0
                            if (!packReady(index))
                            {
                                w.Kind = RdfGridStepKind.WaitPack;
                                return w;
                            }
                            w.UploadPack = true;
                            done = 0;
                        }
                        w.Kind = RdfGridStepKind.Raster;
                        w.First = done;
                        w.Count = RasterStepItems(RdfRasterRing.Items - done);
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
                    if (roundCursor == 0)
                    {
                        // a new round: its slices cover the active upper bound (the GPU's list count is at most that: a later read of the
                        // finished counter can only be higher); slices past the list's count end at once on the GPU
                        int active = Math.Max(1, RdfGrid.Trajectories - finished);
                        int slice = Math.Max(1, TraceSlice);
                        roundSliceSize = slice;
                        RoundActive = active;
                        roundBudget = Math.Max(1, Math.Min(MaxIterations, IterationBudget / Math.Min(active, slice)));
                    }
                    int count = roundSliceSize;
                    if (!double.IsInfinity(TraceStepMaxMs))
                    {
                        double fit = Math.Floor(Math.Max(0.0, TraceStepMaxMs) / (roundBudget * TraceMsPerEntryIteration));
                        count = (int)Math.Min(roundSliceSize, Math.Max(Math.Min(TraceFloorEntries(roundBudget), roundSliceSize), fit));
                    }
                    w.Kind = RdfGridStepKind.Trace;
                    w.First = roundCursor;
                    w.Count = count;
                    w.Budget = roundBudget;
                    w.RoundEnd = roundCursor + count >= RoundActive;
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
                    Ring.StepDone(w.RasterIndex, w.First, w.Count);
                    break;
                case RdfGridStepKind.Init:
                    if (stage != Stage.Init) return;
                    if (++slice >= InitSlices)
                    {
                        stage = Stage.Trace;
                        finished = 0;
                        roundCursor = 0;
                    }
                    break;
                case RdfGridStepKind.Trace:
                    if (stage != Stage.Trace) return;
                    roundCursor = w.RoundEnd ? 0 : w.First + w.Count;
                    break;
                case RdfGridStepKind.Upsample:
                    if (stage != Stage.Upsample) return;
                    if (++slice >= UpsampleSlices) stage = Stage.Complete;
                    break;
            }
        }
    }
}
