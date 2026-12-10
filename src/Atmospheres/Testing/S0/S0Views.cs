using System;
using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres
{
    // What a view's numbers serve (S0-PLAN 3 PAINTED FIELD; P9 3.9 (b)): a RECORD may run on P03's painted stub (labelled "stub"); an
    // ACCEPTANCE cell, a T0 or T1 verdict and an M2 picture need the generator's weather (WeatherTexel.RequireGenerator).
    internal enum S0Purpose
    {
        Record = 0,
        Acceptance = 1,
        T0 = 2,
        T1 = 3,
        M2 = 4,
    }

    // One view as data (P9-v4 WP5 "views as data"): its id, the P9-v4 7 view it stands for, where the field's pose comes from, and the game
    // placement that reproduces that pose with the held pod and the flight camera:
    //   the pod is held at (LatitudeDeg, LongitudeDeg, AltitudeM ASL), the flight camera looks along (LookHeadingDeg from north, LookPitchDeg
    //   from the local horizontal, negative down) from CameraDistanceM behind the pod. The camera point = the pose's camera point; the pod sits
    //   CameraDistanceM ahead of it on the view's centre ray (a few pixels in the picture's centre: 2.5 m at 300 m is 0.5 deg of a 60 deg view).
    // KSP's flight camera pitch is limited to FlightCamera.maxPitch 1.55 rad (88.8 deg, KSP 1.12.5 FlightCamera field initialiser): a nadir
    // pose is applied at that limit and the probe writes the applied and the measured elevation.
    internal sealed class S0View
    {
        internal string Id;
        internal string PlanView;
        internal string Source;
        internal bool OverStub;
        internal S0Purpose Purpose;
        internal double LatitudeDeg, LongitudeDeg, AltitudeM;
        internal double CameraLatitudeDeg, CameraLongitudeDeg, CameraAltitudeM;
        internal double LookHeadingDeg, LookPitchDeg;
        internal double CameraDistanceM;

        // The flight camera's pitch for this view (KSP camPitch, radians, positive = camera above the pod looking down), clamped to the camera's
        // limits; the probe writes the clamp.
        internal float CamPitchRad
        {
            get { return (float)Math.Max(S0Views.MinCamPitchRad, Math.Min(S0Views.MaxCamPitchRad, -LookPitchDeg * Math.PI / 180.0)); }
        }

        internal bool PitchClamped
        {
            get { return Math.Abs(CamPitchRad - (-LookPitchDeg * Math.PI / 180.0)) > 1e-6; }
        }

        // The label every capture and row of the view carries: the stub line (P03-CHECK R6) where the field is the painted stub.
        internal string Label
        {
            get { return OverStub ? StubPlace.ViewDataLine : "generator weather"; }
        }

        // The view's data as one line (rows and sidecars).
        internal string DataLine
        {
            get
            {
                return Id + " (" + PlanView + "; " + Source + "): pod lat " + N(LatitudeDeg, "0.000000") + " lon " + N(LongitudeDeg, "0.000000") + " alt "
                       + N(AltitudeM, "0.0") + " m, camera alt " + N(CameraAltitudeM, "0.0") + " m, look heading " + N(LookHeadingDeg, "0.00") + " pitch "
                       + N(LookPitchDeg, "0.00") + " deg, distance " + N(CameraDistanceM, "0") + " m; " + Label;
            }
        }

        private static string N(double v, string f)
        {
            return v.ToString(f, CultureInfo.InvariantCulture);
        }
    }

    // THE S0 VIEWS AS DATA (S0-PLAN P08 "S0Probe with views as data (K1's V5 pose: 100 km nadir over P03's place)"). The field's own poses
    // (S0MarchPoses, FieldSlicePoses: the poses every FS slice and the player measured, in MarchCamera's body frame over the stub place) are
    // turned into game placements, so that the game shows the field from the same camera point and direction as the player:
    //   V5_stub_nadir   K1's V5: 100 km straight above P03's place, north up (S0MarchPoses "orbit_nadir"); a record over the stub
    //   the S0 poses    orbit_slant, limb, flight_20km, flight_3km, ground_up, low_above, near_side (FieldSlicePoses; layer poses at the
    //                   product's s_v): records over the stub (T8's per-pose segments when P10 brings the predictions)
    // Every view here is over P03's stub: Purpose Record. A view over the generator's weather comes with P20 (I11-Force) and P39.
    internal static class S0Views
    {
        // KSP 1.12.5 FlightCamera field initialisers (decompiled FlightCamera.cs: "public float minPitch = -0.95f; public float maxPitch = 1.55f;").
        internal const double MaxCamPitchRad = 1.55, MinCamPitchRad = -0.95;
        // The pod ahead of the camera on the centre ray (own value: 2.5 m of pod at 300 m is 0.5 deg of the 60 deg view).
        internal const double CameraDistanceM = 300.0;

        internal const string V5StubNadir = "V5_stub_nadir";

        // The S0 poses carried as data (FieldSlicePoses / S0MarchPoses names), K1's V5 first.
        internal static readonly string[] PoseIds =
        {
            V5StubNadir, "orbit_slant", "limb", "flight_20km", "flight_3km", "ground_up", "low_above", "near_side",
        };

        // The view of an id, with the field's shell top (the limb's dip) and the vertical scale (the layer poses' heights).
        internal static S0View Resolve(string id, double shellTopM, double sv)
        {
            string planView, source;
            MarchCamera cam = Camera(id, shellTopM, sv, out planView, out source);
            return FromCamera(id, planView, source, cam, true, S0Purpose.Record);
        }

        // The field pose of a view id (the player's dry run drives the host with it; the game places the pod and camera from Resolve).
        internal static MarchCamera Camera(string id, double shellTopM, double sv)
        {
            string planView, source;
            return Camera(id, shellTopM, sv, out planView, out source);
        }

        private static MarchCamera Camera(string id, double shellTopM, double sv, out string planView, out string source)
        {
            switch (id)
            {
                case V5StubNadir:
                    planView = "V5 (K1: nadir over the stub)";
                    source = "S0MarchPoses orbit_nadir";
                    return S0MarchPoses.Pose("orbit_nadir", shellTopM);
                case "limb":
                    planView = "V6-like limb (S0 pose)";
                    source = "S0MarchPoses limb";
                    return S0MarchPoses.Pose("limb", shellTopM);
                case "orbit_slant":
                case "flight_20km":
                case "flight_3km":
                case "ground_up":
                case "low_above":
                case "near_side":
                    planView = "S0 pose " + id;
                    source = "FieldSlicePoses " + id + " (s_v " + sv.ToString("0.0#", CultureInfo.InvariantCulture) + ")";
                    return FieldSlicePoses.Pose(id, shellTopM, sv);
                default:
                    throw new ArgumentException("unknown S0 view " + id);
            }
        }

        // The game placement of a field pose: the camera point and its look angles in the local east / north / up at the camera, the pod
        // CameraDistanceM ahead on the centre ray.
        internal static S0View FromCamera(string id, string planView, string source, MarchCamera cam, bool overStub, S0Purpose purpose)
        {
            double lat, lon, alt;
            LatLonAlt(cam.Position, out lat, out lon, out alt);
            var here = new PlaceFrame(lat, lon, StubPlace.HomeRadiusM);
            Double3 f = cam.Forward.Normalized;
            double up = Double3.Dot(f, here.Up), east = Double3.Dot(f, here.East), north = Double3.Dot(f, here.North);
            double pitch = Math.Asin(Math.Max(-1.0, Math.Min(1.0, up))) * 180.0 / Math.PI;
            // straight down / up: the heading of the picture's top (the camera's up vector) stands in for the undefined look heading
            double heading = Math.Abs(up) > 0.999999
                ? Math.Atan2(Double3.Dot(cam.Up, here.East), Double3.Dot(cam.Up, here.North)) * 180.0 / Math.PI
                : Math.Atan2(east, north) * 180.0 / Math.PI;
            if (heading < 0.0) heading += 360.0;
            Double3 pod = cam.Position + f * CameraDistanceM;
            double plat, plon, palt;
            LatLonAlt(pod, out plat, out plon, out palt);
            return new S0View
            {
                Id = id,
                PlanView = planView,
                Source = source,
                OverStub = overStub,
                Purpose = purpose,
                LatitudeDeg = plat,
                LongitudeDeg = plon,
                AltitudeM = palt,
                CameraLatitudeDeg = lat,
                CameraLongitudeDeg = lon,
                CameraAltitudeM = alt,
                LookHeadingDeg = heading,
                LookPitchDeg = pitch,
                CameraDistanceM = CameraDistanceM,
            };
        }

        // The look direction of a view in the body frame (east / north / up at the camera point).
        internal static Double3 LookDirection(S0View v)
        {
            var here = new PlaceFrame(v.CameraLatitudeDeg, v.CameraLongitudeDeg, StubPlace.HomeRadiusM);
            double h = v.LookHeadingDeg * Math.PI / 180.0, e = v.LookPitchDeg * Math.PI / 180.0;
            return (here.North * Math.Cos(h) + here.East * Math.Sin(h)) * Math.Cos(e) + here.Up * Math.Sin(e);
        }

        // Latitude, longitude (deg) and altitude over the home sphere (m) of a body-frame point (MarchFrame's axes: z to the north pole, x to
        // lon 0 on the equator).
        internal static void LatLonAlt(Double3 p, out double latDeg, out double lonDeg, out double altM)
        {
            double r = p.Length;
            latDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, p.Z / r))) * 180.0 / Math.PI;
            lonDeg = Math.Atan2(p.Y, p.X) * 180.0 / Math.PI;
            altM = r - StubPlace.HomeRadiusM;
        }

        // Every view of the list, resolved.
        internal static List<S0View> All(double shellTopM, double sv)
        {
            var list = new List<S0View>();
            foreach (string id in PoseIds) list.Add(Resolve(id, shellTopM, sv));
            return list;
        }
    }
}
