using System;
using System.IO;
using System.Threading;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P07 THE GAME-SIDE S0 FIELD HOST (branch atmo/s0 only; S0-PLAN section 3 BRANCH: nothing of S0 reaches main or a shipped build).
    // OFF BY DEFAULT: only the test DLL switches it (S0HostSwitch, P08's S0Probe later); off, it records nothing and attaches nothing, so
    // the game's frame is unchanged (screen difference 0). Switched on in flight over the home body it:
    //   1. asks the game's thermal code for the daily-mean sea-level temperature per latitude (ThermalProbe.Session with
    //      SurfaceTemperatureFill.DailyMeanLayout, a few ms per frame on the main thread) -> SurfaceTemperatureProfile (P01);
    //   1b. waits for the home body's terrain raster (S0 P11, TerrainRasterModule; D10 gate: no weather before it exists);
    //   2. on a WORKER THREAD (no stall of the main thread, R38): the home body's scale sheet (product variant), P03's painted stub I1
    //      ("stub") at StubPlace, the weather definition hash (WeatherDefinitionPart with the home raster's hash), the product field
    //      with its threshold tables and the dome ceiling bake from the disk cache keyed by that hash (FieldTables; a miss calibrates, ~255 s, and writes the
    //      cache), the STBN;
    //   3. on the main thread: the bundle's shaders through the game's loader (AtmosphereShaders) and the bind (FieldHostRenderer);
    //   4. per frame, in Camera 00's pre-cull (after KSP moved the camera): the world pose -> FieldHostFrame (body frame in double, shell
    //      constants, previous camera, slice / slot / jitter), the game's UT -> the field's reduced phases (_FsAdv; no UT on the GPU), the
    //      game's sun direction -> the place's frame (I9 stand-in), and the renderer's command buffer at the census event.
    // Lines "S0 field host: ..." in KSP.log say which step it is in and why it draws nothing.
    [AtmospheresModule(960)]
    internal sealed class S0FieldHost : IAtmospheresModule
    {
        private static volatile bool enabled;

        // The test DLL's switch (S0HostSwitch; P08's S0Probe A-B-A-B). Off detaches at the next frame.
        internal static bool Enabled
        {
            get { return enabled; }
            set { enabled = value; }
        }

        // The last state line (for a probe's rows).
        internal static string Status { get; private set; }
        // The passes of the last frame (FieldHostPlan), empty when nothing was drawn.
        internal static string[] LastPasses { get; private set; }
        // dot(game camera right, MarchCamera.Right) of the last frame (+1 expected; below MinRightAgreement nothing is drawn) and the
        // world's numeric handedness (BodyFrame.WorldHandedness: -1 expected in Unity).
        internal static double LastRightAgreement { get; private set; }
        internal static double LastHandedness { get; private set; }
        // S0 P08 (the probe's rows): the weather the field was built from (Unknown until built; the stub's PaintedStub), the occupied region's
        // top (body metres; NaN until bound: the limb pose's dip), whether the host is bound and drawing (phase Running), and whether its
        // command buffer stands on a camera now (false after off: the game's frame untouched).
        internal static WeatherStateSource WeatherSource { get; private set; }
        internal static double RegionTopM { get; private set; } = double.NaN;
        // S0 P17: whether the bound field has a vertical map (the raster had h_eff); FieldHostRenderer.VerticalMapOn switches its drawing
        internal static bool HasVerticalMap { get; private set; }
        internal static bool Running { get; private set; }
        internal static bool BufferAttached { get; private set; }
        // The frames that drew on the screen since the game started (monotonic; P08-CHECK B1: a probe compares it with the count at its
        // switch, so that "draws" means a frame drawn AFTER the switch, never the last list before it).
        internal static long DrawCount { get; private set; }
        // The last field build: the tables cache's note ("hit", "miss (..)") and its seconds on the worker (NaN before).
        internal static string TablesNote { get; private set; }
        internal static double BuildSeconds { get; private set; } = double.NaN;
        // S0 P11: the home raster's hash and the definition hash of the last build (0 before).
        internal static ulong RasterHash { get; private set; }
        internal static ulong DefinitionHash { get; private set; }
        // S0 P09 (I11-S): the last build (its inputs, the CPU field kept while the host is off) and every frame core step's pose and frame
        // (called in Camera 00's pre-cull after the step and before the frame's passes are recorded; null records nothing). The test
        // DLL's S0CaptureWriter (capture) and S0CaptureReplay (the T1b kernel in the game, the host off) use them.
        internal static FieldBuild Built { get; private set; }
        internal static Action<HostPose, HostFrame> PoseTap;
        internal const double MinRightAgreement = 0.99;
        // N2: this many failed frames in a row switch the host to Failed; switching it off and on again retries from the start.
        internal const int FrameFailureLimit = 5;

        // GF5: BodyOff = the bound body's weather is refused by the generator (S0BodyBinding): nothing is built or drawn there
        private enum Phase { Idle, Thermal, Terrain, Building, Binding, Running, Failed, BodyOff }

        private Phase phase = Phase.Idle;
        private float[] ceiling;
        private int frameFailures;
        private bool mirrorWarned, wasEnabled;
        private ThermalProbe.Session thermal;
        private SurfaceTemperatureProfile surfaceProfile;
        // THE BOUND BODY (named home since S0; GF5: the active body with an atmosphere, S0BodyBinding), and the body a rebind asks for
        private CelestialBody home, pendingBody;
        // GF-PKG-4 item 1: the lift the shell-wide bound added above the flat top in the last frame (m; NaN without the shell-wide bound)
        internal static double WideBoundLiftM { get; private set; } = double.NaN;
        // GF5 rows: the bound body's name and the rebinds since the game started
        internal static string BoundBody { get; private set; } = "";
        internal static int BodyRebinds { get; private set; }
        private Thread worker;
        private volatile bool workerDone;
        private string workerError;
        private DensityFieldSlice field;
        private SpatioTemporalBlueNoise noise;
        private StubI1 stub;
        private FieldHostRenderer renderer;
        private FieldHostFrame frameCore;
        private bool hooked;

        // S0 P20b THE GENERATOR'S I1 ON THE GAME PATH (D-P20-1; GeneratorI1Host: keyframe plan + gridded RDF with the snapshot worker + the
        // regime pass): started once the host draws, stepped every Tick from I12 (TimeService), released when the host is switched off.
        // Off (the default, S0HostSwitch) nothing of it exists. Its compute shaders come from the bundle; without them it logs why and stays
        // off. The field is BUILT from P03's stub (types, tables, ceiling: keyed and cached as before); its weather input (map and vertical
        // map) then comes from the generator's I1 through FieldI1Feed (S0 P20, below).
        private GeneratorI1Host generator;
        private bool generatorTried;
        // [S0 stand-in] the generator's seed until I12 carries Seed (P10-v4 WP3); the player's scenes use the same
        internal const ulong GeneratorSeed = 0x5EEDUL;
        internal static string GeneratorStatus { get; private set; } = "off";
        internal static int GeneratorKeyframesReady { get; private set; }
        internal static int GeneratorSnapshots { get; private set; }
        internal static int GeneratorPackOverflows { get; private set; }
        internal static int GeneratorDispatches { get; private set; }
        // D-OPT-1: the generator's worker CPU since its start (ms; snapshot packs + key cell lists), the warp pass's per-frame row
        internal static double GeneratorWorkerMsTotal { get; private set; }
        // D-OPT-1 THE SMOOTHNESS ROW: same-chart applies since ResetApplyJumps and the largest mean |cover change| of one (the field's only
        // step between frames; between applies the map holds still)
        // GF-PKG-2 item 3: ApplyJumpMax is the largest change in ONE FRAME: an unblended apply's whole step, a blended apply's step times
        // each frame's weight step; beside it the blended applies, their largest whole step (spread over the blend), the blends the renderer
        // could not start (their whole step counts in ApplyJumpMax) and the frames the swap waited for a running blend
        internal static int ApplyJumpCount { get; private set; }
        internal static double ApplyJumpMax { get; private set; } = double.NaN;
        internal static int BlendedApplies { get; private set; }
        internal static double ApplyJumpTotalMax { get; private set; } = double.NaN;
        internal static int BlendRefused { get; private set; }
        internal static int BlendHoldFrames { get; private set; }
        private int lastApplyJumps;

        internal static void ResetApplyJumps()
        {
            ApplyJumpCount = 0;
            ApplyJumpMax = double.NaN;
            BlendedApplies = 0;
            ApplyJumpTotalMax = double.NaN;
            BlendRefused = 0;
            BlendHoldFrames = 0;
        }

        private void RunGenerator()
        {
            if (generator == null)
            {
                if (generatorTried) return;
                generatorTried = true;
                string e1, e2;
                ComputeShader rdf = AtmosphereShaders.GetCompute(RdfGridGpu.ComputeName, out e1);
                ComputeShader reg = AtmosphereShaders.GetCompute(RegimeI1Gpu.ComputeName, out e2);
                if (rdf == null || reg == null)
                {
                    SayGenerator("not started: " + (rdf == null ? e1 : e2));
                    return;
                }
                // GF5: the bound body's raster
                TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(home);
                TerrainRaster raster = listed != null ? listed.Raster : null;
                double year = home.orbit != null ? home.orbit.period : 0.0;
                try
                {
                    // D-MOD-1: the home body's I6 generator record from its facts (column G2; composition and refusal G3)
                    BodyWeather weather = BodyWeather.Resolve(Facts());
                    // G3 (composition / dynamics) and D-MOD-2 (the GPU slot ring): refused by name, the status row says why
                    if (weather.Refusal != null || weather.GpuRefusal != null)
                    {
                        SayGenerator(weather.StatusRow);
                        return;
                    }
                    // G4: the body's own sheet (its s_v from I6; on the home body equal to the field's)
                    var body = new SkeletonBody(weather.Sheet, home.Radius, 0.0, year, GeneratorSeed, raster, true, weather);
                    generator = new GeneratorI1Host(rdf, reg, body, CoverUnion.DecorrelationLengthM(weather.Sheet));
                    regimeCompute = reg;
                    generatorBody = body;
                    generatorLv = CoverUnion.DecorrelationLengthM(weather.Sheet);
                    // G6: the rate classes on this body's lattice
                    TimeService.SetLattice(body.Lattice);
                    SayGenerator("started (VRAM " + generator.VramMb.ToString("0") + " MB)");
                }
                catch (Exception e)
                {
                    generator = null;
                    SayGenerator("failed to start: " + e.GetType().Name + ": " + e.Message);
                }
                return;
            }
            if (!TimeService.Running) return;
            try
            {
                StepOvercast();
                TimeRecord t = TimeService.Current;
                generator.Frame(t);
                if (generator.LastDispatch != 0) GeneratorDispatches++;
                RunWarpTier(t);
                if (generator.KeyframesReady != GeneratorKeyframesReady && GeneratorKeyframesReady == 0)
                    SayGenerator("first I1 keyframe ready (" + generator.SnapshotsBuilt + " snapshots on the worker, " + generator.PackOverflows + " overflowed)");
                GeneratorKeyframesReady = generator.KeyframesReady;
                GeneratorSnapshots = generator.SnapshotsBuilt;
                GeneratorPackOverflows = generator.PackOverflows;
                GeneratorWorkerMsTotal = generator.WorkerMsTotal + (warpTier != null ? warpTier.WorkerMsTotal : 0.0);
            }
            catch (Exception e)
            {
                SayGenerator("stopped: " + e.GetType().Name + ": " + e.Message);
                StopGenerator();
            }
        }

        // GF-BUGS-1 item 1 THE WARP TIER ON THE GAME PATH (S0-PLAN P21 "W ... feeding" the field; D-P21-3 the clouds move under warp; D-P21-4
        // / D-P21-5 the strided W states): k20b 20261219-005257 showed the field on the stub through the whole warp pass (1 000x and above
        // are class W, RateClasses: R3's margin rate 529x; the full classes' plan builds nothing in W and the host had no tier). The tier
        // (WarpTierHost: its own worker and skeleton, the RDF host's tables, three I1 states on grid L0, 7 GPU slices per state) is made at
        // the first frame I12 names class W (its 3 x 47 MB of I1 only for a game that warps that fast) and stepped every frame from then
        // on (a cut resets it; outside W it builds nothing); the field's feed reads its complete states while the full classes have no
        // bracket (FieldI1Feed.Frame). Released with the generator. Rows: states built, the stride, the reader on the tier.
        private WarpTierHost warpTier;
        private ComputeShader regimeCompute;
        internal static int WarpTierStates { get; private set; }
        internal static double WarpTierStrideS { get; private set; } = double.NaN;
        internal static bool FieldReadsWarpTier { get; private set; }

        // GF-BUGS-1 check F5: the tier's own failure path: a tier that throws is released and stays off (WarpTierStatus says why); the
        // generator and the full classes run on (the field then falls back under W as before the tier)
        internal static string WarpTierStatus { get; private set; } = "off";
        // GF-BUGS-1 check F3: builds of the tier's states the field has applied (FieldI1Feed.WarpBuildsShown) and whether the field shows one
        internal static int WarpTierBuildsShown { get; private set; }
        private bool warpTierFailed;
        // GF-BUGS-1 check F2: the least real seconds between two tier states the field reads: 3 s, or 1.5 x the last build's seconds
        internal const double WarpStateMinRealS = 3.0, WarpStateBuildShare = 1.5;

        private void RunWarpTier(TimeRecord t)
        {
            if (warpTierFailed) return;
            try
            {
                if (warpTier == null)
                {
                    if (t.RateClass != RateClass.W || regimeCompute == null || generatorBody == null) return;
                    warpTier = new WarpTierHost(regimeCompute, generatorBody, generatorLv, WarpTierGrid.DefaultN, WarpTierHost.DefaultSlices, generator);
                    warpTier.Gpu.Forces = generator.Forces;
                    SayWarpTier("started (VRAM " + warpTier.Gpu.VramMb.ToString("0") + " MB)");
                }
                double build = FieldI1BuildSeconds;
                warpTier.MinStateRealS = Math.Max(WarpStateMinRealS, double.IsNaN(build) ? 0.0 : WarpStateBuildShare * build);
                warpTier.Frame(t);
                WarpTierStates = warpTier.Frames;
                WarpTierStrideS = warpTier.Plan.StrideS;
            }
            catch (Exception e)
            {
                warpTierFailed = true;
                try
                {
                    if (warpTier != null) warpTier.Dispose();
                }
                catch (Exception)
                {
                    // the tier's release failed as well; the status below names the first failure
                }
                warpTier = null;
                SayWarpTier("FAILED (off until the host is switched on again): " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void SayWarpTier(string status)
        {
            if (status == WarpTierStatus) return;
            WarpTierStatus = status;
            AtmospheresLog.Say("S0 field host: warp tier " + status);
        }

        // the bound body's generator facts (D-MOD-1 G2; GF5: whichever body is bound)
        private GeneratorFacts Facts()
        {
            return new GeneratorFacts
            {
                RadiusM = home.Radius, SiderealDayS = home.rotationPeriod, SurfacePressureKpa = home.atmospherePressureSeaLevel,
                HasSolidSurface = home.hasSolidSurface, HasOcean = home.ocean, Surface = surfaceProfile,
            };
        }

        // GF5: why the generator refuses the bound body's weather (BodyWeather's refusal or its GPU refusal), null when it accepts it
        private string WeatherRefusal()
        {
            BodyWeather w = BodyWeather.Resolve(Facts());
            return w.Refusal ?? w.GpuRefusal;
        }

        // GF5 THE REBIND (S0BodyBinding): everything of the bound body released (the renderer's GPU side, the generator with its warp tier,
        // the feed, the CPU field and its build state), the chart's anchor reset at the next nadir, and the build started anew for the
        // next body from Idle (thermal probe, its raster gate, the field's tables keyed by its facts, its own generator)
        private void Rebind(CelestialBody next)
        {
            AtmospheresLog.Say("S0 field host: the active body is " + next.bodyName + " (bound: " + home.bodyName + "): rebinding (GF5)");
            Unhook();
            StopFeed(false);
            if (generator != null) SayGenerator("off (rebinding to " + next.bodyName + ")");
            StopGenerator();
            generatorTried = false;
            if (renderer != null) renderer.Dispose();
            renderer = null;
            FieldGpuObjects = 0;
            FieldGpuBytes = 0;
            AccumulatedColour = null;
            MarchColourLattice = MarchStatsLattice = null;
            LastPasses = new string[0];
            field = null;
            stub = null;
            ceiling = null;
            noise = null;
            thermal = null;
            surfaceProfile = null;
            frameCore = null;
            haveNadir = false;
            chartResetWanted = true;
            trackUt = double.NaN;
            Running = false;
            pendingBody = next;
            BodyRebinds++;
            phase = Phase.Idle;
            Say("on, rebinding to " + next.bodyName);
        }

        // GPF-1 item 3 (a) THE WEATHER CHAIN (FieldChainFeed / FieldChainGpu; DESIGN-GPU-FIELD rev 3 2, 7.2; D-GF-18 (2)): made with the
        // generator (its kernel warmed up at once), fed every frame from the bracket the field reads - the full classes' packed keyframes
        // (RegimeI1Gpu.Packed), else the warp tier's packed states on its grid (WarpTierGpu.PackedOf) under FieldI1Feed's lag rule - and
        // rebaked only when that bracket or the shown UT moved on, in bands of <= 0.1 ms within the frame budget ChainBudgetMs. Released with
        // the generator (a rebind binds another body's radius).
        private FieldChainFeed chain;
        private bool chainTried;
        internal static string ChainStatus { get; private set; } = "off";
        internal static int ChainBakes { get; private set; }
        // D-GF-21: the field draws from a baked chain front this frame (false: no weather, no clouds)
        internal static bool ChainBound { get; private set; }
        internal static int ChainBakesStarted { get; private set; }
        internal static int ChainDispatches { get; private set; }
        internal static bool ChainReadsWarpTier { get; private set; }
        internal static double ChainFrontUt { get; private set; } = double.NaN;
        internal static double ChainLastSwapLagS { get; private set; } = double.NaN;
        internal static double ChainLastDispatchMs { get; private set; } = double.NaN;
        internal static double ChainBudgetMsLast { get; private set; } = double.NaN;
        // [CLAUDE] D-GF-15 / D-GF-12 (3): the producers' cap b_gen; the frame window the headroom is measured over (frames); the frame-time
        // target (20 ms = 50 fps, D-FPS-8) and the reserve (0 until GPF-1's step (4) fixes it from the measured saver surplus)
        internal const double ChainBGenMs = 0.5, FrameTargetMs = 20.0;
        internal static double ChainReserveMs = 0.0;
        private const int HeadroomFrames = 60;
        private readonly double[] frameMs = new double[HeadroomFrames], frameMsSorted = new double[HeadroomFrames];
        private int frameMsCount, frameMsAt;

        internal FieldChainGpu Chain { get { return chain != null ? chain.Gpu : null; } }

        private void RunChain()
        {
            if (generator == null || !TimeService.Running) return;
            if (chain == null)
            {
                if (chainTried) return;
                chainTried = true;
                string e;
                ComputeShader cs = AtmosphereShaders.GetCompute(FieldChainGpu.ComputeName, out e);
                if (cs == null)
                {
                    SayChain("not started: " + e);
                    return;
                }
                try
                {
                    chain = new FieldChainFeed(cs, L0Cube.N, home.Radius);
                    SayChain("started (VRAM " + (chain.Gpu.Bytes / 1048576.0).ToString("0") + " MB)");
                }
                catch (Exception ex)
                {
                    chain = null;
                    SayChain("failed to start: " + ex.GetType().Name + ": " + ex.Message);
                }
                return;
            }
            try
            {
                TimeRecord t = TimeService.Current;
                ComputeBuffer a = null, b = null;
                int n = L0Cube.N, ba, bb;
                double ta = 0.0, tb = 0.0, alpha, lag;
                bool tier = false;
                if (generator.TryBracket(t.WeatherUt, out ba, out bb, out alpha))
                {
                    a = generator.Regime.Packed(ba);
                    b = generator.Regime.Packed(bb);
                    ta = generator.KeyUtOf(ba);
                    tb = generator.KeyUtOf(bb);
                }
                else if (warpTier != null && warpTier.TryBracket(t.WeatherUt, out ba, out bb, out alpha, out lag)
                                          && lag <= FieldI1Feed.MaxWarpLagStrides * warpTier.Plan.StrideS)
                {
                    a = warpTier.Gpu.PackedOf(ba);
                    b = warpTier.Gpu.PackedOf(bb);
                    n = warpTier.Gpu.GridN;
                    ta = warpTier.KeyUtOf(ba);
                    tb = warpTier.KeyUtOf(bb);
                    tier = true;
                }
                double budget = ChainBudgetMs();
                ChainBudgetMsLast = budget;
                chain.Frame(a, b, n, ta, tb, t.WeatherUt, t.Rate, Time.unscaledDeltaTime, budget);
                if (a != null) ChainReadsWarpTier = tier;
                ChainBakes = chain.Gpu.Bakes;
                ChainBakesStarted = chain.BakesStarted;
                ChainDispatches = chain.Dispatches;
                ChainFrontUt = chain.Gpu.FrontUt;
                ChainLastSwapLagS = chain.LastSwapLagS;
                ChainLastDispatchMs = chain.LastDispatchMs;
                // GPF-1 item 3 (c): the field reads the chain's front pair (no weather before the first bake)
                if (renderer != null)
                    renderer.SetChain(chain.Gpu.Ready ? chain.Gpu.Cover : null, chain.Gpu.Ready ? chain.Gpu.Height : null, chain.Gpu.N);
                ChainBound = renderer != null && chain.Gpu.Ready;
                RunTerrainChain();
            }
            catch (Exception e)
            {
                SayChain("stopped: " + e.GetType().Name + ": " + e.Message);
                chain.Dispose();
                chain = null;
                ChainBound = false;
                if (renderer != null) renderer.SetChain(null, null, 0);
                StopTerrainChain();
            }
        }

        // GPF-1 item 4 THE TERRAIN CHAIN (Chain.FieldTerrainChain.FromRasters on a worker from the bound body's P11 rasters, once per chain;
        // uploaded as RGHalf; FieldChainGpu.SetTerrain starts the lift pass with the next bake) and the lift max chain handed to the renderer
        // with the front pair. H_b range for the lift: FieldTerrainChain.HbRange over the raster's lowest h_eff.
        private System.Threading.Tasks.Task<FieldTerrainChain> terrainBuild;
        private Texture2DArray terrainTex;
        internal static string TerrainChainStatus { get; private set; } = "off";
        internal static float LiftMaxM { get; private set; }

        private void RunTerrainChain()
        {
            if (chain == null || field == null) return;
            if (terrainTex == null && terrainBuild == null)
            {
                TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(home);
                TerrainRaster raster = listed != null ? listed.Raster : null;
                if (raster == null || raster.Heights == null || raster.HEff == null)
                {
                    TerrainChainStatus = "no raster (flat field)";
                    return;
                }
                int n = chain.Gpu.N;
                float[] h = raster.Heights, he = raster.HEff;
                bool ocean = raster.Ocean;
                terrainBuild = System.Threading.Tasks.Task.Run(() => FieldTerrainChain.FromRasters(n, h, he, ocean));
                TerrainChainStatus = "building";
                return;
            }
            if (terrainTex == null && terrainBuild != null && terrainBuild.IsCompleted)
            {
                if (terrainBuild.IsFaulted)
                {
                    TerrainChainStatus = "failed: " + terrainBuild.Exception.GetBaseException().Message;
                    terrainBuild = null;
                    return;
                }
                FieldTerrainChain g = terrainBuild.Result;
                terrainTex = FieldChainBinding.UploadTerrain(g, false)[0];
                float hMin = float.MaxValue;
                TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(home);
                if (listed != null && listed.Raster != null && listed.Raster.HEff != null)
                    foreach (float v in listed.Raster.HEff) hMin = Math.Min(hMin, v);
                float lo, hi;
                FieldTerrainChain.HbRange(field.Types, hMin < float.MaxValue ? hMin : 0f, stub != null ? stub.Sheet.Sv : BodyWeather.DefaultSv, out lo, out hi);
                chain.Gpu.SetTerrain(terrainTex, FieldTerrainChain.Params(field.Types, lo, hi).Packed());
                TerrainChainStatus = "bound (H_b range " + lo.ToString("0") + " .. " + hi.ToString("0") + " m)";
                Debug.Log("[ReDefinition] S0 field host: terrain chain " + TerrainChainStatus + ", " + g.Note);
            }
            LiftMaxM = chain.Gpu.LiftMaxM;
            if (renderer != null)
                renderer.SetTerrainChain(terrainTex, chain.Gpu.Ready && terrainTex != null ? chain.Gpu.Lift : null, chain.Gpu.LiftMaxM,
                    field.Vertical != null ? field.Vertical.BlendDepthM : 0f);
        }

        private void StopTerrainChain()
        {
            terrainBuild = null;
            if (terrainTex != null) UnityEngine.Object.Destroy(terrainTex);
            terrainTex = null;
            TerrainChainStatus = "off";
            LiftMaxM = 0f;
            if (renderer != null) renderer.SetTerrainChain(null, null, 0f, 0f);
        }

        // D-GF-15 THE PRODUCERS' FRAME BUDGET: min(b_gen, the measured headroom to 20 ms) + the reserve; the headroom from the p95 of the last
        // HeadroomFrames frames' real time (a frame window, never one frame)
        private double ChainBudgetMs()
        {
            frameMs[frameMsAt] = Time.unscaledDeltaTime * 1000.0;
            frameMsAt = (frameMsAt + 1) % HeadroomFrames;
            if (frameMsCount < HeadroomFrames) frameMsCount++;
            Array.Copy(frameMs, frameMsSorted, frameMsCount);
            Array.Sort(frameMsSorted, 0, frameMsCount);
            double p95 = frameMsSorted[Math.Min(frameMsCount - 1, (int)Math.Ceiling(0.95 * frameMsCount) - 1)];
            return Math.Max(0.0, Math.Min(ChainBGenMs, FrameTargetMs - p95)) + ChainReserveMs;
        }

        private static void SayChain(string status)
        {
            if (status == ChainStatus) return;
            ChainStatus = status;
            Debug.Log("[ReDefinition] S0 field host: weather chain " + status);
        }

        private void StopChain()
        {
            if (chain != null)
            {
                chain.Dispose();
                SayChain("off");
            }
            chain = null;
            chainTried = false;
            ChainBound = false;
            if (renderer != null) renderer.SetChain(null, null, 0);
            StopTerrainChain();
        }

        private void StopGenerator()
        {
            StopChain();
            if (warpTier != null)
            {
                warpTier.Dispose();
                SayWarpTier("off");
            }
            warpTier = null;
            warpTierFailed = false;
            FieldReadsWarpTier = false;
            if (generator != null) generator.Dispose();
            generator = null;
            generatorBody = null;
            TimeService.SetLattice(null);
            // the forced deck goes with the generator (a solve still running is dropped; the request stays the probe's)
            overcastSolve = null;
            overcastFailed = false;
            if (OvercastApplied) SayOvercast("off (the generator was released)");
            OvercastApplied = false;
        }

        // K20 FIXED-OVERCAST (DECISIONS D-INTEGRATION-1 (1)): the test DLL's request (S0Probe's field.overcast cell) for a full overcast deck
        // over the field, so that the 48 fps gate also sees heavy cloud: the generator's I11-Force (I11Force, the WeatherPlayer scenes' NsSc
        // regime, P20bI1ParityScene) centred on StubPlace, its weight-1 core covering the field's whole map, the requested cover 1 (beyond
        // the regime's reach the force holds x = 1 and reports the cover it reaches), active from UT 0, open-ended. OFF BY DEFAULT, no
        // player setting; the host never sets it itself. Applied: the generator's forces are set and its plan is reset, so every keyframe
        // is rebuilt forced at the same UTs, and the field's input starts anew (a new FieldI1Feed: nothing read before the force is kept).
        // Removed: the request off does the same with no force; switching the host off releases the generator and with it the force.
        internal static volatile bool ForceOvercast;
        internal const double OvercastCover = 1.0;
        // [CLAUDE] beyond the map's farthest corner: the advection shift of a keyframe step and the map's plane-to-sphere distortion
        internal const double OvercastMarginM = 100000.0;
        internal static string OvercastStatus { get; private set; } = "off";
        internal static bool OvercastApplied { get; private set; }
        internal static bool OvercastReachable { get; private set; }
        internal static double OvercastReachedCover { get; private set; } = double.NaN;
        internal static double OvercastX { get; private set; } = double.NaN;
        internal static double OvercastRadiusM { get; private set; } = double.NaN;
        private System.Threading.Tasks.Task<I11Force> overcastSolve;
        private bool overcastFailed;
        private SkeletonBody generatorBody;
        private float generatorLv;

        // The overcast force over a field map centred at (latDeg, lonDeg): NsSc, cover OvercastCover, the weight-1 core (EdgeShare x radius)
        // reaching past the map's farthest corner by OvercastMarginM, active from UT 0, open-ended (not yet solved).
        internal static I11Force OvercastDeck(double latDeg, double lonDeg, Stub.FieldWeatherMap map)
        {
            return OvercastDeck(latDeg, lonDeg, map, null, StubPlace.HomeRadiusM);
        }

        // GF1 (D-GF-1 F6) ONE FORCE FOR EVERY TEST PLACE, solved once per start and never re-centred: the core reaches past a map centred at
        // each place (lat, lon pairs in places; great-circle distance on a sphere of radiusM from the centre) by the map's corner and
        // OvercastMarginM. One force (I11Force.MaxForces is 2): its core covers the places' maps at weight 1.
        internal static I11Force OvercastDeck(double latDeg, double lonDeg, Stub.FieldWeatherMap map, double[] places, double radiusM)
        {
            double reach = 0.0;
            foreach (double x in new[] { -0.5 * map.Nx * map.TexelM, 0.5 * map.Nx * map.TexelM })
                foreach (double y in new[] { -0.5 * map.Ny * map.TexelM, 0.5 * map.Ny * map.TexelM })
                    reach = Math.Max(reach, Math.Sqrt(x * x + y * y));
            double far = 0.0;
            if (places != null)
                for (int i = 0; i + 1 < places.Length; i += 2)
                    far = Math.Max(far, StubPlace.DistanceBetweenM(latDeg, lonDeg, places[i], places[i + 1], radiusM));
            return new I11Force
            {
                Kind = I11RegimeKind.NsSc, LatRad = latDeg * Math.PI / 180.0, LonRad = lonDeg * Math.PI / 180.0,
                RadiusM = (far + reach + OvercastMarginM) / I11Force.EdgeShare, Ut0 = 0.0, Ut1 = double.NaN, Cover = OvercastCover,
            };
        }

        // GF1: the test DLL's places for the overcast force (lat, lon pairs, the first the force's centre); null: the chart's anchor at the
        // request. Read once when the force is solved.
        internal static volatile double[] OvercastPlaces;
        // GF1 (CODE-CHECK fix 6): the force's solve on the pool thread, seconds of real time (NaN before)
        internal static double OvercastSolveSeconds { get; private set; } = double.NaN;
        private double overcastSolveStart;

        // One frame of the request (main thread, generator running): the solve runs on a pool thread with its own Skeleton of the
        // generator's body (the sole-owner rule: the generator's skeletons are never touched here), then the force is applied.
        private void StepOvercast()
        {
            bool want = ForceOvercast;
            if (overcastSolve != null)
            {
                if (!overcastSolve.IsCompleted) return;
                System.Threading.Tasks.Task<I11Force> t = overcastSolve;
                overcastSolve = null;
                OvercastSolveSeconds = StopwatchSeconds() - overcastSolveStart;
                if (t.IsFaulted || t.IsCanceled || t.Result == null)
                {
                    Exception e = t.Exception != null ? t.Exception.GetBaseException() : null;
                    overcastFailed = true;
                    SayOvercast("FAILED: the solve " + (e != null ? e.GetType().Name + ": " + e.Message : "gave nothing"));
                    return;
                }
                if (!want)
                {
                    SayOvercast("off (solved, not applied)");
                    return;
                }
                I11Force f = t.Result;
                OvercastReachable = f.Reachable;
                OvercastReachedCover = f.ReachedCover;
                OvercastX = f.X;
                OvercastRadiusM = f.RadiusM;
                ApplyForces(new[] { f });
                OvercastApplied = true;
                SayOvercast("applied: NsSc over the field, radius " + f.RadiusM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m, cover "
                            + f.Cover.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " requested, "
                            + f.ReachedCover.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " reached at the centre (x "
                            + f.X.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + (f.Reachable ? "" : ", beyond the regime's reach") + ")");
                return;
            }
            if (!want) overcastFailed = false;
            if (want == OvercastApplied) return;
            if (!want)
            {
                ApplyForces(null);
                OvercastApplied = false;
                SayOvercast("off (removed)");
                return;
            }
            if (overcastFailed || generatorBody == null || field == null) return;
            double[] places = OvercastPlaces;
            double clat, clon;
            if (places != null && places.Length >= 2)
            {
                clat = places[0];
                clon = places[1];
            }
            else if (chart != null) chart.AnchorLatLon(out clat, out clon);
            else return;
            I11Force force = OvercastDeck(clat, clon, field.Map, places, home.Radius);
            SkeletonBody body = generatorBody;
            float lv = generatorLv;
            double ut = TimeService.Current.WeatherUt;
            overcastSolveStart = StopwatchSeconds();
            overcastSolve = System.Threading.Tasks.Task.Run(() =>
            {
                var sk = new ReDefinition.Atmospheres.Skeleton.Skeleton(body);
                force.Solve(sk, sk.At(ut), lv);
                return force;
            });
            SayOvercast("solving");
        }

        // The generator's forces set (null: the natural weather) and every keyframe rebuilt; the field's input starts anew on the stub.
        private void ApplyForces(I11Force[] forces)
        {
            generator.Forces = forces;
            generator.Reset();
            if (warpTier != null)
            {
                warpTier.Gpu.Forces = forces;
                warpTier.Reset();
            }
            if (feed == null) return;
            carriedBuilds += feed.Core.Builds;
            carriedFallbacks += feed.Core.Fallbacks;
            carriedReadbacks += feed.Readbacks;
            carriedDecodeErrors += feed.Core.DecodeErrors;
            carriedBuildErrors += feed.Core.BuildErrors;
            carriedWarpBuilds += feed.WarpBuildsShown;
            StopFeed(true);
            NewFeed();
        }

        private static void SayOvercast(string status)
        {
            if (status == OvercastStatus) return;
            OvercastStatus = status;
            AtmospheresLog.Say("S0 field host: overcast force " + status);
        }

        // S0 P20 THE FIELD READS THE GENERATOR'S I1 (D-P20-3 item (1); FieldI1Feed, FieldI1Reader): once bound, the field's weather map (Cu
        // and Sc cover, the q_type inputs) and its vertical map (the Cu and Sc bases) come from the generator's I1 bracket with the O3 blend;
        // without a bracket ready on the CPU (cold start, cut, pace miss, read back pending, the generator off or failed) the STUB comes back,
        // and the row FieldInput says which and why (never silent). Switched off with the host: the stub is put back on the CPU before the
        // renderer goes. FieldReadsGenerator false keeps the stub (the test DLL's comparison switch; default on).
        internal static volatile bool FieldReadsGenerator = true;
        private FieldI1Feed feed;
        internal static string FieldInput { get; private set; } = "off";
        internal static int FieldI1Builds { get; private set; }
        internal static int FieldI1Fallbacks { get; private set; }
        internal static int FieldI1Readbacks { get; private set; }
        internal static double FieldI1Alpha { get; private set; } = double.NaN;
        internal static double FieldI1BuildSeconds { get; private set; } = double.NaN;
        internal static int FieldI1BaseBelowShell { get; private set; }
        internal static double FieldI1MeanCu { get; private set; } = double.NaN;
        internal static double FieldI1MeanSc { get; private set; } = double.NaN;
        // the last build's 10-degree band rows (FieldI1Reader.BandLines)
        internal static string[] FieldI1Bands { get; private set; } = new string[0];
        internal static int FieldI1DecodeErrors { get; private set; }
        internal static int FieldI1BuildErrors { get; private set; }

        // S0 P20 M1 (FIELD-I1-CHECK: "no hitch tied to the builds") THE FRAMES THAT APPLIED A BUILD of the generator's I1 (TakeApply +
        // renderer.SwapWeather after the staging, or UpdateWeather; FieldI1Feed.ApplyFrame): their Stopwatch time (seconds, G0Sampler's
        // clock; the probe matches them with its windows' frames) and their frame time, read one frame later (Time.unscaledDeltaTime of the
        // next frame is the applied frame's length), with the frame after it (the upload's render-thread side and a GC pause may land there).
        // Since the feed started. D-FPS-3: one record per apply (ApplyLog: time, weather UT, applied and after ms, the pose whose windows
        // hold it or "outside", the bar) and the staging frames' times (left out of the pose's ordinary p99).
        internal static readonly S0ApplyLog ApplyLog = new S0ApplyLog();
        internal static int FieldI1Applies { get { return ApplyLog.Applies; } }
        internal static int FieldI1ApplyFramesMeasured { get; private set; }
        internal static double FieldI1ApplyFrameMsMax { get; private set; } = double.NaN;
        internal static double FieldI1ApplyFrameMsMean { get { return FieldI1ApplyFramesMeasured > 0 ? applyMsSum / FieldI1ApplyFramesMeasured : double.NaN; } }
        internal static double FieldI1AfterApplyFrameMsMax { get; private set; } = double.NaN;
        // applied frames (or the frame after) longer than 1 000 / 48 ms ([SRC owner rule] the 48 fps floor, memory fps-48-always-ours)
        internal static int FieldI1ApplyFramesOver48 { get; private set; }
        private static double applyMsSum;
        // APPLY HITCH: the staging frames (FieldI1Feed.ApplyFrame Staged; every staged change, also a stub restore): count, longest, mean,
        // and those longer than 1 000 / 48 ms (a record: 33 staging frames per change meet the pose's ordinary frame-time tail); the
        // longest stage step's main-thread ms, the applied frames' main-thread ms (TakeApply + swap or one-frame upload), and the changes
        // applied in one frame (not staged)
        internal static int FieldI1StageFramesMeasured { get; private set; }
        internal static double FieldI1StageFrameMsMax { get; private set; } = double.NaN;
        internal static double FieldI1StageFrameMsMean { get { return FieldI1StageFramesMeasured > 0 ? stageMsSum / FieldI1StageFramesMeasured : double.NaN; } }
        internal static int FieldI1StageFramesOver48 { get; private set; }
        private static double stageMsSum;
        internal static double FieldI1StageCpuMsMax { get; private set; } = double.NaN;
        internal static double FieldI1ApplyCpuMsMax { get; private set; } = double.NaN;
        internal static int FieldI1OneFrameApplies { get; private set; }
        // gf-pkg-6 fix 2b: the current feed's swaps that flipped the staged CPU map (FieldI1Feed.MapFlips)
        internal static int FieldI1MapFlips { get; private set; }
        // the kinds of the previous frame whose length is read now (a frame can be both the frame after an applied one and a staging frame)
        private bool prevApplied, prevAfter, prevStaged;

        // The apply times within [from, to] (Stopwatch seconds), into the list (oldest first).
        internal static void ApplyTimesBetween(double from, double to, System.Collections.Generic.List<double> into)
        {
            ApplyLog.TimesBetween(from, to, into);
        }

        // The staging times within [from, to] (Stopwatch seconds), into the list (oldest first).
        internal static void StageTimesBetween(double from, double to, System.Collections.Generic.List<double> into)
        {
            ApplyLog.StageTimesBetween(from, to, into);
        }

        private static void ResetApplyRows()
        {
            ApplyLog.Reset();
            FieldI1ApplyFramesMeasured = 0;
            FieldI1ApplyFrameMsMax = double.NaN;
            FieldI1AfterApplyFrameMsMax = double.NaN;
            FieldI1ApplyFramesOver48 = 0;
            applyMsSum = 0.0;
            FieldI1StageFramesMeasured = 0;
            FieldI1StageFrameMsMax = double.NaN;
            FieldI1StageFramesOver48 = 0;
            stageMsSum = 0.0;
            FieldI1StageCpuMsMax = double.NaN;
            FieldI1ApplyCpuMsMax = double.NaN;
            FieldI1OneFrameApplies = 0;
            HitchHoldFrames = ProbeHoldFrames = 0;
            CoarseUploadHoldFrames = 0;
        }

        private static double Max(double have, double v)
        {
            return double.IsNaN(have) ? v : Math.Max(have, v);
        }

        // G0Sampler's clock (Stopwatch seconds)
        private static double StopwatchSeconds()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        }

        // GF-PKG-2 item 2: the field's work in a frame besides the apply (written into the apply records; space-separated): swap (the staged
        // set swapped in), update (a one-frame upload), move (a chart move applied), fade (a re-anchor cross-fade drawn), blend (the W-state
        // blend drawn), relay (a light re-lay filling), coarse_upload (a cube slice pending upload), warp (time warp above 1x); "probe" is
        // added for the frames the test DLL marks as its own work (ProbeActionUntilFrame: pictures; GF-PKG-3 item 2: placements and orbit
        // sets too, and a ready swap waits while it is set, S0ApplyLog.ProbeHold)
        internal static volatile int ProbeActionUntilFrame = int.MinValue;
        private string lastFrameFlags = "";
        // GF-PKG-3 item 2: the frames a ready swap waited for a calm frame (S0ApplyLog.HitchHold) or for the test DLL's work (ProbeHold),
        // since the bind; the frames held in a row now
        internal static int HitchHoldFrames { get; private set; }
        internal static int ProbeHoldFrames { get; private set; }
        private int hitchHeldRow, probeHeldRow;
        // GF-PKG-4 item 2: the frame of the last swap (a staged set, a one-frame update, a chart move), the frames a pending cube slice waited
        // for its own calm frame (S0ApplyLog.UploadHold) since the bind, and the hitch / probe holds of it in a row now
        private int lastSwapFrame = int.MinValue / 2;
        internal static int CoarseUploadHoldFrames { get; private set; }
        private int uploadHitchRow, uploadProbeRow;
        // GF-PKG-3 item 4: the scene of the last tick (a change resets the chart's anchor, as leaving the flight did)
        private GameScenes lastScene = GameScenes.LOADING;

        private string FrameFlags(FieldI1Feed.ApplyStep step)
        {
            var b = new System.Text.StringBuilder();
            if (step == FieldI1Feed.ApplyStep.Swapped) b.Append(" swap");
            if (step == FieldI1Feed.ApplyStep.Updated) b.Append(" update");
            if (prevMove) b.Append(" move");
            if (renderer.Fading) b.Append(" fade");
            if (renderer.CoarseBlendBusy) b.Append(" blend");
            if (renderer.Relaying) b.Append(" relay");
            // APPLY-COST-ANALYSIS: the first lay after a reset (no drawn light volume) and a worker job (a build or a decode) running
            if (!renderer.Laid) b.Append(" lay");
            if (feed != null && feed.JobRunning) b.Append(" job");
            if (renderer.CoarseUploadPending) b.Append(" coarse_upload");
            if (GameGlobals.WarpRate > 1f) b.Append(" warp");
            if (Time.frameCount <= ProbeActionUntilFrame) b.Append(" probe");
            return b.ToString();
        }

        private void MeasureApplyFrames()
        {
            // D-FPS-9: every ordinary frame's length into the log's ring (the window bar of the applies outside every pose window), and the
            // records whose +-2 s have passed get that bar
            if (!prevApplied && !prevAfter && !prevStaged)
            {
                double now = StopwatchSeconds();
                // code check F1: the test DLL's own work frames (placements, warp exits, pictures) are no ordinary frames of the game:
                // they never enter the pose p99 either, and their ~100 ms would lift the window bar over a real field stall
                if (Time.frameCount - 1 <= ProbeActionUntilFrame) ApplyLog.ProbeFrameExcluded();
                else ApplyLog.Ordinary(now, Time.unscaledDeltaTime * 1000.0);
                ApplyLog.ResolveWindows(now);
                return;
            }
            double ms = Time.unscaledDeltaTime * 1000.0;
            bool over = ms > S0ApplyLog.FloorMs;
            ApplyLog.FrameLength(ms, lastFrameFlags, Time.frameCount - 1 <= ProbeActionUntilFrame);
            if (prevStaged)
            {
                FieldI1StageFramesMeasured++;
                stageMsSum += ms;
                FieldI1StageFrameMsMax = Max(FieldI1StageFrameMsMax, ms);
                if (over) FieldI1StageFramesOver48++;
            }
            if (prevApplied)
            {
                FieldI1ApplyFramesMeasured++;
                applyMsSum += ms;
                FieldI1ApplyFrameMsMax = Max(FieldI1ApplyFrameMsMax, ms);
                if (over) FieldI1ApplyFramesOver48++;
            }
            if (prevAfter)
            {
                FieldI1AfterApplyFrameMsMax = Max(FieldI1AfterApplyFrameMsMax, ms);
                if (over) FieldI1ApplyFramesOver48++;
            }
            prevAfter = prevApplied;
            prevApplied = false;
            prevStaged = false;
        }

        private void RunFeed()
        {
            FlushHeldLines();
            if (feed == null || renderer == null) return;
            try
            {
                MeasureApplyFrames();
                MeasureMoveFrames();
                MeasureFadeFrames();
                feed.BuildCoarse = CoarseLevel || CoarseBuild;
                double weatherUt = TimeService.Running ? TimeService.Current.WeatherUt : double.NaN;
                GeneratorI1Host g = TimeService.Running ? generator : null;
                // GF1: the chart the next build is made in
                TargetChart();
                feed.Frame(g, g != null ? warpTier : null, weatherUt, Time.realtimeSinceStartup, TimeService.Running ? "the generator is not running (" + GeneratorStatus + ")" : "I12 is not running");
                // GF-BUGS-1 check F3: the row is the build SHOWN (latched at its apply), not the source selected
                FieldReadsWarpTier = feed.ShowsWarpTier;
                WarpTierBuildsShown = carriedWarpBuilds + feed.WarpBuildsShown;
                // APPLY HITCH: staged over StageSteps frames, then applied and swapped in one frame (FieldI1Feed.ApplyFrame)
                // GF-PKG-2 item 3: the swap waits while the W-state blend runs
                // GF-PKG-3 item 2: and while the frame before was a hitch or the test DLL works (S0ApplyLog.HitchHold / ProbeHold, bounded)
                // gf-pkg-6 (k20 #42/#57: frames 18.3-18.9 ms, swap ~0.6 ms, a running re-lay 1.2-2 ms per frame -> 20.07-20.39 ms): the
                // field's work items never stack; the swap also waits while a light re-lay runs (bounded by the re-lay's own length,
                // GridNz / SlicesPerFrame = 8 frames; a new re-lay does not start in the swap's two frames, FieldHostRenderer)
                bool blendHold = renderer.CoarseBlendBusy || renderer.Relaying;
                bool hitchHold = S0ApplyLog.SwapHold(Time.unscaledDeltaTime * 1000.0, hitchHeldRow);
                bool probeHold = S0ApplyLog.ProbeHold(Time.frameCount, ProbeActionUntilFrame, probeHeldRow);
                FieldI1Feed.ApplyStep step = feed.ApplyFrame(renderer, true, blendHold || hitchHold || probeHold);
                // check F10: only the frames a ready change really waited
                if (step == FieldI1Feed.ApplyStep.Held)
                {
                    if (blendHold) BlendHoldFrames++;
                    else if (probeHold)
                    {
                        ProbeHoldFrames++;
                        probeHeldRow++;
                    }
                    else
                    {
                        HitchHoldFrames++;
                        hitchHeldRow++;
                    }
                    step = FieldI1Feed.ApplyStep.None;
                }
                else
                {
                    if (!hitchHold) hitchHeldRow = 0;
                    if (!probeHold) probeHeldRow = 0;
                }
                // GF1: a build in another chart was applied in this frame: everything in chart metres follows now
                lastFollowLogMs = 0.0;
                long tf0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool moveBefore = prevMove;
                FollowChart();
                // GF-BUGS-1 item 2: the move frame's main-thread parts (the apply, the follow without and with its log line)
                if (prevMove && !moveBefore)
                {
                    // GF-PKG-4 item 2: a chart move's frame is a swap frame for the coarse upload
                    lastSwapFrame = Time.frameCount;
                    MoveApplyCpuMsMax = Max(MoveApplyCpuMsMax, feed.LastApplyMs);
                    MoveFollowMsMax = Max(MoveFollowMsMax, (System.Diagnostics.Stopwatch.GetTimestamp() - tf0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency - lastFollowLogMs);
                    MoveLogMsMax = Max(MoveLogMsMax, lastFollowLogMs);
                }
                // D-OPT-1: the field's steps at its updates (same-chart applies)
                if (feed.ApplyJumps != lastApplyJumps)
                {
                    lastApplyJumps = feed.ApplyJumps;
                    ApplyJumpCount++;
                    // GF-PKG-2 item 3: a blended apply's step is spread over the blend (counted per frame below); the swap frame itself
                    // changes nothing of the covers (the blend starts at the old cube)
                    if (!feed.LastApplyBlended) ApplyJumpMax = Max(ApplyJumpMax, feed.LastApplyJump);
                    else
                    {
                        BlendedApplies++;
                        ApplyJumpTotalMax = Max(ApplyJumpTotalMax, feed.LastApplyJump);
                        // check F12: the swap frame's own step (the old chart's detail -> the old cube) counts as one frame's change
                        if (!double.IsNaN(feed.LastSwapStep)) ApplyJumpMax = Max(ApplyJumpMax, feed.LastSwapStep);
                    }
                }
                // the per-frame part of a blend: the cube step times this frame's weight step (the renderer's last CoarseFrame)
                if (feed.LastApplyBlended && renderer.LastBlendStep > 0f && !double.IsNaN(feed.LastApplyJump))
                    ApplyJumpMax = Max(ApplyJumpMax, feed.LastApplyJump * renderer.LastBlendStep);
                ChartMoveBuilds = feed.Core.MoveBuilds;
                ChartSettled = feed.Core.Shown != FieldI1Shown.Generator || (feed.Target == null || ReferenceEquals(feed.Target, feed.Applied)) && !renderer.Staging && renderer.Laid;
                if (step == FieldI1Feed.ApplyStep.Staged)
                {
                    FieldI1StageCpuMsMax = Max(FieldI1StageCpuMsMax, renderer.LastStageStepMs);
                    ApplyLog.Staged(StopwatchSeconds());
                    prevStaged = true;
                }
                else if (step != FieldI1Feed.ApplyStep.None)
                {
                    // GF-PKG-4 item 2: the coarse upload keeps off this frame and the next (S0ApplyLog.UploadHold)
                    lastSwapFrame = Time.frameCount;
                    logSwapFrame = Time.frameCount;
                    if (step == FieldI1Feed.ApplyStep.Updated) FieldI1OneFrameApplies++;
                    if (feed.Source == WeatherStateSource.Generator)
                    {
                        ApplyLog.Applied(StopwatchSeconds(), weatherUt, Time.unscaledDeltaTime * 1000.0, feed.LastApplyMs, Time.frameCount, FrameFlags(step));
                        FieldI1ApplyCpuMsMax = Max(FieldI1ApplyCpuMsMax, feed.LastApplyMs);
                        prevApplied = true;
                    }
                }
                // GF-PKG-2 item 2: the flags of the frame after an apply (no string in any other frame)
                lastFrameFlags = prevAfter ? FrameFlags(step) : "";
            }
            catch (Exception e)
            {
                AtmospheresLog.Say("S0 field host: the field's I1 input stopped: " + e.GetType().Name + ": " + e.Message);
                StopFeed(true);
                FieldInput = "stub fallback: the I1 input stopped (" + e.GetType().Name + ": " + e.Message + ")";
                StubChart();
                return;
            }
            PublishFeed();
        }

        private FieldI1Reader.Result publishedBuild;

        private void PublishFeed()
        {
            if (feed == null) return;
            WeatherSource = feed.Source;
            FieldI1MapFlips = feed.MapFlips;
            SayInput(feed.ReadsWarpTier ? feed.Status + " (warp tier W)" : feed.Status);
            // the counters over the bind, across the feeds the overcast force started anew (ApplyForces)
            FieldI1Builds = carriedBuilds + feed.Core.Builds;
            FieldI1Fallbacks = carriedFallbacks + feed.Core.Fallbacks;
            FieldI1Readbacks = carriedReadbacks + feed.Readbacks;
            FieldI1Alpha = feed.Core.ShownAlpha;
            FieldI1DecodeErrors = carriedDecodeErrors + feed.Core.DecodeErrors;
            FieldI1BuildErrors = carriedBuildErrors + feed.Core.BuildErrors;
            FieldI1Reader.Result b = feed.LastBuild;
            // M1: the build's rows once per build (BandLines makes strings: not every frame)
            if (b == null || ReferenceEquals(b, publishedBuild)) return;
            publishedBuild = b;
            FieldI1BuildSeconds = b.Seconds;
            FieldI1BaseBelowShell = b.BaseBelowShellTexels;
            FieldI1MeanCu = b.MeanCu;
            FieldI1MeanSc = b.MeanSc;
            FieldI1Bands = FieldI1Reader.BandLines(b.Bands);
        }

        // the counters of the feeds the overcast force replaced since the bind (ApplyForces)
        private int carriedBuilds, carriedFallbacks, carriedReadbacks, carriedDecodeErrors, carriedBuildErrors, carriedWarpBuilds;

        // the field's I1 input over the bound field, starting on the stub
        // GF1: the stub's place is the painted fallback's own (R9, named deviation: the stub is painted about StubPlace); the generator's
        // builds follow the camera (FieldChart), on P11's rasters sampled per build
        private void NewFeed()
        {
            publishedBuild = null;
            // GF5: the bound body's raster
            TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(home);
            TerrainRaster raster = listed != null ? listed.Raster : null;
            FieldI1Reader.Ground ground = raster != null && raster.Heights != null && raster.HEff != null ? new FieldI1Reader.Ground(raster.Heights, raster.HEff, raster.Ocean, stub.Sheet.Sv) : null;
            feed = new FieldI1Feed(field, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, home.Radius, CoverUnion.DecorrelationLengthM(stub.Sheet), ground);
            // GF3: the coarse far level is built only while the switch CoarseLevel is on (RunFeed keeps it in step; code check 6)
            feed.BuildCoarse = CoarseLevel || CoarseBuild;
            SayInput(feed.Status);
        }

        // ---------------------------------------------------------------- GF1 FOLLOW (DECISIONS D-GF-1; FieldChart)
        //
        // THE FIELD FOLLOWS THE CAMERA over the generator's global I1 on the home body: every frame the camera's nadir and the active vessel's
        // surface velocity (Camera 00's pre-cull) give the feed its target chart (FieldChart.Next of the chart shown); a target other than the
        // one shown asks for a move build (FieldI1FeedCore: before the O3 builds), and the frame that applies it switches everything that
        // holds chart metres at once (F4): the frame core's place and region (history forgotten), the renderer's place and the light volumes'
        // windows (shifted), the map's rect (_FsMapRect with the swap) and the field's advection (the wind turned into the chart's axes, the
        // noise kept on the body: the offsets below). Leaving the flight scene (a scene switch, a quickload) resets the anchor at the next
        // nadir. The stub fallback shows the stub's own chart (R9).
        private FieldChart chart;
        private Double3 lastNadir, lastVelocity;
        private bool haveNadir, chartResetWanted;
        private double[] advOffX, advOffY;
        private bool prevMove;
        internal static string ChartKind { get; private set; } = "off";
        internal static double ChartAnchorLatDeg { get; private set; } = double.NaN;
        internal static double ChartAnchorLonDeg { get; private set; } = double.NaN;
        // the camera's nadir in the chart against the rect's centre (m; the last frame)
        internal static double CameraChartDx { get; private set; } = double.NaN;
        internal static double CameraChartDy { get; private set; } = double.NaN;
        internal static int ChartShifts { get; private set; }
        internal static int ChartScrolls { get; private set; }
        internal static int ChartReanchors { get; private set; }
        internal static int ChartResets { get; private set; }
        // moves (not resets); a move may count in more than one of shifts / scrolls / re-anchors
        internal static int ChartMoves { get; private set; }
        internal static int ChartMoveBuilds { get; private set; }
        // GF1 TEST SWITCH (S0Probe's gf1.reanchor cell; off by default, never set by the host): the chart shown is kept as the target (no
        // move), so a picture at a new pose shows the old chart; off, the move follows
        internal static volatile bool FollowHold;
        // the last applied move's shift (m; 0 for a reset)
        internal static double ChartLastShiftX { get; private set; }
        internal static double ChartLastShiftY { get; private set; }
        // no move pending: the chart shown is the target (or the stub is shown) and no weather change is staging
        internal static bool ChartSettled { get; private set; } = true;
        // frames drawn with the nadir outside the map's rect (the warp row; D-GF-1 F10) and all frames counted for it
        internal static long FramesNadirOutside { get; private set; }
        internal static long FramesNadirCounted { get; private set; }
        // the frames that applied a chart move: count, longest, and the frame after (ms)
        internal static int MoveFramesMeasured { get; private set; }
        internal static double MoveFrameMsMax { get; private set; } = double.NaN;
        internal static double MoveAfterFrameMsMax { get; private set; } = double.NaN;
        private bool prevMoveAfter;
        // GF-BUGS-1 item 2 (k20 20261219-003809: field_i1_apply_frames_over_bar 2, the move frames 21.4 / 22.9 ms against the 20 ms bar,
        // the apply's own main-thread part <= 1.36 ms): THE MOVE FRAME'S PARTS (main-thread ms, the longest since ResetChartRows): the
        // apply (FieldI1Feed.ApplyFrame: TakeApply + swap), FollowChart without its log line, the log line, and the frame's pre-cull (the
        // frame core's step and the renderer's recording: the relay's start, the constants)
        internal static double MoveApplyCpuMsMax { get; private set; } = double.NaN;
        internal static double MoveFollowMsMax { get; private set; } = double.NaN;
        internal static double MoveLogMsMax { get; private set; } = double.NaN;
        internal static double MovePreCullMsMax { get; private set; } = double.NaN;
        private double lastFollowLogMs;
        // GF2 the re-anchor cross-fades (D-GF-2 revised): fades started, the frames drawn with a fade weight > 0 (count, longest, mean ms;
        // measured one frame later, as the move frames), and whether one runs now with its part done
        internal static int FadesStarted { get; private set; }
        internal static int FadeFramesMeasured { get; private set; }
        internal static double FadeFrameMsMax { get; private set; } = double.NaN;
        internal static double FadeFrameMsMean { get { return FadeFramesMeasured > 0 ? fadeMsSum / FadeFramesMeasured : double.NaN; } }
        internal static bool FadeActive { get; private set; }
        internal static double FadeProgress { get; private set; } = 1.0;
        private static double fadeMsSum;
        // the fade frames left out of the ms rows: the apply frame (its own row, MoveFrameMsMax) and the frames the test DLL marks as its
        // picture frames (FadeMeasurePause: the screenshot's own cost)
        internal static int FadeFramesSkipped { get; private set; }
        internal static volatile bool FadeMeasurePause;
        private bool prevFadeFrame, prevFadeSkip;

        // The rows' counters back to zero (the probe's cells take differences or reset them).
        internal static void ResetChartRows()
        {
            ChartShifts = ChartScrolls = ChartReanchors = ChartResets = ChartMoves = 0;
            FramesNadirOutside = FramesNadirCounted = 0;
            MoveFramesMeasured = 0;
            MoveFrameMsMax = MoveAfterFrameMsMax = double.NaN;
            MoveApplyCpuMsMax = MoveFollowMsMax = MoveLogMsMax = MovePreCullMsMax = double.NaN;
            FadesStarted = FadeFramesMeasured = FadeFramesSkipped = 0;
            FadeFrameMsMax = double.NaN;
            fadeMsSum = 0.0;
        }

        // GF2 THE SUN PER PLACE'S ROWS (DESIGN 4 GF2 Done: the sun elevation at the camera and the chart's 4 corners): the elevation (deg) at
        // the camera's nadir and at the map rect's corners (0 the rect's (x0, y0), 1 (x1, y0), 2 (x0, y1), 3 (x1, y1) in the chart's axes)
        // from the body-frame sun and the chart's inverse, and the largest difference to the shader's formula (FieldLight.ToLocalAt, the
        // twin of CloudFieldLight.cginc FieldSunAt) at those corners.
        internal static double SunElevationCameraDeg { get; private set; } = double.NaN;
        internal static readonly double[] SunElevationCornerDeg = { double.NaN, double.NaN, double.NaN, double.NaN };
        internal static double SunTwinErrorDegMax { get; private set; } = double.NaN;
        // R3 PROBE SWITCH (global-feed DESIGN 5 R3, D-BATCH-1; off by default, never set by the host): the march bound widened to the whole
        // atmosphere shell (FieldHostFrame.WideBound), to measure the shell-wide cost on today's chart before GF3
        internal static volatile bool WideBound;
        // GF3 THE COARSE FAR LEVEL (DESIGN 4 GF3): drawn (FieldHostRenderer.CoarseOn) over the whole shell (the shell-wide bound while a
        // cube is on the GPU); its rows: whether a full cube is on the GPU, the last applied build's mean |chart - cube| in the rim (Done
        // < 2/255) and the cube's build seconds on the worker. GF-BUGS-1 item 4: ON BY DEFAULT in the game host (k20b 20261219-005257: limb
        // 119, orbit_slant 93-101, V5 72-87, V8 141-181 fps with it), so the chart's hard edge toward the horizon is gone in normal play;
        // the switch stays for the comparison (the test DLL's k20b "off" state sets it false and puts CoarseLevelDefault back at the end)
        internal const bool CoarseLevelDefault = true;
        internal static volatile bool CoarseLevel = CoarseLevelDefault;
        // the test DLL's k20b: the cube built with every build while the level is off too (no 15 s wait per switched-on state; its upload
        // still waits for the level); off by default (with the level on by default the product builds the cube anyway)
        internal static volatile bool CoarseBuild;
        internal static bool CoarseReady { get; private set; }
        internal static double CoarseRimDifference { get; private set; } = double.NaN;
        internal static double CoarseBuildSeconds { get; private set; } = double.NaN;
        // GF-BUGS-1 item 3: the planet's cover rows of the cube shown (FieldCoarseCube.GlobalRows; NaN without a cube) and the accumulated
        // cloud picture of the last drawn frame (RGBA: colour, a the opacity; the probe's realised cover over the planet's disc)
        internal static double CoarseGlobalI1Total { get; private set; } = double.NaN;
        internal static double CoarseGlobalS0 { get; private set; } = double.NaN;
        internal static double CoarseGlobalCu { get; private set; } = double.NaN;
        internal static double CoarseGlobalDeck { get; private set; } = double.NaN;
        internal static RenderTexture AccumulatedColour { get; private set; }
        // GF-PKG-3 item 1 (diagnosis): the last march's lattice samples and stats (FieldHostRenderer.MarchColourLattice / MarchStatsLattice)
        internal static RenderTexture MarchColourLattice { get; private set; }
        internal static RenderTexture MarchStatsLattice { get; private set; }
        // GF-PKG-2 item 1 (k20b 20261219-022205 V8: realised .14 against the body-wide drawable .46): the state the probe's disc rows read
        // to give the drawable cover over the SAME disc pixels and to split the loss (the cube shown, the last pose's body frame, the chart
        // shown and its rect, the flat march shell's top, the types' tops, the layers' middle height)
        private int shownCoarseVersion = -1;
        // GF4: the field drawn from the map view's camera (default on; the test DLL's map cell may switch it off for its comparison) and
        // whether the last drawn frame was a map-view frame
        internal static volatile bool MapViewOn = true;
        internal static bool MapFrame { get; private set; }
        // GF-PKG-3 item 4: whether the last drawn frame was the tracking station's (the planetarium camera there)
        internal static bool TrackingStationFrame { get; private set; }
        // GF-PKG-3 check F6: the field drawn in the tracking station (default on; independent of MapViewOn)
        internal static volatile bool TrackingStationOn = true;
        internal static FieldCoarseCube ShownCube { get; private set; }
        internal static double CoarseLiftM { get; private set; } = double.NaN;
        // GF5 (GF-PKG-4 code check F7): the renderer's GPU resources at the last drawn frame (FieldHostRenderer.GpuObjects / GpuBytes; 0 after
        // a release until the next body's renderer draws)
        internal static int FieldGpuObjects { get; private set; }
        internal static long FieldGpuBytes { get; private set; }
        // gf-pkg-5 item 1: the march pixels MarchWrite zeroed for a NaN colour or opacity since the last reset (ResetNanWanted), the largest
        // per frame and the frames read back
        internal static volatile bool ResetNanWanted;
        internal static uint MarchNanPixelsMax { get; private set; }
        internal static long MarchNanPixelsSum { get; private set; }
        internal static int MarchNanFrames { get; private set; }
        // GF-PKG-2 check F8: the W-state blend's weight of the last drawn frame (NaN: no blend drawn)
        internal static double CoarseBlendWeight { get; private set; } = double.NaN;
        internal static BodyFrame LastBody { get; private set; }
        internal static bool LastBodyValid { get; private set; }
        internal static PlaceFrame ShownPlace { get; private set; }
        internal static readonly double[] ShownRect = new double[4];
        internal static double FlatTopM { get; private set; } = double.NaN;
        internal static readonly double[] TypeTopM = { double.NaN, double.NaN };
        internal static double LayerMidM { get; private set; } = double.NaN;

        // One disc point (a body-frame direction): the cube's drawable covers there, whether the chart shown holds it, and whether a type's
        // top raised by its base offset (delta_t) lies above the flat march shell's top (the part beyond the chart has no lift tiles).
        internal static bool DiscPoint(Double3 bodyDir, float[] vert, out double cu, out double deck, out bool inChart, out bool raised)
        {
            cu = deck = 0.0;
            inChart = raised = false;
            FieldCoarseCube c = ShownCube;
            if (c == null) return false;
            c.SampleMap(bodyDir, out cu, out deck);
            c.SampleVert(bodyDir, vert);
            double[] tops = TypeTopM;
            if (tops != null) raised = (cu > 0.0 && tops[0] + vert[0] > FlatTopM) || (deck > 0.0 && tops[1] + vert[1] > FlatTopM);
            PlaceFrame p = ShownPlace;
            double[] r = ShownRect;
            if (p != null && r != null)
            {
                double x, y;
                p.ChartOf(bodyDir, out x, out y);
                inChart = x >= r[0] && x < r[2] && y >= r[1] && y < r[3];
            }
            return true;
        }

        // the star the field is lit by (GameGlobals.StarOf of the home body; D-LIGHT-SRC-1)
        internal static string StarName { get; private set; } = "";
        private CelestialBody lastStar;

        private void SunRows(HostPose pose, HostFrame f)
        {
            if (field == null || frameCore == null) return;
            Double3 s = pose.Body.Direction(pose.SunWorld - pose.Body.Origin).Normalized;
            Double3 cam = f.Camera.Position;
            if (!(cam.Length > 0.0)) return;
            SunElevationCameraDeg = ElevationDeg(s, cam.Normalized);
            PlaceFrame place = frameCore.Place;
            Stub.FieldWeatherMap m = field.Map;
            double x0 = m.OriginXM, y0 = m.OriginYM, x1 = x0 + m.Nx * m.TexelM, y1 = y0 + m.Ny * m.TexelM;
            float lat0 = (float)place.LatitudeRad, rCos0 = (float)(place.RadiusM * Math.Cos(place.LatitudeRad)), r = (float)place.RadiusM;
            double err = 0.0;
            for (int i = 0; i < 4; i++)
            {
                double x = (i & 1) == 0 ? x0 : x1, y = (i & 2) == 0 ? y0 : y1;
                double body = ElevationDeg(s, place.Inverse(x, y));
                SunElevationCornerDeg[i] = body;
                float le, ln, lu;
                FieldLight.ToLocalAt(f.SunEast, f.SunNorth, f.SunUp, lat0, rCos0, r, (float)x, (float)y, out le, out ln, out lu);
                err = Math.Max(err, Math.Abs(Math.Asin(Math.Max(-1.0, Math.Min(1.0, lu))) * 180.0 / Math.PI - body));
            }
            SunTwinErrorDegMax = err;
        }

        private static double ElevationDeg(Double3 sun, Double3 up)
        {
            return Math.Asin(Math.Max(-1.0, Math.Min(1.0, Double3.Dot(sun, up.Normalized)))) * 180.0 / Math.PI;
        }

        // gf-pkg-6 item 2 WHAT THE PICTURE SHOWS (GF-PKG-4 code check F6; k20b x100000 rows 8.2 / 90 / -15.35): the star's elevation at the body
        // point under the drawn camera's CENTRE PIXEL (its forward ray's first hit on the body's sphere; a ray that misses takes the point under
        // its closest approach, flagged by a hit 0), from the pose of the frame being drawn (PreCull: the scaled camera after every LateUpdate,
        // the same world as the field's march). The probe's own read in its tick combined the map camera's scaled position of the LAST
        // LateUpdate with this frame's world positions; between the two the floating origin moved with the vessel's rails travel of the
        // frame's fixed steps (2 000 s of game time per step at 100 000x, ~40 % of a 660 km orbit, a ~2 300 km shift against the camera's
        // 1 800 km offset), so the old row read any elevation at 100 000x (~10 deg off at 10 000x, ~1 deg at 1 000x). Kept per frame for the
        // last PictureFrames frames, so the probe reads the value of the frame its capture was taken in (PictureCentreSunDeg(frame)).
        internal const int PictureFrames = 16;
        private static readonly int[] pictureFrame = new int[PictureFrames];
        private static readonly double[] pictureSunDeg = new double[PictureFrames], pictureHit = new double[PictureFrames];

        internal static void PictureCentreRow(HostPose pose, double radiusM, int frame)
        {
            Double3 o = pose.Body.Point(pose.CameraWorld), d = pose.Body.Direction(pose.ForwardWorld).Normalized;
            Double3 s = pose.Body.Direction(pose.SunWorld - pose.Body.Origin).Normalized;
            double b = Double3.Dot(o, d), c = Double3.Dot(o, o) - radiusM * radiusM, disc = b * b - c;
            bool hit = disc >= 0.0 && -b - Math.Sqrt(Math.Max(disc, 0.0)) > 0.0;
            Double3 p = hit ? o + d * (-b - Math.Sqrt(disc)) : o - d * b;
            int k = frame % PictureFrames;
            if (k < 0) k += PictureFrames;
            pictureFrame[k] = frame;
            pictureSunDeg[k] = p.Length > 0.0 ? ElevationDeg(s, p) : double.NaN;
            pictureHit[k] = hit ? 1.0 : 0.0;
        }

        // the centre pixel's star elevation (deg) of the frame drawn at Time.frameCount == frame (NaN when that frame was not drawn or is
        // older than PictureFrames), and whether its centre ray hit the body
        internal static double PictureCentreSunDeg(int frame, out double hit)
        {
            int k = frame % PictureFrames;
            if (k < 0) k += PictureFrames;
            bool ok = pictureFrame[k] == frame;
            hit = ok ? pictureHit[k] : double.NaN;
            return ok ? pictureSunDeg[k] : double.NaN;
        }

        // GF2: the fade frames' lengths, read one frame later (as MeasureMoveFrames)
        private void MeasureFadeFrames()
        {
            if (!prevFadeFrame) return;
            prevFadeFrame = false;
            if (prevFadeSkip)
            {
                FadeFramesSkipped++;
                return;
            }
            double ms = Time.unscaledDeltaTime * 1000.0;
            FadeFramesMeasured++;
            fadeMsSum += ms;
            FadeFrameMsMax = Max(FadeFrameMsMax, ms);
        }

        // GF1 (D-GF-1 F5) THE POSITION ROW: the field's map at the active vessel's chart point against the O3 blend at the vessel's latitude /
        // longitude as KSP reports them (main thread; false without a shown generator bracket or a vessel).
        internal static Func<PositionRow> PositionProbe;

        internal struct PositionRow
        {
            internal bool Valid;
            internal double LatDeg, LonDeg, ChartX, ChartY, MapCu, MapSc, I1Cu, I1Sc;
        }

        private PositionRow Position()
        {
            var r = new PositionRow();
            Vessel v = GameGlobals.ActiveVessel;
            if (feed == null || chart == null || v == null || home == null) return r;
            BodyFrame body = BodyFrame.FromSurfacePoints(D(home.position), D(home.GetWorldSurfacePosition(0.0, 0.0, 0.0)),
                D(home.GetWorldSurfacePosition(0.0, 90.0, 0.0)), D(home.GetWorldSurfacePosition(90.0, 0.0, 0.0)));
            Double3 p = body.Point(D(v.GetWorldPos3D()));
            chart.Place.ChartOf(p, out r.ChartX, out r.ChartY);
            r.LatDeg = v.latitude;
            r.LonDeg = v.longitude;
            r.Valid = feed.PositionCheck(r.LatDeg, r.LonDeg, r.ChartX, r.ChartY, out r.MapCu, out r.MapSc, out r.I1Cu, out r.I1Sc);
            return r;
        }

        // the stub's chart back without a feed (the field's map holds the stub: StopFeed(true))
        private void StubChart()
        {
            if (field == null || frameCore == null || renderer == null || chart == null || chart.Stub) return;
            PlaceFrame place = FieldHostFrame.PlaceOn(home.Radius);
            FieldChart next = FieldChart.OfStub(place, field.Map);
            frameCore.SetChart(place, FieldHostFrame.RegionOf(field, place, stub.HEffM));
            renderer.SetChart(place, 0f, 0f, false);
            Advect(chart, next, false, Planetarium.GetUniversalTime());
            chart = next;
            ChartKind = "stub (P03's place, the painted fallback)";
            chart.AnchorLatLon(out double lat, out double lon);
            ChartAnchorLatDeg = lat;
            ChartAnchorLonDeg = lon;
        }

        // the chart-move frames' lengths, read one frame later (as MeasureApplyFrames)
        private void MeasureMoveFrames()
        {
            if (!prevMove && !prevMoveAfter) return;
            double ms = Time.unscaledDeltaTime * 1000.0;
            if (prevMove)
            {
                MoveFramesMeasured++;
                MoveFrameMsMax = Max(MoveFrameMsMax, ms);
            }
            if (prevMoveAfter) MoveAfterFrameMsMax = Max(MoveAfterFrameMsMax, ms);
            prevMoveAfter = prevMove;
            prevMove = false;
        }

        // the feed's target from the last nadir (RunFeed, before the feed's frame)
        private void TargetChart()
        {
            if (feed == null || field == null) return;
            if (!haveNadir)
            {
                feed.Target = null;
                return;
            }
            FieldChart shown = feed.Applied;
            // after a jump (teleport, orbit set, quickload nearby) with the track known again: a chart the track runs across is anchored
            // anew on the track (a reset, not a chain of cross-track re-anchors)
            if (jumpPending && trackSamples >= FieldChart.MinTrackSamples && !FollowHold)
            {
                jumpPending = false;
                if (!shown.Stub && shown.TrackMisaligned(lastNadir, lastVelocity))
                {
                    chartResetWanted = true;
                    ChartRealigns++;
                }
            }
            FieldChart next = chartResetWanted ? FieldChart.Anchor(lastNadir, lastVelocity, home.Radius, field.Map, shown) : shown.Next(lastNadir, lastVelocity, field.Map);
            // a new anchor waits for the track velocity after a jump (its pole is the track's), unless the stub is shown
            if (next.Move == FieldChartMove.Reset && !ReferenceEquals(next, shown) && !shown.Stub && !FieldChart.TrackKnown(trackSamples)) next = shown;
            // no move either while the track after a jump is unknown (the jump may need a new anchor rather than a move)
            if (jumpPending && !FollowHold && !shown.Stub && !FieldChart.TrackKnown(trackSamples)) next = shown;
            // the test DLL's hold (the re-anchor cell's "before" picture in the old chart at the new pose)
            if (FollowHold && !shown.Stub) next = shown;
            feed.Target = next;
        }

        // the frame that applied a build in another chart: everything in chart metres switches now (F4)
        private void FollowChart()
        {
            if (feed == null || field == null || frameCore == null || renderer == null) return;
            FieldChart next = feed.Applied;
            if (ReferenceEquals(next, chart)) return;
            FieldChart prev = chart;
            bool related = prev != null && !prev.Stub && !next.Stub && next.Move != FieldChartMove.Reset;
            // the region's ground: the stub's h_eff on the stub's chart, the build's lowest h_eff from P11's rasters on an anchor chart
            // (CODE-CHECK fix 5; the shell's bottom never rises above the lowest ground of the rect)
            FieldI1Reader.Result built = feed.LastBuild;
            float ground = !next.Stub && built != null && !double.IsNaN(built.HEffMinM) ? (float)built.HEffMinM : stub.HEffM;
            // GF2 (D-GF-2 revised): a cross-track re-anchor keeps the history and fades the old chart's picture into the new one
            bool fade = related && next.Move == FieldChartMove.Reanchor;
            // GF-BUGS-1 item 2: every related move keeps the history (its reprojection is chart-free, FieldHostFrame.SetChart keepHistory;
            // the re-anchor kept it since GF2 and its move frame measured 11.9 ms in k20 20261219-003809 against 21.4 / 22.9 ms for the shifts
            // that dropped it); only a reset or a stub <-> anchor switch starts a fresh history
            frameCore.SetChart(next.Place, FieldHostFrame.RegionOf(field, next.Place, ground), related);
            // a reset or a stub <-> anchor switch drops the old chart's light volume until the new lay is complete (CODE-CHECK fix 4)
            renderer.SetChart(next.Place, related ? (float)next.ShiftX : 0f, related ? (float)next.ShiftY : 0f, related);
            if (fade)
            {
                renderer.StartFade();
                FadesStarted++;
                FadeActive = true;
                FadeProgress = 0.0;
            }
            Advect(prev, next, related, Planetarium.GetUniversalTime());
            chart = next;
            // a move counts once in ChartMoves and in each part it has (k20 GF1 run 12-18: a move with an x shift and a y part counted only
            // as its y part, so leg.shifts read 0)
            if (!next.Stub)
            {
                if (next.Move == FieldChartMove.Reset)
                {
                    ChartResets++;
                    chartResetWanted = false;
                }
                else
                {
                    ChartMoves++;
                    if (next.ShiftX != 0.0) ChartShifts++;
                    if (next.Move == FieldChartMove.Scroll) ChartScrolls++;
                    if (next.Move == FieldChartMove.Reanchor) ChartReanchors++;
                }
            }
            if (related) prevMove = true;
            ChartLastShiftX = related ? next.ShiftX : 0.0;
            ChartLastShiftY = related ? next.ShiftY : 0.0;
            double lat, lon;
            next.AnchorLatLon(out lat, out lon);
            ChartAnchorLatDeg = lat;
            ChartAnchorLonDeg = lon;
            ChartKind = next.Stub ? "stub (P03's place, the painted fallback)" : "anchor";
            long tl0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // gf-pkg-6 fix 2c: a chart change is an apply's (TakeApply changed the chart): its line waits for the frame after the swap's two
            logSwapFrame = Time.frameCount;
            SayAfterSwap("S0 field host: chart " + (next.Stub ? "stub" : next.Move.ToString().ToLowerInvariant()) + " -> anchor lat "
                               + lat.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " lon " + lon.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)
                               + ", rect y0 " + (next.RectY0 / 1000.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " km, shift "
                               + (next.ShiftX / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " / " + (next.ShiftY / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " km");
            lastFollowLogMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tl0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        // THE FIELD'S ADVECTION IN THE NEW CHART (F1 / F4): the wind turned into the new chart's axes, and per type an offset that keeps the
        // band displacement at this UT where the move puts it (D_new = D_old - Shift: the noise stays on the body; exact for a shift, R1's
        // residual for a re-anchor). A reset or the stub's chart starts at D = turned wind x UT.
        private void Advect(FieldChart prev, FieldChart next, bool related, double ut)
        {
            int n = field.Types.Length;
            if (advOffX == null || advOffX.Length != n)
            {
                advOffX = new double[n];
                advOffY = new double[n];
            }
            var nx = new double[n];
            var ny = new double[n];
            for (int t = 0; t < n; t++)
            {
                if (!related) continue;
                double de, dn, oe, on;
                field.ChartDisplacement(field.Types[t], ut, out de, out dn);
                double we = field.Types[t].WindEastMs * ut, wn = field.Types[t].WindNorthMs * ut;
                next.WindToChart(we, wn, out oe, out on);
                nx[t] = de - next.ShiftX - oe;
                ny[t] = dn - next.ShiftY - on;
            }
            advOffX = nx;
            advOffY = ny;
            field.AdvectCos = next.Stub ? 1.0 : next.WindCos;
            field.AdvectSin = next.Stub ? 0.0 : next.WindSin;
            field.AdvectOffsetX = next.Stub ? null : advOffX;
            field.AdvectOffsetY = next.Stub ? null : advOffY;
        }

        // restore: put the stub back into the CPU field (and the renderer, while it is bound)
        private void StopFeed(bool restore)
        {
            if (feed == null) return;
            FlushHeldLines(true);
            feed.Dispose();
            if (restore && field != null)
            {
                bool wasGenerator = feed.Core.Shown == I1Input.FieldI1Shown.Generator;
                feed.RestoreStub();
                if (wasGenerator && renderer != null) renderer.UpdateWeather();
            }
            feed = null;
            if (stub != null) WeatherSource = stub.Source;
        }

        private static void SayInput(string status)
        {
            if (status == FieldInput) return;
            FieldInput = status;
            SayAfterSwap("S0 field host: field input " + status);
        }

        // gf-pkg-6 (APPLY-COST-ANALYSIS fix 2c): the per-apply log lines (the input's status, the chart line; ~0.1 ms each) are not
        // written in a swap's two frames (logSwapFrame, set with lastSwapFrame) but held and written from the frame after (FlushHeldLines,
        // at the start of every RunFeed), in their order
        private static readonly System.Collections.Generic.List<string> heldLines = new System.Collections.Generic.List<string>();
        private static int logSwapFrame = int.MinValue / 2;

        private static bool InLogHold { get { return Time.frameCount - logSwapFrame >= 0 && Time.frameCount - logSwapFrame <= 1; } }

        private static void SayAfterSwap(string line)
        {
            if (InLogHold || heldLines.Count > 0) heldLines.Add(line);
            else AtmospheresLog.Say(line);
        }

        private static void FlushHeldLines(bool always = false)
        {
            if (heldLines.Count == 0 || (!always && InLogHold)) return;
            foreach (string line in heldLines) AtmospheresLog.Say(line);
            heldLines.Clear();
        }

        private static void SayGenerator(string status)
        {
            if (status == GeneratorStatus) return;
            GeneratorStatus = status;
            AtmospheresLog.Say("S0 field host: generator I1 " + status);
        }

        // The cache of the threshold tables (FieldTables) in the mod's PluginData.
        private static string CacheDir
        {
            get
            {
                return Path.Combine(KSPUtil.ApplicationRootPath, Path.Combine("GameData", Path.Combine("ReDefinition",
                    Path.Combine("Atmospheres", Path.Combine("PluginData", "field-tables")))));
            }
        }

        public void Init()
        {
            LastPasses = new string[0];
            Status = "off";
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Tick(float dt)
        {
            Step();
            Running = enabled && phase == Phase.Running;
            if (Running)
            {
                RunGenerator();
                RunFeed();
                RunChain();
            }
            BufferAttached = renderer != null && renderer.Attached;
        }

        private void Step()
        {
            if (!enabled)
            {
                Unhook();
                // P20: off puts the stub back into the CPU field (the next bind starts from it) and ends the I1 input
                if (feed != null) SayInput("off");
                StopFeed(true);
                // P20b: off releases the generator (GPU buffers, the snapshot worker); switched on again it starts anew
                if (generator != null) SayGenerator("off");
                StopGenerator();
                generatorTried = false;
                if (renderer != null)
                {
                    // N3: off releases the GPU side (textures, targets); the CPU field stays and is bound again when switched on
                    renderer.Dispose();
                    renderer = null;
                    // code check F5: the GPU rows follow the release
                    FieldGpuObjects = 0;
                    FieldGpuBytes = 0;
                    AccumulatedColour = null;
                    MarchColourLattice = MarchStatsLattice = null;
                    if (phase == Phase.Running) phase = Phase.Binding;
                }
                wasEnabled = false;
                // P08-CHECK B1: off draws nothing, so the published pass list is empty (no stale list of the last drawn frame)
                LastPasses = new string[0];
                Say(field != null ? "off (field kept on the CPU, nothing on the GPU)" : "off");
                return;
            }
            if (!wasEnabled)
            {
                wasEnabled = true;
                // N2: a failed host is retried from the start when switched on again
                if (phase == Phase.Failed)
                {
                    phase = field != null ? Phase.Binding : Phase.Idle;
                    frameFailures = 0;
                }
            }
            // GF-PKG-3 item 4 (global-feed DESIGN 2.4 / 4 GF4 "TS"): the tracking station draws the field too (its planetarium camera, the
            // map view's path; the chart follows the camera's nadir there, no vessel)
            GameScenes scene = GameGlobals.Scene;
            bool drawScene = scene == GameScenes.FLIGHT || scene == GameScenes.TRACKSTATION;
            if (!drawScene || !GameGlobals.Present || scene != lastScene)
            {
                // GF1 (D-GF-1): a scene switch or a quickload resets the anchor at the next nadir (never the old frame)
                haveNadir = false;
                chartResetWanted = true;
                trackUt = double.NaN;
                if (renderer != null) renderer.Detach();
                lastScene = scene;
                Say("on, waiting for the flight scene or the tracking station");
                return;
            }
            // GF5 (D-BODY-1): the bound body against the active one (S0BodyBinding: rebind to another body with an atmosphere, keep on an
            // airless one, wait for a running field build)
            bool inFlight = scene == GameScenes.FLIGHT;
            // GF-PKG-4 code check F2: the tracking station draws the HOME body (GF-PKG-3 item 4), so there the home body is the one to bind
            // (a binding left on another body by a flight rebinds home)
            CelestialBody active = inFlight ? GameGlobals.MainBody : GameGlobals.InTrackingStation ? GameGlobals.HomeBody : null;
            if (phase != Phase.Idle && home != null)
            {
                S0BodyBinding.Step bs = S0BodyBinding.Next(active != null, home, active, active != null && active.atmosphere, phase == Phase.Building && !workerDone);
                if (bs == S0BodyBinding.Step.Wait)
                {
                    Say("on, rebinding to " + active.bodyName + " once the running field build of " + home.bodyName + " ends");
                    return;
                }
                if (bs == S0BodyBinding.Step.Rebind)
                {
                    Rebind(active);
                    return;
                }
            }
            switch (phase)
            {
                case Phase.Idle:
                    // GF5: the body a rebind named, else the active body with an atmosphere, else the home body
                    home = pendingBody ?? (CelestialBody)S0BodyBinding.FirstBody(inFlight, active, active != null && active.atmosphere, GameGlobals.HomeBody);
                    pendingBody = null;
                    if (home == null)
                    {
                        Say("on, no body to bind");
                        return;
                    }
                    BoundBody = home.bodyName;
                    thermal = new ThermalProbe.Session(home, SurfaceTemperatureFill.DailyMeanLayout());
                    phase = Phase.Thermal;
                    Say("on, asking the game's thermal code (" + home.bodyName + ")");
                    break;
                case Phase.Thermal:
                    if (!thermal.Run(2.0)) return;
                    if (thermal.Result == null)
                    {
                        Fail("the thermal probe failed: " + thermal.Note);
                        return;
                    }
                    surfaceProfile = SurfaceTemperatureFill.FromSamples(thermal.Result);
                    // GF5: a body other than the home body whose weather the generator refuses draws nothing (never the painted stub)
                    if (home != GameGlobals.HomeBody)
                    {
                        string refused = WeatherRefusal();
                        if (refused != null)
                        {
                            phase = Phase.BodyOff;
                            Say("on, no weather on " + home.bodyName + ": " + refused);
                            return;
                        }
                    }
                    phase = Phase.Terrain;
                    break;
                case Phase.BodyOff:
                    return;
                case Phase.Terrain:
                    // S0 P11, D10 gate: no weather of the home body before its terrain raster (and h_eff) exists; its raster hash enters the
                    // definition hash and through it the tables' key (D-TABLES-1)
                    // D-MOD-1 G5: a body WITHOUT a surface has no raster and never gets one; "absent is valid" (P2-v4 C9), so the gate passes it
                    // without a raster (TerrainGate) instead of waiting forever (audit K13)
                    // GF5: the bound body's raster (TerrainRasterModule lists the home body and every body with a PQS and an atmosphere)
                    TerrainRasterModule.BodyRaster t = TerrainRasterModule.StateOf(home);
                    TerrainGateState gate = TerrainGate.Decide(SurfaceModels.For(home.hasSolidSurface, home.ocean), TerrainRasterModule.ReadyOf(home),
                        t != null && t.Stage == TerrainRasterModule.Stage.Failed);
                    if (gate == TerrainGateState.Fail)
                    {
                        Fail(home.bodyName + "'s terrain raster failed (" + t.Note + "): no weather (D10 gate)");
                        return;
                    }
                    if (gate == TerrainGateState.Wait)
                    {
                        Say("on, waiting for " + home.bodyName + "'s terrain raster (D10 gate; " + (t == null ? "not listed yet" : t.Stage + (t.Note.Length > 0 ? ": " + t.Note : "")) + ")");
                        return;
                    }
                    if (gate == TerrainGateState.GoWithoutSurface) StartWorker(surfaceProfile, 0UL, null);
                    else StartWorker(surfaceProfile, t.RasterHash, t.Raster);
                    phase = Phase.Building;
                    break;
                case Phase.Building:
                    if (!workerDone) return;
                    if (workerError != null)
                    {
                        Fail(workerError);
                        return;
                    }
                    phase = Phase.Binding;
                    break;
                case Phase.Binding:
                    Bind();
                    break;
                case Phase.Running:
                    Hook();
                    break;
            }
        }

        private void StartWorker(SurfaceTemperatureProfile surface, ulong rasterHash, TerrainRaster raster)
        {
            RasterHash = rasterHash;
            double radius = home.Radius, day = home.rotationPeriod, kpa = home.atmospherePressureSeaLevel;
            bool solid = home.hasSolidSurface, ocean = home.ocean;
            string dir = CacheDir;
            workerDone = false;
            workerError = null;
            worker = new Thread(() =>
            {
                try
                {
                    // S0 P20 R3: the build's inputs in one record, the same steps as the tables warm-up (FieldBuildInputs: sheet, stub,
                    // definition hash), written into the tables folder so that the runner's warm-up builds the game's key; the sheet carries
                    // the body's s_v from I6 (FieldBuildInputs.Sheet -> BodyWeather.SheetOf, D-MOD-1 G4)
                    var inputs = new FieldBuildInputs
                    {
                        RadiusM = radius, SiderealDayS = day, Solid = solid, Ocean = ocean, SurfaceKpa = kpa,
                        SurfaceK = FieldBuildInputs.Values(surface), RasterHash = rasterHash,
                    };
                    ScaleSheet sheet = inputs.Sheet();
                    stub = inputs.Stub(sheet);
                    WeatherSource = stub.Source;
                    ulong hash = inputs.DefinitionHash();
                    DefinitionHash = hash;
                    if (dir != null)
                    {
                        try
                        {
                            inputs.Save(System.IO.Path.Combine(dir, FieldBuildInputs.RecordFile));
                        }
                        catch (Exception e)
                        {
                            AtmospheresLog.Say("S0 field host: the build inputs record could not be written (" + e.GetType().Name + ": " + e.Message + ")");
                        }
                    }
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    string note;
                    // N5: the bakes' parallel loops at below-normal priority, one core left to the game
                    FieldParallel.SetBackground(true);
                    float[] cells;
                    field = FieldTables.BuildProduct(stub, hash, dir, out cells, out note);
                    // S0 P17 the terrain transform on P11's raster (FieldBuildInputs.Vertical: the vertical map, the stub's base offsets)
                    field.Vertical = FieldBuildInputs.Vertical(field, stub, sheet, raster, radius);
                    if (field.Vertical != null)
                    {
                        double share, landShare;
                        field.Vertical.BaseInRock(0, field.Types[0].BaseM, out share, out landShare);
                        AtmospheresLog.Say("S0 field host: vertical map " + field.Vertical.Note + ", H_b " + field.Vertical.BlendDepthM.ToString("0") +
                                           " m; Cu base inside rock on " + (100.0 * landShare).ToString("0.0") + " % of the map's land texels");
                    }
                    ceiling = cells;
                    TablesNote = note;
                    noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                        SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
                    BuildSeconds = watch.Elapsed.TotalSeconds;
                    Built = new FieldBuild(inputs, field, noise, cells, stub, hash, note, BuildSeconds);
                    AtmospheresLog.Say("S0 field host: field built in " + watch.Elapsed.TotalSeconds.ToString("0.0") + " s (tables: " + note
                                       + "; definition hash " + hash.ToString("x16") + "; weather input " + StubI1.Label + ", " + StubPlace.ViewDataLine + ")");
                }
                catch (Exception e)
                {
                    workerError = "the field build failed: " + e.GetType().Name + ": " + e.Message;
                    field = null;
                }
                finally
                {
                    FieldParallel.SetBackground(false);
                    workerDone = true;
                }
            }) { IsBackground = true, Name = "ReDefinition S0 field build", Priority = System.Threading.ThreadPriority.BelowNormal };
            worker.Start();
            Say("on, building the field on a worker thread");
        }

        private void Bind()
        {
            string error;
            renderer = FieldHostRenderer.Create(out error);
            if (renderer == null)
            {
                Fail("the bundle's shaders: " + error);
                return;
            }
            // GF1: the bind draws the field as built, in the stub's chart (P03's place, R9); the generator's builds then follow the camera
            PlaceFrame place = FieldHostFrame.PlaceOn(home.Radius);
            field.BodyRadiusM = home.Radius;
            field.AdvectCos = 1.0;
            field.AdvectSin = 0.0;
            field.AdvectOffsetX = field.AdvectOffsetY = null;
            chart = FieldChart.OfStub(place, field.Map);
            ChartKind = "stub (P03's place, the painted fallback)";
            ChartAnchorLatDeg = place.LatitudeDeg;
            ChartAnchorLonDeg = place.LongitudeDeg;
            prevMove = prevMoveAfter = false;
            PositionProbe = Position;
            try
            {
                renderer.Bind(field, place, noise, ceiling);
            }
            catch (Exception e)
            {
                Fail("the bind failed: " + e.GetType().Name + ": " + e.Message);
                return;
            }
            OccupiedRegion region = FieldHostFrame.RegionOf(field, place, stub.HEffM);
            // the layer's top over the sea (the limb view's dip; P17: not the shell top the vertical map widens over land, so the views stay
            // where they were)
            RegionTopM = Math.Max(field.Types[0].TopM, field.Types[1].TopM);
            HasVerticalMap = field.Vertical != null;
            // the march settings at the quality tier in force at the bind (N_max per tier, D-FPS-2: Medium 192); a tier change takes effect
            // at the next bind
            ReDefinition.Core.QualityTier tier = QualityProfile.Effective();
            frameCore = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings((int)tier), CoverUnion.DecorrelationLengthM(stub.Sheet));
            // P20: the field's I1 input over the bound field (it starts on the stub, as built and bound, and says so)
            StopFeed(false);
            if (FieldReadsGenerator)
            {
                ResetApplyRows();
                prevApplied = prevAfter = prevStaged = false;
                // check F4: no probe mark carried into a new bind
                ProbeActionUntilFrame = int.MinValue;
                hitchHeldRow = probeHeldRow = 0;
                uploadHitchRow = uploadProbeRow = 0;
                lastSwapFrame = int.MinValue / 2;
                carriedBuilds = carriedFallbacks = carriedReadbacks = carriedDecodeErrors = carriedBuildErrors = carriedWarpBuilds = 0;
                NewFeed();
            }
            else SayInput("stub (FieldReadsGenerator off)");
            phase = Phase.Running;
            Say("on, bound; drawing in flight over " + home.bodyName + "; tier " + tier + ", N_max " + frameCore.Settings.NMax.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
        }

        private void Fail(string why)
        {
            phase = Phase.Failed;
            Unhook();
            StopFeed(true);
            StopGenerator();
            if (renderer != null) renderer.Dispose();
            renderer = null;
            FieldGpuObjects = 0;
            FieldGpuBytes = 0;
            AccumulatedColour = null;
            MarchColourLattice = MarchStatsLattice = null;
            Say("FAILED: " + why);
        }

        private void Hook()
        {
            if (hooked) return;
            Camera.onPreCull += PreCull;
            hooked = true;
        }

        private void Unhook()
        {
            if (!hooked) return;
            Camera.onPreCull -= PreCull;
            hooked = false;
            if (frameCore != null) frameCore.Reset();
        }

        // Camera 00's pre-cull: the pose of the frame that is about to render.
        private void PreCull(Camera cam)
        {
            // GF4 THE MAP VIEW (global-feed DESIGN 2.4 / 4 GF4; R2 answered in code): with the map view on, Camera 00 does not render and the
            // map's planetarium camera draws scaled space; the SAME renderer attaches to it (FieldHostRenderer.Frame attaches to the camera
            // it is given; no second renderer): its pose in body metres from the scaled position (GameGlobals.ScaledToWorld), its own depth
            // read as the scene depth with the scaled projection's planes x ScaleFactor (FieldHostRenderer.DepthScale; reversed-Z depth is
            // invariant under scaling eye depth, near and far together, so the cloud depth written back is in the map camera's units), the
            // body's sphere ends every ray as in flight (Composite pass 0)
            Camera mapCam = GameGlobals.MapCamera;
            bool mapMode = mapCam != null;
            Camera main = mapMode ? mapCam : FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            if (cam == null || cam != main || renderer == null) return;
            long tp0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool moveFrame = prevMove;
            try
            {
                // GF-PKG-3 item 4: in the tracking station (no vessel, no SOI) the home body is drawn whatever the camera targets
                bool ts = GameGlobals.InTrackingStation;
                CelestialBody active = ts ? home : GameGlobals.MainBody;
                // check F6: the tracking station has its own switch (the map view's does not turn it off)
                bool homeBody = active != null && active == home && (ts ? TrackingStationOn : mapMode ? MapViewOn : true);
                MapFrame = mapMode && homeBody;
                TrackingStationFrame = ts && homeBody;
                renderer.DepthScale = mapMode ? (float)GameGlobals.ScaledFactor : 1f;
                if (!enabled || !homeBody || !RendererGate(home))
                {
                    LastPasses = renderer.Frame(null, null, false, false);
                    frameCore.Reset();
                    return;
                }
                Transform t = cam.transform;
                Vector3d bodyWorld = home.position;
                // GF2 (D-LIGHT-SRC-1): the sun is the game's star that lights the home body (GameGlobals.StarOf), not a fixed body
                CelestialBody star = GameGlobals.StarOf(home);
                if (star == null)
                {
                    LastPasses = renderer.Frame(null, null, false, false);
                    frameCore.Reset();
                    return;
                }
                if (star != lastStar)
                {
                    lastStar = star;
                    StarName = star.bodyName;
                    AtmospheresLog.Say("S0 field host: the field is lit by " + star.bodyName + " (the star up " + home.bodyName + "'s chain of reference bodies)");
                }
                var pose = new HostPose
                {
                    CameraWorld = mapMode ? D(GameGlobals.ScaledToWorld(t.position)) : D(t.position),
                    ForwardWorld = D(t.forward),
                    UpWorld = D(t.up),
                    RightWorld = D(t.right),
                    SunWorld = D(star.position),
                    SunRadiusM = star.Radius,
                    Body = BodyFrame.FromSurfacePoints(D(bodyWorld), D(home.GetWorldSurfacePosition(0.0, 0.0, 0.0)),
                        D(home.GetWorldSurfacePosition(0.0, 90.0, 0.0)), D(home.GetWorldSurfacePosition(90.0, 0.0, 0.0))),
                    FovYDeg = cam.fieldOfView,
                    Width = cam.pixelWidth,
                    Height = cam.pixelHeight,
                    DisplayHeight = Screen.height,
                    RenderUt = Planetarium.GetUniversalTime(),
                };
                // R3 (D-BATCH-1): the test DLL's shell-wide bound switch; GF3: the coarse far level draws over the whole shell
                // GF-BUGS-1 item 4: the shell-wide bound only while a cube is drawn (without one, the chart's clamped edge texels would be
                // drawn over the whole shell: the off state's stretched blocks in k20b 20261219-005257 v8)
                frameCore.WideBound = WideBound || CoarseLevel && renderer.CoarseReady;
                renderer.CoarseOn = CoarseLevel;
                if (feed != null)
                {
                    // GF-PKG-2 item 3: the W-state blend for a cube the feed marked (its length: the last build job's seconds)
                    bool blend = feed.BlendVersion == feed.CoarseVersion;
                    int blendsBefore = renderer.CoarseBlends;
                    bool fresh = feed.CoarseVersion != shownCoarseVersion;
                    shownCoarseVersion = feed.CoarseVersion;
                    renderer.SetCoarse(feed.Coarse, feed.CoarseVersion, blend, FieldHostRenderer.BlendLength(feed.LastJobSeconds));
                    if (fresh && blend && renderer.CoarseBlends == blendsBefore)
                    {
                        BlendRefused++;
                        ApplyJumpMax = Max(ApplyJumpMax, feed.LastApplyJump);
                    }
                }
                else renderer.SetCoarse(null, -2);
                CoarseReady = renderer.CoarseReady;
                CoarseLiftM = renderer.CoarseLiftM;
                // gf-pkg-5 item 1: the march's NaN-zeroed pixels (FieldHostRenderer.NanPixels*), reset on the probe's request
                if (ResetNanWanted)
                {
                    renderer.ResetNanCount();
                    ResetNanWanted = false;
                }
                MarchNanPixelsMax = renderer.NanPixelsMax;
                MarchNanPixelsSum = renderer.NanPixelsSum;
                MarchNanFrames = renderer.NanFrames;
                CoarseBlendWeight = renderer.BlendWeightNow;
                CoarseRimDifference = feed != null ? feed.CoarseRimDifference : double.NaN;
                CoarseBuildSeconds = feed != null ? feed.CoarseBuildSeconds : double.NaN;
                FieldCoarseCube cube = feed != null ? feed.Coarse : null;
                CoarseGlobalI1Total = cube != null ? cube.GlobalI1Total : double.NaN;
                CoarseGlobalS0 = cube != null ? cube.GlobalS0 : double.NaN;
                CoarseGlobalCu = cube != null ? cube.GlobalCu : double.NaN;
                CoarseGlobalDeck = cube != null ? cube.GlobalDeck : double.NaN;
                // GF-PKG-2 item 1: what the disc rows read (the cube shown, the body frame, the chart shown and its rect)
                ShownCube = cube;
                LastBody = pose.Body;
                LastBodyValid = true;
                ShownPlace = feed != null && feed.Applied != null && !feed.Applied.Stub ? feed.Applied.Place : null;
                ReDefinition.Atmospheres.DensityField.Stub.FieldWeatherMap sm = field.Map;
                // check F6: fixed arrays, filled in place (no per-frame allocation)
                ShownRect[0] = sm.OriginXM;
                ShownRect[1] = sm.OriginYM;
                ShownRect[2] = sm.OriginXM + sm.Nx * (double)sm.TexelM;
                ShownRect[3] = sm.OriginYM + sm.Ny * (double)sm.TexelM;
                FlatTopM = Math.Max(field.Types[0].TopM, field.Types[1].TopM);
                TypeTopM[0] = field.Types[0].TopM;
                TypeTopM[1] = field.Types[1].TopM;
                LayerMidM = 0.5 * (Math.Min(field.Types[0].BaseM, field.Types[1].BaseM) + FlatTopM);
                // GF-PKG-4 item 1: the shell-wide bound reaches the lifted top (the largest lift the shader draws), not the flat top
                frameCore.WideLiftM = renderer.LiftMaxM;
                WideBoundLiftM = frameCore.WideBound ? renderer.LiftMaxM : double.NaN;
                HostFrame f = frameCore.Step(pose);
                // GF4 (DESIGN 2.4 "the chart keeps following the active vessel's nadir"; check F4): in the map view the chart follows the
                // active vessel's nadir (its body-frame position), not the map camera's
                // GF-PKG-3 item 4: without an active vessel (the tracking station) the chart follows the map camera's nadir, the point the
                // camera looks down on (DESIGN 2.4 TS: "the chart anchored at the visible point")
                Vessel v = mapMode && !ts ? GameGlobals.ActiveVessel : null;
                if (!mapMode || v == null) NadirOf(pose, f, f.Camera.Position);
                else NadirOf(pose, f, pose.Body.Point(D(v.GetWorldPos3D())));
                Action<HostPose, HostFrame> tap = PoseTap;
                if (tap != null) tap(pose, f);
                LastRightAgreement = f.RightAgreement;
                LastHandedness = pose.Body.WorldHandedness;
                // B1: a body frame that does not reproduce the game camera's right would draw the clouds mirrored: draw nothing, warn once
                if (f.RightAgreement < MinRightAgreement)
                {
                    if (!mirrorWarned)
                    {
                        mirrorWarned = true;
                        AtmospheresLog.Say("S0 field host: WARNING the body frame does not reproduce the camera (right agreement "
                                           + f.RightAgreement.ToString("0.000") + ", world handedness " + pose.Body.WorldHandedness.ToString("0")
                                           + ", lon-90 orthogonality " + pose.Body.Orthogonality.ToString("0.000000") + "); nothing is drawn");
                    }
                    LastPasses = renderer.Frame(null, null, false, false);
                    frameCore.Reset();
                    return;
                }
                renderer.SetTime(pose.RenderUt);
                // GF4: in the map view every depth of the map camera counts (its planet is the scaled body)
                renderer.SceneDepthMaxM = DepthMaxM(home);
                if (mapMode) renderer.SceneDepthMaxM = 0f;
                // GF-PKG-4 item 2: a pending cube slice waits for its own calm frame (bounded as the swap's hold)
                renderer.CoarseUploadHold = S0ApplyLog.UploadHold(Time.frameCount, lastSwapFrame, Time.unscaledDeltaTime * 1000.0, uploadHitchRow,
                    ProbeActionUntilFrame, uploadProbeRow);
                LastPasses = renderer.Frame(cam, f, true, true);
                // GF5: the renderer's GPU resources (about 40 textures; sizes only, no GPU work), read AFTER Frame (code check F1: Frame
                // rebuilds the targets on a cell change, so a read before it reports the previous cell's sizes)
                FieldGpuObjects = renderer.GpuObjects;
                FieldGpuBytes = renderer.GpuBytes;
                if (renderer.CoarseUploadHeld)
                {
                    CoarseUploadHoldFrames++;
                    bool swapHeld = Time.frameCount - lastSwapFrame <= 1;
                    if (!swapHeld && S0ApplyLog.ProbeHold(Time.frameCount, ProbeActionUntilFrame, uploadProbeRow)) uploadProbeRow++;
                    else if (!swapHeld) uploadHitchRow++;
                }
                else if (!renderer.CoarseUploadPending)
                {
                    // GF-PKG-4 code check F1: the holds are bounded PER CUBE, not per slice (reset only once the whole cube is up): with
                    // every frame over the floor a per-slice reset made 12 slices x 30 frames, past the blend's busy time
                    uploadHitchRow = 0;
                    uploadProbeRow = 0;
                }
                if (FieldHostPlan.TouchesScreen(LastPasses))
                {
                    DrawCount++;
                    AccumulatedColour = renderer.AccumulatedColour;
                    MarchColourLattice = renderer.MarchColourLattice;
                    MarchStatsLattice = renderer.MarchStatsLattice;
                }
                // GF2: the fade's frame (measured one frame later) and state; the sun per place at the camera and the rect's corners
                prevFadeFrame = renderer.LastFadeWeight > 0f && FieldHostPlan.TouchesScreen(LastPasses);
                prevFadeSkip = prevMove || FadeMeasurePause;
                FadeActive = renderer.Fading;
                FadeProgress = renderer.FadeProgress;
                SunRows(pose, f);
                // gf-pkg-6 item 2: the centre pixel's star elevation of this drawn frame (the warp and map pictures' lit-side rows)
                PictureCentreRow(pose, home.Radius, Time.frameCount);
                frameFailures = 0;
                if (moveFrame) MovePreCullMsMax = Max(MovePreCullMsMax, (System.Diagnostics.Stopwatch.GetTimestamp() - tp0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            }
            catch (Exception e)
            {
                // N2: a single failed frame is skipped; FrameFailureLimit in a row stop the host (switch off and on to retry)
                frameFailures++;
                AtmospheresLog.Say("S0 field host: a frame failed (" + frameFailures + " in a row): " + e.GetType().Name + ": " + e.Message);
                if (frameFailures >= FrameFailureLimit) Fail("a frame failed " + frameFailures + " times in a row: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // GF1: the camera's nadir and the active vessel's surface velocity in the body frame (the next frame's target chart) and the nadir's
        // place in the chart shown (rows; the warp row's frames outside the rect).
        // GF4: at is the body-frame point whose nadir the chart follows (the camera in flight, the active vessel in the map view)
        private void NadirOf(HostPose pose, HostFrame f, Double3 at)
        {
            Double3 cam = at;
            if (!(cam.Length > 0.0)) return;
            lastNadir = cam.Normalized;
            TrackVelocity(pose);
            haveNadir = true;
            if (chart == null || field == null) return;
            double x, y, cx, cy;
            chart.Place.ChartOf(lastNadir, out x, out y);
            chart.Centre(field.Map, out cx, out cy);
            CameraChartDx = x - cx;
            CameraChartDy = y - cy;
            if (chart.Stub) return;
            FramesNadirCounted++;
            double half = FieldChart.ResetM(field.Map);
            if (Double3.Dot(lastNadir, chart.Place.Up) <= 0.0 || Math.Abs(x - cx) > half || Math.Abs(y - cy) > half) FramesNadirOutside++;
        }

        // GF1: the active vessel's surface velocity in the body frame from its body-frame positions over game time (FieldChart.TrackBaselineS
        // apart); a speed above MaxTrackSpeedMs is a jump and restarts the count of good samples (TargetChart defers a new anchor until
        // MinTrackSamples). KSP's srf_velocity is not used: right after SetShipOrbit (vessel on rails) it gave a pole ~77 deg off the track.
        private Double3 trackPos;
        private double trackUt = double.NaN;
        private int trackSamples;
        // a jump happened; once the track is known again the chart is checked against it (FieldChart.TrackMisaligned)
        private bool jumpPending;
        internal static int ChartRealigns { get; private set; }

        private void TrackVelocity(HostPose pose)
        {
            // GF-PKG-3 check F1 / F5: in the tracking station no vessel steers the track (a stale one neither); the track is known and still
            bool ts = GameGlobals.InTrackingStation;
            Vessel v = ts ? null : GameGlobals.ActiveVessel;
            if (v == null)
            {
                if (ts) FieldChart.StillTrack(out trackSamples, out jumpPending, out lastVelocity);
                return;
            }
            Double3 p = pose.Body.Point(D(v.GetWorldPos3D()));
            double dt = pose.RenderUt - trackUt;
            if (double.IsNaN(trackUt) || dt < 0.0)
            {
                trackPos = p;
                trackUt = pose.RenderUt;
                trackSamples = 0;
                return;
            }
            if (dt < FieldChart.TrackBaselineS) return;
            Double3 vel = (p - trackPos) * (1.0 / dt);
            trackPos = p;
            trackUt = pose.RenderUt;
            if (vel.Length > FieldChart.MaxTrackSpeedMs)
            {
                trackSamples = 0;
                jumpPending = true;
                return;
            }
            lastVelocity = vel;
            trackSamples++;
        }

        // CLEAN-1 THE RENDERER GATE (R31 "never both drawn"; CloudGates.S0FieldMayDraw): the field draws only while the product switches
        // select no other cloud renderer (the mod on, cloudSource None globally and for the body) and the own layer pass does not draw. K-S0's
        // preconditions (cloudSource None, ownClouds 0, weatherEffects 0) leave it open. A closed gate draws nothing (the buffer leaves the
        // camera, as off the home body); GateWhy says why ("" open), and the log line comes once per change.
        internal static bool GateOpen { get; private set; } = true;
        internal static string GateWhy { get; private set; } = "";

        private static bool RendererGate(CelestialBody b)
        {
            BodyClimate c = Bodies.Get(b);
            CloudSourceKind? bodySource = c != null ? c.Clouds.Source : null;
            bool layerPass = OwnCloudModule.Drawing;
            bool open = CloudGates.S0FieldMayDraw(AtmospheresSettings.Number, bodySource, layerPass);
            if (open != GateOpen)
            {
                GateOpen = open;
                GateWhy = open ? "" : CloudGates.S0FieldGateWhy(AtmospheresSettings.Number, bodySource, layerPass);
                AtmospheresLog.Say("S0 field host: renderer gate " + (open ? "open" : "closed (" + GateWhy + "): nothing is drawn"));
            }
            return open;
        }

        // The layer pass's rule for the greatest scene depth that counts (OwnCloudModule.Record, AerialPerspectivePlan.SceneDepthMaxM,
        // PRUEFPROTOKOLL 349): every depth while the body's ground is drawn, else only within twice the active vessel's largest unload range.
        internal static float DepthMaxM(CelestialBody b)
        {
            float unload = 0f;
            Vessel active = GameGlobals.ActiveVessel;
            VesselRanges ranges = active != null ? active.vesselRanges : null;
            if (ranges != null)
                unload = Mathf.Max(Mathf.Max(Mathf.Max(ranges.prelaunch.unload, ranges.landed.unload), Mathf.Max(ranges.splashed.unload, ranges.flying.unload)),
                                   Mathf.Max(Mathf.Max(ranges.subOrbital.unload, ranges.orbit.unload), ranges.escaping.unload));
            return AerialPerspectivePlan.SceneDepthMaxM(GroundActive(b), unload);
        }

        internal static bool GroundActive(CelestialBody b)
        {
            return b != null && b.pqsController != null && b.pqsController.isActive;
        }

        private static Double3 D(Vector3d v)
        {
            return new Double3(v.x, v.y, v.z);
        }

        private static Double3 D(Vector3 v)
        {
            return new Double3(v.x, v.y, v.z);
        }

        private static void Say(string status)
        {
            if (status == Status) return;
            Status = status;
            AtmospheresLog.Say("S0 field host: " + status);
        }

        public void Shutdown()
        {
            Unhook();
            StopFeed(false);
            StopGenerator();
            if (renderer != null) renderer.Dispose();
            renderer = null;
            FieldGpuObjects = 0;
            FieldGpuBytes = 0;
        }
    }
}
