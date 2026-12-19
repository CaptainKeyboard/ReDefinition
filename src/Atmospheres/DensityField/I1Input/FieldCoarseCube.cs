using System;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Moisture;

namespace ReDefinition.Atmospheres.DensityField.I1Input
{
    // GF3 THE COARSE FAR LEVEL (global-feed DESIGN 2.4 / 4 GF3, D-GF-1 F9). The same blended I1 values as the near chart (FieldI1Reader.Blend
    // of the same bracket at the same weather UT), outside the chart, in orbit and to the horizon: a cube of 6 faces of N^2 equal-angle
    // texels in the MARCH body frame (PlaceFrame's: z the north pole, x latitude 0 / longitude 0), each face stored with a 1-texel gutter
    // (G = N + 2 texels a side) whose texels are evaluated at THEIR OWN directions on the face's extended plane (F9: a gutter copied from the
    // neighbour face is not the value at the extended position), so the hardware's bilinear read is seamless across face edges. One shader
    // twin: CloudDensityField.cginc FieldCoarseUvw (face of the largest component, u = atan(e1 . d / n . d) 4 / pi, texel ((u + 1) N / 2 + 1)
    // / G). Engine-free; written on the feed's worker after each chart build.
    //   Map (RGBA8): Cu cover, deck cover (Sc + St + Ns), 128, 128 (no domain warp: the warp is read from the chart's map with its repeat
    //     sampler everywhere, CloudFieldDome.cginc FieldAdvQ).
    //   Vert (RGBAHalf): delta_0 = Cu base - the Cu type's base, delta_1 = the deck's, h_eff, Delta = h_real - h_eff (the chart's vertical
    //     map channels; P11's rasters, flat ground without them).
    internal sealed class FieldCoarseCube
    {
        internal const int N = 256, G = N + 2, Faces = 6;
        internal const int TexelsPerFace = G * G;

        // outward axis and the face's tangents (e1 along the texture's u, e2 along v), body frame; twin of the shader's table
        internal static readonly double[,] Axis = { { 1, 0, 0 }, { -1, 0, 0 }, { 0, 1, 0 }, { 0, -1, 0 }, { 0, 0, 1 }, { 0, 0, -1 } };
        internal static readonly double[,] E1 = { { 0, 1, 0 }, { 0, -1, 0 }, { -1, 0, 0 }, { 1, 0, 0 }, { 0, 1, 0 }, { 0, 1, 0 } };
        internal static readonly double[,] E2 = { { 0, 0, 1 }, { 0, 0, 1 }, { 0, 0, 1 }, { 0, 0, 1 }, { -1, 0, 0 }, { 1, 0, 0 } };

        internal readonly byte[] Map = new byte[Faces * TexelsPerFace * 4];
        internal readonly ushort[] Vert = new ushort[Faces * TexelsPerFace * 4];
        // the vertical channels in float (the CPU's bilinear read and the rim row)
        internal readonly float[] VertF = new float[Faces * TexelsPerFace * 4];
        internal double Seconds;
        internal int Version;

        // The equal-angle coordinate of texel k (0 .. G - 1; 0 and G - 1 the gutter, beyond +-1).
        internal static double Coordinate(int k)
        {
            return ((k - 1) + 0.5) / N * 2.0 - 1.0;
        }

        // The unit body-frame direction of texel (face, column i, row j), gutter included.
        internal static Double3 Direction(int face, int i, int j)
        {
            double a = Math.Tan(Math.PI / 4.0 * Coordinate(i)), b = Math.Tan(Math.PI / 4.0 * Coordinate(j));
            var d = new Double3(Axis[face, 0] + a * E1[face, 0] + b * E2[face, 0], Axis[face, 1] + a * E1[face, 1] + b * E2[face, 1],
                Axis[face, 2] + a * E1[face, 2] + b * E2[face, 2]);
            return d.Normalized;
        }

        // The face and the texture coordinates (0 .. 1 over the G texels, texel centres at (k + 0.5) / G) of a body-frame direction (twin
        // FieldCoarseUvw).
        internal static void Uv(Double3 d, out int face, out double s, out double t)
        {
            double ax = Math.Abs(d.X), ay = Math.Abs(d.Y), az = Math.Abs(d.Z);
            if (ax >= ay && ax >= az) face = d.X >= 0 ? 0 : 1;
            else if (ay >= az) face = d.Y >= 0 ? 2 : 3;
            else face = d.Z >= 0 ? 4 : 5;
            double dn = d.X * Axis[face, 0] + d.Y * Axis[face, 1] + d.Z * Axis[face, 2];
            double a = (d.X * E1[face, 0] + d.Y * E1[face, 1] + d.Z * E1[face, 2]) / dn;
            double b = (d.X * E2[face, 0] + d.Y * E2[face, 1] + d.Z * E2[face, 2]) / dn;
            double u = Math.Atan(a) * 4.0 / Math.PI, v = Math.Atan(b) * 4.0 / Math.PI;
            s = ((u + 1.0) * 0.5 * N + 1.0) / G;
            t = ((v + 1.0) * 0.5 * N + 1.0) / G;
        }

        // Writes every texel (gutter included) from the bracket's O3 blend; ground null: flat ground at groundM.
        internal void Build(FieldI1Keyframe a, FieldI1Keyframe b, double weatherUt, double radiusM, FieldType[] types, float groundM,
            FieldI1Reader.Ground ground, int maxThreads, float lvM)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double dk = b.Ut - a.Ut;
            double alpha = Math.Max(0.0, Math.Min(1.0, (weatherUt - a.Ut) / dk));
            double dtA = alpha * dk, dtB = (1.0 - alpha) * dk;
            float baseCu = types[0].BaseM, baseSc = types[1].BaseM;
            Action<int> row = r =>
            {
                int face = r / G, j = r - face * G;
                var s = new float[4];
                for (int i = 0; i < G; i++)
                {
                    double lat, lon;
                    PlaceFrame.LatLonOf(Direction(face, i, j), out lat, out lon);
                    FieldI1Reader.Blend(a, b, alpha, dtA, dtB, lat, lon, radiusM, s);
                    int k = ((face * G + j) * G + i) * 4;
                    Map[k] = I1Layout.UNorm8(Clamp01(s[0]));
                    Map[k + 1] = I1Layout.UNorm8(Clamp01(s[1]));
                    Map[k + 2] = 128;
                    Map[k + 3] = 128;
                    float he = groundM, dd = 0f;
                    if (ground != null)
                    {
                        he = (float)L0CubeSampler.Bilinear(ground.HEff, lat, lon);
                        dd = (float)(L0CubeSampler.Bilinear(ground.RealGround, lat, lon) - he);
                    }
                    VertF[k] = s[2] - baseCu;
                    VertF[k + 1] = s[3] - baseSc;
                    VertF[k + 2] = he;
                    VertF[k + 3] = dd;
                    for (int c = 0; c < 4; c++) Vert[k + c] = RdfGrid.ToHalf(VertF[k + c]);
                }
            };
            if (maxThreads <= 1) for (int r = 0; r < Faces * G; r++) row(r);
            else Parallel.For(0, Faces * G, new ParallelOptions { MaxDegreeOfParallelism = maxThreads }, row);
            GlobalRows(a, b, alpha, dtA, dtB, radiusM, lvM);
            Version++;
            Seconds = watch.Elapsed.TotalSeconds;
        }

        // GF-BUGS-1 item 3 THE PLANET'S COVER ROWS (k20b 20261219-005257 V8: the whole planet from 5 000 km showed a few cloud patches): the
        // area means over the whole body of this build's bracket and UT: the generator's I1 total cover (every genus), the S0 column cover
        // of what the field draws (Cu + the deck Sc + St + Ns, OverlapRule.ColumnCover: D-P20-4 draws no mid or high cloud), and the cube's
        // Cu and deck covers as stored. Over every RowStride-th face texel, weighted by the texel's solid angle on the equal-angle cube
        // (d Omega ~ (1 + a^2)(1 + b^2) / (1 + a^2 + b^2)^1.5 with a, b the face's tangents).
        internal const int RowStride = 4;
        internal double GlobalI1Total = double.NaN, GlobalS0 = double.NaN, GlobalCu = double.NaN, GlobalDeck = double.NaN;

        // the solid angle of face texel (i, j) up to a constant (the equal-angle map's Jacobian)
        internal static double SolidAngleWeight(int i, int j)
        {
            double ta = Math.Tan(Math.PI / 4.0 * Coordinate(i)), tb = Math.Tan(Math.PI / 4.0 * Coordinate(j));
            return (1.0 + ta * ta) * (1.0 + tb * tb) / Math.Pow(1.0 + ta * ta + tb * tb, 1.5);
        }

        private void GlobalRows(FieldI1Keyframe a, FieldI1Keyframe b, double alpha, double dtA, double dtB, double radiusM, float lvM)
        {
            var amount = new float[I1Layout.Genera];
            var baseM = new float[I1Layout.Genera];
            var topM = new float[I1Layout.Genera];
            double wSum = 0.0, tSum = 0.0, sSum = 0.0, cSum = 0.0, dSum = 0.0;
            for (int face = 0; face < Faces; face++)
            for (int j = 1 + RowStride / 2; j <= N; j += RowStride)
            for (int i = 1 + RowStride / 2; i <= N; i += RowStride)
            {
                double w = SolidAngleWeight(i, j);
                double lat, lon, total, s0, cu, deck;
                PlaceFrame.LatLonOf(Direction(face, i, j), out lat, out lon);
                FieldI1Reader.BlendRows(a, b, alpha, dtA, dtB, lat, lon, radiusM, lvM, amount, baseM, topM, out total, out s0, out cu, out deck);
                int k = ((face * G + j) * G + i) * 4;
                wSum += w;
                tSum += w * total;
                sSum += w * s0;
                cSum += w * Map[k] / 255.0;
                dSum += w * Map[k + 1] / 255.0;
            }
            GlobalI1Total = tSum / wSum;
            GlobalS0 = sSum / wSum;
            GlobalCu = cSum / wSum;
            GlobalDeck = dSum / wSum;
        }

        // The bilinear read of the map's covers (Cu, deck, 0..1) at a body-frame direction (the hardware's filter in double; no 8-bit weight
        // emulation).
        internal void SampleMap(Double3 d, out double cu, out double deck)
        {
            int face;
            double s, t;
            Uv(d, out face, out s, out t);
            double gx = s * G - 0.5, gy = t * G - 0.5;
            int i0 = Math.Max(0, Math.Min(G - 2, (int)Math.Floor(gx))), j0 = Math.Max(0, Math.Min(G - 2, (int)Math.Floor(gy)));
            double fx = Math.Max(0.0, Math.Min(1.0, gx - i0)), fy = Math.Max(0.0, Math.Min(1.0, gy - j0));
            cu = deck = 0.0;
            for (int q = 0; q < 4; q++)
            {
                int i = i0 + (q & 1), j = j0 + (q >> 1);
                double w = ((q & 1) == 1 ? fx : 1.0 - fx) * ((q >> 1) == 1 ? fy : 1.0 - fy);
                int k = ((face * G + j) * G + i) * 4;
                cu += w * Map[k] / 255.0;
                deck += w * Map[k + 1] / 255.0;
            }
        }

        // GF-PKG-2 item 1 THE FAR LEVEL'S LIFT (D-GF-3's recorded defect "GF3 lift tiles stop at the chart edge: terrain-lifted cloud beyond
        // the chart is cut"): the march shell is the flat layer's, extended only through the chart's lift tiles (FieldVerticalMap.PrepareLift);
        // beyond the chart nothing extended it, so every cloud whose base offset delta_t (or the terrain band) raises its top above the flat
        // shell was cut there. The cube's largest lift by the SAME material-top bound and the SAME cell rule as PrepareLift (check F5): per
        // bilinear cell of a face (its 2 x 2 texels, the gutter included, so every point the hardware reads lies in one cell) delta_max,
        // min(delta_t - h_eff) and Delta_max over the cell's corners bound the material top anywhere in it (a per-texel triple does not:
        // the bilinear product Delta b_top between two texels can exceed both texel values); the largest over all cells is the lift the
        // shader takes for every point the cube draws (CloudDensityField.cginc FieldLiftAt; _FsCoarseLift.x). 0: no cloud raised.
        internal float MaxLiftM;

        internal void PrepareLift(FieldType[] types, float blendDepthM)
        {
            float h = Math.Max(blendDepthM, TerrainTransform.MinBlendDepthM), max = 0f;
            for (int f = 0; f < Faces; f++)
            for (int j = 0; j < G - 1; j++)
            for (int i = 0; i < G - 1; i++)
            {
                for (int t = 0; t < 2 && t < types.Length; t++)
                {
                    float hi = types[t].TopM + 0.5f * types[t].BandM, dMax = float.MinValue, dhMin = float.MaxValue, dlMax = float.MinValue;
                    for (int q = 0; q < 4; q++)
                    {
                        int k = ((f * G + j + (q >> 1)) * G + i + (q & 1)) * 4;
                        float dt = VertF[k + t];
                        dMax = Math.Max(dMax, dt);
                        dhMin = Math.Min(dhMin, dt - VertF[k + 2]);
                        dlMax = Math.Max(dlMax, VertF[k + 3]);
                    }
                    float bTop = Math.Max(0f, 1f - (hi + dhMin) / h);
                    float shift = dMax + Math.Max(0f, dlMax) * bTop;
                    if (shift > 0f) max = Math.Max(max, (hi - types[t].TopM) + shift);
                }
            }
            MaxLiftM = max;
        }

        // GF-PKG-2 item 1: the bilinear read of the vertical channels (delta_0, delta_1, h_eff, Delta) at a body-frame direction (into[0..3]).
        internal void SampleVert(Double3 d, float[] into)
        {
            int face;
            double s, t;
            Uv(d, out face, out s, out t);
            double gx = s * G - 0.5, gy = t * G - 0.5;
            int i0 = Math.Max(0, Math.Min(G - 2, (int)Math.Floor(gx))), j0 = Math.Max(0, Math.Min(G - 2, (int)Math.Floor(gy)));
            double fx = Math.Max(0.0, Math.Min(1.0, gx - i0)), fy = Math.Max(0.0, Math.Min(1.0, gy - j0));
            for (int c = 0; c < 4; c++) into[c] = 0f;
            for (int q = 0; q < 4; q++)
            {
                int i = i0 + (q & 1), j = j0 + (q >> 1);
                double w = ((q & 1) == 1 ? fx : 1.0 - fx) * ((q >> 1) == 1 ? fy : 1.0 - fy);
                int k = ((face * G + j) * G + i) * 4;
                for (int c = 0; c < 4; c++) into[c] += (float)(w * VertF[k + c]);
            }
        }

        // GF3 Done "mean |chart - cube| in the rim < 2/255": over the chart map's texels within rimM of its edge (every stride-th), the mean
        // of max(|Cu_chart - Cu_cube|, |deck_chart - deck_cube|) at the texel's direction.
        internal double RimDifference(FieldWeatherMap map, PlaceFrame place, double rimM, int stride = 4)
        {
            double sum = 0.0;
            int n = 0;
            int rim = (int)Math.Ceiling(rimM / map.TexelM);
            for (int j = 0; j < map.Ny; j += stride)
            for (int i = 0; i < map.Nx; i += stride)
            {
                int edge = Math.Min(Math.Min(i, map.Nx - 1 - i), Math.Min(j, map.Ny - 1 - j));
                if (edge >= rim) continue;
                double x = map.OriginXM + (i + 0.5) * map.TexelM, y = map.OriginYM + (j + 0.5) * map.TexelM;
                double cu, deck;
                SampleMap(place.Inverse(x, y), out cu, out deck);
                int k = (j * map.Nx + i) * 4;
                sum += Math.Max(Math.Abs(map.Rgba[k] / 255.0 - cu), Math.Abs(map.Rgba[k + 1] / 255.0 - deck));
                n++;
            }
            return n > 0 ? sum / n : double.NaN;
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }
    }
}
