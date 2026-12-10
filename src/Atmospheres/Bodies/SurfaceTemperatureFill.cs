using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // S0 P07 (P01-CHECK plan gap): fills P01's SurfaceTemperatureProfile from the game's own temperature, as WP2-REST and the G0 census
    // did (the home body's facts dump in tests/data/census/dumps, "tableByHourLatitude"): GetFullTemperature(0 m, offset of GetAtmoThermalStats)
    // with ThermalProbe's geometry (the sun in the equatorial plane, the point at hour angle h from it), at 19 latitudes -90..90 every
    // 10 degrees and 8 hour angles 0, 45, .., 315 degrees; the daily mean per latitude is the mean over the 8 hours (WP2-REST rule 1).
    // The game is asked by ThermalProbe.Session(body, DailyMeanLayout()) on the main thread; this class holds no engine call.
    internal static class SurfaceTemperatureFill
    {
        internal const int Latitudes = 19, Hours = 8;
        internal const double LatitudeStepDeg = 10.0;

        // The grid the game is asked on: latitudes -90..90 every 10 degrees, the sea level only, 8 hour angles (ThermalSamples'
        // longitudes are the hour angles from the sun's direction, as G0Probe.Facts' table).
        internal static ThermalSamples DailyMeanLayout()
        {
            var lat = new double[Latitudes];
            for (int l = 0; l < Latitudes; l++) lat[l] = -90.0 + LatitudeStepDeg * l;
            var hours = new double[Hours];
            for (int h = 0; h < Hours; h++) hours[h] = h * 360.0 / Hours;
            return new ThermalSamples { LatitudeDeg = lat, AltitudeM = new[] { 0.0 }, LongitudeDeg = hours, Phases = 1 };
        }

        // The daily-mean sea-level temperature per latitude of a filled table (the mean over its hour angles and phases at altitude 0);
        // throws where the table is not on a regular latitude grid from -90 to 90 or a value is not finite and positive.
        internal static SurfaceTemperatureProfile FromSamples(ThermalSamples s)
        {
            if (s == null || s.Kelvin == null)
                throw new ArgumentNullException("s");
            int nl = s.LatitudeDeg.Length, na = s.AltitudeM.Length, no = s.LongitudeDeg.Length, np = s.Phases;
            if (nl < 2 || na < 1 || no < 1 || np < 1 || s.Kelvin.Length != np * no * na * nl)
                throw new ArgumentException("The thermal table's size does not match its grid.");
            double step = 180.0 / (nl - 1);
            for (int l = 0; l < nl; l++)
            {
                if (Math.Abs(s.LatitudeDeg[l] - (-90.0 + step * l)) > 1e-9)
                    throw new ArgumentException("The latitudes must run from -90 to 90 in equal steps.");
            }
            int a0 = Array.IndexOf(s.AltitudeM, 0.0);
            if (a0 < 0)
                throw new ArgumentException("The thermal table has no sea-level altitude.");
            var mean = new double[nl];
            for (int l = 0; l < nl; l++)
            {
                double sum = 0.0;
                for (int p = 0; p < np; p++)
                    for (int o = 0; o < no; o++)
                        sum += Quantised(s.At(p, o, a0, l));
                mean[l] = sum / (np * no);
            }
            return new SurfaceTemperatureProfile(mean);
        }

        // THE DEFINITION'S STORED PRECISION (P07 review S5): every sample is rounded to 1 mK before the mean, the census dump's precision
        // (3 decimals). The game's thermal geometry comes from float transforms (ThermalProbe: bodyTransform.up), so its last bits may differ
        // between starts; the definition hash (WeatherDefinitionPart) hashes the profile's doubles bit-exact and keys the tables' cache, so
        // without the rounding a start could miss the cache for a 1e-12 K difference. A value within ~1e-9 K of a rounding boundary
        // (x.xxx5) can still flip; named, not handled.
        internal const double StepsPerK = 1000.0;

        // the nearest double to the rounded mK value (division, so a dump value read from its text comes back bit for bit)
        internal static double Quantised(double kelvin)
        {
            return Math.Round(kelvin * StepsPerK, MidpointRounding.AwayFromZero) / StepsPerK;
        }
    }
}
