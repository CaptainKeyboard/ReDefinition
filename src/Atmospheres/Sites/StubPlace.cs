using System;
using System.Globalization;

namespace ReDefinition.Atmospheres.Sites
{
    // The stated place of the painted stub I1 (S0-PLAN P03 "50 km east of KSC (Claude)"): the point 50 km along the great circle that leaves
    // the launch pad due east, on the home body's sphere.
    internal static class StubPlace
    {
        // The launch pad as the game writes it: KSP 1.12 save "ReDefinitionProbe" (saves/ReDefinitionProbe/persistent.sfs, the VESSEL with
        // landedAt = LaunchPad, lines 35043-35044, read 2026-12-04): lat = -0.097207659498334431, lon = -74.557680299103069. The other saves
        // with a vessel on the pad agree to 1e-5 deg; the repo's rounded pad constant (-0.0972, -74.5577, e.g. Menu/KscArrival.cs) matches.
        internal const double PadLatitudeDeg = -0.097207659498334431;
        internal const double PadLongitudeDeg = -74.557680299103069;

        // Home body radius (tests/data/census/dumps/full-facts-Kerbin.json "radiusM":600000).
        internal const double HomeRadiusM = 600000.0;

        internal const double DistanceM = 50000.0;
        internal const double BearingDeg = 90.0;

        internal static readonly double LatitudeDeg;
        internal static readonly double LongitudeDeg;

        static StubPlace()
        {
            Destination(PadLatitudeDeg, PadLongitudeDeg, BearingDeg, DistanceM, HomeRadiusM, out LatitudeDeg, out LongitudeDeg);
        }

        // Great-circle destination from (lat, lon) along an initial bearing (deg from north) over a distance on a sphere of the given radius.
        internal static void Destination(double latDeg, double lonDeg, double bearingDeg, double distanceM, double radiusM,
            out double outLatDeg, out double outLonDeg)
        {
            double d = distanceM / radiusM;
            double p1 = latDeg * Math.PI / 180.0, l1 = lonDeg * Math.PI / 180.0, b = bearingDeg * Math.PI / 180.0;
            double p2 = Math.Asin(Math.Sin(p1) * Math.Cos(d) + Math.Cos(p1) * Math.Sin(d) * Math.Cos(b));
            double l2 = l1 + Math.Atan2(Math.Sin(b) * Math.Sin(d) * Math.Cos(p1), Math.Cos(d) - Math.Sin(p1) * Math.Sin(p2));
            outLatDeg = p2 * 180.0 / Math.PI;
            outLonDeg = (l2 * 180.0 / Math.PI + 540.0) % 360.0 - 180.0;
        }

        // Great-circle distance (m) by the haversine formula.
        internal static double DistanceBetweenM(double lat1Deg, double lon1Deg, double lat2Deg, double lon2Deg, double radiusM)
        {
            double p1 = lat1Deg * Math.PI / 180.0, p2 = lat2Deg * Math.PI / 180.0;
            double dp = p2 - p1, dl = (lon2Deg - lon1Deg) * Math.PI / 180.0;
            double a = Math.Sin(dp / 2) * Math.Sin(dp / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
            return 2.0 * radiusM * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
        }

        // The stub's local frame: east/north metres on the tangent plane at the place (x = R cos(lat0) dlon, y = R dlat; the stub region is
        // 40 x 20 km, where the plane and the sphere differ by < 0.1 m).
        internal static void ToLocal(double latDeg, double lonDeg, out double xEastM, out double yNorthM)
        {
            double dl = ((lonDeg - LongitudeDeg + 540.0) % 360.0 - 180.0) * Math.PI / 180.0;
            xEastM = HomeRadiusM * Math.Cos(LatitudeDeg * Math.PI / 180.0) * dl;
            yNorthM = HomeRadiusM * (latDeg - LatitudeDeg) * Math.PI / 180.0;
        }

        internal static void FromLocal(double xEastM, double yNorthM, out double latDeg, out double lonDeg)
        {
            latDeg = LatitudeDeg + yNorthM / HomeRadiusM * 180.0 / Math.PI;
            lonDeg = LongitudeDeg + xEastM / (HomeRadiusM * Math.Cos(LatitudeDeg * Math.PI / 180.0)) * 180.0 / Math.PI;
        }

        // The line P08 writes into the view data of every view over the stub (S0-PLAN P03 "lat/lon written into the view data").
        internal static string ViewDataLine
        {
            get
            {
                return "stub I1 (P03 painted, scaffolding only, never acceptance/T1/T0/M2): place lat " +
                       LatitudeDeg.ToString("0.000000", CultureInfo.InvariantCulture) + " lon " +
                       LongitudeDeg.ToString("0.000000", CultureInfo.InvariantCulture) +
                       " (home body, 50 km due east of the launch pad); west patch Cu 0.3, east patch closed Sc deck";
            }
        }
    }
}
