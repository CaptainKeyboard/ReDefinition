using System;
using System.IO;
using System.Threading;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P07 THE GAME-SIDE S0 FIELD HOST (branch atmo/s0 only; S0-PLAN section 3 BRANCH: nothing of S0 reaches main before step 6).
    // ON BY DEFAULT (a-items item 1; S0-PLAN O8, REQUIREMENTS-TRACE A1 / B3 / P0): the field is the renderer of the cloud source
    // ReDefinition (CloudGates.S0FieldMayDraw), so a new install shows it. Only the test DLL switches it off (S0HostSwitch: a probe starts
    // with it off and switches it, P08's A-B-A-B); off, it records nothing and attaches nothing, so the game's frame is unchanged (screen
    // difference 0), and the old renderers of ReDefinition may draw (CloudGates.OldOwnRenderersMayDraw). On in flight over the home body it:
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
        private static volatile bool enabled = true;

        // On by default (the product); the test DLL's switch (S0HostSwitch; P08's S0Probe A-B-A-B). Off detaches at the next frame.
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
        // the last drawn frame's body frame and the layers' middle height above the sea (m; the probe's drawable reference)
        internal static CameraPose.BodyFrame LastBody { get; private set; }
        internal static double LayerMidM { get; private set; } = double.NaN;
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
        // A1 R2: reads the shared frame's history reset (ReDefinition.Api.Frame.HistoryResetReason) in PreCull
        private ApiBridge cutBridge;
        // A1 R2: the cloud history resets at a cut since the process started, and the last one's reason (record rows; no bar)
        internal static int CutResets { get; private set; }
        internal static string LastCutReason { get; private set; }
        private bool hooked;

        // S0 P20b THE GENERATOR'S I1 ON THE GAME PATH (D-P20-1; GeneratorI1Host: keyframe plan + gridded RDF with the snapshot worker + the
        // regime pass): started once the host draws, stepped every Tick from I12 (TimeService), released when the host is switched off.
        // Host off (only the test DLL's S0HostSwitch) nothing of it exists. Its compute shaders come from the bundle; without them it logs why and stays
        // off. The field is BUILT from P03's stub (types, tables, ceiling: keyed and cached as before); its weather (covers, base offsets)
        // then comes from the generator's I1 through the weather chain (GPF-1, RunChain).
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

        // GF-BIND: the generator being started (its GPU objects and uploads staged; the host uses it once its start is done)
        private GeneratorI1Host pendingGenerator;
        private StagedStart generatorStart;
        private SkeletonBody pendingGenBody;
        private float pendingLv;
        private ComputeShader pendingRegime;

        // one frame of the staged generator start; at its end the host takes the generator (or drops it on a failed step)
        private void RunGeneratorStart()
        {
            try
            {
                RunStart(generatorStart);
            }
            catch (Exception e)
            {
                DropPendingGenerator();
                SayGenerator("failed to start: " + e.GetType().Name + ": " + e.Message);
                return;
            }
            if (!generatorStart.Done) return;
            generator = pendingGenerator;
            regimeCompute = pendingRegime;
            generatorBody = pendingGenBody;
            generatorLv = pendingLv;
            pendingGenerator = null;
            generatorStart = null;
            pendingGenBody = null;
            pendingRegime = null;
            // D-GF-49 / draft B3: the first build of a body this session is the initial build (the pot's B_init for <= 3 s real), counted
            // from the frame the staged start completes; a body built before (SOI return, host off / on) builds at the ordinary B
            if (Initials.TakeInitial(home.bodyName))
            {
                pot.StartInitial(PotClockS());
                InitialBuilds++;
            }
            // G6: the rate classes on this body's lattice
            TimeService.SetLattice(generatorBody.Lattice);
            SayGenerator("started (VRAM " + generator.VramMb.ToString("0") + " MB)");
        }

        private void DropPendingGenerator()
        {
            if (pendingGenerator != null)
            {
                try
                {
                    pendingGenerator.Dispose();
                }
                catch (Exception)
                {
                    // a half-made host's release failed; nothing of it is used
                }
            }
            pendingGenerator = null;
            generatorStart = null;
            pendingGenBody = null;
            pendingRegime = null;
        }

        private void RunGenerator()
        {
            if (generator == null)
            {
                if (generatorStart != null)
                {
                    RunGeneratorStart();
                    return;
                }
                if (generatorTried) return;
                string e1, e2;
                ComputeShader rdf = AtmosphereShaders.GetCompute(RdfGridGpu.ComputeName, out e1);
                ComputeShader reg = AtmosphereShaders.GetCompute(RegimeI1Gpu.ComputeName, out e2);
                if (rdf == null || reg == null)
                {
                    generatorTried = true;
                    SayGenerator("not started: " + (rdf == null ? e1 : e2));
                    return;
                }
                // D-GF-41: the CPU part (the body's record, its SkeletonBody, the host's six skeletons) on a pool thread; this frame and the
                // next ones only ask whether it is done (k20b 173748: the generator's start held a 234 ms main-thread frame)
                if (generatorPrep == null)
                {
                    // GF5: the bound body's raster; the KSP reads here on the main thread
                    TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(home);
                    TerrainRaster raster = listed != null ? listed.Raster : null;
                    double year = home.orbit != null ? home.orbit.period : 0.0, radius = home.Radius;
                    GeneratorFacts facts = Facts();
                    string meanDir = CacheDir;
                    generatorPrep = System.Threading.Tasks.Task.Run(() => PrepareGenerator(facts, raster, year, radius, meanDir));
                    return;
                }
                if (!generatorPrep.IsCompleted) return;
                // GF-BUGS-4 check F8: the constructor is start work too; not in a tick whose start budget another start already spent
                if (startRanThisTick && pot.StartBudgetMs(StartFloorMs()) <= 0.0) return;
                generatorTried = true;
                System.Threading.Tasks.Task<GeneratorPrep> prepTask = generatorPrep;
                generatorPrep = null;
                try
                {
                    GeneratorPrep prep = prepTask.Result;
                    BodyWeather weather = prep.Weather;
                    // G3 (composition / dynamics) and D-MOD-2 (the GPU slot ring): refused by name, the status row says why
                    if (prep.Body == null)
                    {
                        SayGenerator(weather.StatusRow);
                        return;
                    }
                    SkeletonBody body = prep.Body;
                    AtmospheresLog.Say("S0 field host: " + prep.MeanNote);
                    // the game reads only the packed state: no 120 B I1 records (D-GF-33); GF-BIND: its GPU objects and uploads staged
                    // (RunGeneratorStart from the next frame on)
                    var start = new StagedStart();
                    long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    pendingGenerator = new GeneratorI1Host(rdf, reg, body, CoverUnion.DecorrelationLengthM(weather.Sheet), false, prep.Skeletons,
                        (n, a, mb) => start.Add("generator." + n, a, mb));
                    // the constructor's own part (kernels, schedule, plan, the snapshot worker's threads, the body's small tables)
                    double constructMs = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    StartSteps.Record("generator.construct", constructMs);
                    NoteStartMs(constructMs);
                    startRanThisTick = true;
                    generatorStart = start;
                    pendingRegime = reg;
                    pendingGenBody = body;
                    pendingLv = CoverUnion.DecorrelationLengthM(weather.Sheet);
                    SayGenerator("starting (" + start.Count + " staged steps)");
                }
                catch (Exception e)
                {
                    DropPendingGenerator();
                    generator = null;
                    Exception inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                    SayGenerator("failed to start: " + inner.GetType().Name + ": " + inner.Message);
                }
                return;
            }
            if (!TimeService.Running) return;
            try
            {
                StepOvercast();
                TimeRecord t = TimeService.Current;
                if (ColdRestartWanted) ColdRestart();
                // LOAD PATH: the coarse stand-in (LoadPath.StandIn): the warp tier's slices before the generator's (rev 4 C.4 "drawn first")
                bool standIn = StandIn(t);
                StandInWanted = standIn;
                if (standIn) StandInFrames++;
                if (standIn) RunWarpTier(t, true);
                // D-GF-49 (replaces D-GF-35's urgent b_gen outside the budget): the generator's steps are booked in the frame's ONE pot
                // (BackgroundGpuPot) by their estimates before dispatch, inside B less the chain's reserve (GF-BUGS-4 check F1 / F4: no
                // borrowing ahead, rev 4 B4 / B7); urgent - the bracket would end within GeneratorLeadRealS real seconds (cold start, cut,
                // overcast force, warp) - is a row (B5 priority 2 runs before the tier); steps are cut to <= B / 4 (trace), to what is left
                // (raster, by its cost model, D-GF-97) or sliced finer (init / regime) so they fit; a step that does not fit waits for the next frame
                double lead = Math.Max(1.0, t.Rate) * GeneratorLeadRealS;
                int la, lb;
                double lal;
                bool urgent = !generator.TryBracket(t.WeatherUt + lead, out la, out lb, out lal);
                long held0 = generator.StepsDeferred;
                generator.FrameWithin(t, pot);
                if (generator.StepsLastFrame > 0)
                {
                    GeneratorDispatches++;
                    GeneratorSteps += generator.StepsLastFrame;
                    if (urgent) GeneratorUrgentDispatches++;
                }
                else if (generator.StepsDeferred != held0) GeneratorDeferredFrames++;
                GeneratorStepsDeferred = generator.StepsDeferred;
                GeneratorCutsKept = generator.CutsKept;
                GeneratorCutsDropped = generator.CutsDropped;
                if (!standIn) RunWarpTier(t, false);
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
        // on (a cut resets it; outside W it builds nothing); the weather chain reads its complete states while the full classes have no
        // bracket (RunChain). Released with the generator. Rows: states built, the stride, the chain on the tier (ChainReadsWarpTier).
        private WarpTierHost warpTier;
        private ComputeShader regimeCompute;
        internal static int WarpTierStates { get; private set; }
        internal static double WarpTierStrideS { get; private set; } = double.NaN;

        // GF-BUGS-1 check F5: the tier's own failure path: a tier that throws is released and stays off (WarpTierStatus says why); the
        // generator and the full classes run on (the field then has no bracket under W as before the tier)
        internal static string WarpTierStatus { get; private set; } = "off";
        private bool warpTierFailed;
        // GF-BUGS-1 check F2: the least real seconds between two tier states the field reads (GPF-1: the CPU build's share is gone with the
        // feed; the chain's bake is far below it)
        internal const double WarpStateMinRealS = 3.0;
        // GF-BUGS-1: the chain reads the tier's bracket only while its lag is at most this many strides (the feed's rule before GPF-1)
        internal const double MaxWarpLagStrides = 2.0;

        // standIn: LOAD PATH's coarse stand-in (the tier builds its bracket in any class, WarpTierHost.Frame)
        private void RunWarpTier(TimeRecord t, bool standIn)
        {
            if (warpTierFailed || warpTier == null) return;
            try
            {
                warpTier.MinStateRealS = WarpStateMinRealS;
                // D-GF-49: the tier's slice is the W weather's source: booked in the pot inside B less the chain's reserve (check F4: no
                // borrowing ahead); A3 H5: a state's upload (slot, heads, cell list) booked the same way, by its bytes
                warpTier.Frame(t, pot.Left() >= warpTier.SliceMs, pot.Left(), standIn);
                if (warpTier.DispatchedSlice) pot.TrySpend(warpTier.SliceMs);
                if (warpTier.UploadedState) pot.TrySpend(warpTier.UploadMsLast);
                if (warpTier.HeldSlice) WarpTierSlicesHeld++;
                if (warpTier.HeldUpload) WarpTierUploadsHeld++;
                WarpTierStates = warpTier.Frames;
                WarpTierStrideS = warpTier.Plan.StrideS;
            }
            catch (Exception e)
            {
                FailWarpTier(e);
            }
        }

        private void FailWarpTier(Exception e)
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
            DropPendingWarpTier();
            Exception inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
            SayWarpTier("FAILED (off until the host is switched on again): " + inner.GetType().Name + ": " + inner.Message);
        }

        // A3 H1 THE WARP TIER'S STAGED START (D-GF-54 / GF-BIND, rev 4 B8; field-host audit 2026-12-21 #1: the tier was built in ONE main-
        // thread frame the first time I12 named class W - the worker's Skeleton, its threads, the slot / heads / 3 MB lat/lon upload, the
        // held states' buffers - neither staged nor booked). Now as the generator's start: at the first frame I12 names W the CPU part (the
        // worker's Skeleton, the tier grid's lat/lon table) on a pool thread; then the constructor (no GPU object, no upload; StartSteps
        // "warp_tier.construct", off the frame's headroom like the generator's) and its staged steps (StartSteps "warp_tier.*") within the
        // frame's start budget, called in Tick before the producers like the other starts; the tier is used once its start is done
        // (until then the field reads no tier bracket, as before the tier existed). Rows: WarpTierStartS (from W named to the tier done),
        // ClassWatch (the worst frame of a class change)
        private System.Threading.Tasks.Task<WarpTierBuilder> warpTierPrep;
        private WarpTierHost pendingWarpTier;
        private StagedStart warpTierStart;
        private double warpTierStartS0 = double.NaN;
        internal static double WarpTierStartS { get; private set; } = double.NaN;
        internal static long WarpTierUploadsHeld { get; private set; }

        private void RunWarpTierStart()
        {
            if (warpTier != null || warpTierFailed || generator == null || !TimeService.Running) return;
            try
            {
                if (warpTierStart != null)
                {
                    RunStart(warpTierStart);
                    if (!warpTierStart.Done) return;
                    warpTier = pendingWarpTier;
                    pendingWarpTier = null;
                    warpTierStart = null;
                    warpTier.Gpu.Forces = generator.Forces;
                    WarpTierStartS = PotClockS() - warpTierStartS0;
                    SayWarpTier("started (VRAM " + warpTier.Gpu.VramMb.ToString("0") + " MB)");
                    return;
                }
                if (warpTierPrep == null)
                {
                    // LOAD PATH: also for the coarse stand-in (StandInWanted, last tick's rule) in any class
                    if ((TimeService.Current.RateClass != RateClass.W && !StandInWanted) || regimeCompute == null || generatorBody == null) return;
                    SkeletonBody body = generatorBody;
                    const int n = WarpTierGrid.DefaultN;
                    warpTierStartS0 = PotClockS();
                    // LOAD PATH (k20l 215558: warp_tier.worker 20.1 ms on the main thread): the worker's builder (cell list, tracks) here too
                    warpTierPrep = System.Threading.Tasks.Task.Run(() =>
                    {
                        WarpTierGrid.LatLonTable(n);
                        return new WarpTierBuilder(new ReDefinition.Atmospheres.Skeleton.Skeleton(body), n);
                    });
                    SayWarpTier("starting (its CPU part on a pool thread)");
                    return;
                }
                if (!warpTierPrep.IsCompleted) return;
                // GF-BUGS-4 check F8: the constructor is start work too; not in a tick whose start budget another start already spent
                if (startRanThisTick && pot.StartBudgetMs(StartFloorMs()) <= 0.0) return;
                System.Threading.Tasks.Task<WarpTierBuilder> prep = warpTierPrep;
                warpTierPrep = null;
                WarpTierBuilder builder = prep.Result;
                var start = new StagedStart();
                long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                pendingWarpTier = new WarpTierHost(regimeCompute, generatorBody, generatorLv, WarpTierGrid.DefaultN, WarpTierHost.DefaultSlices, generator, false,
                    builder.Skeleton, (nm, a, mb) => start.Add(nm, a, mb), builder);
                double constructMs = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                StartSteps.Record("warp_tier.construct", constructMs);
                NoteStartMs(constructMs);
                startRanThisTick = true;
                warpTierStart = start;
                SayWarpTier("starting (" + start.Count + " staged steps)");
            }
            catch (Exception e)
            {
                FailWarpTier(e);
            }
        }

        // a warp tier start in progress released with what its steps made
        private void DropPendingWarpTier()
        {
            if (pendingWarpTier != null)
            {
                try
                {
                    pendingWarpTier.Dispose();
                }
                catch (Exception)
                {
                    // a half-made tier's release failed; nothing of it is used
                }
            }
            pendingWarpTier = null;
            warpTierStart = null;
            warpTierPrep = null;
            warpTierStartS0 = double.NaN;
        }

        // A3 H1 THE WORST FRAME OF A WARP-CLASS CHANGE (rev 4 B8 rows): every running host frame's I12 class, the frame that just ended and
        // the host's tick (ClassChangeWatch; the probe's warp pass reads it per rate, HostOffCheck over the host time)
        internal static readonly ClassChangeWatch ClassWatch = new ClassChangeWatch();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void NoteClassFrame(double tickMs)
        {
            if (TimeService.Running) ClassWatch.Frame(TimeService.Current.RateClass, Time.unscaledDeltaTime * 1000.0, tickMs);
        }

        private static void SayWarpTier(string status)
        {
            if (status == WarpTierStatus) return;
            WarpTierStatus = status;
            AtmospheresLog.Say("S0 field host: warp tier " + status);
        }

        // D-GF-41: the generator's CPU part, made on a pool thread (no KSP or Unity call inside)
        private sealed class GeneratorPrep
        {
            internal BodyWeather Weather;
            internal SkeletonBody Body;
            // the systems' mean's store note and the body's construction time (logged on the main thread)
            internal string MeanNote;
            internal ReDefinition.Atmospheres.Skeleton.Skeleton[] Skeletons;
        }

        private System.Threading.Tasks.Task<GeneratorPrep> generatorPrep;

        private static GeneratorPrep PrepareGenerator(GeneratorFacts facts, TerrainRaster raster, double year, double radius, string dir)
        {
            // D-MOD-1: the home body's I6 generator record from its facts (column G2; composition and refusal G3)
            var p = new GeneratorPrep { Weather = BodyWeather.Resolve(facts) };
            if (p.Weather.Refusal != null || p.Weather.GpuRefusal != null) return p;
            // G4: the body's own sheet (its s_v from I6; on the home body equal to the field's)
            // D-GF-134: the systems' mean beside the field tables (SystemMeanStore, dir = CacheDir read on the main thread): a later start of
            // the same body reads it
            ulong meanKey = SystemMeanStore.Key(p.Weather.Sheet, radius, 0.0, year, GeneratorSeed, raster, true, facts.Surface);
            string meanNote;
            SystemMean stored = SystemMeanStore.TryLoad(dir, meanKey, out meanNote);
            var meanWatch = System.Diagnostics.Stopwatch.StartNew();
            p.Body = new SkeletonBody(p.Weather.Sheet, radius, 0.0, year, GeneratorSeed, raster, true, p.Weather, stored);
            if (stored == null && dir != null)
            {
                try
                {
                    SystemMeanStore.Save(dir, meanKey, p.Body.SystemsMean);
                    meanNote += "; computed and written";
                }
                catch (Exception e)
                {
                    meanNote += "; write failed (" + e.GetType().Name + ")";
                }
            }
            p.MeanNote = "systems' mean " + meanNote + ", body " + meanWatch.Elapsed.TotalMilliseconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms";
            p.Skeletons = GeneratorI1Host.PrepareSkeletons(p.Body);
            // GF-REBIND check F6: the cell steering's static tables here on the pool thread, not in the main thread's regime.cells step
            CellSteering.WarmUp();
            return p;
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
        // the chains, the CPU field and its build state), the chart's anchor reset at the next nadir, and the build started anew for the
        // next body from Idle (thermal probe, its raster gate, the field's tables keyed by its facts, its own generator)
        private void Rebind(CelestialBody next)
        {
            AtmospheresLog.Say("S0 field host: the active body is " + next.bodyName + " (bound: " + home.bodyName + "): rebinding (GF5)");
            Unhook();
            if (generator != null) SayGenerator("off (rebinding to " + next.bodyName + ")");
            StopGenerator();
            generatorTried = false;
            generatorPrep = null;
            terrainPrebuild = null;
            bindStart = null;
            if (renderer != null) renderer.Dispose();
            renderer = null;
            FieldGpuObjects = 0;
            FieldGpuBytes = FieldSharedBytes = 0;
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
            // D-GF-64 (4): the rebind's starts may take the floor until the last of them ends (RebindStartFloor)
            RebindFloor.Begin(PotClockS());
            phase = Phase.Idle;
            Say("on, rebinding to " + next.bodyName);
        }

        // GPF-1 item 3 (a) THE WEATHER CHAIN (FieldChainFeed / FieldChainGpu; DESIGN-GPU-FIELD rev 3 2, 7.2; D-GF-18 (2)): made with the
        // generator (its kernel warmed up at once), fed every frame from the bracket the field reads - the full classes' packed keyframes
        // (RegimeI1Gpu.Packed), else the warp tier's packed states on its grid (WarpTierGpu.PackedOf) under the lag rule (MaxWarpLagStrides) - and
        // rebaked only when that bracket or the shown UT moved on, in bands of <= 0.1 ms within the frame budget ChainBudgetMs. Released with
        // the generator (a rebind binds another body's radius).
        private FieldChainFeed chain;
        private bool chainTried;
        // H6 (a): the chain is a rebuild after a failure (RunChain's catch); its failures so far and the rebuilds they started (rows)
        private bool chainRestartedUnbaked;
        internal static int ChainFailures { get; private set; }
        // JOINT2-CHECK F2: the current chain's failed lift top readbacks already logged (0 for a new chain)
        private int liftReadbackFailuresSaid;
        internal static int ChainRestarts { get; private set; }
        // GF-BIND: the chain being started (its targets and warm-up staged)
        private FieldChainFeed pendingChain;
        private StagedStart chainStart;

        private void DropPendingChain()
        {
            if (pendingChain != null)
            {
                try
                {
                    pendingChain.Dispose();
                }
                catch (Exception)
                {
                    // a half-made chain's release failed; nothing of it is used
                }
            }
            pendingChain = null;
            chainStart = null;
        }
        internal static string ChainStatus { get; private set; } = "off";
        internal static int ChainBakes { get; private set; }
        // D-GF-21: the field draws from a baked chain front this frame (false: no weather, no clouds)
        internal static bool ChainBound { get; private set; }
        internal static int ChainBakesStarted { get; private set; }
        internal static int ChainDispatches { get; private set; }
        internal static bool ChainReadsWarpTier { get; private set; }
        // the shown pair's newer front comes from the warp tier (D-GF-40 check F1)
        internal static bool ChainShowsWarpTier { get; private set; }
        internal static double ChainFrontUt { get; private set; } = double.NaN;
        internal static double ChainLastSwapLagS { get; private set; } = double.NaN;
        internal static double ChainLastDispatchMs { get; private set; } = double.NaN;
        internal static double ChainBudgetMsLast { get; private set; } = double.NaN;
        // D-GF-49 THE ONE BACKGROUND POT PER FRAME (BackgroundGpuPot: B = min(cap, headroom to 20 ms - 0.05 ms), cap clamp(h / 2, 0.5, 4.0)
        // ms, the guard, the initial build's B_init for <= 3 s; D-GF-53): the generator (urgent or not), the warp tier and the chain's bake
        // and mix are booked in it (replaces D-GF-35's producer budget, whose urgent generator ran at b_gen outside it); the chain's reserve
        // is booked first. The bracket's lead that makes the generator urgent (real s)
        internal const double GeneratorLeadRealS = 40.0;
        private readonly BackgroundGpuPot pot = new BackgroundGpuPot();
        private double chainSpentLastMs;
        // the pot of the running host (the probe's window rows; null while off)
        internal static BackgroundGpuPot Pot { get; private set; }
        // the I3 initial events (rev 4 C.1: a body's first entry this session, and game / save load and revert - AUDIT 2026-12-21 H4): the
        // bodies whose first load and initial build ran since the last game-state reset (InitialEvents)
        internal static readonly InitialEvents Initials = new InitialEvents();
        internal static int InitialBuilds { get; private set; }
        // the initial builds a game-state reset started for the running generator (a row; H4)
        internal static int ResetInitialBuilds { get; private set; }
        // the pot clock (PotClockS) of the last game-state reset the host took (NaN: none; the probe's window start)
        internal static double ResetSeenAtS { get; private set; } = double.NaN;

        // H4: a game-state reset (TimeService GameLoaded / Revert cut) makes the next entries initial again; the running generator's cold
        // catch-up after the cut is the initial build (B_init for <= 3 s, rev 4 B3 / C.1)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void ObserveGameReset()
        {
            string running = generator != null && home != null ? home.bodyName : null;
            int resets = Initials.Resets;
            bool initial = Initials.ObserveReset(TimeService.Current.GameResetCounter, running);
            if (Initials.Resets != resets) ResetSeenAtS = PotClockS();
            if (!initial) return;
            pot.StartInitial(PotClockS());
            InitialBuilds++;
            ResetInitialBuilds++;
            AtmospheresLog.Say("S0 field host: game-state reset (" + TimeService.Current.Cut + "): the catch-up of " + running
                               + " is an initial build (H4)");
        }
        // ---------------------------------------------------------------- LOAD PATH (D-GF-105; LoadPath, LOAD-PATH-DESIGN)
        // rows: the scene the last field build started in and the last bind finished in; per scene entry the pot clock and frame; per flight
        // entry whether the chain had a front and the generator a bracket at its first tick, and the first drawn cloud frame after it
        internal static string BuildScene { get; private set; } = "";
        internal static string BindScene { get; private set; } = "";
        internal static string SceneNow { get; private set; } = "";
        internal static double SceneEntryS { get; private set; } = double.NaN;
        internal static int FlightEntries { get; private set; }
        internal static double FlightEntryS { get; private set; } = double.NaN;
        internal static int FlightEntryFrame { get; private set; }
        internal static bool FlightEntryHadFront { get; private set; }
        internal static bool FlightEntryWarm { get; private set; }
        internal static double FlightCloudS { get; private set; } = double.NaN;
        internal static int FlightCloudFrame { get; private set; }
        // the coarse stand-in: wanted this frame, frames it was wanted, the tier fronts swapped in outside class W
        internal static bool StandInWanted { get; private set; }
        internal static long StandInFrames { get; private set; }
        internal static int StandInFronts { get; private set; }
        // the chain's fades (FieldChainClock): started, running, from clear, weight, the largest weight step, the last one's real seconds
        internal static int ChainFades { get; private set; }
        internal static bool ChainFading { get; private set; }
        internal static bool ChainFadeFromClear { get; private set; }
        internal static double ChainFadeW { get; private set; } = double.NaN;
        internal static double ChainFadeMaxStepW { get; private set; }
        internal static double ChainLastFadeS { get; private set; } = double.NaN;
        // the generator's cuts kept / dropped (RdfKeyframePlan.KeepsAcrossCut)
        internal static int GeneratorCutsKept { get; private set; }
        internal static int GeneratorCutsDropped { get; private set; }
        // TEST SWITCH (the k20l start's lp.standin cell; off by default, never set by the host): the next running tick drops the generator's
        // keyframes and the tier's states and forces the chain's next front (a cold catch-up as after a cut that kept nothing)
        internal static volatile bool ColdRestartWanted;
        internal static int ColdRestarts { get; private set; }
        // check F5 (a): the field build's generation (a build abandoned by a rebind publishes nothing), whether the running build is a
        // pre-warm build, and the builds abandoned so far (a row)
        private volatile int buildGeneration;
        private bool buildPrewarm;
        internal static int AbandonedBuilds { get; private set; }
        // the worker cap in force (0: none; WorkerCap)
        internal static int CapThreads { get; private set; }
        // check F6: the generator's own fronts swapped in (count, pot clock of the last); check F2: fade mixes run beyond the pot
        internal static int GeneratorFronts { get; private set; }
        internal static double GeneratorFrontS { get; private set; } = double.NaN;
        internal static long FadeStepMixes { get; private set; }

        private void NoteSceneEntry(GameScenes scene)
        {
            SceneNow = scene.ToString();
            SceneEntryS = PotClockS();
            if (scene != GameScenes.FLIGHT) return;
            FlightEntries++;
            FlightEntryS = SceneEntryS;
            FlightEntryFrame = Time.frameCount;
            FlightEntryHadFront = ChainBound;
            int a, b;
            double al;
            FlightEntryWarm = generator != null && TimeService.Running && generator.TryBracket(TimeService.Current.WeatherUt, out a, out b, out al);
            FlightCloudS = double.NaN;
            FlightCloudFrame = 0;
        }

        // the stand-in rule this frame (LoadPath.StandIn)
        private bool StandIn(TimeRecord t)
        {
            if (generator == null) return false;
            int a, b;
            double al;
            bool brackets = generator.TryBracket(t.WeatherUt, out a, out b, out al);
            bool front = chain != null && chain.Clock.HasFront;
            return LoadPath.StandIn(brackets, front, chain == null || chain.Clock.ForceNext, ChainShowsWarpTier);
        }

        internal static double PotBMsLast { get; private set; } = double.NaN;
        internal static long GeneratorStepsDeferred { get; private set; }
        internal static long WarpTierSlicesHeld { get; private set; }
        internal static long ChainMixesHeld { get; private set; }
        // A3 H5: the bake's copies (mips, lift level copies) booked with their bands since the game started (estimated GPU ms)
        internal static double ChainCopyMsTotal { get; private set; }
        // A3 H3: chains / terrain chains whose render textures were lost (each started again through its staged path)
        internal static int ChainTargetLosses { get; private set; }
        internal static int TerrainTargetLosses { get; private set; }
        internal static double PotClockS() { return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency; }
        internal static long GeneratorUrgentDispatches { get; private set; }
        internal static long GeneratorDeferredFrames { get; private set; }
        // GPF-1-ITEM1-CHECK F1: the generator's GPU steps (several per frame inside the budget)
        internal static long GeneratorSteps { get; private set; }

        // D-GF-28 rows: the shown pair's weight and its UT behind the weather UT (s game), the bake's expected time (s game), bakes dropped
        // because their source slot was rewritten, the clock's swaps / jumps / largest weight step per frame (ChainClock; ResetRows)
        internal static double ChainShownW { get; private set; } = double.NaN;
        internal static double ChainShownLagS { get; private set; } = double.NaN;
        internal static double ChainBakeGameS { get; private set; } = double.NaN;
        // GPF-1 Done VRAM row: the weather's GPU memory by owner (MB; RunChain)
        internal static double GeneratorVramMb { get; private set; }
        internal static double WarpTierVramMb { get; private set; }
        internal static double ChainVramMb { get; private set; }
        internal static double TerrainChainVramMb { get; private set; }
        internal static int ChainSourceLost { get; private set; }
        internal static FieldChainClock ChainClock { get; private set; }
        // the source of the bake in progress (the warp tier or the full classes, its two buffers)
        private bool chainSrcTier;
        private int chainSrcA = -1, chainSrcB = -1;

        internal FieldChainGpu Chain { get { return chain != null ? chain.Gpu : null; } }
        // the shown pair's cover (the probe's drawable reference; null before the first bake)
        internal static RenderTexture ShownChainCover { get; private set; }
        internal static int ShownChainN { get; private set; }

        // the bracket of a weather UT: the full classes' packed keyframes, else the warp tier's states while its lag is at most
        // MaxWarpLagStrides strides
        private bool BracketAt(double ut, out ComputeBuffer a, out ComputeBuffer b, out int n, out int ba, out int bb, out double ta, out double tb,
            out bool tier)
        {
            a = b = null;
            n = L0Cube.N;
            ta = tb = 0.0;
            tier = false;
            double alpha, lag;
            if (generator.TryBracket(ut, out ba, out bb, out alpha))
            {
                a = generator.Regime.Packed(ba);
                b = generator.Regime.Packed(bb);
                ta = generator.KeyUtOf(ba);
                tb = generator.KeyUtOf(bb);
                return a != null && b != null && tb > ta;
            }
            if (warpTier != null && warpTier.TryBracket(ut, out ba, out bb, out alpha, out lag) && lag <= MaxWarpLagStrides * warpTier.Plan.StrideS)
            {
                a = warpTier.Gpu.PackedOf(ba);
                b = warpTier.Gpu.PackedOf(bb);
                n = warpTier.Gpu.GridN;
                ta = warpTier.KeyUtOf(ba);
                tb = warpTier.KeyUtOf(bb);
                tier = true;
                return a != null && b != null && tb > ta;
            }
            return false;
        }

        // D-GF-40 THE SOURCE UPGRADE AFTER A WARP (D-GF-36 map bug; k20m 20261220-151628: after the warp pass the field still read the warp
        // tier at 1x, field_input "(warp tier W)", screen opacity .069 -> .008). Under W every bake aims one bake time ahead (up to ~1.8e5 s
        // game at 100 000x) on the tier's coarse states; back in a full class the clock bakes again only when the shown UT nears that far
        // newer front - days at 1x - so the shown pair stayed the tier's. Outside W, once the generator brackets the next bake's target, a
        // front from the tier is replaced: a tier bake in progress or waiting is dropped and the next bake (the generator's) is shown as it
        // lands (one counted jump, the rate change's own; a cross-fade from coarse tier states would show their coarseness for its window).
        internal static int ChainTierUpgrades { get; private set; }

        private void UpgradeFromTier(TimeRecord t)
        {
            bool tierShown = newerSrcTier || chainSrcTier;
            if (!tierShown || t.RateClass == RateClass.W || !chain.Clock.HasFront || chain.Clock.ForceNext) return;
            int ga, gb;
            double alpha;
            if (!generator.TryBracket(t.WeatherUt + chain.BakeGameS * FieldChainClock.Margin, out ga, out gb, out alpha)) return;
            if (chainSrcTier && (chain.Gpu.Baking || chain.Gpu.Done))
            {
                chain.Gpu.Reset();
                chainSrcTier = false;
            }
            // the shown newer front stays the tier's until the jump swaps the generator's in (newerSrcTier follows that swap); ForceNext
            // keeps this from firing again before it
            chain.Clock.Force();
            ChainTierUpgrades++;
        }

        // the bake's source still holds its two keyframes (same buffers, same UTs, ready)
        private bool ChainSourceHolds()
        {
            FieldChainGpu g = chain.Gpu;
            return SourceHolds(chainSrcTier, chainSrcA, chainSrcB, g.BakeKeyA, g.BakeKeyB, g.BakeBufferA, g.BakeBufferB);
        }

        private bool SourceHolds(bool tier, int ia, int ib, double ta, double tb, ComputeBuffer a, ComputeBuffer b)
        {
            if (ia < 0 || ib < 0 || a == null || b == null) return false;
            if (tier)
                return warpTier != null && warpTier.KeyReady(ia) && warpTier.KeyReady(ib) && warpTier.KeyUtOf(ia) == ta && warpTier.KeyUtOf(ib) == tb
                       && ReferenceEquals(warpTier.Gpu.PackedOf(ia), a) && ReferenceEquals(warpTier.Gpu.PackedOf(ib), b);
            return generator != null && generator.KeyReady(ia) && generator.KeyReady(ib) && generator.KeyUtOf(ia) == ta && generator.KeyUtOf(ib) == tb
                   && ReferenceEquals(generator.Regime.Packed(ia), a) && ReferenceEquals(generator.Regime.Packed(ib), b);
        }

        // the newer front's source (the position row): its slots, and whether they still hold its keyframes this frame
        private bool newerSrcTier;
        private int newerSrcA = -1, newerSrcB = -1;
        internal static bool ChainNewerSourceHolds { get; private set; }
        internal static FieldChainGpu ShownChain { get; private set; }

        // GF-BIND: the chain's targets and its warm-up staged; the feed is taken once its start is done. GF-BUGS-4 check F6: called in Tick
        // BEFORE the producers, so the start takes the frame's headroom first and the generator / tier get what is left. True: a start
        // frame ran this tick (RunChain then waits for the next tick, as before)
        private bool RunChainStart()
        {
            if (chain != null || chainStart == null || generator == null || !TimeService.Running) return false;
            try
            {
                RunStart(chainStart);
            }
            catch (Exception ex)
            {
                DropPendingChain();
                SayChain("failed to start: " + ex.GetType().Name + ": " + ex.Message);
                return true;
            }
            if (!chainStart.Done) return true;
            chain = pendingChain;
            pendingChain = null;
            chainStart = null;
            SayChain("started (VRAM " + (chain.Gpu.Bytes / 1048576.0).ToString("0") + " MB)");
            return true;
        }

        private void RunChain()
        {
            if (generator == null || !TimeService.Running) return;
            if (chain == null)
            {
                // a pending start runs in RunChainStart
                if (chainStart != null) return;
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
                    var start = new StagedStart();
                    pendingChain = new FieldChainFeed(cs, L0Cube.N, home.Radius, (n, a, mb) => start.Add(n, a, mb));
                    chainStart = start;
                }
                catch (Exception ex)
                {
                    DropPendingChain();
                    SayChain("failed to start: " + ex.GetType().Name + ": " + ex.Message);
                }
                return;
            }
            try
            {
                // A3 H3 (rev 4 C.1: RenderTexture loss is a non-initial event): a chain whose targets (the three sets, the shown pair, the
                // lift copy) lost their GPU side is released with its terrain chain and started again through its staged start (chainTried
                // cleared: the next tick makes it; the terrain chain follows it as at a bind); no weather is drawn until its first bake
                if (chain.Gpu.TargetsLost())
                {
                    ChainTargetLosses++;
                    StopChain();
                    SayChain("render textures lost: starting again (staged)");
                    return;
                }
                TimeRecord t = TimeService.Current;
                // D-GF-49: what the pot has left for the chain (with the reserve the frame kept for it); its bake bands and mix are booked
                // after Run (estimates; the MinRows band and the first mix after a swap are the named exceptions)
                double budget = pot.Left(true);
                ChainBudgetMsLast = budget;
                chain.Advance(t.WeatherUt, t.Rate, Time.unscaledDeltaTime, budget);
                UpgradeFromTier(t);
                double target;
                if (chain.WantsBake(out target))
                {
                    // D-GF-28: the bracket of the bake's TARGET UT (ahead of the weather UT by a window): the full classes' packed keyframes,
                    // else the warp tier's states under the lag rule
                    ComputeBuffer a, b;
                    int n, ba, bb;
                    double ta, tb;
                    bool tier;
                    if (BracketAt(target, out a, out b, out n, out ba, out bb, out ta, out tb, out tier) && chain.Start(a, b, n, ta, tb, target))
                    {
                        chainSrcTier = tier;
                        chainSrcA = ba;
                        chainSrcB = bb;
                        ChainReadsWarpTier = tier;
                    }
                }
                else if (chain.Gpu.Baking && !ChainSourceHolds())
                {
                    // the bake's keyframe slot was rewritten (the tier's ring moved on): drop it, the next frame starts on the new bracket
                    chain.Gpu.Reset();
                    ChainSourceLost++;
                }
                int swaps0 = chain.Gpu.Swaps;
                // D-GF-49: the mix (the shown weather's motion) runs when the chain's budget holds it (the bake takes at most budget - MixMs,
                // FieldChainFeed.DispatchesFor; check F4: no borrowing ahead); else a weight-only mix waits
                bool mixAllowed = budget >= chain.MixMs;
                chain.Run(mixAllowed);
                // JOINT2-CHECK F2: each failed lift top readback once in the log and the status (its bake was dropped; the chain gives up
                // after FieldChainGpu.MaxLiftReadbackRun in a row through the catch below)
                if (chain.Gpu.LiftReadbackFailures != liftReadbackFailuresSaid)
                {
                    liftReadbackFailuresSaid = chain.Gpu.LiftReadbackFailures;
                    SayChain("bake dropped: " + chain.Gpu.LastLiftReadbackFailure + "; the shown front stays");
                }
                else if (chain.Gpu.LiftReadbackRun == 0 && ChainStatus != null && ChainStatus.StartsWith("bake dropped: ", StringComparison.Ordinal)
                         && chain.Gpu.Swaps != swaps0)
                    SayChain("running (a lifted bake swapped in after a dropped one)");
                pot.Charge(chain.SpentMsLastRun);
                ChainCopyMsTotal += chain.CopyMsLastRun;
                ChainMixesHeld = chain.MixesHeld;
                chainSpentLastMs = chain.SpentMsLastRun;
                if (chain.Gpu.Swaps != swaps0)
                {
                    // the swapped-in front's source (no bake starts between a Start and its swap, so the recorded source is its own; the
                    // position row's twin reads its keyframes)
                    newerSrcTier = chainSrcTier;
                    newerSrcA = chainSrcA;
                    newerSrcB = chainSrcB;
                    // LOAD PATH: a tier front outside class W is the coarse stand-in's
                    if (chainSrcTier && t.RateClass != RateClass.W) StandInFronts++;
                    // check F6: a front of the generator's own keyframes landed (the catch-up's end, before its fade)
                    if (!chainSrcTier)
                    {
                        GeneratorFronts++;
                        GeneratorFrontS = PotClockS();
                    }
                }
                FadeStepMixes = chain.FadeStepMixes;
                // LOAD PATH: the chain's fades (FieldChainClock)
                ChainFades = chain.Clock.Fades;
                ChainFading = chain.Clock.Fading;
                ChainFadeFromClear = chain.Clock.FadeFromClear;
                ChainFadeW = chain.Clock.Fading ? chain.Clock.FadeW : double.NaN;
                ChainFadeMaxStepW = chain.Clock.FadeMaxStepW;
                ChainLastFadeS = chain.Clock.LastFadeRealS;
                // D-GF-40 check F1: the SHOWN newer front's source (ChainReadsWarpTier is the bake's, set when a bake starts)
                ChainShowsWarpTier = chain.Gpu.Ready && newerSrcTier;
                ChainNewerSourceHolds = chain.Gpu.Ready && SourceHolds(newerSrcTier, newerSrcA, newerSrcB, chain.Gpu.NewerKeyA, chain.Gpu.NewerKeyB,
                    chain.Gpu.NewerBufferA, chain.Gpu.NewerBufferB);
                ShownChain = chain.Gpu;
                ChainBakes = chain.Gpu.Bakes;
                ChainBakesStarted = chain.BakesStarted;
                ChainDispatches = chain.Dispatches;
                ChainFrontUt = chain.Gpu.FrontUt;
                ChainLastSwapLagS = chain.LastSwapLagS;
                ChainLastDispatchMs = chain.LastDispatchMs;
                // the weight the shown pair was last mixed at (D-GF-33: the mix skips steps below a 1/16 texel move)
                ChainShownW = chain.Gpu.Ready ? chain.Gpu.MixW : double.NaN;
                ChainShownLagS = chain.Clock.LagS(t.WeatherUt);
                ChainBakeGameS = chain.BakeGameS;
                ChainClock = chain.Clock;
                // GPF-1 item 3 (c) / D-GF-28: the field reads the chain's SHOWN pair (no weather before the first bake)
                if (renderer != null)
                    renderer.SetChain(chain.Gpu.Ready ? chain.Gpu.Cover : null, chain.Gpu.Ready ? chain.Gpu.Height : null, chain.Gpu.N);
                ChainBound = renderer != null && chain.Gpu.Ready;
                ShownChainCover = chain.Gpu.Ready ? chain.Gpu.Cover : null;
                ShownChainN = chain.Gpu.N;
                RunTerrainChain();
                // GPF-1 Done VRAM row (D-VRAM-1): the weather's GPU memory by owner (counted from the buffers' and textures' sizes)
                GeneratorVramMb = generator != null ? generator.VramMb : 0.0;
                WarpTierVramMb = warpTier != null ? warpTier.Gpu.VramMb : 0.0;
                ChainVramMb = chain.Gpu.Bytes / 1048576.0;
                // RGHalf, its six layers and levels (a staged render texture or the one-step array)
                TerrainChainVramMb = FieldHostRenderer.TextureBytes(terrainTex) / 1048576.0;
            }
            catch (Exception e)
            {
                // AUDIT 2026-12-21 H6 (a): the chain is made anew from the next tick (RunChain -> a staged start within the frame's start
                // budget) unless the failed chain is itself such a rebuild that never swapped in a bake: one rebuild per bind's chain and
                // per front that worked after it, so a failure that repeats before any bake (a fault of this bind, not of the moment) ends
                // the chain until the next bind or off / on instead of looping. Every failure is logged with its count (ChainFailures, ChainRestarts rows)
                ChainFailures++;
                bool restart = !chainRestartedUnbaked || chain.Gpu.Swaps > 0;
                string what = e.GetType().Name + ": " + e.Message;
                if (restart)
                {
                    ChainRestarts++;
                    chainRestartedUnbaked = true;
                    chainTried = false;
                    SayChain("stopped (failure " + ChainFailures + ": " + what + "); made anew from the next tick");
                }
                else SayChain("stopped (failure " + ChainFailures + ": " + what + ", again before a bake of the rebuilt chain); off until the next bind");
                ShownChainCover = null;
                ShownChain = null;
                ChainNewerSourceHolds = false;
                ChainClock = null;
                chain.Dispose();
                chain = null;
                liftReadbackFailuresSaid = 0;
                ChainBound = false;
                ChainFading = false;
                if (renderer != null) renderer.SetChain(null, null, 0);
                StopTerrainChain();
            }
        }

        // GPF-1 item 4 THE TERRAIN CHAIN (Chain.FieldTerrainChain.FromRasters on a worker from the bound body's P11 rasters, once per chain;
        // uploaded as RGHalf; FieldChainGpu.SetTerrain starts the lift pass with the next bake) and the lift max chain handed to the renderer
        // with the front pair. H_b range for the lift: FieldTerrainChain.HbRange over the raster's lowest h_eff.
        private System.Threading.Tasks.Task<FieldTerrainChain> terrainBuild;
        private Texture terrainTex;
        private bool terrainFailed;
        // D-GF-64 (4): the bound body has no terrain raster (the flat field; no terrain upload belongs to the rebind's start)
        private bool terrainNone;
        internal static string TerrainChainStatus { get; private set; } = "off";
        internal static float LiftMaxM { get; private set; }
        // D-GF-28: the front's types' offset spread S (m; a row since D-GF-30)
        internal static float ChainSpreadM { get; private set; }
        // D-GF-136: the chain's failed lift top readbacks (each dropped its bake; a row)
        internal static int LiftReadbackFailures { get; private set; }

        private void RunTerrainChain()
        {
            if (chain == null || field == null) return;
            // A3 H3 (rev 4 C.1): a bound terrain chain that lost its render texture is released and built again through its staged upload
            // (the next ticks: worker build, StageTerrain, BindTerrainChain); the chain's lift pass stops at once (no bake reads the lost
            // texture; the bake in progress is dropped) and the field draws flat until the new one is bound
            RenderTexture terrainRt = terrainTex as RenderTexture;
            if (!ReferenceEquals(terrainRt, null) && FieldChainGpu.Lost(terrainRt))
            {
                TerrainTargetLosses++;
                chain.Gpu.SetTerrain(null, null);
                chain.Reset();
                StopTerrainChain();
                TerrainChainStatus = "render texture lost: building again (staged)";
                return;
            }
            // a staged upload pending (RunTerrainStart): no new build; the flat field until it is bound
            if (terrainTex == null && terrainBuild == null && terrainStart == null && !terrainFailed)
            {
                TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(home);
                TerrainRaster raster = listed != null ? listed.Raster : null;
                if (raster == null || raster.Heights == null || raster.HEff == null)
                {
                    TerrainChainStatus = "no raster (flat field)";
                    terrainNone = true;
                    return;
                }
                terrainNone = false;
                int n = chain.Gpu.N;
                float[] h = raster.Heights, he = raster.HEff;
                bool ocean = raster.Ocean;
                // LOAD PATH: the build started with the field build (PrewarmTasks) when it is of this raster and chain size
                if (terrainPrebuild != null && ReferenceEquals(terrainPrebuildHEff, he) && n == L0Cube.N && !terrainPrebuild.IsFaulted)
                {
                    System.Threading.Tasks.Task<FieldTerrainChain> pre = terrainPrebuild;
                    terrainPrebuild = null;
                    terrainBuild = pre.ContinueWith(x =>
                    {
                        terrainBuildHMin = terrainPrebuildHMin;
                        return x.Result;
                    });
                    terrainBuildHEff = he;
                    TerrainChainStatus = "building (pre-warmed)";
                    return;
                }
                // LOAD PATH (k20l 215558: chain.terrain_finish 17.8 ms on the main thread): the lowest h_eff over the raster (1.5 M texels)
                // on the build's pool thread too
                terrainBuild = System.Threading.Tasks.Task.Run(() =>
                {
                    float lowest = float.MaxValue;
                    for (int k = 0; k < he.Length; k++)
                        if (he[k] < lowest) lowest = he[k];
                    terrainBuildHMin = lowest;
                    return FieldTerrainChain.FromRasters(n, h, he, ocean);
                });
                terrainBuildHEff = he;
                TerrainChainStatus = "building";
                return;
            }
            if (terrainTex == null && terrainBuild != null && terrainBuild.IsCompleted)
            {
                if (terrainBuild.IsFaulted)
                {
                    // GPF-1-CODE-CHECK F8: not again every frame; the flat field until the next bind
                    TerrainChainStatus = "failed: " + terrainBuild.Exception.GetBaseException().Message;
                    terrainBuild = null;
                    terrainFailed = true;
                    return;
                }
                FieldTerrainChain g = terrainBuild.Result;
                // GF-BUGS-4 rebind fix: the upload staged (RunTerrainStart, before the producers like the other starts; rows chain.terrain*)
                terrainBuild = null;
                terrainStart = new StagedStart();
                terrainKeep.Clear();
                FieldChainBinding.StageTerrain(g, terrainStart, terrainKeep, t => terrainReady = t);
                terrainChain = g;
                TerrainChainStatus = "uploading (" + terrainStart.Count + " staged steps)";
                return;
            }
            LiftMaxM = chain.Gpu.LiftMaxM;
            ChainSpreadM = chain.Gpu.SpreadMaxM;
            LiftReadbackFailures = chain.Gpu.LiftReadbackFailures;
            if (renderer != null)
            {
                // GPF-1-CODE-CHECK F4: the terrain transform only together with a lifted front (before the first lifted bake swaps in, the
                // transform without its lift would clip the lifted cloud for ~1 s): the flat field until then
                Texture lifted = chain.Gpu.Ready && terrainTex != null ? chain.Gpu.Lift : null;
                renderer.SetTerrainChain(lifted != null ? terrainTex : null, lifted, chain.Gpu.LiftMaxM, BlendDepthM());
            }
        }

        // GF-BUGS-4 rebind fix: the terrain chain's staged upload (StageTerrain) and what it made so far (released if it is dropped)
        private StagedStart terrainStart;
        private readonly System.Collections.Generic.List<UnityEngine.Object> terrainKeep = new System.Collections.Generic.List<UnityEngine.Object>();
        private Texture terrainReady;
        private FieldTerrainChain terrainChain;

        // runs the terrain chain's pending start within the start budget (Tick, before the producers); binds it once done
        private void RunTerrainStart()
        {
            if (terrainStart == null || chain == null || field == null) return;
            double spent;
            try
            {
                spent = RunStart(terrainStart);
            }
            catch (Exception e)
            {
                DropTerrainStart();
                TerrainChainStatus = "failed: " + e.GetType().Name + ": " + e.Message;
                terrainFailed = true;
                return;
            }
            if (!terrainStart.Done) return;
            // D-GF-64 (4): the terrain chain's bind (17.5 ms main thread in k20b 035855) in a tick of its own, not on top of the last upload
            // range (a rebind's floor frame would carry both)
            if (spent > 0.0) return;
            terrainStart = null;
            terrainKeep.Clear();
            terrainTex = terrainReady;
            terrainReady = null;
            FieldTerrainChain g = terrainChain;
            terrainChain = null;
            long f0 = System.Diagnostics.Stopwatch.GetTimestamp();
            BindTerrainChain(g);
            double finishMs = (System.Diagnostics.Stopwatch.GetTimestamp() - f0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            StartSteps.Record("chain.terrain_finish", finishMs);
            NoteStartMs(finishMs);
        }

        private void DropTerrainStart()
        {
            foreach (UnityEngine.Object o in terrainKeep)
                if (o != null) UnityEngine.Object.Destroy(o);
            terrainKeep.Clear();
            terrainStart = null;
            terrainReady = null;
            terrainChain = null;
        }

        // the uploaded terrain chain bound: the H_b range, the chain's lift pass from the next bake
        // (RunTerrainChain hands it to the renderer with the lifted front; D-GF-30: the light volume keeps the stub's z range - the global
        // spread S widened it by ~2 x 2.2 km and darkened the coarse cascades, k20 K-S0-20261220-020133 flight_20km_overcast; S stays a row)
        // LOAD PATH (k20l 221842: 24 GC frames in the Space Center against 8 without the host, up to 155.9 ms): the one-off CPU work of
        // the generator's start (its record, SkeletonBody, the 5 skeletons, the cell steering tables: GeneratorPrep) and of the terrain
        // chain (FieldTerrainChain.FromRasters: 6 faces of N 512 + gutters with their levels, tens of MB of float arrays
        // and their temporaries) start with the field build - in the main menu when the build starts there - instead of after the bind in
        // the Space Center. Both depend only on the body's facts and raster, not on the game's UT or the GPU; RunGenerator and
        // RunTerrainChain take the finished tasks
        private System.Threading.Tasks.Task<FieldTerrainChain> terrainPrebuild;
        private float[] terrainPrebuildHEff;
        private volatile float terrainPrebuildHMin = float.MaxValue;

        private void PrewarmTasks(TerrainRaster raster)
        {
            if (generator == null && generatorStart == null && generatorPrep == null && !generatorTried)
            {
                double year = home.orbit != null ? home.orbit.period : 0.0, radius = home.Radius;
                GeneratorFacts facts = Facts();
                string meanDir = CacheDir;
                generatorPrep = System.Threading.Tasks.Task.Run(() => PrepareGenerator(facts, raster, year, radius, meanDir));
            }
            if (terrainPrebuild == null && raster != null && raster.Heights != null && raster.HEff != null)
            {
                int n = L0Cube.N;
                float[] h = raster.Heights, he = raster.HEff;
                bool ocean = raster.Ocean;
                terrainPrebuildHEff = he;
                terrainPrebuild = System.Threading.Tasks.Task.Run(() =>
                {
                    float lowest = float.MaxValue;
                    for (int k = 0; k < he.Length; k++)
                        if (he[k] < lowest) lowest = he[k];
                    terrainPrebuildHMin = lowest;
                    return FieldTerrainChain.FromRasters(n, h, he, ocean);
                });
            }
        }

        // the raster's h_eff the terrain chain was built from and its lowest value (the build task's; float.MaxValue: none)
        private float[] terrainBuildHEff;
        private volatile float terrainBuildHMin = float.MaxValue;

        private void BindTerrainChain(FieldTerrainChain g)
        {
            // LOAD PATH: the lowest h_eff came with the build (the pool thread), not a 1.5 M-texel loop here
            float hMin = terrainBuildHEff != null ? terrainBuildHMin : float.MaxValue;
            if (terrainBuildHEff != null) terrainHEff = terrainBuildHEff;
            terrainHEffMinM = hMin < float.MaxValue ? hMin : float.NaN;
            hbChart = null;
            float lo, hi;
            FieldTerrainChain.HbRange(field.Types, hMin < float.MaxValue ? hMin : 0f, stub != null ? stub.Sheet.Sv : BodyWeather.DefaultSv, out lo, out hi);
            chain.Gpu.SetTerrain(terrainTex, FieldTerrainChain.Params(field.Types, lo, hi).Packed());
            // D-GF-28: the fronts have no lift chain yet: the next bake (with its lift pass) is shown as it lands
            chain.Reset();
            TerrainChainStatus = "bound (H_b range " + lo.ToString("0") + " .. " + hi.ToString("0") + " m)";
            Debug.Log("[ReDefinition] S0 field host: terrain chain " + TerrainChainStatus + ", " + g.Note);
        }

        // GPF-1 THE BLEND DEPTH H_b OF THE CHART'S PLACE (before GPF-1 the feed's per-build value; GF1 CODE-CHECK fix 5's rule): the stub's
        // rule (P2-v4 4.T: BL depth above the local effective ground + 1 km Earth-eq / s_v, FieldVerticalMap.StubBlendDepthM) on the h_eff
        // of P11's raster at the chart rect's centre (the camera's nadir follows it), with the body's s_v; the stub's chart keeps the
        // stub's map value. Computed again only when the chart changes (one bilinear read).
        private float[] terrainHEff;
        private float terrainHEffMinM = float.NaN;
        private FieldChart hbChart;
        private float hbM;
        internal static double BlendDepthNowM { get; private set; } = double.NaN;

        private float BlendDepthM()
        {
            if (field == null || field.Vertical == null) return 0f;
            if (chart == null || chart.Stub || terrainHEff == null) return field.Vertical.BlendDepthM;
            if (!ReferenceEquals(chart, hbChart))
            {
                double cx, cy, lat, lon;
                chart.Centre(field.Map, out cx, out cy);
                chart.Place.LatLon(cx, cy, out lat, out lon);
                hbM = Terrain.FieldVerticalMap.StubBlendDepthM(field.Types, (float)L0CubeSampler.Bilinear(terrainHEff, lat, lon),
                    stub != null ? stub.Sheet.Sv : BodyWeather.DefaultSv);
                hbChart = chart;
                BlendDepthNowM = hbM;
            }
            return hbM;
        }

        private void StopTerrainChain()
        {
            terrainBuild = null;
            terrainFailed = false;
            terrainNone = false;
            DropTerrainStart();
            if (terrainTex != null) UnityEngine.Object.Destroy(terrainTex);
            terrainTex = null;
            terrainHEff = null;
            terrainBuildHEff = null;
            terrainHEffMinM = float.NaN;
            hbChart = null;
            BlendDepthNowM = double.NaN;
            TerrainChainStatus = "off";
            LiftMaxM = 0f;
            if (renderer != null) renderer.SetTerrainChain(null, null, 0f, 0f);
        }

        // D-GF-49: the chain's reserve in the frame's pot (BackgroundGpuPot.BeginFrame ran at the tick's start), booked before the generator
        // and the tier (GF-BUGS-4 check F1, rev 4 B5 priority 1): what the chain needs (BackgroundGpuPot.ChainReserveMs), at most
        // MaxReserveShare of B
        // the pot's frame (BackgroundGpuPot.BeginFrame on the frame that just ended); its own method so the engine call is compiled only when
        // the host is on (the off path runs in the tests without the engine)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void OpenPotFrame()
        {
            pot.BeginFrame(Time.unscaledDeltaTime * 1000.0, PotClockS());
        }

        private void BeginPotFrame()
        {
            if (chain != null)
                pot.SetReserve(BackgroundGpuPot.ChainReserveMs(pot.B, chain.Gpu.Baking, chain.Gpu.Ready && (chain.MixedLastRun || chain.MixHeldLastRun),
                    chain.MixMs, FieldChainFeed.SliceMsCap, chainSpentLastMs));
            Pot = pot;
            PotBMsLast = pot.B;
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
            liftReadbackFailuresSaid = 0;
            DropPendingChain();
            chainTried = false;
            chainRestartedUnbaked = false;
            ChainBound = false;
            ChainFading = false;
            ShownChainCover = null;
            ShownChain = null;
            ChainNewerSourceHolds = false;
            newerSrcA = newerSrcB = chainSrcA = chainSrcB = -1;
            ChainClock = null;
            if (renderer != null) renderer.SetChain(null, null, 0);
            StopTerrainChain();
        }

        private void StopGenerator()
        {
            StopChain();
            // GF-BIND: a generator start in progress is released with what its steps made
            DropPendingGenerator();
            if (warpTier != null)
            {
                warpTier.Dispose();
                SayWarpTier("off");
            }
            warpTier = null;
            // A3 H1: a tier start in progress is released with what its steps made
            DropPendingWarpTier();
            warpTierFailed = false;
            ChainReadsWarpTier = false;
            ChainShowsWarpTier = false;
            StandInWanted = false;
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
        // is rebuilt forced at the same UTs, and the weather chain bakes the forced keyframes as they come (GPF-1; before, a new feed).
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

        // The generator's forces set (null: the natural weather) and every keyframe rebuilt; the chain follows the new keyframes.
        private void ApplyForces(I11Force[] forces)
        {
            generator.Forces = forces;
            generator.Reset();
            if (warpTier != null)
            {
                warpTier.Gpu.Forces = forces;
                warpTier.Reset();
            }
            // GPF-1: the chain bakes the rebuilt keyframes as soon as their bracket is ready (same UTs, new content); the front stays drawn
            // until then. ChainBakesAtForce: the bakes finished before (a later bake is the forced weather's)
            if (chain != null) chain.Rebake();
            ChainBakesAtForce = ChainBakes;
        }

        internal static int ChainBakesAtForce { get; private set; }

        // LOAD PATH test switch (ColdRestartWanted): the generator's keyframes and the tier's states dropped, the chain's next front forced
        // (it fades in over the shown one), as after a cut that kept nothing
        private void ColdRestart()
        {
            ColdRestartWanted = false;
            generator.Reset();
            if (warpTier != null) warpTier.Reset();
            if (chain != null) chain.Rebake();
            ColdRestarts++;
            AtmospheresLog.Say("S0 field host: cold restart (test switch): the generator's keyframes and the tier's states dropped");
        }

        private static void SayOvercast(string status)
        {
            if (status == OvercastStatus) return;
            OvercastStatus = status;
            AtmospheresLog.Say("S0 field host: overcast force " + status);
        }

        // GPF-1 THE FIELD'S WEATHER INPUT (D-P20-3 item (1); D-GF-21): since GPF-1 the field reads the generator's I1 only through the GPU
        // weather chain (RunChain; the CPU feed with its readback, decode, map build, coarse cube, staging and swap is gone). FieldInput says
        // whether the field draws from a baked chain front, and why not (never silent); WeatherSource is Generator while it does.
        internal static string FieldInput { get; private set; } = "off";

        private void PublishInput()
        {
            string s;
            if (ChainBound) s = "generator I1 through the weather chain" + (ChainReadsWarpTier ? " (warp tier W)" : "");
            else if (chain == null) s = "no weather: the weather chain is " + ChainStatus + " (generator " + GeneratorStatus + ")";
            else s = "no weather: no chain front baked yet (generator " + GeneratorStatus + ")";
            SayInput(s);
            WeatherSource = ChainBound ? WeatherStateSource.Generator : stub != null ? stub.Source : WeatherStateSource.Unknown;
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

        // The frames the test DLL marks as its own work (pictures, placements, orbit sets; a new re-lay waits while it is set, bounded:
        // S0ApplyLog.ProbeHold)
        internal static volatile int ProbeActionUntilFrame = int.MinValue;
        // GF-PKG-4 item 2 / gf-pkg-6: the frame of the last chart move (GPF-1: the only swap left), and the hitch / probe holds of a new
        // re-lay in a row now (S0ApplyLog.UploadHold's bounds)
        private int lastSwapFrame = int.MinValue / 2;
        private int relayHitchRow, relayProbeRow;
        // GF-PKG-3 item 4: the scene of the last tick (a change resets the chart's anchor, as leaving the flight did)
        private GameScenes lastScene = GameScenes.LOADING;

        // GF1 THE CHART FOLLOWS THE CAMERA (D-GF-1; GPF-1: the target chart is applied in the frame it is made, no build to wait for: the
        // chart is the noise / light / site frame only, the weather is the chain's on the body): the move frames' and fade frames' rows,
        // the target from the last nadir, the follow.
        private void RunChart()
        {
            FlushHeldLines();
            if (renderer == null || field == null || chart == null) return;
            try
            {
                MeasureMoveFrames();
                MeasureFadeFrames();
                FieldChart next = TargetChart();
                lastFollowLogMs = 0.0;
                long tf0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool moveBefore = prevMove;
                if (!ReferenceEquals(next, chart)) FollowChart(next);
                // GF-BUGS-1 item 2: the move frame's main-thread parts (the follow without and with its log line)
                if (prevMove && !moveBefore)
                {
                    // GF-PKG-4 item 2: a chart move's frame and the next are no start frames of a re-lay (RelayHold)
                    lastSwapFrame = Time.frameCount;
                    MoveFollowMsMax = Max(MoveFollowMsMax, (System.Diagnostics.Stopwatch.GetTimestamp() - tf0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency - lastFollowLogMs);
                    MoveLogMsMax = Max(MoveLogMsMax, lastFollowLogMs);
                }
                // no move pending: the target is the chart shown (applied above) and the light volume is laid
                ChartSettled = renderer.Laid;
            }
            catch (Exception e)
            {
                AtmospheresLog.Say("S0 field host: the chart follow stopped: " + e.GetType().Name + ": " + e.Message);
                StubChart();
            }
        }

        // ---------------------------------------------------------------- GF1 FOLLOW (DECISIONS D-GF-1; FieldChart)
        //
        // THE FIELD FOLLOWS THE CAMERA over the generator's global I1 on the home body: every frame the camera's nadir and the active vessel's
        // surface velocity (Camera 00's pre-cull) give the target chart (FieldChart.Next of the chart shown); a target other than the one
        // shown is applied in the next tick (GPF-1: no build; RunChart), switching everything that holds chart metres at once (F4): the frame
        // core's place and region (history forgotten), the renderer's place and the light volumes' windows (shifted), the CPU map's rect and
        // the field's advection (the wind turned into the chart's axes, the noise kept on the body: the offsets below). Leaving the flight
        // scene (a scene switch, a quickload) resets the anchor at the next nadir. The bind starts in the stub's own chart (R9).
        private FieldChart chart;
        // the CPU map's rect as built (the stub's chart; Bind and StubChart put it back)
        private float stubOriginXM, stubOriginYM;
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
        // GF1 TEST SWITCH (S0Probe's gf1.reanchor cell; off by default, never set by the host): the chart shown is kept as the target (no
        // move), so a picture at a new pose shows the old chart; off, the move follows
        internal static volatile bool FollowHold;
        // the last applied move's shift (m; 0 for a reset)
        internal static double ChartLastShiftX { get; private set; }
        internal static double ChartLastShiftY { get; private set; }
        // no move pending: the chart shown is the target and the light volume is laid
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
        // the apply's own main-thread part <= 1.36 ms): THE MOVE FRAME'S PARTS (main-thread ms, the longest since ResetChartRows):
        // FollowChart without its log line, the log line, and the frame's pre-cull (the frame core's step and the renderer's recording: the
        // relay's start, the constants); GPF-1: no apply part any more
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
            MoveFollowMsMax = MoveLogMsMax = MovePreCullMsMax = double.NaN;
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
        // THE FAR LEVEL (GF3; GPF-1: the weather chain itself, global): while the chain is bound the march is bounded by the whole shell
        // (the shell-wide bound; before GPF-1 while a coarse cube was on the GPU). ON BY DEFAULT (GF-BUGS-1 item 4); the switch stays for the
        // comparison (the test DLL's k20b "off" state sets it false: the chart's region alone; FarLevelDefault back at the end)
        internal const bool FarLevelDefault = true;
        internal static volatile bool FarLevel = FarLevelDefault;
        // GF-BUGS-1 item 3: the accumulated cloud picture of the last drawn frame (RGBA: colour, a the opacity; the probe's realised cover
        // over the planet's disc)
        internal static RenderTexture AccumulatedColour { get; private set; }
        // GF-PKG-3 item 1 (diagnosis): the last march's lattice samples and stats (FieldHostRenderer.MarchColourLattice / MarchStatsLattice)
        internal static RenderTexture MarchColourLattice { get; private set; }
        internal static RenderTexture MarchStatsLattice { get; private set; }
        // GF4: the field drawn from the map view's camera (default on; the test DLL's map cell may switch it off for its comparison) and
        // whether the last drawn frame was a map-view frame
        internal static volatile bool MapViewOn = true;
        internal static bool MapFrame { get; private set; }
        // GF-PKG-3 item 4: whether the last drawn frame was the tracking station's (the planetarium camera there)
        internal static bool TrackingStationFrame { get; private set; }
        // GF-PKG-3 check F6: the field drawn in the tracking station (default on; independent of MapViewOn)
        internal static volatile bool TrackingStationOn = true;
        // GF5 (GF-PKG-4 code check F7): the renderer's GPU resources at the last drawn frame (FieldHostRenderer.GpuObjects / GpuBytes; 0 after
        // a release until the next body's renderer draws)
        internal static int FieldGpuObjects { get; private set; }
        internal static long FieldGpuBytes { get; private set; }
        // GF-BUGS-4 split check rev 2 R3: the session-cached part of FieldGpuBytes (FieldHostRenderer.SharedBytes; 0 with FieldGpuBytes), and
        // the session cache's bytes NOT in FieldGpuBytes (all of it during a BodyOff stay or before the home renderer draws again: ~108 MB)
        internal static long FieldSharedBytes { get; private set; }
        internal static long SessionCacheOutsideBytes { get { return Math.Max(0L, BindTextureCache.Bytes - FieldSharedBytes); } }
        // gf-pkg-5 item 1: the march pixels MarchWrite zeroed for a NaN colour or opacity since the last reset (ResetNanWanted), the largest
        // per frame and the frames read back
        internal static volatile bool ResetNanWanted;
        internal static uint MarchNanPixelsMax { get; private set; }
        internal static long MarchNanPixelsSum { get; private set; }
        internal static int MarchNanFrames { get; private set; }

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

        // the stub's chart back (the bind's chart; the chart follow failed): the CPU map's rect back on the stub's
        private void StubChart()
        {
            if (field == null || frameCore == null || renderer == null || chart == null || chart.Stub) return;
            PlaceFrame place = FieldHostFrame.PlaceOn(home.Radius);
            field.Map.OriginXM = stubOriginXM;
            field.Map.OriginYM = stubOriginYM;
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

        // the chart-move frames' lengths, read one frame later (Time.unscaledDeltaTime of the next frame)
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

        // the target chart from the last nadir (RunChart; the chart shown while no nadir is known)
        private FieldChart TargetChart()
        {
            FieldChart shown = chart;
            if (!haveNadir || field == null) return shown;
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
            return next;
        }

        // the chart moved: everything in chart metres switches now (F4)
        private void FollowChart(FieldChart next)
        {
            if (field == null || frameCore == null || renderer == null) return;
            FieldChart prev = chart;
            bool related = prev != null && !prev.Stub && !next.Stub && next.Move != FieldChartMove.Reset;
            // the CPU map's rect is the chart's (RegionOf, the sun rows, the rect rows; whole texels, FieldChart). Its warp bytes are not
            // rolled: the GPU keeps the bind's texture and rect (FieldHostRenderer.Bind: periodic warp, repeat sampler)
            field.Map.OriginXM = (float)next.RectX0;
            field.Map.OriginYM = (float)next.RectY0;
            // the region's ground: the stub's h_eff on the stub's chart, else the lowest h_eff of P11's raster over the body (GPF-1: before,
            // the build's lowest over the rect; CODE-CHECK fix 5: the shell's bottom never rises above the lowest ground under it)
            float ground = !next.Stub && !float.IsNaN(terrainHEffMinM) ? terrainHEffMinM : stub.HEffM;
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
            // gf-pkg-6 fix 2c: a chart change's line waits for the frame after the move's two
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

        // the field's input ends (the host off, failed or shut down): the held log lines out, the input row off
        private void StopInput()
        {
            FlushHeldLines(true);
            if (FieldInput != "off") SayInput("off");
            FlushHeldLines(true);
            if (stub != null) WeatherSource = stub.Source;
        }

        private static void SayInput(string status)
        {
            if (status == FieldInput) return;
            FieldInput = status;
            SayAfterSwap("S0 field host: field input " + status);
        }

        // gf-pkg-6 (APPLY-COST-ANALYSIS fix 2c): the log lines of a change (the input's status, the chart line; ~0.1 ms each) are not
        // written in a chart move's two frames (logSwapFrame) but held and written from the frame after (FlushHeldLines, at the start of
        // every RunChart), in their order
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
            tickWatch.Restart();
            // D-GF-49 / GF-BUGS-4 check F6 / F7: the pot's frame opens before the step, every tick the host is on: the starts (the bind, the
            // generator's and the chain's) take the view's headroom first (BackgroundGpuPot.StartBudgetMs / NoteStart), the producers get
            // the rest; the pot takes the last tick's start ms off the frame time it reads (left in, they would poison the p95 right when
            // the initial build begins)
            startRanThisTick = false;
            // H4: a game-state reset is seen before the pot's frame opens, so this frame's B is already the initial build's
            if (TimeService.Running) ObserveGameReset();
            if (enabled) OpenPotFrame();
            Phase phaseBefore = phase;
            Step();
            double tStep = tickWatch.Elapsed.TotalMilliseconds;
            // D-GF-41: which build phase holds the longest step frame
            if (tStep > TickPartMaxMs[0]) StepMaxPhase = phaseBefore + " -> " + phase;
            Running = enabled && phase == Phase.Running;
            // H6 (c): no producer work on the main menu's clock (see Step)
            if (Running && !(TimeService.Running && TimeService.Current.MenuClock))
            {
                // D-GF-49: one background pot per frame for the generator, the warp tier and the chain (the window takes one frame time)
                BeginPotFrame();
                // GF-BUGS-4 check F6: the chain's pending start before the producers (it takes the frame's headroom first)
                bool chainStartTick = RunChainStart();
                // GF-BUGS-4 rebind fix: the terrain chain's staged upload, a start like the others
                RunTerrainStart();
                double tChainStart = tickWatch.Elapsed.TotalMilliseconds;
                // A3 H1: the warp tier's staged start, a start like the others (before the producers; in the generator's part)
                RunWarpTierStart();
                RunGenerator();
                double tGen = tickWatch.Elapsed.TotalMilliseconds;
                RunChart();
                double tChart = tickWatch.Elapsed.TotalMilliseconds;
                if (!chainStartTick) RunChain();
                double tChain = tickWatch.Elapsed.TotalMilliseconds;
                PublishInput();
                // D-GF-41: the longest frame per part (the 310 ms host frame of k20b 162246 left after the tables moved off the thread); the
                // chain's start counts in the chain's part
                TickPartMaxMs[0] = Math.Max(TickPartMaxMs[0], tStep);
                TickPartMaxMs[1] = Math.Max(TickPartMaxMs[1], tGen - tChainStart);
                TickPartMaxMs[2] = Math.Max(TickPartMaxMs[2], tChart - tGen);
                TickPartMaxMs[3] = Math.Max(TickPartMaxMs[3], tChain - tChart + (tChainStart - tStep));
            }
            else TickPartMaxMs[0] = Math.Max(TickPartMaxMs[0], tStep);
            if (enabled) TickRebindFloor();
            CloseFirstLoadWithoutInitial();
            StartSteps.EndTick();
            // LOAD PATH: this tick's main-thread ms (the probe's slow-frame attribution, S0Probe.FrameLog)
            LastTickMs = tickWatch.Elapsed.TotalMilliseconds;
            BufferAttached = renderer != null && renderer.Attached;
            // GPF-1 Done "main-thread field ms below today": the host's own main-thread time per frame while it runs (generator dispatch and
            // CPU packs hand-over, chart, chain, input; the renderer's camera work is not in it)
            if (Running)
            {
                double ms = tickWatch.Elapsed.TotalMilliseconds;
                TickMsTotal += ms;
                TickFrames++;
                if (ms > TickMsMax) TickMsMax = ms;
                NoteClassFrame(ms);
            }
        }

        private readonly System.Diagnostics.Stopwatch tickWatch = new System.Diagnostics.Stopwatch();
        internal static double TickMsTotal { get; private set; }
        internal static long TickFrames { get; private set; }
        internal static double TickMsMax { get; private set; }
        internal static double LastTickMs { get; private set; }
        // the longest main-thread ms per part of Tick: step (build phases, binds), generator, chart, chain (with the terrain chain)
        internal static readonly double[] TickPartMaxMs = new double[4];
        internal static readonly string[] TickPartNames = { "step", "generator", "chart", "chain" };
        // the build phase (before -> after) of the longest step frame
        internal static string StepMaxPhase { get; private set; } = "";

        private void Step()
        {
            if (!enabled)
            {
                WorkerCap.Clear();
                Unhook();
                // P20: off ends the input (the next bind starts on the stub's chart, Bind)
                StopInput();
                // P20b: off releases the generator (GPU buffers, the snapshot worker); switched on again it starts anew
                if (generator != null) SayGenerator("off");
                StopGenerator();
                generatorTried = false;
                generatorPrep = null;
                // D-GF-64 (4): switched on again the bind is no rebind (no floor)
                RebindFloor.Abandon();
                // GF-BIND: a bind in progress starts again from its first step when switched on
                bindStart = null;
                if (renderer != null)
                {
                    // N3: off releases the GPU side (textures, targets); the CPU field stays and is bound again when switched on
                    renderer.Dispose();
                    renderer = null;
                    // code check F5: the GPU rows follow the release
                    FieldGpuObjects = 0;
                    FieldGpuBytes = FieldSharedBytes = 0;
                    AccumulatedColour = null;
                    MarchColourLattice = MarchStatsLattice = null;
                    if (phase == Phase.Running) phase = Phase.Binding;
                }
                // N3 / GF-BUGS-4 split check L1: off releases the session cache too (nothing of the field stays on the GPU)
                FieldHostRenderer.ReleaseSessionCache();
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
            // LOAD PATH (D-GF-105, LoadPath): the main menu, the Space Center and the editors PRE-WARM (build, bind and - with the game's
            // clock - run the producers, never draw); the flight and the tracking station draw
            LoadPath.HostScene role = LoadPath.SceneOf(scene == GameScenes.FLIGHT, scene == GameScenes.TRACKSTATION, scene == GameScenes.MAINMENU,
                scene == GameScenes.SPACECENTER, scene == GameScenes.EDITOR);
            if (scene != lastScene) NoteSceneEntry(scene);
            // LOAD PATH (k20l 221842 vs k20lb 221550): our CPU work is capped while the host pre-warms in a scene the player sees (the Space
            // Center, the editors: WorkerCap.For), uncapped in the main menu and in the flight
            if (role == LoadPath.HostScene.Prewarm && scene != GameScenes.MAINMENU) WorkerCap.Set(WorkerCap.For(Environment.ProcessorCount));
            else WorkerCap.Clear();
            CapThreads = WorkerCap.Threads == WorkerCap.Unlimited ? 0 : WorkerCap.Threads;
            if (role == LoadPath.HostScene.None || !GameGlobals.Present || scene != lastScene)
            {
                // GF1 (D-GF-1): a scene switch or a quickload resets the anchor at the next nadir (never the old frame)
                haveNadir = false;
                chartResetWanted = true;
                trackUt = double.NaN;
                if (renderer != null) renderer.Detach();
                lastScene = scene;
                Say("on, waiting for a scene with the game's bodies (" + scene + ")");
                // AUDIT 2026-12-21 H6 (c): the phase stays Running, so in the KSC scene (and the editors) Tick still runs the generator and
                // the chain. Intended: DESIGN-GPU-FIELD-REV4 C.1 keeps the field RESIDENT across flight <-> KSC <-> TS (that switch is a
                // non-initial event at B), C.4 "avoid catch-ups" keeps the bracket and the shown pair current while the game's UT runs (KSC
                // warp included), so the return is warm instead of an E1 / E2 / E5 catch-up; B2 books that work in the one pot, sized from
                // this scene's own frame time, so it costs no frame below 50 fps. Not so in the main menu (no game UT, TimeRecord.MenuClock):
                // there Tick holds the producers (keyframes of the menu clock are dropped by the GameLoaded cut of the next load)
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
                // LOAD PATH (check F5 a): a PRE-WARM build (menu / KSC / editors) of another body is abandoned at once rather than waited for
                // (up to its 40-46 s); it ends on its thread and publishes nothing (StartWorker's generation)
                if (bs == S0BodyBinding.Step.Wait && LoadPath.AbandonsBuild(buildPrewarm))
                {
                    AbandonedBuilds++;
                    AtmospheresLog.Say("S0 field host: the pre-warm build of " + home.bodyName + " is abandoned for " + active.bodyName);
                    buildGeneration++;
                    workerDone = true;
                    Rebind(active);
                    return;
                }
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
                    // LOAD PATH: the thermal probe needs the scene's Planetarium and its Sun (the main menu may have neither: wait, the body
                    // a rebind named kept)
                    if (!LoadPath.ThermalReady(Planetarium.fetch != null, Planetarium.fetch != null && Planetarium.fetch.Sun != null))
                    {
                        Say("on, waiting for the scene's Planetarium (thermal probe; " + scene + ")");
                        return;
                    }
                    home = pendingBody ?? (CelestialBody)S0BodyBinding.FirstBody(inFlight, active, active != null && active.atmosphere, GameGlobals.HomeBody);
                    pendingBody = null;
                    if (home == null)
                    {
                        Say("on, no body to bind");
                        return;
                    }
                    BuildScene = scene.ToString();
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
                    buildPrewarm = role == LoadPath.HostScene.Prewarm;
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
                    // the stub's rect of the CPU map as built (the chart moves it; every bind starts on it again)
                    stubOriginXM = field.Map.OriginXM;
                    stubOriginYM = field.Map.OriginYM;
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
            // LOAD PATH (check F5 a): the build's generation; a build abandoned by a rebind (AbandonBuild) publishes nothing when it ends
            int gen = ++buildGeneration;
            // D-GF-41: the generator's and the warp tier's lat/lon tables on pool threads now, off the main thread's generator start
            WarpTierGrid.Prewarm(L0Cube.N);
            WarpTierGrid.Prewarm(WarpTierGrid.DefaultN);
            RdfGrid.PrewarmNodeArrivalTable();
            worker = new Thread(() =>
            {
                StubI1 myStub = null;
                DensityFieldSlice myField = null;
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
                    myStub = inputs.Stub(sheet);
                    ulong hash = inputs.DefinitionHash();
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
                    myField = FieldTables.BuildProduct(myStub, hash, dir, out cells, out note);
                    // S0 P17 the terrain transform on P11's raster (FieldBuildInputs.Vertical: the vertical map, the stub's base offsets)
                    myField.Vertical = FieldBuildInputs.Vertical(myField, myStub, sheet, raster, radius);
                    if (myField.Vertical != null)
                    {
                        double share, landShare;
                        myField.Vertical.BaseInRock(0, myField.Types[0].BaseM, out share, out landShare);
                        AtmospheresLog.Say("S0 field host: vertical map " + myField.Vertical.Note + ", H_b " + myField.Vertical.BlendDepthM.ToString("0") +
                                           " m; Cu base inside rock on " + (100.0 * landShare).ToString("0.0") + " % of the map's land texels");
                    }
                    SpatioTemporalBlueNoise myNoise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                        SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
                    double seconds = watch.Elapsed.TotalSeconds;
                    if (gen != buildGeneration)
                    {
                        AtmospheresLog.Say("S0 field host: an abandoned field build ended after " + seconds.ToString("0.0") + " s (nothing published)");
                        return;
                    }
                    // published only by the current build (the host reads them after workerDone)
                    stub = myStub;
                    WeatherSource = myStub.Source;
                    DefinitionHash = hash;
                    field = myField;
                    ceiling = cells;
                    TablesNote = note;
                    noise = myNoise;
                    BuildSeconds = seconds;
                    Built = new FieldBuild(inputs, myField, myNoise, cells, myStub, hash, note, BuildSeconds);
                    AtmospheresLog.Say("S0 field host: field built in " + seconds.ToString("0.0") + " s (tables: " + note
                                       + "; definition hash " + hash.ToString("x16") + "; weather input " + StubI1.Label + ", " + StubPlace.ViewDataLine + ")");
                }
                catch (Exception e)
                {
                    if (gen == buildGeneration)
                    {
                        workerError = "the field build failed: " + e.GetType().Name + ": " + e.Message;
                        field = null;
                    }
                }
                finally
                {
                    // an abandoned build leaves the background mode and workerDone to the build that replaced it
                    if (gen == buildGeneration)
                    {
                        FieldParallel.SetBackground(false);
                        workerDone = true;
                    }
                }
            }) { IsBackground = true, Name = "ReDefinition S0 field build", Priority = System.Threading.ThreadPriority.BelowNormal };
            worker.Start();
            PrewarmTasks(raster);
            Say("on, building the field on a worker thread");
        }

        // GF-BIND THE STAGED START (k20b 20261220-203639: the bind 114.7 ms, the generator's start 125.4 ms, the chain's targets 49.0 ms in
        // one frame each): the renderer's creation, each texture upload and the bind's uniforms, the generator's GPU objects and uploads (in
        // chunks) and the weather chain's targets run as StagedStart steps within the start budget per host tick (shared by the starts of a
        // tick). The field stays unhooked (phase Binding) until the bind's last step, so no half-bound frame is drawn; the generator and
        // the chain are used only once their starts are done. Rows: StartSteps (per step group: the longest step, sum, steps), the longest
        // start frame and the start frames (S0Probe host_tick_start_*).
        // GF-BUGS-4 check F6: the budget per tick comes from the view's headroom (BackgroundGpuPot.StartBudgetMs: h - B, the 45 fps frame in
        // a body's first load), no longer a fixed 8 ms; a step above it still runs alone in its frame (the start always moves on)
        internal static readonly StartLog StartSteps = new StartLog();
        private StagedStart bindStart;
        private PlaceFrame bindPlace;
        private string bindCreateError;
        // check F8: a start step already ran this tick (a further start's first step then needs the budget too)
        private bool startRanThisTick;

        private double RunStart(StagedStart s)
        {
            // GF-BUGS-4 split check F1: StagedStart.RunInTick judges "a start ran this tick" by Progress (Next stands still while a divisible
            // upload is part done)
            // D-GF-64 (4): under the rebind's floor the plain steps are estimated at their measured runs (StagedStart.RunFrame measured)
            double floor = StartFloorMs();
            double spent = StagedStart.RunInTick(s, pot.StartBudgetMs(floor), StartSteps, ref startRanThisTick, floor > 0.0);
            pot.NoteStart(spent);
            return spent;
        }

        // D-GF-64 (4) THE REBIND'S START FLOOR (RebindStartFloor): from a rebind until its last start ends, the starts may take FloorMs per
        // frame regardless of the view's headroom (not in a body's first load: its 45 fps allowance stays). Rows S0Probe host_rebind_*
        internal static readonly RebindStartFloor RebindFloor = new RebindStartFloor();

        private double StartFloorMs() { return RebindFloor.FloorFor(PotClockS(), pot.FirstLoad); }

        // the tick's end: the rebind's start frame recorded, and the floor closed once every start of the rebind ended (the bind, the
        // generator's start, the chain's start, the terrain chain's upload - or each one's refusal or failure)
        private void TickRebindFloor()
        {
            if (!RebindFloor.Open) return;
            double now = PotClockS();
            RebindFloor.Tick(pot.StartSpent, pot.FrameHeadroomMs, RebindFloor.FloorFor(now, pot.FirstLoad), now);
            if (RebindStartsDone()) RebindFloor.End(now);
        }

        private bool RebindStartsDone()
        {
            if (phase != Phase.Running || bindStart != null || generatorStart != null || generatorPrep != null || chainStart != null
                || terrainStart != null || terrainBuild != null)
                return false;
            if (generator == null) return generatorTried;
            if (chain == null) return chainTried;
            return terrainTex != null || terrainFailed || terrainNone;
        }

        // start work outside a StagedStart's steps (the generator's constructor, the bind's finish, the terrain chain's bind after its
        // staged upload): off the frame's headroom and out of the pot's frame time like the staged steps (check F7 / F8)
        private void NoteStartMs(double ms)
        {
            pot.NoteStart(ms);
        }

        // check F6: a body's first load this session opens the start's 45 fps allowance (<= 3 s); a rebind to a body loaded before does not
        private void OpenFirstLoad()
        {
            if (home == null || !Initials.OpenFirstLoad(home.bodyName)) return;
            pot.StartFirstLoad(PotClockS());
        }

        // H2: an open first load keeps the pot's guard off until the initial build it leads to (StartInitial at the generator's start) or
        // until no initial build can follow it: the host off, failed, off on this body or rebinding, or the generator refused / failed
        private void CloseFirstLoadWithoutInitial()
        {
            if (!pot.FirstLoadOpen) return;
            bool binding = phase == Phase.Binding || phase == Phase.Running;
            bool generatorGone = generator == null && generatorStart == null && generatorPrep == null && generatorTried;
            if (!enabled || !binding || generatorGone) pot.EndFirstLoad();
        }

        private void Bind()
        {
            if (bindStart == null)
            {
                OpenFirstLoad();
                bindStart = new StagedStart();
                // GF1: the bind starts in the stub's chart (P03's place, R9); the chart then follows the camera (RunChart)
                PlaceFrame place = FieldHostFrame.PlaceOn(home.Radius);
                bindPlace = place;
                // LOAD PATH (k20l 215558: renderer.create 28.3 ms in one Space Center frame, of it the march compute shader's load 13.9 ms
                // and the composite shader's 8.3 ms): the two bundle loads as steps of their own (AtmosphereShaders caches them, failures
                // included; renderer.create then finds both cached and reports a failure as before)
                bindStart.Add("renderer.compute_shader", () =>
                {
                    string e;
                    AtmosphereShaders.GetCompute(FieldHostRenderer.ComputeName, out e);
                });
                bindStart.Add("renderer.composite_shader", () =>
                {
                    string e;
                    AtmosphereShaders.Get(FieldHostRenderer.CompositeName, out e);
                });
                bindStart.Add("renderer.create", () =>
                {
                    string error;
                    renderer = FieldHostRenderer.Create(out error, StartSteps);
                    if (renderer == null)
                    {
                        bindCreateError = "the bundle's shaders: " + error;
                        throw new InvalidOperationException(bindCreateError);
                    }
                    field.BodyRadiusM = home.Radius;
                    field.AdvectCos = 1.0;
                    field.AdvectSin = 0.0;
                    field.AdvectOffsetX = field.AdvectOffsetY = null;
                    field.Map.OriginXM = stubOriginXM;
                    field.Map.OriginYM = stubOriginYM;
                    // GF-BUGS-4 split check L1: the body-independent textures and the light volumes through the session cache (a rebind
                    // with the same bakes uploads only the body-dependent textures)
                    renderer.SessionCache = true;
                    renderer.BindSteps(bindStart, field, place, noise, ceiling);
                });
            }
            double spent;
            try
            {
                spent = RunStart(bindStart);
            }
            catch (Exception e)
            {
                bindStart = null;
                string why = bindCreateError ?? "the bind failed: " + e.GetType().Name + ": " + e.Message;
                bindCreateError = null;
                Fail(why);
                return;
            }
            if (!bindStart.Done) return;
            // D-GF-64 (4): the bind's finish (0.9 ms in k20b 035855) in a tick of its own, not on top of a floor frame's last steps
            if (spent > 0.0) return;
            bindStart = null;
            long f0 = System.Diagnostics.Stopwatch.GetTimestamp();
            FinishBind(bindPlace);
            double finishMs = (System.Diagnostics.Stopwatch.GetTimestamp() - f0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            StartSteps.Record("bind.finish", finishMs);
            NoteStartMs(finishMs);
        }

        private void FinishBind(PlaceFrame place)
        {
            chart = FieldChart.OfStub(place, field.Map);
            hbChart = null;
            ChartKind = "stub (P03's place, the painted fallback)";
            ChartAnchorLatDeg = place.LatitudeDeg;
            ChartAnchorLonDeg = place.LongitudeDeg;
            prevMove = prevMoveAfter = false;
            OccupiedRegion region = FieldHostFrame.RegionOf(field, place, stub.HEffM);
            // the layer's top over the sea (the limb view's dip; P17: not the shell top the vertical map widens over land, so the views stay
            // where they were)
            RegionTopM = Math.Max(field.Types[0].TopM, field.Types[1].TopM);
            HasVerticalMap = field.Vertical != null;
            // the march settings at the quality tier in force at the bind (N_max per tier, D-FPS-2: Medium 192); a tier change takes effect
            // at the next bind
            ReDefinition.Core.QualityTier tier = QualityProfile.Effective();
            frameCore = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings((int)tier), CoverUnion.DecorrelationLengthM(stub.Sheet));
            // check F4: no probe mark carried into a new bind
            ProbeActionUntilFrame = int.MinValue;
            relayHitchRow = relayProbeRow = 0;
            lastSwapFrame = int.MinValue / 2;
            phase = Phase.Running;
            BindScene = GameGlobals.Scene.ToString();
            Say("on, bound; drawing in flight over " + home.bodyName + "; tier " + tier + ", N_max " + frameCore.Settings.NMax.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
        }

        private void Fail(string why)
        {
            phase = Phase.Failed;
            RebindFloor.Abandon();
            Unhook();
            StopInput();
            StopGenerator();
            bindStart = null;
            if (renderer != null) renderer.Dispose();
            renderer = null;
            // GF-BUGS-4 split check L1: a failure starts the next bind from fresh textures
            FieldHostRenderer.ReleaseSessionCache();
            FieldGpuObjects = 0;
            FieldGpuBytes = FieldSharedBytes = 0;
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
                bool activeIsHome = active != null && active == home;
                // check F6: the tracking station has its own switch (the map view's does not turn it off)
                bool homeBody = activeIsHome && CloudGates.FieldViewOn(ts, mapMode, TrackingStationOn, MapViewOn);
                MapFrame = mapMode && homeBody;
                TrackingStationFrame = ts && homeBody;
                renderer.DepthScale = mapMode ? (float)GameGlobals.ScaledFactor : 1f;
                bool gateOpen = enabled && homeBody && RendererGate(home);
                // GF2 (D-LIGHT-SRC-1): the sun is the game's star that lights the home body (GameGlobals.StarOf), not a fixed body
                CelestialBody star = gateOpen ? GameGlobals.StarOf(home) : null;
                // THE FIELD'S DRAW CONDITION (one function, CloudGates.FieldDrawsHome); a-items R1 / R2: EVE's own clouds of the home body
                // follow exactly this result, handed over in this frame before the field's march is recorded (EveBodyYield.HandOver)
                bool draws = CloudGates.FieldDrawsHome(enabled, activeIsHome, ts, mapMode, TrackingStationOn, MapViewOn, gateOpen, star != null);
                EveBodyYield.HandOver(draws, home != null ? home.bodyName : "");
                if (!draws)
                {
                    LastPasses = renderer.Frame(null, null, false, false);
                    frameCore.Reset();
                    return;
                }
                Transform t = cam.transform;
                Vector3d bodyWorld = home.position;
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
                    Body = CameraPose.BodyFrame.FromSurfacePoints(D(bodyWorld), D(home.GetWorldSurfacePosition(0.0, 0.0, 0.0)),
                        D(home.GetWorldSurfacePosition(0.0, 90.0, 0.0)), D(home.GetWorldSurfacePosition(90.0, 0.0, 0.0))),
                    FovYDeg = cam.fieldOfView,
                    Width = cam.pixelWidth,
                    Height = cam.pixelHeight,
                    DisplayHeight = Screen.height,
                    RenderUt = Planetarium.GetUniversalTime(),
                };
                // R3 (D-BATCH-1): the test DLL's shell-wide bound switch; the far level (GPF-1: the global weather chain) draws over the
                // whole shell while the chain is bound (GF-BUGS-1 item 4: never without weather beyond the chart)
                frameCore.WideBound = WideBound || FarLevel && renderer.ChainBound;
                // gf-pkg-5 item 1: the march's NaN-zeroed pixels (FieldHostRenderer.NanPixels*), reset on the probe's request
                if (ResetNanWanted)
                {
                    renderer.ResetNanCount();
                    ResetNanWanted = false;
                }
                MarchNanPixelsMax = renderer.NanPixelsMax;
                MarchNanPixelsSum = renderer.NanPixelsSum;
                MarchNanFrames = renderer.NanFrames;
                // GPF-1 (D-GF-28): what the probe's drawable reference reads: the body frame and the layers' middle height above the sea
                LastBody = pose.Body;
                LayerMidM = 0.5 * (Math.Min(field.Types[0].BaseM, field.Types[1].BaseM) + Math.Max(field.Types[0].TopM, field.Types[1].TopM));
                // GF-PKG-4 item 1: the shell-wide bound reaches the lifted top (the largest lift the shader draws), not the flat top
                frameCore.WideLiftM = renderer.LiftMaxM;
                WideBoundLiftM = frameCore.WideBound ? renderer.LiftMaxM : double.NaN;
                // A1 R2: a camera cut (the shared frame's history reset) or a flight <-> map camera switch starts a fresh cloud history
                if (cutBridge == null) cutBridge = new ApiBridge();
                string cutReason = cutBridge.HistoryResetReason;
                if (frameCore.CutReset(cutReason, mapMode))
                {
                    CutResets++;
                    LastCutReason = cutReason ?? (mapMode ? "map view on" : "map view off");
                }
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
                // gf-pkg-6: a new re-lay waits for a calm frame (a chart move's two frames, a hitch, the test DLL's work; the hitch and
                // probe holds bounded in a row, S0ApplyLog.UploadHold)
                bool relayHold = S0ApplyLog.UploadHold(Time.frameCount, lastSwapFrame, Time.unscaledDeltaTime * 1000.0, relayHitchRow,
                    ProbeActionUntilFrame, relayProbeRow);
                renderer.RelayHold = relayHold;
                bool moveHeld = Time.frameCount - lastSwapFrame >= 0 && Time.frameCount - lastSwapFrame <= 1;
                if (relayHold && !moveHeld)
                {
                    if (S0ApplyLog.ProbeHold(Time.frameCount, ProbeActionUntilFrame, relayProbeRow)) relayProbeRow++;
                    else relayHitchRow++;
                }
                else if (!relayHold)
                {
                    relayHitchRow = 0;
                    relayProbeRow = 0;
                }
                LastPasses = renderer.Frame(cam, f, true, true);
                // GF5: the renderer's GPU resources (about 40 textures; sizes only, no GPU work), read AFTER Frame (code check F1: Frame
                // rebuilds the targets on a cell change, so a read before it reports the previous cell's sizes)
                FieldGpuObjects = renderer.GpuObjects;
                FieldGpuBytes = renderer.GpuBytes;
                FieldSharedBytes = renderer.SharedBytes;
                if (FieldHostPlan.TouchesScreen(LastPasses))
                {
                    DrawCount++;
                    // LOAD PATH: the first frame after a flight entry that drew clouds from a chain front
                    if (renderer.ChainBound && double.IsNaN(FlightCloudS) && !double.IsNaN(FlightEntryS) && GameGlobals.Scene == GameScenes.FLIGHT)
                    {
                        FlightCloudS = PotClockS();
                        FlightCloudFrame = Time.frameCount;
                    }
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

        // CLEAN-1 THE RENDERER GATE (R31 "never both drawn"; CloudGates.S0FieldMayDraw; a-items item 1, S0-PLAN O8): the field is the
        // renderer of the cloud source ReDefinition: it draws while the mod and ownClouds are on, the source in force for the body is
        // ReDefinition and the old layer pass does not draw. The product defaults (cloudSource ReDefinition, ownClouds 1) and K-S0's
        // preconditions open it. A closed gate draws nothing (the buffer leaves the camera, as off the home body); GateWhy says why ("" open),
        // and the log line comes once per change.
        internal static bool GateOpen { get; private set; } = true;
        internal static string GateWhy { get; private set; } = "";

        private static bool RendererGate(CelestialBody b)
        {
            BodyClimate c = Bodies.Get(b);
            CloudSourceKind? bodySource = c != null ? c.Clouds.Source : null;
            bool layerPass = OwnCloudModule.Drawing;
            bool eveBlocked = EveRenderCompat.Blocked;
            bool open = CloudGates.S0FieldMayDraw(AtmospheresSettings.Number, bodySource, eveBlocked, layerPass);
            if (open != GateOpen)
            {
                GateOpen = open;
                GateWhy = open ? "" : CloudGates.S0FieldGateWhy(AtmospheresSettings.Number, bodySource, eveBlocked, layerPass);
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
            WorkerCap.Clear();
            Unhook();
            StopInput();
            StopGenerator();
            if (renderer != null) renderer.Dispose();
            renderer = null;
            FieldHostRenderer.ReleaseSessionCache();
            FieldGpuObjects = 0;
            FieldGpuBytes = FieldSharedBytes = 0;
        }
    }
}
