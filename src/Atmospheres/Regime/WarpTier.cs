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
    // THE EMULATOR CALIBRATION (P2-v4 6 "EMULATOR CALIBRATION of the full gridded RDF ... judged by T4's pop criterion at the W switch") is
    // the TIER's, not this law's: WarpTierTexel maps the template's RH onto the full gridded RDF's distribution per band, level and surface
    // (ClimateTable.TierRh, variance scaling; derivation P21TierCalibrateExplore). The cell list's deep drive reads the plain template.
    // T4's pop criterion at the W switch stays the in-game judge.
    internal static class SkeletonMoisture
    {
        // bw / c / latRad: the body's column and climate table at the place (the RDF start value per band and level, P21C)
        internal static double Low(BodyWeather bw, ClimateTable c, double latRad, double hE, double water, double w0E)
        {
            return RdfReference.ClimateRh(bw, c, latRad, hE + RdfReference.LevelRefM(0), water, w0E);
        }

        internal static double Mid(BodyWeather bw, ClimateTable c, double latRad, double hE, double water, double w1E, double dryMid)
        {
            return RdfReference.ClimateRh(bw, c, latRad, Math.Max(RdfReference.LevelRefM(1), hE + RdfReference.LevelGroundClearE), water, w1E)
                   * (1.0 - Math.Max(0.0, Math.Min(1.0, dryMid)));
        }

        internal static double High(BodyWeather bw, ClimateTable c, double latRad, double hE, double water, double w2E, double dryHigh)
        {
            return RdfReference.ClimateRh(bw, c, latRad, Math.Max(RdfReference.LevelRefM(2), hE + RdfReference.LevelGroundClearE), water, w2E)
                   * (1.0 - Math.Max(0.0, Math.Min(1.0, dryHigh)));
        }
    }

    // ONE WARP-TIER TEXEL, DOUBLE REFERENCE (the CPU twin of the kernel WarpTierI1 in ReDefinitionAtmospheresRegime.compute): the skeleton at
    // the tier's UT with the warp tier's stamped head spirals (Skeleton.Sample warpTier), the moisture template's RH (SkeletonMoisture), the
    // active I11 forced regimes (as in the full classes, I11Force.Apply), and THE SAME regime diagnosis as the full classes
    // (RegimeDiagnosis.Diagnose; the same closure, no RH spread in any class: MOISTURE-RESEARCH-CHECK C11). u_p = the climatological steering.
    internal static class WarpTierTexel
    {
        // tierOcean / tierLand: a candidate emulator calibration (the derivation script only); null = ClimateTable.TierRhOcean / TierRhLand
        internal static void Diagnose(Skeleton.Skeleton sk, SkeletonSnapshot snap, double latRad, double lonRad, SkeletonSample scratch, I1Record o,
            double lvBodyM, I11Force[] forces = null, CellSteeringPack cells = null, double[] tierOcean = null, double[] tierLand = null)
        {
            SkeletonBody b = sk.Body;
            sk.Sample(snap, latRad, lonRad, scratch, true);
            double water = b.WaterAt(latRad, lonRad), heff = b.HEffAt(latRad, lonRad);
            double hE = Math.Max(0.0, heff * b.Sv);
            double wf = b.WFactor > 0.0 ? b.WFactor : 1.0;
            BodyWeather bw = b.RequiredWeather;
            double[] co = tierOcean ?? ClimateTable.TierRhOcean, cl = tierLand ?? ClimateTable.TierRhLand;
            // the template's RH, then the emulator calibration toward the full gridded RDF's distribution (ClimateTable.TierRh): the tier's
            // only moisture step that the cell list's SkeletonMoisture does not take
            double rhLow = ClimateTable.TierRh(co, cl, latRad, water, 0, SkeletonMoisture.Low(bw, b.Climate, latRad, hE, water, scratch.W[0] / wf));
            double rhMid = ClimateTable.TierRh(co, cl, latRad, water, 1,
                SkeletonMoisture.Mid(bw, b.Climate, latRad, hE, water, scratch.W[1] / wf, scratch.DryMid));
            double rhHigh = ClimateTable.TierRh(co, cl, latRad, water, 2,
                SkeletonMoisture.High(bw, b.Climate, latRad, hE, water, scratch.W[2] / wf, scratch.DryHigh));
            double dValue = 0.0, dWeight = 0.0, eValue = 0.0, eWeight = 0.0;
            I11Force.Blend blend = I11Force.Apply(forces, b, latRad, lonRad, snap.Ut, ref rhLow, ref rhMid, ref rhHigh, scratch,
                ref dValue, ref dWeight, ref eValue, ref eWeight);
            double ue, un;
            sk.Catalogue.Steering.AtLatitude(latRad, out ue, out un);
            var x = new RegimeInput
            {
                LatRad = latRad, LonRad = lonRad, Water = water, HEffBodyM = heff,
                ForceBlend = blend,
                RhLow = rhLow, RhMid = rhMid, RhHigh = rhHigh, Skeleton = scratch, Sv = b.Sv, St = b.St, WFactor = b.WFactor,
                SpeedFactor = b.SpeedFactor, UpEast = ue, UpNorth = un, LvBodyM = lvBodyM, Weather = bw,
                ForcedDecoupled = dValue, ForcedDecoupledWeight = dWeight, ForcedDeep = eValue, ForcedDeepWeight = eWeight, Climate = b.Climate,
                // the state's alive cell list (the same list as the full classes' at that UT, R38; WarpTierFrame.CellPack)
                Cells = CellSteering.Gather(cells, latRad, lonRad),
                Dsst = b.DsstAt(latRad, lonRad),
            };
            RegimeDiagnosis.Diagnose(ref x, o);
        }
    }

    // THE WARP TIER'S GRID (P2-v4 6 "on grid L0 ... other bodies on grid L0 at 128^2 or 64^2 by demand"; lever L-F2-7 "warp-tier grid
    // 256^2 -> 64^2 per face"): the grid-L0 cube at n^2 per face (L0Cube.LatLonOnGrid), texel centres (lat, lon) in rad rounded to float,
    // interleaved, in L0Cube index order (n = L0Cube.N gives the grid-L0 table the regime pass reads).
    internal static class WarpTierGrid
    {
        // [P2] the plan's tier grid for the active body. GPF-1 item 1 (D-GF-33): stays 256 per face (3.7 km) when grid L0 goes to 512 - the
        // tier serves rates above R3 (~450x), where one real second spans minutes of weather; the chain bakes a source of any face size
        // (FieldChainGpu sourceN), so a 512 tier would only cost 4x per state for detail no one sees at those rates
        internal const int DefaultN = 256;

        internal static int Count(int n) { return L0Cube.Faces * n * n; }

        // D-GF-41 (the 668 ms host-start hitch, GPF-1 row): the table of grid L0 512 (1.57 M texels, a gnomonic split and two arcs each) was
        // built on the main thread when the generator started. It is now built ONCE per face size on a pool thread - Prewarm at the host's
        // worker start, long before the generator starts - and kept (12.6 MB at 512, 3.1 MB for the tier's 256; reused at a rebind).
        // LatLonTable waits for that build (or starts it) and returns the shared array: callers only read it (SetData).
        private static readonly Dictionary<int, System.Threading.Tasks.Task<float[]>> tables = new Dictionary<int, System.Threading.Tasks.Task<float[]>>();

        internal static void Prewarm(int n) { TableTask(n); }

        private static System.Threading.Tasks.Task<float[]> TableTask(int n)
        {
            lock (tables)
            {
                System.Threading.Tasks.Task<float[]> t;
                if (!tables.TryGetValue(n, out t))
                {
                    t = System.Threading.Tasks.Task.Run(() => BuildTable(n));
                    tables[n] = t;
                }
                return t;
            }
        }

        internal static float[] LatLonTable(int n) { return TableTask(n).Result; }

        private static float[] BuildTable(int n)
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
        // the alive deep cells packed for the GPU gather and the C# twin (P22 round 2), at the builder's grid
        internal readonly CellSteeringPack CellPack = new CellSteeringPack();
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
        // G6: the body's raster lattice (body s; Kerbin 600 s)
        internal readonly double LatticeS;

        private readonly Skeleton.Skeleton sk;
        private readonly WeatherCellList cells;
        private readonly Dictionary<long, SkeletonSnapshot> lattice = new Dictionary<long, SkeletonSnapshot>();
        private readonly List<long> forget = new List<long>();
        private double latticeMs;

        // gridN: the texel grid the cell pack's tile index serves (WarpTierGrid n, or L0Cube.N for the full classes' keyframes)
        internal WarpTierBuilder(Skeleton.Skeleton skeleton, int gridN = WarpTierGrid.DefaultN)
        {
            sk = skeleton ?? throw new ArgumentNullException("skeleton");
            LatticeS = sk.Body.Lattice.KeyframeSeconds;
            cells = new WeatherCellList(sk, LatticeSnapshot);
            GridN = gridN;
        }

        internal readonly int GridN;
        internal Skeleton.Skeleton Skeleton { get { return sk; } }
        // build only the cell list and its pack (the full classes' key cells, GeneratorI1Host): no slot or head-spiral pack
        internal bool CellsOnly;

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
            // the warm-conveyor renormalisations (GEN-1 item 1) are a function of this snapshot's own geometry: computed, not interpolated
            // (the templates' own compensation, GENERATOR-DESIGN 5.1 (C), comes with the catalogue's templates)
            sk.Renormalise(snap);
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
            // the key cell worker (GeneratorI1Host, CellsOnly) needs no GPU slot and no head spirals (the RDF host packs the key's own slot)
            if (!CellsOnly)
            {
                f.Fits = RdfPack.PackSnapshot(sk.Body, snap, f.Slot, 0);
                RdfPack.PackTierHeads(snap, f.Heads);
            }
            else f.Fits = true;
            double t3 = w.Elapsed.TotalMilliseconds;
            int before = cells.BucketsBuilt;
            cells.At(ut, snap);
            f.CellPack.Build(cells, sk.Body, GridN, ut);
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

    // THE WARP TIER'S STATES ON A STRIDED LATTICE (P21, D-P21-4; owner requirement D-P21-3 "the clouds must move smoothly; a positional
    // lag of a few hours at 100 000x is irrelevant"; DEVIATES from D-P18-2 "per lattice snapshot" in class W only, named): in W a tier
    // STATE exists only at lattice UTs k x 600 s with k a multiple of 2^m (the stride). Each state is the full tier at that UT: the catalogue
    // with its own exact mass balance (Skeleton.At), the cell list at that UT (the same list as R0's at that UT, R38), the GPU diagnosis.
    // A state is a pure function of its UT, so the stride changes which states are built, never their content.
    // THE STRIDE RULE: the smallest m (0..MaxStrideExp) with  stateCpuMs x rate / (Fps x 600 x 2^m) <= WShareMs  (the worker's load per
    // frame within P2 T2's W share) and with at least SlicesMin frames per stride interval (the GPU slices of a state fit into it); if no m
    // meets the share, the smallest m whose load stays <= KeepPaceMs (one worker core per frame: the states keep pace, the share missed).
    // stateCpuMs is the worker's measured cost of the last state (the machine's own number; pace on slower machines, P10-v4 2.2 X9).
    // THE RING (the W-state double buffer, D-P21-4): Held = 3 slots: the bracket (a, b) both complete, and one being built. A reader takes a
    // bracket only of complete states (TryBracket): no partial or sliced state is ever read. The field's blend between them is the
    // consumer's (not built in P21).
    internal sealed class WarpTierPlan
    {
        internal const int Held = 3;
        internal const int MaxStrideExp = 12;
        // [P2-v4 T2] F2's share in class W per body per frame; [P10-v4 2.2] the 48 fps base; one worker core = 1 000 ms per real s / 48
        internal const double WShareMs = 1.3, Fps = 48.0, KeepPaceMs = 1000.0 / 48.0;
        // G6: the body's raster lattice (body s; Kerbin 600 s), the stride's unit
        internal readonly double LatticeS;

        private readonly double[] ut = { double.NaN, double.NaN, double.NaN };
        private readonly bool[] ready = new bool[Held];
        private int building = -1;

        internal int StrideExp { get; private set; }
        internal double StrideS { get { return LatticeS * (1L << StrideExp); } }
        internal int SlicesMin { get; private set; }

        internal WarpTierPlan(int slicesMin, double latticeS)
        {
            if (!(latticeS > 0.0)) throw new ArgumentOutOfRangeException("latticeS");
            SlicesMin = Math.Max(1, slicesMin);
            LatticeS = latticeS;
        }

        // the load per frame (ms) of a stride exponent m at a rate, for a state costing stateCpuMs, on a lattice of latticeS body s
        internal static double LoadPerFrame(double stateCpuMs, double rate, int m, double latticeS)
        {
            return stateCpuMs * rate / (Fps * latticeS * (1L << m));
        }

        internal static int StrideFor(double rate, double stateCpuMs, int slicesMin, double latticeS, out bool withinShare)
        {
            withinShare = false;
            if (!(rate > 0.0) || double.IsNaN(stateCpuMs)) return 0;
            int pace = -1;
            for (int m = 0; m <= MaxStrideExp; m++)
            {
                double framesPerState = latticeS * (1L << m) / (rate / Fps);
                if (framesPerState < slicesMin) continue;
                double load = LoadPerFrame(stateCpuMs, rate, m, latticeS);
                if (load <= WShareMs)
                {
                    withinShare = true;
                    return m;
                }
                if (pace < 0 && load <= KeepPaceMs) pace = m;
            }
            return pace >= 0 ? pace : MaxStrideExp;
        }

        internal void SetStride(int m) { StrideExp = Math.Max(0, Math.Min(MaxStrideExp, m)); }

        internal void Reset()
        {
            for (int i = 0; i < Held; i++)
            {
                ut[i] = double.NaN;
                ready[i] = false;
            }
            building = -1;
        }

        internal double StateUt(int buffer) { return ut[buffer]; }
        internal bool Ready(int buffer) { return ready[buffer]; }
        internal int Building { get { return building; } }

        private int Find(double u)
        {
            for (int i = 0; i < Held; i++) if (ut[i] == u) return i;
            return -1;
        }

        // the next state to build for weatherUt: the bracket's lower point a, its upper point b, then b + stride ahead; null (false) while a
        // state is being built or all three exist. buffer: the slot it goes into (never one of the bracket's).
        internal bool Next(double weatherUt, out double stateUt, out int buffer)
        {
            stateUt = double.NaN;
            buffer = -1;
            if (building >= 0) return false;
            double s = StrideS;
            double a = Math.Floor(weatherUt / s) * s;
            double[] want = { a, a + s, a + 2.0 * s };
            for (int w = 0; w < want.Length; w++)
            {
                if (Find(want[w]) >= 0) continue;
                // a slot holding none of the wanted points (the oldest UT first)
                int slot = -1;
                double oldest = double.PositiveInfinity;
                for (int i = 0; i < Held; i++)
                {
                    bool wanted = false;
                    for (int v = 0; v < want.Length; v++) if (ut[i] == want[v]) wanted = true;
                    if (wanted) continue;
                    double key = double.IsNaN(ut[i]) ? double.NegativeInfinity : ut[i];
                    if (key < oldest)
                    {
                        oldest = key;
                        slot = i;
                    }
                }
                if (slot < 0) return false;
                ut[slot] = want[w];
                ready[slot] = false;
                building = slot;
                stateUt = want[w];
                buffer = slot;
                return true;
            }
            return false;
        }

        internal void Completed(int buffer)
        {
            if (buffer != building) throw new InvalidOperationException("not the state being built");
            ready[buffer] = true;
            building = -1;
        }

        // THE READER'S BRACKET: the two newest COMPLETE states u_a < u_b with u_a <= weatherUt (alpha = (UT - u_a) / (u_b - u_a), clamped to
        // 1 beyond u_b: then the state lags by lagS = UT - u_b). False before two states are complete.
        internal bool TryBracket(double weatherUt, out int bufA, out int bufB, out double alpha, out double lagS)
        {
            bufA = bufB = -1;
            alpha = lagS = double.NaN;
            for (int i = 0; i < Held; i++)
            {
                if (!ready[i] || ut[i] > weatherUt + StrideS) continue;
                if (bufB < 0 || ut[i] > ut[bufB])
                {
                    bufA = bufB;
                    bufB = i;
                }
                else if (bufA < 0 || ut[i] > ut[bufA]) bufA = i;
            }
            if (bufA < 0 || bufB < 0) return false;
            // the pair that holds UT if both exist, else the newest pair
            if (ut[bufB] > weatherUt && ut[bufA] > weatherUt) return false;
            double span = ut[bufB] - ut[bufA];
            alpha = span > 0.0 ? Math.Max(0.0, Math.Min(1.0, (weatherUt - ut[bufA]) / span)) : 1.0;
            lagS = Math.Max(0.0, weatherUt - ut[bufB]);
            return true;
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

        // gridN: the texel grid of the frames' cell packs (WarpTierBuilder)
        // prepared: the builder made off the main thread (LOAD PATH k20l: the worker's step took 20 ms on the main thread in the Space
        // Center); null: made here
        internal WarpTierWorker(Skeleton.Skeleton sk, int gridN = WarpTierGrid.DefaultN, string name = "ReDefinition warp tier", WarpTierBuilder prepared = null)
        {
            skeleton = sk ?? throw new ArgumentNullException("sk");
            if (prepared != null && (!ReferenceEquals(prepared.Skeleton, sk) || prepared.GridN != gridN)) throw new ArgumentException("the prepared builder is another skeleton's or grid's");
            builder = prepared ?? new WarpTierBuilder(sk, gridN);
            // LOAD PATH: below the game's threads (the RDF snapshot workers' rule)
            thread = new Thread(Run) { IsBackground = true, Name = name, Priority = ThreadPriority.BelowNormal };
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
        // the per-frame mode's lattice prefetch (round 2); the strided states of WarpTierPlan (D-P21-4) switch it off: they must not build the
        // lattice points between two states
        internal bool Prefetching = true;
        // frames with the cell list and pack only (WarpTierBuilder.CellsOnly; the full classes' key cells)
        internal bool CellsOnly { get { return builder.CellsOnly; } set { builder.CellsOnly = value; } }
        // the CPU ms of the last built frame or state (the stride rule's input)
        internal double LastBuildMs { get { lock (gate) return lastBuildMs; } }
        private double lastBuildMs = double.NaN;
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
                    else if (Prefetching && prefetchNext <= prefetchTo) pk = prefetchNext++;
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
                    lastBuildMs = ms;
                    // the lattice points the next frames will need, in the direction time runs
                    double step = double.IsNaN(lastUt) ? 0.0 : ut - lastUt;
                    lastUt = ut;
                    long k = (long)Math.Floor(ut / builder.LatticeS) + 1;
                    if (step > 0.0)
                    {
                        prefetchNext = Math.Max(prefetchNext, k + 1);
                        prefetchTo = (long)Math.Floor((ut + PrefetchFrames * step) / builder.LatticeS) + 1;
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
