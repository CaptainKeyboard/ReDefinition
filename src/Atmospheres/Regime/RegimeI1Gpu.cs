using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.Regime
{
    // THE REGIME PASS'S SLICES (engine-free): which keyframe (UT, buffer) the pass writes and how many of its Slices are dispatched. A
    // different keyframe restarts it; the pass is complete when every slice is dispatched (GPU order: every later reader sees it).
    internal sealed class RegimeSliceSequence
    {
        internal readonly int Slices, Texels;
        private double keyUt = double.NaN;
        private int buffer = -1, done;
        private bool packUploaded, cellsUploaded;

        internal RegimeSliceSequence(int texels, int slices)
        {
            if (slices < 1 || texels < slices) throw new ArgumentOutOfRangeException("slices");
            Texels = texels;
            Slices = slices;
        }

        internal double KeyUt { get { return keyUt; } }
        internal int Buffer { get { return buffer; } }
        internal bool PackUploaded { get { return packUploaded; } }
        // the keyframe's packed alive cell list is uploaded (P22 round 2; GeneratorI1Host)
        internal bool CellsUploaded { get { return cellsUploaded; } }
        internal bool Complete { get { return buffer >= 0 && done >= Slices; } }

        internal void Reset()
        {
            keyUt = double.NaN;
            buffer = -1;
            done = 0;
            packUploaded = false;
            cellsUploaded = false;
        }

        // the keyframe to write (a different one restarts the pass)
        internal void Begin(double ut, int buf)
        {
            if (ut == keyUt && buf == buffer) return;
            keyUt = ut;
            buffer = buf;
            done = 0;
            packUploaded = false;
            cellsUploaded = false;
        }

        internal void PackSent() { packUploaded = true; }

        internal void CellsSent() { cellsUploaded = true; }

        // the next slice's texel range (false: complete)
        internal bool Next(out int first, out int count)
        {
            first = count = 0;
            if (buffer < 0 || done >= Slices) return false;
            first = (int)((long)Texels * done / Slices);
            count = (int)((long)Texels * (done + 1) / Slices) - first;
            return true;
        }

        internal void Dispatched() { if (done < Slices) done++; }
    }

    // THE CELL BUFFERS OF A REGIME KERNEL (P22 round 2; I1Regime.cginc RegGatherCells): _RegCells (two float4 per cell, CellSteeringPack.Cells
    // up to WeatherCellList.Capacity), _RegCellIndex (CellSteeringPack.Index) and _RegCellParams (the body's radius, the grid's texel radius,
    // the grid's texels per face edge). Empty (no cell steers) until the first Upload. Upload: only a pack that fits (never a cut list).
    internal sealed class CellSteeringGpu : IDisposable
    {
        internal static readonly int IdCells = Shader.PropertyToID("_RegCells"), IdIndex = Shader.PropertyToID("_RegCellIndex"),
            IdParams = Shader.PropertyToID("_RegCellParams");

        private ComputeBuffer cells, index;
        private readonly Vector4[] cellV = new Vector4[2 * CellSteeringPack.CellCapacity];
        private Vector4 parameters;
        internal readonly int GridN;

        internal CellSteeringGpu(double bodyRadiusM, int gridN)
        {
            GridN = gridN;
            cells = new ComputeBuffer(cellV.Length, 16);
            index = new ComputeBuffer(CellSteeringPack.IndexLength, 4);
            cells.SetData(cellV);
            index.SetData(new uint[CellSteeringPack.IndexLength]);
            parameters = new Vector4((float)bodyRadiusM, (float)CellSteering.TexelRadiusM(bodyRadiusM, gridN), gridN, 0f);
        }

        // the cells of the last upload
        internal int Count { get; private set; }
        internal double Ut { get; private set; } = double.NaN;

        internal void Upload(CellSteeringPack p)
        {
            if (!p.Fits) throw new InvalidOperationException("a cell pack beyond the capacity is never uploaded (the keyframe is refused)");
            if (p.GridN != GridN) throw new ArgumentException("the cell pack's tile index serves another grid", "p");
            float[] c = p.Cells;
            for (int i = 0; i < 2 * p.Count; i++) cellV[i] = new Vector4(c[4 * i], c[4 * i + 1], c[4 * i + 2], c[4 * i + 3]);
            if (p.Count > 0) cells.SetData(cellV, 0, 0, 2 * p.Count);
            index.SetData(p.Index, 0, 0, CellSteeringPack.Tiles + 1 + p.Items);
            parameters = new Vector4((float)p.BodyRadiusM, (float)p.TexelRadiusM, p.GridN, 0f);
            Count = p.Count;
            Ut = p.Ut;
        }

        // no cell steers (an empty index)
        internal void Clear(double ut)
        {
            index.SetData(EmptyStarts, 0, 0, EmptyStarts.Length);
            Count = 0;
            Ut = ut;
        }

        private static readonly uint[] EmptyStarts = new uint[CellSteeringPack.Tiles + 1];

        internal void Bind(CommandBuffer cb, ComputeShader cs, int kernel)
        {
            cb.SetComputeBufferParam(cs, kernel, IdCells, cells);
            cb.SetComputeBufferParam(cs, kernel, IdIndex, index);
            cb.SetComputeVectorParam(cs, IdParams, parameters);
        }

        internal long Bytes { get { return (long)cells.count * cells.stride + (long)index.count * index.stride; } }

        public void Dispose()
        {
            if (cells != null) cells.Release();
            if (index != null) index.Release();
            cells = index = null;
        }
    }

    // THE GPU HOST OF THE REGIME PASS (S0 P20b; D-P20-1; ReDefinitionAtmospheresRegime.compute): the I1 keyframe buffers (RdfKeyframePlan.Held
    // ByteAddressBuffers of L0Cube.Count records at I1Layout.StrideBytes), the keyframe snapshot's slot, the texel centres and P11's raster.
    // Dispatch: ONE slice per call (one call per frame), recorded in a CommandBuffer that a caller may bracket (the player's timestamps).
    // ALLOCATION-FREE per call: cached ids, a cached int[4], the slot converted into a reused Vector4[].
    // VRAM: 3 packed states of 16 B per texel (25 MB each at grid L0 512; the bracket plus the keyframe ahead, the RDF plan's Held = 3); the
    // 120 B I1 records (189 MB each at 512) only with records (the player's parity scenes).
    internal sealed class RegimeI1Gpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresRegime";
        internal const int GroupSize = 64;
        // [CLAUDE] the pass's slices per keyframe; none changes a result (each texel is a pure function); set from the gate's timing
        // D-GF-49 (draft B4): 64 -> 96 so a slice (0.147 ms max measured at 64, gpf1-512-rdfcost3) is ~0.098 ms: <= B / 4 at B 0.5 ms and
        // inside the lowest pose's B ~0.13 ms
        internal const int DefaultSlices = 96;
        internal const int MeasuredSlices = 64;

        private static readonly int IdBody = Shader.PropertyToID("_RdfBody"), IdSlots = Shader.PropertyToID("_RdfSlots");
        private static readonly int IdWater = Shader.PropertyToID("_RdfWater"), IdHEff = Shader.PropertyToID("_RdfHEff");
        // GEN-1 item 3: the east-basin dSST raster (RdfDsstAt)
        internal static readonly int IdDsst = Shader.PropertyToID("_RdfDsst");
        private static readonly int IdLatLon = Shader.PropertyToID("_RegLatLon"), IdRh = Shader.PropertyToID("_RegRh");
        private static readonly int IdI1 = Shader.PropertyToID("_RegI1"), IdDispatch = Shader.PropertyToID("_RegDispatch");
        private static readonly int IdParams = Shader.PropertyToID("_RegParams");

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        // the body's dynamics reference table (D-MOD-1 G1, _RdfDyn)
        private static readonly int IdDyn = Shader.PropertyToID("_RdfDyn");
        private readonly Vector4[] dynVec, windVec;
        // the body's generator column (D-MOD-1 G2)
        private static readonly int IdColumn = Shader.PropertyToID("_RdfColumn"), IdColumnZ = Shader.PropertyToID("_RdfColumnZ"),
            IdColumnTop = Shader.PropertyToID("_RdfColumnTop"), IdColumnAxes = Shader.PropertyToID("_RdfColumnAxes"),
            IdColumnLat = Shader.PropertyToID("_RdfColumnLat");
        private ComputeBuffer column, columnAxes, columnCells;
        private static readonly int IdColumnCells = Shader.PropertyToID("_RdfColumnCells");
        private readonly int columnLat;
        private static readonly int IdColumnGrid = Shader.PropertyToID("_RdfColumnGrid");
        private readonly Vector4 columnGrid, columnEnds;
        private static readonly int IdColumnEnds = Shader.PropertyToID("_RdfColumnEnds");
        // the body's composition table (D-MOD-1 G3, _RdfComp)
        private static readonly int IdComp = Shader.PropertyToID("_RdfComp");
        private readonly Vector4[] compVec;
        private readonly int columnZ;
        private readonly float columnTop;
        private readonly Vector4[] slotV = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly int[] dispatchParams = new int[4];
        private readonly Vector4 parameters;
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition regime I1" };
        private ComputeBuffer slot, latLon, water, heff, dsst;
        private readonly ComputeBuffer[] i1 = new ComputeBuffer[RdfKeyframePlan.Held];
        // GPF-1 item 2: the packed weather state per held keyframe (FieldChainState, 16 B per texel; the chain's bake reads it)
        private readonly ComputeBuffer[] packed = new ComputeBuffer[RdfKeyframePlan.Held];
        private static readonly int IdPacked = Shader.PropertyToID("_RegPacked");
        internal readonly RegimeSliceSequence Sequence;

        internal Action<CommandBuffer> BeforeDispatch, AfterDispatch;
        internal int Dispatches { get; private set; }
        // the I11 forced regimes (test overrides; null in a player's game): those active at the keyframe UT enter every slice (_RegForce)
        internal I11Force[] Forces;
        private static readonly int IdForce = Shader.PropertyToID("_RegForce");
        internal static readonly int IdDeepClimate = Shader.PropertyToID("_RegDeepClimate");
        private readonly System.Threading.Tasks.Task<DeepClimate> preparation;
        private readonly Vector4[] deepClimate = new Vector4[ClimateTable.Bands];
        private bool climatePacked;

        internal static void PackDeepClimate(DeepClimate climate, Vector4[] packed)
        {
            if (climate != null)
                for (int i = 0; i < packed.Length; i++)
                    packed[i] = new Vector4((float)climate.Offset[i], (float)climate.Ocean[i], (float)climate.Land[i], 1f);
        }
        private readonly Vector4[] forceV = new Vector4[4 * I11Force.MaxForces];

        private void FillForces(double keyUt)
        {
            for (int i = 0; i < forceV.Length; i++) forceV[i] = Vector4.zero;
            if (Forces == null) return;
            for (int k = 0; k < Forces.Length && k < I11Force.MaxForces; k++)
            {
                I11Force f = Forces[k];
                if (f == null || !f.Active(keyUt)) continue;
                double cl = Math.Cos(f.LatRad);
                forceV[4 * k] = new Vector4((float)(cl * Math.Cos(f.LonRad)), (float)(cl * Math.Sin(f.LonRad)), (float)Math.Sin(f.LatRad), (float)f.RadiusM);
                forceV[4 * k + 1] = new Vector4((float)f.RhLow, (float)f.RhMid, (float)f.RhHigh, (float)I11Force.EdgeShare);
                forceV[4 * k + 2] = new Vector4((float)f.WLowE, (float)f.WMidE, (float)f.WHighE, 1f);
                forceV[4 * k + 3] = new Vector4((float)f.ForcedDecoupled, (float)f.ForcedDeep, 0f, 0f);
            }
        }

        // CLEAN-1 (DUPLICATION-AUDIT 4.6): whether the body's tables (water, h_eff, the generator column) are this pass's own; false: the RDF
        // host's (tables), which uploads them once and releases them
        private readonly bool ownsTables;

        // tables: the RDF host of the same body, whose read-only tables the pass reads (GeneratorI1Host); null uploads its own
        // records: the 120 B I1 records are kept besides the packed state (the player's parity scenes read them through I1); false in the
        // game, which reads only the packed state (GPF-1 item 1, D-GF-33: 3 x 189 MB at grid L0 512)
        // stage (GF-BIND, the field host's staged start): the GPU objects and uploads go through stage(name, step, MB) in order instead of
        // running here (null: at once); the pass is used only after every staged step ran. The tables of an RDF host are taken in a step
        // staged after that host's own uploads.
        internal RegimeI1Gpu(ComputeShader compute, SkeletonBody b, float lvBodyM, int slices = DefaultSlices, RdfGridGpu tables = null,
            bool records = true, Action<string, Action, double> stage = null)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            if (stage == null) stage = (n, a, mb) => a();
            cs = compute;
            kernel = cs.FindKernel("RegimeI1");
            Sequence = new RegimeSliceSequence(L0Cube.Count, slices);
            Records = records;
            parameters = new Vector4(lvBodyM, records ? 1f : 0f, 0f, 0f);
            preparation = b.Climate.PrepareConvection();
            stage("regime.slot", () => slot = new ComputeBuffer(RdfPackLayout.SlotFloat4, 16), RdfPackLayout.SlotFloat4 * 16 / 1048576.0);
            stage("regime.latlon_create", () => latLon = new ComputeBuffer(L0Cube.Count, 8), L0Cube.Count * 8 / 1048576.0);
            // the 12.6 MB lat/lon table in chunks of whole texels (a Vector2 per texel: the managed element is the buffer's stride); GF-BUGS-4
            // rebind fix: 64 KiB per step (was 2 MB), estimate 0.11 ms within the lowest pose's headroom (StagedUpload.UnitBytes)
            const int texelsPerChunk = (int)(DensityField.Host.StagedUpload.UnitBytes / 8);
            Vector2[] chunk = null;
            for (int s0 = 0; s0 < L0Cube.Count; s0 += texelsPerChunk)
            {
                int start = s0, count = Math.Min(texelsPerChunk, L0Cube.Count - s0);
                stage("regime.latlon#" + start / texelsPerChunk, () =>
                {
                    float[] t = WarpTierGrid.LatLonTable(L0Cube.N);
                    if (chunk == null) chunk = new Vector2[texelsPerChunk];
                    for (int i = 0; i < count; i++) chunk[i] = new Vector2(t[2 * (start + i)], t[2 * (start + i) + 1]);
                    latLon.SetData(chunk, 0, start, count);
                }, count * 8 / 1048576.0);
            }
            ownsTables = tables == null;
            if (ownsTables)
            {
                stage("regime.tables", () =>
                {
                    water = new ComputeBuffer(b.Water != null ? b.Water.Length : 1, 4);
                    water.SetData(b.Water ?? new float[1]);
                    heff = new ComputeBuffer(b.HEff != null ? b.HEff.Length : 1, 4);
                    heff.SetData(b.HEff ?? new float[1]);
                    dsst = new ComputeBuffer(b.DsstPacked != null ? b.DsstPacked.Length : 1, 4);
                    dsst.SetData(b.DsstPacked ?? new uint[1]);
                    column = RdfGridGpu.ColumnBuffer(b);
                    columnAxes = RdfGridGpu.ColumnAxesBuffer(b);
                    columnCells = RdfGridGpu.ColumnCellsBuffer(b);
                }, 4.0 * ((b.Water != null ? b.Water.Length : 1) + (b.HEff != null ? b.HEff.Length : 1) + (b.DsstPacked != null ? b.DsstPacked.Length : 1)) / 1048576.0);
            }
            else
            {
                stage("regime.tables", () =>
                {
                    water = tables.WaterBuffer;
                    heff = tables.HEffBuffer;
                    dsst = tables.DsstBuffer;
                    column = tables.ColumnNodes;
                    columnAxes = tables.ColumnAxes;
                    columnCells = tables.ColumnCells;
                }, 0.0);
            }
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            dynVec = RdfGridGpu.DynVectors(b);
            windVec = RdfGridGpu.WindVectors(b);
            columnLat = b.Column.LatRows;
            columnGrid = RdfGridGpu.ColumnGrid(b);
            columnEnds = RdfGridGpu.ColumnEnds(b);
            compVec = RdfGridGpu.CompVectors(b);
            columnZ = b.Column.ZRows;
            columnTop = (float)b.Column.TopE;
            for (int n = 0; n < RdfKeyframePlan.Held; n++)
            {
                int k = n;
                stage("regime.packed#" + k, () =>
                {
                    i1[k] = new ComputeBuffer(records ? (int)(I1Layout.KeyframeBytes() / 4) : 1, 4, ComputeBufferType.Raw);
                    packed[k] = new ComputeBuffer(L0Cube.Count, DensityField.Chain.FieldChainState.Bytes);
                }, ((double)L0Cube.Count * DensityField.Chain.FieldChainState.Bytes + (records ? I1Layout.KeyframeBytes() : 4)) / 1048576.0);
            }
            stage("regime.cells", () => Cells = new CellSteeringGpu(b.RadiusM, L0Cube.N), 0.5);
        }

        // the keyframe's steered deep cells (P22 round 2; empty until UploadCells)
        internal CellSteeringGpu Cells { get; private set; }

        // the keyframe's packed alive cell list (GeneratorI1Host: only a pack that fits; the keyframe is refused otherwise)
        internal void UploadCells(CellSteeringPack p)
        {
            Cells.Upload(p);
            Sequence.CellsSent();
        }

        // the I1 keyframe of a buffer (ByteAddressBuffer, I1Record.cginc's layout)
        internal ComputeBuffer I1(int buffer)
        {
            if (!Records) throw new InvalidOperationException("this regime pass keeps no I1 records (records: false)");
            return i1[buffer];
        }

        internal readonly bool Records;

        // the packed weather state of a buffer (StructuredBuffer<uint4>, FieldChainState's layout)
        internal ComputeBuffer Packed(int buffer) { return packed[buffer]; }

        internal double VramMb
        {
            get
            {
                // the shared tables count with the RDF host (once)
                long n = (long)slot.count * slot.stride + (long)latLon.count * latLon.stride + Cells.Bytes;
                if (ownsTables)
                    n += (long)water.count * 4 + (long)heff.count * 4 + (long)dsst.count * 4 + (long)column.count * column.stride + (long)columnAxes.count * columnAxes.stride
                         + (long)columnCells.count * columnCells.stride;
                for (int k = 0; k < i1.Length; k++) n += (long)i1[k].count * 4 + (long)packed[k].count * packed[k].stride;
                return n / 1048576.0;
            }
        }

        // A3 H5: the bytes UploadPack sends (the full slot)
        internal const long PackUploadBytes = (long)RdfPackLayout.SlotFloat4 * 16;

        // the keyframe snapshot's full slot (RdfGridHostCore.KeyPackFloats)
        internal void UploadPack(float[] slotFloats)
        {
            for (int i = 0; i < slotV.Length; i++)
                slotV[i] = new Vector4(slotFloats[4 * i], slotFloats[4 * i + 1], slotFloats[4 * i + 2], slotFloats[4 * i + 3]);
            slot.SetData(slotV);
            Sequence.PackSent();
        }

        // ONE SLICE of the keyframe Sequence names, reading the RDF keyframe RH rh (RdfGridGpu.KeyframeRh of the same buffer). False: complete.
        internal bool Step(ComputeBuffer rh)
        {
            if (!climatePacked)
            {
                if (preparation != null && !preparation.IsCompleted) return false;
                if (preparation != null) PackDeepClimate(preparation.GetAwaiter().GetResult(), deepClimate);
                climatePacked = true;
            }
            int first, count;
            if (!Sequence.PackUploaded || !Sequence.Next(out first, out count)) return false;
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb);
            cb.SetComputeVectorArrayParam(cs, IdBody, bodyVec);
            cb.SetComputeVectorArrayParam(cs, IdDyn, dynVec);
            cb.SetComputeVectorArrayParam(cs, RdfGridGpu.IdWind, windVec);
            cb.SetComputeVectorArrayParam(cs, IdComp, compVec);
            cb.SetComputeVectorParam(cs, IdParams, parameters);
            FillForces(Sequence.KeyUt);
            cb.SetComputeVectorArrayParam(cs, IdForce, forceV);
            cb.SetComputeVectorArrayParam(cs, IdDeepClimate, deepClimate);
            dispatchParams[0] = first;
            dispatchParams[1] = count;
            dispatchParams[2] = 0;
            dispatchParams[3] = 0;
            cb.SetComputeIntParams(cs, IdDispatch, dispatchParams);
            cb.SetComputeBufferParam(cs, kernel, IdSlots, slot);
            cb.SetComputeBufferParam(cs, kernel, IdWater, water);
            cb.SetComputeBufferParam(cs, kernel, IdHEff, heff);
            cb.SetComputeBufferParam(cs, kernel, IdDsst, dsst);
            cb.SetComputeBufferParam(cs, kernel, IdColumn, column);
            cb.SetComputeBufferParam(cs, kernel, IdColumnAxes, columnAxes);
            cb.SetComputeBufferParam(cs, kernel, IdColumnCells, columnCells);
            cb.SetComputeIntParam(cs, IdColumnLat, columnLat);
            cb.SetComputeVectorParam(cs, IdColumnGrid, columnGrid);
            cb.SetComputeVectorParam(cs, IdColumnEnds, columnEnds);
            cb.SetComputeIntParam(cs, IdColumnZ, columnZ);
            cb.SetComputeFloatParam(cs, IdColumnTop, columnTop);
            cb.SetComputeBufferParam(cs, kernel, IdLatLon, latLon);
            cb.SetComputeBufferParam(cs, kernel, IdRh, rh);
            cb.SetComputeBufferParam(cs, kernel, IdI1, i1[Sequence.Buffer]);
            cb.SetComputeBufferParam(cs, kernel, IdPacked, packed[Sequence.Buffer]);
            Cells.Bind(cb, cs, kernel);
            cb.DispatchCompute(cs, kernel, (count + GroupSize - 1) / GroupSize, 1, 1);
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
            Sequence.Dispatched();
            Dispatches++;
            return true;
        }

        // TEST ONLY (P21C merge check item 3): SkelRegime on the GPU at the given places (lat, lon rad) for the given packed slot (kernel
        // RegimeSkelProbe); 16 floats per place: w[0..2], then SkelRegimeOut.probe[0..11], 0. Writes the slot buffer (the next Step needs a
        // new pack) and reads back synchronously.
        internal float[] ProbeSkeleton(float[] slotFloats, Vector2[] places)
        {
            int k = cs.FindKernel("RegimeSkelProbe");
            var sv = new Vector4[RdfPackLayout.SlotFloat4];
            for (int i = 0; i < sv.Length; i++) sv[i] = new Vector4(slotFloats[4 * i], slotFloats[4 * i + 1], slotFloats[4 * i + 2], slotFloats[4 * i + 3]);
            slot.SetData(sv);
            var output = new float[16 * places.Length];
            using (var pin = new ComputeBuffer(Math.Max(1, places.Length), 8))
            using (var pout = new ComputeBuffer(Math.Max(1, output.Length), 4))
            {
                pin.SetData(places);
                cs.SetVectorArray(IdBody, bodyVec);
                cs.SetVectorArray(IdDyn, dynVec);
                cs.SetVectorArray(RdfGridGpu.IdWind, windVec);
                cs.SetVectorArray(IdComp, compVec);
                cs.SetInts(IdDispatch, 0, places.Length, 0, 0);
                cs.SetBuffer(k, IdSlots, slot);
                cs.SetBuffer(k, IdWater, water);
                cs.SetBuffer(k, IdHEff, heff);
                cs.SetBuffer(k, IdColumn, column);
                cs.SetBuffer(k, IdColumnAxes, columnAxes);
                cs.SetBuffer(k, IdColumnCells, columnCells);
                cs.SetInt(IdColumnLat, columnLat);
                cs.SetVector(IdColumnGrid, columnGrid);
                cs.SetVector(IdColumnEnds, columnEnds);
                cs.SetInt(IdColumnZ, columnZ);
                cs.SetFloat(IdColumnTop, columnTop);
                cs.SetBuffer(k, "_RegProbeIn", pin);
                cs.SetBuffer(k, "_RegProbeOut", pout);
                cs.Dispatch(k, (places.Length + GroupSize - 1) / GroupSize, 1, 1);
                pout.GetData(output);
            }
            return output;
        }

        public void Dispose()
        {
            foreach (ComputeBuffer x in ownsTables ? new[] { slot, latLon, water, heff, dsst, column, columnAxes, columnCells } : new[] { slot, latLon })
                if (x != null) x.Release();
            for (int k = 0; k < i1.Length; k++)
            {
                if (i1[k] != null) i1[k].Release();
                if (packed[k] != null) packed[k].Release();
            }
            slot = latLon = water = heff = dsst = column = columnAxes = columnCells = null;
            // GF-BIND: a staged start released before its last step has no cells yet
            if (Cells != null) Cells.Dispose();
            cb.Release();
        }
    }
}
