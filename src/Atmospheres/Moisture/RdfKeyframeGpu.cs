using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using UnityEngine;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GPU HOST OF THE RDF KEYFRAMES (S0-PLAN P19; engine code; the arithmetic is RdfPack / RdfSchedule / RdfKeyframePlan's). It owns
    // the snapshot slots (one catalogue per lattice UT, uploaded once while it lies in some held keyframe's window), the schedule, P11's
    // raster (water, h_eff), and Held keyframe buffers (float4 RH low / mid / high per texel + float2 u_p); it dispatches one slice per call.
    // The compute shader is the caller's (game: AtmosphereShaders.GetCompute("ReDefinitionAtmospheresRdf"); player: Resources.Load).
    // CPU COST (named, P19 open point): the catalogue snapshots are built on the calling thread, at most `budget` per call; a cold start
    // needs every lattice UT of the window (~135 on Kerbin, ~2.5 ms each: P18-REPORT 0). Moving them to a worker is P20 / P21's.
    // No game caller in S0 P19 (the I1 writer is P20); the player's p19-rdf-parity scene runs it.
    internal sealed class RdfKeyframeGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresRdf";
        internal const int GroupSize = 64;

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly SkeletonBody body;
        private readonly Skeleton.Skeleton skeleton;
        internal readonly RdfSchedule Schedule;
        private readonly int[] offsets;
        private readonly long[] slotLattice = new long[RdfPackLayout.SlotCount];
        private readonly float[] stagingF = new float[RdfPackLayout.SlotFloats];
        private readonly Vector4[] staging = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        private ComputeBuffer slots, steps, water, heff, list, debug, listOut, listUp;
        private readonly ComputeBuffer[] outRh = new ComputeBuffer[RdfKeyframePlan.Held], outUp = new ComputeBuffer[RdfKeyframePlan.Held];
        internal int SnapshotsBuilt { get; private set; }
        internal bool Overflow { get; private set; }

        internal RdfKeyframeGpu(ComputeShader compute, SkeletonBody b, Skeleton.Skeleton sk, int listCapacity = 0)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            cs = compute;
            kernel = cs.FindKernel("RdfKeyframe");
            body = b;
            skeleton = sk;
            Schedule = RdfSchedule.GridL0(b.St);
            offsets = Schedule.Offsets();
            for (int i = 0; i < slotLattice.Length; i++) slotLattice[i] = long.MinValue;
            slots = new ComputeBuffer(RdfPackLayout.SlotCount * RdfPackLayout.SlotFloat4, 16);
            steps = new ComputeBuffer(Schedule.Steps, 16);
            var st = new Vector4[Schedule.Steps];
            for (int j = 0; j < Schedule.Steps; j++)
                st[j] = new Vector4((float)Schedule.Dt[j], Schedule.StartOffset[j], Schedule.MidOffset[j], Schedule.EndOffset[j]);
            steps.SetData(st);
            water = new ComputeBuffer(b.Water != null ? b.Water.Length : 1, 4);
            water.SetData(b.Water ?? new float[1]);
            heff = new ComputeBuffer(b.HEff != null ? b.HEff.Length : 1, 4);
            heff.SetData(b.HEff ?? new float[1]);
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            for (int k = 0; k < RdfKeyframePlan.Held; k++)
            {
                outRh[k] = new ComputeBuffer(L0Cube.Count, 16);
                outUp[k] = new ComputeBuffer(L0Cube.Count, 8);
            }
            int lc = Math.Max(1, listCapacity);
            list = new ComputeBuffer(lc, 4);
            listOut = new ComputeBuffer(lc, 16);
            listUp = new ComputeBuffer(lc, 8);
            debug = new ComputeBuffer(lc * 3, 16);
        }

        internal ComputeBuffer KeyframeRh(int buffer) { return outRh[buffer]; }
        internal ComputeBuffer KeyframeUp(int buffer) { return outUp[buffer]; }

        internal static long LatticeOf(double keyUt) { return RdfKeyframePlan.LatticeOf(keyUt); }

        // Builds and uploads the missing snapshots of the keyframe at keyUt, at most budget of them; true when all are present.
        internal bool EnsureSnapshots(double keyUt, int budget)
        {
            long key = LatticeOf(keyUt);
            int built = 0;
            bool all = true;
            foreach (int off in offsets)
            {
                long li = key - off;
                int s = RdfPackLayout.SlotOf(li);
                if (slotLattice[s] == li) continue;
                if (built >= budget)
                {
                    all = false;
                    continue;
                }
                SkeletonSnapshot snap = skeleton.At(li * RdfReference.LatticeSeconds);
                if (!RdfPack.PackSnapshot(body, snap, stagingF, 0)) Overflow = true;
                for (int i = 0; i < staging.Length; i++)
                    staging[i] = new Vector4(stagingF[4 * i], stagingF[4 * i + 1], stagingF[4 * i + 2], stagingF[4 * i + 3]);
                slots.SetData(staging, 0, s * RdfPackLayout.SlotFloat4, RdfPackLayout.SlotFloat4);
                slotLattice[s] = li;
                built++;
                SnapshotsBuilt++;
            }
            return all;
        }

        private void Bind(double keyUt, int first, int count, bool listMode, bool dbg, ComputeBuffer outR, ComputeBuffer outU)
        {
            long key = LatticeOf(keyUt);
            cs.SetVectorArray("_RdfBody", bodyVec);
            cs.SetInts("_RdfDispatch", RdfPackLayout.SlotOf(key), Schedule.Steps, first, count);
            cs.SetInts("_RdfMode", listMode ? 1 : 0, dbg ? 1 : 0, 0, 0);
            cs.SetFloat("_RdfWindow", (float)Schedule.Window);
            cs.SetBuffer(kernel, "_RdfSlots", slots);
            cs.SetBuffer(kernel, "_RdfSteps", steps);
            cs.SetBuffer(kernel, "_RdfWater", water);
            cs.SetBuffer(kernel, "_RdfHEff", heff);
            cs.SetBuffer(kernel, "_RdfList", list);
            cs.SetBuffer(kernel, "_RdfDebug", debug);
            cs.SetBuffer(kernel, "_RdfOut", outR);
            cs.SetBuffer(kernel, "_RdfOutUp", outU);
        }

        // One slice of a keyframe (RdfKeyframePlan's work); the keyframe's snapshots must be present (EnsureSnapshots).
        // Returns false (nothing dispatched) while a packed slot overflowed its caps (P19-CHECK F7: a truncated slot would make the GPU
        // differ from the CPU silently); the caller must not mark the slice done.
        internal bool Dispatch(RdfSliceWork w)
        {
            if (Overflow)
            {
                Debug.LogWarning("[ReDefinition] RDF keyframe not dispatched: a catalogue snapshot exceeds the GPU slot caps");
                return false;
            }
            if (!w.Any || w.Count <= 0) return false;
            Bind(w.KeyUt, w.First, w.Count, false, false, outRh[w.Buffer], outUp[w.Buffer]);
            cs.Dispatch(kernel, (w.Count + GroupSize - 1) / GroupSize, 1, 1);
            return true;
        }

        // LIST MODE (the parity run): the given texels of the keyframe at keyUt; results in ListRh / ListUp / ListDebug by list position.
        internal bool DispatchList(int[] texels, double keyUt, bool dbg)
        {
            if (texels.Length > list.count) throw new ArgumentOutOfRangeException("texels", "list capacity " + list.count);
            if (Overflow) return false;
            list.SetData(texels);
            Bind(keyUt, 0, texels.Length, true, dbg, listOut, listUp);
            cs.Dispatch(kernel, (texels.Length + GroupSize - 1) / GroupSize, 1, 1);
            return true;
        }

        internal ComputeBuffer ListRh { get { return listOut; } }
        internal ComputeBuffer ListUp { get { return listUp; } }
        internal ComputeBuffer ListDebug { get { return debug; } }

        public void Dispose()
        {
            foreach (ComputeBuffer b in new[] { slots, steps, water, heff, list, debug, listOut, listUp }) if (b != null) b.Release();
            for (int k = 0; k < RdfKeyframePlan.Held; k++)
            {
                if (outRh[k] != null) outRh[k].Release();
                if (outUp[k] != null) outUp[k].Release();
            }
            slots = steps = water = heff = list = debug = listOut = listUp = null;
        }
    }
}
