using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE GRID-L0 CUBE (P2-v4 I1 "equiangular cubed sphere, body-fixed, 6 faces, texel centres; grid L0 256^2 per face"; P1-v3 2.4 / I10
    // "ONE raster on P2's L0 cube 6 x 256^2"; S0-PLAN P11). Engine-free (the player links it).
    // Body frame of the grid: y = the north pole, x = latitude 0 / longitude 0, z = latitude 0 / longitude +90 deg, in the game's own
    // latitude and longitude (the raster asks the game's PQS at the texel centre's latitude and longitude, so no game axis enters here).
    // Faces 0..5 = +x, -x, +y, -y, +z, -z. On a face with outward axis n and tangents (e1, e2): u, v in (-1, 1) are equal-angle
    // coordinates (a = tan(pi/4 u), b = tan(pi/4 v)), direction = normalise(n + a e1 + b e2). Texel (face, row, col) has its centre at
    // u = (col + 0.5) / N x 2 - 1, v = (row + 0.5) / N x 2 - 1; index = (face x N + row) x N + col ("face-row order", WP2-REST 4 step 2).
    internal static class L0Cube
    {
        // Bumped when the face frames, the texel order or N change: enters the raster's content hash and the cache key.
        internal const int LayoutVersion = 2;
        // GPF-1 item 1 (D-GF-11): 512 per face (1.84 km on Kerbin; was 256, LayoutVersion 1)
        internal const int N = 512;
        internal const int Faces = 6;
        internal const int Count = Faces * N * N;

        // Outward axis and the two tangents per face, (x, y, z) each; e1 x e2 = n (right-handed on every face).
        private static readonly double[,] Axis =
        {
            { 1, 0, 0 }, { -1, 0, 0 }, { 0, 1, 0 }, { 0, -1, 0 }, { 0, 0, 1 }, { 0, 0, -1 },
        };

        private static readonly double[,] E1 =
        {
            { 0, 0, -1 }, { 0, 0, 1 }, { 1, 0, 0 }, { 1, 0, 0 }, { 1, 0, 0 }, { -1, 0, 0 },
        };

        private static readonly double[,] E2 =
        {
            { 0, 1, 0 }, { 0, 1, 0 }, { 0, 0, -1 }, { 0, 0, 1 }, { 0, 1, 0 }, { 0, 1, 0 },
        };

        internal static int Index(int face, int row, int col)
        {
            return (face * N + row) * N + col;
        }

        internal static void Split(int index, out int face, out int row, out int col)
        {
            face = index / (N * N);
            int rest = index - face * N * N;
            row = rest / N;
            col = rest - row * N;
        }

        // Equal-angle coordinate of a texel centre along one face axis, in (-1, 1).
        internal static double Centre(int k)
        {
            return (k + 0.5) / N * 2.0 - 1.0;
        }

        // The unit direction of a texel centre in the grid's body frame.
        internal static void Direction(int index, out double x, out double y, out double z)
        {
            int face, row, col;
            Split(index, out face, out row, out col);
            double a = Math.Tan(Math.PI / 4.0 * Centre(col));
            double b = Math.Tan(Math.PI / 4.0 * Centre(row));
            x = Axis[face, 0] + a * E1[face, 0] + b * E2[face, 0];
            y = Axis[face, 1] + a * E1[face, 1] + b * E2[face, 1];
            z = Axis[face, 2] + a * E1[face, 2] + b * E2[face, 2];
            double len = Math.Sqrt(x * x + y * y + z * z);
            x /= len;
            y /= len;
            z /= len;
        }

        // Latitude and longitude (deg; longitude in [-180, 180]) of a texel centre.
        internal static void LatLon(int index, out double latDeg, out double lonDeg)
        {
            double x, y, z;
            Direction(index, out x, out y, out z);
            latDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, y))) * 180.0 / Math.PI;
            lonDeg = Math.Atan2(z, x) * 180.0 / Math.PI;
        }

        // THE SAME CUBE AT ANOTHER FACE RESOLUTION n (P21: the warp tier's grid; P2-v4 L-F2-7 "warp-tier grid 256^2 -> 64^2 per face"):
        // texel centres of n^2 per face in the same faces, frame and face-row order; n = N gives LatLon's values (the same operations).
        internal static void LatLonOnGrid(int n, int index, out double latDeg, out double lonDeg)
        {
            if (n < 1) throw new ArgumentOutOfRangeException("n");
            int face = index / (n * n);
            int rest = index - face * n * n;
            int row = rest / n, col = rest - row * n;
            double a = Math.Tan(Math.PI / 4.0 * ((col + 0.5) / n * 2.0 - 1.0));
            double b = Math.Tan(Math.PI / 4.0 * ((row + 0.5) / n * 2.0 - 1.0));
            double x = Axis[face, 0] + a * E1[face, 0] + b * E2[face, 0];
            double y = Axis[face, 1] + a * E1[face, 1] + b * E2[face, 1];
            double z = Axis[face, 2] + a * E1[face, 2] + b * E2[face, 2];
            double len = Math.Sqrt(x * x + y * y + z * z);
            x /= len;
            y /= len;
            z /= len;
            latDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, y))) * 180.0 / Math.PI;
            lonDeg = Math.Atan2(z, x) * 180.0 / Math.PI;
        }

        // The texel that holds a latitude and longitude (deg): the face of the largest direction component, the equal-angle coordinates
        // floored to the texel (clamped to the face).
        internal static int TexelAt(double latDeg, double lonDeg)
        {
            double lat = latDeg * Math.PI / 180.0, lon = lonDeg * Math.PI / 180.0;
            double x = Math.Cos(lat) * Math.Cos(lon), y = Math.Sin(lat), z = Math.Cos(lat) * Math.Sin(lon);
            double ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
            int face;
            if (ax >= ay && ax >= az) face = x >= 0 ? 0 : 1;
            else if (ay >= az) face = y >= 0 ? 2 : 3;
            else face = z >= 0 ? 4 : 5;
            double dn = x * Axis[face, 0] + y * Axis[face, 1] + z * Axis[face, 2];
            double a = (x * E1[face, 0] + y * E1[face, 1] + z * E1[face, 2]) / dn;
            double b = (x * E2[face, 0] + y * E2[face, 1] + z * E2[face, 2]) / dn;
            int col = Cell(Math.Atan(a) * 4.0 / Math.PI);
            int row = Cell(Math.Atan(b) * 4.0 / Math.PI);
            return Index(face, row, col);
        }

        private static int Cell(double u)
        {
            int k = (int)Math.Floor((u + 1.0) * 0.5 * N);
            return k < 0 ? 0 : k >= N ? N - 1 : k;
        }

        // The solid angle (sr) of a texel: the exact area of its rectangle on the face's tangent plane seen from the centre,
        // F(x1, y1) - F(x0, y1) - F(x1, y0) + F(x0, y0) with F(x, y) = atan(x y / sqrt(1 + x^2 + y^2)). The 6 N^2 texels sum to 4 pi.
        // Equal for every face (the same (row, col) pattern), so it depends on (row, col) only.
        internal static double SolidAngle(int row, int col)
        {
            double x0 = Math.Tan(Math.PI / 4.0 * (col / (double)N * 2.0 - 1.0));
            double x1 = Math.Tan(Math.PI / 4.0 * ((col + 1) / (double)N * 2.0 - 1.0));
            double y0 = Math.Tan(Math.PI / 4.0 * (row / (double)N * 2.0 - 1.0));
            double y1 = Math.Tan(Math.PI / 4.0 * ((row + 1) / (double)N * 2.0 - 1.0));
            return F(x1, y1) - F(x0, y1) - F(x1, y0) + F(x0, y0);
        }

        private static double F(double x, double y)
        {
            return Math.Atan(x * y / Math.Sqrt(1.0 + x * x + y * y));
        }

        // The solid angle of every (row, col) of a face, row-major (N x N); the same for all six faces.
        internal static double[] FaceSolidAngles()
        {
            var w = new double[N * N];
            for (int r = 0; r < N; r++)
                for (int c = 0; c < N; c++)
                    w[r * N + c] = SolidAngle(r, c);
            return w;
        }
    }
}
