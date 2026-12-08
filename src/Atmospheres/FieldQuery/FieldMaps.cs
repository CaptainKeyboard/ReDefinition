using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // The 2D maps variant (i) reads per sample (P3-v4 3 "(i) Procedural everywhere. Per sample: I1 (2) + partition (1) + type maps (1) +
    // texture (2 tiles x 2 phases = 4) + knee table (1) = 9 fetches"), in a local east/north frame (the stub's; production is P17's cubed
    // sphere, same fields):
    // - I1 KEYFRAMES A and B: a Texture2DArray each, one RGBAHalf slice per genus = (amount, base m, top m, kappa 1/m), bilinear clamp. Two
    //   keyframes because the advection-aware I1 interpolation samples each keyframe at its own displaced position (P10 O3; P3-CHECK 4).
    //   kappa = tau_E / depth_ref x s_v (F1's rule E-a, as CumulusField); the record is CloudSites.cginc's site record layout (read by
    //   CloudSitesRecordBilinear / SiteRecordMap.Record, explicit float bilinear, S0 P04c).
    // - PARTITION (R8: at most 2 genera per sample): RGHalf, point (Load) = the ids of the two genera of the texel's zone (NoGenus = none).
    //   A genus is listed where it is present within ZoneTexels (Chebyshev) of the texel, the two with the largest amount in the zone; the
    //   listed genus' slices are filled across the zone (dilation: base/top/kappa of the nearest present texel, amount 0), so the bilinear
    //   amount ramps to 0 across a boundary instead of mixing genera. Per-genus slices instead of per-slot channels: a slot channel would mix
    //   two genera under the bilinear filter where neighbouring texels list the pair in another order (own choice).
    // - TYPE MAP: a Texture2DArray, one RGBAHalf slice per genus = (t, 0, 0, 0), t = the genus texture's threshold for the texel's texture
    //   cover (GenusTexture.Threshold), bilinear clamp; derived from keyframe A and B's mean amount (P3-v4 6 "S/type maps"; built on the CPU
    //   here, on the GPU in production at 0.17 ms per the plan row).
    // A sample with one genus reads 2 + 1 + 1 (+ 4 texture + 1 knee) = 9; with two genera 13 (2 + 1 per extra genus' I1 and type slices,
    // + 1 knee), as P3-CHECK 4 counted.
    internal sealed class FieldMaps
    {
        internal const int NoGenus = 15;
        internal const int Slices = WeatherTexel.GenusCount;

        internal readonly float OriginXM, OriginYM, TexelM;
        internal readonly int Nx, Ny;
        internal readonly int ZoneTexels;
        // [slice][texel * 4], half-rounded.
        internal readonly float[][] KeyA = new float[Slices][];
        internal readonly float[][] KeyB = new float[Slices][];
        internal readonly float[][] Type = new float[Slices][];
        // [texel * 2]: id0, id1.
        internal readonly float[] Partition;
        // Texels where more than two genera were present in the zone (R8 dropped the smallest).
        internal int DroppedTexels;

        private FieldMaps(float x0, float y0, float texelM, int nx, int ny, int zone)
        {
            OriginXM = x0;
            OriginYM = y0;
            TexelM = texelM;
            Nx = nx;
            Ny = ny;
            ZoneTexels = zone;
            Partition = new float[nx * ny * 2];
            for (int s = 0; s < Slices; s++)
            {
                KeyA[s] = new float[nx * ny * 4];
                KeyB[s] = new float[nx * ny * 4];
                Type[s] = new float[nx * ny * 4];
            }
        }

        internal float CentreX(int i)
        {
            return OriginXM + (i + 0.5f) * TexelM;
        }

        internal float CentreY(int j)
        {
            return OriginYM + (j + 0.5f) * TexelM;
        }

        // Builds the maps over nx x ny texels of texelM from (x0, y0) for two keyframes (the same view twice for a static state); genera
        // without a GenusTexture are not drawn by variant (i) and never listed.
        internal static FieldMaps Build(IWeatherStateView keyA, IWeatherStateView keyB, ScaleSheet sheet, GenusTexture[] genera, float x0,
            float y0, float texelM, int nx, int ny, int zoneTexels)
        {
            if (genera == null || genera.Length != Slices)
                throw new ArgumentException("one entry per genus (null = not drawn)", "genera");
            var m = new FieldMaps(x0, y0, texelM, nx, ny, zoneTexels);
            float[][] rawA = m.Records(keyA, sheet, genera);
            float[][] rawB = m.Records(keyB, sheet, genera);
            var present = new bool[Slices][];
            for (int g = 0; g < Slices; g++)
            {
                present[g] = new bool[nx * ny];
                for (int i = 0; i < nx * ny; i++)
                    present[g][i] = rawA[g][i * 4] > 0f || rawB[g][i * 4] > 0f;
            }

            for (int j = 0; j < ny; j++)
            {
                for (int i = 0; i < nx; i++)
                {
                    int t = j * nx + i;
                    int best0 = NoGenus, best1 = NoGenus;
                    float a0 = 0f, a1 = 0f;
                    int listed = 0;
                    for (int g = 0; g < Slices; g++)
                    {
                        if (genera[g] == null)
                            continue;
                        float a = m.ZoneMaxAmount(rawA[g], rawB[g], present[g], i, j);
                        if (!(a > 0f))
                            continue;
                        listed++;
                        if (a > a0)
                        {
                            best1 = best0;
                            a1 = a0;
                            best0 = g;
                            a0 = a;
                        }
                        else if (a > a1)
                        {
                            best1 = g;
                            a1 = a;
                        }
                    }
                    if (listed > 2)
                        m.DroppedTexels++;
                    m.Partition[t * 2] = best0;
                    m.Partition[t * 2 + 1] = best1;
                }
            }

            for (int g = 0; g < Slices; g++)
            {
                if (genera[g] == null)
                    continue;
                m.Fill(rawA[g], present[g], m.KeyA[g]);
                m.Fill(rawB[g], present[g], m.KeyB[g]);
                for (int t = 0; t < nx * ny; t++)
                {
                    float amount = 0.5f * (m.KeyA[g][t * 4] + m.KeyB[g][t * 4]);
                    m.Type[g][t * 4] = HalfPrecision.Round(genera[g].Threshold(genera[g].TextureCover(amount)));
                }
            }
            return m;
        }

        private float[][] Records(IWeatherStateView view, ScaleSheet sheet, GenusTexture[] genera)
        {
            var r = new float[Slices][];
            for (int g = 0; g < Slices; g++)
                r[g] = new float[Nx * Ny * 4];
            for (int j = 0; j < Ny; j++)
            {
                for (int i = 0; i < Nx; i++)
                {
                    WeatherTexel w = view.At(CentreX(i), CentreY(j));
                    int t = j * Nx + i;
                    for (int g = 0; g < Slices; g++)
                    {
                        if (genera[g] == null)
                            continue;
                        GenusRecord rec = w.Genera[g];
                        if (!(rec.Amount > 0f))
                            continue;
                        r[g][t * 4] = rec.Amount;
                        r[g][t * 4 + 1] = rec.BaseM;
                        r[g][t * 4 + 2] = rec.TopM;
                        r[g][t * 4 + 3] = rec.DepthM > 0f
                            ? (float)sheet.ExtinctionPerM(rec.TauE / sheet.ReferenceHeightM(rec.DepthM), ExtinctionMedium.CloudMaterial)
                            : 0f;
                    }
                }
            }
            return r;
        }

        private float ZoneMaxAmount(float[] a, float[] b, bool[] present, int i, int j)
        {
            float best = 0f;
            for (int dj = -ZoneTexels; dj <= ZoneTexels; dj++)
            {
                int y = j + dj;
                if (y < 0 || y >= Ny)
                    continue;
                for (int di = -ZoneTexels; di <= ZoneTexels; di++)
                {
                    int x = i + di;
                    if (x < 0 || x >= Nx)
                        continue;
                    int t = y * Nx + x;
                    if (present[t])
                        best = Math.Max(best, Math.Max(a[t * 4], b[t * 4]));
                }
            }
            return best;
        }

        // Copies the records, half-rounded; texels without the genus but within 2 x zone of it take base/top/kappa of the nearest present
        // texel (ring search) with amount 0, so the filter never blends a height with 0.
        private void Fill(float[] raw, bool[] present, float[] dst)
        {
            int reach = 2 * ZoneTexels + 1;
            for (int j = 0; j < Ny; j++)
            {
                for (int i = 0; i < Nx; i++)
                {
                    int t = j * Nx + i;
                    int src = present[t] ? t : Nearest(present, i, j, reach);
                    if (src < 0)
                        continue;
                    dst[t * 4] = present[t] ? HalfPrecision.Round(raw[t * 4]) : 0f;
                    dst[t * 4 + 1] = HalfPrecision.Round(raw[src * 4 + 1]);
                    dst[t * 4 + 2] = HalfPrecision.Round(raw[src * 4 + 2]);
                    dst[t * 4 + 3] = HalfPrecision.Round(raw[src * 4 + 3]);
                }
            }
        }

        private int Nearest(bool[] present, int i, int j, int reach)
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
                        if (x < 0 || y < 0 || x >= Nx || y >= Ny)
                            continue;
                        if (present[y * Nx + x])
                            return y * Nx + x;
                    }
                }
            }
            return -1;
        }

        // Keyframe A's slice of a genus as the site build reads it (S0 P04c: explicit float bilinear, SiteRecordMap.Record; the GPU reads
        // the same slice of _FqKeyA with CloudSitesRecordBilinear).
        internal SiteRecordMap SiteRecords(Genus genus)
        {
            return new SiteRecordMap(KeyA[(int)genus], OriginXM, OriginYM, TexelM, Nx, Ny);
        }

        // Point load of the partition at a position (nearest texel, clamped): the twin of Texture2D.Load.
        internal void PartitionAt(float x, float y, out int id0, out int id1)
        {
            int i = ClampI((int)Math.Floor((x - OriginXM) / TexelM), Nx - 1);
            int j = ClampI((int)Math.Floor((y - OriginYM) / TexelM), Ny - 1);
            int t = j * Nx + i;
            id0 = (int)Partition[t * 2];
            id1 = (int)Partition[t * 2 + 1];
        }

        // Bilinear clamp sample of one slice (texel centres at (i + 1/2) texels): the twin of SampleLevel(lod 0) on the array.
        internal void Bilinear(float[] slice, float x, float y, float[] o)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
            float fx = gx - x0, fy = gy - y0;
            o[0] = o[1] = o[2] = o[3] = 0f;
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                int t = ClampI(y0 + dy, Ny - 1) * Nx + ClampI(x0 + dx, Nx - 1);
                float w = (dx == 0 ? 1f - fx : fx) * (dy == 0 ? 1f - fy : fy);
                for (int c = 0; c < 4; c++)
                    o[c] += w * slice[t * 4 + c];
            }
        }

        private static int ClampI(int i, int hi)
        {
            return i < 0 ? 0 : (i > hi ? hi : i);
        }
    }
}
