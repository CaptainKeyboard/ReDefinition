using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // One placed unit: where, how large, and the seed its domes are drawn from (the same unit on the CPU and the GPU).
    internal struct PlacedUnit
    {
        public double X, Y, R;
        public ulong Seed;
    }

    // THE CUMULUS PLACED AGAINST THE AMOUNT (AKTUELLER-PLAN G0 b, G1, G6, G7; rows 729, 730, 739, 749): the plane is cut into tiles of 500 m;
    // a tile gets a Poisson number of units whose expected optical volume is the amount there x the tile's area x the placement field;
    // radii follow the power law of the kind; no unit holds more than 0.3 of the amount asked within 3 km (a larger draw is made smaller
    // to that volume). Every tile is drawn from its own seed, so any region is the same whichever tiles are asked first (requirement 18).
    // The offline generator placed against one global sum with a re-weighting by the local lack; this is the build's form of it.
    internal sealed class CumulusPlacement
    {
        internal const double Tile = 500.0;
        internal const double FieldLength = 1520.0;     // the placement field's smoothing (gen5.py cu_clu = 38 cells of 40 m)
        internal double FieldStrength = 1.6;            // gen5.py cu_clv (deep convection's cumulus: 0.4, 772)
        internal const double ShareBound = 0.3;         // row 739
        internal const double BudgetLength = 3000.0;    // row 739, G6

        internal double MinRadius = 50.0, MaxRadius = 700.0, Slope = 1.8;
        internal readonly UnitVolume Volume;
        internal readonly ulong Seed;

        private const int Quantiles = 64;

        internal CumulusPlacement(UnitVolume volume, ulong seed) { Volume = volume; Seed = seed; }

        // A measured factor (made / asked in filled fields, B1.3): the units of a field hold more than the same units alone (a column's
        // top is the highest of the units in it, which raises the water of the lower ones); the expected volume is multiplied by it.
        internal double FieldFactor = 1.0;

        // The units of every tile that meets the rectangle [x0, x1) x [y0, y1); amount(x, y) is the mean optical depth asked there.
        internal void Units(double x0, double y0, double x1, double y1, Func<double, double, double> amount, List<PlacedUnit> output)
        {
            long i0 = (long)Math.Floor(x0 / Tile), i1 = (long)Math.Floor((x1 - 1e-9) / Tile);
            long j0 = (long)Math.Floor(y0 / Tile), j1 = (long)Math.Floor((y1 - 1e-9) / Tile);
            // the placement weight exp(1.6 g) over its own mean within the budget length (a Gaussian of 3 km): the field gathers the units
            // inside a neighbourhood and does not change the amount of the neighbourhood (gen5.py did the same by the lack within 3 km)
            // Conserving form: each tile s hands its amount to the tiles t round it in proportion to K(t - s) x e(t) / M(s), with
            // M(s) = sum over t of K(t - s) e(t) and K a normalised Gaussian of the budget length; so w(t) = e(t) x sum over s of K(t - s) /
            // M(s), and the weights of a neighbourhood sum to its number of tiles (a plain e / M loses a quarter, B1.3).
            int rb = (int)Math.Ceiling(3.0 * BudgetLength / Tile);
            int ni = (int)(i1 - i0 + 1) + 4 * rb, nj = (int)(j1 - j0 + 1) + 4 * rb;
            var e = new double[ni * nj];
            for (int a = 0; a < ni; a++)
                for (int b = 0; b < nj; b++)
                    e[a * nj + b] = Math.Exp(FieldStrength * Field(i0 - 2 * rb + a, j0 - 2 * rb + b));
            double sig = BudgetLength / Tile;
            var k = new double[2 * rb + 1]; double ks = 0;
            for (int d = -rb; d <= rb; d++) { k[d + rb] = Math.Exp(-0.5 * d * d / (sig * sig)); ks += k[d + rb]; }
            for (int d = 0; d < k.Length; d++) k[d] /= ks;
            var invM = new double[ni * nj];
            for (int a = rb; a < ni - rb; a++)
                for (int b = rb; b < nj - rb; b++)
                {
                    double s = 0;
                    for (int da = -rb; da <= rb; da++) { double ka = k[da + rb]; int row = (a + da) * nj + b; for (int db = -rb; db <= rb; db++) s += ka * k[db + rb] * e[row + db]; }
                    invM[a * nj + b] = 1.0 / s;
                }
            for (long i = i0; i <= i1; i++)
                for (long j = j0; j <= j1; j++)
                {
                    int a = (int)(i - i0) + 2 * rb, b = (int)(j - j0) + 2 * rb;
                    double s = 0;
                    for (int da = -rb; da <= rb; da++) { double ka = k[da + rb]; int row = (a + da) * nj + b; for (int db = -rb; db <= rb; db++) s += ka * k[db + rb] * invM[row + db]; }
                    TileUnits(i, j, amount, e[a * nj + b] * s, output);
                }
        }

        internal void TileUnits(long i, long j, Func<double, double, double> amount, double w, List<PlacedUnit> output)
        {
            double xc = (i + 0.5) * Tile, yc = (j + 0.5) * Tile;
            double a = amount(xc, yc);
            if (!(a > 0.0)) return;
            double cap = ShareBound * a * Math.PI * BudgetLength * BudgetLength;
            double mean = MeanVolume(cap) * FieldFactor;
            var rng = UnitRandom.For(Seed, 0xC0C0, i, j);
            int n = rng.Poisson(a * w * Tile * Tile / mean);
            for (int u = 0; u < n; u++)
            {
                double r = Math.Min(MinRadius * Math.Pow(1.0 - rng.Next(), -1.0 / Slope), MaxRadius);
                if (Volume.Of(r, false) > cap) r = Math.Max(Volume.RadiusOf(cap), MinRadius);
                output.Add(new PlacedUnit { X = (i + rng.Next()) * Tile, Y = (j + rng.Next()) * Tile, R = r, Seed = UnitRandom.Hash(Seed, 0x0417, i, j, u) });
            }
        }

        // The expected optical volume of one drawn unit (whole with 0.6, remnant with 0.4) under the cap, by the quantiles of the power law.
        internal double MeanVolume(double cap)
        {
            double s = 0.0;
            for (int q = 0; q < Quantiles; q++)
            {
                double u = (q + 0.5) / Quantiles;
                double r = Math.Min(MinRadius * Math.Pow(1.0 - u, -1.0 / Slope), MaxRadius);
                if (Volume.Of(r, false) > cap) r = Math.Max(Volume.RadiusOf(cap), MinRadius);
                s += (1.0 - CumulusUnit.RemnantShare) * Volume.Of(r, false) + CumulusUnit.RemnantShare * Volume.Of(r, true);
            }
            return s / Quantiles;
        }

        // The placement field at a tile: white noise on the tile lattice smoothed by a Gaussian of FieldLength, scaled to unit variance.
        internal double Field(long i, long j)
        {
            double sig = FieldLength / Tile; int rad = (int)Math.Ceiling(4.0 * sig);
            double acc = 0.0, norm = 0.0;
            for (int di = -rad; di <= rad; di++)
                for (int dj = -rad; dj <= rad; dj++)
                {
                    double k = Math.Exp(-0.5 * (di * di + dj * dj) / (sig * sig));
                    var rng = UnitRandom.For(Seed, 0xF1E1D, i + di, j + dj);
                    acc += k * rng.Normal(); norm += k * k;
                }
            return acc / Math.Sqrt(norm);
        }
    }
}
