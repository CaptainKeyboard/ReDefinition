using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 3 (b, e) THE CHAIN READ'S CPU TWIN (engine-free; GPU twin CloudDensityField.cginc FieldWeather / FieldChainBound and
    // CloudFieldDome.cginc FieldChainCellExit; DESIGN-GPU-FIELD rev 3 3.1 / 3.3, D-GF-19). The weather source of DensityFieldSlice (and of
    // FieldVerticalMap's light-volume frame): the chain's levels l 0 .. Levels - 1 as half-precision texels (Cover: Cu amount, deck amount,
    // total cover, precip; Height: premultiplied Cu base, deck base, deck top, 0), level 0 FieldChainBake's layout (N interior + Gutter a
    // side), every further level the box mean of the one below rounded to half (the GPU's GenerateMips on ARGBHalf). The read is the GPU's:
    // the chart point (x, y) through the place frame (PlaceFrame.Inverse, float) into the L0 frame, the face and its equal-angle coordinates,
    // the level lambda = clamp(log2(k wF / L0 texel), 0, Levels - 1) (k = ReadK 2.6, 8 in the light fill; D-GF-58) and the hardware trilinear (bilinear per level, then the level lerp; with
    // WeightBits the weights quantised as the sampler's). Two fills: FromBake (FieldChainBake.Texel over every level-0 texel, the game's
    // chain twin) and FromFunction (an analytic weather per direction, the synthetic tests and the player's stub field). The texels are
    // public (Cover / Height per level) so a host uploads them bit for bit (FieldChainUpload).
    internal sealed class FieldChainRead
    {
        // [CLAUDE] the probe distance of the ray's uv velocity (twin FS_CHAIN_PROBE_M)
        internal const float ProbeM = 100f;
        // [CLAUDE] the edge metric's lower bound of the equal-angle face (the shortest texel side relative to the centre's, 1 / sqrt 2)
        internal const double FaceMetricLow = 0.7071;

        internal readonly int N, Levels;
        // per level: 6 slices of Side(l)^2 texels, 4 halves each, [((slice * s + y) * s + x) * 4 + c]
        internal readonly ushort[][] Cover, Height;
        // the place frame (PlaceFrame / MarchConstants.PlaceLat) and the L0 rows over (a, e, pz)
        internal float Lat0, RLon, RLat;
        internal readonly float[] M = new float[9];
        // the types' BaseM (m)
        internal float Base0, Base1;
        // the level-0 texel's lower-bound length (m), the far read's ReadKNow / the L0 texel (1 / m) and the production rule's ProductionK /
        // the L0 texel (1 / m): _FsChainSize.z, _FsChain.w, _FsChainBase.z
        internal float TexelLowM, LambdaPerM, LambdaPerM8;

        // D-GF-58 A (ORBIT-FINER-DESIGN 1, its check F1 / F2 / F3 / F7) THE LEVEL RULE. The read texel is s = max(ReadK w, min(ProductionK w, L0)):
        // where ProductionK w <= L0 (w <= 230 m on Kerbin) s = 8 w, the owner's k_px 8 rule (D-GF-12 (1)) wherever it selects levels < 0; beyond,
        // ReadK pixels per texel. While the chain has no level < 0 both branches clamp to lambda = max(0, log2(ReadK w / L0)), so LambdaPerM =
        // ReadK / L0 texel. ReadK 2.6 = 2^1.375: under the brilinear band (finer level alone up to a fraction 0.375) the read texel stays
        // >= 2 px (2.0 - 3.4 px); k 2 went to 1.54 px (check F2). Fallback 4 (shimmer at cover edges in the pan).
        // The light volume's fill keeps lambda_8 (check F1: its coarse cascades exist in every flight pose; DensityFieldSlice.FillQuery, GPU
        // g_fsLightQuery), and GPF-3's production selection, priority, rings and the l0* region stay on lambda_8 (check F3; ProductionLambda).
        // Both constants live outside the FieldTables hash (namespace DensityField.Chain): a read rule, not a table input.
        internal const float ProductionK = 8f;
        internal const float ReadK = 8f; // ISOLATION RUN (A off) - was 2.6f
        // MEASUREMENT (D-GF-58, the WeatherPlayer's timing triple k 8 / 4 / 2.6): NaN = ReadK
        internal static float ReadKOverride = float.NaN;

        internal static float ReadKNow { get { return float.IsNaN(ReadKOverride) ? ReadK : ReadKOverride; } }

        // the production rule's level lambda_8 = log2(ProductionK wF / L0 texel), unclamped (GPF-3: refined levels l < 0 where it is negative;
        // l0* where it is < 2): the selection key D-GF-12 (1) budgets, never the read's lambda
        internal static double ProductionLambda(double wF, double texelM)
        {
            return Math.Log(Math.Max(ProductionK * wF / texelM, 1e-12), 2.0);
        }
        // GPU filter emulation (WaveletNoiseTile.Quantise; 0 = exact)
        internal int WeightBits;
        internal bool WeightRound = true;
        // GPF-1 item 4: the terrain chain and the lift max chain on this chain's layout (null: no terrain, the flat field)
        internal FieldTerrainChain Ground;

        private FieldChainRead(int n)
        {
            N = n;
            Levels = FieldChainBake.Levels;
            Cover = new ushort[Levels][];
            Height = new ushort[Levels][];
            for (int l = 0; l < Levels; l++)
            {
                int s = Side(l);
                Cover[l] = new ushort[6 * s * s * 4];
                Height[l] = new ushort[6 * s * s * 4];
            }
        }

        internal int Side(int l) { return FieldChainBake.Size(N) >> l; }

        // ---------------------------------------------------------------- fills

        // An analytic weather: fill(x, y, z, cover4, height4) at the unit L0-frame direction of every level-0 texel (gutter included).
        internal static FieldChainRead FromFunction(int n, Action<double, double, double, double[], double[]> fill)
        {
            var r = new FieldChainRead(n);
            var c = new double[4];
            var h = new double[4];
            int s = r.Side(0);
            for (int f = 0; f < 6; f++)
            for (int j = 0; j < s; j++)
            for (int i = 0; i < s; i++)
            {
                double x, y, z;
                FieldChainBake.Direction(n, f, i, j, out x, out y, out z);
                Array.Clear(c, 0, 4);
                Array.Clear(h, 0, 4);
                fill(x, y, z, c, h);
                r.Put0(f, i, j, c, h);
            }
            r.BuildMips();
            return r;
        }

        // A chart weather on the chain (the player's stub field; synthetic tests): every texel's direction carried into the place's chart
        // (PlaceFrame.Chart), the map's covers there (its bilinear read, clamped at the map's edge) and the bases BaseM + the vertical map's
        // delta channels (0 without one). The chain's frame is set to the place.
        internal static FieldChainRead FromChart(FieldWeatherMap map, Terrain.FieldVerticalMap vm, PlaceFrame place, int n, float base0, float base1)
        {
            var m4 = new float[4];
            var v4 = new float[4];
            FieldChainRead r = FromFunction(n, (x, y, z, c, h) =>
            {
                double cx, cy, cz;
                place.Chart(new Double3(x, z, y) * place.RadiusM, out cx, out cy, out cz);
                map.Sample((float)cx, (float)cy, m4);
                float d0 = 0f, d1 = 0f;
                if (vm != null)
                {
                    vm.Sample((float)cx, (float)cy, v4);
                    d0 = v4[0];
                    d1 = v4[1];
                }
                c[0] = m4[0];
                c[1] = m4[1];
                h[0] = m4[0] * (base0 + d0);
                h[1] = m4[1] * (base1 + d1);
            });
            r.SetFrame(place, base0, base1);
            return r;
        }

        // The game chain's twin: FieldChainBake.Texel over every level-0 texel of the bracket (a, b) at alpha.
        internal static FieldChainRead FromBake(FieldChainBake.Fields a, FieldChainBake.Fields b, double alpha, double dtA, double dtB, double radiusM,
            int n)
        {
            var r = new FieldChainRead(n);
            var c = new double[4];
            var h = new double[4];
            int s = r.Side(0);
            for (int f = 0; f < 6; f++)
            for (int j = 0; j < s; j++)
            for (int i = 0; i < s; i++)
            {
                FieldChainBake.Texel(a, b, alpha, dtA, dtB, radiusM, n, f, i, j, c, h);
                r.Put0(f, i, j, c, h);
            }
            r.BuildMips();
            return r;
        }

        // Given texels (every level, this layout; e.g. a GPU chain read back): the lift pass's parity input
        internal static FieldChainRead FromTexels(int n, ushort[][] cover, ushort[][] height)
        {
            var r = new FieldChainRead(n);
            for (int l = 0; l < r.Levels; l++)
            {
                Array.Copy(cover[l], r.Cover[l], r.Cover[l].Length);
                Array.Copy(height[l], r.Height[l], r.Height[l].Length);
            }
            return r;
        }

        private void Put0(int f, int i, int j, double[] c, double[] h)
        {
            int s = Side(0), k = ((f * s + j) * s + i) * 4;
            for (int q = 0; q < 4; q++)
            {
                Cover[0][k + q] = HalfPrecision.ToBits((float)c[q]);
                Height[0][k + q] = HalfPrecision.ToBits((float)h[q]);
            }
        }

        private void BuildMips()
        {
            for (int l = 1; l < Levels; l++)
            {
                Box(Cover[l - 1], Cover[l], Side(l - 1));
                Box(Height[l - 1], Height[l], Side(l - 1));
            }
        }

        private static void Box(ushort[] src, ushort[] dst, int s)
        {
            int d = s / 2;
            for (int f = 0; f < 6; f++)
            for (int j = 0; j < d; j++)
            for (int i = 0; i < d; i++)
            for (int q = 0; q < 4; q++)
            {
                float sum = 0f;
                for (int dj = 0; dj < 2; dj++)
                for (int di = 0; di < 2; di++)
                    sum += HalfPrecision.FromBits(src[((f * s + 2 * j + dj) * s + 2 * i + di) * 4 + q]);
                dst[((f * d + j) * d + i) * 4 + q] = HalfPrecision.ToBits(0.25f * sum);
            }
        }

        // ---------------------------------------------------------------- the frame

        // The place frame of the march (PlaceFrame; MarchConstants' PlaceLat = (lat0, R cos lat0, R)) and the types' BaseM; the uniforms'
        // numbers (FieldChainBinding.Uniforms). The rows map (a, e, pz) along Meridian / East / Pole into L0 (x, y, z) = body (X, Z, Y). The
        // edge metric is taken at R (the field's samples lie above the sea's sphere; a ball there is shorter than at any higher radius).
        internal void SetFrame(PlaceFrame place, float base0, float base1)
        {
            Lat0 = (float)place.LatitudeRad;
            RLon = (float)(place.RadiusM * Math.Cos(place.LatitudeRad));
            RLat = (float)place.RadiusM;
            FrameRows(place, M);
            Base0 = base0;
            Base1 = base1;
            double texel = 0.5 * Math.PI * place.RadiusM / N;
            TexelLowM = (float)(place.RadiusM * 0.5 * Math.PI / N * FaceMetricLow);
            LambdaPerM = (float)(ReadKNow / texel);
            LambdaPerM8 = (float)(ProductionK / texel);
        }

        // the rows _FsChainM0..2 (xyz) of a place frame
        internal static void FrameRows(PlaceFrame p, float[] m9)
        {
            m9[0] = (float)p.Meridian.X;
            m9[1] = (float)p.East.X;
            m9[2] = (float)p.Pole.X;
            m9[3] = (float)p.Meridian.Z;
            m9[4] = (float)p.East.Z;
            m9[5] = (float)p.Pole.Z;
            m9[6] = (float)p.Meridian.Y;
            m9[7] = (float)p.East.Y;
            m9[8] = (float)p.Pole.Y;
        }

        // the chart point's texture coordinates (twin FieldChainUvw)
        internal void Uvw(float x, float y, out float u, out float v, out int face)
        {
            float lon = x / Math.Max(RLon, 1f), lat = Lat0 + y / Math.Max(RLat, 1f);
            float sl = (float)Math.Sin(lon), cl = (float)Math.Cos(lon), sp = (float)Math.Sin(lat), cp = (float)Math.Cos(lat);
            float a = cp * cl, e = cp * sl, pz = sp;
            float dx = M[0] * a + M[1] * e + M[2] * pz, dy = M[3] * a + M[4] * e + M[5] * pz, dz = M[6] * a + M[7] * e + M[8] * pz;
            DirUvw(N, dx, dy, dz, out u, out v, out face);
        }

        // an L0-frame direction's texture coordinates on a chain of n interior texels (the second half of FieldChainUvw)
        internal static void DirUvw(int n, float dx, float dy, float dz, out float u, out float v, out int face)
        {
            float ax = Math.Abs(dx), ay = Math.Abs(dy), az = Math.Abs(dz), dn, p, q;
            if (ax >= ay && ax >= az)
            {
                face = dx >= 0f ? 0 : 1;
                dn = ax;
                p = dx >= 0f ? -dz : dz;
                q = dy;
            }
            else if (ay >= az)
            {
                face = dy >= 0f ? 2 : 3;
                dn = ay;
                p = dx;
                q = dy >= 0f ? -dz : dz;
            }
            else
            {
                face = dz >= 0f ? 4 : 5;
                dn = az;
                p = dz >= 0f ? dx : -dx;
                q = dy;
            }
            dn = Math.Max(dn, 1e-6f);
            float fu = (float)Math.Atan(p / dn) * (4f / (float)Math.PI), fv = (float)Math.Atan(q / dn) * (4f / (float)Math.PI);
            float size = FieldChainBake.Size(n);
            u = (FieldChainBake.Gutter + (fu + 1f) * 0.5f * n) / size;
            v = (FieldChainBake.Gutter + (fv + 1f) * 0.5f * n) / size;
        }

        // GPF-1 (D-GF-28) THE PROBE'S POINT READ: the Cu and deck covers at an L0-frame direction from level 0 of a read-back cover texture
        // (6 slices of Size(n)^2 RGBAHalf texels, [((slice * s + y) * s + x) * 4 + c]): the field's bilinear at level 0, clamped, cut as
        // the read (FieldWeather at lambda 0)
        internal static void CoverAt(ushort[] level0, int n, double dx, double dy, double dz, out float cu, out float deck)
        {
            float total;
            CoverAt(level0, n, dx, dy, dz, out cu, out deck, out total);
        }

        // the same and the generator's total cover (channel z, every genus under the overlap rule; D-GF-31 V8 diagnosis)
        internal static void CoverAt(ushort[] level0, int n, double dx, double dy, double dz, out float cu, out float deck, out float total)
        {
            float u, v;
            int face;
            DirUvw(n, (float)dx, (float)dy, (float)dz, out u, out v, out face);
            int s = FieldChainBake.Size(n);
            float gx = u * s - 0.5f, gy = v * s - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = gx - i0, fy = gy - j0, c0 = 0f, c1 = 0f, c2 = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(s - 1, i0 + di)), j = Math.Max(0, Math.Min(s - 1, j0 + dj));
                float w = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                int k = ((face * s + j) * s + i) * 4;
                c0 += w * HalfPrecision.FromBits(level0[k]);
                c1 += w * HalfPrecision.FromBits(level0[k + 1]);
                c2 += w * HalfPrecision.FromBits(level0[k + 2]);
            }
            cu = Cut(Clamp01(c0));
            deck = Cut(Clamp01(c1));
            total = Clamp01(c2);
        }

        // the read's level (twin FieldChainLambda): ReadK per texel, lambda_8 during the light volume's fill (D-GF-58 F1)
        internal float Lambda(float wF)
        {
            double l = Math.Log(Math.Max(wF * (DensityFieldSlice.FillQuery ? LambdaPerM8 : LambdaPerM), 1e-6f), 2.0);
            return (float)Math.Max(0.0, Math.Min(Levels - 1, l));
        }

        // D-GF-34 BRILINEAR READ (DESIGN-GPU-FIELD risk 2 lever "brilinear band"): the sample reads ONE level except in a band of
        // BrilinearBand levels around the half step between two levels, where it blends linearly (the read stays inside floor .. ceil of
        // lambda, so the bound's levels still hold); at grid L0 512 most samples sat between two levels and paid two fetches per texture
        internal const float BrilinearBand = 0.25f;

        internal static float ReadLevel(float lam)
        {
            float f = (float)Math.Floor(lam);
            float t = (lam - f - 0.5f) / BrilinearBand + 0.5f;
            return f + (t < 0f ? 0f : (t > 1f ? 1f : t));
        }

        // ---------------------------------------------------------------- the read

        // Cu cover, deck cover, delta_0, delta_1 at chart (x, y) and footprint wF (twin FieldWeather)
        internal void Sample(float x, float y, float wF, float[] out4)
        {
            float u, v;
            int face;
            Uvw(x, y, out u, out v, out face);
            SampleUv(face, u, v, wF, out4);
        }

        // the same at texture coordinates (u, v) of a face (the gate tests' direct read of a cover block)
        internal void SampleUv(int face, float u, float v, float wF, float[] out4)
        {
            float lam = ReadLevel(Lambda(wF));
            int l0 = (int)Math.Floor(lam);
            float fl = WeightBits > 0 ? WaveletNoiseTile.Quantise(lam - l0, WeightBits, WeightRound) : lam - l0;
            float c0 = 0f, c1 = 0f, h0 = 0f, h1 = 0f;
            Bilinear(l0, face, u, v, 1f - fl, ref c0, ref c1, ref h0, ref h1);
            if (fl > 0f && l0 + 1 < Levels) Bilinear(l0 + 1, face, u, v, fl, ref c0, ref c1, ref h0, ref h1);
            out4[0] = Cut(Clamp01(c0));
            out4[1] = Cut(Clamp01(c1));
            out4[2] = c0 > 0f ? h0 / c0 - Base0 : 0f;
            out4[3] = c1 > 0f ? h1 / c1 - Base1 : 0f;
        }

        private void Bilinear(int l, int face, float u, float v, float weight, ref float c0, ref float c1, ref float h0, ref float h1)
        {
            int s = Side(l);
            float gx = u * s - 0.5f, gy = v * s - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = WaveletNoiseTile.Quantise(gx - i0, WeightBits, WeightRound), fy = WaveletNoiseTile.Quantise(gy - j0, WeightBits, WeightRound);
            ushort[] cv = Cover[l], hv = Height[l];
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(s - 1, i0 + di)), j = Math.Max(0, Math.Min(s - 1, j0 + dj));
                float w = weight * (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                int k = ((face * s + j) * s + i) * 4;
                c0 += w * HalfPrecision.FromBits(cv[k]);
                c1 += w * HalfPrecision.FromBits(cv[k + 1]);
                h0 += w * HalfPrecision.FromBits(hv[k]);
                h1 += w * HalfPrecision.FromBits(hv[k + 1]);
            }
        }

        // ---------------------------------------------------------------- the cell's bounds (twin FieldChainBound)

        // hi / lo the covers' max / min per type, dLo / dHi the deltas' over the texels with amount > 0 (+-infinity where none), edgeM the
        // ball the sample can move in, l0 / l1 the levels: every level the read can touch, floor(ReadLevel(lambda(wF))) ..
        // ceil(ReadLevel(lambda(wFar))) (ReadLevel is monotonic; gf-overcast: was floor .. ceil of lambda, one level more outside the band),
        // four texels each.
        internal void Bound(float x, float y, float wF, float wFar, float[] hi, float[] lo, float[] dLo, float[] dHi, out float edgeM, out int l0,
            out int l1)
        {
            float u, v;
            int face;
            Uvw(x, y, out u, out v, out face);
            l0 = (int)Math.Floor(ReadLevel(Lambda(wF)));
            l1 = (int)Math.Ceiling(ReadLevel(Lambda(wFar)));
            for (int t = 0; t < 2; t++)
            {
                hi[t] = 0f;
                lo[t] = 1f;
                dLo[t] = float.PositiveInfinity;
                dHi[t] = float.NegativeInfinity;
            }
            float size = FieldChainBake.Size(N);
            float px = u * size - FieldChainBake.Gutter, py = v * size - FieldChainBake.Gutter;
            float fd = Math.Min(Math.Min(px, N - px), Math.Min(py, N - py));
            edgeM = Math.Max(fd, 0f) * TexelLowM;
            for (int l = l0; l <= l1; l++)
            {
                int s = Side(l);
                float gx = u * s - 0.5f, gy = v * s - 0.5f;
                int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
                float fx = gx - i0, fy = gy - j0;
                edgeM = Math.Min(edgeM, Math.Min(Math.Min(fx, 1f - fx), Math.Min(fy, 1f - fy)) * TexelLowM * (1 << l));
                for (int k = 0; k < 4; k++)
                {
                    int at = ((face * s + j0 + (k >> 1)) * s + i0 + (k & 1)) * 4;
                    for (int t = 0; t < 2; t++)
                    {
                        float c = HalfPrecision.FromBits(Cover[l][at + t]), a = Clamp01(c);
                        hi[t] = Math.Max(hi[t], a);
                        lo[t] = Math.Min(lo[t], a);
                        if (c > 0f)
                        {
                            float d = HalfPrecision.FromBits(Height[l][at + t]) / c - (t == 0 ? Base0 : Base1);
                            dLo[t] = Math.Min(dLo[t], d);
                            dHi[t] = Math.Max(dHi[t], d);
                        }
                    }
                }
            }
        }

        // The empty cell's exit (twin FieldChainCellExit): along the ray with chart velocity (vx, vy), tol the chart's scale tolerance (m/m).
        internal float CellExit(float x, float y, float vx, float vy, float tol, float edgeM, int l0, int l1)
        {
            float u, v, u2, v2;
            int face, face2;
            Uvw(x, y, out u, out v, out face);
            Uvw(x + ProbeM * vx, y + ProbeM * vy, out u2, out v2, out face2);
            if (face2 != face) return edgeM;
            float size = FieldChainBake.Size(N);
            float eps = tol / TexelLowM;
            float dux = (u2 - u) * (size / ProbeM), duy = (v2 - v) * (size / ProbeM);
            float px = u * size - FieldChainBake.Gutter, py = v * size - FieldChainBake.Gutter;
            float r = Math.Min(AxisExit(px, N - px, dux, eps), AxisExit(py, N - py, duy, eps));
            for (int l = l0; l <= l1; l++)
            {
                float k = 1f / (1 << l);
                float gx = u * (size * k) - 0.5f, gy = v * (size * k) - 0.5f;
                float fx = gx - (float)Math.Floor(gx), fy = gy - (float)Math.Floor(gy);
                r = Math.Min(r, Math.Min(AxisExit(fx, 1f - fx, dux * k, eps * k), AxisExit(fy, 1f - fy, duy * k, eps * k)));
            }
            return Math.Max(r, edgeM);
        }

        // twin FieldAxisExit
        internal static float AxisExit(float behind, float ahead, float u, float eps)
        {
            float r = 1e30f;
            if (u + eps > 0f) r = Math.Min(r, ahead / (u + eps));
            if (eps - u > 0f) r = Math.Min(r, behind / (eps - u));
            return r;
        }

        private static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }

        // [CLAUDE] a read cover below half the state's 8-bit step is the trilinear tail of an empty texel: 0 (twin FS_CHAIN_COVER_MIN; keeps
        // the dome's D = c - 1/2 of an empty read off the cheap test's -1/2 edge, where float order flipped GPU against CPU)
        internal const float CoverMin = 0.00196078f;

        private static float Cut(float c) { return c < CoverMin ? 0f : c; }
    }
}
