using System;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.CloudRender
{
    // S0's FT3 poses (S0-PLAN P05 "orbit 100 km, limb, map 10 000 km"; P4-v4 3.3 FT3 cut to S0) over P03's stub place, in the body frame
    // of MarchCamera. Internal resolution 1707 x 960 (D2, Medium 1440p DLSS Quality), display height 1440, vertical FOV 60 deg (KSP's
    // default, G0 census). Views as data for P08's S0Probe.
    // - orbit_nadir: 100 km above the stub place, looking straight down, north up.
    // - limb: 100 km altitude, 300 km due west of the place (great circle), looking east and down by the shell top's horizon dip, so the
    //   shell's limb crosses the image's middle row.
    // - map: the map-view camera 10 000 km from the body centre above the place, looking at the body centre; built from scaled-space
    //   coordinates x 6000 in double (MarchCamera.BodyFrameFromScaled), as the map view and the tracking station are.
    internal static class S0MarchPoses
    {
        internal const int Width = 1707, Height = 960, DisplayHeight = 1440;
        internal const double FovYDeg = 60.0;
        internal const double OrbitAltitudeM = 100000.0;
        internal const double LimbWestM = 300000.0;
        internal const double MapDistanceM = 10000000.0;
        // Ground speed of a 100 km orbit (FT3 "100 km orbit at 2.2 km/s"); also the Krakensbane frame velocity of the origin-shift test.
        internal const double OrbitSpeedMs = 2200.0;
        internal static readonly string[] Names = { "orbit_nadir", "limb", "map" };

        internal static PlaceFrame Place
        {
            get { return new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, StubPlace.HomeRadiusM); }
        }

        internal static MarchCamera Pose(string name, double shellTopM)
        {
            PlaceFrame p = Place;
            switch (name)
            {
                case "orbit_nadir":
                    return new MarchCamera(p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, OrbitAltitudeM), p.Up * -1.0, p.North, FovYDeg,
                        Width, Height);
                case "limb":
                {
                    double lat, lon;
                    StubPlace.Destination(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 270.0, LimbWestM, StubPlace.HomeRadiusM, out lat, out lon);
                    var here = new PlaceFrame(lat, lon, StubPlace.HomeRadiusM);
                    double rCam = StubPlace.HomeRadiusM + OrbitAltitudeM;
                    double dip = Math.Acos((StubPlace.HomeRadiusM + shellTopM) / rCam);
                    Double3 fwd = here.East * Math.Cos(dip) - here.Up * Math.Sin(dip);
                    return new MarchCamera(here.Up * rCam, fwd, here.Up, FovYDeg, Width, Height);
                }
                case "map":
                {
                    // Scaled space: the body at an arbitrary scaled position, the camera 10 000 km / 6000 above the place.
                    var bodyScaled = new Double3(-1234.5, 987.25, 4321.125);
                    Double3 camScaled = bodyScaled + p.Up * (MapDistanceM / MarchCamera.ScaledSpaceFactor);
                    Double3 pos = MarchCamera.BodyFrameFromScaled(camScaled, bodyScaled);
                    return new MarchCamera(pos, pos * -1.0, p.North, FovYDeg, Width, Height);
                }
                default:
                    throw new ArgumentException("unknown S0 pose " + name);
            }
        }

        // The camera one render frame earlier for the MV checks: moved back along its own path (orbit and limb: 2.2 km/s along the local
        // east for dt; map: 0.25 deg of yaw about the body axis through the place's north).
        internal static MarchCamera Previous(string name, MarchCamera now, double dt)
        {
            PlaceFrame p = Place;
            if (name == "map")
            {
                double a = -0.25 * Math.PI / 180.0;
                Double3 axis = p.North;
                Double3 pos = Rotate(now.Position, axis, a), fwd = Rotate(now.Forward, axis, a), up = Rotate(now.Up, axis, a);
                return new MarchCamera(pos, fwd, up, FovYDeg, Width, Height);
            }
            Double3 east = Double3.Cross(p.North, now.Position.Normalized).Normalized;
            return now.At(now.Position - east * (OrbitSpeedMs * dt));
        }

        // Rodrigues rotation of v about a unit axis by angle a.
        internal static Double3 Rotate(Double3 v, Double3 axis, double a)
        {
            double c = Math.Cos(a), s = Math.Sin(a);
            return v * c + Double3.Cross(axis, v) * s + axis * (Double3.Dot(axis, v) * (1.0 - c));
        }
    }
}
