using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.Atmospheres.Sites
{
    // One genus' record as the site build reads it (amount, base m, top m, kappa 1/m): the CloudSites.cginc record float4.
    internal struct SiteRecord
    {
        internal float Amount, BaseM, TopM, Kappa;
    }

    // The weather state's record map of one genus as the GPU holds it (one RGBAHalf slice of I1 keyframe A, texel centres at (i + 1/2)
    // texels, values half-rounded), read by EXPLICIT float bilinear (S0 P04c, DECISIONS D3-P04b): the twin of CloudSitesRecordBilinear in
    // CloudSites.cginc (4 loads, clamp at the edges, the same lerp order). The site build decides activity and shape from this read, on the
    // GPU and in the twin; the hardware filter (8-bit sub-texel weights) is never used for it.
    internal sealed class SiteRecordMap
    {
        internal readonly float OriginXM, OriginYM;
        // 1 / texel as the float the GPU receives (_SiteRecordMap.z); the read multiplies by it.
        internal readonly float InvTexel;
        internal readonly float TexelM;
        internal readonly int Nx, Ny;
        // [texel * 4]: amount, base, top, kappa (half-rounded).
        internal readonly float[] Rgba;

        internal SiteRecordMap(float[] rgba, float originXM, float originYM, float texelM, int nx, int ny)
        {
            if (rgba == null || rgba.Length != nx * ny * 4)
                throw new ArgumentException("nx x ny x 4 values", "rgba");
            Rgba = rgba;
            OriginXM = originXM;
            OriginYM = originYM;
            TexelM = texelM;
            InvTexel = 1f / texelM;
            Nx = nx;
            Ny = ny;
        }

        // Explicit float bilinear at (x, y): g = (xy - origin) / texel - 1/2, the 2 x 2 texels at floor(g) (clamped), r0 = t00 + fx (t10 -
        // t00), r1 = t01 + fx (t11 - t01), r = r0 + fy (r1 - r0).
        internal SiteRecord Record(float x, float y)
        {
            float gx = (x - OriginXM) * InvTexel - 0.5f, gy = (y - OriginYM) * InvTexel - 0.5f;
            float ix = (float)Math.Floor(gx), iy = (float)Math.Floor(gy);
            float fx = gx - ix, fy = gy - iy;
            int ax = Clamp((int)ix, Nx - 1), ay = Clamp((int)iy, Ny - 1);
            int bx = Clamp((int)ix + 1, Nx - 1), by = Clamp((int)iy + 1, Ny - 1);
            int t00 = (ay * Nx + ax) * 4, t10 = (ay * Nx + bx) * 4, t01 = (by * Nx + ax) * 4, t11 = (by * Nx + bx) * 4;
            return new SiteRecord
            {
                Amount = Lerp2(t00, t10, t01, t11, 0, fx, fy),
                BaseM = Lerp2(t00, t10, t01, t11, 1, fx, fy),
                TopM = Lerp2(t00, t10, t01, t11, 2, fx, fy),
                Kappa = Lerp2(t00, t10, t01, t11, 3, fx, fy),
            };
        }

        private float Lerp2(int t00, int t10, int t01, int t11, int c, float fx, float fy)
        {
            float r0 = Rgba[t00 + c] + fx * (Rgba[t10 + c] - Rgba[t00 + c]);
            float r1 = Rgba[t01 + c] + fx * (Rgba[t11 + c] - Rgba[t01 + c]);
            return r0 + fy * (r1 - r0);
        }

        private static int Clamp(int i, int hi)
        {
            return i < 0 ? 0 : (i > hi ? hi : i);
        }

        // Paints the map of one genus from a weather-state view at the texel centres, by FieldMaps' rule for one genus (FieldMaps.Records and
        // Fill): where the genus is present, its record (kappa = tau_E / depth_ref x s_v, E-a); texels without it but within 2 x zone + 1
        // (Chebyshev ring search) of a present texel take base / top / kappa of the nearest present one with amount 0, so the bilinear read
        // ramps the amount to 0 and never blends a height with 0; every value half-rounded. A test checks it equals FieldMaps' slice.
        internal static SiteRecordMap Paint(IWeatherStateView view, ScaleSheet sheet, Genus genus, float originXM, float originYM, float texelM,
            int nx, int ny, int zoneTexels)
        {
            var raw = new float[nx * ny * 4];
            var present = new bool[nx * ny];
            for (int j = 0; j < ny; j++)
            {
                for (int i = 0; i < nx; i++)
                {
                    GenusRecord rec = view.At(originXM + (i + 0.5f) * texelM, originYM + (j + 0.5f) * texelM)[genus];
                    if (!(rec.Amount > 0f))
                        continue;
                    int t = j * nx + i;
                    present[t] = true;
                    raw[t * 4] = rec.Amount;
                    raw[t * 4 + 1] = rec.BaseM;
                    raw[t * 4 + 2] = rec.TopM;
                    raw[t * 4 + 3] = rec.DepthM > 0f
                        ? (float)sheet.ExtinctionPerM(rec.TauE / sheet.ReferenceHeightM(rec.DepthM), ExtinctionMedium.CloudMaterial)
                        : 0f;
                }
            }
            var dst = new float[nx * ny * 4];
            int reach = 2 * zoneTexels + 1;
            for (int j = 0; j < ny; j++)
            {
                for (int i = 0; i < nx; i++)
                {
                    int t = j * nx + i;
                    int src = present[t] ? t : Nearest(present, nx, ny, i, j, reach);
                    if (src < 0)
                        continue;
                    dst[t * 4] = present[t] ? HalfPrecision.Round(raw[t * 4]) : 0f;
                    dst[t * 4 + 1] = HalfPrecision.Round(raw[src * 4 + 1]);
                    dst[t * 4 + 2] = HalfPrecision.Round(raw[src * 4 + 2]);
                    dst[t * 4 + 3] = HalfPrecision.Round(raw[src * 4 + 3]);
                }
            }
            return new SiteRecordMap(dst, originXM, originYM, texelM, nx, ny);
        }

        private static int Nearest(bool[] present, int nx, int ny, int i, int j, int reach)
        {
            for (int r = 1; r <= reach; r++)
            {
                for (int dj = -r; dj <= r; dj++)
                {
                    for (int di = -r; di <= r; di++)
                    {
                        if (Math.Max(Math.Abs(di), Math.Abs(dj)) != r)
                            continue;
                        int x = i + di, y = j + dj;
                        if (x < 0 || y < 0 || x >= nx || y >= ny)
                            continue;
                        if (present[y * nx + x])
                            return y * nx + x;
                    }
                }
            }
            return -1;
        }
    }
}
