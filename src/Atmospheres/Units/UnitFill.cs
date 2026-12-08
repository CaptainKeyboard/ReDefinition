using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // A regular block of cells (x-major, z fastest: index = (i * Ny + j) * Nz + k), cell size D metres, the corner of cell (0, 0, 0) at
    // (X0, Y0, 0); Periodic: the sides wrap (the offline test blocks; a region of the planet does not).
    internal sealed class UnitGrid
    {
        internal readonly int Nx, Ny, Nz;
        internal readonly double D, X0, Y0, Z0;
        internal readonly bool Periodic;

        // z0: the height of the block's bottom (cell k spans z0 + k D .. z0 + (k + 1) D).
        internal UnitGrid(int nx, int ny, int nz, double d, double x0 = 0.0, double y0 = 0.0, bool periodic = false, double z0 = 0.0)
        {
            Nx = nx; Ny = ny; Nz = nz; D = d; X0 = x0; Y0 = y0; Z0 = z0; Periodic = periodic;
        }

        internal int Count => Nx * Ny * Nz;
        internal double Z(int k) => Z0 + (k + 0.5) * D;
    }

    // THE CPU FILL OF THE CUMULUS UNITS (AKTUELLER-PLAN G0 c on the CPU, the twin the GPU fill is checked against): the domes are put
    // into a field of "how far inside" (1 at a dome's centre, 0 at its rim), full units and remnants apart; the extinction then follows
    // gen5.py generate() line for line: the noise erodes toward the base and raggs the remnants, the water rises with the height in the
    // column's cloud and with the column's depth (row 759), dense cores, capped at 0.4 / m.
    internal static class UnitFill
    {
        internal const double WaterPerM = 0.019;     // row 759 / G1
        internal const double WaterExponent = 0.8;   // row 759
        internal const double Cap = 0.4;             // gen5.py cu_cap

        // Puts every dome of the list into qf (full units) and qr (remnants); both start at -9 (gen5.py's empty value).
        internal static void Put(UnitGrid g, List<UnitSphere> domes, float[] qf, float[] qr)
        {
            foreach (UnitSphere s in domes) Put(g, s, s.Remnant ? qr : qf);
        }

        // gen5.py put(): the box of 1.6 radii (widened by the shear), the value 1 - (distance / r)^2 kept where it is the largest.
        internal static void Put(UnitGrid g, UnitSphere s, float[] q)
        {
            double D = g.D;
            double cx = s.X - g.X0, cy = s.Y - g.Y0, cz = s.Z - g.Z0, r = s.R, vs = s.Vs;
            double ex = 1.6 * r * (1.0 + vs * Math.Max(Math.Abs(s.ShX), Math.Abs(s.ShY)));
            int i0 = Trunc((cx - ex) / D), i1 = Trunc((cx + ex) / D) + 1;
            int j0 = Trunc((cy - ex) / D), j1 = Trunc((cy + ex) / D) + 1;
            int k0 = Math.Max(0, Trunc((cz - 1.6 * r * vs) / D)), k1 = Math.Min(g.Nz, Trunc((cz + 1.6 * r * vs) / D) + 1);
            if (k0 >= k1) return;
            double inv = 1.0 / (r * r);
            for (int i = i0; i < i1; i++)
            {
                int ii = g.Periodic ? Wrap(i, g.Nx) : i;
                if (ii < 0 || ii >= g.Nx) continue;
                double px = (i + 0.5) * D - cx;
                for (int j = j0; j < j1; j++)
                {
                    int jj = g.Periodic ? Wrap(j, g.Ny) : j;
                    if (jj < 0 || jj >= g.Ny) continue;
                    double py = (j + 0.5) * D - cy;
                    int baseIndex = (ii * g.Ny + jj) * g.Nz;
                    for (int k = k0; k < k1; k++)
                    {
                        double zr = (k + 0.5) * D - cz;
                        double dx = px - s.ShX * zr, dy = py - s.ShY * zr, dz = zr / vs;
                        double v = 1.0 - (dx * dx + dy * dy + dz * dz) * inv;
                        int idx = baseIndex + k;
                        if (v > q[idx]) q[idx] = (float)v;
                    }
                }
            }
        }

        // The extinction (1 / m) from the two fields and the two noise volumes (coarse: spectral slope 11/3; fine: 2.6 from the twelfth
        // wave up; each of unit variance), between the base and the top of the block.
        internal static void Extinction(UnitGrid g, float[] qf, float[] qr, float[] coarse, float[] fine, double baseM, float[] ext,
                                        double waterPerM = WaterPerM, double waterExponent = WaterExponent)
        {
            int nz = g.Nz;
            double sq12 = Math.Sqrt(1.2);
            for (int c = 0; c < g.Nx * g.Ny; c++)
            {
                int b = c * nz;
                int top = -1;
                for (int k = nz - 1; k >= 0; k--) if (qf[b + k] > 0f) { top = k; break; }
                double colmax = top >= 0 ? g.Z(top) : baseM + 200.0;
                double span = Math.Max(colmax - baseM, 80.0);
                double depthFactor = Math.Pow(Math.Max(colmax - baseM, 60.0) / 200.0, waterExponent);
                for (int k = 0; k < nz; k++)
                {
                    int idx = b + k;
                    double z = g.Z(k);
                    if (z < baseM) { ext[idx] = 0f; continue; }
                    double hrel = Math.Max(0.0, Math.Min(1.0, (z - baseM) / span));
                    double co = coarse[idx], fi = fine[idx];
                    double noise = (co + 0.45 * fi) / sq12;
                    double wf = 1.6 * qf[idx] + (0.10 + 0.55 * Math.Pow(1.0 - hrel, 1.5)) * co + (0.10 + 0.25 * (1.0 - hrel)) * fi;
                    double w = Math.Max(wf, qr[idx] + 0.8 * noise);
                    if (!(w > 0.0)) { ext[idx] = 0f; continue; }
                    double wat = (waterPerM / 0.45) * (0.4 + 1.2 * hrel) * depthFactor;
                    double sh = Math.Max(0.03, Math.Min(1.0, w / 1.3));
                    double e = wat * 0.45 * sh * sh * Math.Exp(0.45 * fi);
                    ext[idx] = (float)Math.Min(e, Cap);
                }
            }
        }

        internal static float[] Empty(UnitGrid g)
        {
            var q = new float[g.Count];
            for (int i = 0; i < q.Length; i++) q[i] = -9f;
            return q;
        }

        // Python's int(): toward zero.
        private static int Trunc(double v) => (int)v;

        private static int Wrap(int i, int n) { int m = i % n; return m < 0 ? m + n : m; }
    }
}
