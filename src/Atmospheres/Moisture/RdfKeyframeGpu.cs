using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using UnityEngine;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GPU HOST OF THE RDF KEYFRAMES (S0-PLAN P19; engine code; the arithmetic is RdfPack / RdfSchedule / RdfKeyframePlan's). It owns
    // the snapshot slots (one catalogue per lattice UT, uploaded once while it lies in some held keyframe's window), the schedule, P11's
    // raster (water, h_eff), and Held keyframe buffers (float4 RH low / mid / high per texel + float2 u_p); it dispatches one slice per call.
    // The compute shader is the caller's (game: AtmosphereShaders.GetCompute("ReDefinitionAtmospheresRdf"); player: Resources.Load).
    // CPU COST: with a RdfSnapshotWorker (P20, D-P19-1 hard condition) the catalogue snapshots are built on the worker and this host only
    // uploads finished packs, at most `budget` per call; without one (tests, the P19 scene) they are built on the calling thread, at most
    // `budget` per call (~6 ms each with the mass balance).
    // P20 GUARDS (RdfSlotTable): the off-lattice key UT is refused; the slot overflow is per slot with recovery and a log, no longer sticky.
    // No game caller in S0 P20a (the game host is P20b); the player's p19-rdf-parity, p20-rdf-timing and p20-amount-parity scenes run it.
    internal sealed class RdfKeyframeGpu : IDisposable
    {
        internal const string ComputeName = "ReDefinitionAtmospheresRdf";
        internal const int GroupSize = 64;

        private readonly ComputeShader cs;
        private readonly int kernel;
        private readonly Skeleton.Skeleton skeleton;
        internal readonly RdfSchedule Schedule;
        internal readonly RdfSlotTable Slots;
        private readonly Vector4[] staging = new Vector4[RdfPackLayout.SlotFloat4];
        private readonly Vector4[] bodyVec = new Vector4[RdfPackLayout.BodyFloat4];
        // the body's dynamics reference table (D-MOD-1 G1, _RdfDyn)
        private readonly Vector4[] dynVec;
        // the body's generator column (D-MOD-1 G2)
        private ComputeBuffer column, columnAxes, columnCells;
        private readonly int columnLat;
        private readonly Vector4 columnGrid, columnEnds;
        // the body's composition table (D-MOD-1 G3, _RdfComp)
        private readonly Vector4[] compVec;
        private readonly int columnZ;
        private readonly float columnTop;
        private ComputeBuffer slots, steps, water, heff, list, debug, listOut, listUp, arrival;
        private readonly ComputeBuffer[] outRh = new ComputeBuffer[RdfKeyframePlan.Held], outUp = new ComputeBuffer[RdfKeyframePlan.Held];
        private readonly RdfPackedSnapshot syncPack = new RdfPackedSnapshot();
        private readonly List<long> missing = new List<long>();
        private readonly RdfSnapshotWorker worker;
        internal int SnapshotsBuilt { get; private set; }

        // a slot that overflowed is held now (any keyframe); Slots.KeyframeOverflows(keyUt) answers per keyframe
        internal bool Overflow { get { return Slots.AnyOverflow; } }

        internal RdfKeyframeGpu(ComputeShader compute, SkeletonBody b, Skeleton.Skeleton sk, int listCapacity = 0, RdfSnapshotWorker snapshotWorker = null)
        {
            if (compute == null) throw new ArgumentNullException("compute");
            worker = snapshotWorker;
            cs = compute;
            kernel = cs.FindKernel("RdfKeyframe");
            skeleton = sk;
            Schedule = RdfSchedule.GridL0(b.St);
            Slots = new RdfSlotTable(Schedule, Debug.LogWarning);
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
            arrival = new ComputeBuffer(L0Cube.Count, 8);
            arrival.SetData(ArrivalTable());
            float[] bc = RdfPack.Body(b);
            for (int k = 0; k < bodyVec.Length; k++) bodyVec[k] = new Vector4(bc[4 * k], bc[4 * k + 1], bc[4 * k + 2], bc[4 * k + 3]);
            dynVec = RdfGridGpu.DynVectors(b);
            column = RdfGridGpu.ColumnBuffer(b);
            columnAxes = RdfGridGpu.ColumnAxesBuffer(b);
            columnCells = RdfGridGpu.ColumnCellsBuffer(b);
            columnLat = b.Column.LatRows;
            columnGrid = RdfGridGpu.ColumnGrid(b);
            columnEnds = RdfGridGpu.ColumnEnds(b);
            compVec = RdfGridGpu.CompVectors(b);
            columnZ = b.Column.ZRows;
            columnTop = (float)b.Column.TopE;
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

        // THE EXACT ARRIVAL (RDF-COST-PARITY-ANALYSIS C.6 point 1): per grid-L0 texel (lat, lon) in rad, L0Cube.LatLon in double rounded to
        // float, interleaved; the same float values the float twin (RdfTraceFloat) starts from. 3.1 MB, uploaded once per host.
        internal static float[] ArrivalTable()
        {
            var a = new float[2 * L0Cube.Count];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double la, lo;
                L0Cube.LatLon(i, out la, out lo);
                a[2 * i] = (float)(la * Math.PI / 180.0);
                a[2 * i + 1] = (float)(lo * Math.PI / 180.0);
            }
            return a;
        }

        internal ComputeBuffer KeyframeRh(int buffer) { return outRh[buffer]; }
        internal ComputeBuffer KeyframeUp(int buffer) { return outUp[buffer]; }

        internal static long LatticeOf(double keyUt) { return RdfKeyframePlan.LatticeOf(keyUt); }

        // Drops every held snapshot (a cut) and the worker's queue.
        internal void Reset()
        {
            Slots.Reset();
            if (worker != null) worker.Clear();
        }

        // Brings the snapshots of the keyframe at keyUt into their slots, at most budget uploads per call; true when all are present.
        // With a worker: the missing ones are requested and finished packs uploaded (no skeleton call on this thread); without: built here.
        internal bool EnsureSnapshots(double keyUt, int budget)
        {
            int uploads = 0;
            if (worker != null)
            {
                RdfPackedSnapshot pack;
                while (uploads < budget && worker.TryTake(out pack))
                {
                    Upload(pack);
                    worker.Recycle(pack);
                    uploads++;
                }
            }
            Slots.Missing(keyUt, missing);
            foreach (long li in missing)
            {
                if (worker != null)
                {
                    worker.Request(li);
                    continue;
                }
                if (uploads >= budget) break;
                RdfSnapshotWorker.Build(skeleton, li, syncPack);
                Upload(syncPack);
                uploads++;
            }
            Slots.Missing(keyUt, missing);
            return missing.Count == 0;
        }

        private void Upload(RdfPackedSnapshot pack)
        {
            int s = RdfPackLayout.SlotOf(pack.Lattice);
            float[] d = pack.Data;
            for (int i = 0; i < staging.Length; i++) staging[i] = new Vector4(d[4 * i], d[4 * i + 1], d[4 * i + 2], d[4 * i + 3]);
            slots.SetData(staging, 0, s * RdfPackLayout.SlotFloat4, RdfPackLayout.SlotFloat4);
            Slots.Filled(pack);
            SnapshotsBuilt++;
        }

        private void Bind(double keyUt, int first, int count, bool listMode, bool dbg, ComputeBuffer outR, ComputeBuffer outU)
        {
            long key = RdfSlotTable.CheckedLattice(keyUt);
            cs.SetVectorArray("_RdfBody", bodyVec);
            cs.SetVectorArray("_RdfDyn", dynVec);
            cs.SetVectorArray("_RdfComp", compVec);
            cs.SetInts("_RdfDispatch", RdfPackLayout.SlotOf(key), Schedule.Steps, first, count);
            cs.SetInts("_RdfMode", listMode ? 1 : 0, dbg ? 1 : 0, 0, 0);
            cs.SetFloat("_RdfWindow", (float)Schedule.Window);
            cs.SetBuffer(kernel, "_RdfSlots", slots);
            cs.SetBuffer(kernel, "_RdfSteps", steps);
            cs.SetBuffer(kernel, "_RdfWater", water);
            cs.SetBuffer(kernel, "_RdfHEff", heff);
            cs.SetBuffer(kernel, "_RdfColumn", column);
            cs.SetBuffer(kernel, "_RdfColumnAxes", columnAxes);
            cs.SetBuffer(kernel, "_RdfColumnCells", columnCells);
            cs.SetInt("_RdfColumnLat", columnLat);
            cs.SetVector("_RdfColumnGrid", columnGrid);
            cs.SetVector("_RdfColumnEnds", columnEnds);
            cs.SetInt("_RdfColumnZ", columnZ);
            cs.SetFloat("_RdfColumnTop", columnTop);
            cs.SetBuffer(kernel, "_RdfList", list);
            cs.SetBuffer(kernel, "_RdfArrival", arrival);
            cs.SetBuffer(kernel, "_RdfDebug", debug);
            cs.SetBuffer(kernel, "_RdfOut", outR);
            cs.SetBuffer(kernel, "_RdfOutUp", outU);
        }

        // One slice of a keyframe (RdfKeyframePlan's work). Returns false (nothing dispatched) while one of THIS keyframe's snapshots is
        // missing or overflowed its caps (P19-CHECK F7; RdfSlotTable); the caller must not mark the slice done.
        internal bool Dispatch(RdfSliceWork w)
        {
            if (!w.Any || w.Count <= 0) return false;
            if (!Slots.Ready(w.KeyUt)) return false;
            Bind(w.KeyUt, w.First, w.Count, false, false, outRh[w.Buffer], outUp[w.Buffer]);
            cs.Dispatch(kernel, (w.Count + GroupSize - 1) / GroupSize, 1, 1);
            return true;
        }

        // LIST MODE (the parity run): the given texels of the keyframe at keyUt; results in ListRh / ListUp / ListDebug by list position.
        internal bool DispatchList(int[] texels, double keyUt, bool dbg)
        {
            if (texels.Length > list.count) throw new ArgumentOutOfRangeException("texels", "list capacity " + list.count);
            if (!Slots.Ready(keyUt)) return false;
            list.SetData(texels);
            Bind(keyUt, 0, texels.Length, true, dbg, listOut, listUp);
            cs.Dispatch(kernel, (texels.Length + GroupSize - 1) / GroupSize, 1, 1);
            return true;
        }

        // the slot buffer (the parity scene reads it back)
        internal ComputeBuffer SlotBuffer { get { return slots; } }

        internal ComputeBuffer ListRh { get { return listOut; } }
        internal ComputeBuffer ListUp { get { return listUp; } }
        internal ComputeBuffer ListDebug { get { return debug; } }

        public void Dispose()
        {
            foreach (ComputeBuffer b in new[] { slots, steps, water, heff, list, debug, listOut, listUp, arrival, column, columnAxes, columnCells }) if (b != null) b.Release();
            column = columnAxes = columnCells = null;
            for (int k = 0; k < RdfKeyframePlan.Held; k++)
            {
                if (outRh[k] != null) outRh[k].Release();
                if (outUp[k] != null) outUp[k].Release();
            }
            slots = steps = water = heff = list = debug = listOut = listUp = arrival = null;
        }
    }
}
