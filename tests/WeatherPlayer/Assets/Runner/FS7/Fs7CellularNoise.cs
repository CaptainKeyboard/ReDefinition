using System;

namespace ReDefinition.WeatherPlayer.Fs7
{
    // FROZEN FS7 COPY (player-only, for the reproducible scene fs7-field): src/Atmospheres/DensityField/CellularNoise.cs as of 2026-12-06
    // (the FS7 product state at the FS7 freeze); changed: the namespace. FS8 changes the product code; the product file is the source.
    //
    // Periodic noise channels of S0 FS1's density field tiles (D-FIELD-1: ONE 3D density field; the noise is texture, baked once, never an
    // object list). Every function returns the values of a periodic tile of size^3 texels (x fastest, texel centres at i + 1/2), with
    // `cells` lattice cells per tile period along each axis. Own implementations (no code taken from any source):
    // - Dome2D: CELLULAR DOMES, a Worley-type cellular function (Worley, S. 1996, "A Cellular Texture Basis Function", SIGGRAPH 96, 291-294:
    //   values from the distance to hashed feature points, one per cell). Here the value is the MAXIMUM over the feature points of a dome
    //   rho S(d / (r_0 rho)), S(u) = sqrt(1 - u^2) for u < 1 and -(u - 1) Skirt beyond (a falling skirt, so a lower threshold widens the
    //   domes until they merge), rho the point's size factor (log-uniform), r_0 = RadiusPerCell x cell. Constant along z: the field's heap
    //   channel (flat base and the narrowing head come from the height profile's rising threshold, not from this channel).
    // - InvertedWorley3D: 1 - min(1, F1 / cell), F1 = distance to the nearest feature point (Worley 1996's F1), one point per cell; the
    //   "billow" channel (inverted Worley as base-shape / detail erosion noise: Schneider, A. and Vos, N. 2015, "The Real-time Volumetric
    //   Cloudscapes of Horizon: Zero Dawn", SIGGRAPH 2015 Advances in Real-Time Rendering).
    // - Perlin3D: gradient noise with the quintic fade 6t^5 - 15t^4 + 10t^3 and the twelve cube-edge gradients (Perlin, K. 2002,
    //   "Improving Noise", ACM Trans. Graph. 21(3), 681-682), lattice period = cells; the "wisp" channel.
    // Hashes are counter-based (lowbias32 mix), so a tile is a pure function of (size, cells, seed).
    internal static class CellularNoise
    {
        // Dome radius per cell at size factor 1 and the skirt slope beyond the dome (own values).
        internal const float RadiusPerCell = 0.45f;
        internal const float Skirt = 0.5f;

        internal static uint Mix(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        // Uniform in [0, 1) from a seed and up to three cell indices and a component.
        internal static float Hash(uint seed, int i, int j, int k, uint comp)
        {
            uint h = Mix(seed ^ 0x9e3779b9u);
            h = Mix(h ^ (uint)i * 0x85ebca6bu);
            h = Mix(h ^ (uint)j * 0xc2b2ae35u);
            h = Mix(h ^ (uint)k * 0x27d4eb2fu);
            h = Mix(h ^ comp * 0x165667b1u);
            return (h >> 8) / 16777216f;
        }

        private static int Wrap(int i, int n)
        {
            int r = i % n;
            return r < 0 ? r + n : r;
        }

        private static void CheckCells(int size, int cells)
        {
            if (size < 8 || (size & (size - 1)) != 0)
                throw new ArgumentOutOfRangeException("size", "a power of two >= 8");
            if (cells < 2 || size % cells != 0 || size / cells < 2)
                throw new ArgumentOutOfRangeException("cells", "a divisor of size with at least two texels per cell");
        }

        // The 2D dome field (size^2 values, x fastest) of one octave; sizeMin..sizeMax the log-uniform range of rho.
        internal static float[] Dome2D(int size, int cells, float sizeMin, float sizeMax, uint seed)
        {
            CheckCells(size, cells);
            var v = new float[size * size];
            float cellTex = size / (float)cells;
            // feature points and size factors per cell (cell units)
            var px = new float[cells * cells];
            var py = new float[cells * cells];
            var rho = new float[cells * cells];
            float lnMin = (float)Math.Log(sizeMin), lnMax = (float)Math.Log(sizeMax);
            for (int j = 0; j < cells; j++)
            for (int i = 0; i < cells; i++)
            {
                int c = j * cells + i;
                px[c] = i + Hash(seed, i, j, 0, 0u);
                py[c] = j + Hash(seed, i, j, 0, 1u);
                rho[c] = (float)Math.Exp(lnMin + (lnMax - lnMin) * Hash(seed, i, j, 0, 2u));
            }
            HeapTexture2D.ParallelRows(size, y =>
            {
            for (int x = 0; x < size; x++)
            {
                float fx = (x + 0.5f) / cellTex, fy = (y + 0.5f) / cellTex;
                int ci = (int)Math.Floor(fx), cj = (int)Math.Floor(fy);
                float best = float.NegativeInfinity;
                for (int dj = -2; dj <= 2; dj++)
                for (int di = -2; di <= 2; di++)
                {
                    int ii = ci + di, jj = cj + dj;
                    int c = Wrap(jj, cells) * cells + Wrap(ii, cells);
                    // the point in the unwrapped neighbour cell
                    float qx = px[c] - Wrap(ii, cells) + ii, qy = py[c] - Wrap(jj, cells) + jj;
                    float dx = fx - qx, dy = fy - qy;
                    float u = (float)Math.Sqrt(dx * dx + dy * dy) / (RadiusPerCell * rho[c]);
                    float s = u < 1f ? (float)Math.Sqrt(1f - u * u) : -(u - 1f) * Skirt;
                    best = Math.Max(best, rho[c] * s);
                }
                v[y * size + x] = best;
            }
            });
            return v;
        }

        // A 2D field repeated along z into a size^3 channel.
        internal static float[] Extrude(float[] v2, int size)
        {
            var v = new float[size * size * size];
            int n2 = size * size;
            for (int z = 0; z < size; z++)
                Array.Copy(v2, 0, v, z * n2, n2);
            return v;
        }

        // a + w b, element-wise (octave sums).
        internal static float[] Add(float[] a, float[] b, float w)
        {
            var r = new float[a.Length];
            for (int i = 0; i < a.Length; i++)
                r[i] = a[i] + w * b[i];
            return r;
        }

        // 1 - min(1, F1 / cell) over a periodic 3D tile, one feature point per cell.
        internal static float[] InvertedWorley3D(int size, int cells, uint seed)
        {
            CheckCells(size, cells);
            float cellTex = size / (float)cells;
            int n = cells;
            var fx = new float[n * n * n];
            var fy = new float[n * n * n];
            var fz = new float[n * n * n];
            for (int k = 0; k < n; k++)
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                int c = (k * n + j) * n + i;
                fx[c] = Hash(seed, i, j, k, 0u);
                fy[c] = Hash(seed, i, j, k, 1u);
                fz[c] = Hash(seed, i, j, k, 2u);
            }
            var v = new float[size * size * size];
            for (int z = 0; z < size; z++)
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float gx = (x + 0.5f) / cellTex, gy = (y + 0.5f) / cellTex, gz = (z + 0.5f) / cellTex;
                int ci = (int)Math.Floor(gx), cj = (int)Math.Floor(gy), ck = (int)Math.Floor(gz);
                float best = float.MaxValue;
                for (int dk = -1; dk <= 1; dk++)
                for (int dj = -1; dj <= 1; dj++)
                for (int di = -1; di <= 1; di++)
                {
                    int ii = ci + di, jj = cj + dj, kk = ck + dk;
                    int c = (Wrap(kk, n) * n + Wrap(jj, n)) * n + Wrap(ii, n);
                    float dx = gx - (ii + fx[c]), dy = gy - (jj + fy[c]), dz = gz - (kk + fz[c]);
                    best = Math.Min(best, dx * dx + dy * dy + dz * dz);
                }
                v[(z * size + y) * size + x] = 1f - Math.Min(1f, (float)Math.Sqrt(best));
            }
            return v;
        }

        // Perlin 2002's twelve gradient directions (cube edges).
        private static readonly int[,] Gradients =
        {
            { 1, 1, 0 }, { -1, 1, 0 }, { 1, -1, 0 }, { -1, -1, 0 }, { 1, 0, 1 }, { -1, 0, 1 }, { 1, 0, -1 }, { -1, 0, -1 },
            { 0, 1, 1 }, { 0, -1, 1 }, { 0, 1, -1 }, { 0, -1, -1 },
        };

        private static float Fade(float t)
        {
            return t * t * t * (t * (t * 6f - 15f) + 10f);
        }

        // Periodic gradient noise (lattice period = cells).
        internal static float[] Perlin3D(int size, int cells, uint seed)
        {
            CheckCells(size, cells);
            float cellTex = size / (float)cells;
            int n = cells;
            var g = new int[n * n * n];
            for (int k = 0; k < n; k++)
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                g[(k * n + j) * n + i] = (int)(Hash(seed, i, j, k, 7u) * 12f) % 12;
            var v = new float[size * size * size];
            for (int z = 0; z < size; z++)
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float gx = (x + 0.5f) / cellTex, gy = (y + 0.5f) / cellTex, gz = (z + 0.5f) / cellTex;
                int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy), k0 = (int)Math.Floor(gz);
                float tx = gx - i0, ty = gy - j0, tz = gz - k0;
                float sum = 0f;
                for (int dk = 0; dk < 2; dk++)
                for (int dj = 0; dj < 2; dj++)
                for (int di = 0; di < 2; di++)
                {
                    int gi = g[(Wrap(k0 + dk, n) * n + Wrap(j0 + dj, n)) * n + Wrap(i0 + di, n)];
                    float dot = Gradients[gi, 0] * (tx - di) + Gradients[gi, 1] * (ty - dj) + Gradients[gi, 2] * (tz - dk);
                    float w = (di == 0 ? 1f - Fade(tx) : Fade(tx)) * (dj == 0 ? 1f - Fade(ty) : Fade(ty)) * (dk == 0 ? 1f - Fade(tz) : Fade(tz));
                    sum += w * dot;
                }
                v[(z * size + y) * size + x] = sum;
            }
            return v;
        }
    }
}
