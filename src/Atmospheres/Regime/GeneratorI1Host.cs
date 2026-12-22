using System;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres.Regime
{
    // THE GENERATOR'S I1 ON THE GAME PATH (S0 P20b; D-P20-1 "the game host on the generator's I1"; D-RDF-4 condition 1): the keyframe plan
    // (RdfKeyframePlan, one slice = one keyframe), the gridded RDF (RdfGridGpu) WITH the snapshot worker, and the regime pass (RegimeI1Gpu)
    // that writes the I1 keyframe from the RDF RH of the same UT. Per Frame: AT MOST ONE DISPATCH (an RDF step, or a regime slice once the
    // RDF keyframe is complete and the key snapshot is there); the plan's keyframe turns Ready only after its last regime slice, so a reader
    // (TryBracket) never sees a partial I1.
    // SOLE-OWNER RULE (P20A-CHECK C5a): the worker owns its OWN Skeleton of the body (Skeleton.At of that instance only on the worker thread);
    // this host never calls Skeleton.At on the main thread (RdfGridGpu gets the skeleton only for the no-worker path, which it does not use).
    // Prefetch: the worker builds the packs of the keyframe being built and of the keyframe after it (one new raster) ahead of the raster
    // stage. CPU per frame: the plan, the sequence and the pack takes; allocation-free in steady state (P20bHostTests).
    internal sealed class GeneratorI1Host : IDisposable, II1KeySource
    {
        // [CLAUDE] packs asked for ahead of the raster stage (the worker builds ~6 ms each; a cold keyframe needs 113)
        internal const int PrefetchAhead = 16;

        private readonly Skeleton.Skeleton workerSkeleton;
        private readonly RdfSnapshotWorker worker;
        internal readonly RdfGridGpu Rdf;
        internal readonly RegimeI1Gpu Regime;
        internal readonly RdfKeyframePlan Plan;

        // rows: keyframes made Ready, frames that waited for the key snapshot, frames whose regime pass was refused for an overflowed key
        // snapshot (the plan then holds the last ready bracket)
        internal int KeyframesReady { get; private set; }
        internal int KeyPackWaits { get; private set; }
        internal int KeyPackOverflows { get; private set; }
        // THE CELL ROWS (P22 round 2, D-P20-3 (2) "an overflow row"): frames that waited for the keyframe's alive cell list, and the
        // keyframes REFUSED because their list (cells and systems) exceeded WeatherCellList.Capacity or its tile index exceeded
        // CellSteeringPack.ItemCapacity (never a cut list; the plan holds the last ready bracket, as for KeyPackFits)
        internal int KeyCellWaits { get; private set; }
        internal int KeyCellOverflows { get; private set; }
        // the alive deep cells of the last refused keyframe's list (its overflow and item overflow), information
        internal int LastCellOverflow { get; private set; }

        // the keyframe's alive cell list (P22 round 2; P2-v4 4.0 point 4: identical in every class): built off the main thread by a worker
        // that owns its own Skeleton of the body (the sole-owner rule), a frame per key UT (WarpTierBuilder: the snapshot at the key UT, the
        // list WeatherCellList.At, its pack at grid L0)
        private WarpTierWorker cellWorker;
        private WarpTierFrame cellFrame;
        private double cellRequested = double.NaN, cellRefusedUt = double.NaN;
        internal int SnapshotsBuilt { get { return worker.Built; } }
        // D-OPT-1 (k20's warp pass): the worker CPU spent since the start (ms): the snapshot packs and the key cell lists taken
        private double cellMsTotal;
        internal double WorkerMsTotal { get { return worker.BuildMsTotal + cellMsTotal; } }
        internal int PackOverflows { get { return Rdf.PackOverflows; } }
        // the last frame's dispatch: 0 none, 1 RDF, 2 regime
        internal int LastDispatch { get; private set; }

        // records: RegimeI1Gpu's 120 B I1 records besides the packed state (false in the game)
        // D-GF-41: the host's skeletons (the pack pool's, one per worker thread, then the key-cell worker's) - pure C#, built off the main
        // thread (S0FieldHost builds them on a pool thread before it makes the host; the GPU objects stay on the main thread)
        internal static Skeleton.Skeleton[] PrepareSkeletons(SkeletonBody body)
        {
            var all = new Skeleton.Skeleton[RdfSnapshotWorker.PoolThreads + 1];
            for (int i = 0; i < all.Length; i++) all[i] = new Skeleton.Skeleton(body);
            return all;
        }

        // prepared: PrepareSkeletons(body) made earlier (null: made here)
        // stage (GF-BIND, the field host's staged start): the RDF host's and the regime pass's GPU objects and uploads and the key-cell
        // worker go through stage(name, step, MB) in order instead of running here (null: at once); the host is used only after every
        // staged step ran, and Dispose releases what the steps made so far
        internal GeneratorI1Host(ComputeShader rdfCompute, ComputeShader regimeCompute, SkeletonBody body, float lvBodyM, bool records = true,
            Skeleton.Skeleton[] prepared = null, Action<string, Action, double> stage = null)
        {
            if (body == null) throw new ArgumentNullException("body");
            if (prepared == null) prepared = PrepareSkeletons(body);
            if (prepared.Length != RdfSnapshotWorker.PoolThreads + 1) throw new ArgumentException("PoolThreads + 1 skeletons", "prepared");
            if (stage == null) stage = (n, a, mb) => a();
            Plan = new RdfKeyframePlan(body.Lattice, ReDefinition.Atmospheres.BodyParameters.L0Cube.Count, 1);
            workerSkeleton = prepared[0];
            // the pack pool (P10-v4 2.2: cold start on 4 workers; D-P21-1 item 4): one skeleton per worker thread
            var sks = new Skeleton.Skeleton[RdfSnapshotWorker.PoolThreads];
            for (int i = 0; i < sks.Length; i++) sks[i] = prepared[i];
            worker = new RdfSnapshotWorker(sks);
            try
            {
                Rdf = new RdfGridGpu(rdfCompute, body, null, worker, stage: stage);
                // CLEAN-1: the regime pass reads the RDF host's upload of the body's tables (one copy; the RDF host releases them, after
                // the regime pass in Dispose)
                Regime = new RegimeI1Gpu(regimeCompute, body, lvBodyM, RegimeI1Gpu.DefaultSlices, Rdf, records, stage);
                Skeleton.Skeleton cellSkeleton = prepared[RdfSnapshotWorker.PoolThreads];
                stage("generator.cell_worker", () => cellWorker = new WarpTierWorker(cellSkeleton, ReDefinition.Atmospheres.BodyParameters.L0Cube.N,
                    "ReDefinition key cells") { Prefetching = false, CellsOnly = true }, 0.0);
            }
            catch
            {
                if (Regime != null) Regime.Dispose();
                if (Rdf != null) Rdf.Dispose();
                worker.Dispose();
                throw;
            }
        }

        // the alive cell list of the keyframe at keyUt is in cellFrame (true), or asked for (false)
        private bool KeyCellsReady(double keyUt)
        {
            if (cellFrame != null && cellFrame.Ut == keyUt) return true;
            WarpTierFrame f;
            while (cellWorker.TryTake(out f))
            {
                cellMsTotal += f.TotalMs;
                if (f.Ut == keyUt)
                {
                    if (cellFrame != null) cellWorker.Recycle(cellFrame);
                    cellFrame = f;
                }
                else cellWorker.Recycle(f);
            }
            if (cellFrame != null && cellFrame.Ut == keyUt) return true;
            if (!(cellRequested == keyUt))
            {
                cellWorker.Request(keyUt);
                cellRequested = keyUt;
            }
            return false;
        }

        internal double VramMb { get { return Rdf.VramMb + Regime.VramMb; } }

        // the I11 forced regimes (test overrides, solved by I11Force.Solve; null: the natural weather)
        internal I11Force[] Forces
        {
            get { return Regime.Forces; }
            set { Regime.Forces = value; }
        }

        // LOAD PATH rows: cuts whose keyframes were kept (RdfKeyframePlan.KeepsAcrossCut) and dropped
        internal int CutsKept { get; private set; }
        internal int CutsDropped { get; private set; }

        // a force or a test's cold restart: nothing of the built keyframes stays
        internal void Reset()
        {
            Plan.Reset();
            Rdf.Reset();
            Regime.Sequence.Reset();
            cellWorker.Clear();
            cellRequested = double.NaN;
        }

        // ONE FRAME from I12's record with ONE dispatch at most (the player's scenes). dispatch false (D-GF-15 / D-GF-35: no room in this
        // frame's producer budget and no urgency): the plan, the cell list and the worker's packs advance, no GPU work is dispatched
        internal void Frame(TimeRecord t, bool dispatch = true)
        {
            FrameWithin(t, dispatch ? 0.0 : -1.0);
        }

        // [CLAUDE] GPF-1-ITEM1-CHECK F1: the most steps one frame dispatches (no-op trace slices past the list cost ~nothing)
        internal const int MaxStepsPerFrame = 16;
        // [MEASURED] the regime pass's slice max at RegimeI1Gpu.MeasuredSlices (gpf1-512-rdfcost3: 0.147 ms); per slice scaled by the slices
        internal const double RegimeStepMs = 0.15;
        internal double RegimeSliceMs { get { return RegimeStepMs * RegimeI1Gpu.MeasuredSlices / Math.Max(1, Regime.Sequence.Slices); } }
        // the steps dispatched in the last frame (a row)
        internal int StepsLastFrame { get; private set; }
        // D-GF-49: steps held back because their estimate did not fit what the pot had left (a row; the next frame takes them)
        internal long StepsDeferred { get; private set; }

        // GF-BUGS-4 check F2: the most steps one pot frame dispatches - enough for B at the smallest step (the trace floor) so the step limit
        // never caps the spend below B (rev 4 B1 cap 4.0 ms: 176 steps), plus the player path's 16 for no-op slices
        internal static int MaxStepsFor(double b)
        {
            if (!(b > 0.0)) return MaxStepsPerFrame;
            return MaxStepsPerFrame + (int)Math.Ceiling(Math.Min(b, 1e3) / RdfGridSequencer.MinTraceStepMs - 1e-9);
        }

        // D-GF-49 ONE FRAME INSIDE THE SHARED POT: as many steps as fit what the pot has left for this spender (never beyond B: no borrowing,
        // rev 4 B4 / B7; urgency is the host's priority, not extra time), each trace step cut to the pot's step cap (<= B / 4) with its floor
        // inside the generator's share of B (check F5), every step booked by its estimate (TrySpend) BEFORE it is dispatched; a step that does
        // not fit is held back, never dispatched over the pot. Returns the estimated GPU ms dispatched.
        internal double FrameWithin(TimeRecord t, BackgroundGpuPot pot)
        {
            RdfSliceWork w;
            if (!Prepare(t, out w)) return 0.0;
            double spent = 0.0;
            Rdf.Sequencer.TraceStepFloorMs = Math.Min(RdfGridSequencer.MinTraceStepMs, pot.ShareMs());
            int maxSteps = MaxStepsFor(pot.B);
            while (StepsLastFrame < maxSteps)
            {
                double left = pot.Left();
                double cap = Math.Max(pot.StepCapMs(), 0.0);
                bool completed, deferred;
                double est = StepOnce(w, left, cap, out completed, out deferred);
                if (est < 0.0)
                {
                    if (deferred) StepsDeferred++;
                    break;
                }
                // the step's estimate fit `left` (checked before the dispatch): booked
                pot.TrySpend(Math.Min(est, left));
                StepsLastFrame++;
                spent += est;
                if (completed) break;
            }
            return spent;
        }

        // the frame's plan, cut and prefetch part (shared by both FrameWithin forms); false: no keyframe to build
        private bool Prepare(TimeRecord t, out RdfSliceWork w)
        {
            LastDispatch = 0;
            StepsLastFrame = 0;
            // LOAD PATH (RdfKeyframePlan.KeepsAcrossCut): a cut that keeps the content and the bracket keeps every keyframe and the work on
            // them (the KSC pre-warm's keyframes survive the scene switch into the flight); any other cut drops everything as before
            bool keep = false;
            if (t.Cut != CutReason.None)
            {
                keep = Plan.KeepsAcrossCut(t);
                if (keep) CutsKept++;
                else
                {
                    CutsDropped++;
                    Rdf.Reset();
                    Regime.Sequence.Reset();
                }
            }
            w = Plan.Update(t, keep);
            if (!w.Any) return false;
            // the keyframe's alive cell list, asked for ahead of the regime pass (built on the cell worker while the RDF runs)
            if (!(cellRequested == w.KeyUt) && !(cellFrame != null && cellFrame.Ut == w.KeyUt))
            {
                cellWorker.Request(w.KeyUt);
                cellRequested = w.KeyUt;
            }
            Rdf.Prefetch(w.KeyUt, PrefetchAhead);
            int n = Plan.Level < 0 ? 0 : Plan.Level;
            Rdf.Prefetch(w.KeyUt + Plan.Lattice.KeyframeStep(n), 1);
            return true;
        }

        // ONE FRAME with as many steps as fit budgetMs by their estimated GPU ms (RdfGridSequencer.EstimateMs, RegimeStepMs): the first
        // step always (budgetMs >= 0), a next one while the spent ms plus the last step's estimate stay within the budget; budgetMs < 0:
        // nothing is dispatched. Returns the estimated GPU ms dispatched. (A 512 keyframe is ~650 steps of ~0.26 ms on average: one step
        // per frame kept R0 to ~46x at 50 fps.)
        internal double FrameWithin(TimeRecord t, double budgetMs)
        {
            RdfSliceWork w;
            if (!Prepare(t, out w)) return 0.0;
            if (budgetMs < 0.0) return 0.0;
            double spent = 0.0;
            while (StepsLastFrame < MaxStepsPerFrame)
            {
                bool completed, deferred;
                double est = StepOnce(w, double.PositiveInfinity, double.PositiveInfinity, out completed, out deferred);
                if (est < 0.0) break;
                StepsLastFrame++;
                spent += est;
                if (completed || spent + est > budgetMs) break;
            }
            return spent;
        }

        // one dispatch of keyframe w: its estimated GPU ms, or -1 when nothing was dispatched (waiting for packs / cells, complete, or
        // deferred: the next step's estimate is above maxMs); traceCapMs the size a trace step is cut to
        private double StepOnce(RdfSliceWork w, double maxMs, double traceCapMs, out bool completed, out bool deferred)
        {
            completed = false;
            deferred = false;
            bool rdfDone = Rdf.Step(w, maxMs, traceCapMs);
            if (Rdf.LastStep.Kind != RdfGridStepKind.None)
            {
                LastDispatch = 1;
                // A3 H5: with the raster pack's upload (RdfGridHostCore.StepMs; Next deferred the step on the same sum)
                return Rdf.Core.StepMs(Rdf.LastStep);
            }
            if (Rdf.LastStepDeferred)
            {
                deferred = true;
                return -1.0;
            }
            if (!rdfDone) return -1.0;
            // the regime pass of this keyframe
            Regime.Sequence.Begin(w.KeyUt, w.Buffer);
            // A3 H5 (rev 4 B2: every producer in the pot): the keyframe's two uploads before its regime pass (the alive cell list, the
            // snapshot's slot; main-thread SetData) are booked by their bytes at the measured upload rate (CellsUploadMs, PackUploadMs) with
            // the step: each part (cells, pack, slice) runs only while the ms so far plus its own fit maxMs; a part that does not fit waits
            // for the next step (the step returns what it did; held back with nothing done: deferred). maxMs infinite (the players): all
            // three in one step as before
            double ms = 0.0;
            if (!Regime.Sequence.CellsUploaded)
            {
                if (!KeyCellsReady(w.KeyUt))
                {
                    KeyCellWaits++;
                    return -1.0;
                }
                CellSteeringPack cells = cellFrame.CellPack;
                if (!cells.Fits)
                {
                    // never a cut list: the keyframe is not made Ready (counted once per keyframe)
                    if (!(cellRefusedUt == w.KeyUt))
                    {
                        KeyCellOverflows++;
                        LastCellOverflow = cells.ListOverflow + cells.ItemOverflow;
                        cellRefusedUt = w.KeyUt;
                    }
                    return -1.0;
                }
                double cellsMs = CellsUploadMs(cells);
                if (cellsMs > maxMs)
                {
                    deferred = true;
                    return -1.0;
                }
                Regime.UploadCells(cells);
                ms += cellsMs;
            }
            if (!Regime.Sequence.PackUploaded)
            {
                if (!Rdf.Core.KeyPackReady(w.KeyUt))
                {
                    KeyPackWaits++;
                    return ms > 0.0 ? ms : -1.0;
                }
                if (!Rdf.Core.KeyPackFits)
                {
                    // never a truncated snapshot: the keyframe is not made Ready (the plan holds the last ready bracket, P20A-CHECK C5c)
                    KeyPackOverflows++;
                    return ms > 0.0 ? ms : -1.0;
                }
                if (ms + PackUploadMs > maxMs)
                {
                    if (ms > 0.0) return ms;
                    deferred = true;
                    return -1.0;
                }
                Regime.UploadPack(Rdf.Core.KeyPackFloats);
                ms += PackUploadMs;
            }
            // D-GF-49: a regime slice that does not fit maxMs waits (its uploads above are kept)
            if (!Regime.Sequence.Complete && ms + RegimeSliceMs > maxMs)
            {
                if (ms > 0.0) return ms;
                deferred = true;
                return -1.0;
            }
            bool stepped = Regime.Step(Rdf.KeyframeRh(w.Buffer));
            if (stepped) LastDispatch = 2;
            if (Regime.Sequence.Complete)
            {
                Plan.Completed(w);
                KeyframesReady++;
                completed = true;
            }
            if (stepped) return ms + RegimeSliceMs;
            return completed || ms > 0.0 ? ms : -1.0;
        }

        // A3 H5: the estimated ms of a keyframe's cell list upload (CellSteeringPack.UploadBytes) and of its snapshot slot (UploadPack)
        internal static double CellsUploadMs(CellSteeringPack cells) { return DensityField.Host.StagedStart.UploadMs(cells.UploadBytes); }
        internal static double PackUploadMs { get { return DensityField.Host.StagedStart.UploadMs(RegimeI1Gpu.PackUploadBytes); } }

        // the reader's bracket (both I1 keyframes complete) at weatherUt; I1(buffer) gives the keyframe
        internal bool TryBracket(double weatherUt, out int bufA, out int bufB, out double alpha) { return Plan.TryBracket(weatherUt, out bufA, out bufB, out alpha); }

        public ComputeBuffer I1(int buffer) { return Regime.I1(buffer); }

        // II1KeySource: the plan's keyframes
        public int KeyBuffers { get { return RdfKeyframePlan.Held; } }
        public bool KeyReady(int buffer) { return Plan.State(buffer) == RdfKeyState.Ready; }
        public double KeyUtOf(int buffer) { return Plan.KeyUt(buffer); }

        public void Dispose()
        {
            Regime.Dispose();
            Rdf.Dispose();
            worker.Dispose();
            if (cellWorker != null) cellWorker.Dispose();
        }
    }
}
