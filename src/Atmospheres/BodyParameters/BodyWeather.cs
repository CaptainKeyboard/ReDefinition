using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // I6 BODY PARAMETERS, THE GENERATOR'S PART (D-MOD-1; P1-v3 5 I6 "column: reference column converted by s_v, anchoring rule"). One
    // immutable record per body, built from the body's facts (no body name); SkeletonBody carries it to the RDF and the regime diagnosis.
    // G2: the temperature column (GeneratorColumn, A3 anchored at the game's daily-mean surface temperature per latitude).
    internal sealed class BodyWeather
    {
        // the generator's column of the body (reference heights; T, p)
        internal readonly GeneratorColumn Column;

        internal BodyWeather(GeneratorColumn column)
        {
            if (column == null) throw new ArgumentNullException("column");
            Column = column;
        }

        // the record from the game's surface temperature profile; topE: the parcel ceiling of the body's dynamics reference (reference m)
        internal static BodyWeather FromSurface(SurfaceTemperatureProfile surface, double topE)
        {
            return new BodyWeather(GeneratorColumn.From(surface, topE));
        }
    }
}
