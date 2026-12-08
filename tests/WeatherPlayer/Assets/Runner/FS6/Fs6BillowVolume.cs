using System;
using System.Diagnostics;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/BillowVolume.cs as of 2026-12-06
    // (the FS6 product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField
    // (CellularNoise). FS7 changes the product code; the product file is the source.
    //
    // S0 FS6 (8c) THE BILLOW VOLUME: the lobes of the one field as a small periodic 3D texture (LOOK-1121-STUDY 2.3-2.4, reimplemented from
    // the 11-19 heap volume, commit 7a3f1051 HeapVolumes.cs; own code).
    //
    // R  the BILLOW field: per octave k (FirstCells x 2^k cells per period, down to MinOctaveVoxels voxels per cell) round domes
    //    sqrt(1 - (d / DomeRadius)^2) about one jittered feature point per cell (Worley 1996 for the points), the 27 neighbours joined by a
    //    polynomial smooth maximum of width SmoothWidth (the crease between two lobes; Quilez, "Smooth minimum"), the octaves summed with
    //    weights 2^(-Hurst k) (fractional Brownian sums, Mandelbrot and Van Ness 1968), then rank-equalised to [0, 1] (mean 0.5).
    // G  the CAVITY: 1 - CavityGain max(blur - field, 0), blur a box of (2 r + 1)^3 voxels, r = N / 32 (crease darkness for the light).
    // BA the CURL of a periodic Perlin potential psi (Perlin 2002) per z slice, (d psi / dy, -d psi / dx), divergence-free in xy, scaled to
    //    [-1, 1] and stored as 0.5 + 0.5 v (the base distortion of the fine reads, Schneider 2017's curl offset, stronger toward the base).
    // Stored RGBA8 UNorm with box-mean mips (exact sums rounded once). The query reads it at three scales (1, 0.37, 0.137 of the period),
    // each at the mip log2(1 + w / voxel) (Schneider 2023's distance mip), so the lobes fade with the footprint toward the mean 0.5 and the
    // displacement toward 0 (cover-preserving).
    internal sealed class BillowVolume
    {
        internal const int Channels = 4;
        internal const int DefaultSize = 128;
        internal const int FirstCells = 2, MinOctaveVoxels = 4;
        internal const double DomeRadius = 0.9, SmoothWidth = 0.15, Hurst = 0.65, CavityGain = 3.0;
        internal const int CurlCells = 4;
        internal const uint Seed = 0x42563646u;   // "BV6F"

        internal readonly int Size, Levels;
        internal readonly byte[][] Mips;   // RGBA, x fastest, then y, then z
        internal double BakeMs;
        internal int WeightBits;
        internal bool WeightRound = true;

        private BillowVolume(int size, byte[][] mips)
        {
            Size = size;
            Levels = mips.Length;
            Mips = mips;
        }

        internal int LevelSize(int level)
        {
            return Math.Max(1, Size >> level);
        }

        internal static BillowVolume Bake(int size = DefaultSize, uint seed = Seed)
        {
            var watch = Stopwatch.StartNew();
            int n3 = size * size * size;
            double[] billow = Equalize(BillowField(size, seed));
            double[] cavity = Cavity(billow, size);
            float[] psi = CellularNoise.Perlin3D(size, CurlCells, seed + 7u);
            var cx = new double[n3];
            var cy = new double[n3];
            double cmax = 1e-12;
            for (int z = 0; z < size; z++)
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        int i = (z * size + y) * size + x;
                        double dy = psi[(z * size + (y + 1) % size) * size + x] - psi[(z * size + (y + size - 1) % size) * size + x];
                        double dx = psi[(z * size + y) * size + (x + 1) % size] - psi[(z * size + y) * size + (x + size - 1) % size];
                        cx[i] = dy;
                        cy[i] = -dx;
                        cmax = Math.Max(cmax, Math.Max(Math.Abs(dx), Math.Abs(dy)));
                    }
            var l0 = new byte[n3 * 4];
            for (int i = 0; i < n3; i++)
            {
                l0[i * 4] = ToByte(billow[i]);
                l0[i * 4 + 1] = ToByte(cavity[i]);
                l0[i * 4 + 2] = ToByte(0.5 + 0.5 * cx[i] / cmax);
                l0[i * 4 + 3] = ToByte(0.5 + 0.5 * cy[i] / cmax);
            }
            int levels = 1;
            while ((size >> (levels - 1)) > 1) levels++;
            var mips = new byte[levels][];
            mips[0] = l0;
            var sums = new long[l0.Length];
            for (int i = 0; i < l0.Length; i++) sums[i] = l0[i];
            for (int k = 1; k < levels; k++)
            {
                int m = size >> (k - 1), h = Math.Max(1, m >> 1);
                var dst = new long[h * h * h * 4];
                for (int z = 0; z < h; z++)
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < h; x++)
                            for (int c = 0; c < 4; c++)
                            {
                                long s = 0;
                                for (int dz = 0; dz < 2; dz++)
                                    for (int dy = 0; dy < 2; dy++)
                                        for (int dx = 0; dx < 2; dx++)
                                            s += sums[((((2 * z + dz) % m) * m + (2 * y + dy) % m) * m + (2 * x + dx) % m) * 4 + c];
                                dst[((z * h + y) * h + x) * 4 + c] = s;
                            }
                sums = dst;
                long count = 1L << (3 * k);
                var b = new byte[sums.Length];
                for (int i = 0; i < sums.Length; i++) b[i] = (byte)WaveletNoiseTile.RoundHalfEven(sums[i], count);
                mips[k] = b;
            }
            return new BillowVolume(size, mips) { BakeMs = watch.Elapsed.TotalMilliseconds };
        }

        private static byte ToByte(double v)
        {
            return (byte)Math.Min(255.0, Math.Max(0.0, Math.Round(v * 255.0, MidpointRounding.ToEven)));
        }

        // The octave sum (unranked).
        private static double[] BillowField(int size, uint seed)
        {
            var cells = new System.Collections.Generic.List<int>();
            for (int c = FirstCells; c * MinOctaveVoxels <= size; c *= 2) cells.Add(c);
            var total = new double[size * size * size];
            Parallel.For(0, size, z =>
            {
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        double ux = (x + 0.5) / size, uy = (y + 0.5) / size, uz = (z + 0.5) / size;
                        double sum = 0.0;
                        for (int k = 0; k < cells.Count; k++)
                            sum += Math.Pow(2.0, -Hurst * k) * Octave(ux, uy, uz, cells[k], seed + 53u * (uint)k);
                        total[(z * size + y) * size + x] = sum;
                    }
            });
            return total;
        }

        private static int Mod(int i, int n)
        {
            int r = i % n;
            return r < 0 ? r + n : r;
        }

        // One octave at a point of the unit cube (periodic, `cells` per period): the domes of the 27 neighbouring feature points joined by the
        // smooth maximum.
        internal static double Octave(double ux, double uy, double uz, int cells, uint seed)
        {
            double px = ux * cells, py = uy * cells, pz = uz * cells;
            int ix = (int)Math.Floor(px), iy = (int)Math.Floor(py), iz = (int)Math.Floor(pz);
            double acc = 0.0;
            bool first = true;
            for (int dz = -1; dz <= 1; dz++)
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int cx = ix + dx, cy = iy + dy, cz = iz + dz;
                        int mx = Mod(cx, cells), my = Mod(cy, cells), mz = Mod(cz, cells);
                        double ex = cx + CellularNoise.Hash(seed, mx, my, mz, 0u) - px;
                        double ey = cy + CellularNoise.Hash(seed, mx, my, mz, 1u) - py;
                        double ez = cz + CellularNoise.Hash(seed, mx, my, mz, 2u) - pz;
                        double r = Math.Sqrt(ex * ex + ey * ey + ez * ez) / DomeRadius;
                        double dome = Math.Sqrt(Math.Max(0.0, 1.0 - r * r));
                        if (first)
                        {
                            acc = dome;
                            first = false;
                        }
                        else acc = SmoothMax(acc, dome, SmoothWidth);
                    }
            return acc;
        }

        // Polynomial smooth maximum over the width k.
        internal static double SmoothMax(double a, double b, double k)
        {
            double h = Math.Max(k - Math.Abs(a - b), 0.0) / k;
            return Math.Max(a, b) + h * h * k * 0.25;
        }

        // Ranks (r + 1/2) / n, ties sharing their mean rank.
        internal static double[] Equalize(double[] v)
        {
            var keys = (double[])v.Clone();
            var order = new int[v.Length];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(keys, order);
            var ranked = new double[v.Length];
            for (int start = 0; start < order.Length;)
            {
                int end = start + 1;
                while (end < order.Length && keys[end] == keys[start]) end++;
                double rank = (start + end - 1) * 0.5;
                for (int k = start; k < end; k++) ranked[order[k]] = (rank + 0.5) / order.Length;
                start = end;
            }
            return ranked;
        }

        private static double[] Cavity(double[] field, int n)
        {
            int r = Math.Max(1, n / 32);
            double[] a = field;
            for (int axis = 0; axis < 3; axis++)
            {
                var b = new double[a.Length];
                double[] src = a;
                int ax = axis;
                Parallel.For(0, n, z =>
                {
                    for (int y = 0; y < n; y++)
                        for (int x = 0; x < n; x++)
                        {
                            double acc = 0.0;
                            for (int d = -r; d <= r; d++)
                            {
                                int xx = ax == 0 ? Mod(x + d, n) : x, yy = ax == 1 ? Mod(y + d, n) : y, zz = ax == 2 ? Mod(z + d, n) : z;
                                acc += src[(zz * n + yy) * n + xx];
                            }
                            b[(z * n + y) * n + x] = acc / (2 * r + 1);
                        }
                });
                a = b;
            }
            var cav = new double[field.Length];
            for (int i = 0; i < cav.Length; i++)
            {
                double c = 1.0 - CavityGain * Math.Max(a[i] - field[i], 0.0);
                cav[i] = c < 0.0 ? 0.0 : (c > 1.0 ? 1.0 : c);
            }
            return cav;
        }

        // ---------------------------------------------------------------- reads (GPU twin: trilinear-mip SampleLevel, repeat)

        // Trilinear read of one level's raw UNorm8 channels at uvw (texel centres at (i + 1/2) / n, wrap).
        internal void SampleLevel(int level, float u, float v, float w, float[] s)
        {
            int n = LevelSize(level);
            float gx = u * n - 0.5f, gy = v * n - 0.5f, gz = w * n - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy), z0 = (int)Math.Floor(gz);
            float tx = WaveletNoiseTile.Quantise(gx - x0, WeightBits, WeightRound), ty = WaveletNoiseTile.Quantise(gy - y0, WeightBits, WeightRound),
                tz = WaveletNoiseTile.Quantise(gz - z0, WeightBits, WeightRound);
            s[0] = s[1] = s[2] = s[3] = 0f;
            byte[] m = Mips[level];
            for (int dz = 0; dz < 2; dz++)
                for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        float wt = (dx == 0 ? 1f - tx : tx) * (dy == 0 ? 1f - ty : ty) * (dz == 0 ? 1f - tz : tz);
                        int idx = ((Mod(z0 + dz, n) * n + Mod(y0 + dy, n)) * n + Mod(x0 + dx, n)) * 4;
                        for (int c = 0; c < 4; c++) s[c] += wt * (m[idx + c] / 255f);
                    }
        }

        private readonly float[] tmp = new float[Channels];

        internal void Sample(float u, float v, float w, float lod, float[] s)
        {
            float l = lod < 0f ? 0f : (lod > Levels - 1 ? Levels - 1 : lod);
            int i = (int)Math.Floor(l);
            float f = WaveletNoiseTile.Quantise(l - i, WeightBits, WeightRound);
            SampleLevel(i, u, v, w, s);
            if (f > 0f && i + 1 < Levels)
            {
                SampleLevel(i + 1, u, v, w, tmp);
                for (int c = 0; c < Channels; c++) s[c] += f * (tmp[c] - s[c]);
            }
        }
    }
}
