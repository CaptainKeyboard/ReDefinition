using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // BILINEAR READ OF A GRID-L0 FIELD (S0-PLAN P17: the terrain transform on P11's cached raster needs h_real and h_eff between the 3.7 km
    // texels; a nearest-texel read would put 3.7 km steps into every terrain-following cloud base). Engine-free.
    // Inside a face: bilinear in the face's equal-angle texel coordinates (texel centres at (k + 1/2) / N). A neighbour beyond the face edge
    // is a GHOST texel: the value at the ghost centre's TRUE direction (the face's coordinates continued past +-1, tan(pi/4 u) finite for |u|
    // < 2), read bilinearly on the face that holds that direction with its indices clamped to that face. Across an edge of the equiangular
    // cube the ghost column falls exactly on the neighbour's edge column (u' = +-(1 - 1/N)) and only its row position moves, so the ghost is
    // the neighbour's field at the right place. NOT C0 ACROSS THE 12 FACE EDGES: the two sides interpolate over grids kinked at the edge,
    // so the read jumps there by up to the bilinear error (measured on a smooth test field: jump 0.57 = 5.6 % of one texel's change, read
    // error 0.37; P17CubeSamplerTests). FieldVerticalMap samples it only at the weather map's texel centres and the GPU interpolates those
    // bilinearly, so a jump becomes a slope over one map texel. A reader that samples the cube per pixel (P20 / F2) must not take it as
    // continuous. Corners take the clamped read of the third face.
    internal static class L0CubeSampler
    {
        private static readonly double[,] Axis = { { 1, 0, 0 }, { -1, 0, 0 }, { 0, 1, 0 }, { 0, -1, 0 }, { 0, 0, 1 }, { 0, 0, -1 } };
        private static readonly double[,] E1 = { { 0, 0, -1 }, { 0, 0, 1 }, { 1, 0, 0 }, { 1, 0, 0 }, { 1, 0, 0 }, { -1, 0, 0 } };
        private static readonly double[,] E2 = { { 0, 1, 0 }, { 0, 1, 0 }, { 0, 0, -1 }, { 0, 0, 1 }, { 0, 1, 0 }, { 0, 1, 0 } };

        // A field value per L0Cube texel (index order); the bilinear value at a latitude / longitude (deg, the grid's body frame).
        internal static double Bilinear(float[] values, double latDeg, double lonDeg)
        {
            double lat = latDeg * Math.PI / 180.0, lon = lonDeg * Math.PI / 180.0;
            return BilinearDir(values, Math.Cos(lat) * Math.Cos(lon), Math.Sin(lat), Math.Cos(lat) * Math.Sin(lon));
        }

        internal static double BilinearDir(float[] values, double x, double y, double z)
        {
            return BilinearDir(values, L0Cube.N, x, y, z);
        }

        // GPF-1: the same read on a cube of n^2 texels per face in L0Cube's faces and order (the warp tier's grid, the packed state's)
        internal static double BilinearDir(float[] values, int n, double x, double y, double z)
        {
            int face;
            double gx, gy;
            Locate(x, y, z, n, out face, out gx, out gy);
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            double fx = gx - i0, fy = gy - j0;
            double v00 = Texel(values, n, face, j0, i0), v10 = Texel(values, n, face, j0, i0 + 1);
            double v01 = Texel(values, n, face, j0 + 1, i0), v11 = Texel(values, n, face, j0 + 1, i0 + 1);
            return (1 - fy) * ((1 - fx) * v00 + fx * v10) + fy * ((1 - fx) * v01 + fx * v11);
        }

        // The face of a direction and its texel coordinates (texel centres at integers).
        internal static void Locate(double x, double y, double z, out int face, out double gx, out double gy)
        {
            Locate(x, y, z, L0Cube.N, out face, out gx, out gy);
        }

        internal static void Locate(double x, double y, double z, int n, out int face, out double gx, out double gy)
        {
            double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
            if (ax >= ay && ax >= az) face = x >= 0 ? 0 : 1;
            else if (ay >= az) face = y >= 0 ? 2 : 3;
            else face = z >= 0 ? 4 : 5;
            double dn = x * Axis[face, 0] + y * Axis[face, 1] + z * Axis[face, 2];
            double a = (x * E1[face, 0] + y * E1[face, 1] + z * E1[face, 2]) / dn;
            double b = (x * E2[face, 0] + y * E2[face, 1] + z * E2[face, 2]) / dn;
            gx = (Math.Atan(a) * 4.0 / Math.PI + 1.0) * 0.5 * n - 0.5;
            gy = (Math.Atan(b) * 4.0 / Math.PI + 1.0) * 0.5 * n - 0.5;
        }

        // the face's direction axes (L0Cube's), for the chain's bake twin
        internal static void FaceDir(int face, double a, double b, out double x, out double y, out double z)
        {
            x = Axis[face, 0] + a * E1[face, 0] + b * E2[face, 0];
            y = Axis[face, 1] + a * E1[face, 1] + b * E2[face, 1];
            z = Axis[face, 2] + a * E1[face, 2] + b * E2[face, 2];
        }

        private static int Index(int n, int face, int row, int col) { return (face * n + row) * n + col; }

        private static double Texel(float[] values, int n, int face, int row, int col)
        {
            if (row >= 0 && row < n && col >= 0 && col < n)
                return values[Index(n, face, row, col)];
            // the ghost centre's direction (the face's coordinates continued past the edge)
            double a = Math.Tan(Math.PI / 4.0 * ((col + 0.5) / n * 2.0 - 1.0)), b = Math.Tan(Math.PI / 4.0 * ((row + 0.5) / n * 2.0 - 1.0));
            double x, y, z;
            FaceDir(face, a, b, out x, out y, out z);
            int f2;
            double gx, gy;
            Locate(x, y, z, n, out f2, out gx, out gy);
            gx = Math.Max(0.0, Math.Min(n - 1.0, gx));
            gy = Math.Max(0.0, Math.Min(n - 1.0, gy));
            int i0 = Math.Min((int)Math.Floor(gx), n - 2), j0 = Math.Min((int)Math.Floor(gy), n - 2);
            double fx = gx - i0, fy = gy - j0;
            double v00 = values[Index(n, f2, j0, i0)], v10 = values[Index(n, f2, j0, i0 + 1)];
            double v01 = values[Index(n, f2, j0 + 1, i0)], v11 = values[Index(n, f2, j0 + 1, i0 + 1)];
            return (1 - fy) * ((1 - fx) * v00 + fx * v10) + fy * ((1 - fx) * v01 + fx * v11);
        }
    }
}
