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

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        private readonly Vector4[] slotV = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly Vector4[] headV = new Vector4[RdfPackLayout.TemplateCap];
        private readonly Vector4[] forceV = new Vector4[4 * I11Force.MaxForces];
        private readonly int[] dispatchParams = new int[4];
        private readonly Vector4 parameters;
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition warp tier" };
        private ComputeBuffer slot, heads, latLon, water, heff, i1;

        internal readonly int GridN, Texels;
        internal Action<CommandBuffer> BeforeDispatch, AfterDispatch;
        // the I11 forced regimes (test overrides; null in a player's game)
        internal I11Force[] Forces;
        // the UT of the uploaded frame (NaN: none)
        internal double Ut { get; private set; } = double.NaN;
        internal int Dispatches { get; private set; }

        internal WarpTierGpu(ComputeShader compute, SkeletonBody b, float lvBodyM, int gridN = WarpTierGrid.DefaultN)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            if (gridN < 1) throw new ArgumentOutOfRangeException("gridN");
            cs = compute;
            kernel = cs.FindKernel(KernelName);
            GridN = gridN;
            Texels = WarpTierGrid.Count(gridN);
            parameters = new Vector4(lvBodyM, 0f, 0f, 0f);
            slot = new ComputeBuffer(RdfPackLayout.SlotFloat4, 16);
            heads = new ComputeBuffer(RdfPackLayout.TemplateCap, 16);
            latLon = new ComputeBuffer(Texels, 8);
            latLon.SetData(WarpTierGrid.LatLonTable(gridN));
            water = new ComputeBuffer(b.Water != null ? b.Water.Length : 1, 4);
            water.SetData(b.Water ?? new float[1]);
            heff = new ComputeBuffer(b.HEff != null ? b.HEff.Length : 1, 4);
            heff.SetData(b.HEff ?? new float[1]);
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            i1 = new ComputeBuffer((int)((long)Texels * I1Layout.StrideBytes / 4), 4, ComputeBufferType.Raw);
        }

        internal ComputeBuffer I1 { get { return i1; } }

        internal double VramMb
        {
            get
            {
                long n = (long)slot.count * 16 + (long)heads.count * 16 + (long)latLon.count * 8 + (long)water.count * 4 + (long)heff.count * 4
                         + (long)i1.count * 4;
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
            }
        }

        // the tier's texels [first, first + count) of the uploaded frame
        internal bool Dispatch(int first, int count)
        {
            if (double.IsNaN(Ut) || count <= 0 || first < 0 || first + count > Texels) return false;
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb);
            cb.SetComputeVectorArrayParam(cs, IdBody, bodyVec);
            cb.SetComputeVectorParam(cs, IdParams, parameters);
            FillForces(Ut);
            cb.SetComputeVectorArrayParam(cs, IdForce, forceV);
            dispatchParams[0] = first;
            dispatchParams[1] = count;
            cb.SetComputeIntParams(cs, IdDispatch, dispatchParams);
            cb.SetComputeBufferParam(cs, kernel, IdSlots, slot);
            cb.SetComputeBufferParam(cs, kernel, IdHeads, heads);
            cb.SetComputeBufferParam(cs, kernel, IdWater, water);
            cb.SetComputeBufferParam(cs, kernel, IdHEff, heff);
            cb.SetComputeBufferParam(cs, kernel, IdLatLon, latLon);
            cb.SetComputeBufferParam(cs, kernel, IdI1, i1);
            cb.DispatchCompute(cs, kernel, (count + GroupSize - 1) / GroupSize, 1, 1);
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
            Dispatches++;
            return true;
        }

        public void Dispose()
        {
            foreach (ComputeBuffer x in new[] { slot, heads, latLon, water, heff, i1 }) if (x != null) x.Release();
            slot = heads = latLon = water = heff = i1 = null;
            cb.Release();
        }
    }

    // THE WARP TIER PER FRAME (S0-PLAN P21 Out "W per frame from skeleton + coarse regime diagnosis, feeding Advect() map mode"): while I12
    // names class W, each frame takes the worker's finished frame (the CPU part at a UT), uploads it and dispatches the tier over the whole
    // grid, then asks the worker for the next frame's UT (WeatherUt + DeltaWeatherUt: the tier's state lags by the worker's latency, never
    // shows a state from before the frame it was asked for). A cut drops the shown state. It hands Advect() the rotating systems of the shown
    // state (Advect.Frames: the rigid frames of map mode in W); the steering wind of W's maps is Advect's own G-OBJ wind (Advect.WindOf).
    // NOT IN P21 (P21-REPORT): the field reading the tier's I1 (consumer wiring), the class-change blend (I12 ClassBlend), pace misses.
    internal sealed class WarpTierHost : IDisposable
    {
        private readonly Skeleton.Skeleton workerSkeleton;
        private readonly WarpTierWorker worker;
        internal readonly WarpTierGpu Gpu;
        private readonly List<WeatherEntity> rotating = new List<WeatherEntity>();

        // the shown state's UT (NaN: none), the last taken frame's CPU ms and its parts
        internal double ShownUt { get; private set; } = double.NaN;
        internal double LastCpuMs { get; private set; } = double.NaN;
        internal int Frames { get; private set; }
        // THE OVERFLOW ROW (D-P21-1 item 3; D-P20-3 (2) "an overflow row"): cells beyond the buffer (WeatherCellList.Capacity) in the shown frame (deep cells cut,
        // never a system; WeatherCellList.At's fixed order) and the frames that had any; never silent
        internal int CellOverflow { get; private set; }
        internal int CellOverflowFrames { get; private set; }
        internal IList<WeatherEntity> Rotating { get { return rotating; } }

        internal WarpTierHost(ComputeShader regimeCompute, SkeletonBody body, float lvBodyM, int gridN = WarpTierGrid.DefaultN)
        {
            if (body == null) throw new ArgumentNullException("body");
            workerSkeleton = new Skeleton.Skeleton(body);
            worker = new WarpTierWorker(workerSkeleton);
            try
            {
                Gpu = new WarpTierGpu(regimeCompute, body, lvBodyM, gridN);
            }
            catch
            {
                worker.Dispose();
                throw;
            }
        }

        internal void Frame(TimeRecord t)
        {
            if (t.Cut != CutReason.None)
            {
                worker.Clear();
                ShownUt = double.NaN;
                rotating.Clear();
            }
            if (t.RateClass != RateClass.W) return;
            WarpTierFrame f;
            if (worker.TryTake(out f))
            {
                Gpu.Upload(f);
                Gpu.Dispatch(0, Gpu.Texels);
                ShownUt = f.Ut;
                LastCpuMs = f.TotalMs;
                CellOverflow = f.CellOverflow;
                if (f.CellOverflow > 0) CellOverflowFrames++;
                rotating.Clear();
                rotating.AddRange(f.Rotating);
                Frames++;
                worker.Recycle(f);
            }
            worker.Request(t.WeatherUt + t.DeltaWeatherUt);
        }

        public void Dispose()
        {
            Gpu.Dispose();
            worker.Dispose();
        }
    }
}
