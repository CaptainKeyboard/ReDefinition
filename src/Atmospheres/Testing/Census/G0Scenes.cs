using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // G0Probe's scene switching, held pod and placement, shared with S0 P08's S0Probe (S0-PLAN P08 "Reuse: G0Probe scene switching, held pod,
    // placement"): moved here from G0Probe.cs unchanged in what they do and in the rows they write (the prefix "G0." gives G0's metric names
    // as before; S0Probe writes "S0."). The probe hands in its row writers and its log line; Waited says whether the last WaitFor came true.
    internal sealed class G0Scenes
    {
        // The save the scenes are entered from (the recon's save, which the preflight checks).
        internal const string SaveFolderName = "ReDefinitionProbe";

        // The launch pad, degrees (the scene probes' and the recon's).
        internal const double PadLatitude = -0.0972, PadLongitude = -74.5577;

        private readonly string prefix;
        private readonly KspT09World world;
        private readonly Action<string, double> emit;
        private readonly Action<string, bool> emitFlag;
        private readonly Action<string, string> emitText;
        private readonly Action<string> say;

        internal G0Scenes(string prefix, KspT09World world, Action<string, double> emit, Action<string, bool> emitFlag, Action<string, string> emitText,
                          Action<string> say)
        {
            this.prefix = prefix;
            this.world = world;
            this.emit = emit;
            this.emitFlag = emitFlag;
            this.emitText = emitText;
            this.say = say;
        }

        // GF-PKG-3 item 2: told true when a placement starts and false when it ends (S0Probe marks the frames as its own work for the field
        // host's apply records and swap hold); null: nothing
        internal Action<bool> Working;
        // GF-PKG-4 item 2: frames between Working(true) and the placement's first action (S0Probe: S0ApplyLog.ProbeLeadFrames)
        internal int WorkingLeadFrames;

        internal KspT09World World
        {
            get { return world; }
        }

        // Whether the condition of the last WaitFor came true.
        internal bool Waited { get; private set; }

        // The load of the probe save into the Space Center, then the sun over (lat, lon) at minElevationDeg or more.
        internal IEnumerable<ProbeWait> ToSpaceCenter(double lat = PadLatitude, double lon = PadLongitude, double minElevationDeg = 55.0)
        {
            bool template = File.Exists(Path.Combine(Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, "saves"), SaveFolderName), "probe.sfs"));
            Game game = GamePersistence.LoadGame(template ? "probe" : "persistent", SaveFolderName, true, false);
            if (game == null)
            {
                emitText(prefix + "scene.spacecenter.error", "no save " + SaveFolderName);
                yield break;
            }
            HighLogic.SaveFolder = SaveFolderName;
            HighLogic.CurrentGame = game;
            foreach (ProbeWait w in ToScene(GameScenes.SPACECENTER)) yield return w;
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER) yield break;
            // The sun high over the place, so that the flight and the orbit view are in daylight (the recon's search).
            foreach (ProbeWait w in NoonSearch(lat, lon, minElevationDeg)) yield return w;
        }

        // Loads a scene and waits until it stands and a few seconds more; the load time goes to a row.
        internal IEnumerable<ProbeWait> ToScene(GameScenes scene)
        {
            if (HighLogic.LoadedScene == scene) yield break;
            double t0 = Time.realtimeSinceStartup;
            say("to the scene " + scene);
            HighLogic.LoadScene(scene);
            foreach (ProbeWait w in WaitFor(() => HighLogic.LoadedScene == scene, 240)) yield return w;
            emit(prefix + "scene." + scene.ToString().ToLowerInvariant() + ".load_s", Time.realtimeSinceStartup - t0);
            if (!Waited)
            {
                emitText(prefix + "scene." + scene.ToString().ToLowerInvariant() + ".error", "the scene did not come up within 240 s");
                yield break;
            }
            yield return ProbeWait.Seconds(8);
        }

        // The clock forward in 900 s steps until the sun stands minElevationDeg or more over (lat, lon) (at most 40 steps).
        internal IEnumerable<ProbeWait> NoonSearch(double lat = PadLatitude, double lon = PadLongitude, double minElevationDeg = 55.0)
        {
            CelestialBody home = FlightGlobals.GetHomeBody();
            CelestialBody sun = FlightGlobals.Bodies[0];
            for (int i = 0; i < 40; i++)
            {
                double elevation = SunElevationDeg(home, sun, lat, lon);
                if (elevation >= minElevationDeg)
                {
                    emit(prefix + "scene.sun_elevation_pad_deg", elevation);
                    yield break;
                }
                Planetarium.SetUniversalTime(Planetarium.GetUniversalTime() + 900.0);
                yield return ProbeWait.Frames(3);
            }
            emitText(prefix + "scene.noon_error", "no sun above " + minElevationDeg.ToString("0", CultureInfo.InvariantCulture) + " degrees within a day of searching");
        }

        internal static double SunElevationDeg(CelestialBody home, CelestialBody sun, double lat, double lon)
        {
            Vector3d up = (home.GetWorldSurfacePosition(lat, lon, 0.0) - home.position).normalized;
            Vector3d toSun = (sun.position - home.position).normalized;
            return Math.Asin(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(toSun, up)))) * 180.0 / Math.PI;
        }

        // A Mk1 pod (the recon's) in the air over the pad, then the flight scene.
        internal IEnumerable<ProbeWait> ToFlight(double lat = PadLatitude, double lon = PadLongitude, double minElevationDeg = 55.0)
        {
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER)
            {
                emitText(prefix + "scene.flight.error", "not in the Space Center (" + HighLogic.LoadedScene + ")");
                yield break;
            }
            // The noon again: the tracking station's warp step puts its clock back, this makes sure of the daylight anyway.
            foreach (ProbeWait w in NoonSearch(lat, lon, minElevationDeg)) yield return w;
            CelestialBody home = FlightGlobals.GetHomeBody();
            Game current = HighLogic.CurrentGame;
            current.flightState.universalTime = Planetarium.GetUniversalTime();
            // Every other vessel out of the flight state (fix round 3): the save's Kerbal X stood on the pad under the held pod, and its clamps
            // exploded and its debris was packed and deleted all through the flight_ground windows (6 772 Collision Enhancer lines in the
            // killed rerun of 12:22). The game in memory only; the runner puts the save file back.
            int removed = current.flightState.protoVessels.Count;
            current.flightState.protoVessels.Clear();
            emit(prefix + "flight.vessels_removed_from_save", removed);
            int index = AtmoRecon.AddVessel(current, home, Vessel.Situations.FLYING, PadLatitude, PadLongitude, 1000.0);
            double t0 = Time.realtimeSinceStartup;
            FlightDriver.StartAndFocusVessel(current, index);
            foreach (ProbeWait w in WaitFor(FlightReady, 240)) yield return w;
            emit(prefix + "scene.flight.load_s", Time.realtimeSinceStartup - t0);
            if (!Waited) yield break;
            yield return ProbeWait.Seconds(3);
        }

        internal bool FlightReady()
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT || !FlightGlobals.ready) return false;
            Vessel v = FlightGlobals.ActiveVessel;
            return v != null && v.vesselName == AtmoRecon.ReconVesselName && v.loaded && !v.packed && FlightCamera.fetch != null
                   && FlightCamera.fetch.mainCamera != null;
        }

        // The vessel at rest at a place and height (over the terrain where aboveTerrain), held; the flight camera free, at a distance, a
        // pitch and a heading (degrees; KSP's camPitch, positive above the vessel looking down). The pose goes to the dump of the view.
        internal IEnumerable<ProbeWait> Place(string view, double lat, double lon, double height, bool aboveTerrain, double distance, double pitchDeg,
                                              double headingDeg)
        {
            if (!FlightReady())
            {
                emitText(prefix + "place." + view + ".error", "no flight");
                yield break;
            }
            Action<bool> working = Working;
            if (working != null) working(true);
            try
            {
                // GF-PKG-4 item 2: the mark's lead before the first action (WorkingLeadFrames; 0 without a mark)
                if (working != null && WorkingLeadFrames > 0) yield return ProbeWait.Frames(WorkingLeadFrames);
                if (MapViewOpen()) global::MapView.ExitMapView();
                double altitude = aboveTerrain ? Math.Max(0.0, world.TerrainAltitude(lat, lon)) + height : height;
                world.PlaceVessel(lat, lon, altitude);
                world.StartHold();
                foreach (ProbeWait w in WaitFor(() => world.HoldReached, 30)) yield return w;
                emitFlag(prefix + "place." + view + ".hold_reached", world.HoldReached);
                world.UseFreeCamera();
                world.SetCameraDistance(distance);
                world.CameraPitch = (float)(pitchDeg * Math.PI / 180.0);
                world.CameraHeading = (float)(headingDeg * Math.PI / 180.0);
                yield return ProbeWait.Seconds(4);
            }
            finally
            {
                if (working != null) working(false);
            }
            T09Pose p = world.ReadPose();
            emitText(prefix + "place." + view + ".pose", "vessel " + Num(p.VesselAsl) + " m ASL (" + Num(p.VesselAgl) + " AGL), camera " + Num(p.CameraAsl) + " m ASL ("
                     + Num(p.CameraAgl) + " AGL), view azimuth " + Num(p.AzimuthDeg) + ", elevation " + Num(p.ElevationDeg) + ", camera " + Num(p.CameraToVesselM) + " m from the vessel");
            emit(prefix + "place." + view + ".sun_elevation_deg", world.SunElevationDeg());
        }

        // Every vessel but our pod destroyed and gone (fix round 3): the flight state was emptied before the flight started; anything the
        // scene still holds (a vessel KSP spawned, debris) dies here, and the step waits until the pod is the only vessel.
        internal IEnumerable<ProbeWait> OnlyOurPod()
        {
            Vessel pod = FlightGlobals.ActiveVessel;
            int killed = 0;
            foreach (Vessel v in FlightGlobals.Vessels.ToArray())
            {
                if (v == null || v == pod) continue;
                v.Die();
                killed++;
            }
            emit(prefix + "flight.vessels_killed", killed);
            foreach (ProbeWait w in WaitFor(() => FlightGlobals.Vessels.Count == 1 && FlightGlobals.Vessels[0] == pod, 20)) yield return w;
            emit(prefix + "flight.vessels_after_cleanup", FlightGlobals.Vessels.Count);
            emitFlag(prefix + "flight.only_our_pod", Waited);
        }

        internal static bool MapViewOpen()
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

        // Waits for a condition for up to that many real seconds; Waited says whether it came true.
        internal IEnumerable<ProbeWait> WaitFor(Func<bool> condition, double seconds)
        {
            double end = Time.realtimeSinceStartup + seconds;
            Waited = false;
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
                    Waited = true;
                    yield break;
                }
                yield return ProbeWait.Frames(1);
            }
            try
            {
                Waited = condition();
            }
            catch (Exception)
            {
                Waited = false;
            }
        }

        private static string Num(double v)
        {
            return double.IsNaN(v) ? "NaN" : v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
