using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // THE COARSE FILL (AKTUELLER-PLAN B4.3a; PRUEFPROTOKOLL 617, 729): a volume whose cells are larger than the units' own detail takes each
    // unit's optical volume CONSERVATIVELY instead of sampling it at the cell centres (sampled, a unit of two cells loses two thirds to nine
    // tenths of its water, 729). The unit's volume (UnitVolume's table by radius, whole or remnant) is split among its domes by their
    // ellipsoid volumes; a dome's share among the cells by the share of 4 x 4 x 4 points of its box that lie inside it (mine). The result is
    // the cell's mean extinction (1 / m); the column rule and the noise of the fine fill are not applied (they are inside the table).
    internal static class UnitSplat
    {
        internal const int Points = 4;

        // Adds the units' volumes into ext (a block of g's cells). units: each unit's domes (as CumulusUnit.Build gave them), its radius.
        internal static void Fill(UnitGrid g, List<KeyValuePair<double, List<UnitSphere>>> units, UnitVolume table, float[] ext)
        {
            double cellVolume = g.D * g.D * g.D;
            var add = new Dictionary<int, double>();
            foreach (var u in units)
            {
                List<UnitSphere> domes = u.Value;
                if (domes.Count == 0) continue;
                bool remnant = domes[0].Remnant;
                double v = table.Of(u.Key, remnant);
                double total = 0; foreach (UnitSphere s in domes) total += s.R * s.R * s.R * s.Vs;
                if (!(total > 0)) continue;
                foreach (UnitSphere s in domes)
                {
                    double share = v * s.R * s.R * s.R * s.Vs / total;
                    add.Clear(); int inside = 0;
                    for (int a = 0; a < Points; a++)
                        for (int b = 0; b < Points; b++)
                            for (int c = 0; c < Points; c++)
                            {
                                double ox = ((a + 0.5) / Points * 2 - 1), oy = ((b + 0.5) / Points * 2 - 1), oz = ((c + 0.5) / Points * 2 - 1);
                                if (ox * ox + oy * oy + oz * oz > 1.0) continue;
                                double zr = oz * s.R * s.Vs;
                                double x = s.X + ox * s.R + s.ShX * zr - g.X0, y = s.Y + oy * s.R + s.ShY * zr - g.Y0, z = s.Z + zr - g.Z0;
                                int i = (int)Math.Floor(x / g.D), j = (int)Math.Floor(y / g.D), k = (int)Math.Floor(z / g.D);
                                if (g.Periodic) { i = ((i % g.Nx) + g.Nx) % g.Nx; j = ((j % g.Ny) + g.Ny) % g.Ny; }
                                inside++;
                                if (i < 0 || i >= g.Nx || j < 0 || j >= g.Ny || k < 0 || k >= g.Nz) continue;
                                int idx = (i * g.Ny + j) * g.Nz + k;
                                add.TryGetValue(idx, out double w); add[idx] = w + 1.0;
                            }
                    if (inside == 0) continue;
                    foreach (var kv in add) ext[kv.Key] += (float)(share * kv.Value / inside / cellVolume);
                }
            }
        }
    }
}
