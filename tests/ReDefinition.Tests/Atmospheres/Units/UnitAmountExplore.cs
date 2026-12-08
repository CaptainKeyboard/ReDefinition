using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B1.3 (AKTUELLER-PLAN H): units placed against an AMOUNT by the build's placement, filled at 40 m on a 10.24 km block
    // (not periodic; tiles 1.5 km beyond it so the rim is fed); the mean optical depth made against the one asked, in total and in
    // blocks of 2.56 km (row 749 had, offline: total +2 / -12 %, block correlation 0.36 to 0.63). Also prints the unit volume table.
    // Runs only when UNITFIELD_OUT is set (it writes the fields as .npy there).
    [TestClass]
    public class UnitAmountExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void TheAmountMadeAgainstTheAmountAsked()
        {
            string dir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            const int N = 256, NZ = 60; const double D = 40.0, lcl = 520.0, inv = 2250.0, L = N * D;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // UNITFIELD_WEXP: the water law's exponent on the column depth for this run (the table and the fields alike)
            string we = Environment.GetEnvironmentVariable("UNITFIELD_WEXP");
            double wexp = string.IsNullOrEmpty(we) ? UnitFill.WaterExponent : double.Parse(we, CultureInfo.InvariantCulture);
            string km = Environment.GetEnvironmentVariable("UNITFIELD_KMIN");
            double kmin = string.IsNullOrEmpty(km) ? SpectralNoise.CoarseKmin : double.Parse(km, CultureInfo.InvariantCulture);
            UnitVolume vol = UnitVolume.Compute(lcl, inv, waterExponent: wexp, coarseKmin: kmin);
            Console.WriteLine("volume table, " + watch.ElapsedMilliseconds + " ms (r: whole / remnant, m^2):");
            for (int i = 0; i < vol.Radii.Length; i++) Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "   {0,5:F0}: {1,10:E3} / {2,10:E3}  (whole unit's mean optical depth over its disc {3:F2})", vol.Radii[i], vol.Full[i], vol.Remnant[i], vol.Full[i] / (Math.PI * vol.Radii[i] * vol.Radii[i])));
            var g = new UnitGrid(N, N, NZ, D);
            SpectralNoise.Pair(N, N, NZ, 31, out float[] coarse, out float[] fine, kmin);
            var cases = new List<KeyValuePair<string, Func<double, double, double>>>
            {
                new KeyValuePair<string, Func<double, double, double>>("uniform 0.25", (x, y) => 0.25),
                new KeyValuePair<string, Func<double, double, double>>("uniform 0.5", (x, y) => 0.5),
                new KeyValuePair<string, Func<double, double, double>>("uniform 1", (x, y) => 1.0),
                new KeyValuePair<string, Func<double, double, double>>("uniform 2", (x, y) => 2.0),
                new KeyValuePair<string, Func<double, double, double>>("uniform 4", (x, y) => 4.0),
                new KeyValuePair<string, Func<double, double, double>>("bump 0.3 to 3 (as 749)", (x, y) => 0.3 + 2.7 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * Math.Max(0, Math.Min(L, x)) / L))),
            };
            string ff = Environment.GetEnvironmentVariable("UNITFIELD_FACTOR");
            double factor = string.IsNullOrEmpty(ff) ? 1.0 : double.Parse(ff, CultureInfo.InvariantCulture);
            foreach (ulong seed in new ulong[] { 1, 2, 3, 4 })
                foreach (var c in cases)
                {
                    watch.Restart();
                    var p = new CumulusPlacement(vol, seed) { FieldFactor = factor };
                    var units = new List<PlacedUnit>(); p.Units(-1500, -1500, L + 1500, L + 1500, c.Value, units);
                    float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
                    var domes = new List<UnitSphere>(); double largest = 0, tabFull = 0, tabRem = 0; int inside = 0;
                    foreach (PlacedUnit u in units)
                    {
                        domes.Clear(); var rng = new UnitRandom(u.Seed);
                        CumulusUnit.Build(ref rng, u.X, u.Y, u.R, lcl, inv, 0.0, domes);
                        UnitFill.Put(g, domes, qf, qr); largest = Math.Max(largest, u.R);
                        if (u.X >= 0 && u.X < L && u.Y >= 0 && u.Y < L) { inside++; if (domes[0].Remnant) tabRem += vol.Of(u.R, true); else tabFull += vol.Of(u.R, false); }
                    }
                    UnitFill.Extinction(g, qf, qr, coarse, fine, lcl, ext, UnitFill.WaterPerM, wexp);
                    // the cells whose cloud comes from the remnant branch (qr + 0.8 noise above the full units' value) against the rest
                    double madeRem = 0, madeFull = 0;
                    for (int i = 0; i < ext.Length; i++)
                    {
                        if (!(ext[i] > 0f)) continue;
                        double co = coarse[i], fi = fine[i]; double rb = qr[i] + 0.8 * (co + 0.45 * fi) / Math.Sqrt(1.2);
                        if (rb > 1.6 * qf[i] + 0.65 * Math.Abs(co) + 0.35 * Math.Abs(fi)) madeRem += ext[i]; else madeFull += ext[i];
                    }
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "   units inside {0}; by the table: whole {1:F3}, remnants {2:F3}; made: whole {3:F3}, remnants {4:F3} (mean optical depth)",
                        inside, tabFull / (L * L), tabRem / (L * L), madeFull * D / (N * N), madeRem * D / (N * N)));
                    // blocks of 64 cells (2.56 km)
                    var made = new double[16]; var asked = new double[16];
                    for (int i = 0; i < N; i++)
                        for (int j = 0; j < N; j++)
                        {
                            double t = 0; int b = (i * N + j) * NZ; for (int k = 0; k < NZ; k++) t += ext[b + k];
                            int bl = (i / 64) * 4 + j / 64; made[bl] += t * D / (64 * 64); asked[bl] += c.Value((i + 0.5) * D, (j + 0.5) * D) / (64 * 64);
                        }
                    double mm = 0, ma = 0; foreach (double v in made) mm += v / 16; foreach (double v in asked) ma += v / 16;
                    double sxy = 0, sxx = 0, syy = 0, err = 0;
                    for (int b = 0; b < 16; b++) { sxy += (made[b] - mm) * (asked[b] - ma); sxx += (made[b] - mm) * (made[b] - mm); syy += (asked[b] - ma) * (asked[b] - ma); err += Math.Abs(made[b] - asked[b]) / 16; }
                    string corr = syy > 1e-12 ? (sxy / Math.Sqrt(sxx * syy)).ToString("F2", CultureInfo.InvariantCulture) : "-";
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "seed {0}, {1}: {2} units (largest {3:F0} m), mean optical depth made {4:F3} asked {5:F3} ({6:+0;-0} %); blocks of 2.56 km: correlation {7}, mean absolute error {8:F0} % of the mean; {9} ms",
                        seed, c.Key, units.Count, largest, mm, ma, 100 * (mm / ma - 1), corr, 100 * err / ma, watch.ElapsedMilliseconds));
                    if (seed == 1) UnitFieldExplore.WriteNpy(Path.Combine(dir, "amount_" + c.Key.Split(' ')[0] + "_" + c.Key.Split(' ')[1] + ".npy"), ext, N, N, NZ);
                }
        }
    }
}
