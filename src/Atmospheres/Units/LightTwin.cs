using System;
using System.Threading.Tasks;

namespace ReDefinition.Atmospheres
{
    // THE LIGHT ON THE CPU (AKTUELLER-PLAN B4.2a; G1, G6): the twin the GPU's light is checked against, made exactly as the network's training
    // made its inputs (light_train_e.py build(), light_first_exact.py sunlight()) on a block of extinction (x-major, z fastest, cells of D
    // metres; sideways periodic). The sun shines along +x, descending: its direction of travel (sqrt(1 - mu0^2), 0, -mu0).
    //   the first scattering's light per cell = the mean of exp(-tau) over sun rays cast four per cell column along +x, stepped down at most
    //   a quarter cell sideways, read without interpolation (728);
    //   the later scatterings' source = the network's output x Ys x the extinction / mu0, from 28 inputs: the six box means (40 to 1320 m),
    //   the five larger boxes moved one box size toward the sun and toward the viewer, exp(-k tau) toward the sun, straight up and toward
    //   the viewer for k = 1, 0.3, 0.1, the cosine between the light's travel and the way to the viewer, mu0, and the way's vertical part.
    internal static class LightTwin
    {
        internal const double G = 0.85;
        internal static readonly double[] Box = { 40.0, 120.0, 200.0, 360.0, 680.0, 1320.0 };
        private static readonly double[] Ks = { 1.0, 0.3, 0.1 };

        internal static double Hg(double ct) => (1 - G * G) / (4 * Math.PI * Math.Pow(1 + G * G - 2 * G * ct, 1.5));
        private static double Lg(double a) => Math.Log10(a + 1e-5) + 5.0;

        // scipy.ndimage.uniform_filter with odd sizes: sideways wrapped, vertically the nearest cell.
        internal static double[] BoxMean(double[] a, int nx, int ny, int nz, int sxy, int sz)
        {
            double[] t = Box1(a, nx, ny, nz, 0, sxy, true);
            t = Box1(t, nx, ny, nz, 1, sxy, true);
            return Box1(t, nx, ny, nz, 2, sz, false);
        }

        private static double[] Box1(double[] a, int nx, int ny, int nz, int axis, int size, bool wrap)
        {
            if (size <= 1) return (double[])a.Clone();
            int h = size / 2, len = axis == 0 ? nx : (axis == 1 ? ny : nz), stride = axis == 0 ? ny * nz : (axis == 1 ? nz : 1);
            var o = new double[a.Length];
            Parallel.For(0, nx, i =>
            {
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        int pos = axis == 0 ? i : (axis == 1 ? j : k), b = (i * ny + j) * nz + k - pos * stride;
                        double s = 0;
                        for (int q = -h; q <= h; q++)
                        {
                            int p = pos + q;
                            p = wrap ? ((p % len) + len) % len : Math.Max(0, Math.Min(len - 1, p));
                            s += a[b + p * stride];
                        }
                        o[(i * ny + j) * nz + k] = s / size;
                    }
            });
            return o;
        }

        // Linear interpolation at a cell position (coordinates clamped to the block: scipy's shift, order 1, mode 'nearest').
        internal static double At(double[] m, int nx, int ny, int nz, double x, double y, double z)
        {
            x = Math.Max(0, Math.Min(nx - 1, x)); y = Math.Max(0, Math.Min(ny - 1, y)); z = Math.Max(0, Math.Min(nz - 1, z));
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y), z0 = (int)Math.Floor(z);
            int x1 = Math.Min(x0 + 1, nx - 1), y1 = Math.Min(y0 + 1, ny - 1), z1 = Math.Min(z0 + 1, nz - 1);
            double fx = x - x0, fy = y - y0, fz = z - z0;
            Func<int, int, int, double> v = (a, b, c) => m[(a * ny + b) * nz + c];
            double c00 = v(x0, y0, z0) * (1 - fx) + v(x1, y0, z0) * fx, c10 = v(x0, y1, z0) * (1 - fx) + v(x1, y1, z0) * fx;
            double c01 = v(x0, y0, z1) * (1 - fx) + v(x1, y0, z1) * fx, c11 = v(x0, y1, z1) * (1 - fx) + v(x1, y1, z1) * fx;
            return ((c00 * (1 - fy) + c10 * fy) * (1 - fz)) + ((c01 * (1 - fy) + c11 * fy) * fz);
        }

        // light_first_exact.py sunlight(): the mean of exp(-tau_sun) over each cell.
        internal static double[] Sunlight(double[] beta, int nx, int ny, int nz, double d, double mu0, int fx = 4, int nst = 8)
        {
            double sh = Math.Sqrt(1 - mu0 * mu0) / mu0;           // cells sideways per cell down (DZ = DX)
            nst = Math.Max(nst, (int)Math.Ceiling(4 * sh));
            double dl = d / mu0 / nst;
            var light = new double[beta.Length];
            Parallel.For(0, ny, j =>
            {
                var tau = new double[nx * fx];
                var acc = new double[nx]; var cnt = new int[nx];
                for (int k = nz - 1; k >= 0; k--)
                {
                    Array.Clear(acc, 0, nx); Array.Clear(cnt, 0, nx);
                    for (int q = 0; q < nst; q++)
                    {
                        double off = sh * ((nz - 1 - k) + (q + 0.5) / nst);
                        for (int r = 0; r < nx * fx; r++)
                        {
                            double x0 = (r + 0.5) / fx;
                            long ix = (long)Math.Floor(x0 + off) % nx; if (ix < 0) ix += nx;
                            double b = beta[((int)ix * ny + j) * nz + k];
                            acc[ix] += Math.Exp(-(tau[r] + 0.5 * b * dl)); cnt[ix]++;
                            tau[r] += b * dl;
                        }
                    }
                    for (int i = 0; i < nx; i++) light[(i * ny + j) * nz + k] = acc[i] / Math.Max(cnt[i], 1);
                }
            });
            return light;
        }

        // The optical depth from the middle of a cell to the block's face toward the viewer (light_eval's tview) for the four axis views.
        internal static double[] ToViewer(double[] beta, int nx, int ny, int nz, double d, int view)
        {
            var t = new double[beta.Length];
            if (view == 0)        // nadir: the viewer above
                for (int c = 0; c < nx * ny; c++) { double s = 0; for (int k = nz - 1; k >= 0; k--) { s += beta[c * nz + k]; t[c * nz + k] = (s - 0.5 * beta[c * nz + k]) * d; } }
            else if (view == 3)   // into the sun: the viewer at +x
                for (int j = 0; j < ny; j++) for (int k = 0; k < nz; k++) { double s = 0; for (int i = nx - 1; i >= 0; i--) { int c = (i * ny + j) * nz + k; s += beta[c]; t[c] = (s - 0.5 * beta[c]) * d; } }
            else if (view == 1)   // the sun behind: the viewer at -x
                for (int j = 0; j < ny; j++) for (int k = 0; k < nz; k++) { double s = 0; for (int i = 0; i < nx; i++) { int c = (i * ny + j) * nz + k; s += beta[c]; t[c] = (s - 0.5 * beta[c]) * d; } }
            else                  // the sun from the left: the viewer at -y
                for (int i = 0; i < nx; i++) for (int k = 0; k < nz; k++) { double s = 0; for (int j = 0; j < ny; j++) { int c = (i * ny + j) * nz + k; s += beta[c]; t[c] = (s - 0.5 * beta[c]) * d; } }
            return t;
        }

        internal static readonly double[][] Views = { new[] { 0.0, 0.0, 1.0 }, new[] { -1.0, 0.0, 0.0 }, new[] { 0.0, -1.0, 0.0 }, new[] { 1.0, 0.0, 0.0 } };

        // The network on one input vector (28 values).
        internal static double Net(double[] x, double[] h1, double[] h2)
        {
            const int H = LightNetWeights.Hidden;
            for (int j = 0; j < H; j++) h1[j] = LightNetWeights.B0[j];
            for (int i = 0; i < LightNetWeights.Inputs; i++)
            {
                double v = (x[i] - LightNetWeights.Mx[i]) / LightNetWeights.Sx[i];
                for (int j = 0; j < H; j++) h1[j] += v * LightNetWeights.W0[i * H + j];
            }
            for (int j = 0; j < H; j++) h1[j] = Math.Max(h1[j], 0.0);
            for (int j = 0; j < H; j++) h2[j] = LightNetWeights.B1[j];
            for (int i = 0; i < H; i++) for (int j = 0; j < H; j++) h2[j] += h1[i] * LightNetWeights.W1[i * H + j];
            double y = LightNetWeights.B2[0];
            for (int i = 0; i < H; i++) y += Math.Max(h2[i], 0.0) * LightNetWeights.W2[i];
            return y;
        }

        // The later scatterings' source per cell for one view (0 where the extinction is 1e-4 / m or less), and the first scattering's light.
        internal static double[] LaterSource(double[] beta, int nx, int ny, int nz, double d, double mu0, int view, double[][] means, double[] light)
        {
            double[] sun = { Math.Sqrt(1 - mu0 * mu0), 0.0, -mu0 }, dv = Views[view];
            double cosSv = sun[0] * dv[0] + sun[1] * dv[1] + sun[2] * dv[2];
            var tup = ToViewer(beta, nx, ny, nz, d, 0);
            var tv = ToViewer(beta, nx, ny, nz, d, view);
            var src = new double[beta.Length];
            Parallel.For(0, nx, i =>
            {
                var x = new double[LightNetWeights.Inputs]; var h1 = new double[LightNetWeights.Hidden]; var h2 = new double[LightNetWeights.Hidden];
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        int c = (i * ny + j) * nz + k;
                        if (!(beta[c] > 1e-4)) continue;
                        int n = 0;
                        for (int b = 0; b < 6; b++) x[n++] = Lg(means[b][c]);
                        for (int b = 1; b < 6; b++) { double s = Box[b] / d; x[n++] = Lg(At(means[b], nx, ny, nz, i - s * sun[0], j - s * sun[1], k - s * sun[2])); }
                        double ts = -Math.Log(Math.Max(light[c], 1e-30));
                        foreach (double kk in Ks) x[n++] = Math.Exp(-kk * ts);
                        foreach (double kk in Ks) x[n++] = Math.Exp(-kk * tup[c]);
                        for (int b = 1; b < 6; b++) { double s = Box[b] / d; x[n++] = Lg(At(means[b], nx, ny, nz, i + s * dv[0], j + s * dv[1], k + s * dv[2])); }
                        foreach (double kk in Ks) x[n++] = Math.Exp(-kk * tv[c]);
                        x[n++] = cosSv; x[n++] = mu0; x[n++] = dv[2];
                        src[c] = Math.Max(Net(x, h1, h2), 0.0) * LightNetWeights.Ys * beta[c] / mu0 * CellScale(d);
                    }
            });
            return src;
        }

        // The six box means of the block (40 m cells: 1, 3, 5, 9, 17, 33 cells; coarser cells: the nearest odd number of cells, at
        // least one: a box smaller than a cell is the cell itself, B4.3c).
        internal static double[][] Means(double[] beta, int nx, int ny, int nz, double d)
        {
            var m = new double[6][];
            for (int b = 0; b < 6; b++) { int s = OddCells(Box[b] / d); m[b] = BoxMean(beta, nx, ny, nz, s, s); }
            return m;
        }

        internal static int OddCells(double cells) => Math.Max(1, 2 * (int)Math.Round((cells - 1) / 2.0) + 1);

        // The network's later source is in photons per 40 m cell (its training cells); a coarser cell holds (d / 40)^3 of them.
        internal static double CellScale(double d) => Math.Pow(d / 40.0, 3);

        // A picture's level as light_eval measures it: the sum of a source x the view's step weight exp(-(tv - b/2)) (1 - exp(-b)) / b.
        internal static double Level(double[] source, double[] beta, double[] tv, double d)
        {
            double s = 0;
            for (int c = 0; c < source.Length; c++)
            {
                if (source[c] == 0.0) continue;
                double bv = Math.Max(beta[c] * d, 1e-9);
                s += source[c] * Math.Exp(-(tv[c] - 0.5 * bv)) * (1 - Math.Exp(-bv)) / bv;
            }
            return s;
        }
    }
}
