using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // One Gaussian puff of a trail: centre, horizontal and vertical radius (the 1-sigma lengths) and the extinction at its centre (1 / m).
    internal struct TrailPuff
    {
        public double X, Y, Z, Rh, Rv, Amp;
    }

    // THE CIRRUS TRAIL (AKTUELLER-PLAN E1, G6, G7, B3.3; PRUEFPROTOKOLL 627, 664; cirrus3d.py): a HEAD (a tuft of three to five small puffs
    // where the ice forms) and a FALL STREAK hanging below and behind it in a curve (steep under the head, flattening with depth, drawn
    // back by the shear: the hook of cirrus uncinus), widening and thinning along its length; trails come in groups; fibres along the shear.
    // Heights are relative to the layer's own base (the offline block was 2.9 km deep and set with its heads near 8 km).
    internal static class CirrusTrail
    {
        internal const double Shear = 9.0;        // the streak's length behind the head per unit of its depth
        internal const int Stamps = 260;

        // The puffs of one group of trails round (gx, gy, gz); +x is the direction the heads move relative to the streaks (downwind).
        internal static void Group(ref UnitRandom rng, double gx, double gy, double gz, List<TrailPuff> output)
        {
            int trails = rng.Integer(5, 11);
            for (int t = 0; t < trails; t++)
            {
                double hx = gx + rng.Normal(0, 2500), hy = gy + rng.Normal(0, 1500), hz = gz + rng.Normal(0, 120);
                double depth = rng.Uniform(900, 2000), amp = rng.Uniform(0.6, 1.3) * 1.5e-3, wob = rng.Normal(0, 0.25);
                int heads = rng.Integer(3, 6);
                for (int h = 0; h < heads; h++)
                {
                    double px = hx + rng.Normal(0, 150), py = hy + rng.Normal(0, 150), pz = hz + rng.Normal(0, 60);
                    output.Add(new TrailPuff { X = px, Y = py, Z = pz, Rh = rng.Uniform(110, 200), Rv = rng.Uniform(70, 120), Amp = amp * 0.8 });
                }
                for (int i = 0; i < Stamps; i++)
                {
                    double s = i / (double)(Stamps - 1), w = 90 + 420 * s;
                    output.Add(new TrailPuff
                    {
                        X = hx - Shear * depth * Math.Pow(s, 1.9),
                        Y = hy + wob * Shear * depth * Math.Pow(s, 1.5) + 60 * Math.Sin(9 * s + hx),
                        Z = hz - depth * Math.Pow(s, 0.6),
                        Rh = w, Rv = 60 + 70 * s,
                        Amp = amp * (70.0 / 260.0) * Math.Exp(-2.2 * s) * Math.Pow(130.0 / w, 0.6),
                    });
                }
            }
        }

        // Adds the puffs into e (nx x ny x nz, x-major, z fastest; cells d sideways and dz up; periodic sideways, cut at the top and bottom).
        internal static void Fill(List<TrailPuff> puffs, int nx, int ny, int nz, double d, double dz, float[] e)
        {
            foreach (TrailPuff p in puffs)
            {
                int i0 = (int)((p.X - 3 * p.Rh) / d), i1 = (int)((p.X + 3 * p.Rh) / d) + 1;
                int j0 = (int)((p.Y - 3 * p.Rh) / d), j1 = (int)((p.Y + 3 * p.Rh) / d) + 1;
                int k0 = Math.Max(0, (int)((p.Z - 3 * p.Rv) / dz)), k1 = Math.Min(nz, (int)((p.Z + 3 * p.Rv) / dz) + 1);
                if (k0 >= k1) continue;
                var gz = new double[k1 - k0];
                for (int k = k0; k < k1; k++) { double v = ((k + 0.5) * dz - p.Z) / p.Rv; gz[k - k0] = Math.Exp(-0.5 * v * v); }
                for (int i = i0; i < i1; i++)
                {
                    double vx = ((i + 0.5) * d - p.X) / p.Rh, gx = p.Amp * Math.Exp(-0.5 * vx * vx);
                    int ii = ((i % nx) + nx) % nx;
                    for (int j = j0; j < j1; j++)
                    {
                        double vy = ((j + 0.5) * d - p.Y) / p.Rh, gxy = gx * Math.Exp(-0.5 * vy * vy);
                        int b = (ii * ny + (((j % ny) + ny) % ny)) * nz;
                        for (int k = k0; k < k1; k++) e[b + k] += (float)(gxy * gz[k - k0]);
                    }
                }
            }
        }

        // The fibres: e x clip(1 + 0.9 x a noise drawn out along x (Gaussian of 600 x 150 x 60 m: cirrus3d.py's 6 x 1.5 x 1 cells of
        // 100 x 100 x 60 m; unit variance), 0.1, 3).
        internal static void Fibres(ref UnitRandom rng, int nx, int ny, int nz, float[] e, double d = 100.0, double dz = 60.0)
        {
            int n = nx * ny * nz;
            var f = new double[n];
            for (int i = 0; i < n; i++) f[i] = rng.Normal();
            f = Gauss1(f, nx, ny, nz, 0, 600.0 / d); f = Gauss1(f, nx, ny, nz, 1, 150.0 / d); f = Gauss1(f, nx, ny, nz, 2, 60.0 / dz);
            double s = 0, s2 = 0; for (int i = 0; i < n; i++) { s += f[i]; s2 += f[i] * f[i]; }
            double sd = Math.Sqrt(s2 / n - (s / n) * (s / n));
            for (int i = 0; i < n; i++) e[i] *= (float)Math.Max(0.1, Math.Min(3.0, 1.0 + 0.9 * f[i] / sd));
        }

        // A 1D Gaussian (wrapped, truncate 4) along one axis of an nx x ny x nz block.
        private static double[] Gauss1(double[] a, int nx, int ny, int nz, int axis, double sigma)
        {
            int rad = (int)(4.0 * sigma + 0.5); var w = new double[2 * rad + 1]; double ws = 0;
            for (int i = -rad; i <= rad; i++) { w[i + rad] = Math.Exp(-0.5 * i * i / (sigma * sigma)); ws += w[i + rad]; }
            for (int i = 0; i < w.Length; i++) w[i] /= ws;
            int len = axis == 0 ? nx : (axis == 1 ? ny : nz), stride = axis == 0 ? ny * nz : (axis == 1 ? nz : 1);
            var o = new double[a.Length];
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        int pos = axis == 0 ? i : (axis == 1 ? j : k), b = (i * ny + j) * nz + k - pos * stride;
                        double acc = 0;
                        for (int q = -rad; q <= rad; q++) acc += w[q + rad] * a[b + (((pos + q) % len) + len) % len * stride];
                        o[(i * ny + j) * nz + k] = acc;
                    }
            return o;
        }
    }
}
