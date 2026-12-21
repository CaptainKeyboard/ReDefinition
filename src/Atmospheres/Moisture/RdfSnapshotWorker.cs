using System;
using System.Collections.Generic;
using System.Threading;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // ONE PACKED CATALOGUE SNAPSHOT built off the main thread: its lattice index, the slot floats (RdfPackLayout.SlotFloats), whether it fit
    // the caps, and the counts it carried (templates, highs, TCs, MCS; the log's numbers on an overflow).
    internal sealed class RdfPackedSnapshot
    {
        internal long Lattice;
        internal readonly float[] Data = new float[RdfPackLayout.SlotFloats];
        internal bool Fits;
        internal int Templates, Highs, Tcs, Mcs;
    }

    // THE SNAPSHOT WORKER (S0-PLAN P20 ADDED 12-12 "RDF snapshots are built on a worker"; D-P19-1 "snapshot building moves to a worker (hard
    // condition for P20)"; D-P19-3 (c)). Engine-free: one background thread owns every call into the skeleton (Skeleton.At = catalogue +
    // mass balance, ~6 ms each, ~149 per cold keyframe window on Kerbin) and packs the snapshot for the GPU slot; the main thread only
    // requests lattice indices and takes finished packs to upload (ComputeBuffer.SetData stays on the main thread). While a worker exists
    // NOTHING else may call the same Skeleton (its track memo is not shared across threads): the worker is the skeleton's only user.
    // Purity: a pack is a function of (body, seed, lattice index), so the order of requests never changes a bit (tested against packs built
    // on the calling thread). Buffers are recycled (Recycle) so steady state allocates nothing.
    // THE PACK POOL (P21, D-P21-1 item 4; P10-v4 2.2 "bursts above it only at cold start and class exit (<= 1.5 s wall on 4 workers)"): the
    // worker may run several threads, EACH OWNING ITS OWN Skeleton of the body (the sole-owner rule per skeleton); any thread may build any
    // lattice index (a pure function), so the pool changes no bit, only the wall time.
    internal sealed class RdfSnapshotWorker : IDisposable
    {
        // [P10-v4 2.2] the pack pool of the game host: 4 workers
        internal const int PoolThreads = 4;

        private readonly Skeleton.Skeleton[] skeletons;
        private readonly object gate = new object();
        private readonly Queue<long> requests = new Queue<long>();
        private readonly HashSet<long> pending = new HashSet<long>();
        private readonly Queue<RdfPackedSnapshot> done = new Queue<RdfPackedSnapshot>();
        private readonly Stack<RdfPackedSnapshot> pool = new Stack<RdfPackedSnapshot>();
        private readonly Thread[] threads;
        private volatile bool stop;
        private int building;
        private Exception failure;

        internal RdfSnapshotWorker(Skeleton.Skeleton sk) : this(new[] { sk })
        {
        }

        // one thread per skeleton; every skeleton must be a different instance of the same body
        internal RdfSnapshotWorker(Skeleton.Skeleton[] sks)
        {
            if (sks == null || sks.Length == 0) throw new ArgumentNullException("sks");
            foreach (Skeleton.Skeleton s in sks) if (s == null) throw new ArgumentNullException("sks");
            skeletons = sks;
            threads = new Thread[sks.Length];
            for (int i = 0; i < sks.Length; i++)
            {
                int k = i;
                // LOAD PATH (k20l 220647: 50 KSC frames > 20 ms neither GC nor the host's tick while these ran): below the game's threads,
                // as the field build's loops (N5) and the generator maps' worker; the packs are prefetched ahead, so a later pack only waits
                threads[i] = new Thread(() => Run(k)) { IsBackground = true, Name = "ReDefinition RDF snapshots " + i, Priority = ThreadPriority.BelowNormal };
                // the worker is the skeleton's only user, enforced: Skeleton.At from any other thread throws until Dispose (P20A-CHECK C5a)
                try
                {
                    sks[i].ClaimOwner(threads[i]);
                }
                catch
                {
                    for (int j = 0; j < i; j++) sks[j].ReleaseOwner(threads[j]);
                    throw;
                }
            }
            foreach (Thread t in threads) t.Start();
        }

        internal int Threads { get { return threads.Length; } }

        // snapshots built since the start (the cost row's count)
        internal int Built { get; private set; }
        // D-OPT-1 (k20's warp pass): the worker threads' summed build milliseconds since the start (the CPU spent on snapshots)
        internal double BuildMsTotal { get; private set; }

        // Asks for the pack of a lattice index (ignored while it is queued, being built or waiting to be taken).
        internal void Request(long latticeIndex)
        {
            lock (gate)
            {
                if (!pending.Add(latticeIndex)) return;
                requests.Enqueue(latticeIndex);
                Monitor.PulseAll(gate);
            }
        }

        internal bool IsPending(long latticeIndex)
        {
            lock (gate) return pending.Contains(latticeIndex);
        }

        // A finished pack, or false. The caller uploads it and hands it back by Recycle. A worker failure is rethrown here (main thread).
        internal bool TryTake(out RdfPackedSnapshot pack)
        {
            lock (gate)
            {
                if (failure != null) throw new InvalidOperationException("RDF snapshot worker failed", failure);
                if (done.Count == 0)
                {
                    pack = null;
                    return false;
                }
                pack = done.Dequeue();
                pending.Remove(pack.Lattice);
                return true;
            }
        }

        internal void Recycle(RdfPackedSnapshot pack)
        {
            if (pack == null) return;
            lock (gate) pool.Push(pack);
        }

        // Drops every queued request (a cut: nothing crosses it); packs already built stay takeable.
        internal void Clear()
        {
            lock (gate)
            {
                foreach (long li in requests) pending.Remove(li);
                requests.Clear();
            }
        }

        // Blocks until every request is built (tests and the player; never on the game's main thread).
        internal void WaitIdle(int timeoutMs = 600000)
        {
            var w = System.Diagnostics.Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < timeoutMs)
            {
                lock (gate)
                {
                    if (failure != null) throw new InvalidOperationException("RDF snapshot worker failed", failure);
                    if (requests.Count == 0 && pending.Count == done.Count) return;
                }
                Thread.Sleep(1);
            }
            throw new TimeoutException("RDF snapshot worker");
        }

        // Builds one pack on the calling thread (the synchronous path and the tests' reference).
        internal static void Build(Skeleton.Skeleton sk, long latticeIndex, RdfPackedSnapshot into)
        {
            SkeletonSnapshot snap = sk.At(latticeIndex * sk.Body.Lattice.PackSeconds);
            into.Lattice = latticeIndex;
            into.Fits = RdfPack.PackSnapshot(sk.Body, snap, into.Data, 0);
            into.Templates = (int)into.Data[1];
            into.Highs = (int)into.Data[2];
            into.Tcs = (int)into.Data[3];
            into.Mcs = (int)into.Data[4];
            // the true counts (the header holds the capped ones on an overflow)
            if (!into.Fits)
            {
                int t = snap.Templates != null ? snap.Templates.Length : 0, h = 0, c = 0, m = 0;
                foreach (SkeletonSystem y in snap.Systems)
                {
                    if (y.Kind == SystemKind.SubtropicalHigh || y.Kind == SystemKind.MigratoryHigh) h++;
                    else if (y.Kind == SystemKind.TropicalCyclone) c++;
                    else if (y.Kind == SystemKind.Mcs || y.Kind == SystemKind.SquallLine) m++;
                }
                into.Templates = t;
                into.Highs = h;
                into.Tcs = c;
                into.Mcs = m;
            }
        }

        private void Run(int k)
        {
            Skeleton.Skeleton skeleton = skeletons[k];
            while (!stop)
            {
                long li;
                RdfPackedSnapshot pack;
                lock (gate)
                {
                    // LOAD PATH: threads past the shared worker cap wait (WorkerCap.Threads: the Space Center keeps its cores)
                    if (requests.Count == 0 || k >= Math.Max(1, WorkerCap.Threads))
                    {
                        Monitor.Wait(gate, 50);
                        continue;
                    }
                    li = requests.Dequeue();
                    pack = pool.Count > 0 ? pool.Pop() : null;
                    building++;
                }
                try
                {
                    if (pack == null) pack = new RdfPackedSnapshot();
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    Build(skeleton, li, pack);
                    double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    lock (gate)
                    {
                        if (pending.Contains(li)) done.Enqueue(pack);
                        else pool.Push(pack);
                        Built++;
                        BuildMsTotal += ms;
                        building--;
                    }
                }
                catch (Exception e)
                {
                    lock (gate)
                    {
                        failure = e;
                        building--;
                    }
                    return;
                }
            }
        }

        public void Dispose()
        {
            stop = true;
            lock (gate) Monitor.PulseAll(gate);
            for (int i = 0; i < threads.Length; i++)
            {
                if (threads[i].IsAlive) threads[i].Join(2000);
                if (!threads[i].IsAlive) skeletons[i].ReleaseOwner(threads[i]);
            }
        }
    }
}
