using System;

namespace ReDefinition.Atmospheres
{
    // FROM THE WEATHER'S COVER TO THE AMOUNT THE UNITS ARE PLACED AGAINST (AKTUELLER-PLAN G7; PRUEFPROTOKOLL 764): the cover is a satellite
    // pixel's of 4.8 km (ISCCP-like counting, a pixel cloudy above a mean optical depth of 0.3); the amount is the mean optical depth of the
    // place, the scale-safe quantity (4b). Tables = the mean of four seeds of cov_from_amount3.py at the generator's placement strength 1.6.
    internal static class CoverAmount
    {
        internal static readonly double[] Amounts = { 0.125, 0.25, 0.5, 1.0, 2.0, 4.0 };
        internal static readonly double[] CumulusCover = { 0.09, 0.18, 0.30, 0.46, 0.64, 0.81 };   // units of 50 to 700 m
        internal static readonly double[] DeepCover = { 0.035, 0.05, 0.08, 0.16, 0.265, 0.43 };   // units of 50 to 2800 m

        // The amount for a cover: between the points linear in the logarithm of the amount; below the first point in proportion to the
        // cover; above the last point the last amount x (1 - last cover) / (1 - cover), at most four times it (start rule, G7).
        internal static double Amount(double cover, bool deep)
        {
            double[] c = deep ? DeepCover : CumulusCover;
            if (!(cover > 0.0)) return 0.0;
            if (cover <= c[0]) return Amounts[0] * cover / c[0];
            int last = c.Length - 1;
            if (cover >= c[last])
            {
                double f = (1.0 - c[last]) / Math.Max(1.0 - cover, 1e-9);
                return Amounts[last] * Math.Min(f, 4.0);
            }
            int i = 1;
            while (c[i] < cover) i++;
            double t = (cover - c[i - 1]) / (c[i] - c[i - 1]);
            return Math.Exp(Math.Log(Amounts[i - 1]) + t * (Math.Log(Amounts[i]) - Math.Log(Amounts[i - 1])));
        }
    }
}
