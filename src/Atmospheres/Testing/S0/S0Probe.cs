using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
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
                case S0CellKind.WarpPass: return WarpPass(p);
                case S0CellKind.MapView: return MapViewCell(cell, p);
                case S0CellKind.TrackingStation: return TrackingStationCell(p);
                case S0CellKind.BodyRebind: return BodyRebindCell(p);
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
            Row(p + "overcast_force", S0FieldHost.OvercastStatus ?? "");
            Emit(p + "field_i1_alpha", S0FieldHost.FieldI1Alpha);
            // D-GF-21 CLOUD PRESENCE: the field reads a baked weather chain at this pose (0: no weather, no clouds) and the chain's state;
            // with work.cloudy_per_px (the march's realised cloudy samples) the rows fail a cloudless run
            Emit(p + "chain_bound", S0FieldHost.ChainBound ? 1 : 0);
            Emit(p + "chain_bakes", S0FieldHost.ChainBakes);
            Row(p + "chain_status", S0FieldHost.ChainStatus ?? "");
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
        }

        private const double WorkTimeoutS = 10.0;

        // S0 P20: the host drawing at the view, the wait until the field reads the generator's I1 (bounded by S0Cells.FieldI1WaitSeconds),
        // then the input's rows: the status line (generator or stub fallback with its reason), the generator's counters, the reader's last
        // build (seconds, map means, texels below the flat shell), the 10-degree band rows (I1 total cover, the S0 cover by I1ColumnCover,
        // the map's Cu and Sc) and a picture at the view.
        private IEnumerable<ProbeWait> FieldI1Wait(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            double t0 = Elapsed;
            // GF2: its own bound (S0Cells.FieldI1FirstWaitSeconds; field.overcast keeps FieldI1WaitSeconds)
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.WeatherSource == WeatherStateSource.Generator, S0Cells.FieldI1FirstWaitSeconds - 15.0)) yield return w;
            Emit(p + "reached", scenes.Waited);
            Emit(p + "wait_s", Elapsed - t0);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Row(p + "generator_status", S0FieldHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", S0FieldHost.GeneratorKeyframesReady);
            Emit(p + "readbacks", S0FieldHost.FieldI1Readbacks);
            Emit(p + "builds", S0FieldHost.FieldI1Builds);
            Emit(p + "fallbacks", S0FieldHost.FieldI1Fallbacks);
            Emit(p + "alpha", S0FieldHost.FieldI1Alpha);
            Emit(p + "build_s", S0FieldHost.FieldI1BuildSeconds);
            Emit(p + "map_mean_cu", S0FieldHost.FieldI1MeanCu);
            Emit(p + "map_mean_sc", S0FieldHost.FieldI1MeanSc);
            Emit(p + "base_below_shell_texels", S0FieldHost.FieldI1BaseBelowShell);
            string[] bands = S0FieldHost.FieldI1Bands ?? new string[0];
            for (int i = 0; i < bands.Length; i++) Row(p + "band" + i.ToString(CultureInfo.InvariantCulture), bands[i]);
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in Picture(p, scenes.Waited ? "generator" : "stub_fallback")) yield return w;
        }

        // K20 FIXED-OVERCAST (DECISIONS D-INTEGRATION-1 (1)): the host's overcast force on (S0FieldHost.ForceOvercast), the wait until it is
        // applied and the field reads the forced I1 (the feed starts anew with the force, so a generator source after it is forced;
        // bounded as field.i1_wait), the force's rows (status, reachable, the cover reached at the centre, x, radius), the field input's
        // rows (map means, bands) and a picture. The force stays on for the overcast poses; host.off_check and the scenario's end remove it.
        private IEnumerable<ProbeWait> OvercastForce(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            double t0 = Elapsed;
            // GF1 (D-GF-1 F6): one force over every test place, solved once, never re-centred (StubPlace its centre)
            S0FieldHost.OvercastPlaces = S0Follow.ForcePlaces();
            S0FieldHost.ForceOvercast = true;
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.OvercastApplied && S0FieldHost.WeatherSource == WeatherStateSource.Generator,
                         S0Cells.FieldI1WaitSeconds - 15.0)) yield return w;
            bool reached = scenes.Waited;
            Emit(p + "reached", reached);
            Emit(p + "wait_s", Elapsed - t0);
            Row(p + "force_status", S0FieldHost.OvercastStatus ?? "");
            Emit(p + "force_applied", S0FieldHost.OvercastApplied);
            Emit(p + "force_reachable", S0FieldHost.OvercastReachable);
            Emit(p + "force_reached_cover", S0FieldHost.OvercastReachedCover);
            Emit(p + "force_x", S0FieldHost.OvercastX);
            Emit(p + "force_radius_m", S0FieldHost.OvercastRadiusM);
            // GF1 (CODE-CHECK fix 6): the force's solve and the wait against its bound
            Emit(p + "force_solve_s", S0FieldHost.OvercastSolveSeconds);
            Emit(p + "wait_bound_s", S0Cells.FieldI1WaitSeconds - 15.0);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Row(p + "generator_status", S0FieldHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", S0FieldHost.GeneratorKeyframesReady);
            Emit(p + "builds", S0FieldHost.FieldI1Builds);
            Emit(p + "map_mean_cu", S0FieldHost.FieldI1MeanCu);
            Emit(p + "map_mean_sc", S0FieldHost.FieldI1MeanSc);
            Emit(p + "base_below_shell_texels", S0FieldHost.FieldI1BaseBelowShell);
            string[] bands = S0FieldHost.FieldI1Bands ?? new string[0];
            for (int i = 0; i < bands.Length; i++) Row(p + "band" + i.ToString(CultureInfo.InvariantCulture), bands[i]);
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in Picture(p, reached ? "overcast" : "not_forced")) yield return w;
        }

        // S0 P20 M1 (FIELD-I1-CHECK M1; memory fps-48-always-ours): rows of the windows' frame-time tail (S0FrameTail: frame_p99_ms,
        // fps_1pct_low, frame_max_ms, frames) and of the frames that applied a field I1 build inside them (build_frames, build_frame_ms_max,
        // build_frame_ms_mean, build_after_frame_ms_max, build_frames_over_48: an applied frame or the frame after it longer than 1 000 / 48 ms).
        // D-FPS-3: the ordinary tail without the applied, after and staging frames (ordinary_frames, stage_frames, frame_p99_ordinary_ms),
        // the pose's apply bar max(1 000 / 48, ordinary p99) (apply_bar_ms), the applied frames over it on the windows' clock
        // (build_frames_over_bar), and the host's apply records inside the windows get this pose and its bar (S0ApplyLog.Attribute).
        private void FrameTail(string p, List<G0Window> windows)
        {
            var starts = new List<double[]>();
            var ms = new List<double[]>();
            var applies = new List<double>();
            var stages = new List<double>();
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
                S0FieldHost.ApplyTimesBetween(w.Start, w.End, applies);
                S0FieldHost.StageTimesBetween(w.Start, w.End, stages);
            }
            S0FrameTail t = S0FrameTail.Of(starts, ms, applies, stages);
            string cell = p.TrimEnd('.');
            int attributed = 0;
            foreach (G0Window w in windows) attributed += S0FieldHost.ApplyLog.Attribute(w.Start, w.End, cell, t.OrdinaryP99Ms);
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
            Row(p + "generator_status", S0FieldHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", S0FieldHost.GeneratorKeyframesReady);
            Emit(p + "generator_snapshots", S0FieldHost.GeneratorSnapshots);
            Emit(p + "generator_pack_overflows", S0FieldHost.GeneratorPackOverflows);
            Emit(p + "generator_dispatch_frames", S0FieldHost.GeneratorDispatches);
            // S0 P20: the field's I1 input over the probe's host time
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Emit(p + "field_i1_builds", S0FieldHost.FieldI1Builds);
            Emit(p + "field_i1_fallbacks", S0FieldHost.FieldI1Fallbacks);
            Emit(p + "field_i1_decode_errors", S0FieldHost.FieldI1DecodeErrors);
            Emit(p + "field_i1_build_errors", S0FieldHost.FieldI1BuildErrors);
            // S0 P20 M1: every frame that applied a field I1 build over the host's time (also outside the pose windows), read one frame later
            Emit(p + "field_i1_applies", S0FieldHost.FieldI1Applies);
            Emit(p + "field_i1_apply_frames_measured", S0FieldHost.FieldI1ApplyFramesMeasured);
            Emit(p + "field_i1_apply_frame_ms_max", S0FieldHost.FieldI1ApplyFrameMsMax);
            Emit(p + "field_i1_apply_frame_ms_mean", S0FieldHost.FieldI1ApplyFrameMsMean);
            Emit(p + "field_i1_after_apply_frame_ms_max", S0FieldHost.FieldI1AfterApplyFrameMsMax);
            Emit(p + "field_i1_apply_frames_over_48", S0FieldHost.FieldI1ApplyFramesOver48);
            // D-FPS-3: one record per apply (field_i1_apply.<n>.: cell = the pose whose windows hold it or "outside", time_s on the
            // Stopwatch clock, ut = the weather UT, ms and after_ms = the applied frame and the frame after it, bar_ms = max(1 000 / 48, the
            // pose's ordinary frame_p99_ms) or 1 000 / 48 outside every pose window, over = 1 when either frame is longer than the bar), and
            // the count over the bar (the merge bar), the applies outside every pose window, the records not judged (a frame not yet
            // measured) and those past the log's capacity
            S0ApplyLog log = S0FieldHost.ApplyLog;
            // D-FPS-9: the last applies' windows (less than 2 s before now) with the frames there are
            log.ResolveWindows(G0Sampler.NowSeconds(), true);
            for (int i = 0; i < log.Records.Count; i++)
            {
                S0ApplyLog.Record r = log.Records[i];
                string q = p + "field_i1_apply." + i.ToString(CultureInfo.InvariantCulture) + ".";
                Row(q + "cell", r.Cell);
                Emit(q + "time_s", r.TimeS);
                Emit(q + "ut", r.Ut);
                Emit(q + "frame", r.Frame);
                Emit(q + "before_ms", r.BeforeMs);
                Emit(q + "cpu_ms", r.CpuMs);
                Emit(q + "ms", r.Ms);
                Emit(q + "after_ms", r.AfterMs);
                Emit(q + "bar_ms", r.BarMs);
                // D-FPS-9: the bar's source (pose / window / floor) and the window's ordinary p99 and frames (+-2 s)
                Row(q + "bar_source", r.BarSource);
                Emit(q + "window_p99_ms", r.WindowP99Ms);
                Emit(q + "window_frames", r.WindowFrames);
                Emit(q + "over", r.Over);
                // GF-PKG-2 item 2: the record in the sidecar too (its frames' work), so an over-bar apply names what ran with it
                Row(q + "frames", "ms " + r.Ms.ToString("0.00", CultureInfo.InvariantCulture) + " [" + r.Flags.Trim() + "], after "
                                  + r.AfterMs.ToString("0.00", CultureInfo.InvariantCulture) + " [" + r.AfterFlags.Trim() + "], bar "
                                  + r.BarMs.ToString("0.00", CultureInfo.InvariantCulture) + " (" + r.BarSource + ")" + (r.Over ? ", OVER" : ""));
                ApplyCostRows(q, r.Frame);
            }
            Emit(p + "field_i1_apply_records", log.Records.Count);
            Emit(p + "field_i1_apply_frames_over_bar", log.OverBar);
            Emit(p + "field_i1_apply_outside_poses", log.OutsideCount);
            Emit(p + "field_i1_apply_records_unjudged", log.Unjudged);
            Emit(p + "field_i1_apply_records_dropped", log.Dropped);
            // APPLY HITCH: the staged apply (the staging frames before each applied frame)
            Emit(p + "field_i1_stage_frames_measured", S0FieldHost.FieldI1StageFramesMeasured);
            Emit(p + "field_i1_stage_frame_ms_max", S0FieldHost.FieldI1StageFrameMsMax);
            Emit(p + "field_i1_stage_frame_ms_mean", S0FieldHost.FieldI1StageFrameMsMean);
            Emit(p + "field_i1_stage_frames_over_48", S0FieldHost.FieldI1StageFramesOver48);
            Emit(p + "field_i1_stage_cpu_ms_max", S0FieldHost.FieldI1StageCpuMsMax);
            Emit(p + "field_i1_apply_cpu_ms_max", S0FieldHost.FieldI1ApplyCpuMsMax);
            Emit(p + "field_i1_one_frame_applies", S0FieldHost.FieldI1OneFrameApplies);
            Emit(p + "field_i1_map_flips", S0FieldHost.FieldI1MapFlips);
            Emit(p + "field_i1_probe_frames_excluded", S0FieldHost.ApplyLog.ProbeFramesExcluded);
            // GF-PKG-3 item 2: the frames a ready swap waited for a calm frame (after a game hitch) and for the test DLL's own work
            Emit(p + "field_i1_hitch_hold_frames", S0FieldHost.HitchHoldFrames);
            Emit(p + "field_i1_probe_hold_frames", S0FieldHost.ProbeHoldFrames);
            // GF-PKG-4 item 2: the frames a pending cube slice waited for its own calm frame (swap and after-swap frames, hitches, probe work)
            Emit(p + "field_coarse_upload_hold_frames", S0FieldHost.CoarseUploadHoldFrames);
            // GF5: the bound body and the rebinds of the start (a k20 stays on the home body: 0)
            Row(p + "bound_body", S0FieldHost.BoundBody ?? "");
            Emit(p + "body_rebinds", S0FieldHost.BodyRebinds);
            // K20 FIXED-OVERCAST: the request off, the host off releases the generator and its force
            S0FieldHost.ForceOvercast = false;
            S0HostSwitch.Set(false);
            yield return ProbeWait.Frames(5);
            Emit(p + "overcast_applied_after_off", S0FieldHost.OvercastApplied);
            Emit(p + "buffer_attached", S0FieldHost.BufferAttached);
            Emit(p + "passes", S0FieldHost.LastPasses != null ? S0FieldHost.LastPasses.Length : -1);
            Row(p + "host_status", S0FieldHost.Status ?? "");
            Row(p + "generator_status_after_off", S0FieldHost.GeneratorStatus ?? "");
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
        private void Preconditions(string scene)
        {
            SetSetting(AtmospheresSettings.Keys.CloudSource, (double)(int)CloudSourceKind.None);
            SetSetting(AtmospheresSettings.Keys.OwnClouds, 0.0);
            SetSetting(AtmospheresSettings.Keys.WeatherEffects, 0.0);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            string q = "S0.pre." + scene + ".";
            Row(q + "switches", "cloudSource " + AtmospheresSettings.CloudSource + ", ownClouds " + AtmospheresSettings.OwnClouds + ", weatherEffects "
                                 + AtmospheresSettings.Number(AtmospheresSettings.Keys.WeatherEffects) + ", vSyncCount " + QualitySettings.vSyncCount + ", targetFrameRate "
                                 + Application.targetFrameRate);
            Emit(q + "old_clouds_off", AtmospheresSettings.CloudSource == CloudSourceKind.None && !AtmospheresSettings.OwnClouds);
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
                json.EndObject().EndObject();
                json.Save(Path.Combine(Folder(), start + "-" + cell.Id + ".json"));
            }
            catch (Exception e)
            {
                Say("the sidecar of " + cell.Id + " could not be written (" + e.GetType().Name + " " + e.Message + ")");
            }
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
                S0FieldHost.ForceOvercast = false;
                S0HostSwitch.Set(false);
                FieldHostRenderer.SegmentMark = null;
                if (TimeWarp.fetch != null && TimeWarp.CurrentRateIndex != 0) TimeWarp.SetRate(0, true, false);
                world.StopHold();
            }
            catch (Exception e)
            {
                Say("the clean-up at the end failed (" + e.GetType().Name + " " + e.Message + ")");
            }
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

        // APPLY-COST-ANALYSIS (gf-pkg-6, ported from branch apply-cost): the frames around an apply (frame N = the swap's) from the
        // sampler's ring: per frame k in -3 .. ApplyCostTo "k:frame/main/gpu_span/p2p/fill/march/seg" (ms, "-" where the ring has none),
        // and as numbers the swap's and the after frame's main-thread and GPU span ms and the longest frame of the 8 before
        private const int ApplyCostFrom = -8, ApplyCostTo = 3;

        private void ApplyCostRows(string q, int frame)
        {
            if (sampler == null || frame <= 0) return;
            var b = new System.Text.StringBuilder();
            double max8 = double.NaN;
            for (int k = ApplyCostFrom; k <= ApplyCostTo; k++)
            {
                G0Sampler.FrameRow f = sampler.RowOf(frame + k);
                if (k < 0 && !double.IsNaN(f.FrameMs)) max8 = double.IsNaN(max8) ? f.FrameMs : Math.Max(max8, f.FrameMs);
                if (k < -3) continue;
                b.Append(k.ToString(CultureInfo.InvariantCulture)).Append(':').Append(Ms2(f.FrameMs)).Append('/').Append(Ms2(f.MainMs)).Append('/')
                    .Append(Ms2(f.GpuSpanMs)).Append('/').Append(Ms2(f.PresentToPresentMs)).Append('/').Append(Ms2(f.LightFillMs)).Append('/')
                    .Append(Ms2(f.MarchMs)).Append('/').Append(Ms2(f.SegSpanMs)).Append(' ');
            }
            Row(q + "around", b.ToString().Trim());
            G0Sampler.FrameRow n = sampler.RowOf(frame), a = sampler.RowOf(frame + 1);
            Emit(q + "main_ms", n.MainMs);
            Emit(q + "after_main_ms", a.MainMs);
            Emit(q + "gpu_ms", n.GpuSpanMs);
            Emit(q + "after_gpu_ms", a.GpuSpanMs);
            Emit(q + "before8_max_ms", max8);
        }

        private static string Ms2(double v)
        {
            return double.IsNaN(v) ? "-" : v.ToString("0.00", CultureInfo.InvariantCulture);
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
            }
            Summary(prefix + "seg.total", Pool(windows, w => w.SegmentSpanBatches()));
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
