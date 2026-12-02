using System;
using System.Collections.Generic;

namespace AtmoSim.Core
{
    // Item 9 step 4.2b (konzepte/9.md "Shield = the soft union of the children's carried anvil discs"): the shield's share of each texel, S = 1 - prod(1 - a_i e_i),
    // a_i a disc's sheet profile at the texel and e_i its weight (WeatherGenerator.AnvilDiscs: rising over the child's first quarter, thinning over its debris
    // time), so nothing jumps at a birth or a death. The profile is AnvilMap's sheet: solid out to SolidShare of the radius, then falling smoothly to nothing at
    // EdgeShare of it (the thin edge beyond the outflow law's radius). Each texel's value is the mean over Sub x Sub points, so a young disc smaller than a texel
    // grows into it instead of appearing at its centre. What the union gives by construction: a teardrop (older discs larger and farther downwind), lumpy merged
    // edges, and the merging of neighbouring systems' shields.
    // Maps as LayerMapStore holds them: width x height, row 0 at the north pole, column 0 at -180 degrees.
    public static class ShieldPainter
    {
        public const int Sub = 4;
        // AnvilMap.SolidShare (0.6) and the profile's end
        public const double SolidShare = 0.6, EdgeShare = 1.3;

        // The profile of a disc of radius r at a distance d from its centre
        public static double Profile(double d, double r)
        {
            if (!(r > 0.0)) return 0.0;
            return 1.0 - DMath.SmoothStep(SolidShare * r, EdgeShare * r, d);
        }

        // Paints the discs' union into `share` (cleared first). radiusM: the body's radius. Returns the number of discs drawn.
        public static int Paint(IList<AnvilDisc> discs, double radiusM, int width, int height, float[] share)
        {
            if (share == null || share.Length < width * height) throw new ArgumentException("share");
            for (int i = 0; i < width * height; i++) share[i] = 1f;
            int drawn = 0;
            if (discs != null)
            {
                double dLat = Math.PI / height, dLon = 2.0 * Math.PI / width;
                for (int k = 0; k < discs.Count; k++)
                {
                    AnvilDisc c = discs[k];
                    double reach = EdgeShare * c.RadiusM;
                    if (!(reach > 0.0) || !(c.Weight > 0.0)) continue;
                    drawn++;
                    double wgt = Math.Min(1.0, c.Weight);
                    double latR = reach / radiusM;
                    double sinC = Math.Sin(c.LatRad), cosC = Math.Cos(c.LatRad);
                    int y0 = Math.Max(0, (int)Math.Floor((0.5 * Math.PI - (c.LatRad + latR)) / dLat));
                    int y1 = Math.Min(height - 1, (int)Math.Floor((0.5 * Math.PI - (c.LatRad - latR)) / dLat));
                    for (int y = y0; y <= y1; y++)
                    {
                        double latTop = 0.5 * Math.PI - y * dLat;
                        double cosMin = Math.Max(1e-4, Math.Min(Math.Cos(latTop), Math.Cos(latTop - dLat)));
                        double lonR = reach / (radiusM * cosMin);
                        int half = lonR >= Math.PI ? width : (int)Math.Ceiling(lonR / dLon) + 1;
                        int centre = (int)Math.Floor((c.LonRad + Math.PI) / dLon);
                        int from = centre - half, to = centre + half;
                        if (to - from + 1 > width) { from = 0; to = width - 1; }
                        for (int xs = from; xs <= to; xs++)
                        {
                            int x = ((xs % width) + width) % width;
                            double sum = 0.0;
                            for (int sy = 0; sy < Sub; sy++)
                            {
                                double lat = latTop - (sy + 0.5) * dLat / Sub;
                                double sinL = Math.Sin(lat), cosL = Math.Cos(lat);
                                for (int sx = 0; sx < Sub; sx++)
                                {
                                    double lon = -Math.PI + (x + (sx + 0.5) / Sub) * dLon;
                                    double cosAng = Math.Max(-1.0, Math.Min(1.0, sinL * sinC + cosL * cosC * Math.Cos(lon - c.LonRad)));
                                    double d = radiusM * Math.Acos(cosAng);
                                    if (d < reach) sum += Profile(d, c.RadiusM);
                                }
                            }
                            double v = wgt * sum / (Sub * Sub);
                            if (v > 0.0) share[y * width + x] *= (float)(1.0 - v);
                        }
                    }
                }
            }
            for (int i = 0; i < width * height; i++) share[i] = 1f - share[i];
            return drawn;
        }
    }
}
