using System;

namespace ReDefinition.Atmospheres.CloudRender
{
    // Spatio-temporal blue noise for F4's per-pixel start offset (S0 P05; P4-v4 R9 "per-pixel start offset from spatio-temporal blue noise
    // (Wolfe et al. EGSR 2022; Heitz and Belcour EGSR 2019)", 3.2 T1 "per-frame STBN start offset"). NEW code: the old DitherMatrix (one
    // 16 x 16 spatial void-and-cluster tile) with StepPhase (one global R1 phase per frame) is not spatio-temporal blue noise.
    //
    // Property wanted (Wolfe et al. 2022): every time slice is a 2D blue-noise mask AND every pixel's sequence over the slices is a 1D
    // blue-noise sequence. Construction (our own implementation): Ulichney's void-and-cluster (Ulichney 1993, "The void-and-cluster method
    // for dither array generation", SPIE 1913) on the W x W x D torus with an energy that couples only points of the SAME SLICE (spatial
    // Gaussian, sigma_s) and points of the SAME PIXEL (temporal Gaussian, sigma_t); points that differ in both pixel and slice do not
    // interact, so no 3D blue noise is imposed (that would trade the per-slice and per-pixel quality for a volume property nobody samples).
    // Phases: (0) a random initial pattern of InitialFraction of the points, relaxed by moving the tightest cluster to the largest void until
    // the move returns to the same place; (1) ranks below the initial count by removing the tightest cluster; (2) ranks from the initial
    // count to the end by inserting into the largest void (Ulichney's phases 2 and 3 are the same rule in energy form). Value = (rank + 0.5)
    // / count. Deterministic for a seed (System.Random only for the initial pattern). Arg-min / arg-max by two tournament trees over the
    // energies, updated inside the Gaussian windows only (O(N (window) log N)).
    // The quality is measured, not claimed: SpatioTemporalBlueNoiseTests (low-frequency power per slice and per pixel sequence vs white noise,
    // histogram per slice).
    internal sealed class SpatioTemporalBlueNoise
    {
        internal const int DefaultSize = 64;
        internal const int DefaultSlices = 32;
        internal const double DefaultSigmaS = 1.9;
        internal const double DefaultSigmaT = 1.9;
        internal const double InitialFraction = 0.1;

        internal readonly int Size;
        internal readonly int Slices;

        // Value per voxel in [0, 1): index (z * Size + y) * Size + x.
        internal readonly float[] Values;

        private SpatioTemporalBlueNoise(int size, int slices, float[] values)
        {
            Size = size;
            Slices = slices;
            Values = values;
        }

        internal float At(int x, int y, int z)
        {
            int s = Size;
            x = ((x % s) + s) % s;
            y = ((y % s) + s) % s;
            z = ((z % Slices) + Slices) % Slices;
            return Values[(z * s + y) * s + x];
        }

        // The texel data as UNorm16 (R16 3D texture, 2 bytes per voxel, x fastest then y then z).
        internal byte[] ToR16Bytes()
        {
            var bytes = new byte[Values.Length * 2];
            for (int i = 0; i < Values.Length; i++)
            {
                int v = (int)Math.Round(Values[i] * 65535.0);
                if (v < 0) v = 0;
                if (v > 65535) v = 65535;
                bytes[2 * i] = (byte)(v & 0xff);
                bytes[2 * i + 1] = (byte)(v >> 8);
            }
            return bytes;
        }

        internal static SpatioTemporalBlueNoise Generate(int size, int slices, double sigmaS, double sigmaT, int seed)
        {
            var g = new Generator(size, slices, sigmaS, sigmaT);
            return new SpatioTemporalBlueNoise(size, slices, g.Run(seed));
        }

        private sealed class Generator
        {
            private readonly int s, d, n;
            private readonly int rs, rt;
            private readonly double[] ks, kt;   // spatial kernel (2 rs + 1)^2, temporal kernel 2 rt + 1
            private readonly double[] energy;
            private readonly bool[] filled;
            private readonly MinTree voids;     // arg-min of energy over empty points
            private readonly MinTree clusters;  // arg-min of -energy over filled points

            internal Generator(int size, int slices, double sigmaS, double sigmaT)
            {
                s = size;
                d = slices;
                n = s * s * d;
                rs = Math.Min(s / 2 - 1, (int)Math.Ceiling(3.5 * sigmaS));
                rt = Math.Min((d - 1) / 2, (int)Math.Ceiling(3.5 * sigmaT));
                int w = 2 * rs + 1;
                ks = new double[w * w];
                for (int dy = -rs; dy <= rs; dy++)
                for (int dx = -rs; dx <= rs; dx++)
                    ks[(dy + rs) * w + dx + rs] = Math.Exp(-(dx * dx + dy * dy) / (2.0 * sigmaS * sigmaS));
                kt = new double[2 * rt + 1];
                for (int dz = -rt; dz <= rt; dz++)
                    kt[dz + rt] = Math.Exp(-(dz * dz) / (2.0 * sigmaT * sigmaT));
                energy = new double[n];
                filled = new bool[n];
                voids = new MinTree(n);
                clusters = new MinTree(n);
                for (int i = 0; i < n; i++)
                {
                    voids.Set(i, 0.0);
                    clusters.Set(i, double.PositiveInfinity);
                }
            }

            private void Key(int i)
            {
                voids.Set(i, filled[i] ? double.PositiveInfinity : energy[i]);
                clusters.Set(i, filled[i] ? -energy[i] : double.PositiveInfinity);
            }

            // Adds sign x the point's kernel to the energies of its slice window and its pixel column (the point itself once).
            private void Splat(int i, double sign)
            {
                int x = i % s, y = (i / s) % s, z = i / (s * s);
                int w = 2 * rs + 1;
                int slice = z * s * s;
                for (int dy = -rs; dy <= rs; dy++)
                {
                    int yy = ((y + dy) % s + s) % s;
                    for (int dx = -rs; dx <= rs; dx++)
                    {
                        int xx = ((x + dx) % s + s) % s;
                        int j = slice + yy * s + xx;
                        energy[j] += sign * ks[(dy + rs) * w + dx + rs];
                        Key(j);
                    }
                }
                int pixel = y * s + x;
                for (int dz = -rt; dz <= rt; dz++)
                {
                    if (dz == 0) continue; // counted in the slice window
                    int zz = ((z + dz) % d + d) % d;
                    int j = zz * s * s + pixel;
                    energy[j] += sign * kt[dz + rt];
                    Key(j);
                }
            }

            private void Fill(int i)
            {
                filled[i] = true;
                Splat(i, 1.0);
                Key(i);
            }

            private void Empty(int i)
            {
                filled[i] = false;
                Splat(i, -1.0);
                Key(i);
            }

            internal float[] Run(int seed)
            {
                var rng = new Random(seed);
                int initial = Math.Max(1, (int)(InitialFraction * n));
                int placed = 0;
                while (placed < initial)
                {
                    int i = rng.Next(n);
                    if (filled[i]) continue;
                    Fill(i);
                    placed++;
                }
                // Phase 0: relax (tightest cluster -> largest void) until a removed point is put back where it was.
                for (int iter = 0; iter < 4 * n; iter++)
                {
                    int c = clusters.ArgMin;
                    Empty(c);
                    int v = voids.ArgMin;
                    Fill(v);
                    if (v == c) break;
                }
                var initialPattern = (bool[])filled.Clone();
                var rank = new int[n];

                // Phase 1: ranks initial - 1 .. 0 by removing the tightest cluster.
                for (int r = initial - 1; r >= 0; r--)
                {
                    int c = clusters.ArgMin;
                    Empty(c);
                    rank[c] = r;
                }
                // Restore the initial pattern.
                for (int i = 0; i < n; i++)
                    if (initialPattern[i]) Fill(i);
                // Phase 2/3: ranks initial .. n - 1 by inserting into the largest void.
                for (int r = initial; r < n; r++)
                {
                    int v = voids.ArgMin;
                    Fill(v);
                    rank[v] = r;
                }
                var values = new float[n];
                for (int i = 0; i < n; i++)
                    values[i] = (float)((rank[i] + 0.5) / n);
                return values;
            }
        }

        // Tournament tree: arg-min over keys, O(log n) per update; ties to the lower index.
        private sealed class MinTree
        {
            private readonly int leaves;
            private readonly double[] keys;
            private readonly int[] tree;

            internal MinTree(int n)
            {
                leaves = 1;
                while (leaves < n) leaves <<= 1;
                keys = new double[leaves];
                for (int i = 0; i < leaves; i++) keys[i] = double.PositiveInfinity;
                tree = new int[2 * leaves];
                for (int i = 0; i < leaves; i++) tree[leaves + i] = i;
                for (int i = leaves - 1; i >= 1; i--) tree[i] = Better(tree[2 * i], tree[2 * i + 1]);
            }

            private int Better(int a, int b)
            {
                return keys[b] < keys[a] ? b : a;
            }

            internal void Set(int i, double key)
            {
                keys[i] = key;
                int p = (leaves + i) >> 1;
                while (p >= 1)
                {
                    tree[p] = Better(tree[2 * p], tree[2 * p + 1]);
                    p >>= 1;
                }
            }

            internal int ArgMin { get { return tree[1]; } }
        }
    }
}
