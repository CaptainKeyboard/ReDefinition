using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // The quantities P1-v3 WP1 derives from the facts read in the game (tropopause, scale height, the 0 C level). Pure functions, tested without
    // the game (G0FactsTests).
    internal static class G0Facts
    {
        internal const double ZeroCelsiusK = 273.15;

        // The tropopause by the WMO lapse-rate rule: the lowest altitude where the lapse rate falls to 2 K/km or less and its mean over the
        // 2 km above stays at 2 K/km or less. Altitudes in metres, ascending, temperatures in kelvin. NaN where no level qualifies.
        // The search starts above the first layer whose lapse exceeds the limit (a troposphere must lie below a tropopause): Duna's game
        // profile is nearly isothermal in its lowest 2 km (0.2 and 0.9 K/km, K-G0 full 12-04), and the plain rule put its tropopause at 0 m.
        internal static double Tropopause(IList<double> altitudeM, IList<double> kelvin, double lapseLimitKPerKm = 2.0, double depthM = 2000.0)
        {
            if (altitudeM == null || kelvin == null || altitudeM.Count != kelvin.Count || altitudeM.Count < 2) return double.NaN;
            bool troposphereSeen = false;
            for (int i = 0; i + 1 < altitudeM.Count; i++)
            {
                double dz = (altitudeM[i + 1] - altitudeM[i]) / 1000.0;
                if (dz <= 0.0) continue;
                double lapse = (kelvin[i] - kelvin[i + 1]) / dz;
                if (lapse > lapseLimitKPerKm)
                {
                    troposphereSeen = true;
                    continue;
                }
                if (!troposphereSeen) continue;
                // The mean lapse from this level to every level within the depth above it stays at or below the limit.
                bool holds = true;
                bool reached = false;
                for (int j = i + 1; j < altitudeM.Count && altitudeM[j] - altitudeM[i] <= depthM + 1e-6; j++)
                {
                    double span = (altitudeM[j] - altitudeM[i]) / 1000.0;
                    if ((kelvin[i] - kelvin[j]) / span > lapseLimitKPerKm)
                    {
                        holds = false;
                        break;
                    }
                    if (altitudeM[j] - altitudeM[i] >= depthM - 1e-6) reached = true;
                }
                if (holds && reached) return altitudeM[i];
            }
            return double.NaN;
        }

        // The e-folding height of the pressure: the altitude at which the pressure has fallen to p(0) / e, linearly interpolated in ln p.
        // NaN where the profile does not fall that far.
        internal static double ScaleHeightFromPressure(IList<double> altitudeM, IList<double> pressure)
        {
            if (altitudeM == null || pressure == null || altitudeM.Count != pressure.Count || altitudeM.Count < 2 || !(pressure[0] > 0.0)) return double.NaN;
            double target = Math.Log(pressure[0]) - 1.0;
            for (int i = 0; i + 1 < altitudeM.Count; i++)
            {
                if (!(pressure[i + 1] > 0.0)) return double.NaN;
                double a = Math.Log(pressure[i]), b = Math.Log(pressure[i + 1]);
                if (b > target) continue;
                double t = a == b ? 0.0 : (a - target) / (a - b);
                return altitudeM[i] + t * (altitudeM[i + 1] - altitudeM[i]);
            }
            return double.NaN;
        }

        // The isothermal scale height R T / (M g) in metres (R in J/(mol K), M in kg/mol, g in m/s^2).
        internal static double ScaleHeightIdeal(double gasConstant, double kelvin, double molarMass, double gravity)
        {
            if (!(molarMass > 0.0) || !(gravity > 0.0)) return double.NaN;
            return gasConstant * kelvin / (molarMass * gravity);
        }

        // The lowest altitude of a profile (ascending) at which the temperature has fallen to the level or below, interpolated between the
        // two samples around the crossing; 0 where it is at or below the level at the first sample; NaN where it never gets there.
        internal static double FirstAtOrBelow(IList<double> altitudeM, IList<double> kelvin, double levelK)
        {
            if (altitudeM == null || kelvin == null || altitudeM.Count != kelvin.Count || altitudeM.Count == 0) return double.NaN;
            if (kelvin[0] <= levelK) return altitudeM[0];
            for (int i = 1; i < altitudeM.Count; i++)
            {
                if (kelvin[i] > levelK) continue;
                double t = (kelvin[i - 1] - levelK) / (kelvin[i - 1] - kelvin[i]);
                return altitudeM[i - 1] + t * (altitudeM[i] - altitudeM[i - 1]);
            }
            return double.NaN;
        }
    }
}
