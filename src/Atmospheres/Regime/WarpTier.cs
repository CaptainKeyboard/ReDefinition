using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Atmospheres.Regime
{
    // THE SKELETON'S MOISTURE TEMPLATE (P2-v4 4.0 point 4 "climatological moisture modified by the skeleton's moisture-transport template";
    // P2-v4 6 CLASS W "the GPU evaluates skeleton + regime diagnosis on grid L0 with climatological humidity modified by the skeleton's
    // moisture template (no trajectories)"). ONE LAW for the cell list's deep drive (WeatherCellList.Drive) and the warp tier's RH: the RDF
    // start value (RdfReference.ClimateRh: surface type, height, the level's skeleton w) at the level's height over the ground, the mid and
    // high levels times (1 - the template's drying aloft) (CycloneTemplates.Evaluate DryMid / DryHigh). Heights: the low level at the BL top
    // above h_eff, mid and high at their reference height, at least LevelGroundClearE above h_eff (WeatherCellList's heights, unchanged).
    // hE: h_eff in reference m; wE: the level's w in reference m/s (body w / WFactor). No constant of its own.
    // OPEN (P2-v4 6 "EMULATOR CALIBRATION of the full gridded RDF ... judged by T4's pop criterion at the W switch"; P21-REPORT): the template
    // is not yet calibrated against the full method's mean cover per band and regime; T4 / K5 judge it.
    internal static class SkeletonMoisture
    {
        internal static double Low(double hE, double water, double w0E)
        {
            return RdfReference.ClimateRh(hE + RdfReference.LevelRefM(0), water, w0E);
        }

        internal static double Mid(double hE, double water, double w1E, double dryMid)
        {
            return RdfReference.ClimateRh(Math.Max(RdfReference.LevelRefM(1), hE + RdfReference.LevelGroundClearE), water, w1E)
                   * (1.0 - Math.Max(0.0, Math.Min(1.0, dryMid)));
        }

        internal static double High(double hE, double water, double w2E, double dryHigh)
        {
            return RdfReference.ClimateRh(Math.Max(RdfReference.LevelRefM(2), hE + RdfReference.LevelGroundClearE), water, w2E)
                   * (1.0 - Math.Max(0.0, Math.Min(1.0, dryHigh)));
        }
    }

    // ONE WARP-TIER TEXEL, DOUBLE REFERENCE (the CPU twin of the kernel WarpTierI1 in ReDefinitionAtmospheresRegime.compute): the skeleton at
    // the tier's UT with the warp tier's stamped head spirals (Skeleton.Sample warpTier), the moisture template's RH (SkeletonMoisture), the
    // active I11 forced regimes (as in the full classes, I11Force.Apply), and THE SAME regime diagnosis as the full classes
    // (RegimeDiagnosis.Diagnose; the same closure, no RH spread in any class: MOISTURE-RESEARCH-CHECK C11). u_p = the climatological steering.
    internal static class WarpTierTexel
    {
        internal static void Diagnose(Skeleton.Skeleton sk, SkeletonSnapshot snap, double latRad, double lonRad, SkeletonSample scratch, I1Record o,
            double lvBodyM, I11Force[] forces = null)
        {
            SkeletonBody b = sk.Body;
            sk.Sample(snap, latRad, lonRad, scratch, true);
            double water = b.WaterAt(latRad, lonRad), heff = b.HEffAt(latRad, lonRad);
            double hE = Math.Max(0.0, heff * b.Sv);
            double wf = b.WFactor > 0.0 ? b.WFactor : 1.0;
            double rhLow = SkeletonMoisture.Low(hE, water, scratch.W[0] / wf);
            double rhMid = SkeletonMoisture.Mid(hE, water, scratch.W[1] / wf, scratch.DryMid);
            double rhHigh = SkeletonMoisture.High(hE, water, scratch.W[2] / wf, scratch.DryHigh);
            I11Force.Apply(forces, b, latRad, lonRad, snap.Ut, ref rhLow, ref rhMid, ref rhHigh, scratch);
            double ue, un;
            sk.Catalogue.Steering.AtLatitude(latRad, out ue, out un);
            var x = new RegimeInput
            {
                LatRad = latRad, LonRad = lonRad, Water = water, HEffBodyM = heff,
                RhLow = rhLow, RhMid = rhMid, RhHigh = rhHigh, Skeleton = scratch, Sv = b.Sv, St = b.St, WFactor = b.WFactor,
                SpeedFactor = b.SpeedFactor, UpEast = ue, UpNorth = un, LvBodyM = lvBodyM,
            };
            RegimeDiagnosis.Diagnose(ref x, o);
        }
    }

    // THE WARP TIER'S GRID (P2-v4 6 "on grid L0 ... other bodies on grid L0 at 128^2 or 64^2 by demand"; lever L-F2-7 "warp-tier grid
    // 256^2 -> 64^2 per face"): the grid-L0 cube at n^2 per face (L0Cube.LatLonOnGrid), texel centres (lat, lon) in rad rounded to float,
    // interleaved, the order of RdfKeyframeGpu.ArrivalTable (n = 256 gives that table).
    internal static class WarpTierGrid
    {
        // [P2] the plan's tier grid for the active body (grid L0)
        internal const int DefaultN = L0Cube.N;

        internal static int Count(int n) { return L0Cube.Faces * n * n; }

        internal static float[] LatLonTable(int n)
        {
            int count = Count(n);
            var a = new float[2 * count];
            for (int i = 0; i < count; i++)
            {
                double la, lo;
                L0Cube.LatLonOnGrid(n, i, out la, out lo);
                a[2 * i] = (float)(la * Math.PI / 180.0);
                a[2 * i + 1] = (float)(lo * Math.PI / 180.0);
            }
            return a;
        }
    }

    // ONE FRAME OF THE WARP TIER'S CPU PART (P2-v4 6 CLASS W: "the CPU evaluates the catalogue at WeatherUt (systems, belts, tracks; <= 0.3
    // ms) and builds the cell and system list (<= 1 ms)"; uploads "catalogue and cell list only (KB)"): the packed snapshot at Ut (the full
    // classes' slot layout), the tier's head spirals, the cell and system list's count, the rotating systems for Advect()'s rigid frames
    // (map mode under W, P10-v4 2.5), and the measured CPU times of the parts (T2's row "F2's share in class W").
    internal sealed class WarpTierFrame
    {
        internal double Ut = double.NaN;
        internal readonly float[] Slot = new float[RdfPackLayout.SlotFloats];
        internal readonly float[] Heads = new float[RdfPack.TierHeadFloats];
        internal bool Fits;
        internal int Cells, CellOverflow, Systems;
        // the cyclones and TCs alive at Ut (Advect.Frames; SkeletonSystem.Entity)
        internal readonly List<WeatherEntity> Rotating = new List<WeatherEntity>();
        // CPU ms: the catalogue (SkeletonCatalogue.At), its mass balance (Skeleton.Balance), the GPU pack, the cell and system list
        internal double CatalogueMs, BalanceMs, PackMs, CellsMs;
        internal int BucketsBuilt;

        internal double TotalMs { get { return CatalogueMs + BalanceMs + PackMs + CellsMs; } }
    }

    // THE WARP TIER'S CPU PART on the thread that owns the skeleton (P2-v4 6; P10-v4 2.2 "CPU per body per frame in W ... catalogue 0.3 ms +
    // cell-list build 1.0 ms"). Skeleton.At = SkeletonCatalogue.At + Skeleton.Balance (the same two calls, timed apart). The cell and system
    // list is WeatherCellList (identical in every class, R38; its buckets memoised and forgotten behind the UT).
    // THE MASS BALANCE PER LATTICE SNAPSHOT (P21, D-P21-1 item 2; D-P18-2 (1) "Balance runs per lattice snapshot on the worker, never per
    // frame (class W row 0.3 ms)"): the closure coefficients of the frame's catalogue are interpolated linearly in time between the balanced
    // snapshots of the two bracketing points of the 600 s raster lattice (RdfGrid.RasterSpacing; the same snapshots the full classes' rasters
    // and the cell buckets use) [CLAUDE: linear in time, as the rasters]. At a lattice UT the result is that snapshot's own coefficients, bit
    // for bit. The balanced lattice snapshots are memoised (pure) and shared with the cell list's buckets; the worker builds those ahead of
    // the frames that need them (Prefetch), never on the main thread.
    internal sealed class WarpTierBuilder
    {
        internal const double LatticeS = RdfGrid.RasterSpacing;

        private readonly Skeleton.Skeleton sk;
        private readonly WeatherCellList cells;
        private readonly Dictionary<long, SkeletonSnapshot> lattice = new Dictionary<long, SkeletonSnapshot>();
        private readonly List<long> forget = new List<long>();
        private double latticeMs;

        internal WarpTierBuilder(Skeleton.Skeleton skeleton)
        {
            sk = skeleton ?? throw new ArgumentNullException("skeleton");
            cells = new WeatherCellList(sk, LatticeSnapshot);
        }

        internal WeatherCellList CellList { get { return cells; } }
        // balanced lattice snapshots built so far
        internal int LatticeBuilt { get; private set; }

        private void CheckOwner()
        {
            Thread o = sk.Owner;
            if (o != null && o != Thread.CurrentThread) throw new InvalidOperationException("the warp tier's skeleton is owned by another thread");
        }

        // the balanced snapshot of lattice index k (Skeleton.At at k x 600 s; memoised)
        internal SkeletonSnapshot LatticeSnapshot(long k)
        {
            SkeletonSnapshot s;
            if (lattice.TryGetValue(k, out s)) return s;
            var w = Stopwatch.StartNew();
            s = sk.At(k * LatticeS);
            lattice[k] = s;
            LatticeBuilt++;
            latticeMs += w.Elapsed.TotalMilliseconds;
            return s;
        }

        // ahead of the frames: the balanced snapshot and the cell bucket of lattice index k (the worker's idle work)
        internal void Prefetch(long k)
        {
            LatticeSnapshot(k);
            cells.Bucket(k);
        }

        internal bool HasLattice(long k) { return lattice.ContainsKey(k); }

        // drops the lattice snapshots no frame or cell bucket at or after ut reads again (the cell list's span behind ut)
        private void ForgetLattice(double ut)
        {
            SkeletonBody b = sk.Body;
            double span = b.BodyTime(WeatherCellList.ClusterSpanE) + WeatherCellList.LifeMaxE / b.Sheet.Stc;
            long k0 = (long)Math.Floor((ut - span) / LatticeS) - 1;
            forget.Clear();
            foreach (long k in lattice.Keys) if (k < k0) forget.Add(k);
            foreach (long k in forget) lattice.Remove(k);
        }

        // THE TIER'S CATALOGUE AT ut: SkeletonCatalogue.At(ut) with the closure interpolated from the bracketing lattice snapshots
        internal SkeletonSnapshot Snapshot(double ut, out double catalogueMs)
        {
            CheckOwner();
            long k0 = (long)Math.Floor(ut / LatticeS);
            double a = (ut - k0 * LatticeS) / LatticeS;
            SkeletonSnapshot s0 = LatticeSnapshot(k0);
            SkeletonSnapshot s1 = a > 0.0 ? LatticeSnapshot(k0 + 1) : s0;
            var w = Stopwatch.StartNew();
            SkeletonSnapshot snap = sk.Catalogue.At(ut);
            catalogueMs = w.Elapsed.TotalMilliseconds;
            double[] c0 = s0.WComp, c1 = s1.WComp;
            var c = new double[c0.Length];
            for (int i = 0; i < c.Length; i++) c[i] = a > 0.0 ? (1.0 - a) * c0[i] + a * c1[i] : c0[i];
            snap.WComp = c;
            snap.WCompClamped = Math.Max(s0.WCompClamped, s1.WCompClamped);
            return snap;
        }

        internal void Build(double ut, WarpTierFrame f)
        {
            CheckOwner();
            latticeMs = 0.0;
            var w = Stopwatch.StartNew();
            double catMs;
            SkeletonSnapshot snap = Snapshot(ut, out catMs);
            double t2 = w.Elapsed.TotalMilliseconds;
            double t1 = catMs;
            f.Fits = RdfPack.PackSnapshot(sk.Body, snap, f.Slot, 0);
            RdfPack.PackTierHeads(snap, f.Heads);
            double t3 = w.Elapsed.TotalMilliseconds;
            int before = cells.BucketsBuilt;
            cells.At(ut, snap);
            cells.Forget(ut);
            ForgetLattice(ut);
            double t4 = w.Elapsed.TotalMilliseconds;
            f.Ut = ut;
            f.Cells = cells.Count;
            f.CellOverflow = cells.Overflow;
            f.BucketsBuilt = cells.BucketsBuilt - before;
            f.Systems = snap.Systems.Count;
            f.Rotating.Clear();
            foreach (SkeletonSystem s in snap.Systems)
            {
                if (!s.Tracked) continue;
                switch (s.Kind)
                {
                    case SystemKind.CycloneNorwegian:
                    case SystemKind.CycloneShapiroKeyser:
                    case SystemKind.SecondaryWave:
                    case SystemKind.PolarLow:
                    case SystemKind.TropicalCyclone:
                        f.Rotating.Add(s.Entity);
                        break;
                }
            }
            f.CatalogueMs = t1;
            f.BalanceMs = t2 - t1;
            f.PackMs = t3 - t2;
            f.CellsMs = t4 - t3;
        }
    }

    // THE WARP TIER'S WORKER (P10-v4 2.2 "CPU per body per frame in W" is worker time; the main thread uploads KB only, P2-v4 8 "CPU main
    // thread <= 0.1 ms"): one background thread owns its own Skeleton of the body (the sole-owner rule of P20A-CHECK C5a) and builds the
    // frame of the LATEST requested UT (a newer request replaces an older one not yet started); the main thread takes a finished frame,
    // uploads it and hands it back (Recycle). A frame is a pure function of (body, seed, UT): the order of requests never changes a bit.
    internal sealed class WarpTierWorker : IDisposable
    {
        private readonly Skeleton.Skeleton skeleton;
        private readonly WarpTierBuilder builder;
        private readonly object gate = new object();
        private readonly Stack<WarpTierFrame> pool = new Stack<WarpTierFrame>();
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Thread thread;
        private volatile bool stop;
        private bool hasRequest, busy;
        private double requested = double.NaN;
        private WarpTierFrame ready;
        private Exception failure;

        internal WarpTierWorker(Skeleton.Skeleton sk)
        {
            skeleton = sk ?? throw new ArgumentNullException("sk");
            builder = new WarpTierBuilder(sk);
            thread = new Thread(Run) { IsBackground = true, Name = "ReDefinition warp tier" };
            sk.ClaimOwner(thread);
            thread.Start();
        }

        internal int Built { get; private set; }

        internal void Request(double ut)
        {
            if (double.IsNaN(ut) || double.IsInfinity(ut)) return;
            lock (gate)
            {
                requested = ut;
                hasRequest = true;
            }
            wake.Set();
        }

        internal bool TryTake(out WarpTierFrame f)
        {
            lock (gate)
            {
                if (failure != null) throw new InvalidOperationException("warp tier worker failed", failure);
                f = ready;
                ready = null;
                return f != null;
            }
        }

        internal void Recycle(WarpTierFrame f)
        {
            if (f == null) return;
            lock (gate) pool.Push(f);
        }

        // drops a request not yet started (a cut); a finished frame stays takeable
        internal void Clear()
        {
            lock (gate) hasRequest = false;
        }

        // blocks until no request is pending or being built (the player and tests; never on the game's main thread)
        internal void WaitIdle(int timeoutMs = 600000)
        {
            var w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < timeoutMs)
            {
                lock (gate)
                {
                    if (failure != null) throw new InvalidOperationException("warp tier worker failed", failure);
                    if (!hasRequest && !busy) return;
                }
                Thread.Sleep(0);
            }
            throw new TimeoutException("warp tier worker");
        }

        // the worker's total CPU ms (frames + prefetch) and the prefetch share: its load per frame is the honest W share (P2-v4 T2)
        internal double BusyMs { get { lock (gate) return busyMs; } }
        internal double PrefetchMs { get { lock (gate) return prefetchMs; } }

        private double busyMs, prefetchMs;
        // [CLAUDE] the prefetch reaches this many frame steps ahead of the last frame's UT
        internal const int PrefetchFrames = 2;
        private double lastUt = double.NaN;
        private long prefetchNext = long.MinValue, prefetchTo = long.MinValue;

        private void Run()
        {
            while (!stop)
            {
                double ut = double.NaN;
                WarpTierFrame f = null;
                long pk = long.MinValue;
                lock (gate)
                {
                    if (hasRequest)
                    {
                        ut = requested;
                        hasRequest = false;
                        busy = true;
                        f = pool.Count > 0 ? pool.Pop() : new WarpTierFrame();
                    }
                    else if (prefetchNext <= prefetchTo) pk = prefetchNext++;
                }
                if (f == null && pk == long.MinValue)
                {
                    wake.WaitOne(50);
                    continue;
                }
                var w = Stopwatch.StartNew();
                try
                {
                    if (f != null) builder.Build(ut, f);
                    else if (!builder.HasLattice(pk)) builder.Prefetch(pk);
                }
                catch (Exception e)
                {
                    lock (gate)
                    {
                        failure = e;
                        busy = false;
                    }
                    return;
                }
                double ms = w.Elapsed.TotalMilliseconds;
                lock (gate)
                {
                    busyMs += ms;
                    if (f == null)
                    {
                        prefetchMs += ms;
                        continue;
                    }
                    // the lattice points the next frames will need, in the direction time runs
                    double step = double.IsNaN(lastUt) ? 0.0 : ut - lastUt;
                    lastUt = ut;
                    long k = (long)Math.Floor(ut / WarpTierBuilder.LatticeS) + 1;
                    if (step > 0.0)
                    {
                        prefetchNext = Math.Max(prefetchNext, k + 1);
                        prefetchTo = (long)Math.Floor((ut + PrefetchFrames * step) / WarpTierBuilder.LatticeS) + 1;
                    }
                    if (ready != null) pool.Push(ready);
                    ready = f;
                    busy = false;
                    Built++;
                }
            }
        }

        public void Dispose()
        {
            stop = true;
            wake.Set();
            thread.Join(10000);
            skeleton.ReleaseOwner(thread);
            wake.Dispose();
        }
    }
}
