using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // THE DATA OF THE M2 UNIT KERNELS (S0 P10; G0UnitCost.compute): the 128^3 R8 volume, its BC4 blocks, the 32^3 occupancy grid (30 %
    // occupied), the network layer's weights, and the CPU twin of U5's walk (the share of its steps that fetch). Engine-free and
    // deterministic (the same bytes in the game, the player and the tests). Layout as Unity's raw texture data: x fastest, then y, then z.
    internal static class G0UnitData
    {
        internal const int N = 128, OccN = 32, OccCell = 4;
        internal const double OccupiedShare = 0.30;
        internal const int Bc4BlockBytes = 8;
        internal const uint Seed = 0x6d32u;

        internal static uint Hash(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return x;
        }

        // A lattice of random values in [0, 1), cell count m per axis, read trilinearly with the period m (repeat).
        private static double Lattice(uint seed, int m, double x, double y, double z)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y), z0 = (int)Math.Floor(z);
            double fx = x - x0, fy = y - y0, fz = z - z0;
            double v = 0.0;
            for (int c = 0; c < 8; c++)
            {
                int ix = ((x0 + (c & 1)) % m + m) % m, iy = ((y0 + ((c >> 1) & 1)) % m + m) % m, iz = ((z0 + ((c >> 2) & 1)) % m + m) % m;
                double w = ((c & 1) != 0 ? fx : 1.0 - fx) * (((c >> 1) & 1) != 0 ? fy : 1.0 - fy) * (((c >> 2) & 1) != 0 ? fz : 1.0 - fz);
                v += w * (Hash(seed ^ (uint)(ix + m * (iy + m * iz)) * 0x9e3779b9u) & 0xffffff) / 16777216.0;
            }
            return v;
        }

        // The 128^3 R8 volume: smooth value noise (cells of 16 and 4 texels, periodic) and a little per-texel detail, 0..255.
        internal static byte[] Volume()
        {
            var v = new byte[N * N * N];
            for (int z = 0; z < N; z++)
                for (int y = 0; y < N; y++)
                    for (int x = 0; x < N; x++)
                    {
                        double a = 0.65 * Lattice(Seed, 8, x / 16.0, y / 16.0, z / 16.0) + 0.25 * Lattice(Seed + 1u, 32, x / 4.0, y / 4.0, z / 4.0)
                                   + 0.10 * (Hash(Seed + 2u + (uint)(x + N * (y + N * z))) & 0xff) / 255.0;
                        v[x + N * (y + N * z)] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(a * 255.0)));
                    }
            return v;
        }

        // The 32^3 occupancy grid: 255 for an occupied cell, 0 for an empty one; exactly round(share x 32^3) cells occupied (the highest of a
        // smooth periodic noise, ties by index), so occupied space comes in blobs as in a cloud layer, not as salt.
        internal static byte[] Occupancy(double share, out int occupied)
        {
            int n = OccN * OccN * OccN;
            var value = new double[n];
            var index = new int[n];
            for (int z = 0; z < OccN; z++)
                for (int y = 0; y < OccN; y++)
                    for (int x = 0; x < OccN; x++)
                    {
                        int i = x + OccN * (y + OccN * z);
                        value[i] = Lattice(Seed + 7u, 4, x / 8.0, y / 8.0, z / 8.0) + 0.15 * Lattice(Seed + 8u, 16, x / 2.0, y / 2.0, z / 2.0);
                        index[i] = i;
                    }
            Array.Sort(index, (a, b) => value[b] != value[a] ? value[b].CompareTo(value[a]) : a.CompareTo(b));
            occupied = (int)Math.Round(share * n);
            var occ = new byte[n];
            for (int j = 0; j < occupied; j++) occ[index[j]] = 255;
            return occ;
        }

        // ---- BC4 (one 8-bit channel per 4 x 4 block: two endpoints and 16 three-bit indices; D3D11 block layout) ----

        // The bytes of every slice of a volume as BC4 blocks, slice after slice; blocks in rows of N / 4, a block's texels row by row.
        internal static byte[] Bc4Volume(byte[] volume)
        {
            int perSlice = Bc4SliceBytes;
            var all = new byte[perSlice * N];
            var block = new byte[16];
            for (int z = 0; z < N; z++)
                for (int by = 0; by < N / 4; by++)
                    for (int bx = 0; bx < N / 4; bx++)
                    {
                        for (int t = 0; t < 16; t++) block[t] = volume[(bx * 4 + (t & 3)) + N * ((by * 4 + (t >> 2)) + N * z)];
                        EncodeBlock(block, all, z * perSlice + (by * (N / 4) + bx) * Bc4BlockBytes);
                    }
            return all;
        }

        internal static int Bc4SliceBytes
        {
            get { return (N / 4) * (N / 4) * Bc4BlockBytes; }
        }

        // One block: r0 = max > r1 = min (the eight-value mode), each texel the nearest of the eight values; a flat block r0 = r1, indices 0.
        internal static void EncodeBlock(byte[] texels, byte[] into, int at)
        {
            int lo = 255, hi = 0;
            foreach (byte b in texels)
            {
                lo = Math.Min(lo, b);
                hi = Math.Max(hi, b);
            }
            into[at] = (byte)hi;
            into[at + 1] = (byte)lo;
            ulong bits = 0UL;
            if (hi > lo)
            {
                int[] palette = Palette(hi, lo);
                for (int t = 0; t < 16; t++)
                {
                    int best = 0, err = int.MaxValue;
                    for (int c = 0; c < 8; c++)
                    {
                        int e = Math.Abs(palette[c] - texels[t]);
                        if (e < err)
                        {
                            err = e;
                            best = c;
                        }
                    }
                    bits |= (ulong)best << (3 * t);
                }
            }
            for (int i = 0; i < 6; i++) into[at + 2 + i] = (byte)(bits >> (8 * i));
        }

        // The block's values (D3D11 BC4 UNORM decode rule, in 8-bit integers): r0 > r1: r0, r1 and six interpolants; else four and 0, 255.
        internal static int[] Palette(int r0, int r1)
        {
            var p = new int[8];
            p[0] = r0;
            p[1] = r1;
            if (r0 > r1)
                for (int i = 1; i <= 6; i++) p[1 + i] = ((7 - i) * r0 + i * r1 + 3) / 7;
            else
            {
                for (int i = 1; i <= 4; i++) p[1 + i] = ((5 - i) * r0 + i * r1 + 2) / 5;
                p[6] = 0;
                p[7] = 255;
            }
            return p;
        }

        // The decoded value of texel t (0..15, row by row) of the block at `at`.
        internal static int DecodeTexel(byte[] blocks, int at, int t)
        {
            ulong bits = 0UL;
            for (int i = 0; i < 6; i++) bits |= (ulong)blocks[at + 2 + i] << (8 * i);
            int index = (int)((bits >> (3 * t)) & 7UL);
            return Palette(blocks[at], blocks[at + 1])[index];
        }

        // ---- U3's layer ----

        // The 16 x 16 weights (row r = output r, 16 inputs) and 16 biases, in [-0.25, 0.25].
        internal static void Layer(out float[] weights, out float[] biases)
        {
            weights = new float[256];
            biases = new float[16];
            for (int i = 0; i < 256; i++) weights[i] = (float)(((Hash(Seed + 100u + (uint)i) & 0xffff) / 65535.0 - 0.5) * 0.5);
            for (int i = 0; i < 16; i++) biases[i] = (float)(((Hash(Seed + 500u + (uint)i) & 0xffff) / 65535.0 - 0.5) * 0.5);
        }

        // ---- U5's walk (the CPU twin of G0UnitCost.compute's U5Skip, in doubles) ----

        // The share of U5's steps that land in an occupied cell (and fetch), over every stride-th pixel in x and y of a width x height
        // dispatch: what the unit "one march step with skip" mixes (fetch steps and jumps).
        internal static double U5FetchShare(byte[] occ, int width, int height, int stride)
        {
            long fetch = 0, all = 0;
            for (int py = 0; py < height; py += stride)
                for (int px = 0; px < width; px += stride)
                {
                    double u = (px + 0.5) / width * 2.0 - 1.0, v = (py + 0.5) / height * 2.0 - 1.0;
                    double dx = u * 0.6 + 0.11, dy = v * 0.6 + 0.07, dz = 1.0;
                    double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    dx = Safe(dx / len);
                    dy = Safe(dy / len);
                    dz = Safe(dz / len);
                    double x = 17.3 + u * 64.0, y = 9.1 + v * 64.0, z = 0.4;
                    for (int k = 0; k < G0UnitTable.Samples; k++)
                    {
                        double cx = Math.Floor(x / OccCell), cy = Math.Floor(y / OccCell), cz = Math.Floor(z / OccCell);
                        int i = ((int)cx & 31) + OccN * (((int)cy & 31) + OccN * ((int)cz & 31));
                        all++;
                        if (occ[i] > 127)
                        {
                            fetch++;
                            x += dx;
                            y += dy;
                            z += dz;
                        }
                        else
                        {
                            double tx = (cx * OccCell + (dx > 0 ? OccCell : 0) - x) / dx;
                            double ty = (cy * OccCell + (dy > 0 ? OccCell : 0) - y) / dy;
                            double tz = (cz * OccCell + (dz > 0 ? OccCell : 0) - z) / dz;
                            double t = Math.Max(Math.Min(tx, Math.Min(ty, tz)), 0.0) + 1e-3;
                            x += dx * t;
                            y += dy * t;
                            z += dz * t;
                        }
                    }
                }
            return all > 0 ? fetch / (double)all : double.NaN;
        }

        private static double Safe(double d)
        {
            return Math.Sign(d) * Math.Max(Math.Abs(d), 1e-4);
        }

        // The occupied share of a grid (the test's check of Occupancy).
        internal static double Share(IList<byte> occ)
        {
            int n = 0;
            foreach (byte b in occ)
                if (b > 127) n++;
            return occ.Count > 0 ? n / (double)occ.Count : double.NaN;
        }
    }
}
