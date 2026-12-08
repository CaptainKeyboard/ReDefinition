using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // A UNIT'S OPTICAL VOLUME BY ITS RADIUS (AKTUELLER-PLAN G2: "the hand-down's optical-volume table is computed from the units under
    // that law"): the extinction of one unit alone, summed over its cells x the cell's volume (m^2: the area it covers times its mean
    // optical depth), averaged over seeds, for whole units and for remnants apart. The placement asks it to turn an amount (mean optical
    // depth) into a number of units. Computed with the CPU fill at 40 m, the cell size the unit values were calibrated on.
    internal sealed class UnitVolume
    {
        internal readonly double[] Radii, Full, Remnant;

        internal UnitVolume(double[] radii, double[] full, double[] remnant) { Radii = radii; Full = full; Remnant = remnant; }

        // Each unit is filled alone into a periodic 256 x 256 x NZ block of 40 m (10.24 km), centred, on that block's noise.
        internal static UnitVolume Compute(double baseM, double lidM, int seeds = 40, ulong seed = 12345, double waterExponent = UnitFill.WaterExponent, double coarseKmin = SpectralNoise.CoarseKmin)
        {
            const int N = 256; const double D = 40.0;
            int nz = Math.Min(128, (int)Math.Ceiling((lidM + 200.0) / D));
            var g = new UnitGrid(N, N, nz, D, periodic: true);
            SpectralNoise.Pair(N, N, nz, seed, out float[] coarse, out float[] fine, coarseKmin);
            double[] radii = { 50, 70, 100, 140, 200, 280, 400, 560, 700 };
            var full = new double[radii.Length]; var rem = new double[radii.Length];
            float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
            var domes = new List<UnitSphere>();
            for (int ri = 0; ri < radii.Length; ri++)
            {
                int nFull = 0, nRem = 0; double sFull = 0, sRem = 0;
                var rng = UnitRandom.For(seed, 0x0717, ri);
                for (int attempt = 0; attempt < 8 * seeds && (nFull < seeds || nRem < seeds); attempt++)
                {
                    domes.Clear();
                    // anywhere in the block: a remnant is the noise above a level, and the coarse noise changes over kilometres, so the
                    // volume is averaged over the noise as the units of a region meet it (centred units gave a third of the remnants' volume, B1.3)
                    double cx = rng.Uniform(0, N * D), cy = rng.Uniform(0, N * D);
                    CumulusUnit.Build(ref rng, cx, cy, radii[ri], baseM, lidM, 0.0, domes);
                    bool remnant = domes[0].Remnant;
                    if (remnant ? nRem >= seeds : nFull >= seeds) continue;
                    Array.Copy(Minus9(g.Count), qf, g.Count); Array.Copy(Minus9(g.Count), qr, g.Count);
                    UnitFill.Put(g, domes, qf, qr);
                    UnitFill.Extinction(g, qf, qr, coarse, fine, baseM, ext, UnitFill.WaterPerM, waterExponent);
                    double v = 0; for (int i = 0; i < ext.Length; i++) v += ext[i];
                    v *= D * D * D;
                    if (remnant) { sRem += v; nRem++; } else { sFull += v; nFull++; }
                }
                full[ri] = sFull / Math.Max(nFull, 1); rem[ri] = sRem / Math.Max(nRem, 1);
            }
            // made monotone in the radius (row 749: the raw table is not)
            for (int i = 1; i < radii.Length; i++) { full[i] = Math.Max(full[i], full[i - 1]); rem[i] = Math.Max(rem[i], rem[i - 1]); }
            return new UnitVolume(radii, full, rem);
        }

        private static float[] minus9;
        private static float[] Minus9(int n)
        {
            if (minus9 == null || minus9.Length != n) { minus9 = new float[n]; for (int i = 0; i < n; i++) minus9[i] = -9f; }
            return minus9;
        }

        // log-log interpolation; beyond the ends the power of the last pair.
        internal double Of(double r, bool remnant)
        {
            double[] v = remnant ? Remnant : Full;
            int i = 1;
            while (i < Radii.Length - 1 && Radii[i] < r) i++;
            double t = (Math.Log(r) - Math.Log(Radii[i - 1])) / (Math.Log(Radii[i]) - Math.Log(Radii[i - 1]));
            return Math.Exp(Math.Log(Math.Max(v[i - 1], 1e-9)) + t * (Math.Log(Math.Max(v[i], 1e-9)) - Math.Log(Math.Max(v[i - 1], 1e-9))));
        }

        // The radius of a whole unit with the optical volume v.
        internal double RadiusOf(double v)
        {
            for (int i = 1; i < Radii.Length; i++)
            {
                if (Full[i] >= v || i == Radii.Length - 1)
                {
                    double a = Math.Log(Math.Max(Full[i - 1], 1e-9)), b = Math.Log(Math.Max(Full[i], 1e-9));
                    double t = b > a ? (Math.Log(Math.Max(v, 1e-9)) - a) / (b - a) : 1.0;
                    return Math.Exp(Math.Log(Radii[i - 1]) + t * (Math.Log(Radii[i]) - Math.Log(Radii[i - 1])));
                }
            }
            return Radii[Radii.Length - 1];
        }
    }
}
