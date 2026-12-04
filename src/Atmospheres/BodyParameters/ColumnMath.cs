using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // Exact searches on a column that is piecewise linear between the AFGL table heights (every A3 column is: blends of members and the
    // taper, which ends at a member's tropopause, a table height). No grid: a level is the linear crossing inside its segment.
    internal static class ColumnMath
    {
        // WMO (1957) lapse-rate tropopause: the lowest level at which the lapse rate falls to 2 K/km or less, provided the mean lapse rate
        // between this level and every higher level within 2 km does not exceed 2 K/km.
        internal const double TropopauseLapseKPerKm = 2.0;
        internal const double TropopauseDepthM = 2000.0;

        // The search starts at 2 km reference height, as the WP2-REST computation (wp2rest.py, tropopause()): the subarctic-winter member
        // has a surface inversion (257.2 K at 0 km, 259.1 K at 1 km) that the bare criterion would take as a tropopause at the ground.
        internal const double TropopauseSearchFloorM = 2000.0;

        // The tropopause height (m) of the column, or NaN when no table height meets the criterion.
        internal static double Tropopause(Func<double, double> temperatureK)
        {
            double[] h = AfglColumns.HeightsM;
            for (int i = 0; i < h.Length - 1; i++)
            {
                if (h[i] < TropopauseSearchFloorM)
                    continue;
                double t0 = temperatureK(h[i]);
                if (LapseKPerKm(t0, temperatureK(h[i + 1]), h[i + 1] - h[i]) > TropopauseLapseKPerKm)
                    continue;
                // The mean lapse from h[i] to z is extreme at a break of the profile or at the end of the 2 km window.
                bool ok = true;
                double end = h[i] + TropopauseDepthM;
                for (int j = i + 1; j < h.Length && h[j] < end && ok; j++)
                    ok = LapseKPerKm(t0, temperatureK(h[j]), h[j] - h[i]) <= TropopauseLapseKPerKm;
                if (ok)
                    ok = LapseKPerKm(t0, temperatureK(end), TropopauseDepthM) <= TropopauseLapseKPerKm;
                if (ok)
                    return h[i];
            }
            return double.NaN;
        }

        // The lowest height (m) at which the column first falls to levelK, searched from the ground (0 m) up to the tropopause: 0 when the
        // ground is already at or below levelK, NaN when the column stays warmer up to its tropopause.
        internal static double Level(Func<double, double> temperatureK, double levelK, double tropopauseM)
        {
            return Level(temperatureK, levelK, tropopauseM, 0.0);
        }

        // The same searched upward from groundM (reference metres): groundM when the ground is already at or below levelK, else the first
        // crossing above the ground, NaN when none lies below the tropopause. In a column with a surface inversion (the extrapolated cold
        // columns below the subarctic-winter member) a ground inside the inversion can be warmer than a level the sea-level column crosses
        // lower down; the search from the ground finds the crossing above it.
        internal static double Level(Func<double, double> temperatureK, double levelK, double tropopauseM, double groundM)
        {
            double previousT = temperatureK(groundM);
            if (previousT <= levelK)
                return groundM;
            if (groundM >= tropopauseM)
                return double.NaN;
            double[] h = AfglColumns.HeightsM;
            double previousZ = groundM;
            for (int i = 1; i < h.Length; i++)
            {
                if (h[i] <= groundM)
                    continue;
                double z = Math.Min(h[i], tropopauseM);
                double t = temperatureK(z);
                if (t <= levelK)
                    return previousZ + (previousT - levelK) / (previousT - t) * (z - previousZ);
                if (z >= tropopauseM)
                    break;
                previousZ = z;
                previousT = t;
            }
            return double.NaN;
        }

        private static double LapseKPerKm(double lowerK, double upperK, double dzM)
        {
            return (lowerK - upperK) / (dzM / 1000.0);
        }
    }
}
