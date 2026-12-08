using System;

namespace ReDefinition.Atmospheres
{
    // THE NOISE VOLUMES OF THE CPU FILL (gen5.py fbm()): a periodic Gaussian field with the power spectrum amplitude k^(-slope / 2),
    // waves below kmin cycles per block side removed, made by an inverse FFT of random phases, cut to the block's height and scaled to
    // mean 0 and unit variance. coarse = slope 11/3; fine = slope 2.6 from the twelfth wave. The GPU's noise volumes (B6) are a separate
    // matter; this is the CPU twin's and the checks' noise, statistically the same as the offline generator's (not the same numbers).
    internal static class SpectralNoise
    {
        // The two volumes of the CPU fill on a block of nx x ny x nz cells. coarseKmin: the lowest wave kept in the coarse volume, in
        // waves per block side (gen5.py: 1). UNITS: the build's value is set by B1.3 (see CoarseKmin).
        internal static void Pair(int nx, int ny, int nz, ulong seed, out float[] coarse, out float[] fine, double coarseKmin = CoarseKmin)
        {
            int nzFft = 128; while (nzFft < nz) nzFft *= 2;
            coarse = Make(nx, ny, nzFft, nz, 11.0 / 3.0, seed, coarseKmin * nx / 256.0);
            fine = Make(nx, ny, nzFft, nz, 2.6, seed + 1000, 12.0 * nx / 256.0);
        }

        // B1.3: with the waves longer than a quarter of a 10.24 km block in the coarse volume, a block's remnants all stand on one
        // noise wave and its amount comes out 0.5 to 3 times the asked one; without them see PRUEFPROTOKOLL 767.
        internal const double CoarseKmin = 4.0;

        // A field of nx x ny x nzFft (all powers of two), returned cut to nx x ny x nz (x-major, z fastest).
        internal static float[] Make(int nx, int ny, int nzFft, int nz, double slope, ulong seed, double kmin = 1.0)
        {
            int n = nx * ny * nzFft;
            var re = new double[n];
            var im = new double[n];
            var rng = new UnitRandom(UnitRandom.Hash(seed, 0x5EC7, (long)(slope * 1000.0), (long)(kmin * 1000.0)));
            double kcut = kmin / nx;
            for (int i = 0; i < nx; i++)
            {
                double kx = Freq(i, nx);
                for (int j = 0; j < ny; j++)
                {
                    double ky = Freq(j, ny);
                    for (int k = 0; k < nzFft; k++)
                    {
                        double kz = Freq(k, nzFft);
                        double kk = Math.Sqrt(kx * kx + ky * ky + kz * kz);
                        if (i == 0 && j == 0 && k == 0) kk = 1.0;
                        double amp = kk < kcut ? 0.0 : Math.Pow(kk, -slope / 2.0);
                        // numpy's irfftn (gen5.py, on which the values of row 759 were calibrated) weighs the planes kz = 0 and kz = Nyquist half as
                        // much as a full complex field does: the same here, so the noise has gen5's spectrum (lag-1 correlation 0.90 against 0.95)
                        if (k == 0 || k == nzFft / 2) amp *= 0.70710678118654752;
                        double ph = 2.0 * Math.PI * rng.Next();
                        int idx = (i * ny + j) * nzFft + k;
                        re[idx] = amp * Math.Cos(ph);
                        im[idx] = amp * Math.Sin(ph);
                    }
                }
            }
            re[0] = 0.0; im[0] = 0.0;
            Fft3(re, im, nx, ny, nzFft);
            double sum = 0.0, sum2 = 0.0;
            for (int i = 0; i < n; i++) { sum += re[i]; sum2 += re[i] * re[i]; }
            double mean = sum / n, sd = Math.Sqrt(Math.Max(sum2 / n - mean * mean, 1e-300));
            var outp = new float[nx * ny * nz];
            for (int c = 0; c < nx * ny; c++)
                for (int k = 0; k < nz; k++)
                    outp[c * nz + k] = (float)((re[c * nzFft + k] - mean) / sd);
            return outp;
        }

        // A periodic 2D field nx x ny (x-major) with the amplitude spectrum k^(-slope / 2), x frequencies multiplied by stretchX (structures
        // drawn out along x), mean 0, unit variance (gen5.py fbm((N, N), slope, aniso=(stretch, 1)); numpy's weighting of the last axis).
        internal static double[] Make2(int nx, int ny, double slope, ulong seed, double stretchX = 1.0, double kmin = 0.0)
        {
            double kcut = kmin / nx;
            int n = nx * ny; var re = new double[n]; var im = new double[n];
            var rng = new UnitRandom(UnitRandom.Hash(seed, 0x2D2D, (long)(slope * 1000.0), (long)(stretchX * 1000.0)));
            for (int i = 0; i < nx; i++)
            {
                double kx = Freq(i, nx) * stretchX;
                for (int j = 0; j < ny; j++)
                {
                    double ky = Freq(j, ny), kk = Math.Sqrt(kx * kx + ky * ky);
                    if (i == 0 && j == 0) kk = 1.0;
                    double amp = Math.Pow(kk, -slope / 2.0);
                    if (Math.Sqrt(Freq(i, nx) * Freq(i, nx) + ky * ky) < kcut) amp = 0.0;      // waves longer than nx / kmin cells taken out
                    if (j == 0 || j == ny / 2) amp *= 0.70710678118654752;
                    double ph = 2.0 * Math.PI * rng.Next();
                    re[i * ny + j] = amp * Math.Cos(ph); im[i * ny + j] = amp * Math.Sin(ph);
                }
            }
            re[0] = 0; im[0] = 0;
            var br = new double[Math.Max(nx, ny)]; var bi = new double[Math.Max(nx, ny)];
            for (int i = 0; i < nx; i++)
            {
                for (int j = 0; j < ny; j++) { br[j] = re[i * ny + j]; bi[j] = im[i * ny + j]; }
                Fft(br, bi, ny);
                for (int j = 0; j < ny; j++) { re[i * ny + j] = br[j]; im[i * ny + j] = bi[j]; }
            }
            for (int j = 0; j < ny; j++)
            {
                for (int i = 0; i < nx; i++) { br[i] = re[i * ny + j]; bi[i] = im[i * ny + j]; }
                Fft(br, bi, nx);
                for (int i = 0; i < nx; i++) re[i * ny + j] = br[i];
            }
            double s = 0, s2 = 0; for (int i = 0; i < n; i++) { s += re[i]; s2 += re[i] * re[i]; }
            double m = s / n, sd = Math.Sqrt(Math.Max(s2 / n - m * m, 1e-300));
            for (int i = 0; i < n; i++) re[i] = (re[i] - m) / sd;
            return re;
        }

        private static double Freq(int i, int n) => (i <= (n - 1) / 2 ? i : i - n) / (double)n;

        // An in-place complex FFT along each of the three axes (the sign does not matter for random phases).
        private static void Fft3(double[] re, double[] im, int nx, int ny, int nz)
        {
            int nmax = Math.Max(nx, Math.Max(ny, nz));
            var br = new double[nmax]; var bi = new double[nmax];
            for (int c = 0; c < nx * ny; c++)
            {
                int b = c * nz;
                for (int k = 0; k < nz; k++) { br[k] = re[b + k]; bi[k] = im[b + k]; }
                Fft(br, bi, nz);
                for (int k = 0; k < nz; k++) { re[b + k] = br[k]; im[b + k] = bi[k]; }
            }
            for (int i = 0; i < nx; i++)
                for (int k = 0; k < nz; k++)
                {
                    for (int j = 0; j < ny; j++) { int idx = (i * ny + j) * nz + k; br[j] = re[idx]; bi[j] = im[idx]; }
                    Fft(br, bi, ny);
                    for (int j = 0; j < ny; j++) { int idx = (i * ny + j) * nz + k; re[idx] = br[j]; im[idx] = bi[j]; }
                }
            for (int j = 0; j < ny; j++)
                for (int k = 0; k < nz; k++)
                {
                    for (int i = 0; i < nx; i++) { int idx = (i * ny + j) * nz + k; br[i] = re[idx]; bi[i] = im[idx]; }
                    Fft(br, bi, nx);
                    for (int i = 0; i < nx; i++) { int idx = (i * ny + j) * nz + k; re[idx] = br[i]; im[idx] = bi[i]; }
                }
        }

        // Iterative radix-2 FFT of the first n values (n a power of two).
        internal static void Fft(double[] re, double[] im, int n)
        {
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len, wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1.0, ci = 0.0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = a + len / 2;
                        double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        double nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                    }
                }
            }
        }
    }
}
