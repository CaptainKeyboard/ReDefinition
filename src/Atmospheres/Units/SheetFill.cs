using System;

namespace ReDefinition.Atmospheres
{
    // A sheet kind's numbers beyond cover, thickness and water (G4, G7; gen5.py's sheet parameters and their defaults).
    internal sealed class SheetKind
    {
        internal double FieldSlope = 8.0 / 3.0;   // the 2D field's spectral slope (its amplitude spectrum k^-(slope + 1) / 2)
        internal double ReliefM = 60.0;           // the top's relief (gen5.py sh_relief; the top = lid + relief / 2 x a unit field)
        internal double RiseM = 1000.0;           // the height above the sheet's base where its water is reached (sh_rise)
        internal double Cap = 0.4;                // the largest extinction (sh_cap)
        internal double Fine = 0.45;              // the fine grain's strength (sh_fine)
        internal double Stretch = 1.0;            // the field drawn out along x (the wind) by this factor
        internal bool Even;                       // one thickness and one water through the layer (G6: frontal layers; mine, 774)

        internal static readonly SheetKind Low = new SheetKind();
        // the layers by lifting (altostratus as G4: grain 4 : 1, one thickness, the extinction = optical depth / thickness)
        internal static readonly SheetKind Layer = new SheetKind { Stretch = 4.0, Even = true };
        // deep convection's sheet under the tropopause, as measured (772): slope 1.6, relief 500 m, rise 1500 m, cap 0.012 / m
        internal static readonly SheetKind Anvil = new SheetKind { FieldSlope = 1.6, ReliefM = 500.0, RiseM = 1500.0, Cap = 0.012 };
    }

    // THE SHEET (AKTUELLER-PLAN E2, G4, G6, G7, B3.1, B3.2; gen5.py's sheet branch): a layer hung under the lid where a 2D field exceeds the
    // level that gives the sheet's cover; its thickness follows the field's excess (0.35 + 1.6 x excess^0.7 of the kind's thickness); the
    // top has a relief; the underside is ragged by the noise; the water rises with the height above the sheet's own base (reached RiseM
    // above it, never below 0.03 of it), thinning and ragged toward the rim, with the fine grain. Combined with what is already in the
    // block by the larger value (one cloud where a cumulus pokes into a sheet).
    internal static class SheetFill
    {
        // The sheet's columns from its 2D field s2 (unit variance), the level q per column (from the cover), the field's largest value,
        // the kind's thickness (m), the lid (m) and the relief field (unit variance).
        internal static void Columns(SheetKind kind, double[] s2, double[] q, double s2max, double thicknessM, double lidM, double[] relief,
                                     double[] top, double[] thick, double[] excess)
        {
            for (int i = 0; i < s2.Length; i++)
            {
                double ex = Math.Max(0.0, Math.Min(1.0, (s2[i] - q[i]) / Math.Max(s2max - q[i], 1e-6)));
                excess[i] = ex;
                thick[i] = s2[i] > q[i] ? (kind.Even ? thicknessM : thicknessM * (0.35 + 1.6 * Math.Pow(ex, 0.7))) : 0.0;
                top[i] = lidM + kind.ReliefM * 0.5 * relief[i];
            }
        }

        // The extinction of the sheet's columns into ext (kept where ext is larger).
        internal static void Extinction(SheetKind kind, UnitGrid g, double[] top, double[] thick, double[] excess, float[] coarse, float[] fine,
                                        double waterPerM, float[] ext)
        {
            int nz = g.Nz; double sq12 = Math.Sqrt(1.2);
            for (int c = 0; c < g.Nx * g.Ny; c++)
            {
                if (!(thick[c] > 0.0)) continue;
                double tp = top[c], bs = tp - thick[c], ex6 = excess[c] * 6.0;
                int b = c * nz;
                for (int k = 0; k < nz; k++)
                {
                    double z = g.Z(k);
                    if (!(z < tp)) continue;
                    int idx = b + k;
                    double fi = fine[idx], noise = (coarse[idx] + 0.45 * fi) / sq12;
                    if (!(z > bs - 80.0 * noise)) continue;
                    double rise = kind.Even ? 1.0 : Math.Max((z - bs) / kind.RiseM, 0.03);
                    double rim = Math.Max(0.05, Math.Min(1.0, (kind.Even ? 6.0 : ex6) + 0.5 * noise));
                    double e = Math.Min(waterPerM * rise * rim * Math.Exp(kind.Fine * fi), kind.Cap);
                    if (e > ext[idx]) ext[idx] = (float)e;
                }
            }
        }
    }
}
