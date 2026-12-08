using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // What the weather says at a place (one CloudWeather texel, or bilinear between texels).
    internal struct WeatherAtPlace
    {
        public double CumulusAmount, SheetsCover, LayersCover, DeepAmount, DeepCover, TrailsCover;
    }

    // THE HAND-DOWN TO ALL KINDS OF A REGION (AKTUELLER-PLAN B3.4; the rules marked there as "mine" are without a measurement): each kind
    // made from the weather's value at the place, into a block of cells (its own height range per kind). Heights are G4's until the
    // state's heights are wired (B5).
    internal sealed class RegionClouds
    {
        internal readonly ulong Seed;
        internal readonly UnitVolume CumulusVolume, DeepVolume;

        // G4 / 772 heights and numbers
        internal const double CuBase = 520.0, CuLid = 2250.0;
        internal const double ShLid = 2230.0, ShThick = 330.0, ShWater = 0.11;
        internal const double LayBase = 3700.0, LayThick = 900.0, LayTau = 15.0;
        internal const double DeepBase = 600.0, DeepLid = 11700.0, AnvilThick = 2600.0, AnvilWater = 0.003, AnvilPerCover = 0.2 / 0.1;
        // groups per km^2 for a cover c: -ln(1 - c) / TrailGroupArea (overlapping groups; the area per group 86 km^2 from 774's block at a
        // cover of 0.65, 110 km^2 from B3.4's 51 km block at 0.44; mine: 100)
        internal const double TrailHeads = 8000.0, TrailGroupArea = 100.0;
        internal const double FieldMax = 4.0;
        internal const double SheetLongest = 5120.0;     // mine (B3.4): the longest wave of a sheet's field

        internal RegionClouds(ulong seed, UnitVolume cumulusVolume, UnitVolume deepVolume)
        {
            Seed = seed; CumulusVolume = cumulusVolume; DeepVolume = deepVolume;
        }

        // Cumulus units of the region against the weather's cumulus amount.
        internal void Cumulus(UnitGrid g, Func<double, double, WeatherAtPlace> weather, float[] qf, float[] qr)
        {
            var p = new CumulusPlacement(CumulusVolume, UnitRandom.Hash(Seed, 0xC0));
            PutUnits(g, p, (x, y) => weather(x, y).CumulusAmount, CuBase, CuLid, qf, qr);
        }

        // Deep convection's cumulus (220 to 700 m, power law 2.3, placement strength 0.4) against the deep amount.
        internal void DeepCumulus(UnitGrid g, Func<double, double, WeatherAtPlace> weather, float[] qf, float[] qr)
        {
            var p = new CumulusPlacement(DeepVolume, UnitRandom.Hash(Seed, 0xDE)) { MinRadius = 220.0, Slope = 2.3, FieldStrength = 0.4 };
            PutUnits(g, p, (x, y) => weather(x, y).DeepAmount, DeepBase, DeepLid, qf, qr);
        }

        private static void PutUnits(UnitGrid g, CumulusPlacement p, Func<double, double, double> amount, double baseM, double lidM, float[] qf, float[] qr)
        {
            // a block that wraps takes no margin (its rim units already reach across); an open block takes the units 1.5 km beyond it
            double margin = g.Periodic ? 0.0 : 1500.0, x0 = g.X0, y0 = g.Y0, x1 = g.X0 + g.Nx * g.D, y1 = g.Y0 + g.Ny * g.D;
            var units = new List<PlacedUnit>(); p.Units(x0 - margin, y0 - margin, x1 + margin, y1 + margin, amount, units);
            var domes = new List<UnitSphere>();
            foreach (PlacedUnit u in units)
            {
                domes.Clear(); var rng = new UnitRandom(u.Seed);
                CumulusUnit.Build(ref rng, u.X, u.Y, u.R, baseM, lidM, 0.0, domes);
                UnitFill.Put(g, domes, qf, qr);
            }
        }

        // A sheet kind over the block: its field, the level per column from the cover, its columns, its extinction into ext.
        internal void Sheet(SheetKind kind, UnitGrid g, Func<double, double, double> cover, double thicknessM, double lidM, double waterPerM,
                            float[] coarse, float[] fine, float[] ext, ulong salt, float[] inside = null)
        {
            int n = g.Nx * g.Ny;
            // the field without its waves longer than SheetLongest: above the weather's own cell the structure is the planet's pattern,
            // and a field with its variance at the block's size would move the cover of a region away from the cover asked (B3.4)
            // H2 L4: the field from hashed lattices in metres (the same value whichever region asks; no repeat), not an FFT per block
            var field = new CoherentField(UnitRandom.Hash(Seed, (long)salt), kind.FieldSlope + 1.0, SheetLongest, 2.0 * g.D, kind.Stretch);
            var s2 = new double[n];
            for (int i = 0; i < g.Nx; i++) for (int j = 0; j < g.Ny; j++) s2[i * g.Ny + j] = field.At(g.X0 + (i + 0.5) * g.D, g.Y0 + (j + 0.5) * g.D);
            var q = new double[n];
            for (int i = 0; i < g.Nx; i++)
                for (int j = 0; j < g.Ny; j++)
                {
                    double c = Math.Max(1e-4, Math.Min(1 - 1e-4, cover(g.X0 + (i + 0.5) * g.D, g.Y0 + (j + 0.5) * g.D)));
                    q[i * g.Ny + j] = Math.Sqrt(2.0) * PlanetPattern.ErfInv(1.0 - 2.0 * c);
                }
            // the top's relief, seamless too (gen5.py: white noise smoothed over 4 cells of 40 m, unit variance; here waves of 160 to 1280 m
            // with most of their variance near 1 km, unit variance; mine)
            var rf = new CoherentField(UnitRandom.Hash(Seed, (long)salt, 0x7E1F), 4.0, 1280.0, 160.0);
            var relief = new double[n];
            for (int i = 0; i < g.Nx; i++) for (int j = 0; j < g.Ny; j++) relief[i * g.Ny + j] = rf.At(g.X0 + (i + 0.5) * g.D, g.Y0 + (j + 0.5) * g.D);
            var top = new double[n]; var thick = new double[n]; var ex = new double[n];
            SheetFill.Columns(kind, s2, q, FieldMax, thicknessM, lidM, relief, top, thick, ex);
            SheetFill.Extinction(kind, g, top, thick, ex, coarse, fine, waterPerM, ext);
            // B4.6: the cells between the sheet's base and top (its geometric body, without the noise's ragged underside), for the far
            // volumes' estimate of the cloud fraction
            if (inside != null)
                for (int c = 0; c < n; c++)
                {
                    if (!(thick[c] > 0)) continue;
                    for (int k = 0; k < g.Nz; k++) { double z = g.Z(k); if (z < top[c] && z > top[c] - thick[c]) inside[c * g.Nz + k] = 1f; }
                }
        }

        // Cirrus trails at the density that gives the cover asked; heads at TrailHeads; added into e (an additive field).
        internal void Trails(UnitGrid g, Func<double, double, WeatherAtPlace> weather, float[] e)
        {
            var puffs = new List<TrailPuff>();
            const double Cell = 5000.0;   // groups are drawn per cell of 5 km from the cover at the cell's centre
            // the block is treated as PERIODIC here (the trails are longer than a test block; CirrusTrail.Fill wraps): a region of the
            // planet needs the trails of its neighbourhood and a fill without wrapping (B4)
            double x0 = g.X0, y0 = g.Y0, x1 = g.X0 + g.Nx * g.D - 1e-6, y1 = g.Y0 + g.Ny * g.D - 1e-6;
            for (long i = (long)Math.Floor(x0 / Cell); i <= (long)Math.Floor(x1 / Cell); i++)
                for (long j = (long)Math.Floor(y0 / Cell); j <= (long)Math.Floor(y1 / Cell); j++)
                {
                    double cx = (i + 0.5) * Cell, cy = (j + 0.5) * Cell;
                    double c = Math.Min(0.98, weather(cx, cy).TrailsCover);
                    double mean = -Math.Log(1.0 - c) / TrailGroupArea * Cell * Cell / 1e6;
                    var rng = UnitRandom.For(Seed, 0x7A11, i, j);
                    int groups = rng.Poisson(mean);
                    for (int k = 0; k < groups; k++)
                    {
                        double gx = (i + rng.Next()) * Cell, gy = (j + rng.Next()) * Cell, gz = TrailHeads + rng.Uniform(-200, 200);
                        CirrusTrail.Group(ref rng, gx, gy, gz, puffs);
                    }
                }
            var local = new List<TrailPuff>(puffs.Count);
            foreach (TrailPuff p in puffs) local.Add(new TrailPuff { X = p.X - g.X0, Y = p.Y - g.Y0, Z = p.Z - g.Z0, Rh = p.Rh, Rv = p.Rv, Amp = p.Amp });
            CirrusTrail.Fill(local, g.Nx, g.Ny, g.Nz, g.D, g.D, e);
            var fr = UnitRandom.For(Seed, 0xF1B);
            CirrusTrail.Fibres(ref fr, g.Nx, g.Ny, g.Nz, e, g.D, g.D);
        }
    }
}
