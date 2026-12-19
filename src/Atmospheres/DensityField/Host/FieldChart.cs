using System;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Stub;

// Namespace DensityField.Host: FieldTables' key hashes the statics of the field's own namespace, its Stub namespace and CloudRender; the
// follow rule's constants stay out of the key (they never reach the calibration).
namespace ReDefinition.Atmospheres.DensityField.Host
{
    // What a chart change is (GF1 rows).
    internal enum FieldChartMove
    {
        None = 0,
        // the frame turned about its pole: an exact along-track shift (x' = x - R theta), the rect's x stays centred
        Shift = 1,
        // the rect moved along the chart's y in the same frame (exact)
        Scroll = 2,
        // the frame turned about its east axis (cross-track re-anchor; residual ~ d (1 / cos(beta) - 1) along x, 3.2 % of the distance d
        // from the anchor at beta 0.25, plus R beta (1 - cos(d / R)) along y; R1, FieldChartTests)
        Reanchor = 3,
        // a new anchor at the nadir (first anchor, a jump: teleport, quickload, scene switch)
        Reset = 4,
    }

    // GF1 FOLLOW (DECISIONS D-GF-1; DESIGN.md 2.2 as amended by DESIGN-CHECK F1-F4): THE FIELD'S CHART. The map (1 024^2 texels of 1 km)
    // lies in a chart of the home body; the chart follows the camera's nadir over the generator's global I1:
    //   FRAME  an ANCHOR frame (PlaceFrame(anchorUp, pole, R)): pole P = unit(r x v) of the ground track at the anchor (F1; at rest the
    //          local north, at the exact pole the body's x axis), so motion along the track is x. The stub's chart (the painted fallback,
    //          StubPlace) is the GEOGRAPHIC frame of P03 and is never moved (R9).
    //   RECT   the map's origin in the chart (whole texels). x always centred (the frame shifts instead); y on a 64-texel lattice.
    //   MOVES  when the nadir leaves the central +-ScrollHalfM of the rect: x -> an exact turn of the frame about P by the nadir's x
    //          (whole texels; Shift), y -> the rect moves to the nadir's y on the lattice (Scroll), or, beyond ReanchorShare x R from the
    //          anchor, the frame turns about its east axis (Reanchor; the only move with a residual). Beyond ResetM from the rect's centre
    //          (a jump) a new anchor (Reset).
    //   NOISE  the chart's body points move by Shift (p_new = p_old - Shift); the field's noise displacement takes -Shift so the noise
    //          stays on the body (exact for Shift, R1's residual for Reanchor; FieldChart.NoiseX / NoiseY accumulate it). The warp
    //          channels roll with the rect (FieldWeatherMap.MoveOrigin). The types' wind is turned into the chart's axes (WindCos / Sin).
    // Engine-free (unit tests).
    internal sealed class FieldChart
    {
        // [CLAUDE] the nadir may leave the rect's centre by this much before a move (DESIGN 2.2 (a): the central +-128 texels)
        internal const double ScrollHalfTexels = 128.0;
        // [CLAUDE] the y lattice of the rect (DESIGN 2.2 (a): 64 texels, hysteresis)
        internal const double LatticeTexels = 64.0;
        // DESIGN 2.2 (b): a re-anchor beyond 0.25 R from the anchor (150 km on Kerbin; x distortion <= 3.2 %)
        internal const double ReanchorShare = 0.25;
        // [CLAUDE] the least horizontal speed that defines a track (below: the local north)
        internal const double MinTrackSpeedMs = 1.0;
        // [CLAUDE] the host's track velocity from the vessel's body-frame positions (k20 GF1 run 12-18: KSP's srf_velocity right after
        // SetShipOrbit gave a pole ~77 deg off the track): positions at least TrackBaselineS of game time apart, a speed above
        // MaxTrackSpeedMs is a jump (teleport, quickload); a new anchor waits for MinTrackSamples good samples after a jump
        internal const double TrackBaselineS = 0.25, MaxTrackSpeedMs = 10000.0;
        internal const int MinTrackSamples = 2;

        // GF-PKG-3 check F1: WITHOUT A VESSEL (the tracking station) the track is known and still: enough samples, no jump pending, speed 0
        // (the anchor's pole falls back to the local north), so the host's chart guards never hold a reset or a move for a track that
        // cannot come (a game loaded into the space centre and then the tracking station has 0 samples)
        internal static void StillTrack(out int samples, out bool jumpPending, out Double3 velocity)
        {
            samples = MinTrackSamples;
            jumpPending = false;
            velocity = new Double3(0.0, 0.0, 0.0);
        }

        // the guard of the host's TargetChart: a reset or a move after a jump waits while the track is not known
        internal static bool TrackKnown(int samples)
        {
            return samples >= MinTrackSamples;
        }
        // [CLAUDE] after a jump the chart is re-anchored on the new track when the vessel moves faster than AlignSpeedMs with a track
        // component along the chart's pole above AlignSin (sin 20 deg) at the nadir (k20 run 12-18 22:19: the orbit insertion 155 km from
        // the re-anchor cell's at-rest chart (P north) kept that chart, the track ran 30 deg across it and the leg re-anchored once; a
        // track-aligned frame drifts ~0.08 across on Kerbin)
        internal const double AlignSpeedMs = 100.0, AlignSin = 0.342;

        internal readonly PlaceFrame Place;
        // the map's origin in the chart (m)
        internal readonly double RectX0, RectY0;
        // the accumulated displacement of the chart against the body since the anchor's reset (m; the noise offset is -Noise)
        internal readonly double NoiseX, NoiseY;
        // this chart's move from the one before (Shift: what the move did to every body point's chart position, p_new = p_old - Shift)
        internal readonly FieldChartMove Move;
        internal readonly double ShiftX, ShiftY;
        // the chart's axes against the local geography at the anchor: E = c east + s north, P = -s east + c north
        internal readonly double WindCos, WindSin;
        // the stub's chart (geographic, StubPlace) or an anchor chart
        internal readonly bool Stub;
        internal readonly int Serial;
        private static int serials;

        private FieldChart(PlaceFrame place, double x0, double y0, double noiseX, double noiseY, FieldChartMove move, double shiftX, double shiftY,
            double windCos, double windSin, bool stub)
        {
            Place = place;
            RectX0 = x0;
            RectY0 = y0;
            NoiseX = noiseX;
            NoiseY = noiseY;
            Move = move;
            ShiftX = shiftX;
            ShiftY = shiftY;
            WindCos = windCos;
            WindSin = windSin;
            Stub = stub;
            Serial = System.Threading.Interlocked.Increment(ref serials);
        }

        // The stub's chart: P03's geographic frame at the stub's rect (the map as built).
        internal static FieldChart OfStub(PlaceFrame place, FieldWeatherMap map)
        {
            return new FieldChart(place, map.OriginXM, map.OriginYM, 0.0, 0.0, FieldChartMove.Reset, 0.0, 0.0, 1.0, 0.0, true);
        }

        // A new anchor at the nadir (unit body direction) with the body-frame surface velocity there (any length; m/s).
        internal static FieldChart Anchor(Double3 nadir, Double3 velocity, double radiusM, FieldWeatherMap grid, FieldChart previous)
        {
            Double3 a = nadir.Normalized;
            Double3 pole = TrackPole(a, velocity);
            var place = new PlaceFrame(a, pole, radiusM);
            double c, s;
            if (!WindBasis(place, out c, out s))
            {
                c = previous != null ? previous.WindCos : 1.0;
                s = previous != null ? previous.WindSin : 0.0;
            }
            double half = 0.5 * grid.Nx * grid.TexelM, halfY = 0.5 * grid.Ny * grid.TexelM;
            return new FieldChart(place, -half, -halfY, 0.0, 0.0, FieldChartMove.Reset, 0.0, 0.0, c, s, false);
        }

        // P = unit(r x v) (D-GF-1 F1); without a horizontal speed the local north, at the exact pole the body's x axis.
        internal static Double3 TrackPole(Double3 up, Double3 velocity)
        {
            Double3 vh = velocity - up * Double3.Dot(velocity, up);
            if (vh.Length >= MinTrackSpeedMs) return Double3.Cross(up, vh).Normalized;
            Double3 z = new Double3(0.0, 0.0, 1.0);
            Double3 north = z - up * Double3.Dot(z, up);
            if (north.Length > 1e-9) return north.Normalized;
            Double3 x = new Double3(1.0, 0.0, 0.0);
            return (x - up * Double3.Dot(x, up)).Normalized;
        }

        // The chart's axes against the local geography at the anchor (false at the exact pole: no local east).
        internal static bool WindBasis(PlaceFrame place, out double c, out double s)
        {
            c = 1.0;
            s = 0.0;
            if (place.Geographic) return true;
            Double3 z = new Double3(0.0, 0.0, 1.0);
            Double3 e = Double3.Cross(z, place.Up);
            if (e.Length < 1e-9) return false;
            e = e.Normalized;
            Double3 n = Double3.Cross(place.Up, e);
            c = Double3.Dot(place.East, e);
            s = Double3.Dot(place.East, n);
            return true;
        }

        // A geographic wind (east, north; m/s or m) in the chart's axes.
        internal void WindToChart(double east, double north, out double x, out double y)
        {
            x = WindCos * east + WindSin * north;
            y = -WindSin * east + WindCos * north;
        }

        // The rect's centre (chart m).
        internal void Centre(FieldWeatherMap grid, out double cx, out double cy)
        {
            cx = RectX0 + 0.5 * grid.Nx * grid.TexelM;
            cy = RectY0 + 0.5 * grid.Ny * grid.TexelM;
        }

        // The rect's distance limit before a reset (half the map: the nadir is outside the rect).
        internal static double ResetM(FieldWeatherMap grid)
        {
            return 0.5 * grid.Nx * grid.TexelM;
        }

        // THE NEXT CHART for a nadir (unit body direction) and the body-frame surface velocity: this chart when the nadir is inside the
        // central window, else the moved one (or a new anchor beyond ResetM or from the stub's chart).
        internal FieldChart Next(Double3 nadir, Double3 velocity, FieldWeatherMap grid)
        {
            if (Stub) return Anchor(nadir, velocity, Place.RadiusM, grid, this);
            Double3 a = nadir.Normalized;
            // a nadir on the far hemisphere of the anchor is a jump whatever its chart says
            if (Double3.Dot(a, Place.Up) <= 0.0) return Anchor(nadir, velocity, Place.RadiusM, grid, this);
            double x, y, cx, cy;
            Place.ChartOf(a, out x, out y);
            Centre(grid, out cx, out cy);
            double reset = ResetM(grid);
            if (Math.Abs(x - cx) > reset || Math.Abs(y - cy) > reset) return Anchor(nadir, velocity, Place.RadiusM, grid, this);
            double t = grid.TexelM, win = ScrollHalfTexels * t;
            // GF1 CODE-CHECK fix 1: the re-anchor is decided on the nadir's own |y| (every frame, not only when the window is left), so it
            // turns by beta = |y| / R just past ReanchorShare (x distortion <= 1 / cos(beta) - 1 = 3.2 % at 0.25), never by a lattice point
            // beyond it (a 256 km re-anchor from a 128 km scroll was beta 0.43, 9.8 %)
            if (Math.Abs(y) > ReanchorShare * Place.RadiusM) return Moved(x, y, grid);
            if (Math.Abs(x - cx) <= win && Math.Abs(y - cy) <= win) return this;
            return Moved(x, y, grid);
        }

        // The move to the nadir's chart point (x, y): the frame shifted along x by the nadir's whole texels; beyond ReanchorShare x R in y a
        // re-anchor about the east axis by the nadir's whole texels of y, else the rect's y to the lattice point nearest the nadir (|y| <=
        // ReanchorShare x R there, so that point is at most 128 km on Kerbin).
        internal FieldChart Moved(double x, double y, FieldWeatherMap grid)
        {
            double r = Place.RadiusM, t = grid.TexelM, lattice = LatticeTexels * t;
            double halfX = 0.5 * grid.Nx * t, halfY = 0.5 * grid.Ny * t;
            double xs = Math.Round(x / t) * t;
            double ys = Math.Round(y / lattice) * lattice;
            PlaceFrame p = xs != 0.0 ? Place.TurnedAboutPole(xs / r) : Place;
            FieldChartMove move = FieldChartMove.Scroll;
            double shiftY = 0.0, y0 = ys - halfY;
            if (Math.Abs(y) > ReanchorShare * r)
            {
                ys = Math.Round(y / t) * t;
                p = p.TurnedAboutEast(ys / r);
                move = FieldChartMove.Reanchor;
                shiftY = ys;
                y0 = -halfY;
            }
            else if (xs != 0.0 && y0 == RectY0)
            {
                move = FieldChartMove.Shift;
            }
            double c, s;
            if (!WindBasis(p, out c, out s))
            {
                c = WindCos;
                s = WindSin;
            }
            return new FieldChart(p, -halfX, y0, NoiseX + xs, NoiseY + shiftY, move, xs, shiftY, c, s, false);
        }

        // Whether a track at the nadir (unit direction) with the body-frame velocity runs across this chart: faster than AlignSpeedMs and
        // its horizontal direction's component along the chart's pole (projected at the nadir) above AlignSin. The stub's chart: false.
        internal bool TrackMisaligned(Double3 nadir, Double3 velocity)
        {
            if (Stub) return false;
            Double3 n = nadir.Normalized;
            Double3 vh = velocity - n * Double3.Dot(velocity, n);
            if (vh.Length < AlignSpeedMs) return false;
            Double3 pt = Place.Pole - n * Double3.Dot(Place.Pole, n);
            if (pt.Length < 1e-9) return true;
            return Math.Abs(Double3.Dot(vh.Normalized, pt.Normalized)) > AlignSin;
        }

        // The anchor's latitude / longitude (deg; the chart's (0, 0)).
        internal void AnchorLatLon(out double latDeg, out double lonDeg)
        {
            if (Place.Geographic)
            {
                latDeg = Place.LatitudeDeg;
                lonDeg = Place.LongitudeDeg;
                return;
            }
            PlaceFrame.LatLonOf(Place.Up, out latDeg, out lonDeg);
        }

        // R1 (D-GF-1 F1, DESIGN 5 R1): THE CROSS-TRACK RE-ANCHOR'S NOISE RESIDUAL on a sphere of radius r for a re-anchor by beta (rad) about
        // the east axis: the largest |p_old - Shift - p_new| (m) over the points at chart distance d from the new anchor (all directions).
        // The along-track Shift is exact (TurnedAboutPole); this is the only residual of a move.
        internal static double ReanchorResidualM(double radiusM, double beta, double distanceM, int directions = 72)
        {
            var old = new PlaceFrame(new Double3(1.0, 0.0, 0.0), new Double3(0.0, 0.0, 1.0), radiusM);
            PlaceFrame now = old.TurnedAboutEast(beta);
            double worst = 0.0, shift = radiusM * beta;
            for (int k = 0; k < directions; k++)
            {
                double al = 2.0 * Math.PI * k / directions;
                double xn = distanceM * Math.Cos(al), yn = distanceM * Math.Sin(al);
                Double3 d = now.Inverse(xn, yn);
                double xo, yo;
                old.ChartOf(d, out xo, out yo);
                double ex = xo - xn, ey = yo - shift - yn;
                worst = Math.Max(worst, Math.Sqrt(ex * ex + ey * ey));
            }
            return worst;
        }
    }
}
