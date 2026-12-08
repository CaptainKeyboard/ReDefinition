using System;
using System.Collections.Generic;
using UnityEngine;

namespace ProbeLite
{
    // One view of the fps scenario (.local/work/s0/BASELINE-1080-PLAN.md section 3). Two kinds:
    //   absolute (FS1's views): the camera at a place and altitude above sea level, aimed by heading/pitch, at a target point, or straight
    //   down; the vessel is held 50 m behind the camera, out of the picture;
    //   vessel-relative (G0's views, G0Probe.Place): the vessel held at a place, the camera DistM from it, PitchDownDeg above it looking down
    //   at it along HeadingDeg (the vessel is in the picture, as in G0).
    // The map view is its own kind.
    internal sealed class FpsView
    {
        internal string Name;
        internal bool Map;
        internal bool VesselRelative;
        internal double CamLat, CamLon, CamAlt;
        internal bool CamOverTerrain;
        internal double HeadingDeg, PitchDeg;
        internal bool Nadir, HasTarget;
        internal double TgtLat, TgtLon, TgtAlt;
        internal double VesselLat, VesselLon, VesselAlt, DistM, PitchDownDeg;
        internal string Note = "";

        // Filled at placement: the camera's altitude above sea level (absolute kind).
        internal double CamAltAsl = double.NaN;
    }

    internal static class Fps
    {
        // FS1's frame (src/Atmospheres/Sites/StubPlace.cs, FieldSlicePoses.cs, S0MarchPoses.cs): the pad as the probe save writes it, the place P
        // 50 km due east of it on the sphere of 600 km, the local chart x east / y north on the tangent plane at P.
        internal const double PadLat = -0.097207659498334431, PadLon = -74.557680299103069, HomeR = 600000.0;
        internal const double PlaceDistM = 50000.0, OrbitAltM = 100000.0, LimbWestM = 300000.0, SlantIncidenceDeg = 50.0;
        // The cloud top the limb view aims at (FS1 uses the field's top; 5-15 km moves the aim by less than 1 degree).
        internal const double LimbTopM = 10000.0;
        // The map camera's distance above the planet (S0MarchPoses.MapDistanceM).
        internal const double MapDistanceM = 10000000.0;
        internal const double BehindM = 50.0;

        internal static double PLat, PLon;

        static Fps()
        {
            Destination(PadLat, PadLon, 90.0, PlaceDistM, HomeR, out PLat, out PLon);
        }

        internal static void Destination(double latDeg, double lonDeg, double bearingDeg, double distanceM, double radiusM, out double outLat, out double outLon)
        {
            double d = distanceM / radiusM;
            double p1 = latDeg * Math.PI / 180.0, l1 = lonDeg * Math.PI / 180.0, b = bearingDeg * Math.PI / 180.0;
            double p2 = Math.Asin(Math.Sin(p1) * Math.Cos(d) + Math.Cos(p1) * Math.Sin(d) * Math.Cos(b));
            double l2 = l1 + Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(p1), Math.Cos(d) - Math.Sin(p1) * Math.Sin(p2));
            outLat = p2 * 180.0 / Math.PI;
            outLon = (l2 * 180.0 / Math.PI + 540.0) % 360.0 - 180.0;
        }

        internal static void FromLocal(double xEastM, double yNorthM, out double lat, out double lon)
        {
            lat = PLat + yNorthM / HomeR * 180.0 / Math.PI;
            lon = PLon + xEastM / (HomeR * Math.Cos(PLat * Math.PI / 180.0)) * 180.0 / Math.PI;
        }

        internal static double WrapLon(double lon)
        {
            return (lon + 540.0) % 360.0 - 180.0;
        }

        // ---- the views ------------------------------------------------------------------------------------------------------------------

        private static FpsView Local(string name, double x, double y, double alt, double heading, double pitch)
        {
            double lat, lon;
            FromLocal(x, y, out lat, out lon);
            return new FpsView { Name = name, CamLat = lat, CamLon = lon, CamAlt = alt, HeadingDeg = heading, PitchDeg = pitch };
        }

        private static FpsView Relative(string name, double lat, double lon, double alt, double dist, double pitchDown, double heading)
        {
            return new FpsView { Name = name, VesselRelative = true, VesselLat = lat, VesselLon = lon, VesselAlt = alt, DistM = dist, PitchDownDeg = pitchDown, HeadingDeg = heading };
        }

        // The flight views in their order (plan section 3). groundLat/Lon: G0's ground spot; subLat/Lon: the sub-solar point at the view UT.
        internal static List<FpsView> FlightViews(double groundLat, double groundLon, double subLat, double subLon)
        {
            var list = new List<FpsView>();
            list.Add(new FpsView { Name = "ksc_up", CamLat = groundLat, CamLon = groundLon, CamAlt = 2.0, CamOverTerrain = true, HeadingDeg = 30.0, PitchDeg = 30.0 });
            list.Add(Local("ground_up", 0.0, -2000.0, 2.0, 30.0, 30.0));
            list.Add(Local("flight_3km", -12000.0, -8000.0, 3000.0, 70.0, -15.0));
            list.Add(Relative("flight_10km", PadLat, PadLon, 10000.0, 60.0, 30.0, 90.0));
            list.Add(Local("flight_20km", -35000.0, -20000.0, 20000.0, 65.0, -28.0));
            list.Add(new FpsView { Name = "orbit_nadir", CamLat = PLat, CamLon = PLon, CamAlt = OrbitAltM, Nadir = true });
            double back = OrbitAltM * Math.Tan(SlantIncidenceDeg * Math.PI / 180.0);
            FpsView slant = Local("orbit_slant", 20000.0 - back, 0.0, OrbitAltM, 0.0, 0.0);
            slant.HasTarget = true;
            FromLocal(20000.0, 0.0, out slant.TgtLat, out slant.TgtLon);
            slant.TgtAlt = 0.0;
            list.Add(slant);
            double llat, llon;
            Destination(PLat, PLon, 270.0, LimbWestM, HomeR, out llat, out llon);
            double dip = Math.Acos((HomeR + LimbTopM) / (HomeR + OrbitAltM)) * 180.0 / Math.PI;
            list.Add(new FpsView { Name = "limb", CamLat = llat, CamLon = llon, CamAlt = OrbitAltM, HeadingDeg = 90.0, PitchDeg = -dip });
            list.Add(Relative("orbit_day", subLat, subLon, OrbitAltM, 60.0, 60.0, 0.0));
            list.Add(Relative("terminator", 0.0, WrapLon(subLon + 87.5), 10000.0, 60.0, 5.0, 270.0));
            FpsView night = Relative("night", 0.0, WrapLon(subLon + 180.0), 10000.0, 60.0, 15.0, 90.0);
            night.Note = "midnight point";
            list.Add(night);
            list.Add(new FpsView { Name = "map", Map = true });
            return list;
        }

        // ---- geometry -------------------------------------------------------------------------------------------------------------------

        internal static CelestialBody Home()
        {
            return FlightGlobals.GetHomeBody();
        }

        internal static void Frame(CelestialBody body, double lat, double lon, out Vector3d up, out Vector3d north, out Vector3d east)
        {
            Rig.Frame(body, lat, lon, out up, out north, out east);
        }

        private static Vector3d Aim(Vector3d north, Vector3d east, Vector3d up, double headingDeg, double pitchDeg)
        {
            double h = headingDeg * Math.PI / 180.0, p = pitchDeg * Math.PI / 180.0;
            return (north * Math.Cos(h) + east * Math.Sin(h)) * Math.Cos(p) + up * Math.Sin(p);
        }

        // The camera's position, forward and up in world space now; false where the body or the vessel is missing.
        internal static bool Camera(FpsView v, out Vector3d pos, out Vector3d fwd, out Vector3d upHint)
        {
            pos = fwd = upHint = Vector3d.zero;
            CelestialBody body = Home();
            if (body == null) return false;
            Vector3d up, north, east;
            if (v.VesselRelative)
            {
                Vessel vessel = FlightGlobals.ActiveVessel;
                if (vessel == null) return false;
                Vector3d vp = vessel.GetWorldPos3D();
                double lat, lon, alt;
                body.GetLatLonAlt(vp, out lat, out lon, out alt);
                Frame(body, lat, lon, out up, out north, out east);
                Vector3d dir = Aim(north, east, up, v.HeadingDeg, -v.PitchDownDeg).normalized;
                pos = vp - dir * v.DistM;
                fwd = dir;
                upHint = up;
                return true;
            }
            double camAlt = double.IsNaN(v.CamAltAsl) ? v.CamAlt : v.CamAltAsl;
            pos = body.GetWorldSurfacePosition(v.CamLat, v.CamLon, camAlt);
            Frame(body, v.CamLat, v.CamLon, out up, out north, out east);
            if (v.Nadir)
            {
                fwd = -up;
                upHint = north;
            }
            else if (v.HasTarget)
            {
                fwd = (body.GetWorldSurfacePosition(v.TgtLat, v.TgtLon, v.TgtAlt) - pos).normalized;
                upHint = up;
            }
            else
            {
                fwd = Aim(north, east, up, v.HeadingDeg, v.PitchDeg).normalized;
                upHint = up;
            }
            return true;
        }

        // Where the vessel is held for a view: the vessel-relative views name it; the absolute views put it BehindM behind the camera
        // (against the horizontal view direction; south for the straight-down view), at the camera's height but at least 15 m over the
        // ground or the sea.
        internal static void VesselSpot(FpsView v, out double lat, out double lon, out double altAsl)
        {
            CelestialBody body = Home();
            if (v.VesselRelative)
            {
                lat = v.VesselLat;
                lon = v.VesselLon;
                altAsl = AwayFromFrameSwitch(body, v.VesselAlt, v.Name);
                return;
            }
            v.CamAltAsl = v.CamOverTerrain ? Math.Max(0.0, body.TerrainAltitude(v.CamLat, v.CamLon, true)) + v.CamAlt : v.CamAlt;
            Vector3d pos, fwd, upHint, up, north, east;
            Camera(v, out pos, out fwd, out upHint);
            Frame(body, v.CamLat, v.CamLon, out up, out north, out east);
            Vector3d horizontal = fwd - up * Vector3d.Dot(fwd, up);
            Vector3d back = horizontal.magnitude > 0.1 ? horizontal.normalized : north;
            Vector3d spot = pos - back * BehindM;
            body.GetLatLonAlt(spot, out lat, out lon, out altAsl);
            altAsl = AwayFromFrameSwitch(body, Math.Max(v.CamAltAsl, Math.Max(0.0, body.TerrainAltitude(lat, lon, true)) + 15.0), v.Name);
        }

        // KSP switches between its rotating and inertial reference frame when the active vessel crosses body.inverseRotThresholdAltitude
        // (BASELINE-1080-PLAUSIBILITY C2). A hold within FrameMarginM of it is put FrameMarginM above it (logged; for orbit_day a stated
        // deviation from G0's 100 km). The camera keeps its planned place; only the held vessel moves.
        internal const double FrameMarginM = 500.0;

        internal static double AwayFromFrameSwitch(CelestialBody body, double altAsl, string view)
        {
            double threshold = body.inverseRotThresholdAltitude;
            if (Math.Abs(altAsl - threshold) >= FrameMarginM) return altAsl;
            double moved = threshold + FrameMarginM;
            Lite.Say("view " + view + ": the hold at " + F(altAsl) + " m lies within " + F(FrameMarginM) + " m of the frame threshold " + F(threshold) + " m; held at " + F(moved) + " m");
            return moved;
        }

        private static string F(double v)
        {
            return Lite.F(v);
        }

        // Puts the flight camera where the view says (every LateUpdate while the game's own camera update is off).
        internal static void ApplyCamera(FpsView v)
        {
            if (v == null || v.Map || FlightCamera.fetch == null) return;
            Vector3d pos, fwd, upHint;
            if (!Camera(v, out pos, out fwd, out upHint)) return;
            Transform t = FlightCamera.fetch.transform;
            t.position = (Vector3)pos;
            t.rotation = Quaternion.LookRotation((Vector3)fwd, (Vector3)upHint);
        }

        // ---- the clock and the sun ------------------------------------------------------------------------------------------------------

        // The universal time at which the sun stands 60 degrees up in the east at P (local hour angle -30 degrees), the first after now.
        // Kerbin's tilt is 0 and P lies on the equator: the hour angle is read in the plane of P's up and east. One solar day =
        // 1 / (1 / rotation period - 1 / orbit period).
        internal static double MorningUt(out string text)
        {
            CelestialBody body = Home();
            CelestialBody sun = Lite.Sun();
            double now = Planetarium.GetUniversalTime();
            text = "no body";
            if (body == null || sun == null) return now;
            Vector3d p = body.GetWorldSurfacePosition(PLat, PLon, 0.0);
            Vector3d up, north, east;
            Frame(body, PLat, PLon, out up, out north, out east);
            Vector3d s = (sun.position - p).normalized;
            double h = Math.Atan2(-Vector3d.Dot(s, east), Vector3d.Dot(s, up)) * 180.0 / Math.PI;
            double solarDay = 1.0 / (1.0 / body.rotationPeriod - 1.0 / body.orbit.period);
            double dh = ((-30.0 - h) % 360.0 + 360.0) % 360.0;
            double ut = now + dh / 360.0 * solarDay;
            text = "hour angle now " + Lite.F(h) + " deg at UT " + Lite.F(now) + ", solar day " + Lite.F(solarDay) + " s -> UT " + Lite.F(ut);
            return ut;
        }

        internal static double SunElevationAt(double lat, double lon)
        {
            CelestialBody body = Home();
            return body != null ? Lite.SunElevationDeg(body.GetWorldSurfacePosition(lat, lon, 0.0), body) : double.NaN;
        }

        // The sun's azimuth at a place, degrees from north.
        internal static double SunAzimuthAt(double lat, double lon)
        {
            CelestialBody body = Home();
            CelestialBody sun = Lite.Sun();
            if (body == null || sun == null) return double.NaN;
            Vector3d up, north, east;
            Frame(body, lat, lon, out up, out north, out east);
            Vector3d s = (sun.position - body.GetWorldSurfacePosition(lat, lon, 0.0)).normalized;
            return (Math.Atan2(Vector3d.Dot(s, east), Vector3d.Dot(s, north)) * 180.0 / Math.PI + 360.0) % 360.0;
        }

        internal static void SubSolarPoint(out double lat, out double lon)
        {
            lat = PadLat;
            lon = PadLon;
            CelestialBody home = Home();
            CelestialBody sun = Lite.Sun();
            if (home == null || sun == null) return;
            Vector3d toSun = (sun.position - home.position).normalized;
            Vector3d point = home.position + toSun * home.Radius;
            lat = home.GetLatitude(point);
            lon = home.GetLongitude(point);
        }

        // The Mun's elevation over the horizon at a place, degrees (NaN where there is no Mun).
        internal static double MunElevationAt(double lat, double lon, double alt)
        {
            CelestialBody home = Home();
            CelestialBody mun = FlightGlobals.Bodies != null ? FlightGlobals.Bodies.Find(b => b.bodyName == "Mun") : null;
            if (home == null || mun == null) return double.NaN;
            Vector3d at = home.GetWorldSurfacePosition(lat, lon, alt);
            Vector3d up = (at - home.position).normalized;
            Vector3d to = (mun.position - at).normalized;
            return Math.Asin(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(to, up)))) * 180.0 / Math.PI;
        }

        // G0's ground spot (G0Probe.ChooseGroundSpot): the first of eight bearings from the pad (south first, clockwise) whose point 1 500 m away
        // is land 5 m or more above the sea and flat (the four points 100 m around within 10 m); the pad where none is.
        internal static void GroundSpot(out double lat, out double lon, out string text)
        {
            lat = PadLat;
            lon = PadLon;
            text = "no flat land within the bearings: the pad";
            CelestialBody body = Home();
            if (body == null) return;
            double radius = body.Radius;
            foreach (double bearingDeg in new[] { 180.0, 225.0, 270.0, 315.0, 0.0, 45.0, 90.0, 135.0 })
            {
                double b = bearingDeg * Math.PI / 180.0;
                double la = PadLat + 1500.0 * Math.Cos(b) / radius * 180.0 / Math.PI;
                double lo = PadLon + 1500.0 * Math.Sin(b) / (radius * Math.Cos(la * Math.PI / 180.0)) * 180.0 / Math.PI;
                double h = body.TerrainAltitude(la, lo, true);
                if (h < 5.0) continue;
                double step = 100.0 / radius * 180.0 / Math.PI;
                bool flat = true;
                foreach (double[] d in new[] { new[] { step, 0.0 }, new[] { -step, 0.0 }, new[] { 0.0, step }, new[] { 0.0, -step } })
                {
                    if (Math.Abs(body.TerrainAltitude(la + d[0], lo + d[1], true) - h) > 10.0) flat = false;
                }
                if (!flat) continue;
                lat = la;
                lon = lo;
                text = Lite.F(la) + "," + Lite.F(lo) + " (bearing " + Lite.F(bearingDeg) + " deg, 1500 m from the pad, terrain " + Lite.F(h) + " m)";
                return;
            }
        }

        // ---- read-backs -----------------------------------------------------------------------------------------------------------------

        // The camera that draws the scene now: the planetarium camera in the map view, the flight camera in the flight, else Camera.main.
        internal static Camera MainCamera()
        {
            try
            {
                if (HighLogic.LoadedSceneIsFlight && MapView.MapIsEnabled && PlanetariumCamera.fetch != null)
                {
                    Camera pc = PlanetariumCamera.fetch.GetComponent<Camera>();
                    if (pc != null) return pc;
                }
                if (HighLogic.LoadedSceneIsFlight && FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null) return FlightCamera.fetch.mainCamera;
            }
            catch (Exception)
            {
                // fall through
            }
            return UnityEngine.Camera.main;
        }

        // The flight camera's azimuth and elevation of view, altitude above sea level and place, read from the camera object.
        internal static bool ReadCamera(out double az, out double el, out double alt, out double lat, out double lon)
        {
            az = el = alt = lat = lon = double.NaN;
            if (!HighLogic.LoadedSceneIsFlight || MapView.MapIsEnabled) return false;
            double agl;
            Vector3d pos;
            if (!Rig.ReadBack(out az, out el, out agl, out alt, out pos)) return false;
            CelestialBody body = Home();
            double a;
            body.GetLatLonAlt(pos, out lat, out lon, out a);
            return true;
        }

        internal static int LoadedVessels()
        {
            if (!HighLogic.LoadedSceneIsFlight || FlightGlobals.Vessels == null) return -1;
            int n = 0;
            foreach (Vessel v in FlightGlobals.Vessels)
                if (v != null && v.loaded) n++;
            return n;
        }

        // Every vessel but the active one dies (G0Probe.OnlyOurPod); returns how many.
        internal static int KillOthers()
        {
            Vessel active = FlightGlobals.ActiveVessel;
            int killed = 0;
            foreach (Vessel v in FlightGlobals.Vessels.ToArray())
            {
                if (v == null || v == active) continue;
                v.Die();
                killed++;
            }
            return killed;
        }

        // Every camera of the scene with its field of view (the log of each view).
        internal static string CameraList()
        {
            var parts = new List<string>();
            foreach (Camera c in UnityEngine.Camera.allCameras)
                parts.Add(c.name + " fov " + Lite.F(c.fieldOfView) + " " + c.pixelWidth + "x" + c.pixelHeight);
            return string.Join("; ", parts.ToArray());
        }
    }
}
