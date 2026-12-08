using System;
using System.Threading.Tasks;

namespace ReDefinition.Atmospheres
{
    // THE LIGHT OF COARSE CELLS (AKTUELLER-PLAN B4.4; PRUEFPROTOKOLL 782, 783): what a coarse cell can know of the cloud below it, and the
    // coarse twin's own source the learned factor corrects. A coarse block of nx x ny x nz cells of d metres carries per cell the mean
    // extinction, the cloud fraction and the clumping (from the fine fill, or later from the coarse fill's statistics).
    internal sealed class CoarseBlock
    {
        internal int Nx, Ny, Nz;
        internal double D;
        internal double[] Mean, Fraction, Clump;

        // The coarse block of a fine block (cells s x s x s fine cells; nz the coarse layers kept).
        internal static CoarseBlock From(double[] fine, int fx, int fy, int fz, double fd, int s)
        {
            int nx = fx / s, ny = fy / s, nz = fz / s;
            var c = new CoarseBlock { Nx = nx, Ny = ny, Nz = nz, D = fd * s, Mean = new double[nx * ny * nz], Fraction = new double[nx * ny * nz], Clump = new double[nx * ny * nz] };
            var sq = new double[nx * ny * nz];
            double k = 1.0 / (s * s * s);
            for (int i = 0; i < nx * s; i++) for (int j = 0; j < ny * s; j++) for (int z = 0; z < nz * s; z++)
            {
                double b = fine[(i * fy + j) * fz + z]; int idx = ((i / s) * ny + j / s) * nz + z / s;
                c.Mean[idx] += b * k; sq[idx] += b * b * k; if (b > 1e-4) c.Fraction[idx] += k;
            }
            for (int i = 0; i < c.Mean.Length; i++) c.Clump[i] = c.Mean[i] > 1e-9 ? Math.Log10(Math.Max(sq[i] / (c.Mean[i] * c.Mean[i]), 1.0)) : 0.0;
            return c;
        }
    }

    internal static class CoarseLight
    {
        internal const int Inputs = 25;
        internal static readonly int[] Boxes = { 3, 5, 9 };
        private static readonly double[] Ks = { 1.0, 0.3, 0.1 };

        private static double Lg(double a) => Math.Log10(a + 1e-5) + 5.0;

        // The 25 inputs of every cell with a mean above 1e-5 / m, for one sun and one axis view (LightTwin.Views); rows of Inputs values.
        internal static float[] Features(CoarseBlock c, double mu0, int view, double[] light, out int[] cells)
        {
            int n = c.Nx * c.Ny * c.Nz;
            var means = new double[Boxes.Length][];
            for (int b = 0; b < Boxes.Length; b++) means[b] = LightTwin.BoxMean(c.Mean, c.Nx, c.Ny, c.Nz, Boxes[b], Boxes[b]);
            double[] up = LightTwin.ToViewer(c.Mean, c.Nx, c.Ny, c.Nz, c.D, 0), tv = LightTwin.ToViewer(c.Mean, c.Nx, c.Ny, c.Nz, c.D, view);
            double[] sun = { Math.Sqrt(1 - mu0 * mu0), 0.0, -mu0 }, dv = LightTwin.Views[view];
            double cos = sun[0] * dv[0] + sun[1] * dv[1] + sun[2] * dv[2], cell = Math.Log(c.D / 40.0, 2);
            int count = 0; for (int i = 0; i < n; i++) if (c.Mean[i] > 1e-5) count++;
            cells = new int[count]; var x = new float[count * Inputs];
            int r = 0;
            for (int i = 0; i < c.Nx; i++) for (int j = 0; j < c.Ny; j++) for (int k = 0; k < c.Nz; k++)
            {
                int idx = (i * c.Ny + j) * c.Nz + k;
                if (!(c.Mean[idx] > 1e-5)) continue;
                cells[r] = idx; int o = r * Inputs, q = 0;
                x[o + q++] = (float)Lg(c.Mean[idx]); x[o + q++] = (float)c.Fraction[idx]; x[o + q++] = (float)c.Clump[idx];
                for (int b = 0; b < Boxes.Length; b++) x[o + q++] = (float)Lg(means[b][idx]);
                for (int b = 0; b < Boxes.Length; b++) x[o + q++] = (float)Lg(LightTwin.At(means[b], c.Nx, c.Ny, c.Nz, i - Boxes[b] * sun[0], j - Boxes[b] * sun[1], k - Boxes[b] * sun[2]));
                for (int b = 0; b < Boxes.Length; b++) x[o + q++] = (float)Lg(LightTwin.At(means[b], c.Nx, c.Ny, c.Nz, i + Boxes[b] * dv[0], j + Boxes[b] * dv[1], k + Boxes[b] * dv[2]));
                double ts = -Math.Log(Math.Max(light[idx], 1e-30));
                foreach (double kk in Ks) x[o + q++] = (float)Math.Exp(-kk * ts);
                foreach (double kk in Ks) x[o + q++] = (float)Math.Exp(-kk * up[idx]);
                foreach (double kk in Ks) x[o + q++] = (float)Math.Exp(-kk * tv[idx]);
                x[o + q++] = (float)cos; x[o + q++] = (float)mu0; x[o + q++] = (float)dv[2]; x[o + q++] = (float)cell;
                r++;
            }
            return x;
        }
    }
}
