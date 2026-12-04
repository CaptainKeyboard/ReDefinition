using System;
using System.Globalization;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // The phase a cloud takes at a temperature of the reference column (WP2-REST 1.5: liquid above 0 C, mixed down to the homogeneous
    // freezing near -38 C, ice below). Every consumer decides phase and kind from the reference column, never from the game's air
    // (D9-FREEZE-1, D9-WP2 P-1; S0-PLAN section 3 PHASE / KIND).
    internal enum CloudPhase
    {
        Liquid,
        Mixed,
        Ice,
    }

    // The reference column of a place, anchoring rule A3 (D9-WP2 P-1; WP2-REST 1.2 written rule 1-4): the blend of the two AFGL members
    // that bracket the game's daily-mean sea-level temperature Ts; outside the family the nearest member plus (Ts - Ts_member) tapered
    // linearly to 0 at that member's tropopause. Pressure: the same blend of the members' ln p (no taper). Heights are reference-equivalent
    // (Earth) metres above sea level; BodyColumn converts them with s_v. Pure and immutable.
    internal sealed class ReferenceColumn
    {
        internal const double FreezingK = 273.15;
        internal const double MinusTenK = 263.15;
        internal const double MinusTwentyK = 253.15;
        // Homogeneous freezing of pure-water droplets near -38 C (textbook value; Koop et al. 2000, Nature 406, not read: WP2-REST 0).
        internal const double HomogeneousFreezingK = 235.15;

        // Enters the weather definition (WeatherDefinitionPart).
        internal const string AnchoringRule = "A3";

        private readonly AfglMember lower;
        private readonly AfglMember upper;
        private readonly double upperWeight;
        private readonly double offsetK;
        private readonly double taperTopM;

        internal readonly double SurfaceTemperatureK;
        internal readonly double TropopauseM;

        private ReferenceColumn(double surfaceK, AfglMember lower, AfglMember upper, double upperWeight, double offsetK, double taperTopM)
        {
            SurfaceTemperatureK = surfaceK;
            this.lower = lower;
            this.upper = upper;
            this.upperWeight = upperWeight;
            this.offsetK = offsetK;
            this.taperTopM = taperTopM;
            double tp = ColumnMath.Tropopause(TemperatureK);
            TropopauseM = double.IsNaN(tp) ? AfglColumns.TopM : tp;
        }

        // The column for a daily-mean sea-level temperature (K) of the game at the place.
        internal static ReferenceColumn ForSurfaceTemperature(double surfaceK)
        {
            if (double.IsNaN(surfaceK) || double.IsInfinity(surfaceK))
                throw new ArgumentOutOfRangeException("surfaceK", "The surface temperature must be finite.");
            var family = AfglColumns.FamilyByWarmth;
            AfglMember coldest = family[0], warmest = family[family.Count - 1];
            if (surfaceK <= coldest.SurfaceTemperatureK)
                return new ReferenceColumn(surfaceK, coldest, coldest, 0.0, surfaceK - coldest.SurfaceTemperatureK, coldest.TropopauseM);
            if (surfaceK >= warmest.SurfaceTemperatureK)
                return new ReferenceColumn(surfaceK, warmest, warmest, 0.0, surfaceK - warmest.SurfaceTemperatureK, warmest.TropopauseM);
            for (int i = 0; i < family.Count - 1; i++)
            {
                AfglMember a = family[i], b = family[i + 1];
                if (surfaceK <= b.SurfaceTemperatureK)
                {
                    double w = (surfaceK - a.SurfaceTemperatureK) / (b.SurfaceTemperatureK - a.SurfaceTemperatureK);
                    return new ReferenceColumn(surfaceK, a, b, w, 0.0, 0.0);
                }
            }
            throw new InvalidOperationException("The AFGL family is not ordered by surface temperature.");
        }

        // True when Ts lies outside the family and the column is the nearest member with the tapered offset (equator and poles on the
        // home body: WP2-REST 6 "extrapolated").
        internal bool Extrapolated { get { return offsetK != 0.0 || ReferenceEquals(lower, upper); } }

        internal string Description
        {
            get
            {
                if (ReferenceEquals(lower, upper))
                    return lower.Id + " " + offsetK.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " K tapered to " +
                           taperTopM.ToString("0", CultureInfo.InvariantCulture) + " m";
                return (1.0 - upperWeight).ToString("0.00", CultureInfo.InvariantCulture) + " " + lower.Id + " + " +
                       upperWeight.ToString("0.00", CultureInfo.InvariantCulture) + " " + upper.Id;
            }
        }

        // Temperature (K) at a reference height (m above sea level).
        internal double TemperatureK(double zRefM)
        {
            double t = (1.0 - upperWeight) * lower.TemperatureK(zRefM) + upperWeight * upper.TemperatureK(zRefM);
            if (offsetK != 0.0)
                t += offsetK * Math.Max(0.0, Math.Min(1.0, 1.0 - zRefM / taperTopM));
            return t;
        }

        // Pressure (hPa) at a reference height: blend of the members' ln p, log-linear between and beyond the table heights.
        internal double PressureHpa(double zRefM)
        {
            int i = AfglColumns.SegmentOf(zRefM);
            double[] h = AfglColumns.HeightsM;
            double f = (zRefM - h[i]) / (h[i + 1] - h[i]);
            double a = LnP(i), b = LnP(i + 1);
            return Math.Exp(a + f * (b - a));
        }

        private double LnP(int node)
        {
            return (1.0 - upperWeight) * lower.LnPressureAtNode(node) + upperWeight * upper.LnPressureAtNode(node);
        }

        // Reference height (m) at which the column first falls to levelK below its tropopause: 0 when the sea-level ground is at or below
        // it, NaN when the column has no such level below the tropopause.
        internal double LevelM(double levelK)
        {
            return ColumnMath.Level(TemperatureK, levelK, TropopauseM);
        }

        // The same searched upward from ground at groundRefM (reference metres): groundRefM when the ground is at or below levelK, else
        // the first crossing above the ground, NaN when none lies below the tropopause.
        internal double LevelAboveGroundM(double levelK, double groundRefM)
        {
            return ColumnMath.Level(TemperatureK, levelK, TropopauseM, groundRefM);
        }

        internal static CloudPhase PhaseOf(double temperatureK)
        {
            if (temperatureK > FreezingK)
                return CloudPhase.Liquid;
            return temperatureK > HomogeneousFreezingK ? CloudPhase.Mixed : CloudPhase.Ice;
        }
    }

    // The game's daily-mean sea-level temperature per latitude (A3 rule 1: one solar day averaged at the current orbital position; the
    // stock bodies' season curves are 0, so latitude alone sets the column). Values on a regular latitude grid from -90 to 90 degrees,
    // linear between; filled from the body's own temperature curves by the caller (no body name here).
    internal sealed class SurfaceTemperatureProfile
    {
        private readonly double[] valuesK;

        internal SurfaceTemperatureProfile(double[] valuesK)
        {
            if (valuesK == null || valuesK.Length < 2)
                throw new ArgumentException("At least two latitudes (-90 and 90) are needed.");
            foreach (double v in valuesK)
            {
                if (double.IsNaN(v) || double.IsInfinity(v) || v <= 0.0)
                    throw new ArgumentException("Every surface temperature must be finite and positive.");
            }
            this.valuesK = (double[])valuesK.Clone();
        }

        internal int Count { get { return valuesK.Length; } }

        internal double LatitudeStepDeg { get { return 180.0 / (valuesK.Length - 1); } }

        internal double ValueAt(int index)
        {
            return valuesK[index];
        }

        // Ts (K) at a latitude in degrees (clamped to -90..90).
        internal double At(double latitudeDeg)
        {
            double x = (Math.Max(-90.0, Math.Min(90.0, latitudeDeg)) + 90.0) / LatitudeStepDeg;
            int i = Math.Min((int)Math.Floor(x), valuesK.Length - 2);
            double f = x - i;
            return valuesK[i] + f * (valuesK[i + 1] - valuesK[i]);
        }

        internal ReferenceColumn ColumnAt(double latitudeDeg)
        {
            return ReferenceColumn.ForSurfaceTemperature(At(latitudeDeg));
        }
    }

    // A reference column on the body: body heights = reference heights / s_v (H-geo, D9-WP2 P-2); terrain enters as h_eff x s_v
    // (A3 rule 3: the ground temperature is the column's at the ground's reference height, so high ground is colder as on Earth).
    // Heights in body metres above sea level unless named otherwise.
    internal struct BodyColumn
    {
        internal readonly ReferenceColumn Reference;
        internal readonly double Sv;

        internal BodyColumn(ReferenceColumn reference, double sv)
        {
            if (reference == null)
                throw new ArgumentNullException("reference");
            if (!(sv >= 1.0))
                throw new ArgumentOutOfRangeException("sv", "s_v is a ratio >= 1.");
            Reference = reference;
            Sv = sv;
        }

        internal BodyColumn(ReferenceColumn reference, ScaleSheet sheet) : this(reference, sheet.Sv)
        {
        }

        internal double TemperatureK(double zBodyM)
        {
            return Reference.TemperatureK(zBodyM * Sv);
        }

        internal CloudPhase PhaseAt(double zBodyM)
        {
            return ReferenceColumn.PhaseOf(TemperatureK(zBodyM));
        }

        // Height of a temperature level above sea level over sea-level ground (0 = at the ground; NaN = none below the tropopause).
        internal double LevelM(double levelK)
        {
            return Reference.LevelM(levelK) / Sv;
        }

        // The same over ground at hEffM (P1's h_eff, body metres above sea level), searched upward from the ground's reference height
        // hEff x s_v: hEffM when the ground is at or below levelK, else the first crossing above the ground, NaN when none lies below the
        // tropopause (fix round 1, P01-CHECK F1: not max(sea-level crossing, hEff), which is wrong in a surface inversion).
        internal double LevelM(double levelK, double hEffM)
        {
            double groundRef = hEffM * Sv;
            double level = Reference.LevelAboveGroundM(levelK, groundRef);
            return level == groundRef ? hEffM : level / Sv;
        }

        internal double GroundTemperatureK(double hEffM)
        {
            return TemperatureK(hEffM);
        }

        // The column's tropopause on the body: the cumulonimbus and anvil top (WP2-REST 1.5 "Cb top and anvil = the column's tropopause").
        internal double TropopauseM { get { return Reference.TropopauseM / Sv; } }

        internal double AnvilTopM { get { return TropopauseM; } }

        internal double FreezingLevelM { get { return LevelM(ReferenceColumn.FreezingK); } }

        internal double HomogeneousFreezingLevelM { get { return LevelM(ReferenceColumn.HomogeneousFreezingK); } }
    }
}
