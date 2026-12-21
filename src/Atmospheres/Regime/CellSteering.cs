using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Regime
{
    // WHAT THE STEERED DEEP CELLS GIVE ONE TEXEL (texel means; P22 round 2, D-P20-3 (2) / D-P22-R2-1): Core = sum of stage x the cores'
    // share of the texel (the Cb amount's floor, option A'); ConvMmH / StratMmH = the texel-mean rain of the cores (at each cell's
    // convective rate) and of the stratiform rings (RegimeReference.StratRainMmH); RainArea = the share of the texel whose in-cloud rate
    // reaches CellSteering.RainThresholdMmH (the cores and rings of every cell, added; cells rarely overlap); TopM = the highest top (body
    // m above sea level) of a cell whose core reaches the texel (0: none). All zero without cells.
    internal struct CellSteer
    {
        internal double Core, ConvMmH, StratMmH, RainArea, TopM;
    }

    // THE PACKED ALIVE CELL LIST OF ONE KEYFRAME (or warp-tier state) AND ITS TILE INDEX (P22 round 2; DESIGN.md rev 2 section 4 step 3):
    // the CPU upload of the GPU gather (_RegCells / _RegCellIndex of ReDefinitionAtmospheresRegime.compute) and the C# twin's input.
    // Only Kind == DeepCell entries steer (organised systems rain through the organised Cb and Ns; DESIGN-CHECK.md F5). Per cell 8 floats:
    // the unit vector (x, y, z in the kernels' frame: cos lat cos lon, cos lat sin lon, sin lat) and the stage at the keyframe UT (the
    // alive list, F4); the core radius, the raining radius (body m), the core's conditional rate (mm/h) and the top (body m above sea level).
    // THE TILE INDEX: the L0 cube's faces in 16 x 16 tiles of equal-angle coordinate (1 536 tiles; 16 x 16 L0 texels each); a cell is listed in
    // every tile whose circumscribed cap, widened by the cell's reach (raining radius + the grid's texel radius), holds the cell's centre:
    // a texel's centre lies in its tile, so every cell within reach of the texel is listed there (triangle inequality on the sphere; the
    // farthest point of a tile from its centre is a corner, the tiles being convex great-circle quadrilaterals). Items per tile in list
    // order, so the GPU's fixed-order gather and the C# brute force (Gather) add the same terms in the same order (cells out of reach add
    // exact zeros). Index layout: Index[t] (t <= Tiles) the start of tile t's items relative to Tiles + 1, then the items (cell numbers).
    // THE OVERFLOW ROW: ListOverflow = the cell list's entries beyond WeatherCellList.Capacity, ItemOverflow = tile items beyond
    // ItemCapacity; a pack that does not fit is never uploaded (GeneratorI1Host refuses the keyframe: KeyCellOverflows).
    internal sealed class CellSteeringPack
    {
        internal const int FaceTiles = 16, Tiles = L0Cube.Faces * FaceTiles * FaceTiles, CellFloats = 8;
        internal const int CellCapacity = WeatherCellList.Capacity;
        // [CLAUDE] items: a cell is listed in ~2 tiles on average (the circumscribed caps overlap), at most a few near tile corners
        internal const int ItemCapacity = 8 * CellCapacity;
        internal const int IndexLength = Tiles + 1 + ItemCapacity;

        internal readonly float[] Cells = new float[CellFloats * CellCapacity];
        internal readonly uint[] Index = new uint[IndexLength];
        internal int Count, Items, ListOverflow, ItemOverflow;
        internal double Ut = double.NaN, BodyRadiusM, TexelRadiusM;
        internal int GridN;

        private readonly int[] perTile = new int[Tiles + 1];
        private readonly int[] pairTile = new int[ItemCapacity], pairCell = new int[ItemCapacity];

        internal bool Fits { get { return ListOverflow == 0 && ItemOverflow == 0; } }

        // A3 H5: the bytes CellSteeringGpu.Upload sends for this pack (its cells, two float4 each, and the used part of the index) and the
        // most any pack sends (the buffers' capacities: the bound a caller books before it holds the pack)
        internal long UploadBytes { get { return 2L * Count * 16 + (Tiles + 1L + Items) * 4; } }
        internal const long MaxUploadBytes = 2L * CellCapacity * 16 + (long)IndexLength * 4;

        // an empty pack (no cell steers)
        internal void Clear(double bodyRadiusM, int gridN)
        {
            Count = Items = ListOverflow = ItemOverflow = 0;
            Ut = double.NaN;
            BodyRadiusM = bodyRadiusM;
            GridN = gridN;
            TexelRadiusM = CellSteering.TexelRadiusM(bodyRadiusM, gridN);
            Array.Clear(Index, 0, Tiles + 1);
        }

        // THE PACK of the list at its last At (list.Cells / Count / Overflow) for a grid of gridN^2 texels per face
        internal void Build(WeatherCellList list, SkeletonBody body, int gridN, double ut)
        {
            Build(list.Cells, list.Count, list.Overflow, body.RadiusM, gridN, ut);
        }

        // ... of `count` list entries with `listOverflow` entries beyond the list's capacity
        internal void Build(WeatherCell[] list, int count, int listOverflow, double bodyRadiusM, int gridN, double ut)
        {
            Clear(bodyRadiusM, gridN);
            Ut = ut;
            ListOverflow = listOverflow;
            for (int i = 0; i < count && Count < CellCapacity; i++)
            {
                WeatherCell c = list[i];
                if (c.Kind != WeatherCellKind.DeepCell) continue;
                int o = CellFloats * Count;
                double cl = Math.Cos(c.LatRad);
                Cells[o] = (float)(cl * Math.Cos(c.LonRad));
                Cells[o + 1] = (float)(cl * Math.Sin(c.LonRad));
                Cells[o + 2] = (float)Math.Sin(c.LatRad);
                Cells[o + 3] = (float)c.Stage;
                Cells[o + 4] = (float)c.CoreRadiusM;
                Cells[o + 5] = (float)c.RadiusM;
                Cells[o + 6] = (float)c.RainMmH;
                Cells[o + 7] = (float)c.TopM;
                Count++;
            }
            BuildIndex();
        }

        // the tile index of the packed cells (Cells / Count, BodyRadiusM, TexelRadiusM)
        internal void BuildIndex()
        {
            Array.Clear(perTile, 0, perTile.Length);
            int pairs = 0;
            ItemOverflow = 0;
            for (int k = 0; k < Count; k++)
            {
                int o = CellFloats * k;
                double x = Cells[o], y = Cells[o + 1], z = Cells[o + 2];
                double reach = Cells[o + 5] + TexelRadiusM;
                double reachAngle = 2.0 * Math.Asin(Math.Min(1.0, reach / (2.0 * BodyRadiusM))) + CellSteering.TileMargin;
                double cr = Math.Cos(reachAngle), sr = Math.Sin(reachAngle);
                // the candidates: the neighbourhood of the cell's own tile (complete while the reach stays within NeighbourReach), else all
                int[] cand = reachAngle <= CellSteering.NeighbourReach ? CellSteering.Neighbours[CellSteering.TileOfDirection(x, y, z)] : CellSteering.AllTiles;
                for (int ci = 0; ci < cand.Length; ci++)
                {
                    int t = cand[ci];
                    // cos(tile radius + reach angle); every sum stays far below pi (tiles <= 0.1 rad, reach << the body)
                    double cosAng = CellSteering.TileCos[t] * cr - CellSteering.TileSin[t] * sr;
                    if (x * CellSteering.TileCentre[3 * t] + y * CellSteering.TileCentre[3 * t + 1] + z * CellSteering.TileCentre[3 * t + 2] < cosAng)
                        continue;
                    if (pairs >= ItemCapacity)
                    {
                        ItemOverflow++;
                        continue;
                    }
                    pairTile[pairs] = t;
                    pairCell[pairs] = k;
                    perTile[t + 1]++;
                    pairs++;
                }
            }
            Items = pairs;
            // counting sort by tile; stable in the cell number (list order)
            for (int t = 0; t < Tiles; t++) perTile[t + 1] += perTile[t];
            for (int t = 0; t <= Tiles; t++) Index[t] = (uint)perTile[t];
            for (int p = 0; p < pairs; p++)
            {
                int t = pairTile[p];
                Index[Tiles + 1 + perTile[t]] = (uint)pairCell[p];
                perTile[t]++;
            }
        }

        internal void CopyTo(CellSteeringPack into)
        {
            Array.Copy(Cells, into.Cells, CellFloats * Count);
            Array.Copy(Index, into.Index, Tiles + 1 + Items);
            into.Count = Count;
            into.Items = Items;
            into.ListOverflow = ListOverflow;
            into.ItemOverflow = ItemOverflow;
            into.Ut = Ut;
            into.BodyRadiusM = BodyRadiusM;
            into.TexelRadiusM = TexelRadiusM;
            into.GridN = GridN;
        }
    }

    // THE STEERING LAW of the deep cells on a texel (P22 round 2; C# twin of RegGatherCells in I1Regime.cginc, the same operations): per
    // cell within reach the CHORD distance d (DESIGN-CHECK.md F8: no arc cosine) and the share of the texel's equal-area disc (radius a, the
    // texel's own area / pi at its place on the cube, TexelRadiusAt) covered by the core disc and by the raining disc (the exact lens area of
    // two discs; its sum over the texels of a grid conserves the cell's area: the convolution of the two indicator functions integrates to
    // the product of their areas, P22RainLawTests 1.003); times the cell's stage at the keyframe UT. [CLAUDE: the texel as its equal-area
    // disc; the design's prediction intersected the square texel.]
    internal static class CellSteering
    {
        // [SRC: P14-TARGETS T1-3, Trenberth and Zhang 2018] the rain threshold of the raining area (mm/h)
        internal const double RainThresholdMmH = 0.2;
        // the tile caps' margin (rad) against the float positions of the packed cells and the kernels' texel centres (~1e-7 rad) [CLAUDE:
        // numerical; 0.6 m on Kerbin]
        internal const double TileMargin = 1e-6;

        // the centre directions (kernel frame, x y z per tile) and the circumscribed angular radius of the 1 536 tiles (its cos and sin)
        internal static readonly double[] TileCentre = new double[3 * CellSteeringPack.Tiles];
        internal static readonly double[] TileRadius = new double[CellSteeringPack.Tiles];
        internal static readonly double[] TileCos = new double[CellSteeringPack.Tiles], TileSin = new double[CellSteeringPack.Tiles];

        static CellSteering()
        {
            const int n = CellSteeringPack.FaceTiles;
            for (int face = 0; face < L0Cube.Faces; face++)
                for (int row = 0; row < n; row++)
                    for (int col = 0; col < n; col++)
                    {
                        int t = (face * n + row) * n + col;
                        double cx, cy, cz;
                        FaceDirection(face, (col + 0.5) / n * 2.0 - 1.0, (row + 0.5) / n * 2.0 - 1.0, out cx, out cy, out cz);
                        TileCentre[3 * t] = cx;
                        TileCentre[3 * t + 1] = cy;
                        TileCentre[3 * t + 2] = cz;
                        double r = 0.0;
                        for (int k = 0; k < 4; k++)
                        {
                            double x, y, z;
                            FaceDirection(face, (col + (k & 1)) / (double)n * 2.0 - 1.0, (row + (k >> 1)) / (double)n * 2.0 - 1.0, out x, out y, out z);
                            r = Math.Max(r, Math.Acos(Math.Max(-1.0, Math.Min(1.0, x * cx + y * cy + z * cz))));
                        }
                        TileRadius[t] = r;
                        TileCos[t] = Math.Cos(r);
                        TileSin[t] = Math.Sin(r);
                    }
            // THE NEIGHBOURHOODS: a tile u can hold a cell of tile t only if angle(c_t, c_u) <= R_t + R_u + the reach (triangle
            // inequality through the cell); listed for reaches up to NeighbourReach (+ the margin for the cell's float position)
            const int all = CellSteeringPack.Tiles;
            var list = new System.Collections.Generic.List<int>();
            for (int t = 0; t < all; t++)
            {
                list.Clear();
                for (int u = 0; u < all; u++)
                {
                    double dot = TileCentre[3 * t] * TileCentre[3 * u] + TileCentre[3 * t + 1] * TileCentre[3 * u + 1] + TileCentre[3 * t + 2] * TileCentre[3 * u + 2];
                    if (Math.Acos(Math.Max(-1.0, Math.Min(1.0, dot))) <= TileRadius[t] + TileRadius[u] + NeighbourReach + TileMargin) list.Add(u);
                }
                Neighbours[t] = list.ToArray();
            }
            for (int t = 0; t < all; t++) AllTiles[t] = t;
        }

        // [CLAUDE: numerical] the largest reach angle (rad) the neighbourhoods serve: 0.05 rad (30 km on Kerbin, 320 km on an Earth-sized
        // body; a cell's reach is ~4 km body on Kerbin, 0.007 rad); a larger reach falls back to every tile
        internal const double NeighbourReach = 0.05;
        internal static readonly int[][] Neighbours = new int[CellSteeringPack.Tiles][];
        internal static readonly int[] AllTiles = new int[CellSteeringPack.Tiles];

        // GF-REBIND check F6: the static setup above (1 536^2 tile pairs with Math.Acos, 53.6 ms main thread in k20b 035855 as the step
        // regime.cells) runs here, on the generator prep's pool thread (S0FieldHost.PrepareGenerator), before the main thread first touches
        // the type. Thread safety: the runtime runs a class constructor exactly once under the type's init lock; any other thread touching the
        // type meanwhile blocks until it has completed, and the completed statics are visible to every thread afterwards - no reader sees a
        // half-built table. The main thread reaches CellSteering only after generatorPrep.IsCompleted, so it never waits on that lock.
        internal static void WarmUp()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(CellSteering).TypeHandle);
        }

        // the tile holding a unit direction of the kernels' frame (the L0 cube's face and equal-angle coordinates, L0CubeSampler.Locate)
        internal static int TileOfDirection(double x, double y, double z)
        {
            int face;
            double gx, gy;
            L0CubeSampler.Locate(x, z, y, out face, out gx, out gy);
            const int n = CellSteeringPack.FaceTiles;
            int col = Math.Max(0, Math.Min(n - 1, (int)Math.Floor((gx + 0.5) * n / L0Cube.N)));
            int row = Math.Max(0, Math.Min(n - 1, (int)Math.Floor((gy + 0.5) * n / L0Cube.N)));
            return (face * n + row) * n + col;
        }

        // the unit direction in the kernels' frame of equal-angle face coordinates (u along the face's E1 / col, v along E2 / row) of the L0
        // cube (L0Cube: Axis, E1, E2 in the grid's frame x, y = sin lat, z; the kernels' frame is (x, z, y))
        private static void FaceDirection(int face, double u, double v, out double x, out double y, out double z)
        {
            double a = Math.Tan(Math.PI / 4.0 * u), b = Math.Tan(Math.PI / 4.0 * v);
            double gx = Axis[face, 0] + a * E1[face, 0] + b * E2[face, 0];
            double gy = Axis[face, 1] + a * E1[face, 1] + b * E2[face, 1];
            double gz = Axis[face, 2] + a * E1[face, 2] + b * E2[face, 2];
            double len = Math.Sqrt(gx * gx + gy * gy + gz * gz);
            x = gx / len;
            y = gz / len;
            z = gy / len;
        }

        private static readonly double[,] Axis = { { 1, 0, 0 }, { -1, 0, 0 }, { 0, 1, 0 }, { 0, -1, 0 }, { 0, 0, 1 }, { 0, 0, -1 } };
        private static readonly double[,] E1 = { { 0, 0, -1 }, { 0, 0, 1 }, { 1, 0, 0 }, { 1, 0, 0 }, { 1, 0, 0 }, { -1, 0, 0 } };
        private static readonly double[,] E2 = { { 0, 1, 0 }, { 0, 1, 0 }, { 0, 0, -1 }, { 0, 0, 1 }, { 0, 1, 0 }, { 0, 1, 0 } };

        // the LARGEST equal-area texel radius (m) of the equal-angle cube at gridN^2 texels per face on a body of radius bodyRadiusM (at a
        // face centre): R (pi / (2 n)) / sqrt(pi); the tile index's reach
        internal static double TexelRadiusM(double bodyRadiusM, int gridN)
        {
            return bodyRadiusM * Math.Sqrt(Math.PI) / (2.0 * gridN);
        }

        // THE LOCAL equal-area texel radius at the unit direction (x, y, z) (any frame): the equal-angle cube's area element dOmega =
        // (1 + a^2)(1 + b^2) / (1 + a^2 + b^2)^(3/2) dalpha dbeta (gnomonic a, b = tan alpha, tan beta; dalpha = pi / (2 n)) equals
        // m + (|x y z|)^2 / m^3 with m the largest |component| (a = the other components / m, 1 + a^2 + b^2 = 1 / m^2); the local radius is
        // the largest times sqrt of it (the face's corners have 0.770, its edge midpoints 0.707). The share of a texel is then its covered
        // share of ITS area, so the sum over a grid conserves a cell's area (a global mean texel would bias it by up to +-15 %).
        internal static double TexelRadiusAt(double maxRadiusM, double x, double y, double z)
        {
            double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
            double m = Math.Max(ax, Math.Max(ay, az));
            double s = ax * ay * az;
            return maxRadiusM * Math.Sqrt(m + s * s / (m * m * m));
        }

        // the tile of texel `index` of the cube at gridN^2 per face (integers only: the tile holding the texel's centre; the kernels' RegCellTile)
        internal static int TileOfTexel(int index, int gridN)
        {
            int nn = gridN * gridN;
            int face = index / nn, rest = index - face * nn;
            int row = rest / gridN, col = rest - row * gridN;
            const int n = CellSteeringPack.FaceTiles;
            int tr = (2 * n * row + n) / (2 * gridN), tc = (2 * n * col + n) / (2 * gridN);
            return (face * n + tr) * n + tc;
        }

        // the share of a disc of radius a (the texel) covered by a disc of radius r at centre distance d (the lens area / (pi a^2));
        // acos as atan2 (the kernels' RdfAtan2)
        internal static double LensShare(double r, double a, double d)
        {
            if (!(r > 0.0) || d >= r + a) return 0.0;
            if (d <= Math.Abs(r - a))
            {
                double m = Math.Min(r, a);
                return m * m / (a * a);
            }
            double x1 = Math.Max(-1.0, Math.Min(1.0, (d * d + r * r - a * a) / (2.0 * d * r)));
            double x2 = Math.Max(-1.0, Math.Min(1.0, (d * d + a * a - r * r) / (2.0 * d * a)));
            double k = Math.Sqrt(Math.Max(0.0, (-d + r + a) * (d + r - a) * (d - r + a) * (d + r + a)));
            double area = r * r * Math.Atan2(Math.Sqrt(Math.Max(0.0, 1.0 - x1 * x1)), x1) + a * a * Math.Atan2(Math.Sqrt(Math.Max(0.0, 1.0 - x2 * x2)), x2) - 0.5 * k;
            return Math.Max(0.0, Math.Min(1.0, area / (Math.PI * a * a)));
        }

        // the kernels' frame unit vector of a place
        internal static void Direction(double latRad, double lonRad, out double x, out double y, out double z)
        {
            double cl = Math.Cos(latRad);
            x = cl * Math.Cos(lonRad);
            y = cl * Math.Sin(lonRad);
            z = Math.Sin(latRad);
        }

        // one cell's terms on the texel at (x, y, z) (unit vector) of local equal-area radius a
        private static void Add(CellSteeringPack p, int k, double x, double y, double z, double a, ref CellSteer s)
        {
            int o = CellSteeringPack.CellFloats * k;
            double dx = x - p.Cells[o], dy = y - p.Cells[o + 1], dz = z - p.Cells[o + 2];
            double d = p.BodyRadiusM * Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double rs = p.Cells[o + 5];
            if (d >= rs + a) return;
            double stage = p.Cells[o + 3], conv = p.Cells[o + 6];
            double fc = LensShare(p.Cells[o + 4], a, d), fs = LensShare(rs, a, d);
            double ring = Math.Max(0.0, fs - fc);
            s.Core += stage * fc;
            s.ConvMmH += stage * fc * conv;
            s.StratMmH += stage * ring * RegimeReference.StratRainMmH;
            if (stage * conv >= RainThresholdMmH) s.RainArea += fc;
            if (stage * RegimeReference.StratRainMmH >= RainThresholdMmH) s.RainArea += ring;
            if (fc > 0.0 && p.Cells[o + 7] > s.TopM) s.TopM = p.Cells[o + 7];
        }

        // THE C# TWIN: every packed cell in list order (null or empty: zeros)
        internal static CellSteer Gather(CellSteeringPack p, double latRad, double lonRad)
        {
            var s = new CellSteer();
            if (p == null || p.Count == 0) return s;
            double x, y, z;
            Direction(latRad, lonRad, out x, out y, out z);
            double a = TexelRadiusAt(p.TexelRadiusM, x, y, z);
            for (int k = 0; k < p.Count; k++) Add(p, k, x, y, z, a, ref s);
            return s;
        }

        // the GPU's order: the items of the texel's tile only (the parity of the index with Gather)
        internal static CellSteer GatherTile(CellSteeringPack p, int texel, int gridN, double latRad, double lonRad)
        {
            var s = new CellSteer();
            if (p == null || p.Count == 0) return s;
            double x, y, z;
            Direction(latRad, lonRad, out x, out y, out z);
            double a = TexelRadiusAt(p.TexelRadiusM, x, y, z);
            int t = TileOfTexel(texel, gridN);
            for (uint i = p.Index[t]; i < p.Index[t + 1]; i++) Add(p, (int)p.Index[CellSteeringPack.Tiles + 1 + i], x, y, z, a, ref s);
            return s;
        }
    }
}
