using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GPU HOST OF THE GRIDDED RDF (D-RDF-1 / D-RDF-3; production; engine code, the sequence is RdfGridSequencer's). It owns the raster
    // ring (RdfGrid.RingSize rasters of IEEE halves), the per-raster TC records, one staging slot for the packed snapshot the raster kernel
    // evaluates, the trajectory states (the in-time split), the node results and the Held keyframe outputs (float4 RH low / mid / high per
    // grid-L0 texel; the analytic per-texel host was removed, D-GF-38). CLEAN-1 (DUPLICATION-AUDIT 1.6 / 4.5): the
    // pattern velocity u_p is no output here (nothing read it; the regime pass computes RdfSteering itself), and the body's read-only tables
    // (water, h_eff, the generator column) are uploaded once here and shared with the regime pass (RegimeI1Gpu, 4.6).
    // Step(): at most ONE dispatch per call (one call per frame; P2-v4 8 "<= 0.5 ms any frame"), recorded in a CommandBuffer so a caller
    // can bracket it (BeforeDispatch / AfterDispatch: the player's GPU timestamps). The finished counter is read asynchronously after a
    // trace dispatch (CommandBuffer.RequestAsyncReadback; never a stall); a read of an earlier keyframe is ignored (generation).
    // CPU COST: with a RdfSnapshotWorker the packs are built on the worker; without one (the player's scenes) on the calling thread, at most
    // one per Step. ALLOCATION-FREE per Step in steady state (RDF-GRID-PROD-CHECK C1): the decisions and the pack pool are RdfGridHostCore's;
    // here the dispatch parameters live in a cached int[4], the property ids are cached and the finished-counter readback has ONE cached
    // callback (the generation it belongs to is a field).
    internal sealed class RdfGridGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresRdfGrid";
        internal const int GroupSize = 64;
        internal const int StateFloat4 = 12;

        private static readonly int IdBody = Shader.PropertyToID("_RdfBody"), IdRing = Shader.PropertyToID("_GridRing"),
            IdSpacing = Shader.PropertyToID("_GridSpacing");
        private static readonly int IdSteps = Shader.PropertyToID("_GridSteps"), IdWindow = Shader.PropertyToID("_RdfWindow");
        private static readonly int IdWater = Shader.PropertyToID("_RdfWater"), IdHEff = Shader.PropertyToID("_RdfHEff");
        private static readonly int IdDispatch = Shader.PropertyToID("_GridDispatch"), IdSlots = Shader.PropertyToID("_RdfSlots");
        private static readonly int IdRaster = Shader.PropertyToID("_GridRaster"), IdRasterRead = Shader.PropertyToID("_GridRasterRead");
        private static readonly int IdStepBuf = Shader.PropertyToID("_RdfSteps"), IdArrival = Shader.PropertyToID("_RdfArrival");
        private static readonly int IdState = Shader.PropertyToID("_GridState"), IdNodes = Shader.PropertyToID("_GridNodes");
        private static readonly int IdDone = Shader.PropertyToID("_GridDone"), IdTc = Shader.PropertyToID("_GridTc");
        private static readonly int IdNodesRead = Shader.PropertyToID("_GridNodesRead");
        private static readonly int IdOut = Shader.PropertyToID("_RdfOut");
        // the active-trajectory work lists (stream compaction, D-P21C-6 (C); the compute's header)
        private static readonly int IdList = Shader.PropertyToID("_GridList"), IdListIn = Shader.PropertyToID("_GridListIn");
        private static readonly int IdListOut = Shader.PropertyToID("_GridListOut"), IdListCount = Shader.PropertyToID("_GridListCount");
        private static readonly int IdArgs = Shader.PropertyToID("_GridArgs"), IdListInit = Shader.PropertyToID("_GridListInit");

        private readonly ComputeShader cs;
        private readonly int kRaster, kInit, kTrace, kUp, kListReset, kListArgs;
        private readonly ComputeBuffer[] lists = new ComputeBuffer[2];
        private ComputeBuffer listCount, listArgs;
        private readonly int[] listParams = new int[4];
        // the input list of the next trace dispatch; the generation the lists were reset for (-1: never)
        private int listIn, listGeneration = -1;
        internal readonly RdfSchedule Schedule;
        internal readonly RdfGridSequencer Sequencer;
        internal RdfGridHostCore Core { get; private set; }
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        // the body's dynamics reference table (D-MOD-1 G1, _RdfDyn)
        private static readonly int IdDyn = Shader.PropertyToID("_RdfDyn");
        private readonly Vector4[] dynVec, windVec;
        // the body's generator column (D-MOD-1 G2, _RdfColumn float2 T / ln p, _RdfColumnZ, _RdfColumnTop)
        private static readonly int IdColumn = Shader.PropertyToID("_RdfColumn"), IdColumnZ = Shader.PropertyToID("_RdfColumnZ"),
            IdColumnTop = Shader.PropertyToID("_RdfColumnTop"), IdColumnAxes = Shader.PropertyToID("_RdfColumnAxes"),
            IdColumnLat = Shader.PropertyToID("_RdfColumnLat");
        private ComputeBuffer column, columnAxes;
        private readonly int columnZ, columnLat;

        // _RdfColumnGrid of a body (GeneratorColumn.GpuGrid: the O(1) cell index, D-MOD-2 fix 1)
        private static readonly int IdColumnGrid = Shader.PropertyToID("_RdfColumnGrid");
        private readonly Vector4 columnGrid;

        internal static Vector4 ColumnGrid(SkeletonBody b)
        {
            float[] g = b.Column.GpuGrid();
            return new Vector4(g[0], g[1], g[2], g[3]);
        }

        // _RdfColumnCells of a body (GeneratorColumn.GpuCells: one float4 record per base cell, D-MOD-2 fix 1)
        private static readonly int IdColumnCells = Shader.PropertyToID("_RdfColumnCells");
        private ComputeBuffer columnCells;

        internal static ComputeBuffer ColumnCellsBuffer(SkeletonBody b)
        {
            float[] c = b.Column.GpuCells();
            var buf = new ComputeBuffer(c.Length / 4, 16);
            buf.SetData(c);
            return buf;
        }

        // _RdfColumnEnds of a body (GeneratorColumn.GpuEnds: the first and last rows, so the cell search reads no row twice)
        private static readonly int IdColumnEnds = Shader.PropertyToID("_RdfColumnEnds");
        private readonly Vector4 columnEnds;

        internal static Vector4 ColumnEnds(SkeletonBody b)
        {
            float[] e = b.Column.GpuEnds();
            return new Vector4(e[0], e[1], e[2], e[3]);
        }

        // _RdfColumnAxes of a body: the column's latitude then height rows (GeneratorColumn.GpuAxes, D-MOD-2 3)
        internal static ComputeBuffer ColumnAxesBuffer(SkeletonBody b)
        {
            float[] a = b.Column.GpuAxes();
            var buf = new ComputeBuffer(a.Length, 4);
            buf.SetData(a);
            return buf;
        }
        private readonly float columnTop;

        // the body's composition table (D-MOD-1 G3, _RdfComp; RdfTraceCommon.cginc COMP_*)
        private static readonly int IdComp = Shader.PropertyToID("_RdfComp");
        private readonly Vector4[] compVec;

        // _RdfComp of a body: (Magnus A, B, C, epsilon), (L_v, R_v, c_p, R_d), (g, kappa, T0, particle class), (ice Magnus B, C, all-ice T,
        // all-liquid T) (P21C-A2 F2: the one mixed-phase saturation reference)
        internal static Vector4[] CompVectors(SkeletonBody b)
        {
            CompositionTable a = b.RequiredWeather.Composition;
            Condensable k = a.Condensable;
            return new[]
            {
                new Vector4((float)k.MagnusAHpa, (float)k.MagnusB, (float)k.MagnusCK, (float)k.Epsilon),
                new Vector4((float)k.LatentHeatJKg, (float)k.GasConstantJKgK, (float)a.Cp, (float)a.Rd),
                new Vector4((float)a.G, (float)a.Kappa, (float)k.T0K, (float)k.Class),
                new Vector4((float)k.IceMagnusB, (float)k.IceMagnusCK, (float)k.IceK, (float)k.MixTopK),
            };
        }

        // _RdfColumn of a body: its generator column's GPU copy (GeneratorColumn.GpuPack, float2 per node)
        internal static ComputeBuffer ColumnBuffer(SkeletonBody b)
        {
            GeneratorColumn c = b.Column;
            var buf = new ComputeBuffer(c.Nodes, 8);
            buf.SetData(c.GpuPack());
            return buf;
        }

        // _RdfDyn of a body: its dynamics reference table's GPU copy (DynamicsReferenceTable.GpuPack) as float4s
        internal static Vector4[] DynVectors(SkeletonBody b)
        {
            float[] d = b.Ref.GpuPack();
            var v = new Vector4[DynamicsReferenceTable.GpuFloat4];
            for (int k = 0; k < v.Length; k++) v[k] = new Vector4(d[4 * k], d[4 * k + 1], d[4 * k + 2], d[4 * k + 3]);
            return v;
        }

        // _RdfWind of a body: its climatological wind rows (ClimateWindRows.GpuPack, D-GF-123) as float4s; set wherever _RdfDyn is set
        internal static readonly int IdWind = Shader.PropertyToID("_RdfWind");

        internal static Vector4[] WindVectors(SkeletonBody b)
        {
            float[] d = b.Wind.GpuPack();
            var v = new Vector4[ClimateWindRows.GpuFloat4];
            for (int k = 0; k < v.Length; k++) v[k] = new Vector4(d[4 * k], d[4 * k + 1], d[4 * k + 2], d[4 * k + 3]);
            return v;
        }
        private readonly Vector4[] stagingV = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly Vector4[] tcV = new Vector4[RdfGridRaster.TcFloat4];
        private readonly int[] dispatchParams = new int[4];
        private ComputeBuffer slots, raster, tc, state, nodes, done, steps, water, heff, dsst, arrival;
        private readonly ComputeBuffer[] outRh = new ComputeBuffer[RdfKeyframePlan.Held];
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition RDF grid" };
        private readonly Action<AsyncGPUReadbackRequest> onFinishedRead;
        private int generation, readGeneration;
        private bool readPending;

        // brackets around every dispatch (the player's timestamp markers); the step is the one being dispatched
        internal Action<CommandBuffer, RdfGridStep> BeforeDispatch, AfterDispatch;
        // a pack whose snapshot exceeded a cap (never silently truncated in a verdict run)
        internal int PackOverflows { get { return Core.PackOverflows; } }
        internal int Dispatches { get; private set; }
        // the step dispatched by the last Step call (Kind None: nothing was dispatched)
        internal RdfGridStep LastStep { get; private set; }
        // the last Step held its step back: its estimate did not fit maxMs (D-GF-49)
        internal bool LastStepDeferred { get; private set; }

        internal RdfGridGpu(ComputeShader compute, SkeletonBody b, Skeleton.Skeleton sk, RdfSnapshotWorker snapshotWorker = null,
            int iterationBudget = RdfGridSequencer.DefaultIterationBudget,
            int maxIterations = RdfGridSequencer.DefaultMaxIterations, Action<string, Action, double> stage = null)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            // stage (GF-BIND, the field host's staged start): the GPU objects and uploads go through stage(name, step, MB) in order instead
            // of running here (null: at once); the host is used only after every staged step ran
            if (stage == null) stage = (n, a, mb) => a();
            const double mib = 1048576.0;
            cs = compute;
            kRaster = cs.FindKernel("RdfGridRaster");
            kInit = cs.FindKernel("RdfGridInit");
            kTrace = cs.FindKernel("RdfGridTrace");
            kUp = cs.FindKernel("RdfGridUpsample");
            kListReset = cs.FindKernel("RdfGridListReset");
            kListArgs = cs.FindKernel("RdfGridListArgs");
            for (int n = 0; n < 2; n++)
            {
                int k = n;
                stage("rdf.list#" + k, () => lists[k] = new ComputeBuffer(RdfGrid.Trajectories, 4), RdfGrid.Trajectories * 4 / mib);
            }
            stage("rdf.list_args", () =>
            {
                listCount = new ComputeBuffer(2, 4);
                listCount.SetData(new uint[2]);
                listArgs = new ComputeBuffer(3, 4, ComputeBufferType.IndirectArguments);
                listArgs.SetData(new uint[] { 0, 1, 1 });
            }, 0.0);
            Schedule = RdfSchedule.GridL0(b.St);
            Sequencer = new RdfGridSequencer(Schedule, RdfGridSequencer.DefaultInitSlices, RdfGridSequencer.DefaultUpsampleSlices,
                iterationBudget, maxIterations);
            stage("rdf.core", () => Core = new RdfGridHostCore(Sequencer, sk, snapshotWorker), 0.0);
            onFinishedRead = OnFinishedRead;
            int ring = Sequencer.Ring.Size;
            stage("rdf.slots", () => slots = new ComputeBuffer(RdfPackLayout.SlotFloat4, 16), RdfPackLayout.SlotFloat4 * 16 / mib);
            stage("rdf.raster", () => raster = new ComputeBuffer(ring * 3 * RdfGrid.RasterTexels, 8), ring * 3.0 * RdfGrid.RasterTexels * 8 / mib);
            stage("rdf.tc", () =>
            {
                tc = new ComputeBuffer(ring * RdfGridRaster.TcFloat4, 16);
                tc.SetData(new Vector4[ring * RdfGridRaster.TcFloat4]);
            }, ring * 2.0 * RdfGridRaster.TcFloat4 * 16 / mib);
            stage("rdf.state", () => state = new ComputeBuffer(RdfGrid.Trajectories * StateFloat4, 16), (double)RdfGrid.Trajectories * StateFloat4 * 16 / mib);
            stage("rdf.nodes", () =>
            {
                nodes = new ComputeBuffer(RdfGrid.Trajectories, 4);
                done = new ComputeBuffer(1, 4);
                done.SetData(new uint[1]);
                steps = new ComputeBuffer(Schedule.Steps, 16);
                var st = new Vector4[Schedule.Steps];
                for (int j = 0; j < Schedule.Steps; j++)
                    st[j] = new Vector4((float)Schedule.Dt[j], Schedule.StartOffset[j], Schedule.MidOffset[j], Schedule.EndOffset[j]);
                steps.SetData(st);
            }, RdfGrid.Trajectories * 4 / mib);
            StageTable(stage, "rdf.water", b.Water, x => water = x);
            StageTable(stage, "rdf.heff", b.HEff, x => heff = x);
            // GEN-1 item 3: the east-basin dSST raster, half-packed (3.1 MB at grid L0 512), uploaded in StageTable's pieces; read by the
            // regime passes only
            StageTable(stage, "rdf.dsst", b.DsstPacked, x => dsst = x);
            // GF-BUGS-4 rebind fix: the node arrival table (NodeCount 6 x 172^2 = 177 504 nodes x 8 B = 1.4 MB, 22 chunks; the 532 512 of the
            // split check's F7, taken from RdfGrid's stale comment, is Trajectories = 3 x NodeCount) created in one step, uploaded in 64 KiB
            // chunks of whole nodes (a Vector2 per node: the managed element is the buffer's stride)
            stage("rdf.arrival_create", () => arrival = new ComputeBuffer(RdfGrid.NodeCount, 8), RdfGrid.NodeCount * 8 / mib);
            const int nodesPerChunk = (int)(DensityField.Host.StagedUpload.UnitBytes / 8);
            Vector2[] arrivalChunk = null;
            for (int s0 = 0; s0 < RdfGrid.NodeCount; s0 += nodesPerChunk)
            {
                int start = s0, count = Math.Min(nodesPerChunk, RdfGrid.NodeCount - s0);
                stage("rdf.arrival#" + start / nodesPerChunk, () =>
                {
                    float[] t = RdfGrid.NodeArrivalTable();
                    if (arrivalChunk == null) arrivalChunk = new Vector2[nodesPerChunk];
                    for (int i = 0; i < count; i++) arrivalChunk[i] = new Vector2(t[2 * (start + i)], t[2 * (start + i) + 1]);
                    arrival.SetData(arrivalChunk, 0, start, count);
                }, count * 8 / mib);
            }
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            dynVec = DynVectors(b);
            windVec = WindVectors(b);
            stage("rdf.column", () =>
            {
                column = ColumnBuffer(b);
                columnAxes = ColumnAxesBuffer(b);
                columnCells = ColumnCellsBuffer(b);
            }, 0.0);
            columnGrid = ColumnGrid(b);
            columnEnds = ColumnEnds(b);
            columnLat = b.Column.LatRows;
            compVec = CompVectors(b);
            columnZ = b.Column.ZRows;
            columnTop = (float)b.Column.TopE;
            for (int n = 0; n < RdfKeyframePlan.Held; n++)
            {
                int k = n;
                stage("rdf.out#" + k, () => outRh[k] = new ComputeBuffer(L0Cube.Count, 16), L0Cube.Count * 16 / mib);
            }
        }

        // a body table (null: one zero) into a new buffer of floats, created in one step and uploaded in chunks of at most 64 KiB (float into
        // a 4 B stride: the managed element is the buffer's stride)
        private static void StageTable(Action<string, Action, double> stage, string name, float[] table, Action<ComputeBuffer> set)
        {
            StageTable<float>(stage, name, table, set);
        }

        // the same for any 4-byte element (GEN-1 item 3: the half-packed dSST raster, uint)
        private static void StageTable<T>(Action<string, Action, double> stage, string name, T[] table, Action<ComputeBuffer> set) where T : struct
        {
            T[] data = table ?? new T[1];
            ComputeBuffer buf = null;
            stage(name + "_create", () =>
            {
                buf = new ComputeBuffer(data.Length, 4);
                set(buf);
            }, data.Length * 4 / 1048576.0);
            // GF-BUGS-4 rebind fix: 64 KiB per step (was 2 MB), estimate 0.11 ms within the lowest pose's headroom (StagedUpload.UnitBytes)
            const int perChunk = (int)(DensityField.Host.StagedUpload.UnitBytes / 4);
            for (int s0 = 0; s0 < data.Length; s0 += perChunk)
            {
                int start = s0, count = Math.Min(perChunk, data.Length - s0);
                stage(name + "#" + start / perChunk, () => buf.SetData(data, start, start, count), count * 4 / 1048576.0);
            }
        }

        // VRAM of the host's buffers (MB, 2^20 B)
        internal double VramMb
        {
            get
            {
                long b = 0;
                foreach (ComputeBuffer x in new[] { slots, raster, tc, state, nodes, done, steps, water, heff, dsst, arrival, column, columnAxes, columnCells,
                             lists[0], lists[1], listCount, listArgs })
                    if (x != null) b += (long)x.count * x.stride;
                for (int k = 0; k < RdfKeyframePlan.Held; k++) b += (long)outRh[k].count * outRh[k].stride;
                return b / 1048576.0;
            }
        }

        internal ComputeBuffer KeyframeRh(int buffer) { return outRh[buffer]; }
        // CLEAN-1 the body's read-only tables, shared with the regime pass (RegimeI1Gpu; released by this host only)
        internal ComputeBuffer WaterBuffer { get { return water; } }
        internal ComputeBuffer HEffBuffer { get { return heff; } }
        internal ComputeBuffer DsstBuffer { get { return dsst; } }
        internal ComputeBuffer ColumnNodes { get { return column; } }
        internal ComputeBuffer ColumnAxes { get { return columnAxes; } }
        internal ComputeBuffer ColumnCells { get { return columnCells; } }
        // for the player's parity: the raster ring, the node results (level-major) and the trajectory states
        internal ComputeBuffer RasterBuffer { get { return raster; } }
        internal ComputeBuffer NodeBuffer { get { return nodes; } }
        internal ComputeBuffer StateBuffer { get { return state; } }
        // the TC records per ring slot (the player's purity diagnosis, D-GF-97)
        internal ComputeBuffer TcBuffer { get { return tc; } }

        // a cut: drops the ring, the keyframe in progress, the packs and the worker's queue
        internal void Reset()
        {
            Core.Reset();
            generation++;
        }

        // the worker builds the packs of the next `ahead` rasters of the keyframe at keyUt before the raster stage reaches them
        internal void Prefetch(double keyUt, int ahead) { Core.Prefetch(keyUt, ahead); }

        private void Upload(int ringSlot)
        {
            float[] t = Core.TcFloats;
            for (int i = 0; i < tcV.Length; i++) tcV[i] = new Vector4(t[4 * i], t[4 * i + 1], t[4 * i + 2], t[4 * i + 3]);
            tc.SetData(tcV, 0, ringSlot * RdfGridRaster.TcFloat4, RdfGridRaster.TcFloat4);
            float[] d = Core.StagingFloats;
            for (int i = 0; i < stagingV.Length; i++) stagingV[i] = new Vector4(d[4 * i], d[4 * i + 1], d[4 * i + 2], d[4 * i + 3]);
            slots.SetData(stagingV);
        }

        private void BindCommon(int kernel)
        {
            cb.SetComputeVectorArrayParam(cs, IdBody, bodyVec);
            cb.SetComputeVectorArrayParam(cs, IdDyn, dynVec);
            cb.SetComputeVectorArrayParam(cs, IdWind, windVec);
            cb.SetComputeVectorArrayParam(cs, IdComp, compVec);
            cb.SetComputeIntParam(cs, IdRing, Sequencer.Ring.Size);
            // G6: the body's raster lattice and its reciprocal as the float twin reads them (RdfGridLayout)
            cb.SetComputeVectorParam(cs, IdSpacing, new Vector4(RdfGridLayout.SpacingF(Schedule), RdfGridLayout.InvSpacingF(Schedule), 0f, 0f));
            cb.SetComputeIntParam(cs, IdSteps, Schedule.Steps);
            cb.SetComputeFloatParam(cs, IdWindow, (float)Schedule.Window);
            cb.SetComputeBufferParam(cs, kernel, IdWater, water);
            cb.SetComputeBufferParam(cs, kernel, IdHEff, heff);
            cb.SetComputeBufferParam(cs, kernel, IdColumn, column);
            cb.SetComputeBufferParam(cs, kernel, IdColumnAxes, columnAxes);
            cb.SetComputeBufferParam(cs, kernel, IdColumnCells, columnCells);
            cb.SetComputeIntParam(cs, IdColumnLat, columnLat);
            cb.SetComputeVectorParam(cs, IdColumnGrid, columnGrid);
            cb.SetComputeVectorParam(cs, IdColumnEnds, columnEnds);
            cb.SetComputeIntParam(cs, IdColumnZ, columnZ);
            cb.SetComputeFloatParam(cs, IdColumnTop, columnTop);
        }

        private void SetDispatch(int x, int y, int z, int w)
        {
            dispatchParams[0] = x;
            dispatchParams[1] = y;
            dispatchParams[2] = z;
            dispatchParams[3] = w;
            cb.SetComputeIntParams(cs, IdDispatch, dispatchParams);
        }

        // the work lists' roles: x the input list, y the output list, z the trajectory count
        private void SetList(int inList, int outList)
        {
            listParams[0] = inList;
            listParams[1] = outList;
            listParams[2] = RdfGrid.Trajectories;
            listParams[3] = 0;
            cb.SetComputeIntParams(cs, IdList, listParams);
        }

        private void OnFinishedRead(AsyncGPUReadbackRequest r)
        {
            readPending = false;
            if (r.hasError || readGeneration != generation) return;
            Core.Observed((int)r.GetData<uint>()[0]);
        }

        // ONE STEP of the keyframe the plan hands out (w from RdfKeyframePlan.Update of a plan made with one slice). Returns true when the
        // keyframe is complete (the caller then reports RdfKeyframePlan.Completed(w)); false while it is being built (or nothing to do).
        // D-GF-49: maxMs the most this step may cost (estimate; a larger one is held back: LastStepDeferred), traceCapMs the size a trace
        // step is cut to (RdfGridSequencer.TraceStepMaxMs); both infinite by default (the players)
        internal bool Step(RdfSliceWork w, double maxMs = double.PositiveInfinity, double traceCapMs = double.PositiveInfinity)
        {
            LastStep = new RdfGridStep();
            LastStepDeferred = false;
            if (!w.Any) return false;
            Sequencer.TraceStepMaxMs = traceCapMs;
            RdfGridStep s = Core.Next(w, maxMs);
            LastStepDeferred = Core.Deferred;
            if (s.Kind == RdfGridStepKind.None || s.Kind == RdfGridStepKind.WaitPack) return Sequencer.Complete;
            LastStep = s;
            if (s.Kind == RdfGridStepKind.Raster && s.UploadPack) Upload(s.RingSlot);
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb, s);
            int key = RdfGrid.RingSlot(RdfGrid.KeyIndex(w.KeyUt, Schedule), Sequencer.Ring.Size);
            switch (s.Kind)
            {
                case RdfGridStepKind.Raster:
                    BindCommon(kRaster);
                    SetDispatch(s.RingSlot, s.First, s.Count, 0);
                    cb.SetComputeBufferParam(cs, kRaster, IdSlots, slots);
                    cb.SetComputeBufferParam(cs, kRaster, IdRaster, raster);
                    cb.DispatchCompute(cs, kRaster, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
                case RdfGridStepKind.Init:
                    generation++;
                    BindCommon(kInit);
                    SetDispatch(key, s.First, s.Count, 0);
                    cb.SetComputeBufferParam(cs, kInit, IdStepBuf, steps);
                    cb.SetComputeBufferParam(cs, kInit, IdArrival, arrival);
                    cb.SetComputeBufferParam(cs, kInit, IdState, state);
                    cb.SetComputeBufferParam(cs, kInit, IdNodes, nodes);
                    cb.SetComputeBufferParam(cs, kInit, IdDone, done);
                    cb.DispatchCompute(cs, kInit, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
                case RdfGridStepKind.Trace:
                    if (listGeneration != generation)
                    {
                        // the first trace dispatch after an Init: list 0 := every trajectory
                        listIn = 0;
                        SetList(0, 1);
                        cb.SetComputeBufferParam(cs, kListReset, IdListInit, lists[0]);
                        cb.SetComputeBufferParam(cs, kListReset, IdListCount, listCount);
                        cb.SetComputeBufferParam(cs, kListReset, IdArgs, listArgs);
                        cb.DispatchCompute(cs, kListReset, (RdfGrid.Trajectories + GroupSize - 1) / GroupSize, 1, 1);
                        listGeneration = generation;
                    }
                    BindCommon(kTrace);
                    // GPF-1 item 1 (D-GF-33): one slice [First, First + Count) of the round's input work list (entries past the list's
                    // count end at once on the GPU); the lists swap after the round's last slice
                    SetDispatch(key, s.First, s.Count, s.Budget);
                    SetList(listIn, 1 - listIn);
                    cb.SetComputeBufferParam(cs, kTrace, IdStepBuf, steps);
                    cb.SetComputeBufferParam(cs, kTrace, IdRasterRead, raster);
                    cb.SetComputeBufferParam(cs, kTrace, IdTc, tc);
                    cb.SetComputeBufferParam(cs, kTrace, IdState, state);
                    cb.SetComputeBufferParam(cs, kTrace, IdNodes, nodes);
                    cb.SetComputeBufferParam(cs, kTrace, IdDone, done);
                    cb.SetComputeBufferParam(cs, kTrace, IdListIn, lists[listIn]);
                    cb.SetComputeBufferParam(cs, kTrace, IdListOut, lists[1 - listIn]);
                    cb.SetComputeBufferParam(cs, kTrace, IdListCount, listCount);
                    cb.DispatchCompute(cs, kTrace, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    if (s.RoundEnd)
                    {
                        // the round is done: the input list's count := 0 (it is the next round's output); the output list is the next input
                        cb.SetComputeBufferParam(cs, kListArgs, IdListCount, listCount);
                        cb.SetComputeBufferParam(cs, kListArgs, IdArgs, listArgs);
                        cb.DispatchCompute(cs, kListArgs, 1, 1, 1);
                        listIn = 1 - listIn;
                    }
                    break;
                case RdfGridStepKind.Upsample:
                    BindCommon(kUp);
                    SetDispatch(key, s.First, s.Count, 0);
                    cb.SetComputeBufferParam(cs, kUp, IdNodesRead, nodes);
                    cb.SetComputeBufferParam(cs, kUp, IdOut, outRh[w.Buffer]);
                    cb.DispatchCompute(cs, kUp, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
            }
            if (AfterDispatch != null) AfterDispatch(cb, s);
            if (s.Kind == RdfGridStepKind.Trace && !readPending)
            {
                readPending = true;
                readGeneration = generation;
                cb.RequestAsyncReadback(done, 4, 0, onFinishedRead);
            }
            Graphics.ExecuteCommandBuffer(cb);
            Core.Dispatched(s);
            Dispatches++;
            return Sequencer.Complete;
        }

        public void Dispose()
        {
            foreach (ComputeBuffer b in new[] { slots, raster, tc, state, nodes, done, steps, water, heff, dsst, arrival, column, columnAxes, columnCells,
                         lists[0], lists[1], listCount, listArgs }) if (b != null) b.Release();
            lists[0] = lists[1] = listCount = listArgs = null;
            column = columnAxes = columnCells = null;
            for (int k = 0; k < RdfKeyframePlan.Held; k++)
                if (outRh[k] != null) outRh[k].Release();
            slots = raster = tc = state = nodes = done = steps = water = heff = dsst = arrival = null;
            cb.Release();
        }
    }
}
