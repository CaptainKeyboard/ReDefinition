using System;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/FieldSlicePoses.cs as of 2026-12-06
    // (the FS6 product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField
    // (CellularNoise). FS7 changes the product code; the product file is the source.
    //
    // FS1's views as data (S0-PLAN FS1 "ground looking up, flight 3 km, 20 km, orbit 100 km nadir and slant, limb"), in MarchCamera's body
    // frame over the stub place; internal 1707 x 960, display 1440, vertical FOV 60 deg (S0MarchPoses). Positions in the place's local
    // chart (x east, y north, m) and altitude; heading from north, pitch from the horizontal (Claude):
    //   ground_up    (0, -2 km) at 2 m, heading 30, pitch +30: the Cu 0.3 field overhead, the horizon at the bottom edge
    //   flight_3km   (-12, -8 km) at 3 km, heading 70, pitch -15: the Cu field, the high-cover region and the deck ahead
    //   flight_20km  (-35, -20 km) at 20 km, heading 65, pitch -28
    //   orbit_nadir  100 km over the place, straight down, north up (S0MarchPoses)
    //   orbit_slant  100 km altitude, 119 km west of (20, 0) km, looking at it: 50 deg incidence there
    //   limb         S0MarchPoses' limb (100 km, 300 km west, the shell's limb across the middle row)
    // Sun (Claude): elevation 60 deg, azimuth 135 deg (south-east) at the place, ~10:00 local; not noon because a zenith sun hides the
    // heaps' 3D form in the pictures (S0-PLAN 3's base cell says noon: this is a stated deviation for FS1's look pictures).
    internal static class FieldSlicePoses
    {
        internal static readonly string[] Names = { "ground_up", "flight_3km", "flight_20km", "orbit_nadir", "orbit_slant", "limb" };
        // FS1-PLAUSIBILITY 5 (added 12-05): views of the whole field from below, the merging region close, edges close up.
        //   ground_up_high  under the Cu 0.70 region (12, 6) km at 2 m, heading 30, pitch +30
        //   ground_up_deck  under the Sc deck (40, -6) km at 2 m, heading 30, pitch +30 (heavy cover, 10a's unmeasured case)
        //   low_above       (3, 6) km at 700 m (~350 m above the Cu tops), heading 90 toward the region centre, pitch -35
        //   near_side       (2, 6) km at 250 m inside the Cu layer, heading 90, pitch 0 ("flying between cumulus")
        //   deck_edge       (14, -6) km at 1 km, ~4 km outside the deck's west edge, heading 90 across it, pitch -10
        internal static readonly string[] AddedNames = { "ground_up_high", "ground_up_deck", "low_above", "near_side", "deck_edge" };
        // FS2 (FS2-PLAUSIBILITY R2; FS1-CHECK: deck_edge showed Cu in front, not the deck): deck_edge_above (22, -6) km at 3 km, above the Cu and
        // Sc tops, heading 90, pitch -22: the view meets the sea ~7.4 km ahead, at the deck's west edge (x 29 km). FS2 runs it instead of
        // deck_edge; FS1's scene keeps deck_edge.
        internal static readonly string[] Fs2Names =
        {
            "ground_up", "flight_3km", "flight_20km", "orbit_nadir", "orbit_slant", "limb", "ground_up_high", "ground_up_deck", "low_above", "near_side",
            "deck_edge_above",
        };
        // FS4 (2): deck_nadir, 100 km (the orbit altitude) straight above the Sc deck at (40, -6) km (ground_up_deck's place), north up, so the
        // cover cell has sc_deck pixels within 12 deg of nadir (FS3's orbit_nadir had none).
        internal static readonly string[] Fs4Names =
        {
            "ground_up", "flight_3km", "flight_20km", "orbit_nadir", "orbit_slant", "limb", "ground_up_high", "ground_up_deck", "low_above", "near_side",
            "deck_edge_above", "deck_nadir",
        };
        internal const double SunElevationDeg = 60.0, SunAzimuthDeg = 135.0;
        internal const double SlantIncidenceDeg = 50.0;

        internal static MarchCamera Pose(string name, double shellTopM)
        {
            switch (name)
            {
                case "ground_up": return Local(0.0, -2000.0, 2.0, 30.0, 30.0);
                case "ground_up_high": return Local(12000.0, 6000.0, 2.0, 30.0, 30.0);
                case "ground_up_deck": return Local(40000.0, -6000.0, 2.0, 30.0, 30.0);
                case "low_above": return Local(3000.0, 6000.0, 700.0, 90.0, -35.0);
                case "near_side": return Local(2000.0, 6000.0, 250.0, 90.0, 0.0);
                case "deck_edge": return Local(14000.0, -6000.0, 1000.0, 90.0, -10.0);
                case "deck_edge_above": return Local(22000.0, -6000.0, 3000.0, 90.0, -22.0);
                case "flight_3km": return Local(-12000.0, -8000.0, 3000.0, 70.0, -15.0);
                case "flight_20km": return Local(-35000.0, -20000.0, 20000.0, 65.0, -28.0);
                case "orbit_nadir": return S0MarchPoses.Pose("orbit_nadir", shellTopM);
                case "limb": return S0MarchPoses.Pose("limb", shellTopM);
                case "deck_nadir":
                {
                    PlaceFrame p = S0MarchPoses.Place;
                    double lat, lon;
                    StubPlace.FromLocal(40000.0, -6000.0, out lat, out lon);
                    var here = new PlaceFrame(lat, lon, p.RadiusM);
                    Double3 cam = p.Point(lat, lon, S0MarchPoses.OrbitAltitudeM);
                    return new MarchCamera(cam, here.Up * -1.0, here.North, S0MarchPoses.FovYDeg, S0MarchPoses.Width, S0MarchPoses.Height);
                }
                case "orbit_slant":
                {
                    double alt = S0MarchPoses.OrbitAltitudeM;
                    double back = alt * Math.Tan(SlantIncidenceDeg * Math.PI / 180.0);
                    PlaceFrame p = S0MarchPoses.Place;
                    Double3 cam = Point(p, 20000.0 - back, 0.0, alt), target = Point(p, 20000.0, 0.0, 0.0);
                    Double3 up = cam.Normalized;
                    return new MarchCamera(cam, target - cam, up, S0MarchPoses.FovYDeg, S0MarchPoses.Width, S0MarchPoses.Height);
                }
                default:
                    throw new ArgumentException("unknown FS1 pose " + name);
            }
        }

        internal static Double3 Point(PlaceFrame p, double x, double y, double alt)
        {
            double lat, lon;
            StubPlace.FromLocal(x, y, out lat, out lon);
            return p.Point(lat, lon, alt);
        }

        private static MarchCamera Local(double x, double y, double alt, double headingDeg, double pitchDeg)
        {
            PlaceFrame p = S0MarchPoses.Place;
            double lat, lon;
            StubPlace.FromLocal(x, y, out lat, out lon);
            var here = new PlaceFrame(lat, lon, p.RadiusM);
            double h = headingDeg * Math.PI / 180.0, e = pitchDeg * Math.PI / 180.0;
            Double3 fwd = (here.North * Math.Cos(h) + here.East * Math.Sin(h)) * Math.Cos(e) + here.Up * Math.Sin(e);
            return new MarchCamera(p.Point(lat, lon, alt), fwd, here.Up, S0MarchPoses.FovYDeg, S0MarchPoses.Width, S0MarchPoses.Height);
        }

        // The unit sun direction in the place's local frame (east, north, up).
        internal static void SunLocal(out float east, out float north, out float up)
        {
            SunLocal(SunElevationDeg, out east, out north, out up);
        }

        // At another elevation (the noon cell: 90 deg, S0-PLAN 3's base).
        internal static void SunLocal(double elevationDeg, out float east, out float north, out float up)
        {
            double el = elevationDeg * Math.PI / 180.0, az = SunAzimuthDeg * Math.PI / 180.0;
            east = (float)(Math.Sin(az) * Math.Cos(el));
            north = (float)(Math.Cos(az) * Math.Cos(el));
            up = (float)Math.Sin(el);
        }
    }
}
