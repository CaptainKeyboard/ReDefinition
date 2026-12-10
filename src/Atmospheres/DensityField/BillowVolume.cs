using System;
using System.Diagnostics;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.Atmospheres.DensityField
{
    // THE BILLOW VOLUME: the lobes of the one field as a small periodic 3D texture (LOOK-1121-STUDY 2.3-2.4, reimplemented from the 11-19
    // heap volume, commit 7a3f1051 HeapVolumes.cs). "Billow" in this code means the cumuliform protuberances (the cauliflower lobes of a
    // cumulus top), not the fluctus (Kelvin-Helmholtz) billows of the WMO atlas.
    //
    // R  the BILLOW field: per octave k (FirstCells x 2^k cells per period, down to MinOctaveVoxels voxels per cell) round domes
    //    sqrt(1 - (d / DomeRadius)^2) about one jittered feature point per cell (Worley 1996 for the points), the 27 neighbours joined by a
    //    polynomial smooth maximum of width SmoothWidth (the crease between two lobes; Quilez, "Smooth minimum"), the octaves summed with
    //    weights 2^(-Hurst k) (fractional Brownian sums, Mandelbrot and Van Ness 1968), then rank-equalised to [0, 1] (mean 0.5).
    // G  unused (0). The 11-19 body's baked cavity (crease darkness) is not carried: the field light's near tap reads the density with the
    //    billows at the lobe scale, so the creases between lobes self-shadow from the field itself (FS6-CHECK 2c); a baked cavity factor
    //    would darken them a second time with an unsourced gain.
    // BA the CURL of a periodic Perlin potential psi (Perlin 2002) per z slice, (d psi / dy, -d psi / dx), divergence-free in xy, scaled to
    //    [-1, 1] and stored as 0.5 + 0.5 v (the base distortion of the fine reads, Schneider 2017's curl offset, stronger toward the base).
    // Stored RGBA8 UNorm with box-mean mips (exact sums rounded once). The query reads it at four scales (1, 0.37, 0.137, 0.0507 of the
    // period), each at the mip log2(1 + w / voxel) (Schneider 2023's distance mip), so the lobes fade with the footprint toward the mean 0.5.
    // FS8 (2) EROSION (DensityFieldSlice.BillowDisp): the product erodes the dome with max(0, 1/2 - R) (billowy) or max(0, R - 1/2) (wispy);
    // ErosionGain = sqrt(Var(R) / Var(max(0, 1/2 - R))) restores the read's variance (the fs5form's eroding detail gain, DensityFieldSlice
    // .ErosionGain, on this volume); ErodeMeanB / ErodeMeanW the mean of the two erosions of the trilinear read per level (sampled at
    // VariancePoints points per level): the query adds the lost mean back where the box mip averages the lobes out.
    internal sealed class BillowVolume
    {
        internal const int Channels = 4;
        internal const int DefaultSize = 128;
        internal const int FirstCells = 2, MinOctaveVoxels = 4;
        internal const double DomeRadius = 0.9, SmoothWidth = 0.15, Hurst = 0.65;
        internal const int CurlCells = 4;
        internal const uint Seed = 0x42563646u;   // "BV6F"
        internal const int VariancePoints = 16384;
        // FS13 (0): the moments' points spread over MomentTiles^2 periods of the tiled read
        internal const float MomentTiles = 64f;

        internal readonly int Size, Levels;
        internal readonly byte[][] Mips;   // RGBA, x fastest, then y, then z
        internal double BakeMs;
        internal int WeightBits;
        internal bool WeightRound = true;
        internal float ErosionGain = 1f;
        internal float[] ErodeMeanB, ErodeMeanW;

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

        // tiled: the product's stochastic tiling (FS13 (0)); false = the plain periodic reads of FS12 (before pictures).
        internal static BillowVolume Bake(int size = DefaultSize, uint seed = Seed, bool tiled = true)
        {
            var watch = Stopwatch.StartNew();
            int n3 = size * size * size;
            double[] billow = Equalize(BillowField(size, seed));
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
                l0[i * 4 + 1] = 0;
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
            var bv = new BillowVolume(size, mips) { Tiled = tiled };
            bv.ErosionMoments(seed);
            bv.BakeMs = watch.Elapsed.TotalMilliseconds;
            return bv;
        }

        // The erosion's sampled moments: per level the means of max(0, 1/2 - R) and max(0, R - 1/2) of the trilinear read at hashed points,
        // and the variance gain from level 0.
        private void ErosionMoments(uint seed)
        {
            ErodeMeanB = new float[Levels];
            ErodeMeanW = new float[Levels];
            var s = new float[Channels];
            double r1 = 0, r2 = 0, e1 = 0, e2 = 0;
            for (int k = 0; k < Levels; k++)
            {
                double sb = 0, sw = 0;
                for (int n = 0; n < VariancePoints; n++)
                {
                    // FS13 (0): the points spread over MomentTiles x MomentTiles periods, so the tiled read's blend zones are sampled as
                    // often as they occur (one period holds only a few lattice vertices)
                    float mt = Tiled ? MomentTiles : 1f;
                    float u = mt * CellularNoise.Hash(seed ^ 0x45524f44u, n, k, 0, 1u), v = mt * CellularNoise.Hash(seed ^ 0x45524f44u, n, k, 0, 2u),
                        w = CellularNoise.Hash(seed ^ 0x45524f44u, n, k, 0, 3u);
                    SampleTiled(u, v, w, k, 0, s);
                    double b = Math.Max(0.0, 0.5 - s[0]), wv = Math.Max(0.0, s[0] - 0.5);
                    sb += b;
                    sw += wv;
                    if (k == 0)
                    {
                        r1 += s[0];
                        r2 += s[0] * (double)s[0];
                        e1 += b;
                        e2 += b * b;
                    }
                }
                ErodeMeanB[k] = (float)(sb / VariancePoints);
                ErodeMeanW[k] = (float)(sw / VariancePoints);
            }
            double vr = r2 / VariancePoints - (r1 / VariancePoints) * (r1 / VariancePoints);
            double ve = e2 / VariancePoints - (e1 / VariancePoints) * (e1 / VariancePoints);
            ErosionGain = ve > 1e-12 ? (float)Math.Sqrt(vr / ve) : 1f;
        }

        // The two erosion means at a fractional lod (linear between the levels, clamped to the chain).
        internal void ErodeMeanAt(float lod, out float meanB, out float meanW)
        {
            float l = lod < 0f ? 0f : (lod > Levels - 1 ? Levels - 1 : lod);
            int i = (int)Math.Floor(l), j = Math.Min(i + 1, Levels - 1);
            float f = l - i;
            meanB = ErodeMeanB[i] + f * (ErodeMeanB[j] - ErodeMeanB[i]);
            meanW = ErodeMeanW[i] + f * (ErodeMeanW[j] - ErodeMeanW[i]);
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
            FieldParallel.For(0, size, z =>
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

        // ---------------------------------------------------------------- FS13 (0) the stochastic tiling of the billow reads
        //
        // The volume is one periodic tile (FirstCells 2: 8 lobes per period), so a plain read repeats every lobe arrangement on a lattice of
        // the period (Cu 131 m, Sc 54 m at W-h) over the whole sky. THE TILED READ (Heitz and Neyret 2018 tiling and blending, as the
        // footprint's FootprintField.Read, own code): a triangle lattice of edge GridTiles periods in the read's (u, v) plane; every vertex
        // reads the tile rotated about the vertical by a hashed angle and shifted by a hashed (u, v, w) offset; the reads blend
        // variance-preserving about the volume's mean 1/2: s = 1/2 + sum wn_k (s_k - 1/2), wn = w / sqrt(sum w^2) (Var(s) = Var(s_k), the
        // erosion's gain and means are measured on this read, ErosionMoments). The weights max(0, FalloffR2 - d^2)^2 (d the distance to the
        // vertex in lattice units) reach FalloffR2^0.5 = 0.5 of the lattice, just past the triangle's circumradius 0.471: most points see one
        // vertex (the tile itself, unblended), two vertices meet in a lens of 0.18 lattice units across their edge, three only about the
        // centroid. Own values. Every octave k gets its own lattice phase (the hash's octave field).
        // FS13 (d): GridTiles 1.37 (not an integer: the blend lenses do not sit on the tile's own period, code review)
        internal const float GridTiles = 1.37f, FalloffR2 = 0.25f;
        internal const uint GridSeed = 0x42564744u;   // "BVGD"

        internal static float VertexHash(int i, int j, uint k)
        {
            uint h = DensityFieldSlice.LowBias32(unchecked((uint)i * 0x85ebca6bu) ^ DensityFieldSlice.LowBias32(unchecked((uint)j * 0xc2b2ae35u) ^ k ^ GridSeed));
            return (h >> 8) * (1f / 16777216f);
        }

        internal static float Falloff(float x, float y)
        {
            float a = Math.Max(FalloffR2 - (x * x + y * y), 0f);
            return a * a;
        }

        // The simplex lattice's three vertices about (u, v) (lattice units) and their normalised weights (DensityFieldSlice.HeapVerticesOn's
        // skew, this falloff).
        internal static void TileVertices(float u, float v, int[] vi, int[] vj, float[] wn)
        {
            float s = (u + v) * DensityFieldSlice.SimplexF2;
            float fi = (float)Math.Floor(u + s), fj = (float)Math.Floor(v + s);
            float t = (fi + fj) * DensityFieldSlice.SimplexG2;
            float x0 = u - (fi - t), y0 = v - (fj - t);
            int i1 = x0 > y0 ? 1 : 0, j1 = 1 - i1;
            float x1 = x0 - i1 + DensityFieldSlice.SimplexG2, y1 = y0 - j1 + DensityFieldSlice.SimplexG2;
            float x2 = x0 - 1f + 2f * DensityFieldSlice.SimplexG2, y2 = y0 - 1f + 2f * DensityFieldSlice.SimplexG2;
            int i = (int)fi, j = (int)fj;
            vi[0] = i;
            vj[0] = j;
            vi[1] = i + i1;
            vj[1] = j + j1;
            vi[2] = i + 1;
            vj[2] = j + 1;
            wn[0] = Falloff(x0, y0);
            wn[1] = Falloff(x1, y1);
            wn[2] = Falloff(x2, y2);
            float n = (float)(1.0 / Math.Sqrt(Math.Max(wn[0] * wn[0] + wn[1] * wn[1] + wn[2] * wn[2], 1e-30f)));
            // FS13 (d) THE SOFT THRESHOLD: wn' = saturate((wn - SoftE) / (1 - SoftE)), renormalised (continuous: the largest wn >= 1 / sqrt 3 >
            // SoftE, so the sum never vanishes); narrows the blend lenses
            float s2 = 0f;
            for (int k = 0; k < 3; k++)
            {
                float a = Math.Max(0f, Math.Min(1f, (wn[k] * n - SoftE) / (1f - SoftE)));
                wn[k] = a;
                s2 += a * a;
            }
            float m = (float)(1.0 / Math.Sqrt(Math.Max(s2, 1e-30f)));
            wn[0] *= m;
            wn[1] *= m;
            wn[2] *= m;
        }

        internal const float SoftE = 0.12f;

        // MEASUREMENT (FS13 (0)): false reads the plain periodic tile (the FS12 state) in SampleTiled.
        internal bool Tiled = true;
        // MEASUREMENT: the number of vertex reads of the last SampleTiled calls (cost estimate).
        internal long TiledReads, TiledCalls;
        private readonly int[] tvi = new int[3], tvj = new int[3];
        private readonly float[] twn = new float[3], tread = new float[Channels];

        // The tiled read of octave k at (u, v, w) (units of the octave's period; u, v already rotated by the octave's angle) at lod.
        internal void SampleTiled(float u, float v, float w, float lod, int octave, float[] s)
        {
            SampleTiled(u, v, w, lod, octave, s, null);
        }

        // FS19 (1) ph: the type's reduced advection phases, read index = octave (FieldAdvectPhase; null or zero: bitwise the static read): the
        // plain read at (u, v) - BP, the lattice at (u, v) - BD with the hash index (i, j) - BK wrapped (FieldAdvectPhase.Cell); the
        // vertex-relative coordinate from the shifted (u, v) and the unwrapped vertex (GPU twin CloudFieldDome.cginc FieldBillowTiled).
        internal void SampleTiled(float u, float v, float w, float lod, int octave, float[] s, FieldAdvectPhase ph)
        {
            TiledCalls++;
            float uP = ph != null ? u - ph.BPu[octave] : u, vP = ph != null ? v - ph.BPv[octave] : v;
            if (!Tiled)
            {
                TiledReads++;
                Sample(uP, vP, w, lod, s);
                return;
            }
            // FS13 (d) THE LOD GATE: from lod TileLodLo to TileLodHi the read blends to the plain tile (a 2^4-voxel box read is near the mean,
            // no visible lattice; coherent per warp); beyond TileLodHi only the plain read
            float tt = Math.Max(0f, Math.Min(1f, TileLodHi - lod));
            if (!(tt > 0f))
            {
                TiledReads++;
                Sample(uP, vP, w, lod, s);
                return;
            }
            if (ph != null)
            {
                u -= ph.BDu[octave];
                v -= ph.BDv[octave];
            }
            TileVertices(u / GridTiles, v / GridTiles, tvi, tvj, twn);
            for (int c = 0; c < Channels; c++) s[c] = 0.5f;
            uint ko = 4u * (uint)octave;
            for (int n = 0; n < 3; n++)
            {
                float wk = twn[n];
                if (!(wk > 0f)) continue;
                TiledReads++;
                int hi = ph != null ? FieldAdvectPhase.Cell(tvi[n], ph.BKi[octave]) : tvi[n], hj = ph != null ? FieldAdvectPhase.Cell(tvj[n], ph.BKj[octave]) : tvj[n];
                float ang = 6.28318531f * VertexHash(hi, hj, ko), ca = (float)Math.Cos(ang), sa = (float)Math.Sin(ang);
                // FS13 (d): the rotation about the vertex (its position in read units), not about the origin (float drift at large u)
                float pu = u - VertexU(tvi[n], tvj[n]), pv = v - VertexV(tvi[n], tvj[n]);
                float ru = ca * pu - sa * pv + VertexHash(hi, hj, ko + 1u), rv = sa * pu + ca * pv + VertexHash(hi, hj, ko + 2u);
                Sample(ru, rv, w + VertexHash(hi, hj, ko + 3u), lod, tread);
                for (int c = 0; c < Channels; c++) s[c] += wk * (tread[c] - 0.5f);
            }
            if (tt < 1f)
            {
                TiledReads++;
                Sample(uP, vP, w, lod, tread);
                for (int c = 0; c < Channels; c++) s[c] = tread[c] + tt * (s[c] - tread[c]);
            }
        }

        // FS13 (d): the lod band of the tiling's fade-out (own values)
        // 5.5, not 4.5: at lod 4.5 a read still holds the octave's lobes (a 22-voxel box of a 128-voxel period) at full weight (the fade
        // runs from lod 5 to 6): measured, the plain k = 3 read left a lattice peak in the column-map ACF (0.187 at 180 m)
        internal const float TileLodLo = 4.5f, TileLodHi = 5.5f;

        // The vertex (i, j)'s position in read units (the simplex skew undone, times GridTiles).
        internal static float VertexU(int i, int j)
        {
            return (i - (i + j) * DensityFieldSlice.SimplexG2) * GridTiles;
        }

        internal static float VertexV(int i, int j)
        {
            return (j - (i + j) * DensityFieldSlice.SimplexG2) * GridTiles;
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
