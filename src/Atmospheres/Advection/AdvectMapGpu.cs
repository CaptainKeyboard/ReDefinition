using System;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres.Advection
{
    // THE MAP MODE'S NODE BUILD ON THE GPU UNDER THE WARP TIER (S0 P21; ReDefinitionAtmospheresAdvectMap.compute; AdvectMap header "the GPU
    // build of all nodes is the warp tier's (P21)"; DECISIONS D-P16-1 (5) "the GPU map cost row is ~8.5x low and is recomputed in P21").
    // One phase of a map group in class W: the 6 x (cells + 1)^2 corner nodes integrated from t_p with the skeleton steering wind
    // (ClimatologicalSteering from the body record, RdfSteering) at AdvectMap's substep rule, 8 snapshots each. Build(phase) dispatches the
    // whole phase in one call (recorded in a CommandBuffer a caller may bracket); the snapshots stay on the GPU for the consumer (F3).
    internal sealed class AdvectMapGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresAdvectMap";
        internal const int GroupSize = 64;

        private static readonly int IdBody = Shader.PropertyToID("_RdfBody"), IdNodes = Shader.PropertyToID("_MapNodes");
        // the body's dynamics reference table (D-MOD-1 G1): RdfSteering's band edges read it
        private static readonly int IdDyn = Shader.PropertyToID("_RdfDyn");
        private readonly Vector4[] dynVec, windVec;
        private static readonly int IdDispatch = Shader.PropertyToID("_MapDispatch"), IdParams = Shader.PropertyToID("_MapParams");

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        private readonly int[] dispatchParams = new int[4];
        private readonly CommandBuffer cb = new CommandBuffer { name = "ReDefinition advect map" };
        private readonly double stepLimit;
        private ComputeBuffer nodes;

        internal readonly int Cells, Nodes;
        internal Action<CommandBuffer> BeforeDispatch, AfterDispatch;
        // the last build's substeps per segment
        internal int SegmentSteps { get; private set; }

        internal AdvectMapGpu(ComputeShader compute, SkeletonBody b, int cells = AdvectMap.DefaultCells)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            if (cells < 1) throw new ArgumentOutOfRangeException("cells");
            cs = compute;
            kernel = cs.FindKernel("AdvectMapNodes");
            Cells = cells;
            Nodes = 6 * (cells + 1) * (cells + 1);
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            dynVec = RdfGridGpu.DynVectors(b);
            windVec = RdfGridGpu.WindVectors(b);
            stepLimit = Trajectory.StepLimit(new ClimatologicalSteering(b));
            nodes = new ComputeBuffer(Nodes * AdvectMap.Snapshots, 16);
        }

        internal ComputeBuffer NodeBuffer { get { return nodes; } }

        internal double VramMb { get { return (double)nodes.count * 16 / 1048576.0; } }

        // all nodes of a phase in one dispatch (its length sets the segment and the substeps, AdvectMap's rule)
        internal void Build(AdvectPhase p)
        {
            BuildSlice(p, 0, 1);
        }

        // SLICE s OF n of a phase's build (P21, D-P21-1 item 5; P10-v4 2.5 "amortised over >= 24 frames", P2-v4 8 "<= 0.5 ms any frame"):
        // the nodes [s Nodes / n, (s + 1) Nodes / n); the consumer runs the n slices over n frames inside the half phase that the next
        // phase's build may take (T_eff / 2 of game time), each node a pure function, so the slicing changes no bit
        internal void BuildSlice(AdvectPhase p, int s, int n)
        {
            if (n < 1 || s < 0 || s >= n) throw new ArgumentOutOfRangeException("s");
            int first = (int)((long)Nodes * s / n), count = (int)((long)Nodes * (s + 1) / n) - first;
            double seg = p.Length / (AdvectMap.Snapshots - 1);
            SegmentSteps = Math.Max(1, Trajectory.Substeps(seg, stepLimit));
            cb.Clear();
            if (BeforeDispatch != null) BeforeDispatch(cb);
            cb.SetComputeVectorArrayParam(cs, IdBody, bodyVec);
            cb.SetComputeVectorArrayParam(cs, IdDyn, dynVec);
            cb.SetComputeVectorArrayParam(cs, RdfGridGpu.IdWind, windVec);
            dispatchParams[0] = Cells;
            dispatchParams[1] = SegmentSteps;
            dispatchParams[2] = AdvectMap.Snapshots;
            dispatchParams[3] = first;
            cb.SetComputeIntParams(cs, IdDispatch, dispatchParams);
            cb.SetComputeVectorParam(cs, IdParams, new Vector4((float)seg, count, 0f, 0f));
            cb.SetComputeBufferParam(cs, kernel, IdNodes, nodes);
            cb.DispatchCompute(cs, kernel, (count + GroupSize - 1) / GroupSize, 1, 1);
            if (AfterDispatch != null) AfterDispatch(cb);
            Graphics.ExecuteCommandBuffer(cb);
        }

        // [P10-v4 2.5] a build is amortised over (at most) this many frames
        internal const int MaxSlices = 24;

        // the slice count of a phase at gameSecondsPerFrame (rate / fps): as many frames as the half phase holds, at most MaxSlices, at least 1
        internal static int SlicesFor(AdvectPhase p, double gameSecondsPerFrame)
        {
            if (!(gameSecondsPerFrame > 0.0)) return MaxSlices;
            double frames = Math.Floor(0.5 * p.Length / gameSecondsPerFrame);
            return (int)Math.Max(1.0, Math.Min(MaxSlices, frames));
        }

        // the node index of AdvectMap's key (f, i, j)
        internal int NodeIndex(int f, int i, int j) { return (f * (Cells + 1) + i) * (Cells + 1) + j; }

        public void Dispose()
        {
            if (nodes != null) nodes.Release();
            nodes = null;
            cb.Release();
        }
    }
}
