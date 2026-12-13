using System;
using ReDefinition.Atmospheres.DensityField.Stub;

// Namespace DensityField.Terrain (not DensityField): FieldTables' key hashes the statics of every type in the field's own namespace; the cell
// table is a cache of the map's and the vertical map's values and no input of the tables.
namespace ReDefinition.Atmospheres.DensityField.Terrain
{
    // S0 P20 R4 LEVER (a) ON THE CPU (twin of the GPU's cell bake: kernel CellBake, Host.FieldCellBake, CloudDensityField.cginc _FsCell*): per
    // bilinear cell of the weather map, index (i0 + 1, j0 + 1) with (i0, j0) the cell's lower-left texel in [-1, n - 1] (beyond the map the
    // clamped texels repeat the border cells), the values DensityFieldSlice.SampleDome read per sample before R4: the covers' minima and
    // maxima (FieldWeatherMap.CellBound) and the vertical map's channel minima, maxima and per type the minimum of (delta_t - h_eff)
    // (FieldVerticalMap.CellRange), computed by those same functions at the cell's centre, so the values are theirs bit for bit. Built once per
    // weather build (DensityFieldSlice.BakeCells); a sample reads it only while it was built from the field's current map and vertical map
    // (the same objects) - a test that rewrites the bytes in place bakes again.
    internal sealed class FieldCellTable
    {
        internal readonly FieldWeatherMap Map;
        internal readonly FieldVerticalMap Vertical;
        internal readonly int CellsX, CellsY;
        // per cell: cuMin, cuMax, scMin, scMax
        private readonly float[] cover;
        // per cell: lo4 (4), hi4 (4), dh (2)
        private readonly float[] vert;

        internal FieldCellTable(FieldWeatherMap map, FieldVerticalMap vertical)
        {
            if (map == null) throw new ArgumentNullException("map");
            if (vertical != null && !vertical.SameGrid(map)) throw new ArgumentException("the vertical map lies on another grid", "vertical");
            Map = map;
            Vertical = vertical;
            CellsX = map.Nx + 1;
            CellsY = map.Ny + 1;
            cover = new float[4 * CellsX * CellsY];
            vert = vertical != null ? new float[10 * CellsX * CellsY] : null;
            var lo4 = new float[4];
            var hi4 = new float[4];
            var dh = new float[2];
            for (int cj = 0; cj < CellsY; cj++)
            for (int ci = 0; ci < CellsX; ci++)
            {
                // the cell's centre: texel coordinate (ci - 1) + 1/2 + 1/2 = ci (g = x / texel - 1/2 has its floor at ci - 1)
                float x = map.OriginXM + ci * map.TexelM, y = map.OriginYM + cj * map.TexelM;
                int k = cj * CellsX + ci;
                float cuMin, cuMax, scMin, scMax, edge;
                map.CellBound(x, y, out cuMin, out cuMax, out scMin, out scMax, out edge);
                cover[4 * k] = cuMin;
                cover[4 * k + 1] = cuMax;
                cover[4 * k + 2] = scMin;
                cover[4 * k + 3] = scMax;
                if (vertical == null) continue;
                vertical.CellRange(x, y, lo4, hi4, dh);
                for (int c = 0; c < 4; c++)
                {
                    vert[10 * k + c] = lo4[c];
                    vert[10 * k + 4 + c] = hi4[c];
                }
                vert[10 * k + 8] = dh[0];
                vert[10 * k + 9] = dh[1];
            }
        }

        // Whether the table was built from these maps (the same objects).
        internal bool Serves(FieldWeatherMap map, FieldVerticalMap vertical)
        {
            return map == Map && vertical == Vertical;
        }

        // The cell index around (x, y): FieldWeatherMap.CellIndex + 1, clamped to the table.
        internal int Cell(float x, float y)
        {
            int i0, j0;
            Map.CellIndex(x, y, out i0, out j0);
            int ci = Math.Max(0, Math.Min(CellsX - 1, i0 + 1)), cj = Math.Max(0, Math.Min(CellsY - 1, j0 + 1));
            return cj * CellsX + ci;
        }

        internal void Covers(int cell, out float cuMin, out float cuMax, out float scMin, out float scMax)
        {
            cuMin = cover[4 * cell];
            cuMax = cover[4 * cell + 1];
            scMin = cover[4 * cell + 2];
            scMax = cover[4 * cell + 3];
        }

        internal void Ranges(int cell, float[] lo4, float[] hi4, float[] dhMin)
        {
            for (int c = 0; c < 4; c++)
            {
                lo4[c] = vert[10 * cell + c];
                hi4[c] = vert[10 * cell + 4 + c];
            }
            dhMin[0] = vert[10 * cell + 8];
            dhMin[1] = vert[10 * cell + 9];
        }
    }
}
