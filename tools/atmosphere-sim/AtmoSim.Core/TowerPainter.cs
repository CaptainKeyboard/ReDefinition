using System;
using System.Collections.Generic;

namespace AtmoSim.Core
{
    // Item 9 step 4.2 (konzepte/9.md "Towers on the map, with no pulsing"): the tall layer's cover as each tower's AREA SHARE of a texel: the share of the texel's
    // area its disc covers (supersampled, the distances on the sphere), the towers of a texel joined as 1 - prod(1 - a_i). A tower's summed share over the texels it
    // touches is its disc's area over the texel area whatever its place, so it glides across texels instead of popping into one (the field draws the outline
    // {u < f} below the texel). The disc's radius grows with the tower's life: RadiusM x sqrt(envelope), so a tower is born from nothing and dies into nothing.
    // Maps as LayerMapStore holds them: width x height, row 0 at the north pole, column 0 at -180 degrees.
    public static class TowerPainter
    {
        // sub-samples per texel axis (16 x 16: the summed share of a tower of one texel's size within about 2 % of its area as it moves)
        public const int Sub = 16;

        // The disc radius (m) a tower draws now
        public static double DrawnRadiusM(ConvectiveTower t)
        {
            return t.RadiusM * Math.Sqrt(Math.Max(0.0, Math.Min(1.0, t.Envelope)));
        }

        // Paints the towers' union into `share` (cleared first) and, where `stage` is given, the largest life stage (SkyColumn.CellStage of the envelope: the
        // share of its full height a tower stands at) of the towers in each texel (0 where none). radiusM: the body's radius. Returns the number of towers drawn.
        public static int Paint(IList<ConvectiveTower> towers, double radiusM, int width, int height, float[] share, float[] stage = null)
        {
            if (share == null || share.Length < width * height) throw new ArgumentException("share");
            if (stage != null && stage.Length < width * height) throw new ArgumentException("stage");
            Array.Clear(share, 0, width * height);
            if (stage != null) Array.Clear(stage, 0, width * height);
            if (towers == null) return 0;
            // the union is kept as the product of the clear parts (1 - share)
            for (int i = 0; i < width * height; i++) share[i] = 1f;
            double dLat = Math.PI / height, dLon = 2.0 * Math.PI / width;
            int drawn = 0;
            for (int k = 0; k < towers.Count; k++)
            {
                ConvectiveTower t = towers[k];
                double r = DrawnRadiusM(t);
                if (!(r > 0.0)) continue;
                drawn++;
                float st = (float)SkyColumn.CellStage(t.Envelope);
                double r2 = r * r;
                double latR = r / radiusM;
                int y0 = Math.Max(0, (int)Math.Floor((0.5 * Math.PI - (t.LatRad + latR)) / dLat));
                int y1 = Math.Min(height - 1, (int)Math.Floor((0.5 * Math.PI - (t.LatRad - latR)) / dLat));
                for (int y = y0; y <= y1; y++)
                {
                    double latTop = 0.5 * Math.PI - y * dLat;
                    double cosMin = Math.Max(1e-4, Math.Min(Math.Cos(latTop), Math.Cos(latTop - dLat)));
                    double lonR = r / (radiusM * cosMin);
                    int half = lonR >= Math.PI ? width : (int)Math.Ceiling(lonR / dLon) + 1;
                    int centre = (int)Math.Floor((t.LonRad + Math.PI) / dLon);
                    int from = centre - half, to = centre + half;
                    if (to - from + 1 > width) { from = 0; to = width - 1; }
                    for (int xs = from; xs <= to; xs++)
                    {
                        int x = ((xs % width) + width) % width;
                        int inside = 0;
                        for (int sy = 0; sy < Sub; sy++)
                        {
                            double lat = latTop - (sy + 0.5) / Sub * dLat;
                            double ey = radiusM * (lat - t.LatRad);
                            if (ey * ey > r2) continue;
                            double cosL = Math.Cos(lat);
                            for (int sx = 0; sx < Sub; sx++)
                            {
                                double lon = -Math.PI + (x + (sx + 0.5) / Sub) * dLon;
                                double dl = lon - t.LonRad;
                                dl -= 2.0 * Math.PI * Math.Floor((dl + Math.PI) / (2.0 * Math.PI));
                                double ex = radiusM * cosL * dl;
                                if (ex * ex + ey * ey <= r2) inside++;
                            }
                        }
                        if (inside == 0) continue;
                        double a = inside / (double)(Sub * Sub);
                        share[y * width + x] *= (float)(1.0 - a);
                        if (stage != null && st > stage[y * width + x]) stage[y * width + x] = st;
                    }
                }
            }
            for (int i = 0; i < width * height; i++) share[i] = 1f - share[i];
            return drawn;
        }
    }
}
