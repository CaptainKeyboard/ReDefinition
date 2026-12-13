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
    // grid-L0 texel + float2 u_p, the same outputs as the analytic host RdfKeyframeGpu, which stays a test reference only).
    // Step(): at most ONE dispatch per call (one call per frame; P2-v4 8 "<= 0.5 ms any frame"), recorded in a CommandBuffer so a caller
    // can bracket it (BeforeDispatch / AfterDispatch: the player's GPU timestamps). The finished counter is read asynchronously after a
    // trace dispatch (CommandBuffer.RequestAsyncReadback; never a stall); a read of an earlier keyframe is ignored (generation).
    // CPU COST: with a RdfSnapshotWorker the packs are built on the worker; without one (the player's scenes) on the calling thread, at most
    // one per Step.
    internal sealed class RdfGridGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresRdfGrid";
        internal const int GroupSize = 64;
        internal const int StateFloat4 = 12;

        private readonly ComputeShader cs;
        private readonly int kRaster, kInit, kTrace, kUp;
        private readonly Skeleton.Skeleton skeleton;
        internal readonly RdfSchedule Schedule;
        internal readonly RdfGridSequencer Sequencer;
        private readonly RdfSnapshotWorker worker;
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        private readonly Vector4[] stagingV = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly Vector4[] tcV = new Vector4[RdfGridRaster.TcFloat4];
        private ComputeBuffer slots, raster, tc, state, nodes, done, steps, water, heff, arrival, l0Arrival;
        private readonly ComputeBuffer[] outRh = new ComputeBuffer[RdfKeyframePlan.Held], outUp = new ComputeBuffer[RdfKeyframePlan.Held];
        private readonly Dictionary<long, RdfPackedSnapshot> packs = new Dictionary<long, RdfPackedSnapshot>();
        private readonly RdfPackedSnapshot syncPack = new RdfPackedSnapshot();
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition RDF grid" };
        private int generation;
        private bool readPending;

        // brackets around every dispatch (the player's timestamp markers); the step is the one being dispatched
        internal Action<CommandBuffer, RdfGridStep> BeforeDispatch, AfterDispatch;
        // a pack whose snapshot exceeded a cap (never silently truncated in a verdict run)
        internal int PackOverflows { get; private set; }
        internal int Dispatches { get; private set; }
        // the step dispatched by the last Step call (Kind None: nothing was dispatched)
        internal RdfGridStep LastStep { get; private set; }

        internal RdfGridGpu(ComputeShader compute, SkeletonBody b, Skeleton.Skeleton sk, RdfSnapshotWorker snapshotWorker = null,
            int rasterSlices = RdfGridSequencer.DefaultRasterSlices, int iterationBudget = RdfGridSequencer.DefaultIterationBudget,
            int maxIterations = RdfGridSequencer.DefaultMaxIterations)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            cs = compute;
            kRaster = cs.FindKernel("RdfGridRaster");
            kInit = cs.FindKernel("RdfGridInit");
            kTrace = cs.FindKernel("RdfGridTrace");
            kUp = cs.FindKernel("RdfGridUpsample");
            skeleton = sk;
            worker = snapshotWorker;
            Schedule = RdfSchedule.GridL0(b.St);
            Sequencer = new RdfGridSequencer(Schedule, rasterSlices, RdfGridSequencer.DefaultInitSlices, RdfGridSequencer.DefaultUpsampleSlices,
                iterationBudget, maxIterations);
            int ring = Sequencer.Ring.Size;
            slots = new ComputeBuffer(RdfPackLayout.SlotFloat4, 16);
            raster = new ComputeBuffer(ring * 3 * RdfGrid.RasterTexels, 8);
            tc = new ComputeBuffer(ring * RdfGridRaster.TcFloat4, 16);
            tc.SetData(new Vector4[ring * RdfGridRaster.TcFloat4]);
            state = new ComputeBuffer(RdfGrid.Trajectories * StateFloat4, 16);
            nodes = new ComputeBuffer(RdfGrid.Trajectories, 4);
            done = new ComputeBuffer(1, 4);
            done.SetData(new uint[1]);
            steps = new ComputeBuffer(Schedule.Steps, 16);
            var st = new Vector4[Schedule.Steps];
            for (int j = 0; j < Schedule.Steps; j++)
                st[j] = new Vector4((float)Schedule.Dt[j], Schedule.StartOffset[j], Schedule.MidOffset[j], Schedule.EndOffset[j]);
            steps.SetData(st);
            water = new ComputeBuffer(b.Water != null ? b.Water.Length : 1, 4);
            water.SetData(b.Water ?? new float[1]);
            heff = new ComputeBuffer(b.HEff != null ? b.HEff.Length : 1, 4);
            heff.SetData(b.HEff ?? new float[1]);
            arrival = new ComputeBuffer(RdfGrid.NodeCount, 8);
            arrival.SetData(RdfGrid.NodeArrivalTable());
            l0Arrival = new ComputeBuffer(L0Cube.Count, 8);
            l0Arrival.SetData(RdfKeyframeGpu.ArrivalTable());
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            for (int k = 0; k < RdfKeyframePlan.Held; k++)
            {
                outRh[k] = new ComputeBuffer(L0Cube.Count, 16);
                outUp[k] = new ComputeBuffer(L0Cube.Count, 8);
            }
        }

        // VRAM of the host's buffers (MB, 2^20 B)
        internal double VramMb
        {
            get
            {
                long b = 0;
                foreach (ComputeBuffer x in new[] { slots, raster, tc, state, nodes, done, steps, water, heff, arrival, l0Arrival })
                    if (x != null) b += (long)x.count * x.stride;
                for (int k = 0; k < RdfKeyframePlan.Held; k++) b += (long)outRh[k].count * outRh[k].stride + (long)outUp[k].count * outUp[k].stride;
                return b / 1048576.0;
            }
        }

        internal ComputeBuffer KeyframeRh(int buffer) { return outRh[buffer]; }
        internal ComputeBuffer KeyframeUp(int buffer) { return outUp[buffer]; }
        // for the player's parity: the raster ring, the node results (level-major) and the trajectory states
        internal ComputeBuffer RasterBuffer { get { return raster; } }
        internal ComputeBuffer NodeBuffer { get { return nodes; } }
        internal ComputeBuffer StateBuffer { get { return state; } }

        // a cut: drops the ring, the keyframe in progress, the packs and the worker's queue
        internal void Reset()
        {
            Sequencer.Reset();
            generation++;
            packs.Clear();
            if (worker != null) worker.Clear();
        }

        private static long LatticeOfRaster(long index) { return (long)Math.Round(index * RdfGrid.RasterSpacing / RdfReference.LatticeSeconds); }

        private bool PackReady(long index)
        {
            long li = LatticeOfRaster(index);
            if (packs.ContainsKey(li)) return true;
            if (worker != null)
            {
                RdfPackedSnapshot p;
                while (worker.TryTake(out p))
                {
                    var copy = new RdfPackedSnapshot { Lattice = p.Lattice, Fits = p.Fits };
                    Array.Copy(p.Data, copy.Data, p.Data.Length);
                    packs[p.Lattice] = copy;
                    worker.Recycle(p);
                }
                if (packs.ContainsKey(li)) return true;
                if (!worker.IsPending(li)) worker.Request(li);
                return false;
            }
            // no worker: built here (one per call)
            var own = new RdfPackedSnapshot();
            RdfSnapshotWorker.Build(skeleton, li, own);
            packs[li] = own;
            return true;
        }

        private void Upload(long index, int ringSlot)
        {
            long li = LatticeOfRaster(index);
            RdfPackedSnapshot p = packs[li];
            packs.Remove(li);
            if (!p.Fits) PackOverflows++;
            float[] tcb = RdfGridRaster.TcBlock(p.Data, 0);
            for (int i = 0; i < tcV.Length; i++) tcV[i] = new Vector4(tcb[4 * i], tcb[4 * i + 1], tcb[4 * i + 2], tcb[4 * i + 3]);
            tc.SetData(tcV, 0, ringSlot * RdfGridRaster.TcFloat4, RdfGridRaster.TcFloat4);
            float[] d = p.Data;
            for (int i = 0; i < stagingV.Length; i++) stagingV[i] = new Vector4(d[4 * i], d[4 * i + 1], d[4 * i + 2], d[4 * i + 3]);
            // the raster holds no TC (header float 3: the TC count)
            stagingV[0].w = 0f;
            slots.SetData(stagingV);
        }

        private void BindCommon(int kernel)
        {
            cb.SetComputeVectorArrayParam(cs, "_RdfBody", bodyVec);
            cb.SetComputeIntParam(cs, "_GridRing", Sequencer.Ring.Size);
            cb.SetComputeIntParam(cs, "_GridSteps", Schedule.Steps);
            cb.SetComputeFloatParam(cs, "_RdfWindow", (float)Schedule.Window);
            cb.SetComputeBufferParam(cs, kernel, "_RdfWater", water);
            cb.SetComputeBufferParam(cs, kernel, "_RdfHEff", heff);
        }

        // ONE STEP of the keyframe the plan hands out (w from RdfKeyframePlan.Update of a plan made with one slice). Returns true when the
        // keyframe is complete (the caller then reports RdfKeyframePlan.Completed(w)); false while it is being built (or nothing to do).
        internal bool Step(RdfSliceWork w)
        {
            LastStep = new RdfGridStep();
            if (!w.Any) return false;
            Sequencer.Begin(w.KeyUt, w.Buffer);
            if (Sequencer.Complete) return true;
            RdfGridStep s = Sequencer.Next(PackReady);
            if (s.Kind == RdfGridStepKind.None || s.Kind == RdfGridStepKind.WaitPack) return Sequencer.Complete;
            LastStep = s;
            if (s.Kind == RdfGridStepKind.Raster && s.UploadPack) Upload(s.RasterIndex, s.RingSlot);
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb, s);
            int key = RdfGrid.RingSlot(RdfGrid.KeyIndex(w.KeyUt), Sequencer.Ring.Size);
            switch (s.Kind)
            {
                case RdfGridStepKind.Raster:
                    BindCommon(kRaster);
                    cb.SetComputeIntParams(cs, "_GridDispatch", s.RingSlot, s.First, s.Count, s.Stride);
                    cb.SetComputeBufferParam(cs, kRaster, "_RdfSlots", slots);
                    cb.SetComputeBufferParam(cs, kRaster, "_GridRaster", raster);
                    cb.DispatchCompute(cs, kRaster, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
                case RdfGridStepKind.Init:
                    generation++;
                    BindCommon(kInit);
                    cb.SetComputeIntParams(cs, "_GridDispatch", key, s.First, s.Count, 0);
                    cb.SetComputeBufferParam(cs, kInit, "_RdfSteps", steps);
                    cb.SetComputeBufferParam(cs, kInit, "_RdfArrival", arrival);
                    cb.SetComputeBufferParam(cs, kInit, "_GridState", state);
                    cb.SetComputeBufferParam(cs, kInit, "_GridNodes", nodes);
                    cb.SetComputeBufferParam(cs, kInit, "_GridDone", done);
                    cb.DispatchCompute(cs, kInit, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
                case RdfGridStepKind.Trace:
                    BindCommon(kTrace);
                    cb.SetComputeIntParams(cs, "_GridDispatch", key, s.First, s.Count, s.Budget);
                    cb.SetComputeBufferParam(cs, kTrace, "_RdfSteps", steps);
                    cb.SetComputeBufferParam(cs, kTrace, "_GridRasterRead", raster);
                    cb.SetComputeBufferParam(cs, kTrace, "_GridTc", tc);
                    cb.SetComputeBufferParam(cs, kTrace, "_GridState", state);
                    cb.SetComputeBufferParam(cs, kTrace, "_GridNodes", nodes);
                    cb.SetComputeBufferParam(cs, kTrace, "_GridDone", done);
                    cb.DispatchCompute(cs, kTrace, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
                case RdfGridStepKind.Upsample:
                    BindCommon(kUp);
                    cb.SetComputeIntParams(cs, "_GridDispatch", key, s.First, s.Count, 0);
                    cb.SetComputeBufferParam(cs, kUp, "_GridNodesRead", nodes);
                    cb.SetComputeBufferParam(cs, kUp, "_GridL0Arrival", l0Arrival);
                    cb.SetComputeBufferParam(cs, kUp, "_RdfOut", outRh[w.Buffer]);
                    cb.SetComputeBufferParam(cs, kUp, "_RdfOutUp", outUp[w.Buffer]);
                    cb.DispatchCompute(cs, kUp, (s.Count + GroupSize - 1) / GroupSize, 1, 1);
                    break;
            }
            if (AfterDispatch != null) AfterDispatch(cb, s);
            if (s.Kind == RdfGridStepKind.Trace && !readPending)
            {
                readPending = true;
                int gen = generation;
                cb.RequestAsyncReadback(done, 4, 0, r =>
                {
                    readPending = false;
                    if (r.hasError || gen != generation) return;
                    Sequencer.Observed((int)r.GetData<uint>()[0]);
                });
            }
            Graphics.ExecuteCommandBuffer(cb);
            Sequencer.Dispatched(s);
            Dispatches++;
            return Sequencer.Complete;
        }

        public void Dispose()
        {
            foreach (ComputeBuffer b in new[] { slots, raster, tc, state, nodes, done, steps, water, heff, arrival, l0Arrival }) if (b != null) b.Release();
            for (int k = 0; k < RdfKeyframePlan.Held; k++)
            {
                if (outRh[k] != null) outRh[k].Release();
                if (outUp[k] != null) outUp[k].Release();
            }
            slots = raster = tc = state = nodes = done = steps = water = heff = arrival = l0Arrival = null;
            cb.Release();
        }
    }
}
