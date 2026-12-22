using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.Regime
{
    // THE WARP TIER ON THE GPU (S0 P21; P2-v4 6 CLASS W "per frame, built on the GPU ... the GPU evaluates skeleton + regime diagnosis on grid
    // L0 with climatological humidity modified by the skeleton's moisture template (no trajectories)"; kernel WarpTierI1 of
    // ReDefinitionAtmospheresRegime.compute). Buffers: the tier grid's texel centres, the tier's I1 (I1Layout records, one keyframe-sized
    // set at the tier grid), the frame's snapshot slot and head spirals (uploads: 15.5 KB + 0.8 KB per frame), the body's raster.
    // Dispatch: a texel range per call, recorded in a CommandBuffer a caller may bracket (the player's timestamps). The tier holds ONE state:
    // the frame's (a pure function of its UT); a reader takes Ut with it.
    internal sealed class WarpTierGpu : IDisposable
    {
        internal const string KernelName = "WarpTierI1";
        internal const int GroupSize = 64;

        private static readonly int IdBody = Shader.PropertyToID("_RdfBody"), IdSlots = Shader.PropertyToID("_RdfSlots");
        private static readonly int IdWater = Shader.PropertyToID("_RdfWater"), IdHEff = Shader.PropertyToID("_RdfHEff");
        private static readonly int IdLatLon = Shader.PropertyToID("_WarpLatLon"), IdI1 = Shader.PropertyToID("_WarpI1");
        private static readonly int IdHeads = Shader.PropertyToID("_RegTierHeads"), IdDispatch = Shader.PropertyToID("_RegDispatch");
        private static readonly int IdParams = Shader.PropertyToID("_RegParams"), IdForce = Shader.PropertyToID("_RegForce");
        // the body's tables as RegimeI1Gpu binds them (D-MOD-1 G1-G3: dynamics reference table, generator column, composition)
        private static readonly int IdDyn = Shader.PropertyToID("_RdfDyn"), IdComp = Shader.PropertyToID("_RdfComp");
        private static readonly int IdColumn = Shader.PropertyToID("_RdfColumn"), IdColumnZ = Shader.PropertyToID("_RdfColumnZ"),
            IdColumnTop = Shader.PropertyToID("_RdfColumnTop"), IdColumnAxes = Shader.PropertyToID("_RdfColumnAxes"),
            IdColumnLat = Shader.PropertyToID("_RdfColumnLat"), IdColumnCells = Shader.PropertyToID("_RdfColumnCells"),
            IdColumnGrid = Shader.PropertyToID("_RdfColumnGrid"), IdColumnEnds = Shader.PropertyToID("_RdfColumnEnds");
        private readonly Vector4[] dynVec, windVec, compVec;
        private readonly System.Threading.Tasks.Task<DeepClimate> preparation;
        private readonly Vector4[] deepClimate = new Vector4[ClimateTable.Bands];
        private bool climatePacked;
        internal bool ClimateReady => preparation == null || preparation.IsCompleted;
        private ComputeBuffer column, columnAxes, columnCells;
        private readonly int columnLat, columnZ;
        private readonly float columnTop;
        private readonly Vector4 columnGrid, columnEnds;

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        private readonly Vector4[] slotV = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly Vector4[] headV = new Vector4[RdfPackLayout.TemplateCap];
        private readonly Vector4[] forceV = new Vector4[4 * I11Force.MaxForces];
        private readonly int[] dispatchParams = new int[4];
        private readonly Vector4 parameters;
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition warp tier" };
        private ComputeBuffer slot, heads, latLon, water, heff, dsst;
        // the tier's I1 states (the W-state ring of WarpTierPlan: Held buffers; 1 for a single-state measurement) and the one dispatches write
        private readonly ComputeBuffer[] i1;
        internal int Target;

        internal readonly int GridN, Texels;
        internal Action<CommandBuffer> BeforeDispatch, AfterDispatch;
        // the I11 forced regimes (test overrides; null in a player's game)
        internal I11Force[] Forces;
        // the UT of the uploaded frame (NaN: none)
        internal double Ut { get; private set; } = double.NaN;
        internal int Dispatches { get; private set; }

        // whether the body's tables (water, h_eff, the generator column) are this tier's own; false: the RDF host's (D-P21-6 (2), as CLEAN-1
        // did for RegimeI1Gpu: one upload per body, released by the RDF host)
        private readonly bool ownsTables;

        // tables: the RDF host of the same body (GeneratorI1Host.Rdf), whose read-only tables the tier reads; null uploads its own
        // records: the 120 B I1 records besides the packed state (the player's scenes; false in the game, D-GF-33)
        // stage (A3 H1, the field host's staged start as GF-BIND: D-GF-54, rev 4 B8): the GPU objects and uploads go through stage(name,
        // step, MB) in order instead of running here (null: at once, the players); the tier is used only after every staged step ran, and
        // Dispose releases what the steps made so far
        internal WarpTierGpu(ComputeShader compute, SkeletonBody b, float lvBodyM, int gridN = WarpTierGrid.DefaultN, int buffers = 1,
            RdfGridGpu tables = null, bool records = true, Action<string, Action, double> stage = null)
        {
            if (buffers < 1) throw new ArgumentOutOfRangeException("buffers");
            i1 = new ComputeBuffer[buffers];
            if (compute == null) throw new ArgumentNullException("compute");
            if (gridN < 1) throw new ArgumentOutOfRangeException("gridN");
            if (stage == null) stage = (n, a, mb) => a();
            cs = compute;
            kernel = cs.FindKernel(KernelName);
            GridN = gridN;
            Texels = WarpTierGrid.Count(gridN);
            Records = records;
            parameters = new Vector4(lvBodyM, records ? 1f : 0f, 0f, 0f);
            preparation = b.Climate.PrepareConvection();
            ownsTables = tables == null;
            packed = new ComputeBuffer[buffers];
            StageSteps(stage, this, b, tables, gridN, buffers, records);
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            dynVec = RdfGridGpu.DynVectors(b);
            windVec = RdfGridGpu.WindVectors(b);
            compVec = RdfGridGpu.CompVectors(b);
            columnLat = b.Column.LatRows;
            columnZ = b.Column.ZRows;
            columnTop = (float)b.Column.TopE;
            columnGrid = RdfGridGpu.ColumnGrid(b);
            columnEnds = RdfGridGpu.ColumnEnds(b);
        }

        // A3 H1 THE TIER'S START STEPS (engine-free list: g null records them without running; the tests read names and MB): the frame's slot
        // and heads, the lat/lon table in StagedUpload.UnitBytes pieces (3 MB at 256: one SetData was a whole frame's upload), the body's
        // tables (the tier's own, or taken from the RDF host), per held state its I1 records and packed state, the cell buffers
        internal static void StageSteps(Action<string, Action, double> stage, WarpTierGpu g, SkeletonBody b, RdfGridGpu tables, int gridN, int buffers,
            bool records)
        {
            const double mib = 1048576.0;
            int texels = WarpTierGrid.Count(gridN);
            stage("warp_tier.slot", () =>
            {
                g.slot = new ComputeBuffer(RdfPackLayout.SlotFloat4, 16);
                g.heads = new ComputeBuffer(RdfPackLayout.TemplateCap, 16);
            }, (RdfPackLayout.SlotFloat4 + RdfPackLayout.TemplateCap) * 16 / mib);
            stage("warp_tier.latlon_create", () => g.latLon = new ComputeBuffer(texels, 8), texels * 8 / mib);
            // whole texels per piece (a Vector2 per texel: the managed element is the buffer's stride), as RegimeI1Gpu's table
            const int texelsPerChunk = (int)(DensityField.Host.StagedUpload.UnitBytes / 8);
            Vector2[] chunk = null;
            for (int s0 = 0; s0 < texels; s0 += texelsPerChunk)
            {
                int start = s0, count = Math.Min(texelsPerChunk, texels - s0);
                stage("warp_tier.latlon#" + start / texelsPerChunk, () =>
                {
                    float[] t = WarpTierGrid.LatLonTable(gridN);
                    if (chunk == null) chunk = new Vector2[texelsPerChunk];
                    for (int i = 0; i < count; i++) chunk[i] = new Vector2(t[2 * (start + i)], t[2 * (start + i) + 1]);
                    g.latLon.SetData(chunk, 0, start, count);
                }, count * 8 / mib);
            }
            if (tables == null)
            {
                stage("warp_tier.tables", () =>
                {
                    g.water = new ComputeBuffer(b.Water != null ? b.Water.Length : 1, 4);
                    g.water.SetData(b.Water ?? new float[1]);
                    g.heff = new ComputeBuffer(b.HEff != null ? b.HEff.Length : 1, 4);
                    g.heff.SetData(b.HEff ?? new float[1]);
                    g.dsst = new ComputeBuffer(b.DsstPacked != null ? b.DsstPacked.Length : 1, 4);
                    g.dsst.SetData(b.DsstPacked ?? new uint[1]);
                    g.column = RdfGridGpu.ColumnBuffer(b);
                    g.columnAxes = RdfGridGpu.ColumnAxesBuffer(b);
                    g.columnCells = RdfGridGpu.ColumnCellsBuffer(b);
                }, b == null ? 0.0 : 4.0 * ((b.Water != null ? b.Water.Length : 1) + (b.HEff != null ? b.HEff.Length : 1) + (b.DsstPacked != null ? b.DsstPacked.Length : 1)) / mib);
            }
            else
            {
                stage("warp_tier.tables", () =>
                {
                    g.water = tables.WaterBuffer;
                    g.heff = tables.HEffBuffer;
                    g.dsst = tables.DsstBuffer;
                    g.column = tables.ColumnNodes;
                    g.columnAxes = tables.ColumnAxes;
                    g.columnCells = tables.ColumnCells;
                }, 0.0);
            }
            for (int n = 0; n < buffers; n++)
            {
                int k = n;
                stage("warp_tier.state#" + k, () =>
                {
                    g.i1[k] = new ComputeBuffer(records ? (int)((long)texels * I1Layout.StrideBytes / 4) : 1, 4, ComputeBufferType.Raw);
                    g.packed[k] = new ComputeBuffer(texels, DensityField.Chain.FieldChainState.Bytes);
                }, ((double)texels * DensityField.Chain.FieldChainState.Bytes + (records ? (double)texels * I1Layout.StrideBytes : 4.0)) / mib);
            }
            stage("warp_tier.cells", () => g.Cells = new CellSteeringGpu(b.RadiusM, gridN), CellSteeringPack.MaxUploadBytes / mib);
        }

        // GPF-1 item 2: the tier state's packed weather state (FieldChainState) on its grid, per buffer
        private readonly ComputeBuffer[] packed;
        private static readonly int IdPacked = Shader.PropertyToID("_WarpPacked");
        internal ComputeBuffer PackedOf(int buffer) { return packed[buffer]; }

        // the uploaded state's steered deep cells (P22 round 2; WarpTierFrame.CellPack at the tier grid; null until the start's last step)
        internal CellSteeringGpu Cells { get; private set; }

        internal ComputeBuffer I1 { get { return I1Of(Target); } }

        internal ComputeBuffer I1Of(int buffer)
        {
            if (!Records) throw new InvalidOperationException("this warp tier keeps no I1 records (records: false)");
            return i1[buffer];
        }

        internal readonly bool Records;

        internal double VramMb
        {
            get
            {
                // the shared tables count with the RDF host (once)
                long n = (long)slot.count * 16 + (long)heads.count * 16 + (long)latLon.count * 8 + (long)i1[0].count * 4 * i1.Length + Cells.Bytes
                         + (long)packed[0].count * packed[0].stride * packed.Length;
                if (ownsTables)
                    n += (long)water.count * 4 + (long)heff.count * 4 + (long)dsst.count * 4 + (long)column.count * column.stride + (long)columnAxes.count * columnAxes.stride
                         + (long)columnCells.count * columnCells.stride;
                return n / 1048576.0;
            }
        }

        // the frame's snapshot slot and head spirals (KB)
        internal void Upload(WarpTierFrame f)
        {
            float[] s = f.Slot;
            for (int i = 0; i < slotV.Length; i++) slotV[i] = new Vector4(s[4 * i], s[4 * i + 1], s[4 * i + 2], s[4 * i + 3]);
            slot.SetData(slotV);
            float[] h = f.Heads;
            for (int i = 0; i < headV.Length; i++) headV[i] = new Vector4(h[4 * i], h[4 * i + 1], h[4 * i + 2], h[4 * i + 3]);
            heads.SetData(headV);
            // the state's alive cells (a list beyond the capacity steers nothing and is counted: WarpTierHost.CellOverflowFrames)
            if (f.CellPack.Fits && f.CellPack.GridN == GridN) Cells.Upload(f.CellPack);
            else Cells.Clear(f.Ut);
            Ut = f.Ut;
        }

        private void FillForces(double ut)
        {
            for (int i = 0; i < forceV.Length; i++) forceV[i] = Vector4.zero;
            if (Forces == null) return;
            for (int k = 0; k < Forces.Length && k < I11Force.MaxForces; k++)
            {
                I11Force f = Forces[k];
                if (f == null || !f.Active(ut)) continue;
                double cl = Math.Cos(f.LatRad);
                forceV[4 * k] = new Vector4((float)(cl * Math.Cos(f.LonRad)), (float)(cl * Math.Sin(f.LonRad)), (float)Math.Sin(f.LatRad), (float)f.RadiusM);
                forceV[4 * k + 1] = new Vector4((float)f.RhLow, (float)f.RhMid, (float)f.RhHigh, (float)I11Force.EdgeShare);
                forceV[4 * k + 2] = new Vector4((float)f.WLowE, (float)f.WMidE, (float)f.WHighE, 1f);
                // the forced decoupled share and deep drive (RegimeI1Gpu; was missing here: the tier's forced regimes lacked D since P21)
                forceV[4 * k + 3] = new Vector4((float)f.ForcedDecoupled, (float)f.ForcedDeep, 0f, 0f);
            }
        }

        // the tier's texels [first, first + count) of the uploaded frame
        internal bool Dispatch(int first, int count)
        {
            if (double.IsNaN(Ut) || count <= 0 || first < 0 || first + count > Texels) return false;
            if (!climatePacked)
            {
                if (preparation != null) RegimeI1Gpu.PackDeepClimate(preparation.GetAwaiter().GetResult(), deepClimate);
                climatePacked = true;
            }
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb);
            cb.SetComputeVectorArrayParam(cs, IdBody, bodyVec);
            cb.SetComputeVectorArrayParam(cs, IdDyn, dynVec);
            cb.SetComputeVectorArrayParam(cs, RdfGridGpu.IdWind, windVec);
            cb.SetComputeVectorArrayParam(cs, IdComp, compVec);
            cb.SetComputeBufferParam(cs, kernel, IdColumn, column);
            cb.SetComputeBufferParam(cs, kernel, IdColumnAxes, columnAxes);
            cb.SetComputeBufferParam(cs, kernel, IdColumnCells, columnCells);
            cb.SetComputeIntParam(cs, IdColumnLat, columnLat);
            cb.SetComputeVectorParam(cs, IdColumnGrid, columnGrid);
            cb.SetComputeVectorParam(cs, IdColumnEnds, columnEnds);
            cb.SetComputeIntParam(cs, IdColumnZ, columnZ);
            cb.SetComputeFloatParam(cs, IdColumnTop, columnTop);
            cb.SetComputeVectorParam(cs, IdParams, parameters);
            FillForces(Ut);
            cb.SetComputeVectorArrayParam(cs, IdForce, forceV);
            cb.SetComputeVectorArrayParam(cs, RegimeI1Gpu.IdDeepClimate, deepClimate);
            dispatchParams[0] = first;
            dispatchParams[1] = count;
            cb.SetComputeIntParams(cs, IdDispatch, dispatchParams);
            cb.SetComputeBufferParam(cs, kernel, IdSlots, slot);
            cb.SetComputeBufferParam(cs, kernel, IdHeads, heads);
            cb.SetComputeBufferParam(cs, kernel, IdWater, water);
            cb.SetComputeBufferParam(cs, kernel, IdHEff, heff);
            cb.SetComputeBufferParam(cs, kernel, RegimeI1Gpu.IdDsst, dsst);
            cb.SetComputeBufferParam(cs, kernel, IdLatLon, latLon);
            cb.SetComputeBufferParam(cs, kernel, IdI1, i1[Target]);
            cb.SetComputeBufferParam(cs, kernel, IdPacked, packed[Target]);
            Cells.Bind(cb, cs, kernel);
            cb.DispatchCompute(cs, kernel, (count + GroupSize - 1) / GroupSize, 1, 1);
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
            Dispatches++;
            return true;
        }

        public void Dispose()
        {
            foreach (ComputeBuffer x in ownsTables ? new[] { slot, heads, latLon, water, heff, dsst, column, columnAxes, columnCells } : new[] { slot, heads, latLon })
                if (x != null) x.Release();
            for (int k = 0; k < i1.Length; k++)
            {
                if (i1[k] != null) i1[k].Release();
                if (packed[k] != null) packed[k].Release();
            }
            slot = heads = latLon = water = heff = dsst = column = columnAxes = columnCells = null;
            // A3 H1: a half-made staged start has no cell buffers yet
            if (Cells != null) Cells.Dispose();
            Cells = null;
            cb.Release();
        }
    }

    // THE WARP TIER (S0-PLAN P21 Out "W ... from skeleton + coarse regime diagnosis, feeding Advect() map mode"; D-P21-4 strided states):
    // while I12 names class W, the host keeps WarpTierPlan's ring of tier STATES on the strided lattice: per frame it (1) dispatches the next
    // GPU slice of the state being built (Slices per state, one per frame), (2) or uploads that state's CPU part when the worker has it, (3)
    // or asks the worker for the next state the plan names (the bracket of WeatherUt, then one ahead). The stride follows the rate and the
    // worker's measured state cost (WarpTierPlan.StrideFor). A reader takes only a bracket of COMPLETE states (TryBracket); the field's
    // blend between them is not built (P21-REPORT, D-P21-3). A cut drops every state. It hands Advect() the rotating systems of the newest
    // complete state (Advect.Frames); the steering wind of W's maps is Advect's own G-OBJ wind (Advect.WindOf).
    internal sealed class WarpTierHost : IDisposable, II1KeySource
    {
        // [MEASURED] P21 p21-t2d: the 256^2 tier's whole-grid median 0.664 ms; slices per state = ceil(0.664 / 0.1) (P2 T2's W bar per
        // frame; the bar stays open until K5, D-P21-2)
        internal const int DefaultSlices = 7;

        private readonly Skeleton.Skeleton workerSkeleton;
        private WarpTierWorker worker;
        internal readonly WarpTierGpu Gpu;
        internal readonly WarpTierPlan Plan;
        internal readonly int Slices;
        private readonly List<WeatherEntity> rotating = new List<WeatherEntity>();
        private bool uploaded;
        private int sliceDone;

        // the newest complete state's UT (NaN: none), the last state's CPU ms; states completed; whether the stride met the W share
        internal double ShownUt { get; private set; } = double.NaN;
        internal double LastCpuMs { get; private set; } = double.NaN;
        internal int Frames { get; private set; }
        internal bool WithinShare { get; private set; }
        internal double WorkerBusyMs { get { return worker.BusyMs; } }
        // THE OVERFLOW ROW (D-P21-1 item 3; D-P20-3 (2) "an overflow row"): cells beyond the buffer (WeatherCellList.Capacity) in the shown frame (deep cells cut,
        // never a system; WeatherCellList.At's fixed order) and the frames that had any; never silent
        internal int CellOverflow { get; private set; }
        internal int CellOverflowFrames { get; private set; }
        internal IList<WeatherEntity> Rotating { get { return rotating; } }
        // the least real seconds between two states (0: the worker load alone sets the stride, P21's measurement)
        internal double MinStateRealS;

        // generator: the same body's GeneratorI1Host, whose RDF host's tables the tier reads (D-P21-6 (2)); null: the tier uploads its own
        // A3 H1 (D-GF-54, rev 4 B8: the first frame at class W built the whole tier in one main-thread frame): prepared, the worker's
        // Skeleton made on a pool thread (null: made here); stage, the worker's threads and the GPU objects and uploads go through
        // stage(name, step, MB) in order (null: at once, the players); the host uses the tier only after every staged step ran
        internal WarpTierHost(ComputeShader regimeCompute, SkeletonBody body, float lvBodyM, int gridN = WarpTierGrid.DefaultN, int slices = DefaultSlices,
            GeneratorI1Host generator = null, bool records = true, Skeleton.Skeleton prepared = null, Action<string, Action, double> stage = null,
            WarpTierBuilder preparedBuilder = null)
        {
            if (body == null) throw new ArgumentNullException("body");
            if (stage == null) stage = (n, a, mb) => a();
            Slices = Math.Max(1, slices);
            Plan = new WarpTierPlan(Slices, body.Lattice.KeyframeSeconds);
            workerSkeleton = preparedBuilder != null ? preparedBuilder.Skeleton : prepared ?? new Skeleton.Skeleton(body);
            Gpu = new WarpTierGpu(regimeCompute, body, lvBodyM, gridN, WarpTierPlan.Held, generator != null ? generator.Rdf : null, records, stage);
            Skeleton.Skeleton sk = workerSkeleton;
            // LOAD PATH: the builder (its cell list and tracks) may come made from the pool thread (preparedBuilder)
            stage("warp_tier.worker", () => worker = new WarpTierWorker(sk, gridN, "ReDefinition warp tier", preparedBuilder) { Prefetching = false }, 0.0);
        }

        internal void Reset()
        {
            if (held != null) worker.Recycle(held);
            held = null;
            worker.Clear();
            Plan.Reset();
            uploaded = false;
            sliceDone = 0;
            ShownUt = double.NaN;
            rotating.Clear();
        }

        // the rate the class follows (FilteredRate, or s x FilteredRate under the viewer's speed control), as Advect.ClassRate
        private static double Rate(TimeRecord t) { return double.IsNaN(t.Speed) ? t.FilteredRate : t.Speed * t.FilteredRate; }

        // [MEASURED] P21 p21-t2d: the whole state's GPU median 0.664 ms (the class comment above); one slice's estimate
        internal const double StateGpuMs = 0.664;
        internal double SliceMs { get { return StateGpuMs / Slices; } }
        // D-GF-49: the last Frame dispatched a GPU slice (the host books SliceMs in its pot) / held one back (no room in the pot)
        internal bool DispatchedSlice { get; private set; }
        internal bool HeldSlice { get; private set; }

        // A3 H5 (rev 4 B2): a state's upload (WarpTierGpu.Upload: the slot, the head spirals and the cell list or its empty index,
        // main-thread SetData) is booked like a slice, by its bytes at the measured upload rate
        internal static long StateUploadBytes(CellSteeringPack cells, bool cellsFit)
        {
            return ((long)RdfPackLayout.SlotFloat4 + RdfPackLayout.TemplateCap) * 16 + (cellsFit ? cells.UploadBytes : (CellSteeringPack.Tiles + 1L) * 4);
        }

        // the last Frame uploaded a state (the host books UploadMsLast) / held one back (it did not fit the room: kept for the next frame)
        internal bool UploadedState { get; private set; }
        internal bool HeldUpload { get; private set; }
        internal double UploadMsLast { get; private set; }
        private WarpTierFrame held;

        // gpuAllowed false: a GPU slice due now waits (the host's pot has no room); uploadRoomMs: the most a state's upload may cost this
        // frame (A3 H5; a larger one waits, its state kept); the worker's requests go on. LOAD PATH (D-GF-105, LOAD-PATH-DESIGN 2, deviation
        // V4): standIn - the host's coarse stand-in while the full classes have no bracket - builds the bracket at the current UT in any
        // class (the stride from the rate as under W: 600 s at 1x)
        internal void Frame(TimeRecord t, bool gpuAllowed = true, double uploadRoomMs = double.PositiveInfinity, bool standIn = false)
        {
            DispatchedSlice = false;
            HeldSlice = false;
            UploadedState = false;
            HeldUpload = false;
            UploadMsLast = 0.0;
            if (t.Cut != CutReason.None) Reset();
            if (t.RateClass != RateClass.W && !standIn) return;
            int b = Plan.Building;
            if (b >= 0 && uploaded)
            {
                if (!Gpu.ClimateReady) return;
                if (!gpuAllowed)
                {
                    HeldSlice = true;
                    return;
                }
                DispatchedSlice = true;
                // (1) one GPU slice of the state being built
                int first = (int)((long)Gpu.Texels * sliceDone / Slices), count = (int)((long)Gpu.Texels * (sliceDone + 1) / Slices) - first;
                Gpu.Target = b;
                Gpu.Dispatch(first, count);
                if (++sliceDone >= Slices)
                {
                    Plan.Completed(b);
                    uploaded = false;
                    ShownUt = double.IsNaN(ShownUt) ? Plan.StateUt(b) : Math.Max(ShownUt, Plan.StateUt(b));
                    Frames++;
                }
                return;
            }
            if (b >= 0)
            {
                // (2) the state's CPU part from the worker (or the one held back last frame)
                WarpTierFrame f = held;
                held = null;
                if (f == null && !worker.TryTake(out f)) return;
                if (f.Ut != Plan.StateUt(b))
                {
                    worker.Recycle(f);
                    return;
                }
                double ms = DensityField.Host.StagedStart.UploadMs(StateUploadBytes(f.CellPack, f.CellPack.Fits && f.CellPack.GridN == Gpu.GridN));
                if (ms > uploadRoomMs)
                {
                    held = f;
                    HeldUpload = true;
                    return;
                }
                Gpu.Upload(f);
                UploadedState = true;
                UploadMsLast = ms;
                uploaded = true;
                sliceDone = 0;
                LastCpuMs = f.TotalMs;
                // the list's entries beyond its capacity and the tile items beyond theirs (either refuses the state's cell upload)
                CellOverflow = f.CellOverflow + f.CellPack.ItemOverflow;
                if (CellOverflow > 0) CellOverflowFrames++;
                rotating.Clear();
                rotating.AddRange(f.Rotating);
                worker.Recycle(f);
                return;
            }
            // (3) the stride for this rate from the worker's last state cost, then the next state the plan names
            double cost = worker.LastBuildMs;
            if (!double.IsNaN(cost))
            {
                bool within;
                int m = WarpTierPlan.StrideFor(Rate(t), cost, Slices, Plan.LatticeS, out within);
                // GF-BUGS-1 check F2: a reader that needs real time per state (the game field: a readback, a decode and a ~2.3 s build) gets
                // states no closer than MinStateRealS of real time
                double rate = Rate(t);
                if (MinStateRealS > 0.0 && rate > 0.0)
                    while (m < WarpTierPlan.MaxStrideExp && Plan.LatticeS * (1L << m) / rate < MinStateRealS) m++;
                Plan.SetStride(m);
                WithinShare = within;
            }
            double su;
            int buf;
            if (Plan.Next(t.WeatherUt, out su, out buf)) worker.Request(su);
        }

        // the reader's bracket of complete states (WarpTierPlan.TryBracket) and its I1 buffers
        internal bool TryBracket(double weatherUt, out int bufA, out int bufB, out double alpha, out double lagS)
        {
            return Plan.TryBracket(weatherUt, out bufA, out bufB, out alpha, out lagS);
        }

        // II1KeySource (GF-BUGS-1 item 1: the game host's field reads the tier's complete states as keyframes)
        public int KeyBuffers { get { return WarpTierPlan.Held; } }
        public bool KeyReady(int buffer) { return Plan.Ready(buffer); }
        public double KeyUtOf(int buffer) { return Plan.Ready(buffer) ? Plan.StateUt(buffer) : double.NaN; }
        public ComputeBuffer I1(int buffer) { return Gpu.I1Of(buffer); }
        // the worker's CPU ms since the start (the warp pass's worker row)
        internal double WorkerMsTotal { get { return worker.BusyMs; } }

        public void Dispose()
        {
            Gpu.Dispose();
            // A3 H1: a half-made staged start has no worker yet
            if (worker != null) worker.Dispose();
        }
    }
}
