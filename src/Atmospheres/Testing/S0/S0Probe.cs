using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Core;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // THE S0 PROBE (series K-S0; S0-PLAN P08, P9-v4 2.1, WP5, 7). One start walks a cell list (S0Cells.K1 for K1) in ONE start (testing rule:
    // everything switched in the game): the main menu (the 2 ms GPU dummy calibrated), the Space Center through the probe save with the sun
    // over P03's place, the flight with the held Mk1 pod alone (G0Scenes: G0Probe's scene switching, held pod and placement), then the views
    // as data (S0Views) with the S0 field host (S0FieldHost, switched by S0HostSwitch):
    //   host.build       the host on at V5 until it draws (field from the warm tables cache, D-TABLES-1)
    //   V5.onoff         our clouds on / off live, A-B-A-B (A on, B off; P9-v4 2.1), batch means of 10 s windows raised to 20 / 40 s by the
    //                    half-widths (G0's method), the field's GPU segments "Atmospheres/Field/<pass>" (FieldHostRenderer.SegmentMark through
    //                    G0Sampler), a picture of each state outside the windows
    //   V5.dummy_spread  the 2 ms dummy's on-minus-off once, our clouds off (the cross-start spread of the regression rule)
    //   V5.resolution    the live switch from the native 1920x1080 base to the 2560x1440 whole-game context and back (O1, D-S0-BASE),
    //                    one segment and frame-time window there (a record, not the cloud bar)
    // THE BASE (DECISIONS D-S0-BASE): every cloud-cost cell runs at NATIVE 1920x1080 without upscaler (the series pins the main mod's
    // enabled = False and the window; rows S0.pre.upscaler_off, S0.pre.flight.native_render); the product's s_v 3.5 is the base.
    //   pose.<id>        each S0 pose: placed, one segment window of >= 1 000 frames, a picture (records; T8's measured side)
    //   host.off_check   off: no buffer on the camera, no pass
    // P09's cells (V5.t3 capture, V5.t1b) are in S0Probe.Capture.cs. P11's cells (menu.raster, flight.fingerprint and the loading-screen
    // sample before the menu) are in S0Probe.Raster.cs. P10's cell (menu.m2_kernels, the M2 unit kernels) is in S0Probe.Units.cs. P15's
    // cells of the k5 start (time.physics, time.rails: I12's line fit, cuts and classes under warp) are in S0Probe.Time.cs.
    // THE CLOCK (S0Clock): the scenario counts from the main menu; a cell starts only if its planned seconds fit before the 17-minute hard end with the tail kept free; SeriesProbe's backstop at 19 min.
    // THE STUB RULE (S0Admission): every row, picture and sidecar of a view over P03's stub carries StubPlace.ViewDataLine; a verdict cell
    // (acceptance, T0, T1, M2) calls WeatherTexel.RequireGenerator and is refused on the stub. Our fog is off by start parameter, the old
    // layer pass, generator and painter off in A and B (cloudSource None, ownClouds 0, weatherEffects 0), no vsync, no frame cap.
    // Results: ATMORESULT lines (rows tests/series/rows/S0.json), a JSON sidecar per cell and the pictures in DumpFolder (capped at 10 GB).
    [AtmospheresModule(995)]
    internal sealed partial class S0Probe : SeriesProbe
    {
        internal const string Series = "K-S0";
        internal const string DumpFolder = "GameData/ReDefinition/Atmospheres/PluginData/s0";
        // The sun over P03's place for the noon base (S0-PLAN 3 "noon"): the clock steps 900 s (15 deg) until it stands 80 deg or more.
        internal const double NoonElevationDeg = 80.0;
        // The host's build on a cold tables cache (~255 s calibration + bakes, P07-REPORT 4) with margin; a warm cache takes ~23 s.
        internal const double HostBuildTimeoutS = 420.0;
        // After a switch on: the re-bind (textures) and the light volume's first lay until the host draws again.
        internal const double DrawTimeoutS = 30.0;
        internal const double SegmentWindowMaxS = 40.0;
        internal static readonly string[] FogOffArguments = { "-atmoNoVisibilityExtinction", "-atmoNoPrecipExtinction" };
        internal const string CloudsKerbinCfg = "GameData/ReDefinition/Atmospheres/Clouds/Clouds-Kerbin.cfg";
        private const double DummyTargetMs = 2.0;
        private const int DummyMaxBlits = 400, DummyStartBlits = 8, DummyFallbackBlits = 12;

        private string start = "k1";
        // gf-pkg-6 item 2: Time.frameCount of the last ScreenCapture call (the picture is the end of that frame)
        private int lastCaptureFrame = -1;
        private KspT09World world;
        private G0Scenes scenes;
        private G0Sampler sampler;
        private readonly S0Clock clock = new S0Clock();
        private List<S0Cell> cells;
        private bool gpuLive;
        private bool hostDrawing;
        private readonly List<string> leftOut = new List<string>();
        private readonly List<string> cellErrors = new List<string>();
        // the rows and pictures of the cell that runs (its sidecar)
        private readonly List<KeyValuePair<string, string>> cellRows = new List<KeyValuePair<string, string>>();
        private readonly List<string> cellPictures = new List<string>();
        // SAV-1 item 0 (a) (D-GF-66 (g), SAVINGS-DESIGN 2.2: the k20 sidecars carried text rows only): the cell's numeric rows (seg.*, fps,
        // frame, work.*, pot.* = the producer ms charged in the window), kept while a cell runs (cellOpen) and written into its sidecar
        private readonly List<KeyValuePair<string, double>> cellNumbers = new List<KeyValuePair<string, double>>();
        private bool cellOpen;

        protected override void Noted(string metric, double value)
        {
            if (cellOpen) cellNumbers.Add(new KeyValuePair<string, double>(metric, value));
        }

        protected override string SeriesName
        {
            get { return Series; }
        }

        protected override double MaxSeconds
        {
            get { return S0Clock.MaxElapsedSeconds; }
        }

        protected override IEnumerator<ProbeWait> Scenario()
        {
            start = StartId ?? "k1";
            world = new KspT09World();
            scenes = new G0Scenes("S0.", world, Emit, Emit, EmitText, Say);
            // GF-PKG-3 item 2: a placement's frames are the probe's own work (the apply records' mark, the host's swap hold)
            scenes.Working = MarkProbeWork;
            // GF-PKG-4 item 2: the mark set ahead of the placement's first action
            scenes.WorkingLeadFrames = S0ApplyLog.ProbeLeadFrames;
            // GF1: -s0Cells a,b keeps only the cells whose id starts with a prefix (the scene, host and weather cells always)
            cells = S0Follow.Filter(S0Cells.ForStart(start), CommandLine.After(Args(), S0Follow.CellsSwitch, true));
            // P11: the rasters wait for the menu cell, which measures the menu's frame time without and with them
            TerrainRasterModule.Hold = true;
            WatchLog();
            return CellScenario();
        }

        private IEnumerator<ProbeWait> CellScenario()
        {
            Say("start " + start + ", " + cells.Count + " cells, planned " + S0Budget.Text(S0Cells.PlannedTotal(cells)) + " of scenario");
            foreach (ProbeWait w in scenes.WaitFor(() =>
                     {
                         SampleLoading();
                         return HighLogic.LoadedScene == GameScenes.MAINMENU;
                     }, 450)) yield return w;
            if (!scenes.Waited)
            {
                Fail("the main menu did not come up");
                yield break;
            }
            clock.MenuArrived(Elapsed);
            Emit("S0.scene.mainmenu.reached_after_s", Elapsed);
            yield return ProbeWait.Seconds(10);
            Preconditions("mainmenu");
            S0HostSwitch.Set(false);
            sampler = G0Sampler.Get();
            FieldHostRenderer.SegmentMark = (cb, k) => sampler.MarkSegment(cb, k);
            // A3 H5: the weather chain mix's GPU time (rev 4 D.3 / H: its 0.26 ms estimate sizes the chain's reserve and the warp limits)
            DensityField.Chain.FieldChainGpu.MixMark = (cb, end) => sampler.MarkChainMix(cb, end);
            yield return ProbeWait.Seconds(3);

            // the clean-up in a finally (P08-CHECK N8): SeriesProbe disposes the scenario on its backstop and at shutdown
            try
            {
                foreach (S0Cell cell in cells)
                {
                    foreach (ProbeWait w in RunCell(cell)) yield return w;
                    if (cell.Kind == S0CellKind.Scene && cell.Id == "scene.flight" && !scenes.FlightReady())
                    {
                        EndScenario();
                        Fail("the flight did not start");
                        yield break;
                    }
                }
                EndScenario();
            }
            finally
            {
                EndScenario();
            }
        }

        // One cell: the clock's admission, the stub rule, the cell's work under a guard, its seconds and its sidecar.
        private IEnumerable<ProbeWait> RunCell(S0Cell cell)
        {
            string p = "S0.cell." + cell.Id + ".";
            if (!cell.Built)
            {
                EmitText(p + "state", "planned: built by " + cell.Owner + " (" + cell.PlanSource + "); " + cell.PlannedSeconds.ToString("0", CultureInfo.InvariantCulture)
                                      + " s of the start's sizing");
                yield break;
            }
            // the scene switches always run: without them no later cell can
            if (cell.Kind != S0CellKind.Scene && !clock.CanStart(Elapsed, cell.PlannedSeconds))
            {
                leftOut.Add(cell.Id);
                EmitText(p + "state", "left out: the start ran out of time (" + clock.Scenario(Elapsed).ToString("0", CultureInfo.InvariantCulture) + " s of scenario, "
                                      + cell.PlannedSeconds.ToString("0", CultureInfo.InvariantCulture) + " s planned, " + clock.SecondsLeft(Elapsed).ToString("0", CultureInfo.InvariantCulture) + " s left)");
                yield break;
            }
            S0View view = cell.ViewId != null ? S0Views.Resolve(cell.ViewId, ShellTopM(), FieldSv()) : null;
            S0Admit admit = S0Admission.Admit(cell.Purpose, view != null && view.OverStub && S0FieldHost.WeatherSource == WeatherStateSource.Unknown
                ? WeatherStateSource.PaintedStub : S0FieldHost.WeatherSource);
            cellRows.Clear();
            cellPictures.Clear();
            cellNumbers.Clear();
            cellOpen = true;
            // S0 P20: a view over StubPlace whose field reads the generator's I1 carries the generator's label, not the stub line
            bool stubWeather = view != null && view.OverStub && S0FieldHost.WeatherSource != WeatherStateSource.Generator;
            string label = view != null ? (stubWeather ? StubPlace.ViewDataLine : admit.Label) : "no field (" + cell.Kind + ")";
            Row(p + "label", label);
            if (view != null) Row(p + "view", view.DataLine);
            if (!admit.Runs)
            {
                Row(p + "state", "refused: " + admit.Refusal);
                WriteSidecar(cell, view, label, 0.0, "refused");
                yield break;
            }
            double t0 = Elapsed;
            Say(cell.Id + " begins");
            bool stopped = false;
            IEnumerator<ProbeWait> e = CellBody(cell, view, p).GetEnumerator();
            while (true)
            {
                bool more;
                try
                {
                    more = e.MoveNext();
                }
                catch (Exception ex)
                {
                    Say(cell.Id + " stopped by " + ex.GetType().Name + ": " + ex.Message);
                    cellErrors.Add(cell.Id);
                    Row(p + "error", ex.GetType().Name + ": " + ex.Message);
                    more = false;
                    stopped = true;
                }
                if (!more) break;
                yield return e.Current;
            }
            try
            {
                e.Dispose();
            }
            catch (Exception ex)
            {
                Say(cell.Id + ": its clean-up threw " + ex.GetType().Name + ": " + ex.Message);
            }
            if (sampler != null)
            {
                sampler.DummyOn = false;
                sampler.CpuLoadOn = false;
            }
            double seconds = Elapsed - t0;
            Emit(p + "s", seconds);
            Emit(p + "scenario_end_s", clock.Scenario(Elapsed));
            WriteSidecar(cell, view, label, seconds, stopped ? "stopped" : "done");
            Say(cell.Id + " ended after " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
        }

        private IEnumerable<ProbeWait> CellBody(S0Cell cell, S0View view, string p)
        {
            switch (cell.Kind)
            {
                case S0CellKind.DummyCalibrate: return CalibrateDummy(p);
                case S0CellKind.Scene: return cell.Id == "scene.spacecenter" ? SpaceCenter() : (start == "k5" ? CountedFlight(p) : Flight());
                case S0CellKind.HostBuild: return HostBuild(view, p);
                case S0CellKind.OnOff: return OnOff(view, p);
                case S0CellKind.VerticalOnOff: return VerticalOnOff(view, p);
                case S0CellKind.FieldI1Wait: return FieldI1Wait(view, p);
                case S0CellKind.OvercastForce: return OvercastForce(view, p);
                case S0CellKind.FollowPlace: return FollowPlace(cell, p);
                case S0CellKind.FollowOrbit: return FollowOrbit(p);
                case S0CellKind.FollowReanchor: return FollowReanchor(p);
                case S0CellKind.FollowTerminator: return FollowTerminator(cell, p);
                case S0CellKind.SwitchCompare: return SwitchCompare(cell, view, p);
                case S0CellKind.WarpPass: return WarpPass(cell.Rates ?? S0Cells.WarpRates, p);
                case S0CellKind.MapView: return MapViewCell(cell, p);
                case S0CellKind.TrackingStation: return TrackingStationCell(p);
                case S0CellKind.BodyRebind: return BodyRebindCell(p);
                case S0CellKind.GameReset: return GameResetCell(view, p);
                case S0CellKind.LoadMenu: return LoadMenuCell(p);
                case S0CellKind.LoadKsc: return LoadKscCell(p);
                case S0CellKind.LoadFlight: return LoadFlightCell(p);
                case S0CellKind.LoadStandIn: return LoadStandInCell(view, p);
                case S0CellKind.LoadQuickload: return LoadQuickloadCell(view, p);
                case S0CellKind.ModuleSettings: return ModuleSettingsCell(p);
                case S0CellKind.ModuleEffects: return ModuleEffectsCell(view, p);
                case S0CellKind.ModuleEve: return ModuleEveCell(cell, p);
                case S0CellKind.DummySpread: return DummySpread(view, p);
                case S0CellKind.ResolutionSwitch: return ResolutionSwitch(view, p);
                case S0CellKind.PoseSegments: return PoseSegments(view, p);
                case S0CellKind.HostOffCheck: return HostOffCheck(p);
                case S0CellKind.TerrainRaster: return RasterCell(p);
                case S0CellKind.TerrainFingerprint: return FlightFingerprint(p);
                case S0CellKind.Capture: return CaptureCell(view, p);
                case S0CellKind.T1bReplay: return T1bCell(view, p);
                case S0CellKind.UnitKernels: return UnitsCell(p);
                case S0CellKind.TimePhysics: return TimePhysicsCell(p);
                case S0CellKind.TimeRails: return TimeRailsCell(p);
                default: return new ProbeWait[0];
            }
        }

        // The field's shell top for the limb's dip: the host's region top once bound; before, the FS tests' value (MarchTests.ShellTopM).
        private static double ShellTopM()
        {
            double top = S0FieldHost.RegionTopM;
            return double.IsNaN(top) ? 344.7 : top;
        }

        // the field's s_v: the built field's sheet (the home body's I6 s_v, D-MOD-1 G4), before the build the resolver's default
        private static double FieldSv()
        {
            FieldBuild b = S0FieldHost.Built;
            return b != null && b.Stub != null ? b.Stub.Sheet.Sv : BodyWeather.DefaultSv;
        }

        // --- the cells -------------------------------------------------------------------------------------------------------------------

        private IEnumerable<ProbeWait> SpaceCenter()
        {
            // P11: never held past the menu (a left-out raster cell must not keep the D10 gate shut); the rest builds at 1 ms slices
            LoadingRows();
            TerrainRasterModule.Hold = false;
            foreach (ProbeWait w in scenes.ToSpaceCenter(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, NoonElevationDeg)) yield return w;
            Preconditions("spacecenter");
        }

        private IEnumerable<ProbeWait> Flight()
        {
            foreach (ProbeWait w in scenes.ToFlight(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, NoonElevationDeg)) yield return w;
            if (!scenes.FlightReady()) yield break;
            Preconditions("flight");
            // D-S0-BASE: native frames: the flight camera renders at the screen's size (no upscaler's lower internal size)
            int cw, ch;
            bool camera = world.CameraPixelSize(out cw, out ch);
            Row("S0.pre.flight.camera_pixels", cw + "x" + ch + " (screen " + Screen.width + "x" + Screen.height + ")");
            Emit("S0.pre.flight.native_render", camera && cw == Screen.width && ch == Screen.height);
            foreach (ProbeWait w in scenes.OnlyOurPod()) yield return w;
        }

        // The held pod at the view's point, the flight camera along the view's look (heading corrected once from the measured aim).
        private IEnumerable<ProbeWait> PlaceView(S0View view)
        {
            string p = "S0.view." + view.Id + ".";
            foreach (ProbeWait w in scenes.Place(view.Id, view.LatitudeDeg, view.LongitudeDeg, view.AltitudeM, false, view.CameraDistanceM,
                         view.CamPitchRad * 180.0 / Math.PI, view.LookHeadingDeg)) yield return w;
            double az, el;
            world.CameraAim(out az, out el);
            double turn = Wrap(view.LookHeadingDeg - az);
            world.CameraHeading += (float)(turn * Math.PI / 180.0);
            yield return ProbeWait.Seconds(1.0);
            world.CameraAim(out az, out el);
            Row(p + "data", view.DataLine);
            Emit(p + "heading_turned_deg", turn);
            Emit(p + "aim_heading_error_deg", Math.Abs(Wrap(az - view.LookHeadingDeg)));
            Emit(p + "aim_elevation_deg", el);
            Emit(p + "aim_elevation_error_deg", Math.Abs(el - view.LookPitchDeg));
            Emit(p + "pitch_clamped", view.PitchClamped);
            Emit(p + "camera_fov_deg", world.CameraFovDeg);
        }

        private static double Wrap(double deg)
        {
            double d = (deg + 540.0) % 360.0 - 180.0;
            return d;
        }

        private IEnumerable<ProbeWait> HostBuild(S0View view, string p)
        {
            poseTimings.Clear();
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            double t0 = Elapsed;
            S0HostSwitch.Set(true);
            MarkDraws();
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, HostBuildTimeoutS)) yield return w;
            hostDrawing = scenes.Waited;
            Emit(p + "host_drawing", hostDrawing);
            double toFirstDraw = Elapsed - t0;
            Emit(p + "to_first_draw_s", toFirstDraw);
            Emit(p + "field_build_s", S0FieldHost.BuildSeconds);
            Row(p + "tables", S0FieldHost.TablesNote ?? "none");
            Emit(p + "tables_hit", S0FieldHost.TablesNote == "hit");
            // P11: the home raster's hash in the definition hash (D10, D-TABLES-1); the runner's warm-up can only give the game's key when
            // the home raster came from the cache (a start after the one that built it, the terrain store)
            Row(p + "raster_hash", TerrainRasterModule.Hex(S0FieldHost.RasterHash));
            Row(p + "definition_hash", TerrainRasterModule.Hex(S0FieldHost.DefinitionHash));
            TerrainRasterModule.BodyRaster home = TerrainRasterModule.HomeState;
            bool rasterCached = home != null && home.FromCache;
            Emit(p + "raster_from_cache", rasterCached);
            if (S0FieldHost.TablesNote == "hit") Emit(p + "to_first_draw_warm_s", toFirstDraw);
            Emit(p + "tables_hit_if_raster_cached", !rasterCached || S0FieldHost.TablesNote == "hit");
            Row(p + "host_status", S0FieldHost.Status ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Emit(p + "region_top_m", S0FieldHost.RegionTopM);
            Emit(p + "right_agreement", S0FieldHost.LastRightAgreement);
            if (hostDrawing)
            {
                foreach (ProbeWait w in DepthSelfCheck(p + "depth.")) yield return w;
            }
        }

        // The host's depth self-check at the view it draws (S0DepthCheck; K1 fix of P07 N6): one drawn frame's raw depth and merged distance.
        private IEnumerable<ProbeWait> DepthSelfCheck(string p)
        {
            Row(p + "source", "_CameraDepthTexture (Unity's global depth texture of Camera 00, DepthTextureMode.Depth; the layer pass's in-game way)");
            yield return ProbeWait.Seconds(1.0);
            var tap = new S0DepthTap();
            S0DepthResult r = null;
            try
            {
                FieldHostRenderer.CompositePoint = tap.OnCompositePoint;
                foreach (ProbeWait w in scenes.WaitFor(() => tap.Done, 10.0)) yield return w;
                FieldHostRenderer.CompositePoint = null;
                yield return ProbeWait.Frames(2);
                r = tap.Read();
            }
            finally
            {
                FieldHostRenderer.CompositePoint = null;
                tap.Dispose();
            }
            Emit(p + "read", r != null);
            if (r == null)
            {
                Row(p + "failure", tap.Failure ?? "unknown");
                yield break;
            }
            CelestialBody home = GameGlobals.HomeBody;
            bool ground = S0FieldHost.GroundActive(home);
            Texture global = Shader.GetGlobalTexture("_CameraDepthTexture");
            Row(p + "global_texture", global == null ? "none" : global.name + " " + global.width + "x" + global.height);
            Emit(p + "size", tap.Width * 10000 + tap.Height);
            Emit(p + "share", r.Share);
            Emit(p + "centre_min_m", r.CentreMinM);
            Emit(p + "corner_artifact", r.CornerArtifact);
            Emit(p + "corner_merged_m", r.CornerMergedM);
            Emit(p + "ground_active", ground);
            Emit(p + "max_m", S0FieldHost.DepthMaxM(home));
            Emit(p + "ground_ok", S0DepthCheck.GroundOk(ground, r.Share));
            Emit(p + "distinct_values", r.DistinctValues);
            Emit(p + "distinct_ok", S0DepthCheck.DistinctOk(ground, r.DistinctValues));
            Emit(p + "far_median_m", r.FarMedianM);
            Emit(p + "texture_w", tap.TextureWidth);
            Emit(p + "texture_h", tap.TextureHeight);
            Emit(p + "size_equal", S0DepthCheck.SizeEqual(tap.TextureWidth, tap.TextureHeight, tap.Width, tap.Height));
        }

        // The host's draw count at the last switch or placement (P08-CHECK B1): HostDraws needs a frame drawn after it.
        private long drawMark;

        private void MarkDraws()
        {
            drawMark = S0FieldHost.DrawCount;
        }

        private bool HostDraws()
        {
            return S0HostState.DrawsSince(S0FieldHost.Running, FieldHostPlan.TouchesScreen(S0FieldHost.LastPasses), S0FieldHost.DrawCount, drawMark);
        }

        // A-B-A-B (A our clouds on, B off) with the segments and a picture of each state (P9-v4 2.1).
        private IEnumerable<ProbeWait> OnOff(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            var on = new List<G0Window>();
            var off = new List<G0Window>();
            double w0 = S0Cells.FirstWindowSeconds, rest = w0;
            var settle = new List<double>();
            for (int i = 0; i < S0Schedule.Abab.Length; i++)
            {
                S0CloudState state = S0Schedule.Abab[i];
                double t0 = Elapsed;
                foreach (ProbeWait w in SwitchClouds(state == S0CloudState.On)) yield return w;
                settle.Add(Elapsed - t0);
                yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                sampler.BeginWindow();
                yield return ProbeWait.Seconds(i == 0 ? w0 : rest);
                G0Window win = sampler.EndWindow();
                (state == S0CloudState.On ? on : off).Add(win);
                Emit(p + "w" + i + "." + S0Schedule.Letter(i) + ".drawn_frames", win.SegmentFrames(FieldHostRenderer.SegMarch));
                Emit(p + "w" + i + "." + S0Schedule.Letter(i) + ".gpu_frames", win.Gpu.Length);
                if (i < 2)
                {
                    // a picture of each state, outside the windows (P9-v4 WP5)
                    foreach (ProbeWait w in Picture(p, state == S0CloudState.On ? "on" : "off")) yield return w;
                }
                if (i == 0)
                {
                    double hw = gpuLive ? G0Stats.Summarise(win.GpuBatches(g => g.SpanMs)).HalfWidth : G0Stats.Summarise(win.FrameBatches(f => f.FrameMs)).HalfWidth;
                    double hwMain = G0Stats.Summarise(win.FrameBatches(f => f.MainMs)).HalfWidth;
                    double chosen = G0Stats.WindowForBoth(hw, G0Stats.GpuHalfWidthLimitMs, hwMain, G0Stats.MainHalfWidthLimitMs, w0, S0Cells.WindowLengths);
                    rest = S0Schedule.RestWindow(chosen, w0, clock.SecondsLeft(Elapsed) - 30.0);
                    Emit(p + "first_window_hw_ms", hw);
                    Emit(p + "first_window_main_hw_ms", hwMain);
                    Emit(p + "window_s", rest);
                }
            }
            Emit(p + "switch_settle_max_s", Max(settle));
            ReportOnOff(p, on, off);
        }

        // S0 P17 (P17-CHECK C2): A-B-A-B of the field's vertical map (A on: terrain transform and per-sample base drawn; B off: the flat
        // field), our clouds on throughout; each switch re-lays the light volume, so every window starts after the host draws again. Rows:
        // <p>vertical_map (1 when the field has a map: otherwise A and B are the same picture), per window the drawn frames, the pooled
        // frame / main / GPU span and their on-minus-off, the segments of A and B, a picture per state. The switch is left on.
        private IEnumerable<ProbeWait> VerticalOnOff(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            Emit(p + "vertical_map", S0FieldHost.HasVerticalMap ? 1 : 0);
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            var on = new List<G0Window>();
            var off = new List<G0Window>();
            var settle = new List<double>();
            try
            {
                for (int i = 0; i < S0Schedule.Abab.Length; i++)
                {
                    bool a = S0Schedule.Abab[i] == S0CloudState.On;
                    double t0 = Elapsed;
                    FieldHostRenderer.VerticalMapOn = a;
                    MarkDraws();
                    yield return ProbeWait.Frames(2);
                    foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
                    settle.Add(Elapsed - t0);
                    yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                    sampler.BeginWindow();
                    yield return ProbeWait.Seconds(S0Cells.FirstWindowSeconds);
                    G0Window win = sampler.EndWindow();
                    (a ? on : off).Add(win);
                    Emit(p + "w" + i + "." + S0Schedule.Letter(i) + ".drawn_frames", win.SegmentFrames(FieldHostRenderer.SegMarch));
                    if (i < 2)
                        foreach (ProbeWait w in Picture(p, a ? "map_on" : "map_off")) yield return w;
                }
            }
            finally
            {
                FieldHostRenderer.VerticalMapOn = true;
            }
            Emit(p + "switch_settle_max_s", Max(settle));
            BatchSummary frameOn = Pool(on, w => w.FrameBatches(f => f.FrameMs)), frameOff = Pool(off, w => w.FrameBatches(f => f.FrameMs));
            BatchSummary spanOn = Pool(on, w => w.GpuBatches(g => g.SpanMs)), spanOff = Pool(off, w => w.GpuBatches(g => g.SpanMs));
            BatchSummary mainOn = Pool(on, w => w.FrameBatches(f => f.MainMs)), mainOff = Pool(off, w => w.FrameBatches(f => f.MainMs));
            Summary(p + "on.frame", frameOn);
            Summary(p + "off.frame", frameOff);
            Summary(p + "on.main", mainOn);
            Summary(p + "off.main", mainOff);
            Summary(p + "on.gpu_span", spanOn);
            Summary(p + "off.gpu_span", spanOff);
            Diff(p + "frame_on_minus_off", G0Stats.Difference(frameOn, frameOff));
            Diff(p + "gpu_on_minus_off", G0Stats.Difference(spanOn, spanOff));
            Emit(p + "gpu_timed", gpuLive);
            Segments(p + "on.", on);
            Segments(p + "off.", off);
        }

        // Our clouds on or off; on waits until the host draws again (re-bind, first lay).
        private IEnumerable<ProbeWait> SwitchClouds(bool on)
        {
            S0HostSwitch.Set(on);
            MarkDraws();
            if (on)
            {
                foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            }
            else
            {
                yield return ProbeWait.Frames(3);
            }
        }

        private void ReportOnOff(string p, List<G0Window> on, List<G0Window> off)
        {
            BatchSummary frameOn = Pool(on, w => w.FrameBatches(f => f.FrameMs)), frameOff = Pool(off, w => w.FrameBatches(f => f.FrameMs));
            BatchSummary mainOn = Pool(on, w => w.FrameBatches(f => f.MainMs)), mainOff = Pool(off, w => w.FrameBatches(f => f.MainMs));
            BatchSummary spanOn = Pool(on, w => w.GpuBatches(g => g.SpanMs)), spanOff = Pool(off, w => w.GpuBatches(g => g.SpanMs));
            Summary(p + "on.frame", frameOn);
            Summary(p + "off.frame", frameOff);
            Emit(p + "on.fps", frameOn.Mean > 0 ? 1000.0 / frameOn.Mean : double.NaN);
            Emit(p + "off.fps", frameOff.Mean > 0 ? 1000.0 / frameOff.Mean : double.NaN);
            Summary(p + "on.main", mainOn);
            Summary(p + "off.main", mainOff);
            Summary(p + "on.gpu_span", spanOn);
            Summary(p + "off.gpu_span", spanOff);
            Diff(p + "frame_on_minus_off", G0Stats.Difference(frameOn, frameOff));
            Diff(p + "main_on_minus_off", G0Stats.Difference(mainOn, mainOff));
            Diff(p + "gpu_on_minus_off", G0Stats.Difference(spanOn, spanOff));
            Emit(p + "gpu_timed", gpuLive);
            // the host draws in every A window and in no B window (S0-PLAN P07 done "draws when S0Probe switches it on and draws nothing when off")
            Emit(p + "drawn_share_on", DrawnShare(on));
            Emit(p + "drawn_frames_off", DrawnFrames(off));
            Segments(p + "on.", on);
            int errors = 0;
            foreach (G0Window w in on) errors += w.LogErrors;
            foreach (G0Window w in off) errors += w.LogErrors;
            Emit(p + "log_errors", errors);
        }

        // The 2 ms dummy's on-minus-off with our clouds off (S0-PLAN 3: "the 2 ms dummy marginal once (cross-start spread)").
        private IEnumerable<ProbeWait> DummySpread(S0View view, string p)
        {
            foreach (ProbeWait w in SwitchClouds(false)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            var on = new List<G0Window>();
            var off = new List<G0Window>();
            for (int i = 0; i < 4; i++)
            {
                bool load = i % 2 == 1;
                sampler.DummyOn = load;
                yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                sampler.BeginWindow();
                yield return ProbeWait.Seconds(S0Cells.FirstWindowSeconds);
                (load ? on : off).Add(sampler.EndWindow());
            }
            sampler.DummyOn = false;
            BatchSummary spanOn = Pool(on, w => w.GpuBatches(g => g.SpanMs)), spanOff = Pool(off, w => w.GpuBatches(g => g.SpanMs));
            BatchSummary frameOn = Pool(on, w => w.FrameBatches(f => f.FrameMs)), frameOff = Pool(off, w => w.FrameBatches(f => f.FrameMs));
            BatchSummary direct = Pool(on, w => w.GpuBatches(g => g.DummyMs));
            BatchDifference d = gpuLive ? G0Stats.Difference(spanOn, spanOff) : G0Stats.Difference(frameOn, frameOff);
            Diff(p + "dummy_on_minus_off", d);
            Summary(p + "dummy_direct", direct);
            double gap, gapHw;
            Emit(p + "dummy_agrees", gpuLive && G0Stats.StandInAgrees(d, direct, out gap, out gapHw));
            Emit(p + "dummy_blits", sampler.DummyBlits);
            Summary(p + "off.gpu_span", spanOff);
            Summary(p + "off.frame", frameOff);
        }

        // The live resolution switch (S0-PLAN O1; D-S0-BASE): from the native 1920x1080 base to the 2560x1440 whole-game context, one segment
        // window and a frame-time window there (records, not the cloud bar), back.
        private IEnumerable<ProbeWait> ResolutionSwitch(S0View view, string p)
        {
            int w0 = Screen.width, h0 = Screen.height;
            int cw0 = S0Cells.ContextWidth, ch0 = S0Cells.ContextHeight;
            Row(p + "from", w0 + "x" + h0 + (Screen.fullScreen ? " full screen" : " windowed"));
            if (hostDrawing) foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            double t0 = Elapsed;
            Screen.SetResolution(cw0, ch0, false);
            MarkDraws();
            foreach (ProbeWait w in scenes.WaitFor(() => Screen.width == cw0 && Screen.height == ch0, 10.0)) yield return w;
            bool switched = scenes.Waited;
            Emit(p + "switched_to_1440", switched);
            Emit(p + "switch_s", Elapsed - t0);
            yield return ProbeWait.Seconds(3.0);
            int cw, ch;
            world.CameraPixelSize(out cw, out ch);
            Row(p + "camera_at_1440", cw + "x" + ch);
            if (switched && hostDrawing)
            {
                foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
                Emit(p + "host_draws_at_1440", scenes.Waited);
                var list = new List<G0Window>();
                foreach (ProbeWait w in SegmentWindow(list)) yield return w;
                Segments(p + "at1440.", list);
                BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                Summary(p + "at1440.frame", frame);
                Emit(p + "at1440.fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                foreach (ProbeWait w in Picture(p, "1440")) yield return w;
            }
            t0 = Elapsed;
            Screen.SetResolution(w0, h0, false);
            foreach (ProbeWait w in scenes.WaitFor(() => Screen.width == w0 && Screen.height == h0, 10.0)) yield return w;
            Emit(p + "back", scenes.Waited);
            Emit(p + "back_s", Elapsed - t0);
            yield return ProbeWait.Seconds(3.0);
            world.CameraPixelSize(out cw, out ch);
            Row(p + "camera_back", cw + "x" + ch);
            Row(p + "host_status", S0FieldHost.Status ?? "");
            Emit(p + "host_failed", (S0FieldHost.Status ?? "").StartsWith("FAILED", StringComparison.Ordinal));
        }

        // A placed S0 pose: our clouds on, one segment window, a picture (a record over the stub).
        private IEnumerable<ProbeWait> PoseSegments(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            MarkDraws();
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "host_draws", scenes.Waited);
            // GF1: a pose whose camera left the chart's window waits for its move build and apply, so no move lands in the window
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
            Emit(p + "chart_settled", scenes.Waited);
            Row(p + "chart", S0FieldHost.ChartKind ?? "");
            var list = new List<G0Window>();
            foreach (ProbeWait w in SegmentWindow(list)) yield return w;
            Segments(p, list);
            BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
            Summary(p + "frame", frame);
            Emit(p + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
            // S0 P20 M1: the frame-time tail and the frames that applied a field I1 build
            FrameTail(p, list);
            // S0 P20: what the field shows in this picture (the generator's I1 or the stub fallback, with its reason)
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            // K20 FIXED-OVERCAST: whether the weather in this window is the natural I1 or the forced deck
            Row(p + "overcast_force", WeatherHost.OvercastStatus ?? "");
            // D-GF-21 CLOUD PRESENCE: the field reads a baked weather chain at this pose (0: no weather, no clouds) and the chain's state;
            // with work.cloudy_per_px (the march's realised cloudy samples) the rows fail a cloudless run
            Emit(p + "chain_bound", S0FieldHost.ChainBound ? 1 : 0);
            Emit(p + "chain_bakes", S0FieldHost.ChainBakes);
            Row(p + "chain_status", S0FieldHost.ChainStatus ?? "");
            // a-items fix F1 (R31 with EVE installed): EVE's own cloud layers of the field's body in EVE's live object list (0: yielded or
            // no EVE), whether EVE is controllable, and the yielded body
            Emit(p + "eve.body_layers", EveBodyYield.LoadedLayers(S0FieldHost.BoundBody));
            Emit(p + "eve.yield_available", EveBodyYield.Available ? 1 : 0);
            Row(p + "eve.yielded_body", EveBodyYield.YieldedBody);
            Row(p + "eve.yield_summary", EveBodyYield.Summary);
            // S0 P20 R4: the march's work rows at this pose (after the timed window: the work kernel's frame is not in it)
            var timing = new PoseTiming
            {
                Prefix = p, Start = list[0].Start, End = list[list.Count - 1].End,
                WorkStart = Time.frameCount
            };
            foreach (ProbeWait w in WorkRows(p)) yield return w;
            timing.PictureStart = Time.frameCount;
            foreach (ProbeWait w in Picture(p, "on")) yield return w;
            timing.PictureEnd = Time.frameCount;
            poseTimings.Add(timing);
        }

        // D-FPS-3 diagnostics only. Keep the end of each measured window,
        // the GPU work readback and the screenshot on the apply timeline.
        // Emit after all poses so logging never lands on a measured frame.
        private struct PoseTiming
        {
            internal string Prefix;
            internal double Start, End;
            internal int WorkStart, PictureStart, PictureEnd;
        }

        private readonly List<PoseTiming> poseTimings = new List<PoseTiming>(8);

        // S0 P20 R4 (FIELD-I1-R4 task 1): one frame's work rows of the march at the placed pose, measured on the GPU (FieldHostRenderer's
        // MarchWork, FieldWorkRows): <p>work.samples_per_px, cloudy_per_px, clear_per_px, taps_per_px,
        // j_computed_per_px, j_requested_per_px, iterations_per_px, marched_share, active_lanes (warp of 32), active_lanes64, pixels; and
        // <p>work.state ("measured", or why not).
        private IEnumerable<ProbeWait> WorkRows(string p)
        {
            int before = FieldHostRenderer.WorkResults;
            FieldHostRenderer.WorkRequests++;
            foreach (ProbeWait w in scenes.WaitFor(() => FieldHostRenderer.WorkResults != before, WorkTimeoutS)) yield return w;
            FieldWorkRows rows = FieldHostRenderer.LastWork;
            if (!scenes.Waited || rows == null)
            {
                Row(p + "work.state", "not measured: no work readback within " + WorkTimeoutS + " s (a bundle without MarchWork, or the host did not draw)");
                yield break;
            }
            Row(p + "work.state", "measured");
            rows.Each(p, (k, v) => Emit(k, v));
            lastWork = rows;
        }

        // SAV-1 item 0 (b): the rows WorkRows read last (null when not measured)
        private FieldWorkRows lastWork;

        private const double WorkTimeoutS = 10.0;

        // S0 P20: the host drawing at the view, the wait until the field reads the generator's I1 (bounded by S0Cells.FieldI1WaitSeconds),
        // then the input's rows: the status line (the weather chain or why not), the generator's counters, the chain's state (GPF-1: the
        // CPU build's rows - readbacks, builds, fallbacks, alpha, build_s, map means, texels below the flat shell, the 10-degree bands - are
        // gone with the feed) and a picture at the view.
        private IEnumerable<ProbeWait> FieldI1Wait(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            double t0 = Elapsed, pot0 = WeatherHost.PotClockS();
            int fronts0 = S0FieldHost.GeneratorFronts;
            // GF2: its own bound (S0Cells.FieldI1FirstWaitSeconds; field.overcast keeps FieldI1WaitSeconds)
            foreach (ProbeWait w in scenes.WaitFor(GeneratorWeatherShown, S0Cells.FieldI1FirstWaitSeconds - 15.0)) yield return w;
            Emit(p + "reached", scenes.Waited);
            Emit(p + "wait_s", Elapsed - t0);
            GeneratorFrontRows(p, pot0, fronts0);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Row(p + "generator_status", WeatherHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", WeatherHost.GeneratorKeyframesReady);
            Emit(p + "chain_bound", S0FieldHost.ChainBound ? 1 : 0);
            Emit(p + "chain_bakes", S0FieldHost.ChainBakes);
            Row(p + "chain_status", S0FieldHost.ChainStatus ?? "");
            Row(p + "terrain_chain_status", S0FieldHost.TerrainChainStatus ?? "");
            // D-GF-28: the front's largest lift and its types' offset spread S (m)
            Emit(p + "lift_max_m", S0FieldHost.LiftMaxM);
            Emit(p + "chain_spread_m", S0FieldHost.ChainSpreadM);
            // D-GF-136: failed lift top readbacks (a failed read drops its bake; the previous front stays shown)
            Emit(p + "lift_readback_failures", S0FieldHost.LiftReadbackFailures);
            // GPF-1 Done VRAM row (D-VRAM-1, Medium 1.5 GB for clouds and atmosphere): the weather's GPU memory by owner and the total with
            // the renderer's own (FieldGpuBytes: textures, targets, buffers); the warp tier is counted in the warp pass (it starts at class W)
            VramRows(p);
            bool reached = scenes.Waited;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in Picture(p, reached ? "generator" : "no_weather")) yield return w;
        }

        // LOAD PATH: the field shows the generator's own weather - not the warp tier's coarse stand-in, no fade running
        private static bool GeneratorWeatherShown()
        {
            return S0FieldHost.WeatherSource == WeatherStateSource.Generator && !S0FieldHost.ChainShowsWarpTier && !S0FieldHost.ChainFading;
        }

        // LOAD PATH check F6: the waits that end on GeneratorWeatherShown include the stand-in's pot share and the fade, so they are not
        // like-for-like with the series before (k20 132021, k20b 123105); generator_front_s is the catch-up itself: from the wait's start to
        // the generator's first own front swapped in after it (NaN: it landed before the wait or not at all)
        private void GeneratorFrontRows(string p, double pot0, int fronts0)
        {
            bool landed = S0FieldHost.GeneratorFronts > fronts0;
            Emit(p + "generator_front_s", landed ? S0FieldHost.GeneratorFrontS - pot0 : double.NaN);
            Emit(p + "generator_fronts", S0FieldHost.GeneratorFronts - fronts0);
            Emit(p + "wait_includes_standin_and_fade", true);
            Emit(p + "standin_fronts", S0FieldHost.StandInFronts);
        }

        internal void VramRows(string p)
        {
            Emit(p + "vram.generator_mb", WeatherHost.GeneratorVramMb);
            Emit(p + "vram.warp_tier_mb", WeatherHost.WarpTierVramMb);
            Emit(p + "vram.chain_mb", S0FieldHost.ChainVramMb);
            Emit(p + "vram.terrain_chain_mb", S0FieldHost.TerrainChainVramMb);
            Emit(p + "vram.renderer_mb", S0FieldHost.FieldGpuBytes / 1048576.0);
            // GF-BUGS-4 split check rev 2 R3: the session cache (its part in the renderer's rows and the rest outside them, e.g. a BodyOff
            // stay) and the staging pool; the total counts the renderer, the cache's rest and the pool once each
            double cacheOutsideMb = S0FieldHost.SessionCacheOutsideBytes / 1048576.0, poolMb = StagedTextures.PoolBytes / 1048576.0;
            SessionCacheRows(p + "vram.");
            Emit(p + "vram.weather_total_mb", WeatherHost.GeneratorVramMb + WeatherHost.WarpTierVramMb + S0FieldHost.ChainVramMb
                                             + S0FieldHost.TerrainChainVramMb + S0FieldHost.FieldGpuBytes / 1048576.0 + cacheOutsideMb + poolMb);
        }

        // the session cache's and the staging pool's rows (split check rev 2 R3)
        internal void SessionCacheRows(string q)
        {
            Emit(q + "session_cache_mb", BindTextureCache.Bytes / 1048576.0);
            Emit(q + "session_cache_in_renderer_mb", S0FieldHost.FieldSharedBytes / 1048576.0);
            Emit(q + "session_cache_outside_mb", S0FieldHost.SessionCacheOutsideBytes / 1048576.0);
            Emit(q + "session_cache_count", BindTextureCache.Count);
            Emit(q + "session_cache_hits", BindTextureCache.Hits);
            Emit(q + "staging_pool_mb", StagedTextures.PoolBytes / 1048576.0);
            Emit(q + "staging_pool_count", StagedTextures.PoolCount);
            Emit(q + "staging_made", StagedTextures.StagingMade);
            Emit(q + "staging_reused", StagedTextures.StagingReused);
        }

        // K20 FIXED-OVERCAST (DECISIONS D-INTEGRATION-1 (1)): the host's overcast force on (WeatherHost.ForceOvercast), the wait until it is
        // applied and the field reads the forced I1 (GPF-1: a chain bake after the force; bounded as field.i1_wait), the force's rows
        // (status, reachable, the cover reached at the centre, x, radius), the field input's rows and a picture. The force stays on for the overcast poses; host.off_check and the scenario's end remove it.
        private IEnumerable<ProbeWait> OvercastForce(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            double t0 = Elapsed, pot0 = WeatherHost.PotClockS();
            int fronts0 = S0FieldHost.GeneratorFronts;
            // GF1 (D-GF-1 F6): one force over every test place, solved once, never re-centred (StubPlace its centre)
            S0FieldHost.OvercastPlaces = S0Follow.ForcePlaces();
            WeatherHost.ForceOvercast = true;
            // GPF-1: the forced weather is drawn once the chain baked a bracket after the force (ChainBakesAtForce)
            foreach (ProbeWait w in scenes.WaitFor(() => WeatherHost.OvercastApplied && GeneratorWeatherShown()
                                                         && S0FieldHost.ChainBakes > S0FieldHost.ChainBakesAtForce,
                         S0Cells.FieldI1WaitSeconds - 15.0)) yield return w;
            bool reached = scenes.Waited;
            Emit(p + "reached", reached);
            Emit(p + "wait_s", Elapsed - t0);
            GeneratorFrontRows(p, pot0, fronts0);
            Row(p + "force_status", WeatherHost.OvercastStatus ?? "");
            Emit(p + "force_applied", WeatherHost.OvercastApplied);
            Emit(p + "force_reachable", WeatherHost.OvercastReachable);
            Emit(p + "force_reached_cover", WeatherHost.OvercastReachedCover);
            Emit(p + "force_x", WeatherHost.OvercastX);
            Emit(p + "force_radius_m", WeatherHost.OvercastRadiusM);
            // GF1 (CODE-CHECK fix 6): the force's solve and the wait against its bound
            Emit(p + "force_solve_s", WeatherHost.OvercastSolveSeconds);
            Emit(p + "wait_bound_s", S0Cells.FieldI1WaitSeconds - 15.0);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Row(p + "generator_status", WeatherHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", WeatherHost.GeneratorKeyframesReady);
            // GPF-1: the CPU build's rows (builds, map means, texels below the flat shell, bands) are gone with the feed; the chain's
            Emit(p + "chain_bakes_since_force", S0FieldHost.ChainBakes - S0FieldHost.ChainBakesAtForce);
            Emit(p + "chain_bound", S0FieldHost.ChainBound ? 1 : 0);
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in Picture(p, reached ? "overcast" : "not_forced")) yield return w;
        }

        // S0 P20 M1 (FIELD-I1-CHECK M1; memory fps-48-always-ours): rows of the windows' frame-time tail (S0FrameTail: frame_p99_ms,
        // fps_1pct_low, frame_max_ms, frames) and of the frames that applied a field I1 build inside them (build_frames, build_frame_ms_max,
        // build_frame_ms_mean, build_after_frame_ms_max, build_frames_over_48: an applied frame or the frame after it longer than 1 000 / 48 ms).
        // D-FPS-3: the ordinary tail without the applied, after and staging frames (ordinary_frames, stage_frames, frame_p99_ordinary_ms),
        // the pose's apply bar max(1 000 / 48, ordinary p99) (apply_bar_ms), the applied frames over it on the windows' clock
        // (build_frames_over_bar), and the host's apply records inside the windows get this pose and its bar (S0ApplyLog.Attribute).
        // GPF-1: no swap path since GPF-1 (no applies, no staging frames): the tail is computed with empty apply and stage lists, so the
        // build_* / stage_frames / applies_attributed rows are structurally 0 (NaN for the build ms rows) and the ordinary tail is the tail.
        // SAV-1: returns the pot's estimated spend per frame over the windows (pot.spent_ms_mean; NaN without pot frames)
        private double FrameTail(string p, List<G0Window> windows)
        {
            var starts = new List<double[]>();
            var ms = new List<double[]>();
            foreach (G0Window w in windows)
            {
                var s = new double[w.Frames.Length];
                var m = new double[w.Frames.Length];
                for (int i = 0; i < w.Frames.Length; i++)
                {
                    s[i] = w.Frames[i].Time;
                    m[i] = w.Frames[i].FrameMs;
                }
                starts.Add(s);
                ms.Add(m);
            }
            S0FrameTail t = S0FrameTail.Of(starts, ms, new double[0], new double[0]);
            // no swap path since GPF-1
            const int attributed = 0;
            Emit(p + "ordinary_frames", t.OrdinaryFrames);
            Emit(p + "stage_frames", t.StageFrames);
            Emit(p + "frame_p99_ordinary_ms", t.OrdinaryP99Ms);
            Emit(p + "apply_bar_ms", t.ApplyBarMs);
            Emit(p + "build_frames_over_bar", t.BuildFramesOverBar);
            Emit(p + "applies_attributed", attributed);
            Emit(p + "frames", t.Frames);
            Emit(p + "frame_p99_ms", t.P99Ms);
            Emit(p + "fps_1pct_low", t.OnePercentLowFps);
            Emit(p + "frame_max_ms", t.MaxMs);
            Emit(p + "build_frames", t.BuildFrames);
            Emit(p + "build_frame_ms_max", t.BuildFrameMsMax);
            Emit(p + "build_frame_ms_mean", t.BuildFrameMsMean);
            Emit(p + "build_after_frame_ms_max", t.AfterBuildFrameMsMax);
            Emit(p + "build_frames_over_48", t.BuildFramesOver48);
            return PotRows(p, windows);
        }

        // D-GF-49 THE POT ROWS of a window (the host's BackgroundGpuPot record over the windows' clock): B this view got (mean, min, p95), the
        // realised background GPU ms per frame by the steps' estimates (mean, p95, max), frames that borrowed ahead (urgent), initial-build
        // frames. Draft B8: pot.spent_ms_p95 <= pot.b_ms_p95 + 0.025 outside borrow / initial frames
        private double PotRows(string p, List<G0Window> windows)
        {
            BackgroundGpuPot pot = WeatherHost.Pot;
            int frames = 0, borrow = 0, initial = 0, guard = 0, idle = 0;
            double bMin = double.NaN, bP95 = double.NaN, sP95 = double.NaN, sMax = double.NaN, bSum = 0.0, sSum = 0.0;
            if (pot != null)
                foreach (G0Window w in windows)
                {
                    PotWindow x = pot.WindowOf(w.Start, w.End);
                    if (x.Frames == 0) continue;
                    frames += x.Frames;
                    borrow += x.BorrowFrames;
                    initial += x.InitialFrames;
                    guard += x.GuardFrames;
                    idle += x.IdleFrames;
                    bSum += x.BMean * x.Frames;
                    sSum += x.SpentMean * x.Frames;
                    bMin = double.IsNaN(bMin) ? x.BMin : Math.Min(bMin, x.BMin);
                    // over several windows: the largest window p95 (a record, not a pooled percentile)
                    bP95 = double.IsNaN(bP95) ? x.BP95 : Math.Max(bP95, x.BP95);
                    sP95 = double.IsNaN(sP95) ? x.SpentP95 : Math.Max(sP95, x.SpentP95);
                    sMax = double.IsNaN(sMax) ? x.SpentMax : Math.Max(sMax, x.SpentMax);
                }
            Emit(p + "pot.frames", frames);
            Emit(p + "pot.b_ms_mean", frames > 0 ? bSum / frames : double.NaN);
            Emit(p + "pot.b_ms_min", bMin);
            Emit(p + "pot.b_ms_p95", bP95);
            Emit(p + "pot.spent_ms_mean", frames > 0 ? sSum / frames : double.NaN);
            Emit(p + "pot.spent_ms_p95", sP95);
            Emit(p + "pot.spent_ms_max", sMax);
            Emit(p + "pot.borrow_frames", borrow);
            Emit(p + "pot.initial_frames", initial);
            // GF-BUGS-4 check F3: frames under the rev 4 B1 guard (real p95 above 20 ms: B = 0)
            Emit(p + "pot.guard_frames", guard);
            // SAV-1 item 0 (a): frames with the pot-idle probe switch on (BackgroundGpuPot.Idle)
            Emit(p + "pot.idle_frames", idle);
            return frames > 0 ? sSum / frames : double.NaN;
        }

        // One window of at least S0Cells.SegmentFrames GPU frames (at most SegmentWindowMaxS seconds).
        private IEnumerable<ProbeWait> SegmentWindow(List<G0Window> into)
        {
            sampler.BeginWindow();
            double end = Time.realtimeSinceStartup + SegmentWindowMaxS;
            int frames = 0;
            while (Time.realtimeSinceStartup < end && frames < S0Cells.SegmentFrames)
            {
                yield return ProbeWait.Frames(10);
                frames += 10;
            }
            into.Add(sampler.EndWindow());
        }

        private IEnumerable<ProbeWait> HostOffCheck(string p)
        {
            // S0 P20b K2a rows: the generator's I1 on the game path over the probe's whole host time (keyframes made ready, snapshots built
            // on the worker, overflowed packs (expected 0), frames that dispatched (at most one dispatch per frame by construction))
            Row(p + "generator_status", WeatherHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", WeatherHost.GeneratorKeyframesReady);
            Emit(p + "generator_snapshots", WeatherHost.GeneratorSnapshots);
            Emit(p + "generator_pack_overflows", WeatherHost.GeneratorPackOverflows);
            Emit(p + "generator_dispatch_frames", WeatherHost.GeneratorDispatches);
            // D-GF-35: dispatches made urgent by the bracket's lead (cold start, cut, force, warp) and frames the generator waited for room
            Emit(p + "generator_urgent_dispatches", WeatherHost.GeneratorUrgentDispatches);
            Emit(p + "generator_deferred_frames", WeatherHost.GeneratorDeferredFrames);
            Emit(p + "generator_steps", WeatherHost.GeneratorSteps);
            // D-GF-49: the shared pot over the host time: steps / tier slices / weight-only mixes held back for room, frames that borrowed
            // one frame's B ahead, frames beyond the borrow limit (named exceptions: the chain's MinRows band, the first mix after a swap),
            // initial builds started; draft B8 generator_urgent_beyond_budget = frames beyond the borrow limit
            Emit(p + "generator_steps_deferred", WeatherHost.GeneratorStepsDeferred);
            Emit(p + "warp_tier_slices_held", WeatherHost.WarpTierSlicesHeld);
            Emit(p + "chain_mixes_held", S0FieldHost.ChainMixesHeld);
            // A3 H5: the tier's state uploads held for room, the chain's copies booked (estimated GPU ms); A3 H3: chains and terrain chains
            // started again after a render texture loss; A3 H1: the worst frame after any class change over the host time, the tier's start
            Emit(p + "warp_tier_uploads_held", WeatherHost.WarpTierUploadsHeld);
            Emit(p + "chain_copy_ms_total", S0FieldHost.ChainCopyMsTotal);
            Emit(p + "chain_target_losses", S0FieldHost.ChainTargetLosses);
            Emit(p + "terrain_target_losses", S0FieldHost.TerrainTargetLosses);
            Emit(p + "class_change_frame_ms_max", S0FieldHost.ClassWatch.FrameMaxMsAll);
            Emit(p + "warp_tier_start_s", WeatherHost.WarpTierStartS);
            Emit(p + "pot_frames", WeatherHost.Pot != null ? WeatherHost.Pot.Frames : 0);
            Emit(p + "pot_borrow_frames", WeatherHost.Pot != null ? WeatherHost.Pot.BorrowFrames : 0);
            Emit(p + "pot_over_frames", WeatherHost.Pot != null ? WeatherHost.Pot.OverFrames : 0);
            // GF-BUGS-4 check F3: the guard's trigger count (rev 4 B8)
            Emit(p + "pot_guard_triggers", WeatherHost.Pot != null ? WeatherHost.Pot.GuardTriggers : 0);
            Emit(p + "pot_initial_builds", WeatherHost.InitialBuilds);
            // GPF-1 Done "main-thread field ms below today": the host's main-thread time per running frame over the probe's host time
            Emit(p + "host_tick_ms_mean", S0FieldHost.TickFrames > 0 ? S0FieldHost.TickMsTotal / S0FieldHost.TickFrames : double.NaN);
            Emit(p + "host_tick_ms_max", S0FieldHost.TickMsMax);
            // D-GF-41: the longest frame per part of the host's tick (which part holds the remaining start hitch)
            for (int k = 0; k < S0FieldHost.TickPartMaxMs.Length; k++)
                Emit(p + "host_tick_part_ms_max." + S0FieldHost.TickPartNames[k], S0FieldHost.TickPartMaxMs[k]);
            Row(p + "host_tick_step_max_phase", S0FieldHost.StepMaxPhase ?? "");
            // GF-BIND: the staged starts (the bind, the generator, the chain): the longest start frame (one start's steps; all starts of one
            // host tick), the start frames, and per step group the longest step, the sum and the steps (ms)
            StartLog sl = WeatherHost.StartSteps;
            Emit(p + "host_tick_start_frame_ms_max", sl.FrameMaxMs);
            Emit(p + "host_tick_start_tick_ms_max", sl.FrameSpanMaxMs);
            Emit(p + "host_tick_start_frames", sl.Frames);
            foreach (string g in sl.Groups)
            {
                StartLog.Group r = sl.Of(g);
                Emit(p + "host_tick_start_step_ms_max." + g, r.MaxMs);
                Emit(p + "host_tick_start_step_ms_sum." + g, r.SumMs);
                Emit(p + "host_tick_start_steps." + g, r.Steps);
            }
            // D-GF-64 (4): the last completed rebind's start under the floor (RebindStartFloor; NaN / 0 without a rebind): its start seconds
            // (first to last start frame), seconds from the rebind, start frames, the longest start frame (ms, all starts of a tick), the
            // frames above FloorMs + tolerance (indivisible steps only), the frames that used the floor; the floor frames the pot kept out
            RebindStartFloor rf = WeatherHost.RebindFloor;
            Emit(p + "host_rebind_floor_ms", RebindStartFloor.FloorMs);
            Emit(p + "host_rebind_completed", rf.Completed);
            Emit(p + "host_rebind_start_s", rf.StartS);
            Emit(p + "host_rebind_total_s", rf.TotalS);
            Emit(p + "host_rebind_start_frames", rf.StartFrames);
            Emit(p + "host_rebind_start_frame_ms_max", rf.StartFrameMaxMs);
            Emit(p + "host_rebind_frames_above_floor", rf.FramesAboveFloor);
            Emit(p + "host_rebind_floor_used_frames", rf.FloorUsedFrames);
            Emit(p + "pot_floor_frames", WeatherHost.Pot != null ? WeatherHost.Pot.FloorFrames : 0);
            Emit(p + "host_tick_frames", S0FieldHost.TickFrames);
            // S0 P20: the field's input over the probe's host time
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            // the weather chain over the host time (GPF-1: the feed's build / fallback / decode / build-error counters are gone with it)
            Emit(p + "chain_bakes", S0FieldHost.ChainBakes);
            Emit(p + "chain_bakes_started", S0FieldHost.ChainBakesStarted);
            Row(p + "chain_status", S0FieldHost.ChainStatus ?? "");
            // S0 P20 M1 / D-FPS-3 THE APPLY-FRAME ROWS are retired with the swap path (GPF-1, D-GF-28: no CPU build is decoded, applied,
            // staged or swapped; the chain's bake and mix are GPU passes inside every frame's budget, so the poses' fps windows hold them).
            // Not written as constants: a structural 0 would pass their gates without measuring anything. The chain's own rows instead.
            Emit(p + "chain_swaps", S0FieldHost.ChainClock != null ? S0FieldHost.ChainClock.Swaps : 0);
            Emit(p + "chain_jumps", S0FieldHost.ChainClock != null ? S0FieldHost.ChainClock.Jumps : 0);
            Emit(p + "chain_source_lost", S0FieldHost.ChainSourceLost);
            Emit(p + "chain_last_dispatch_ms", S0FieldHost.ChainLastDispatchMs);
            // GF5: the bound body and the rebinds of the start (a k20 stays on the home body: 0)
            Row(p + "bound_body", S0FieldHost.BoundBody ?? "");
            Emit(p + "body_rebinds", S0FieldHost.BodyRebinds);
            // THE CLOUDS OFF ALONE: the weather is a module of its own and runs on. Its generator stays (no new start), its steps go on
            // while the game's clock runs, the chain and the buffer of the dome field are gone; then the clouds on again
            WeatherHost w = WeatherModule.Host;
            int started = WeatherHost.GeneratorStarts;
            long steps0 = WeatherHost.GeneratorSteps + WeatherHost.WarpTierStates;
            S0HostSwitch.SetClouds(false);
            yield return ProbeWait.Frames(5);
            Emit(p + "clouds_off.buffer_attached", S0FieldHost.BufferAttached);
            Row(p + "clouds_off.chain_status", S0FieldHost.ChainStatus ?? "");
            yield return ProbeWait.Seconds(3.0);
            Emit(p + "clouds_off.weather_runs", w.Runs);
            Emit(p + "clouds_off.weather_not_restarted", WeatherHost.GeneratorStarts == started);
            Emit(p + "clouds_off.weather_brackets_now", TimeService.Running && w.BracketsAt(TimeService.Current.WeatherUt));
            Emit(p + "clouds_off.weather_steps", WeatherHost.GeneratorSteps + WeatherHost.WarpTierStates - steps0);
            Emit(p + "clouds_off.stand_in_wanted", WeatherHost.StandInWanted);
            // K20 FIXED-OVERCAST: the request off, the weather off releases the generator and its force
            WeatherHost.ForceOvercast = false;
            S0HostSwitch.Set(false);
            yield return ProbeWait.Frames(5);
            Emit(p + "overcast_applied_after_off", WeatherHost.OvercastApplied);
            Emit(p + "buffer_attached", S0FieldHost.BufferAttached);
            Emit(p + "passes", S0FieldHost.LastPasses != null ? S0FieldHost.LastPasses.Length : -1);
            Row(p + "host_status", S0FieldHost.Status ?? "");
            Row(p + "generator_status_after_off", WeatherHost.GeneratorStatus ?? "");
            // expected "off": the input ended with the host and the stub is back in the CPU field
            Row(p + "field_input_after_off", S0FieldHost.FieldInput ?? "");
            foreach (PoseTiming t in poseTimings)
            {
                Emit(t.Prefix + "window_start_s", t.Start);
                Emit(t.Prefix + "window_end_s", t.End);
                Emit(t.Prefix + "work_start_frame", t.WorkStart);
                Emit(t.Prefix + "picture_start_frame", t.PictureStart);
                Emit(t.Prefix + "picture_end_frame", t.PictureEnd);
            }
        }

        // The 2 ms dummy calibrated by the proxy's timestamps (G0Probe.CalibrateDummy's method).
        private IEnumerable<ProbeWait> CalibrateDummy(string p)
        {
            int width = Math.Max(64, Screen.width), height = Math.Max(64, Screen.height);
            double end = Time.realtimeSinceStartup + 5.0;
            while (Time.realtimeSinceStartup < end && sampler.GpuFramesRead < 10) yield return ProbeWait.Frames(1);
            gpuLive = sampler.GpuTimed && sampler.GpuFramesRead >= 10;
            Emit("S0.gpu_timestamps", gpuLive);
            Row("S0.gpu_source", gpuLive ? "dxgi proxy D3D11 timestamp queries (KspProfRead)" : "none: " + (sampler.GpuProblem ?? "no proxy frames were read"));
            int blits = gpuLive ? DummyStartBlits : DummyFallbackBlits;
            double measured = double.NaN;
            for (int round = 0; round < (gpuLive ? 3 : 0); round++)
            {
                sampler.BuildDummy(blits, width, height);
                sampler.DummyOn = true;
                yield return ProbeWait.Seconds(1.0);
                sampler.BeginWindow();
                yield return ProbeWait.Seconds(2.0);
                G0Window window = sampler.EndWindow();
                sampler.DummyOn = false;
                measured = G0Stats.Summarise(window.GpuBatches(g => g.DummyMs)).Mean;
                int next = G0Stats.ScaleCount(blits, measured, DummyTargetMs, DummyMaxBlits);
                if (next == blits) break;
                blits = next;
            }
            sampler.BuildDummy(blits, width, height);
            Emit(p + "dummy_blits", blits);
            Emit(p + "dummy_calibration_ms", measured);
        }

        // --- the preconditions (S0-PLAN 3 "K-START PRECONDITIONS") ---------------------------------------------------------------------------

        // The settings of the base in every scene (KSP may set the cap again on a scene load): our old cloud paths, the generator, the painter
        // off in A and B; no vsync, no frame cap; and the rows that say the start's state.
        // a-items item 1 (S0-PLAN O8): the field is the renderer of the product's cloud source, so the start keeps the product's defaults
        // cloudSource ReDefinition and ownClouds 1 (they open the field's gate, CloudGates.S0FieldMayDraw); weatherEffects 0 keeps the old
        // generator out of WeatherHub, without which the rain shafts and the painter / 2D shell draw nothing.
        private void Preconditions(string scene)
        {
            SetSetting(AtmospheresSettings.Keys.CloudSource, (double)(int)CloudSourceKind.ReDefinition);
            SetSetting(AtmospheresSettings.Keys.OwnClouds, 1.0);
            SetSetting(AtmospheresSettings.Keys.WeatherEffects, 0.0);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            string q = "S0.pre." + scene + ".";
            Row(q + "switches", "cloudSource " + AtmospheresSettings.CloudSource + ", ownClouds " + AtmospheresSettings.OwnClouds + ", weatherEffects "
                                 + AtmospheresSettings.Number(AtmospheresSettings.Keys.WeatherEffects) + ", vSyncCount " + QualitySettings.vSyncCount + ", targetFrameRate "
                                 + Application.targetFrameRate);
            Emit(q + "old_clouds_off", !CloudGates.GeneratorInstalled(AtmospheresSettings.Number) && !CloudGates.EvePainterOn(AtmospheresSettings.Number));
            Emit(q + "field_gate_open", CloudGates.S0FieldMayDraw(AtmospheresSettings.Number, null, EveRenderCompat.Blocked));
            Emit(q + "no_cap", QualitySettings.vSyncCount == 0 && Application.targetFrameRate <= 0);
            if (scene != "mainmenu") return;
            string[] args = Args();
            bool fogOff = true;
            foreach (string a in FogOffArguments) fogOff &= CommandLine.Has(args, a, true);
            Emit("S0.pre.fog_off_by_argument", fogOff);
            Emit("S0.pre.clouds_kerbin_cfg_absent", !File.Exists(Path.Combine(KSPUtil.ApplicationRootPath, CloudsKerbinCfg.Replace('/', Path.DirectorySeparatorChar))));
            Row("S0.pre.screen", Screen.width + "x" + Screen.height + (Screen.fullScreen ? " full screen" : " windowed"));
            Emit("S0.pre.screen_1080", Screen.width == S0Cells.CostWidth && Screen.height == S0Cells.CostHeight && !Screen.fullScreen);
            string upscaler = MainUpscalerEnabled();
            Row("S0.pre.upscaler_setting", "GameData/ReDefinition/Main/PluginData/settings.cfg enabled = " + upscaler);
            Emit("S0.pre.upscaler_off", string.Equals(upscaler, "False", StringComparison.OrdinalIgnoreCase));
            Emit("S0.pre.quality_level", QualitySettings.GetQualityLevel());
            Emit("S0.pre.eve_loaded", Loaded("EVEManager"));
            Emit("S0.pre.scatterer_loaded", Loaded("scatterer"));
            double sv = FieldSv();
            Emit("S0.pre.product_sv", sv);
            Emit("S0.pre.product_sv_is_base", Math.Abs(sv - S0Cells.BaseSv) < 1e-9);
            Row("S0.pre.product_sv_note", "the field product's s_v (ScaleSheet.ProductVariant " + ScaleSheet.ProductVariant + "); D-S0-BASE: W-v 3.5 is the base, 3.0 only K2d's comparison");
            Emit("S0.pre.captures_cap_gb", S0Captures.CapBytes / (1024.0 * 1024.0 * 1024.0));
        }

        // The main mod's upscaler switch as the start's file holds it (the series pins enabled = False: native frames, D-S0-BASE); "missing"
        // where the file or the key is not there.
        private static string MainUpscalerEnabled()
        {
            try
            {
                string path = Path.Combine(KSPUtil.ApplicationRootPath, Path.Combine("GameData", Path.Combine("ReDefinition", Path.Combine("Main",
                    Path.Combine("PluginData", "settings.cfg")))));
                if (!File.Exists(path)) return "missing";
                foreach (string line in File.ReadAllLines(path))
                {
                    string t = line.Trim();
                    if (!t.StartsWith("enabled", StringComparison.Ordinal)) continue;
                    int eq = t.IndexOf('=');
                    if (eq > 0 && t.Substring(0, eq).Trim() == "enabled") return t.Substring(eq + 1).Trim();
                }
                return "missing";
            }
            catch (Exception e)
            {
                return "unreadable (" + e.GetType().Name + ")";
            }
        }

        private static bool Loaded(string name)
        {
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // --- pictures, rows, sidecars --------------------------------------------------------------------------------------------------------

        // GF-PKG-3 item 2 (k20 20261219-032136 #37: an apply in the 104 ms frames of the warp exit's unpack and the next cell's placement):
        // the probe's own scene work (a placement, an orbit set) marks its frames from its start until two frames after its end
        // (S0FieldHost.ProbeActionUntilFrame: the apply records' "probe" flag; the host holds a ready swap meanwhile, bounded)
        internal static void MarkProbeWork(bool on)
        {
            S0FieldHost.ProbeActionUntilFrame = on ? int.MaxValue : Time.frameCount + 2;
        }

        // GF-PKG-4 item 2 (k20 20261219-055010 #37: the probe's work began in the frame after a swap, 108 ms): the mark set, then
        // S0ApplyLog.ProbeLeadFrames frames before the first action (a swap of the frame before the mark keeps its frame after it free of the
        // action; whatever becomes ready meanwhile is held)
        internal static IEnumerable<ProbeWait> BeginProbeWork()
        {
            MarkProbeWork(true);
            yield return ProbeWait.Frames(S0ApplyLog.ProbeLeadFrames);
        }

        // The screen as the player sees it, UI hidden, at the end of a frame (KSP's own screenshot path); the folder capped at 10 GB.
        // GF-PKG-3 item 3: everyFrame (optional) runs in each of the picture's frames (a camera kept on a moving aim under warp)
        private IEnumerable<ProbeWait> Picture(string p, string state, Action everyFrame = null)
        {
            string name = start + "-" + p.Substring("S0.cell.".Length).TrimEnd('.') + "-" + state + ".png";
            string path = Path.Combine(Folder(), name);
            Directory.CreateDirectory(Folder());
            // GF-PKG-2 item 2: the picture's frames (hide UI, capture, show UI) are marked for the apply records
            // GF-PKG-3 item 2 (k20 20261219-032136 #33: an apply's frame 21.1 ms with the UI hidden in the same frame, after the host's
            // swap): the mark first, then two frames before the UI goes (a swap in this frame has its frame after it free of the picture;
            // the host holds a ready swap while the mark stands), the mark over the show-UI frame and one more
            S0FieldHost.ProbeActionUntilFrame = Time.frameCount + 2 + 2 + 3 + 2;
            foreach (ProbeWait w in FramesWith(2, everyFrame)) yield return w;
            GameEvents.onHideUI.Fire();
            foreach (ProbeWait w in FramesWith(2, everyFrame)) yield return w;
            ScreenCapture.CaptureScreenshot(path);
            // gf-pkg-6 item 2: the frame the capture is taken in (its end), for the rows of what the picture shows
            lastCaptureFrame = Time.frameCount;
            foreach (ProbeWait w in FramesWith(3, everyFrame)) yield return w;
            GameEvents.onShowUI.Fire();
            cellPictures.Add(name);
            Row(p + "picture." + state, name);
            List<string> removed = S0Captures.Prune(Folder(), S0Captures.CapBytes);
            if (removed.Count > 0) Emit("S0.captures.pruned", removed.Count);
        }

        // n frames; with an action, one frame at a time with the action before each
        private static IEnumerable<ProbeWait> FramesWith(int n, Action everyFrame)
        {
            if (everyFrame == null)
            {
                yield return ProbeWait.Frames(n);
                yield break;
            }
            for (int i = 0; i < n; i++)
            {
                everyFrame();
                yield return ProbeWait.Frames(1);
            }
        }

        private string Folder()
        {
            return Path.Combine(KSPUtil.ApplicationRootPath, DumpFolder.Replace('/', Path.DirectorySeparatorChar));
        }

        // A text row of the cell, kept for its sidecar.
        private void Row(string metric, string text)
        {
            EmitText(metric, text);
            cellRows.Add(new KeyValuePair<string, string>(metric, text));
        }

        private void WriteSidecar(S0Cell cell, S0View view, string label, double seconds, string how)
        {
            try
            {
                var json = new ReconJson().BeginObject().Text("series", Series).Text("start", start).Text("cell", cell.Id).Text("kind", cell.Kind.ToString())
                    .Text("owner", cell.Owner).Text("purpose", cell.Purpose.ToString()).Text("how", how).Text("label", label)
                    .Number("plannedSeconds", cell.PlannedSeconds).Number("seconds", seconds).Number("scenarioSeconds", clock.Scenario(Elapsed))
                    .Text("screen", Screen.width + "x" + Screen.height).Text("hostStatus", S0FieldHost.Status ?? "").Text("weatherSource", S0FieldHost.WeatherSource.ToString())
                    .Text("tables", S0FieldHost.TablesNote ?? "").Number("productSv", FieldSv())
                    .Text("cloudSource", AtmospheresSettings.CloudSource.ToString()).Flag("ownClouds", AtmospheresSettings.OwnClouds);
                if (view != null) json.Text("view", view.DataLine);
                json.BeginArray("pictures");
                foreach (string pic in cellPictures) json.Text(null, pic);
                json.EndArray().BeginObject("rows");
                foreach (KeyValuePair<string, string> kv in cellRows) json.Text(kv.Key, kv.Value);
                json.EndObject();
                NumberRows(json, cellNumbers);
                json.EndObject();
                json.Save(Path.Combine(Folder(), start + "-" + cell.Id + ".json"));
            }
            catch (Exception e)
            {
                Say("the sidecar of " + cell.Id + " could not be written (" + e.GetType().Name + " " + e.Message + ")");
            }
            finally
            {
                cellOpen = false;
            }
        }

        // SAV-1 item 0 (a): the cell's numeric rows as the sidecar's object "numbers" (metric -> value; NaN / infinity as null; a metric
        // emitted twice keeps its last value, as the series' row reader does)
        internal static ReconJson NumberRows(ReconJson json, IList<KeyValuePair<string, double>> numbers)
        {
            var last = new Dictionary<string, int>();
            for (int i = 0; i < numbers.Count; i++) last[numbers[i].Key] = i;
            json.BeginObject("numbers");
            for (int i = 0; i < numbers.Count; i++)
                if (last[numbers[i].Key] == i) json.Number(numbers[i].Key, numbers[i].Value);
            return json.EndObject();
        }

        private bool ended;

        // Once: the host off, the seam cleared, the clock back at 1x, the hold off, the closing rows, the sampler released.
        private void EndScenario()
        {
            if (ended) return;
            ended = true;
            try
            {
                TerrainRasterModule.Hold = false;
                WeatherHost.ForceOvercast = false;
                S0HostSwitch.Set(false);
                FieldHostRenderer.SegmentMark = null;
                DensityField.Chain.FieldChainGpu.MixMark = null;
                if (TimeWarp.fetch != null && TimeWarp.CurrentRateIndex != 0) TimeWarp.SetRate(0, true, false);
                world.StopHold();
            }
            catch (Exception e)
            {
                Say("the clean-up at the end failed (" + e.GetType().Name + " " + e.Message + ")");
            }
            try
            {
                ReleasePositionCopies();
            }
            catch (Exception e)
            {
                Say("the clean-up at the end failed (" + e.GetType().Name + " " + e.Message + ")");
            }
            LogRows();
            Emit("S0.cells.left_out", leftOut.Count);
            EmitText("S0.cells.left_out_list", string.Join(", ", leftOut.ToArray()));
            Emit("S0.cells.errors", cellErrors.Count);
            EmitText("S0.cells.errors_list", string.Join(", ", cellErrors.ToArray()));
            Emit("S0.scenario_s", clock.Scenario(Elapsed));
            Emit("S0.scenario_within_hard_end", !clock.PastHardEnd(Elapsed));
            G0Sampler.Release();
            Say("the scenario ended");
        }

        // --- statistics rows ----------------------------------------------------------------------------------------------------------------

        private static BatchSummary Pool(List<G0Window> windows, Func<G0Window, double[]> pick)
        {
            var all = new List<double>();
            foreach (G0Window w in windows) all.AddRange(pick(w));
            return G0Stats.Summarise(all);
        }

        private void Summary(string prefix, BatchSummary s)
        {
            Emit(prefix + "_ms", s.Mean);
            Emit(prefix + "_hw_ms", s.HalfWidth);
        }

        private void Diff(string prefix, BatchDifference d)
        {
            Emit(prefix + "_ms", d.Mean);
            Emit(prefix + "_hw_ms", d.HalfWidth);
        }

        // Per field segment (FieldHostRenderer.SegmentNames) its mean, half-width and frames, and the span from the first marker to the last.
        private void Segments(string prefix, List<G0Window> windows)
        {
            for (int k = 1; k < FieldHostRenderer.SegmentNames.Length; k++)
            {
                int kk = k;
                string name = FieldHostRenderer.SegmentNames[k].Substring("Atmospheres/Field/".Length).ToLowerInvariant();
                Summary(prefix + "seg." + name, Pool(windows, w => w.SegmentBatches(kk)));
                int frames = 0;
                foreach (G0Window w in windows) frames += w.SegmentFrames(kk);
                Emit(prefix + "seg." + name + ".frames", frames);
                // LOAD PATH (flight_20km tail; check F1): the per-frame spread of each segment (the _hw rows are batch-mean half-widths: a
                // drift over the window, not a frame's spike)
                PerFrameRows(prefix + "seg." + name, windows, g => g.Segments != null && kk < g.Segments.Length ? g.Segments[kk] : double.NaN);
            }
            Summary(prefix + "seg.total", Pool(windows, w => w.SegmentSpanBatches()));
            PerFrameRows(prefix + "seg.total", windows, g => g.SegmentSpanMs);
            // the frame's own per-frame spread: real frame, main thread, physics, and the GPU's present to present
            PerFrameRows(prefix + "frame", windows, null, f => f.FrameMs);
            PerFrameRows(prefix + "main", windows, null, f => f.MainMs);
            PerFrameRows(prefix + "physics", windows, null, f => f.PhysicsMs);
            PerFrameRows(prefix + "gpu_present", windows, g => g.PresentToPresentMs);
        }

        // p50 / p95 / p99 / max over every frame of the windows (GPU samples by gpu, else frame samples by frame; NaN values left out)
        private void PerFrameRows(string q, List<G0Window> windows, Func<G0GpuSample, double> gpu, Func<G0FrameSample, double> frame = null)
        {
            var v = new List<double>();
            foreach (G0Window w in windows)
            {
                if (gpu != null && w.Gpu != null)
                    foreach (G0GpuSample g in w.Gpu)
                    {
                        double x = gpu(g);
                        if (!double.IsNaN(x)) v.Add(x);
                    }
                if (frame != null && w.Frames != null)
                    foreach (G0FrameSample f in w.Frames)
                    {
                        double x = frame(f);
                        if (!double.IsNaN(x)) v.Add(x);
                    }
            }
            if (v.Count == 0) return;
            v.Sort();
            Emit(q + ".p50_ms", v[Math.Min(v.Count - 1, (int)Math.Ceiling(0.50 * v.Count) - 1)]);
            Emit(q + ".p95_ms", v[Math.Min(v.Count - 1, (int)Math.Ceiling(0.95 * v.Count) - 1)]);
            Emit(q + ".p99_ms", v[Math.Min(v.Count - 1, (int)Math.Ceiling(0.99 * v.Count) - 1)]);
            Emit(q + ".max_ms", v[v.Count - 1]);
        }

        private static double DrawnShare(List<G0Window> windows)
        {
            int drawn = 0, all = 0;
            foreach (G0Window w in windows)
            {
                drawn += w.SegmentFrames(FieldHostRenderer.SegMarch);
                all += w.Gpu.Length;
            }
            return all > 0 ? drawn / (double)all : double.NaN;
        }

        private static int DrawnFrames(List<G0Window> windows)
        {
            int drawn = 0;
            foreach (G0Window w in windows) drawn += w.SegmentFrames(FieldHostRenderer.SegMarch);
            return drawn;
        }

        private static double Max(List<double> values)
        {
            double m = double.NaN;
            foreach (double v in values) m = double.IsNaN(m) ? v : Math.Max(m, v);
            return m;
        }

        private void Say(string message)
        {
            LogLine("Probe: S0: " + message);
        }
    }
}
