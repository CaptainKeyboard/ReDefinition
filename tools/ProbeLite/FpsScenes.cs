using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ProbeLite
{
    // The fps scenario's flow (.local/work/s0/BASELINE-1080-PLAN.md sections 3 and 4): main menu (LiteMenu loads the probe save) -> Space
    // Centre (view ksc) -> Tracking Station (view tracking) -> flight of the pad vessel: pass x9 (TVC at the pack's own quality, two windows
    // per view, a picture each, then ksc_up again as drift control), pass off (EVE cleaned and kept clean, one window and a picture per view),
    // pass x12 (EVE applied again with temporalUpscaling x12, one window per view; only where it fits before the hard end). The game quits
    // when done (Lite.Finish).
    internal static class FpsFlow
    {
        internal static double ViewUt = double.NaN;
        internal static bool SpaceCentreDone, TrackingDone, FlightDone;

        // The checks every scene makes first: no ReDefinition assembly, the screen at the expected size, no vsync.
        internal static bool Checks(string scene)
        {
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name.StartsWith("ReDefinition", StringComparison.OrdinalIgnoreCase))
                {
                    Lite.Finish(false, "a ReDefinition assembly is loaded: " + a.GetName().Name);
                    return false;
                }
            }
            Camera cam = Fps.MainCamera();
            Lite.Say(scene + ": screen " + Screen.width + "x" + Screen.height + " fullscreen " + Screen.fullScreen + " (" + Screen.fullScreenMode + "), camera "
                     + (cam != null ? cam.name + " " + cam.pixelWidth + "x" + cam.pixelHeight : "none") + ", vSyncCount " + QualitySettings.vSyncCount
                     + ", targetFrameRate " + Application.targetFrameRate + ", quality level " + QualitySettings.GetQualityLevel() + ", TEXTURE_QUALITY "
                     + GameSettings.TEXTURE_QUALITY + ", TERRAIN_SHADER_QUALITY " + GameSettings.TERRAIN_SHADER_QUALITY + ", LIGHT_QUALITY " + GameSettings.LIGHT_QUALITY
                     + ", SHADOWS_QUALITY " + GameSettings.SHADOWS_QUALITY + ", ANTI_ALIASING " + GameSettings.ANTI_ALIASING);
            if (Screen.width != Lite.ExpectWidth || Screen.height != Lite.ExpectHeight || (cam != null && (cam.pixelWidth != Lite.ExpectWidth || cam.pixelHeight != Lite.ExpectHeight)))
            {
                Lite.Finish(false, scene + ": the screen is " + Screen.width + "x" + Screen.height + " (camera " + (cam != null ? cam.pixelWidth + "x" + cam.pixelHeight : "none")
                                   + "), not " + Lite.ExpectWidth + "x" + Lite.ExpectHeight);
                return false;
            }
            if (QualitySettings.vSyncCount != 0) Lite.Warn(scene + ": vSyncCount " + QualitySettings.vSyncCount + " (vsync caps the frame rate)");
            return true;
        }

        internal static void JumpToViewUt()
        {
            if (double.IsNaN(ViewUt)) return;
            Planetarium.SetUniversalTime(ViewUt);
        }

        internal static bool Fits(double seconds)
        {
            return Time.realtimeSinceStartup + seconds < Lite.HardEndS;
        }

        // A scene view (Space Centre, Tracking Station): the game's own camera, UI hidden, settle, two windows, a picture.
        internal static IEnumerable SceneView(string view)
        {
            JumpToViewUt();
            FpsWindows.CurrentView = null;
            for (int i = 0; i < 5; i++) yield return null;
            GameEvents.onHideUI.Fire();
            string windows = ModWindows.Hide();
            string tufx = TufxLite.Ensure();
            for (int i = 0; i < 5; i++) yield return null;
            FpsWindows.SunElevation = Fps.SunElevationAt(Fps.PadLat, Fps.PadLon);
            Lite.Say("view " + view + ": " + windows + "; TUFX " + tufx + "; cameras " + Fps.CameraList() + "; sun over the pad " + Lite.F(FpsWindows.SunElevation) + " deg; EVE clouds " + EveLite.CloudCount()
                     + "; " + Members.ModValues());
            foreach (object s in FpsWindows.SettleFrames()) yield return s;
            foreach (string w in new[] { "a", "b" })
                foreach (object s in FpsWindows.Window("x9", view, w, "")) yield return s;
            GameEvents.onHideUI.Fire();
            ModWindows.Hide();
            foreach (object s in FpsWindows.Picture("x9", view)) yield return s;
        }

        internal static int PadVesselIndex()
        {
            Game game = HighLogic.CurrentGame;
            return game != null ? game.flightState.protoVessels.FindIndex(v => v.situation == Vessel.Situations.PRELAUNCH) : -1;
        }
    }

    [KSPAddon(KSPAddon.Startup.SpaceCentre, false)]
    internal sealed class FpsSpaceCentre : MonoBehaviour
    {
        private void Start()
        {
            if (!Lite.IsFps || FpsFlow.SpaceCentreDone || Lite.Finished) return;
            FpsFlow.SpaceCentreDone = true;
            FpsSampler.Ensure();
            StartCoroutine(Lite.Safe(Run(), "fps space centre"));
        }

        private IEnumerator Run()
        {
            Lite.Say("space centre reached at " + Lite.F(Time.realtimeSinceStartup) + " s");
            for (int i = 0; i < 600 && FindObjectOfType<SpaceCenterCamera2>() == null; i++) yield return null;
            yield return new WaitForSecondsRealtime(3f);
            if (!FpsFlow.Checks("space centre")) yield break;
            if (!EveLite.Present)
            {
                Lite.Finish(false, "EVE is not loaded");
                yield break;
            }
            string text;
            FpsFlow.ViewUt = Fps.MorningUt(out text);
            Lite.Say("view UT: " + text + "; P " + Lite.F(Fps.PLat) + ", " + Lite.F(Fps.PLon));
            Lite.Ut = FpsFlow.ViewUt;
            FpsFlow.JumpToViewUt();
            for (int i = 0; i < 10; i++) yield return null;
            double el = Fps.SunElevationAt(Fps.PLat, Fps.PLon), az = Fps.SunAzimuthAt(Fps.PLat, Fps.PLon);
            Lite.Say("sun at P after the jump: elevation " + Lite.F(el) + " deg, azimuth " + Lite.F(az) + " deg; EVE clouds " + EveLite.CloudCount() + ", temporal " + EveLite.Temporal());
            if (Math.Abs(el - 60.0) > 1.5 || az > 180.0) Lite.Warn("the sun at P is not 60 deg in the east: elevation " + Lite.F(el) + ", azimuth " + Lite.F(az));
            if (EveLite.Temporal() != "x9") Lite.Warn("temporalUpscaling reads " + EveLite.Temporal() + ", not the pack's x9");
            foreach (object s in FpsFlow.SceneView("ksc")) yield return s;
            Lite.Say("to the tracking station");
            HighLogic.LoadScene(GameScenes.TRACKSTATION);
        }
    }

    [KSPAddon(KSPAddon.Startup.TrackingStation, false)]
    internal sealed class FpsTracking : MonoBehaviour
    {
        private void Start()
        {
            if (!Lite.IsFps || FpsFlow.TrackingDone || Lite.Finished || !FpsFlow.SpaceCentreDone) return;
            FpsFlow.TrackingDone = true;
            StartCoroutine(Lite.Safe(Run(), "fps tracking station"));
        }

        private IEnumerator Run()
        {
            Lite.Say("tracking station reached at " + Lite.F(Time.realtimeSinceStartup) + " s");
            yield return new WaitForSecondsRealtime(5f);
            if (!FpsFlow.Checks("tracking station")) yield break;
            foreach (object s in FpsFlow.SceneView("tracking")) yield return s;
            // One Mk1 pod 1 000 m over the pad, every other vessel out of the game in memory (Pod.cs; decided 2026-12-05).
            int removed;
            int index = Pod.Add(HighLogic.CurrentGame, Fps.Home(), Fps.PadLat, Fps.PadLon, 1000.0, out removed);
            Lite.Say("to the flight of the " + Pod.Name + " (" + removed + " vessel(s) of the save left out of the game in memory)");
            FlightDriver.StartAndFocusVessel(HighLogic.CurrentGame, index);
        }
    }

    [KSPAddon(KSPAddon.Startup.Flight, false)]
    internal sealed class FpsFlight : MonoBehaviour
    {
        private FpsView current;
        private int eveCleans;

        private void Start()
        {
            if (!Lite.IsFps || FpsFlow.FlightDone || Lite.Finished || !FpsFlow.TrackingDone) return;
            FpsFlow.FlightDone = true;
            StartCoroutine(Lite.Safe(Run(), "fps flight"));
        }

        private void Update()
        {
            if (Lite.IsFps) Hover.Tick();
        }

        private void FixedUpdate()
        {
            if (Lite.IsFps) Hover.FixedTick();
        }

        private void LateUpdate()
        {
            if (Lite.IsFps && current != null && !MapView.MapIsEnabled) Fps.ApplyCamera(current);
        }

        private void OnDestroy()
        {
            if (!Lite.IsFps) return;
            Hover.Stop();
            if (FpsSampler.Instance != null) FpsSampler.Instance.PerFrame = null;
        }

        private static bool Ready()
        {
            Vessel v = FlightGlobals.ActiveVessel;
            return FlightGlobals.ready && v != null && v.vesselName == Pod.Name && v.loaded && !v.packed && FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null;
        }

        private IEnumerator Run()
        {
            Lite.Say("flight scene reached at " + Lite.F(Time.realtimeSinceStartup) + " s");
            CheatOptions.NoCrashDamage = true;
            float begun = Time.realtimeSinceStartup;
            while (!Ready())
            {
                if (Time.realtimeSinceStartup - begun > 300f)
                {
                    Lite.Finish(false, "the flight was not ready within 300 s");
                    yield break;
                }
                yield return null;
            }
            // The pod is in the air: held at once where it stands (1 000 m over the pad) until the first view places it.
            Vessel pod = FlightGlobals.ActiveVessel;
            double la, lo, al;
            pod.mainBody.GetLatLonAlt(pod.GetWorldPos3D(), out la, out lo, out al);
            Hover.PlaceAt(la, lo, al);
            yield return new WaitForSecondsRealtime(3f);
            if (!FpsFlow.Checks("flight")) yield break;
            Lite.Say("vessels destroyed but the pad vessel: " + Fps.KillOthers());
            FpsFlow.JumpToViewUt();
            // The field of view while the game still updates its camera, then the game's update off (the views set the camera each LateUpdate).
            FlightCamera.fetch.SetFoV(60f);
            for (int i = 0; i < 30; i++) yield return null;
            FlightCamera.fetch.DeactivateUpdate();
            GameEvents.onHideUI.Fire();
            int cloudsX9 = EveLite.CloudCount();
            Lite.Say("EVE clouds " + cloudsX9 + ", renderers " + EveLite.RendererCount() + ", temporal " + EveLite.Temporal());
            if (cloudsX9 <= 0)
            {
                Lite.Finish(false, "EVE holds no cloud object in the flight: TVC does not draw");
                yield break;
            }
            double gLat, gLon, sLat, sLon;
            string spot;
            Fps.GroundSpot(out gLat, out gLon, out spot);
            Fps.SubSolarPoint(out sLat, out sLon);
            Lite.Say("ground spot " + spot + "; sub-solar point " + Lite.F(sLat) + ", " + Lite.F(sLon) + "; frame threshold " + Lite.F(Fps.Home().inverseRotThresholdAltitude)
                     + " m; " + Members.ModValues());
            List<FpsView> views = Fps.FlightViews(gLat, gLon, sLat, sLon);

            // Pass x9: the target.
            foreach (FpsView v in views)
            {
                if (Lite.Finished) yield break;
                if (!FpsFlow.Fits(60.0))
                {
                    FpsWindows.Skipped("x9", v.Name, "the hard end is near");
                    continue;
                }
                foreach (object s in View(v, "x9", new[] { "a", "b" }, true, true)) yield return s;
                if (TooBig()) yield break;
            }
            if (FpsFlow.Fits(45.0))
            {
                FpsView repeat = views[0];
                foreach (object s in View(repeat, "x9", new[] { "repeat" }, false, false)) yield return s;
            }
            else FpsWindows.Skipped("x9", "ksc_up", "repeat: the hard end is near");
            if (TooBig()) yield break;

            // Pass off: EVE cleaned and kept clean (EVE re-creates objects at scene loads and lazy per-body loads; G0's guard).
            Lite.Say("EVE Clean: " + EveLite.CleanAll());
            for (int i = 0; i < 10; i++) yield return null;
            eveCleans = 0;
            FpsSampler.Instance.PerFrame = () =>
            {
                if (EveLite.CloudCount() > 0)
                {
                    EveLite.CleanAll();
                    eveCleans++;
                }
            };
            Lite.Say("EVE clouds after Clean " + EveLite.CloudCount() + ", renderers " + EveLite.RendererCount());
            foreach (FpsView v in views)
            {
                if (Lite.Finished) yield break;
                if (!FpsFlow.Fits(35.0))
                {
                    FpsWindows.Skipped("off", v.Name, "the hard end is near");
                    continue;
                }
                foreach (object s in View(v, "off", new[] { "a" }, true, false)) yield return s;
                if (TooBig()) yield break;
            }
            FpsSampler.Instance.PerFrame = null;
            Lite.Say("EVE guard: " + eveCleans + " clean(s) during the pass off");

            // Pass x12: only where the whole pass fits.
            if (!FpsFlow.Fits(views.Count * 22.0 + 20.0))
            {
                FpsWindows.Skipped("x12", "all", "the pass does not fit before the hard end");
            }
            else
            {
                Lite.Say("EVE Apply: " + EveLite.ApplyAll());
                for (int i = 0; i < 60; i++) yield return null;
                Lite.Say("temporalUpscaling x12: " + EveLite.SetTemporal("x12"));
                for (int i = 0; i < 30; i++) yield return null;
                int clouds = EveLite.CloudCount();
                if (EveLite.Temporal() != "x12" || clouds != cloudsX9)
                {
                    FpsWindows.Skipped("x12", "all", "EVE did not come back as in pass x9 (clouds " + clouds + " vs " + cloudsX9 + ", temporal " + EveLite.Temporal() + ")");
                }
                else
                {
                    foreach (FpsView v in views)
                    {
                        if (Lite.Finished) yield break;
                        if (!FpsFlow.Fits(30.0))
                        {
                            FpsWindows.Skipped("x12", v.Name, "the hard end is near");
                            continue;
                        }
                        foreach (object s in View(v, "x12", new[] { "a" }, false, false)) yield return s;
                        if (TooBig()) yield break;
                    }
                }
            }
            current = null;
            Lite.Finish(true, "fps views done, warnings " + Lite.Warnings);
        }

        // The memory guards after each view: the working set over its limit, or the machine's available physical memory under 2 GB
        // (BASELINE-1080-PLAUSIBILITY C4: paging would corrupt the numbers before the working-set limit is reached).
        internal const double AvailEndGb = 2.0;

        private static bool TooBig()
        {
            double ws = Memory.WorkingSetGb(), avail = Memory.AvailableGb();
            if (ws > Lite.WsLimitGb || avail < AvailEndGb)
            {
                Lite.Finish(true, "memory: working set " + Lite.F(ws) + " GB (limit " + Lite.F(Lite.WsLimitGb) + "), available " + Lite.F(avail) + " GB (end under "
                                  + Lite.F(AvailEndGb) + "): the remaining views are left out, warnings " + Lite.Warnings);
                return true;
            }
            return false;
        }

        // One view: place, settle, windows, picture.
        private IEnumerable View(FpsView v, string pass, string[] windows, bool picture, bool logCameras)
        {
            FpsFlow.JumpToViewUt();
            if (v.Map)
            {
                foreach (object s in MapStep(v, pass, windows, picture)) yield return s;
                yield break;
            }
            if (MapView.MapIsEnabled)
            {
                // Left with the UI shown, as it was entered (KSPCommunityFixes patches the map view's UI); an exception is logged, not fatal.
                GameEvents.onShowUI.Fire();
                try
                {
                    MapView.ExitMapView();
                }
                catch (Exception e)
                {
                    Lite.Warn("map view: ExitMapView threw " + e.GetType().Name + ": " + e.Message);
                }
                for (int i = 0; i < 30; i++) yield return null;
                FlightCamera.fetch.DeactivateUpdate();
                GameEvents.onHideUI.Fire();
            }
            double lat, lon, alt;
            Fps.VesselSpot(v, out lat, out lon, out alt);
            Hover.PlaceAt(lat, lon, alt);
            current = v;
            FpsWindows.CurrentView = v;
            float placed = Time.realtimeSinceStartup;
            while (!Hover.Stable && Time.realtimeSinceStartup - placed < 25f) yield return null;
            string note = Hover.Stable ? "" : "hold not stable after 25 s";
            if (!Hover.Stable) Lite.Warn(pass + "/" + v.Name + ": " + note);
            int others = Fps.LoadedVessels() - 1;
            if (others > 0) Lite.Say(pass + "/" + v.Name + ": " + Fps.KillOthers() + " other vessel(s) destroyed");
            GameEvents.onHideUI.Fire();
            string tufx = TufxLite.Ensure();
            if (logCameras) Lite.Say("view " + pass + "/" + v.Name + ": TUFX " + tufx);
            double az, el, calt, clat, clon;
            Fps.ReadCamera(out az, out el, out calt, out clat, out clon);
            FpsWindows.SunElevation = Lite.SunElevationDeg(Rig.Home().GetWorldSurfacePosition(clat, clon, 0.0), Rig.Home());
            string mun = v.Name == "night" ? ", Mun elevation " + Lite.F(Fps.MunElevationAt(clat, clon, calt)) + " deg" : "";
            Lite.Say("view " + pass + "/" + v.Name + ": camera " + Lite.F(clat) + ", " + Lite.F(clon) + ", " + Lite.F(calt) + " m ASL, azimuth " + Lite.F(az) + ", elevation "
                     + Lite.F(el) + "; vessel " + Lite.F(lat) + ", " + Lite.F(lon) + ", " + Lite.F(alt) + " m; sun " + Lite.F(FpsWindows.SunElevation) + " deg" + mun
                     + (logCameras ? "; cameras " + Fps.CameraList() : ""));
            foreach (object s in FpsWindows.SettleFrames()) yield return s;
            foreach (string w in windows)
                foreach (object s in FpsWindows.Window(pass, v.Name, w, (note + " " + v.Note).Trim())) yield return s;
            if (picture)
            {
                GameEvents.onHideUI.Fire();
                foreach (object s in FpsWindows.Picture(pass, v.Name)) yield return s;
            }
        }

        // The map view: the planetarium camera on the home body, MapDistanceM away, the game's default pitch and heading kept as the game sets
        // them on entry (logged).
        private IEnumerable MapStep(FpsView v, string pass, string[] windows, bool picture)
        {
            current = null;
            FpsWindows.CurrentView = null;
            FlightCamera.fetch.ActivateUpdate();
            // The map view is entered with the UI shown: start 3 failed here with a NullReferenceException in KSPCommunityFixes'
            // AltimeterHorizontalPosition.MapView_enterMapView_Prefix, called with the UI hidden. An exception is caught; the view is skipped
            // (with a row) where the map view did not open; the UI is hidden again after.
            GameEvents.onShowUI.Fire();
            for (int i = 0; i < 5; i++) yield return null;
            string entered = "entered";
            if (!global::MapView.MapIsEnabled)
            {
                try
                {
                    global::MapView.EnterMapView();
                }
                catch (Exception e)
                {
                    entered = "EnterMapView threw " + e.GetType().Name + ": " + e.Message;
                    Lite.Warn("map view: " + entered);
                }
            }
            float t0 = Time.realtimeSinceStartup;
            while (!global::MapView.MapIsEnabled && Time.realtimeSinceStartup - t0 < 10f) yield return null;
            if (!global::MapView.MapIsEnabled)
            {
                GameEvents.onHideUI.Fire();
                FlightCamera.fetch.DeactivateUpdate();
                FpsWindows.Skipped(pass, v.Name, "the map view did not open (" + entered + ")");
                yield break;
            }
            Lite.Say("map view open (" + entered + ")");
            for (int i = 0; i < 30; i++) yield return null;
            string how = "map";
            PlanetariumCamera pc = PlanetariumCamera.fetch;
            if (pc != null)
            {
                pc.SetTarget(Fps.Home());
                for (int i = 0; i < 5; i++) yield return null;
                float want = (float)(Fps.MapDistanceM / ScaledSpace.ScaleFactor);
                float set = Mathf.Clamp(want, pc.minDistance, pc.maxDistance);
                pc.SetDistance(set);
                for (int i = 0; i < 30; i++) yield return null;
                how = "planetarium camera on " + Fps.Home().bodyName + ", distance " + Lite.F(pc.Distance) + " scaled units (wanted " + Lite.F(want) + ", limits " + Lite.F(pc.minDistance) + "-"
                      + Lite.F(pc.maxDistance) + "), pitch " + Lite.F(pc.camPitch) + " rad, heading " + Lite.F(pc.camHdg) + " rad";
            }
            GameEvents.onHideUI.Fire();
            string tufx = TufxLite.Ensure();
            FpsWindows.SunElevation = double.NaN;
            Lite.Say("view " + pass + "/" + v.Name + ": " + how + "; TUFX " + tufx + "; cameras " + Fps.CameraList());
            foreach (object s in FpsWindows.SettleFrames()) yield return s;
            foreach (string w in windows)
                foreach (object s in FpsWindows.Window(pass, v.Name, w, how)) yield return s;
            if (picture)
            {
                GameEvents.onHideUI.Fire();
                foreach (object s in FpsWindows.Picture(pass, v.Name)) yield return s;
            }
        }
    }
}
