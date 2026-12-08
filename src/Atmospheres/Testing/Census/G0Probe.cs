using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // The G0 probe (series K-G0; .local/work/g0/G0-PLAN.md, P9-v4 3.1 T1 and 3.2): the census of the game the new cloud system is built
    // into, and the measured base it is budgeted against, in ONE start (C rule 15): the scenes are switched inside the start (main menu,
    // Space Center, tracking station, Space Center again, flight with map view), and every census item and every base view runs in its own
    // guard, so that one failure costs that item alone. A second start ("noscatterer", Scatterer's folders moved away by the runner)
    // repeats everything for the cross-start spread of T1.
    //
    // Census items (G0-PLAN.md, numbering kept in the metric names G0.C01 to G0.C13): 1 cameras per scene; 2 readable depth; 3 Scatterer
    // 0.908's members and its passes after our composite point; 4 EVE Redux's members, object lists and what still draws after Clean; 5
    // colour space and the HDR of the target at the composite point; 6 the ambient state and the receivers' shaders; 7 the PQS height
    // query on unstarted bodies (main thread, workers, bit-exactness, cost, phase, cores); 8 the order of the frame generation and
    // raytracing masks; 9 the render thread; 10 the D3D12 bridge round trip; 11 the main-thread upload cost per MB; 12 ETW/PresentMon
    // rights; 13 KSP's time facts and its event order on scene switches.
    //
    // The measured base (G0Probe.Base.cs): per view the frame time, the main thread's time and the GPU time with our cloud features off
    // (cloudSource None, ownClouds 0; whatever EVE draws on its own stays and is recorded), A-B-A-B with a stand-in load (a fixed GPU dummy
    // pass of about 2 ms and a 1.0 ms main-thread loop, both timed directly), batch means of 10 s windows (raised to 20 or 40 s where the
    // GPU half-width needs it and the time allows).
    //
    // Nothing of Scatterer is written: its assembly is read by reflection only. EVE's Clean is called once, as the last step of the start
    // (census item 4), and EVE's Apply after it. Results: ATMORESULT lines (rows tests/series/rows/G0.json) and JSON dumps in DumpFolder,
    // which the runner collects. Anything not verified against the installed game is marked [VERIFY] where it is used.
    [AtmospheresModule(997)]
    internal sealed partial class G0Probe : SeriesProbe
    {
        internal const string Series = "K-G0";

        // The dumps, relative to the game folder; the series collects the folder into tests/data/census/dumps.
        internal const string DumpFolder = "GameData/ReDefinition/Atmospheres/PluginData/census";

        // The save the scenes are entered from (the recon's save, which the preflight checks).
        private const string SaveFolderName = "ReDefinitionProbe";

        // The launch pad, degrees (the scene probes' and the recon's).
        private const double PadLatitude = -0.0972, PadLongitude = -74.5577;

        // After this many seconds from the main menu's arrival (scenarioT0) a step that is not a scene switch is left out. Elapsed counts from
        // the registry's first tick (AtmospheresStartup is Startup.Instantly), so it holds the game's load time; the budget is measured from the
        // main menu instead (fix round 1, G0-PLAUSIBILITY F1).
        private const double StepBudgetSeconds = 14.5 * 60;

        // The hard end in Elapsed (from the first tick): under the runner's 20 minutes from the launch with its grace for the quit.
        private const double HardEndSeconds = 18.5 * 60;

        // No step starts later than this before the hard end, whatever the step budget says.
        private const double HardEndReserveSeconds = 60.0;

        // The seconds kept free for the tail after the last base view (map step, back to the ground, D3D12, physics warp, PQS in flight,
        // EVE Clean).
        private const double TailReserveSeconds = 150.0;

        // Elapsed when the main menu arrived; the step budget counts from here.
        private double scenarioT0 = double.NaN;

        private double ScenarioElapsed
        {
            get { return double.IsNaN(scenarioT0) ? 0.0 : Elapsed - scenarioT0; }
        }

        // Whether a step that is not a scene switch may still start.
        private bool BudgetSpent
        {
            get { return ScenarioElapsed > StepBudgetSeconds || Elapsed > HardEndSeconds - HardEndReserveSeconds; }
        }

        // The steps that ended with an error or were left out (fix round 1, F5).
        private readonly List<string> failedSteps = new List<string>();

        private string start = "full";
        private ReconHost host;
        private G0Sampler sampler;
        private G0EventLog events;
        private KspT09World world;
        private bool scattererPresent, evePresent;

        protected override string SeriesName
        {
            get { return Series; }
        }

        protected override double MaxSeconds
        {
            get { return HardEndSeconds; }
        }

        protected override IEnumerator<ProbeWait> Scenario()
        {
            start = StartId ?? "full";
            host = ReconHost.Get();
            world = new KspT09World();
            scattererPresent = AssemblyLoaded("Scatterer");
            evePresent = AssemblyLoaded("EVEManager");
            // The memory-isolation start (G0-RESULTS' open item): its own scenario (G0Probe.Memory.cs).
            return start == "memory" ? MemoryScenario() : CensusAndBaseScenario();
        }

        private IEnumerator<ProbeWait> CensusAndBaseScenario()
        {
            Say("start " + start + ", Scatterer " + (scattererPresent ? "present" : "absent") + ", EVE " + (evePresent ? "present" : "absent"));

            // --- the main menu ---------------------------------------------------------------------------------------------------------
            foreach (ProbeWait w in WaitFor(() => HighLogic.LoadedScene == GameScenes.MAINMENU, 450)) yield return w;
            if (!waited)
            {
                Fail("the main menu did not come up");
                yield break;
            }
            scenarioT0 = Elapsed;
            Emit("G0.scene.mainmenu.reached_after_s", scenarioT0);
            yield return ProbeWait.Seconds(10);
            Run("Env", ReportEnvironment);
            Run("C13.events", () =>
            {
                events = new G0EventLog();
                events.Subscribe();
                EmitText("G0.C13.events_subscribed", string.Join(",", events.Subscribed.ToArray()));
                EmitText("G0.C13.events_absent", string.Join(",", events.Absent.ToArray()));
            });
            Run("Base.switches", CloudsOffAndNoCap);
            sampler = G0Sampler.Get();
            yield return ProbeWait.Seconds(3);
            Run("C09", RenderThread);
            Run("C05.mainmenu", () => ColourSpace("mainmenu"));
            Run("C12", EtwRights);
            Run("C03.members", ScattererMembers);
            Run("C04.members", EveMembers);
            Run("C01.mainmenu", () => Cameras("mainmenu"));
            foreach (ProbeWait w in Guard("C07.mainmenu", PqsQueries("mainmenu", false))) yield return w;
            foreach (ProbeWait w in Guard("C11", Uploads())) yield return w;
            foreach (ProbeWait w in Guard("Base.calibrate", CalibrateDummy())) yield return w;

            // --- the Space Center --------------------------------------------------------------------------------------------------------
            foreach (ProbeWait w in Guard("scene.spacecenter", ToSpaceCenter())) yield return w;
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER)
            {
                EndScenario();
                Fail("the Space Center did not come up");
                yield break;
            }
            Run("Base.switches", CloudsOffAndNoCap);
            Run("C01.spacecenter", () => Cameras("spacecenter"));
            Run("C06.spacecenter", () => Ambient("spacecenter"));
            Run("C04.spacecenter", () => EveState("spacecenter"));
            Run("C13.game", GameFacts);
            foreach (ProbeWait w in Guard("Base.ksc", MeasureView("ksc"))) yield return w;
            // P1-v3 WP1's facts where the bodies and the Planetarium exist (sliced, <= 1 ms of game calls per frame).
            foreach (ProbeWait w in Guard("P1.facts", BodyFactsStep("spacecenter"))) yield return w;

            // --- the tracking station ----------------------------------------------------------------------------------------------------
            foreach (ProbeWait w in Guard("scene.trackingstation", ToScene(GameScenes.TRACKSTATION))) yield return w;
            if (HighLogic.LoadedScene == GameScenes.TRACKSTATION)
            {
                Run("Base.switches", CloudsOffAndNoCap);
                Run("C01.trackingstation", () => Cameras("trackingstation"));
                Run("C04.trackingstation", () => EveState("trackingstation"));
                foreach (ProbeWait w in Guard("Base.tracking", MeasureView("tracking"))) yield return w;
                foreach (ProbeWait w in Guard("C13.rails", WarpFacts("rails", new[] { 1.0, 1000.0, 100000.0 }, false))) yield return w;
            }
            else
            {
                StepError("scene.trackingstation", "the tracking station did not come up");
            }

            // --- the flight --------------------------------------------------------------------------------------------------------------
            foreach (ProbeWait w in Guard("scene.spacecenter2", ToScene(GameScenes.SPACECENTER))) yield return w;
            foreach (ProbeWait w in Guard("scene.flight", ToFlight())) yield return w;
            if (!FlightReady())
            {
                EndScenario();
                Fail("the flight did not start");
                yield break;
            }
            Run("Base.switches", CloudsOffAndNoCap);
            foreach (ProbeWait w in Guard("flight.vessels", OnlyOurPod())) yield return w;
            Run("flight.ground_spot", ChooseGroundSpot);
            foreach (ProbeWait w in Guard("place.flight_ground", Place("flight_ground", groundLat, groundLon, 12.0, true, 18.0, -10.0, 90.0))) yield return w;
            Run("C01.flight", () => Cameras("flight"));
            Run("C04.flight", () => EveState("flight"));
            Run("C03.flight", ScattererOrder);
            Run("C08.flight", MaskOrder);
            Run("C06.flight", () => Ambient("flight"));
            Run("C05.flight", () => ColourSpace("flight"));
            foreach (ProbeWait w in Guard("C02", DepthTaps())) yield return w;
            foreach (ProbeWait w in Guard("C05.taps", TargetTaps())) yield return w;
            foreach (ProbeWait w in Guard("Base.flight_ground", MeasureView("flight_ground"))) yield return w;

            foreach (ProbeWait w in Guard("place.flight_10km", Place("flight_10km", PadLatitude, PadLongitude, 10000.0, false, 60.0, 30.0, 90.0))) yield return w;
            foreach (ProbeWait w in Guard("Base.flight_10km", MeasureView("flight_10km"))) yield return w;

            double subLat, subLon;
            SubSolarPoint(out subLat, out subLon);
            foreach (ProbeWait w in Guard("place.orbit_day", Place("orbit_day", subLat, subLon, 100000.0, false, 60.0, 60.0, 0.0))) yield return w;
            foreach (ProbeWait w in Guard("Base.orbit_day", MeasureView("orbit_day"))) yield return w;

            // The terminator (G0-PLAN's view; needs only the sun's position): the pod at 10 km where the sun stands a few degrees over the
            // horizon, looking toward it. Only where the budget leaves room for it, the map view and the tail; before the map view since fix
            // round 3 (a start cut short loses the map view's second reading of the orbit picture rather than the terminator).
            foreach (ProbeWait w in Guard("terminator", TerminatorStep())) yield return w;

            foreach (ProbeWait w in Guard("map", MapViewStep())) yield return w;

            foreach (ProbeWait w in Guard("place.back_ground", Place("back_ground", groundLat, groundLon, 12.0, true, 18.0, -10.0, 90.0))) yield return w;
            // The D3D12 round trip after every base view (fix round 1, F2): a device removal there must not cost the base.
            foreach (ProbeWait w in Guard("C10", D3d12RoundTrip())) yield return w;
            foreach (ProbeWait w in Guard("C13.physics", WarpFacts("physics", new[] { 1.0, 4.0 }, true))) yield return w;
            foreach (ProbeWait w in Guard("C07.flight", PqsQueries("flight", true))) yield return w;
            // EVE's Clean goes last: it removes EVE's objects for the rest of the start.
            foreach (ProbeWait w in Guard("C04.clean", EveClean())) yield return w;
            EndScenario();
        }

        // The end of the scenario: the event order written, the hooks and the timer gone, the clock back at 1x.
        private void EndScenario()
        {
            Run("C13.events_dump", DumpEvents);
            Emit("G0.steps.errors", failedSteps.Count);
            EmitText("G0.steps.errors_list", string.Join(", ", failedSteps.ToArray()));
            try
            {
                if (events != null) events.Unsubscribe();
                if (TimeWarp.CurrentRateIndex != 0) TimeWarp.SetRate(0, true, false);
                world.StopHold();
            }
            catch (Exception e)
            {
                Say("the clean-up at the end failed (" + e.GetType().Name + " " + e.Message + ")");
            }
            G0Sampler.Release();
            Say("the scenario ended");
        }

        // --- scenes ---------------------------------------------------------------------------------------------------------------------

        private IEnumerable<ProbeWait> ToSpaceCenter()
        {
            bool template = File.Exists(Path.Combine(Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, "saves"), SaveFolderName), "probe.sfs"));
            Game game = GamePersistence.LoadGame(template ? "probe" : "persistent", SaveFolderName, true, false);
            if (game == null)
            {
                EmitText("G0.scene.spacecenter.error", "no save " + SaveFolderName);
                yield break;
            }
            HighLogic.SaveFolder = SaveFolderName;
            HighLogic.CurrentGame = game;
            foreach (ProbeWait w in ToScene(GameScenes.SPACECENTER)) yield return w;
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER) yield break;
            // The sun high over the pad, so that the flight and the orbit view are in daylight (the recon's search).
            foreach (ProbeWait w in NoonSearch()) yield return w;
        }

        // Loads a scene and waits until it stands and a few seconds more; the load time goes to a row.
        private IEnumerable<ProbeWait> ToScene(GameScenes scene)
        {
            if (HighLogic.LoadedScene == scene) yield break;
            double t0 = Time.realtimeSinceStartup;
            Say("to the scene " + scene);
            HighLogic.LoadScene(scene);
            foreach (ProbeWait w in WaitFor(() => HighLogic.LoadedScene == scene, 240)) yield return w;
            Emit("G0.scene." + scene.ToString().ToLowerInvariant() + ".load_s", Time.realtimeSinceStartup - t0);
            if (!waited)
            {
                EmitText("G0.scene." + scene.ToString().ToLowerInvariant() + ".error", "the scene did not come up within 240 s");
                yield break;
            }
            yield return ProbeWait.Seconds(8);
        }

        private IEnumerable<ProbeWait> NoonSearch()
        {
            CelestialBody home = FlightGlobals.GetHomeBody();
            CelestialBody sun = FlightGlobals.Bodies[0];
            for (int i = 0; i < 40; i++)
            {
                Vector3d up = (home.GetWorldSurfacePosition(PadLatitude, PadLongitude, 0.0) - home.position).normalized;
                Vector3d toSun = (sun.position - home.position).normalized;
                double elevation = Math.Asin(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(toSun, up)))) * 180.0 / Math.PI;
                if (elevation >= 55.0)
                {
                    Emit("G0.scene.sun_elevation_pad_deg", elevation);
                    yield break;
                }
                Planetarium.SetUniversalTime(Planetarium.GetUniversalTime() + 900.0);
                yield return ProbeWait.Frames(3);
            }
            EmitText("G0.scene.noon_error", "no sun above 55 degrees within a day of searching");
        }

        // A Mk1 pod (the recon's) in the air over the pad, then the flight scene.
        private IEnumerable<ProbeWait> ToFlight()
        {
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER)
            {
                EmitText("G0.scene.flight.error", "not in the Space Center (" + HighLogic.LoadedScene + ")");
                yield break;
            }
            // The noon again: the tracking station's warp step puts its clock back, this makes sure of the daylight anyway.
            foreach (ProbeWait w in NoonSearch()) yield return w;
            CelestialBody home = FlightGlobals.GetHomeBody();
            Game current = HighLogic.CurrentGame;
            current.flightState.universalTime = Planetarium.GetUniversalTime();
            // Every other vessel out of the flight state (fix round 3): the save's Kerbal X stood on the pad under the held pod, and its clamps
            // exploded and its debris was packed and deleted all through the flight_ground windows (6 772 Collision Enhancer lines in the
            // killed rerun of 12:22). The game in memory only; the runner puts the save file back.
            int removed = current.flightState.protoVessels.Count;
            current.flightState.protoVessels.Clear();
            Emit("G0.flight.vessels_removed_from_save", removed);
            int index = AtmoRecon.AddVessel(current, home, Vessel.Situations.FLYING, PadLatitude, PadLongitude, 1000.0);
            double t0 = Time.realtimeSinceStartup;
            FlightDriver.StartAndFocusVessel(current, index);
            foreach (ProbeWait w in WaitFor(FlightReady, 240)) yield return w;
            Emit("G0.scene.flight.load_s", Time.realtimeSinceStartup - t0);
            if (!waited) yield break;
            yield return ProbeWait.Seconds(3);
        }

        private bool FlightReady()
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT || !FlightGlobals.ready) return false;
            Vessel v = FlightGlobals.ActiveVessel;
            return v != null && v.vesselName == AtmoRecon.ReconVesselName && v.loaded && !v.packed && FlightCamera.fetch != null
                   && FlightCamera.fetch.mainCamera != null;
        }

        // The vessel at rest at a place and height (over the terrain where aboveTerrain), held; the flight camera free, at a distance, a
        // pitch and a heading (degrees; KSP's camPitch, positive above the vessel looking down). The pose goes to the dump of the view.
        private IEnumerable<ProbeWait> Place(string view, double lat, double lon, double height, bool aboveTerrain, double distance, double pitchDeg,
                                             double headingDeg)
        {
            if (!FlightReady())
            {
                EmitText("G0.place." + view + ".error", "no flight");
                yield break;
            }
            if (MapViewOpen()) global::MapView.ExitMapView();
            double altitude = aboveTerrain ? Math.Max(0.0, world.TerrainAltitude(lat, lon)) + height : height;
            world.PlaceVessel(lat, lon, altitude);
            world.StartHold();
            foreach (ProbeWait w in WaitFor(() => world.HoldReached, 30)) yield return w;
            Emit("G0.place." + view + ".hold_reached", world.HoldReached);
            world.UseFreeCamera();
            world.SetCameraDistance(distance);
            world.CameraPitch = (float)(pitchDeg * Math.PI / 180.0);
            world.CameraHeading = (float)(headingDeg * Math.PI / 180.0);
            yield return ProbeWait.Seconds(4);
            T09Pose p = world.ReadPose();
            EmitText("G0.place." + view + ".pose", "vessel " + Num(p.VesselAsl) + " m ASL (" + Num(p.VesselAgl) + " AGL), camera " + Num(p.CameraAsl) + " m ASL ("
                     + Num(p.CameraAgl) + " AGL), view azimuth " + Num(p.AzimuthDeg) + ", elevation " + Num(p.ElevationDeg) + ", camera " + Num(p.CameraToVesselM) + " m from the vessel");
            Emit("G0.place." + view + ".sun_elevation_deg", world.SunElevationDeg());
        }

        // Every vessel but our pod destroyed and gone (fix round 3): the flight state was emptied before the flight started; anything the
        // scene still holds (a vessel KSP spawned, debris) dies here, and the step waits until the pod is the only vessel.
        private IEnumerable<ProbeWait> OnlyOurPod()
        {
            Vessel pod = FlightGlobals.ActiveVessel;
            int killed = 0;
            foreach (Vessel v in FlightGlobals.Vessels.ToArray())
            {
                if (v == null || v == pod) continue;
                v.Die();
                killed++;
            }
            Emit("G0.flight.vessels_killed", killed);
            foreach (ProbeWait w in WaitFor(() => FlightGlobals.Vessels.Count == 1 && FlightGlobals.Vessels[0] == pod, 20)) yield return w;
            Emit("G0.flight.vessels_after_cleanup", FlightGlobals.Vessels.Count);
            Emit("G0.flight.only_our_pod", waited);
        }

        // The vessels loaded in the flight scene now (the base wants our pod alone); -1 outside the flight.
        private static int LoadedVessels()
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT || FlightGlobals.Vessels == null) return -1;
            int n = 0;
            foreach (Vessel v in FlightGlobals.Vessels)
            {
                if (v != null && v.loaded) n++;
            }
            return n;
        }

        // The ground views' spot (fix round 3): open grass about 1.5 km from the pad, not on or over it. The first of eight bearings (south
        // first, clockwise) whose point is land 5 m or more above the sea and flat (the four points 100 m around it within 10 m); the pad
        // itself only where none qualifies (row says so). [VERIFY] "flat land" is no proof of grass without buildings; the point is 1.5 km
        // from the pad, outside KSC's building ring around the pad.
        private double groundLat = PadLatitude, groundLon = PadLongitude;

        private void ChooseGroundSpot()
        {
            CelestialBody body = FlightGlobals.ActiveVessel.mainBody;
            const double distance = 1500.0;
            double radius = body.Radius;
            foreach (double bearingDeg in new[] { 180.0, 225.0, 270.0, 315.0, 0.0, 45.0, 90.0, 135.0 })
            {
                double b = bearingDeg * Math.PI / 180.0;
                double lat = PadLatitude + distance * Math.Cos(b) / radius * 180.0 / Math.PI;
                double lon = PadLongitude + distance * Math.Sin(b) / (radius * Math.Cos(lat * Math.PI / 180.0)) * 180.0 / Math.PI;
                double h = world.TerrainAltitude(lat, lon);
                if (h < 5.0) continue;
                double step = 100.0 / radius * 180.0 / Math.PI;
                bool flat = true;
                foreach (double[] d in new[] { new[] { step, 0.0 }, new[] { -step, 0.0 }, new[] { 0.0, step }, new[] { 0.0, -step } })
                {
                    if (Math.Abs(world.TerrainAltitude(lat + d[0], lon + d[1]) - h) > 10.0) flat = false;
                }
                if (!flat) continue;
                groundLat = lat;
                groundLon = lon;
                EmitText("G0.flight.ground_spot", Num(lat) + "," + Num(lon) + " (bearing " + Num(bearingDeg) + " deg, 1500 m from the pad, terrain " + Num(h) + " m)");
                return;
            }
            EmitText("G0.flight.ground_spot", "no flat land within the bearings: the pad is used");
        }

        // The point of the home body under the sun now.
        private static void SubSolarPoint(out double lat, out double lon)
        {
            lat = PadLatitude;
            lon = PadLongitude;
            try
            {
                CelestialBody home = FlightGlobals.GetHomeBody();
                Vector3d toSun = (FlightGlobals.Bodies[0].position - home.position).normalized;
                Vector3d point = home.position + toSun * home.Radius;
                lat = home.GetLatitude(point);
                lon = home.GetLongitude(point);
            }
            catch (Exception)
            {
                // The pad stands in.
            }
        }

        private static bool MapViewOpen()
        {
            try
            {
                return HighLogic.LoadedSceneIsFlight && global::MapView.MapIsEnabled;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The map view of the flight: its cameras and its base, then back.
        private IEnumerable<ProbeWait> MapViewStep()
        {
            if (!FlightReady()) yield break;
            global::MapView.EnterMapView();
            foreach (ProbeWait w in WaitFor(() => global::MapView.MapIsEnabled, 10)) yield return w;
            yield return ProbeWait.Seconds(3);
            Emit("G0.scene.map.entered", global::MapView.MapIsEnabled);
            Run("C01.map", () => Cameras("map"));
            Run("C04.map", () => EveState("map"));
            foreach (ProbeWait w in MeasureView("map")) yield return w;
            global::MapView.ExitMapView();
            yield return ProbeWait.Seconds(2);
        }

        // The terminator view: the pod at 10 km on the equator 87.5 degrees east of the sub-solar point (the sun about 2.5 degrees over the
        // geometric horizon there; the row says what it was), camera looking west toward the sun. Left out with a row where the step budget
        // cannot hold one more view (10 s windows) and the tail.
        private IEnumerable<ProbeWait> TerminatorStep()
        {
            // This view, the map view after it, and the tail.
            double needed = 15.0 + MinimumViewSeconds + (MinimumViewSeconds + 15.0) + TailReserveSeconds;
            if (ScenarioElapsed + needed > StepBudgetSeconds)
            {
                EmitText("G0.base.terminator.skipped", "no room: " + Num(ScenarioElapsed) + " s since the main menu, " + Num(needed) + " s needed, budget "
                         + Num(StepBudgetSeconds) + " s");
                yield break;
            }
            double subLat, subLon;
            SubSolarPoint(out subLat, out subLon);
            double lon = subLon + 87.5;
            if (lon > 180.0) lon -= 360.0;
            foreach (ProbeWait w in Place("terminator", 0.0, lon, 10000.0, false, 60.0, 5.0, 270.0)) yield return w;
            foreach (ProbeWait w in MeasureView("terminator")) yield return w;
        }

        // --- the switches of the base ---------------------------------------------------------------------------------------------------

        // Our cloud features off (the base of P9-v4 2.1: the game with Scatterer and the main mod, our clouds off), no vertical sync and
        // no frame cap (a synced frame measures the refresh, not the work). KSP may set the cap again on a scene load, so this runs in every
        // scene. [VERIFY] cloudSource None leaves EVE's own layers drawing where EVE is installed ("No clouds from us"): the EVE object
        // counts are written per view.
        private void CloudsOffAndNoCap()
        {
            SetSetting(AtmospheresSettings.Keys.CloudSource, (double)(int)CloudSourceKind.None);
            SetSetting(AtmospheresSettings.Keys.OwnClouds, 0.0);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            string scene = HighLogic.LoadedScene.ToString().ToLowerInvariant();
            EmitText("G0.base.switches." + scene, "cloudSource " + AtmospheresSettings.CloudSource + ", ownClouds " + AtmospheresSettings.OwnClouds
                     + ", vSyncCount " + QualitySettings.vSyncCount + ", targetFrameRate " + Application.targetFrameRate + ", gates " + CloudGates.Describe(AtmospheresSettings.Number));
        }

        // --- the frame of a step ----------------------------------------------------------------------------------------------------------

        // Runs a step that needs no frames; an exception ends that step with its error row.
        private void Run(string id, Action body)
        {
            if (!id.StartsWith("Base.switches", StringComparison.Ordinal) && !id.StartsWith("C13.events", StringComparison.Ordinal) && BudgetSpent)
            {
                StepError(id, "left out: the start ran out of time");
                return;
            }
            MemoryMark(id, "before");
            try
            {
                body();
            }
            catch (Exception e)
            {
                Say(id + " stopped by " + e.GetType().Name + ": " + e.Message);
                StepError(id, e.GetType().Name + ": " + e.Message);
            }
            MemoryMark(id, "after");
        }

        // The memory before and after a step (fix round 3): process working set and private bytes, Unity's allocated and reserved memory,
        // the managed heap, so that the growth of a start can be put on its steps. Not for the switches' re-application, which runs often.
        private void MemoryMark(string id, string when)
        {
            if (id.StartsWith("Base.switches", StringComparison.Ordinal)) return;
            G0Memory.Reading m = G0Memory.Read();
            string p = "G0.mem." + id + "." + when + ".";
            Emit(p + "working_set_mb", m.WorkingSetMb);
            Emit(p + "private_mb", m.PrivateMb);
            Emit(p + "unity_allocated_mb", m.UnityAllocatedMb);
            Emit(p + "unity_reserved_mb", m.UnityReservedMb);
            Emit(p + "mono_used_mb", m.MonoUsedMb);
        }

        // A step's error row, and the step on the list G0.steps.errors_list.
        private void StepError(string id, string text)
        {
            EmitText("G0." + id + ".error", text);
            failedSteps.Add(id);
        }

        // Runs a sub-scenario so that an exception ends only that step (the iterator is walked by hand: a yield cannot stand inside a try
        // with a catch). A step other than a scene switch is left out once the step budget is spent.
        private IEnumerable<ProbeWait> Guard(string id, IEnumerable<ProbeWait> body)
        {
            if (!id.StartsWith("scene.", StringComparison.Ordinal) && BudgetSpent)
            {
                Say(id + " left out: " + Num(ScenarioElapsed) + " s since the main menu, " + Num(Elapsed) + " s since the first tick");
                StepError(id, "left out: the start ran out of time");
                yield break;
            }
            MemoryMark(id, "before");
            IEnumerator<ProbeWait> e = body.GetEnumerator();
            Say(id + " begins");
            double t0 = Elapsed;
            bool stopped = false;
            while (true)
            {
                bool more;
                try
                {
                    more = e.MoveNext();
                }
                catch (Exception ex)
                {
                    Say(id + " stopped by " + ex.GetType().Name + ": " + ex.Message);
                    StepError(id, ex.GetType().Name + ": " + ex.Message);
                    more = false;
                    stopped = true;
                }
                if (!more) break;
                yield return e.Current;
            }
            // The step's own finally blocks (resources it holds) run here where it ended early.
            try
            {
                e.Dispose();
            }
            catch (Exception ex)
            {
                Say(id + ": its clean-up threw " + ex.GetType().Name + ": " + ex.Message);
            }
            CleanUp();
            MemoryMark(id, "after");
            Emit("G0.steps." + id + ".s", Elapsed - t0);
            if (!stopped) Say(id + " ended after " + Num(Elapsed - t0) + " s");
        }

        // What a step may leave behind: the stand-in load on, a warp, our command buffers on cameras (the taps clean up themselves; this is
        // the guard for an exception inside them).
        private void CleanUp()
        {
            try
            {
                if (sampler != null)
                {
                    sampler.DummyOn = false;
                    sampler.CpuLoadOn = false;
                }
                RemoveTaps();
                StopEveGuard();
                if (TimeWarp.fetch != null && TimeWarp.CurrentRateIndex != 0) TimeWarp.SetRate(0, true, false);
            }
            catch (Exception e)
            {
                Say("the clean-up failed (" + e.GetType().Name + " " + e.Message + ")");
            }
        }

        // --- small helpers ----------------------------------------------------------------------------------------------------------------

        private bool waited;

        // Waits for a condition for up to that many real seconds; waited says whether it came true.
        private IEnumerable<ProbeWait> WaitFor(Func<bool> condition, double seconds)
        {
            double end = Time.realtimeSinceStartup + seconds;
            waited = false;
            while (Time.realtimeSinceStartup < end)
            {
                bool ok;
                try
                {
                    ok = condition();
                }
                catch (Exception)
                {
                    ok = false;
                }
                if (ok)
                {
                    waited = true;
                    yield break;
                }
                yield return ProbeWait.Frames(1);
            }
            try
            {
                waited = condition();
            }
            catch (Exception)
            {
                waited = false;
            }
        }

        private void Say(string message)
        {
            LogLine("Probe: G0: " + message);
        }

        private string DumpPath(string name)
        {
            return Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, DumpFolder.Replace('/', Path.DirectorySeparatorChar)), start + "-" + name);
        }

        private void Save(ReconJson json, string name)
        {
            try
            {
                json.Save(DumpPath(name));
            }
            catch (Exception e)
            {
                Say("the dump " + name + " could not be written (" + e.GetType().Name + " " + e.Message + ")");
            }
        }

        private static bool AssemblyLoaded(string name)
        {
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // The loaded assemblies of those names, in any case: the installed Scatterer's assembly is named "scatterer" (K-G0 full, 12-04: the
        // case-sensitive match found none and item 3's member rows stayed empty).
        private static List<System.Reflection.Assembly> Assemblies(params string[] names)
        {
            var list = new List<System.Reflection.Assembly>();
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = a.GetName().Name;
                foreach (string wanted in names)
                {
                    if (!string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(a);
                    break;
                }
            }
            return list;
        }

        // A metric name part: letters, digits and the separators the rows allow.
        internal static string Key(string text)
        {
            if (string.IsNullOrEmpty(text)) return "_";
            var sb = new System.Text.StringBuilder(text.Length);
            foreach (char c in text)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            }
            return sb.ToString();
        }

        private static string Num(double v)
        {
            return double.IsNaN(v) ? "NaN" : v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        // The mods and the machine, to a dump and rows.
        private void ReportEnvironment()
        {
            string[] mods = { "EVEManager", "Atmosphere", "Scatterer", "Deferred", "TUFX", "ParallaxContinued", "ModularFlightIntegrator", "KSPCommunityFixes", "0Harmony",
                              "ReDefinition", "ReDefinition.Atmospheres", "ReDefinition.Atmospheres.Probes" };
            var json = new ReconJson().BeginObject();
            json.Text("start", start).Text("unity", Application.unityVersion).Text("ksp", Versioning.GetVersionString());
            json.Text("gpu", SystemInfo.graphicsDeviceName).Text("graphicsApi", SystemInfo.graphicsDeviceType.ToString()).Text("graphicsVersion", SystemInfo.graphicsDeviceVersion);
            json.Number("vramMb", SystemInfo.graphicsMemorySize).Text("cpu", SystemInfo.processorType).Number("cores", SystemInfo.processorCount).Number("ramMb", SystemInfo.systemMemorySize);
            json.Number("screenWidth", Screen.width).Number("screenHeight", Screen.height).Flag("fullScreen", Screen.fullScreen).Number("qualityLevel", QualitySettings.GetQualityLevel());
            json.BeginObject("mods");
            foreach (string mod in mods)
            {
                bool present = AssemblyLoaded(mod);
                json.Flag(mod, present);
                Emit("G0.env.mod." + Key(mod), present);
            }
            json.EndObject().BeginArray("assemblies");
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = a.GetName().Name;
                if (n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Unity", StringComparison.Ordinal) || n.StartsWith("mscorlib", StringComparison.Ordinal)) continue;
                json.Text(null, n + " " + a.GetName().Version);
            }
            json.EndArray().BeginArray("commandLine");
            foreach (string arg in Environment.GetCommandLineArgs()) json.Text(null, arg);
            json.EndArray().EndObject();
            Save(json, "env.json");
            EmitText("G0.env.unity", Application.unityVersion);
            EmitText("G0.env.gpu", SystemInfo.graphicsDeviceName + " / " + SystemInfo.graphicsDeviceVersion);
            EmitText("G0.env.screen", Screen.width + "x" + Screen.height + (Screen.fullScreen ? " full screen" : " windowed"));
        }
    }
}
