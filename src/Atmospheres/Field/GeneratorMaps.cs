using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using AtmoSim.Core;
using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // The maps of a body that the field hands to its consumers (the cloud-map painter, the orbit view, the ground and ice layers). They are
    // point evaluations of the generator on an equirectangular grid, made on a worker thread of their own, never on the main thread: a
    // reader asks (GetMap), the worker renders the body for the time it was asked about, and the reader copies the finished snapshot (two
    // buffers per body, so a read never sees a half-written map and takes about as long as a copy of 2 MB). The generator is continuous in
    // the UT, so a map changes smoothly by itself; the limit on how fast a texel may move on screen is the painter's (MapSlew).
    //
    // Weather maps (coverage, cloud type, precipitation level, humidity, surface temperature, wind) are 512 x 256 and at most every
    // MinIntervalMs of real time; the surface maps (snow, ice fraction, ice thickness) are 256 x 128, made from a coarse grid of sites
    // (SiteWidth x SiteHeight, a few kilobytes of window each) every CoverIntervalMs of real time or after a jump of the UT. The surface
    // maps are interpolated bilinearly from the sites (about 5.6 degrees apart), not point evaluations, and a texel whose four neighbouring
    // sites hold none of its own kind (land for snow, sea for ice) gets 0: a small island or a narrow coast can lose its snow or ice.
    //
    // The Type map holds the precipitation band index (PrecipScale.BandOf of the level and the wind, as a float), not an index of a cloud type
    // of the body's configuration. Mapping the bands or the cloud-water and uplift fields to cloud types is the cloud-map painter's (C23).
    internal sealed class GeneratorMaps
    {
        internal const int Width = 512, Height = 256;
        internal const int CoverWidth = 256, CoverHeight = 128;
        internal const int SiteWidth = 64, SiteHeight = 32;
        // The shortest real time between two renders of the weather maps of a body, and of its surface maps.
        internal const int MinIntervalMs = 250, CoverIntervalMs = 30000;
        // A change of the UT by more than this makes the surface maps due at once (a jump, a long warp step).
        internal const double CoverJumpS = 86400.0;
        // A body that has not been asked for this long is not rendered any more.
        internal const int IdleMs = 10000;

        internal sealed class Weather2D
        {
            internal double Ut;
            internal long Version;
            internal readonly float[] Coverage = new float[Width * Height];
            internal readonly float[] Type = new float[Width * Height];
            internal readonly float[] Precipitation = new float[Width * Height];
            internal readonly float[] Humidity = new float[Width * Height];
            internal readonly float[] SurfaceTemperature = new float[Width * Height];
            internal readonly float[] WindSpeed = new float[Width * Height];
            // Item 5a: the weight on the fog rule's share (map kind 48)
            internal readonly float[] FogWeight = new float[Width * Height];
            // The maps of the new sky (package B, SkyColumn): null until a reader asked for one of their kinds (IsSkyKind), so a body nobody asks them for renders as before.
            // The cumuliform family's and the sheets' sky shares (SkyColumn.CumuliformAmount, StratiformAmount; their sum is the Coverage map), base and top as shares of the troposphere, instability
            // 0 to 1, uplift 0 to 1.4; all continuous in the UT, so the painters' slew limit applies as to coverage.
            internal float[] ConvectiveAmount, StratiformAmount, ConvectiveBase, ConvectiveTop, Instability, Uplift;
            // The level humidities, the descent, the cells' reach, the low stratiform layer's share and the stable layer's height share (map kinds 16 to 22), made with the maps above.
            internal float[] HumidityLow, HumidityMid, HumidityHigh, Descent, CellReach, LowStratiformAmount, StableShare;
            // Item 1a: the levels' cloud fractions (map kinds 43 to 45), made with the maps above.
            internal float[] LevelLow, LevelMid, LevelHigh;
            // Item 1b: the sheets' kinds (map kinds 46, 47).
            internal float[] MidSheetKind, HighSheetKind;
            // Item 9 step 4.2 (not map kinds of IWeatherField; GeneratorField.GetTowerMaps): the systems' towers as each one's area share of a texel (TowerPainter), the
            // largest life stage of the towers in a texel, and the weight of the systems at a texel (0 outside their reach, 1 inside: where their towers replace the
            // cells' tall share).
            internal float[] TowerShare, TowerStage, SystemWeight;
            // Item 9 step 4.2b: the systems' shields, the soft union of their children's carried anvil discs (ShieldPainter)
            internal float[] ShieldShare;

            internal bool HasSky
            {
                get { return ConvectiveAmount != null; }
            }

            internal void EnsureSky()
            {
                if (HasSky) return;
                ConvectiveBase = new float[Width * Height];
                ConvectiveTop = new float[Width * Height];
                Instability = new float[Width * Height];
                Uplift = new float[Width * Height];
                StratiformAmount = new float[Width * Height];
                HumidityLow = new float[Width * Height];
                HumidityMid = new float[Width * Height];
                HumidityHigh = new float[Width * Height];
                Descent = new float[Width * Height];
                CellReach = new float[Width * Height];
                LowStratiformAmount = new float[Width * Height];
                StableShare = new float[Width * Height];
                LevelLow = new float[Width * Height];
                LevelMid = new float[Width * Height];
                LevelHigh = new float[Width * Height];
                MidSheetKind = new float[Width * Height];
                HighSheetKind = new float[Width * Height];
                TowerShare = new float[Width * Height];
                TowerStage = new float[Width * Height];
                SystemWeight = new float[Width * Height];
                ShieldShare = new float[Width * Height];
                ConvectiveAmount = new float[Width * Height];
            }

            // N1 (the flow field): the maps of the kinds FlowLowEast to ShearNorth, in the order of the kinds; null until a reader asked for one of them (IsFlowKind).
            internal float[][] Flow;

            internal bool HasFlow
            {
                get { return Flow != null; }
            }

            internal void EnsureFlow()
            {
                if (HasFlow) return;
                Flow = new float[FlowKinds][];
                for (int k = 0; k < FlowKinds; k++) Flow[k] = new float[Width * Height];
            }

            internal float[] FlowOf(WeatherMapKind kind)
            {
                return Flow == null ? null : Flow[(int)kind - (int)WeatherMapKind.FlowLowEast];
            }
        }

        // N1: the number of the flow field's kinds (FlowLowEast to ShearNorth).
        internal const int FlowKinds = WeatherMapKind.ShearNorth - WeatherMapKind.FlowLowEast + 1;

        internal static bool IsFlowKind(WeatherMapKind kind)
        {
            return kind >= WeatherMapKind.FlowLowEast && kind <= WeatherMapKind.ShearNorth;
        }

        // The kinds of the new sky's maps (made only once one of them was asked for).
        internal static bool IsSkyKind(WeatherMapKind kind)
        {
            return kind == WeatherMapKind.ConvectiveAmount || kind == WeatherMapKind.StratiformAmount || kind == WeatherMapKind.ConvectiveBase || kind == WeatherMapKind.ConvectiveTop
                || kind == WeatherMapKind.Instability || kind == WeatherMapKind.Uplift || kind == WeatherMapKind.HumidityLow || kind == WeatherMapKind.HumidityMid
                || kind == WeatherMapKind.HumidityHigh || kind == WeatherMapKind.Descent || kind == WeatherMapKind.CellReach || kind == WeatherMapKind.LowStratiformAmount
                || kind == WeatherMapKind.StableShare || kind == WeatherMapKind.LevelLow || kind == WeatherMapKind.LevelMid || kind == WeatherMapKind.LevelHigh
                || kind == WeatherMapKind.MidSheetKind || kind == WeatherMapKind.HighSheetKind;
        }

        internal sealed class Cover2D
        {
            internal double Ut;
            internal long Version;
            internal readonly float[] Snow = new float[CoverWidth * CoverHeight];
            internal readonly float[] IceFraction = new float[CoverWidth * CoverHeight];
            internal readonly float[] IceThickness = new float[CoverWidth * CoverHeight];
        }

        // The coverage map of one cloud layer at a height (package E43, layerWindSteering MapsOnly): the layer lookup of the core (SubGrid.LayerMap), made on the
        // worker like the weather maps, at most every LayerIntervalMs of real time (the layer map moves with the wind of its height, 20 m/s is 20 m a second against
        // texels of 78 km). Layers are keyed by their height in LayerStepM steps; a layer not asked for for IdleMs is dropped.
        internal const int LayerIntervalMs = 1000;
        internal const double LayerStepM = 250.0;

        private sealed class LayerSnap
        {
            internal float[] Current, Spare = new float[Width * Height];
            internal double Ut, HeightM, WantedUt = double.NaN;
            internal long Version, LastAskedMs, LastRenderMs = long.MinValue / 2;
            internal LayerOptions Options;
        }

        // The list of the living convective cells of a body (package CELLS, WeatherGenerator.Cells): made on the worker like the layer maps, at most every CellIntervalMs of real time, for the
        // time it was asked about; two lists per body, so a read copies a finished one. A body nobody asks for any more drops it.
        internal const int CellIntervalMs = 1000;

        private sealed class CellSnap
        {
            internal List<ConvectiveCell> Current, Spare = new List<ConvectiveCell>(2048);
            internal double Ut, WantedUt = double.NaN;
            internal long Version, LastAskedMs, LastRenderMs = long.MinValue / 2;
        }

        private sealed class Body
        {
            internal readonly object Lock = new object();
            // Held for the whole render of the cell list of the body.
            internal readonly object CellRender = new object();
            internal CellSnap Cells;
            // Held for the whole render of a layer map of the body.
            internal readonly object LayerRender = new object();
            internal readonly Dictionary<int, LayerSnap> Layers = new Dictionary<int, LayerSnap>();
            // Held for the whole render of the weather maps / the surface maps of the body (see RenderNow).
            internal readonly object WeatherRender = new object(), CoverRender = new object();
            internal Weather2D Current, Spare = new Weather2D();
            internal Cover2D CoverCurrent, CoverSpare = new Cover2D();
            internal double WantedUt = double.NaN;
            internal bool WantsCover;
            // Set by the first read of a map of the new sky; from then on the weather render fills those maps too.
            internal bool WantsSky;
            // N1: set by the first read of a flow map; from then on the weather render fills the flow maps too.
            internal bool WantsFlow;
            internal long LastAskedMs, LastWeatherMs = long.MinValue / 2, LastCoverMs = long.MinValue / 2;
            internal SurfaceSite[] Sites;
            internal bool[] SiteSea;
            internal float[] SurfaceMap;
        }

        // The terrain height that counts as high ground, for a troposphere of the calibration depth (BodyDerived.CalibrationTropopauseM); it scales with the body's (HeightScale): a mountain
        // matters to the weather by how much of the troposphere it fills.
        internal const double HighGroundReferenceM = 3000.0;

        // The Surface map (WeatherMapKind.Surface) of a body from its height grid: 0 over sea, 0.5 on lowland, 1 where the terrain stands highGroundM or more above the sea; the coast is the
        // ocean fraction's blend. The grid does not change over time, so the map is made once.
        internal static float[] BuildSurfaceMap(HeightGrid grid, double highGroundM = HighGroundReferenceM)
        {
            var map = new float[Width * Height];
            if (grid == null)
            {
                for (int k = 0; k < map.Length; k++) map[k] = 0.5f;
                return map;
            }
            for (int j = 0; j < Height; j++)
            {
                double lat = (90.0 - (j + 0.5) * 180.0 / Height) * (Math.PI / 180.0);
                for (int i = 0; i < Width; i++)
                {
                    double lon = (-180.0 + (i + 0.5) * 360.0 / Width) * (Math.PI / 180.0);
                    double land = 1.0 - grid.OceanAt(lat, lon);
                    double relief = Math.Min(1.0, Math.Max(0.0, grid.TerrainAt(lat, lon) / highGroundM));
                    map[j * Width + i] = (float)(land * (0.5 + 0.5 * relief));
                }
            }
            return map;
        }

        private readonly GeneratorField field;
        private readonly GeneratorSurface surface;
        private readonly object gate = new object();
        private readonly Dictionary<int, Body> bodies = new Dictionary<int, Body>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        // (0: the first line a minute after the maps' start; the tests, shorter, write none)
        private long lastRoundLogMs, lastLayerLogMs;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private Thread worker;
        private volatile bool stop;

        // True: a read renders inline when it has no snapshot (tests and probes; never on the game's main thread).
        internal bool Synchronous;

        internal GeneratorMaps(GeneratorField field, GeneratorSurface surface)
        {
            this.field = field;
            this.surface = surface;
        }

        // ---- the reader ---------------------------------------------------------------------------------------------------

        internal bool Get(int bodyIndex, WeatherMapKind kind, double ut, WeatherMap target)
        {
            if (target == null) return false;
            GeneratorState state = field.StateOf(bodyIndex);
            if (state == null || state.Broken || double.IsNaN(ut) || double.IsInfinity(ut)) return false;
            bool surfaceMap = kind == WeatherMapKind.SnowCover || kind == WeatherMapKind.IceFraction || kind == WeatherMapKind.IceThickness;
            bool sky = IsSkyKind(kind), flow = IsFlowKind(kind);
            Body b = BodyOf(bodyIndex);
            if (kind == WeatherMapKind.Surface)
            {
                lock (b.Lock)
                {
                    if (b.SurfaceMap == null) b.SurfaceMap = BuildSurfaceMap(state.Generator.Grid, HighGroundReferenceM * state.Generator.D.HeightScale);
                    Hand(target, kind, bodyIndex, ut, 0, Width, Height, b.SurfaceMap);
                    return true;
                }
            }
            lock (b.Lock)
            {
                b.WantedUt = ut;
                b.LastAskedMs = clock.ElapsedMilliseconds;
                if (surfaceMap) b.WantsCover = true;
                if (sky) b.WantsSky = true;
                if (flow) b.WantsFlow = true;
            }
            wake.Set();
            if (Synchronous && (surfaceMap ? b.CoverCurrent == null : (b.Current == null || (sky && !b.Current.HasSky) || (flow && !b.Current.HasFlow))))
            {
                if (surfaceMap) RenderCoverNow(bodyIndex, ut);
                else RenderNow(bodyIndex, ut);
            }
            lock (b.Lock)
            {
                if (surfaceMap)
                {
                    Cover2D c = b.CoverCurrent;
                    if (c == null) return false;
                    float[] source = kind == WeatherMapKind.SnowCover ? c.Snow : kind == WeatherMapKind.IceFraction ? c.IceFraction : c.IceThickness;
                    Hand(target, kind, bodyIndex, c.Ut, c.Version, CoverWidth, CoverHeight, source);
                    return true;
                }
                Weather2D w = b.Current;
                if (w == null) return false;
                float[] values;
                switch (kind)
                {
                    case WeatherMapKind.Coverage: values = w.Coverage; break;
                    case WeatherMapKind.Type: values = w.Type; break;
                    case WeatherMapKind.Precipitation: values = w.Precipitation; break;
                    case WeatherMapKind.Humidity: values = w.Humidity; break;
                    case WeatherMapKind.SurfaceTemperature: values = w.SurfaceTemperature; break;
                    case WeatherMapKind.WindSpeed: values = w.WindSpeed; break;
                    case WeatherMapKind.FogWeight: values = w.FogWeight; break;
                    case WeatherMapKind.ConvectiveAmount: values = w.ConvectiveAmount; break;
                    case WeatherMapKind.StratiformAmount: values = w.StratiformAmount; break;
                    case WeatherMapKind.ConvectiveBase: values = w.ConvectiveBase; break;
                    case WeatherMapKind.ConvectiveTop: values = w.ConvectiveTop; break;
                    case WeatherMapKind.Instability: values = w.Instability; break;
                    case WeatherMapKind.Uplift: values = w.Uplift; break;
                    case WeatherMapKind.HumidityLow: values = w.HumidityLow; break;
                    case WeatherMapKind.HumidityMid: values = w.HumidityMid; break;
                    case WeatherMapKind.HumidityHigh: values = w.HumidityHigh; break;
                    case WeatherMapKind.Descent: values = w.Descent; break;
                    case WeatherMapKind.CellReach: values = w.CellReach; break;
                    case WeatherMapKind.LowStratiformAmount: values = w.LowStratiformAmount; break;
                    case WeatherMapKind.StableShare: values = w.StableShare; break;
                    case WeatherMapKind.LevelLow: values = w.LevelLow; break;
                    case WeatherMapKind.LevelMid: values = w.LevelMid; break;
                    case WeatherMapKind.LevelHigh: values = w.LevelHigh; break;
                    case WeatherMapKind.MidSheetKind: values = w.MidSheetKind; break;
                    case WeatherMapKind.HighSheetKind: values = w.HighSheetKind; break;
                    default:
                        if (!flow) return false;
                        values = w.FlowOf(kind);
                        break;
                }
                // a map of the new sky before the first render that makes it
                if (values == null) return false;
                Hand(target, kind, bodyIndex, w.Ut, w.Version, Width, Height, values);
                return true;
            }
        }

        // The coverage map of the cloud layer at a height (E43): the last finished render of the layer, asked for the time given. The switches of the layered
        // clouds are read here, on the caller's thread, and travel with the request. False until the first render of the layer is there.
        // Item 9 step 4.2: the towers' area share, their stage and the systems' weight of the last sky round (the round the weather maps of `ut` come from; asks for the sky
        // maps like a sky kind). False until a sky round was made.
        internal bool GetTowerMaps(int bodyIndex, double ut, WeatherMap share, WeatherMap stage, WeatherMap weight, WeatherMap shield = null)
        {
            if (share == null || stage == null || weight == null) return false;
            GeneratorState state = field.StateOf(bodyIndex);
            if (state == null || state.Broken || double.IsNaN(ut) || double.IsInfinity(ut)) return false;
            Body b = BodyOf(bodyIndex);
            lock (b.Lock)
            {
                b.WantedUt = ut;
                b.LastAskedMs = clock.ElapsedMilliseconds;
                b.WantsSky = true;
            }
            wake.Set();
            lock (b.Lock)
            {
                Weather2D w = b.Current;
                if (w == null || !w.HasSky) return false;
                Hand(share, WeatherMapKind.Coverage, bodyIndex, w.Ut, w.Version, Width, Height, w.TowerShare);
                Hand(stage, WeatherMapKind.Coverage, bodyIndex, w.Ut, w.Version, Width, Height, w.TowerStage);
                Hand(weight, WeatherMapKind.Coverage, bodyIndex, w.Ut, w.Version, Width, Height, w.SystemWeight);
                if (shield != null) Hand(shield, WeatherMapKind.Coverage, bodyIndex, w.Ut, w.Version, Width, Height, w.ShieldShare);
                return true;
            }
        }

        internal bool GetLayer(int bodyIndex, double ut, double heightM, WeatherMap target)
        {
            if (target == null || double.IsNaN(heightM) || double.IsInfinity(heightM) || double.IsNaN(ut) || double.IsInfinity(ut)) return false;
            GeneratorState state = field.StateOf(bodyIndex);
            if (state == null || state.Broken) return false;
            int key = (int)Math.Round(Math.Max(0.0, heightM) / LayerStepM);
            LayerOptions options = LayerWindOptions.Layers();
            Body b = BodyOf(bodyIndex);
            lock (b.Lock)
            {
                LayerSnap snap;
                if (!b.Layers.TryGetValue(key, out snap))
                {
                    snap = new LayerSnap();
                    b.Layers[key] = snap;
                }
                snap.WantedUt = ut;
                snap.HeightM = key * LayerStepM;
                snap.Options = options;
                snap.LastAskedMs = clock.ElapsedMilliseconds;
            }
            wake.Set();
            if (Synchronous)
            {
                bool missing;
                lock (b.Lock)
                {
                    missing = b.Layers[key].Current == null;
                }
                if (missing) RenderLayerNow(bodyIndex, key);
            }
            lock (b.Lock)
            {
                LayerSnap snap = b.Layers[key];
                if (snap.Current == null) return false;
                Hand(target, WeatherMapKind.Coverage, bodyIndex, snap.Ut, snap.Version, Width, Height, snap.Current);
                return true;
            }
        }

        // Renders the layer map of a key for the time it was asked about and publishes it. True where a snapshot was made.
        internal bool RenderLayerNow(int bodyIndex, int key)
        {
            GeneratorState s = field.StateOf(bodyIndex);
            if (s == null || s.Broken) return false;
            Body b = BodyOf(bodyIndex);
            lock (b.LayerRender)
            {
                LayerSnap snap;
                float[] target;
                double ut, height;
                LayerOptions options;
                lock (b.Lock)
                {
                    if (!b.Layers.TryGetValue(key, out snap)) return false;
                    target = snap.Spare;
                    ut = snap.WantedUt;
                    height = snap.HeightM;
                    options = snap.Options;
                }
                if (double.IsNaN(ut) || options == null) return false;
                long t0 = clock.ElapsedMilliseconds;
                SubGrid.LayerMap(s.Generator, ut, Width, Height, height, options, target);
                // (12-01: the layer rounds' time in the game, once a minute: the first gate start's maps did not settle within the probe's 20 s)
                if (clock.ElapsedMilliseconds - lastLayerLogMs >= 60000)
                {
                    lastLayerLogMs = clock.ElapsedMilliseconds;
                    field.Say("generator maps: a layer map of body " + bodyIndex + " at " + height.ToString("0") + " m took " + (clock.ElapsedMilliseconds - t0) + " ms");
                }
                for (int i = 0; i < target.Length; i++)
                {
                    if (float.IsNaN(target[i]) || float.IsInfinity(target[i]))
                    {
                        // (12-01: the three trips of the worker said nothing; a gate start lost its weather maps without a line)
                        if (s.Trip()) field.Say("generator maps: a layer map of body " + bodyIndex + " at " + height.ToString("0") + " m, UT " + ut.ToString("0") + ", met a value that is not finite at texel " + i + " (" + target[i] + "); the body is frozen to its climatology");
                        return false;
                    }
                }
                lock (b.Lock)
                {
                    snap.Spare = snap.Current ?? new float[Width * Height];
                    snap.Current = target;
                    snap.Ut = ut;
                    snap.Version = field.Version;
                    snap.LastRenderMs = clock.ElapsedMilliseconds;
                }
                return true;
            }
        }

        // The living convective cells of a body: the last finished list, asked for the time given (the snapshot's own time in snapshotUt). Their rain levels are on the body's bands. False until
        // the first list is there (or the body has no generator, or cells are off: then true and an empty list).
        internal bool GetCells(int bodyIndex, double ut, List<ConvectiveCell> target, out double snapshotUt)
        {
            snapshotUt = double.NaN;
            if (target == null || double.IsNaN(ut) || double.IsInfinity(ut)) return false;
            GeneratorState state = field.StateOf(bodyIndex);
            if (state == null || state.Broken) return false;
            Body b = BodyOf(bodyIndex);
            lock (b.Lock)
            {
                if (b.Cells == null) b.Cells = new CellSnap();
                b.Cells.WantedUt = ut;
                b.Cells.LastAskedMs = clock.ElapsedMilliseconds;
            }
            wake.Set();
            if (Synchronous)
            {
                bool missing;
                lock (b.Lock)
                {
                    missing = b.Cells.Current == null;
                }
                if (missing) RenderCellsNow(bodyIndex);
            }
            lock (b.Lock)
            {
                CellSnap snap = b.Cells;
                if (snap.Current == null) return false;
                target.Clear();
                target.AddRange(snap.Current);
                snapshotUt = snap.Ut;
                return true;
            }
        }

        // Renders the cell list of a body for the time it was asked about and publishes it. True where a list was made.
        internal bool RenderCellsNow(int bodyIndex)
        {
            GeneratorState s = field.StateOf(bodyIndex);
            if (s == null || s.Broken) return false;
            Body b = BodyOf(bodyIndex);
            lock (b.CellRender)
            {
                CellSnap snap;
                List<ConvectiveCell> target;
                double ut;
                lock (b.Lock)
                {
                    snap = b.Cells;
                    if (snap == null) return false;
                    target = snap.Spare;
                    ut = snap.WantedUt;
                }
                if (double.IsNaN(ut)) return false;
                target.Clear();
                s.Generator.Cells(ut, target);
                float[] bands = s.Bands;
                for (int i = 0; i < target.Count; i++)
                {
                    ConvectiveCell c = target[i];
                    if (double.IsNaN(c.Strength) || double.IsInfinity(c.Strength) || double.IsNaN(c.LatRad) || double.IsNaN(c.LonRad))
                    {
                        if (s.Trip()) field.Say("generator maps: the cell list of body " + bodyIndex + " at UT " + ut.ToString("0") + " met a value that is not finite (cell " + i + "); the body is frozen to its climatology");
                        return false;
                    }
                    c.RainLevel = PrecipScale.LevelFromRate((float)c.RainMmH, bands);
                    target[i] = c;
                }
                lock (b.Lock)
                {
                    snap.Spare = snap.Current ?? new List<ConvectiveCell>(2048);
                    snap.Current = target;
                    snap.Ut = ut;
                    snap.Version = field.Version;
                    snap.LastRenderMs = clock.ElapsedMilliseconds;
                }
                return true;
            }
        }

        private static void Hand(WeatherMap target, WeatherMapKind kind, int bodyIndex, double ut, long version, int width, int height, float[] values)
        {
            target.Resize(width, height);
            Array.Copy(values, target.Values, values.Length);
            target.Kind = kind;
            target.BodyIndex = bodyIndex;
            target.Ut = ut;
            target.Version = version;
            target.Readiness = FieldReadiness.Ready;
            target.Approximate = false;
        }

        // Forgets the snapshots and sites of a body (its definition changed).
        internal void Forget(int bodyIndex)
        {
            lock (gate)
            {
                bodies.Remove(bodyIndex);
            }
        }

        private Body BodyOf(int bodyIndex)
        {
            lock (gate)
            {
                Body b;
                if (!bodies.TryGetValue(bodyIndex, out b))
                {
                    b = new Body();
                    bodies[bodyIndex] = b;
                }
                return b;
            }
        }

        // ---- the worker ---------------------------------------------------------------------------------------------------

        internal void Start()
        {
            if (worker != null) return;
            stop = false;
            worker = new Thread(Run) { IsBackground = true, Name = "ReDefinition generator maps", Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }

        internal void Stop()
        {
            stop = true;
            wake.Set();
            Thread t = worker;
            worker = null;
            if (t != null) t.Join(2000);
        }

        private void Run()
        {
            while (!stop)
            {
                wake.WaitOne(100);
                if (stop) return;
                try
                {
                    Pass();
                }
                catch (Exception e)
                {
                    AtmospheresLog.Warn("generator", "the map worker failed (" + e.GetType().Name + ": " + e.Message + "); it goes on");
                    Thread.Sleep(1000);
                }
            }
        }

        // One look at every body that was asked about: renders what is due.
        internal void Pass()
        {
            int[] indices;
            lock (gate)
            {
                indices = new int[bodies.Count];
                bodies.Keys.CopyTo(indices, 0);
            }
            foreach (int index in indices)
            {
                Body b;
                double ut;
                bool cover, sky, flow;
                long now = clock.ElapsedMilliseconds;
                lock (gate)
                {
                    if (!bodies.TryGetValue(index, out b)) continue;
                }
                lock (b.Lock)
                {
                    ut = b.WantedUt;
                    cover = b.WantsCover;
                    sky = b.WantsSky;
                    flow = b.WantsFlow;
                    if (double.IsNaN(ut) || now - b.LastAskedMs > IdleMs) continue;
                }
                bool weatherDue = now - b.LastWeatherMs >= MinIntervalMs && (b.Current == null || b.Current.Ut != ut || (sky && !b.Current.HasSky) || (flow && !b.Current.HasFlow));
                if (weatherDue) RenderNow(index, ut);
                bool coverDue = cover && (b.CoverCurrent == null || now - b.LastCoverMs >= CoverIntervalMs || Math.Abs(ut - b.CoverCurrent.Ut) > CoverJumpS);
                if (coverDue) RenderCoverNow(index, ut);
                RenderDueLayers(index, b);
                RenderDueCells(index, b);
            }
        }

        // The cell list of a body that was asked about and is due; a list nobody asks for any more is dropped.
        private void RenderDueCells(int bodyIndex, Body b)
        {
            bool due = false;
            long now = clock.ElapsedMilliseconds;
            lock (b.Lock)
            {
                CellSnap snap = b.Cells;
                if (snap == null) return;
                if (now - snap.LastAskedMs > IdleMs)
                {
                    b.Cells = null;
                    return;
                }
                due = now - snap.LastRenderMs >= CellIntervalMs && (snap.Current == null || snap.Ut != snap.WantedUt);
            }
            if (due) RenderCellsNow(bodyIndex);
        }

        // The layer maps (E43) of a body that were asked about and are due; a layer nobody asks for any more is dropped.
        private void RenderDueLayers(int bodyIndex, Body b)
        {
            List<int> due = null;
            long now = clock.ElapsedMilliseconds;
            lock (b.Lock)
            {
                List<int> idle = null;
                foreach (KeyValuePair<int, LayerSnap> pair in b.Layers)
                {
                    LayerSnap snap = pair.Value;
                    if (now - snap.LastAskedMs > IdleMs)
                    {
                        if (idle == null) idle = new List<int>();
                        idle.Add(pair.Key);
                        continue;
                    }
                    if (now - snap.LastRenderMs >= LayerIntervalMs && (snap.Current == null || snap.Ut != snap.WantedUt))
                    {
                        if (due == null) due = new List<int>();
                        due.Add(pair.Key);
                    }
                }
                if (idle != null)
                {
                    foreach (int key in idle) b.Layers.Remove(key);
                }
            }
            if (due == null) return;
            foreach (int key in due) RenderLayerNow(bodyIndex, key);
        }

        // ---- the render ---------------------------------------------------------------------------------------------------

        // Renders the weather maps of a body for a time and publishes them. True where a snapshot was made.
        internal bool RenderNow(int bodyIndex, double ut)
        {
            GeneratorState s = field.StateOf(bodyIndex);
            if (s == null || s.Broken) return false;
            Body b = BodyOf(bodyIndex);
            // One render of a body's weather maps at a time: two callers (the worker and a Synchronous read) would take the same spare
            // buffer, and the second swap would leave Spare and Current as the same buffer, which a later render writes while a reader copies it.
            lock (b.WeatherRender)
            {
                Weather2D target;
                bool sky, flow;
                lock (b.Lock)
                {
                    target = b.Spare;
                    sky = b.WantsSky;
                    flow = b.WantsFlow;
                }
                lock (target)
                {
                    if (sky) target.EnsureSky();
                    if (flow) target.EnsureFlow();
                    long t0 = clock.ElapsedMilliseconds;
                    if (!RenderWeather(s, ut, target))
                    {
                        // (the field's own sink: Unity's log in the game, nothing in the tests)
                        field.Say("generator maps: a weather round of body " + bodyIndex + " at UT " + ut.ToString("0") + " met a value that is not finite; the body is frozen to its climatology");
                        return false;
                    }
                    target.Version = field.Version;
                    // the round's time in the game's runtime (B-11: 282 ms on four threads in .NET; the probe's settle wait is 20 s), once a minute
                    long took = clock.ElapsedMilliseconds - t0;
                    if (clock.ElapsedMilliseconds - lastRoundLogMs >= 60000)
                    {
                        lastRoundLogMs = clock.ElapsedMilliseconds;
                        field.Say("generator maps: a weather round of body " + bodyIndex + " took " + took + " ms on up to " + MapThreads + " threads (sky " + sky + ", flow " + flow + ")");
                    }
                }
                lock (b.Lock)
                {
                    b.Spare = b.Current ?? new Weather2D();
                    b.Current = target;
                    b.LastWeatherMs = clock.ElapsedMilliseconds;
                }
                return true;
            }
        }

        // The weather maps of a state for a time, into a snapshot. False where a value was not finite (the guard of the state tripped).
        internal static bool RenderWeather(GeneratorState s, double ut, Weather2D into)
        {
            WeatherGenerator g = s.Generator;
            float[] bands = s.Bands;
            bool sky = into.HasSky, flow = into.HasFlow;
            double lowM = 0.0, midM = 0.0, highM = 0.0;
            float[] lowE = null, lowN = null, midE = null, midN = null, highE = null, highN = null, shearE = null, shearN = null;
            if (flow)
            {
                FlowField.BandHeights(g.Body, out lowM, out midM, out highM);
                lowE = into.FlowOf(WeatherMapKind.FlowLowEast); lowN = into.FlowOf(WeatherMapKind.FlowLowNorth);
                midE = into.FlowOf(WeatherMapKind.FlowMidEast); midN = into.FlowOf(WeatherMapKind.FlowMidNorth);
                highE = into.FlowOf(WeatherMapKind.FlowHighEast); highN = into.FlowOf(WeatherMapKind.FlowHighNorth);
                shearE = into.FlowOf(WeatherMapKind.ShearEast); shearN = into.FlowOf(WeatherMapKind.ShearNorth);
            }
            // The rows in parallel (the generator is thread-safe: its scratch is per thread, the forecast worker samples it beside this one): since items 1a and
            // 1b a sample evaluates every synoptic template in reach, about 4 to 8 us, and the round of 131 072 samples took 1.2 to 1.5 s on one thread against the
            // 0.3 s gate (TheCostRowsOfTheProofInManagedCode, 12-01). At most MapThreads threads, leaving the game's own threads their cores.
            int tripped = 0;
            var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = MapThreads };
            System.Threading.Tasks.Parallel.For(0, Height, options, (j, loop) =>
            {
                if (System.Threading.Volatile.Read(ref tripped) != 0) { loop.Stop(); return; }
                if (!RenderRow(g, bands, sky, flow, lowM, midM, highM, lowE, lowN, midE, midN, highE, highN, shearE, shearN, ut, j, into))
                {
                    System.Threading.Interlocked.Exchange(ref tripped, 1);
                    loop.Stop();
                }
            });
            if (tripped != 0)
            {
                s.Trip();
                return false;
            }
            if (flow)
            {
                double a = g.Body.RadiusM;
                FlowField.Derive(lowE, lowN, Width, Height, a, into.FlowOf(WeatherMapKind.VorticityLow), into.FlowOf(WeatherMapKind.DivergenceLow),
                    into.FlowOf(WeatherMapKind.DeformationLow), into.FlowOf(WeatherMapKind.DeformationAxisLow));
                FlowField.Derive(midE, midN, Width, Height, a, into.FlowOf(WeatherMapKind.VorticityMid), into.FlowOf(WeatherMapKind.DivergenceMid),
                    into.FlowOf(WeatherMapKind.DeformationMid), into.FlowOf(WeatherMapKind.DeformationAxisMid));
                FlowField.Derive(highE, highN, Width, Height, a, into.FlowOf(WeatherMapKind.VorticityHigh), into.FlowOf(WeatherMapKind.DivergenceHigh),
                    into.FlowOf(WeatherMapKind.DeformationHigh), into.FlowOf(WeatherMapKind.DeformationAxisHigh));
            }
            if (sky)
            {
                // item 9 step 4.2: the systems' towers as area shares (TowerPainter; about 240 towers on Kerbin, a few ms on this thread)
                var towers = new List<ConvectiveTower>(256);
                g.Towers(ut, towers, new List<ConvectiveSystem>(64));
                TowerPainter.Paint(towers, g.Body.RadiusM, Width, Height, into.TowerShare, into.TowerStage);
                // item 9 step 4.2b: their shields (about 900 discs on Kerbin, alive and debris; 18 ms with the discs on the test machine)
                var discs = new List<AnvilDisc>(1024);
                g.AnvilDiscs(ut, discs, new List<ConvectiveSystem>(64));
                ShieldPainter.Paint(discs, g.Body.RadiusM, Width, Height, into.ShieldShare);
            }
            into.Ut = ut;
            return true;
        }

        // Item 9 step 4.2: the systems' middle-level ascent over which their weight rises from 0 to 1 (a system's core ascent is 1.3 x 0.75 to 1.25 x its envelope)
        internal const double SystemWeightLo = 0.05, SystemWeightHi = 0.4;

        // The threads of a map round (see RenderWeather): the processors less two, at least one, at most four.
        private static readonly int MapThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 2));

        // One row of RenderWeather; false where a sample is not finite (the caller trips the body).
        private static bool RenderRow(WeatherGenerator g, float[] bands, bool sky, bool flow, double lowM, double midM, double highM, float[] lowE, float[] lowN,
            float[] midE, float[] midN, float[] highE, float[] highN, float[] shearE, float[] shearN, double ut, int j, Weather2D into)
        {
            Weather w;
            SkyColumn column;
            {
                double lat = (90.0 - (j + 0.5) * 180.0 / Height) * (Math.PI / 180.0);
                for (int i = 0; i < Width; i++)
                {
                    double lon = (-180.0 + (i + 0.5) * 360.0 / Width) * (Math.PI / 180.0);
                    g.Sample(lat, lon, 0.0, ut, out w, sky);
                    if (!GeneratorState.Finite(ref w)) return false;
                    int k = j * Width + i;
                    float level = PrecipScale.LevelFromRate((float)w.PrecipMmH, bands);
                    into.Coverage[k] = (float)w.Coverage;
                    into.Precipitation[k] = level;
                    into.Type[k] = (float)(int)PrecipScale.BandOf(level, (float)w.WindSpeed);
                    into.Humidity[k] = (float)w.Humidity;
                    into.SurfaceTemperature[k] = (float)w.SurfaceTempK;
                    into.WindSpeed[k] = (float)w.WindSpeed;
                    into.FogWeight[k] = (float)Math.Max(w.FogDawn01, w.RainSheet01);
                    if (flow)
                    {
                        double e0, n0, e1, n1, e2, n2;
                        g.WindAt(ref w, lowM, out e0, out n0);
                        g.WindAt(ref w, midM, out e1, out n1);
                        g.WindAt(ref w, highM, out e2, out n2);
                        if (!IsFinite(e0) || !IsFinite(n0) || !IsFinite(e1) || !IsFinite(n1) || !IsFinite(e2) || !IsFinite(n2)) return false;
                        lowE[k] = (float)e0; lowN[k] = (float)n0;
                        midE[k] = (float)e1; midN[k] = (float)n1;
                        highE[k] = (float)e2; highN[k] = (float)n2;
                        shearE[k] = (float)(e2 - e0); shearN[k] = (float)(n2 - n0);
                    }
                    if (!sky) continue;
                    SkyColumn.Derive(g.Body, ref w, out column);
                    if (!IsFinite(column.CumuliformAmount) || !IsFinite(column.StratiformAmount) || !IsFinite(column.BaseShare) || !IsFinite(column.TopShare) || !IsFinite(column.RhLow)
                        || !IsFinite(column.RhMid) || !IsFinite(column.RhHigh) || !IsFinite(column.LowStratiformAmount) || !IsFinite(column.StableShare)) return false;
                    into.ConvectiveAmount[k] = (float)column.CumuliformAmount;
                    into.StratiformAmount[k] = (float)column.StratiformAmount;
                    into.ConvectiveBase[k] = (float)column.BaseShare;
                    into.ConvectiveTop[k] = (float)column.TopShare;
                    into.Instability[k] = (float)w.Instability;
                    into.Uplift[k] = (float)w.Uplift;
                    into.HumidityLow[k] = (float)column.RhLow;
                    into.HumidityMid[k] = (float)column.RhMid;
                    into.HumidityHigh[k] = (float)column.RhHigh;
                    into.Descent[k] = (float)w.Descent01;
                    into.CellReach[k] = (float)w.CellReach01;
                    into.LowStratiformAmount[k] = (float)column.LowStratiformAmount;
                    into.StableShare[k] = (float)column.StableShare;
                    // item 9 step 4.2: the systems' weight by their middle level's ascent (the core and the trailing region, where the towers stand: three outflow
                    // steps reach about one radius, where the middle level holds half the core's ascent)
                    double sysL, sysM, sysH;
                    g.SystemAscent(lat, lon, ut, out sysL, out sysM, out sysH);
                    into.SystemWeight[k] = (float)DMath.SmoothStep(SystemWeightLo, SystemWeightHi, sysM);
                    into.LevelLow[k] = (float)column.LevelLow;
                    into.LevelMid[k] = (float)column.LevelMid;
                    into.LevelHigh[k] = (float)column.LevelHigh;
                    into.MidSheetKind[k] = (float)column.MidSheetKind;
                    into.HighSheetKind[k] = (float)column.HighSheetKind;
                }
            }
            return true;
        }

        // Renders the surface maps of a body for a time and publishes them.
        internal bool RenderCoverNow(int bodyIndex, double ut)
        {
            GeneratorState s = field.StateOf(bodyIndex);
            if (s == null || s.Broken) return false;
            Body b = BodyOf(bodyIndex);
            // Serialised per body like RenderNow (the site arrays of the body are built in the first render as well).
            lock (b.CoverRender)
            {
                Cover2D target;
                lock (b.Lock)
                {
                    target = b.CoverSpare;
                }
                lock (target)
                {
                    if (!RenderCover(b, s, ut, target)) return false;
                    target.Version = field.Version;
                }
                lock (b.Lock)
                {
                    b.CoverSpare = b.CoverCurrent ?? new Cover2D();
                    b.CoverCurrent = target;
                    b.LastCoverMs = clock.ElapsedMilliseconds;
                }
                return true;
            }
        }

        private bool RenderCover(Body b, GeneratorState s, double ut, Cover2D into)
        {
            if (b.Sites == null)
            {
                var sites = new SurfaceSite[SiteWidth * SiteHeight];
                var sea = new bool[sites.Length];
                for (int j = 0; j < SiteHeight; j++)
                {
                    double lat = (90.0 - (j + 0.5) * 180.0 / SiteHeight) * (Math.PI / 180.0);
                    for (int i = 0; i < SiteWidth; i++)
                    {
                        double lon = (-180.0 + (i + 0.5) * 360.0 / SiteWidth) * (Math.PI / 180.0);
                        sites[j * SiteWidth + i] = new SurfaceSite(s.Generator, lat, lon);
                        sea[j * SiteWidth + i] = sites[j * SiteWidth + i].IsSea;
                    }
                }
                b.Sites = sites;
                b.SiteSea = sea;
            }
            var snow = new float[b.Sites.Length];
            var iceFraction = new float[b.Sites.Length];
            var iceThickness = new float[b.Sites.Length];
            bool dusty = s.Parameters.Dusty;
            for (int k = 0; k < b.Sites.Length; k++)
            {
                SurfaceState st = b.Sites[k].Evaluate(ut);
                if (!(IsFinite(st.SnowDepthM) && IsFinite(st.IceThicknessM) && IsFinite(st.IceFraction) && IsFinite(st.DustDepositMm)))
                {
                    if (s.Trip()) field.Say("generator maps: the surface cover of " + s.Name + " at UT " + ut.ToString("0") + " met a value that is not finite (site " + k + "); the body is frozen to its climatology");
                    return false;
                }
                snow[k] = (float)(dusty ? st.DustDepositMm * 0.001 : st.SnowDepthM);
                iceFraction[k] = (float)st.IceFraction;
                iceThickness[k] = (float)st.IceThicknessM;
            }
            HeightGrid grid = s.Generator.Grid;
            for (int j = 0; j < CoverHeight; j++)
            {
                double latDeg = 90.0 - (j + 0.5) * 180.0 / CoverHeight;
                double fy = (90.0 - latDeg) / 180.0 * SiteHeight - 0.5;
                for (int i = 0; i < CoverWidth; i++)
                {
                    double lonDeg = -180.0 + (i + 0.5) * 360.0 / CoverWidth;
                    bool texelSea = grid.OceanAt(latDeg * (Math.PI / 180.0), lonDeg * (Math.PI / 180.0)) >= 0.5;
                    double fx = (lonDeg + 180.0) / 360.0 * SiteWidth - 0.5;
                    Upsample(b, snow, iceFraction, iceThickness, fx, fy, texelSea, into, j * CoverWidth + i);
                }
            }
            into.Ut = ut;
            return true;
        }

        // The value of a texel interpolated from the four surrounding sites of the same kind (land for snow, sea for ice), 0 where there is none.
        private static void Upsample(Body b, float[] snow, float[] iceFraction, float[] iceThickness, double fx, double fy, bool texelSea, Cover2D into, int at)
        {
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            double tx = fx - x0, ty = fy - y0;
            double sumW = 0.0, vSnow = 0.0, vFrac = 0.0, vThick = 0.0;
            for (int dy = 0; dy < 2; dy++)
            {
                int y = Math.Max(0, Math.Min(SiteHeight - 1, y0 + dy));
                double wy = dy == 0 ? 1.0 - ty : ty;
                for (int dx = 0; dx < 2; dx++)
                {
                    int x = ((x0 + dx) % SiteWidth + SiteWidth) % SiteWidth;
                    int k = y * SiteWidth + x;
                    if (b.SiteSea[k] != texelSea) continue;
                    double w = wy * (dx == 0 ? 1.0 - tx : tx);
                    sumW += w;
                    vSnow += w * snow[k];
                    vFrac += w * iceFraction[k];
                    vThick += w * iceThickness[k];
                }
            }
            if (sumW <= 0.0)
            {
                into.Snow[at] = 0f;
                into.IceFraction[at] = 0f;
                into.IceThickness[at] = 0f;
                return;
            }
            into.Snow[at] = texelSea ? 0f : (float)(vSnow / sumW);
            into.IceFraction[at] = texelSea ? (float)(vFrac / sumW) : 0f;
            into.IceThickness[at] = texelSea ? (float)(vThick / sumW) : 0f;
        }

        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }
    }
}
