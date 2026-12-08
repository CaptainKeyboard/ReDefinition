using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD CHECK B3.4 (AKTUELLER-PLAN H): each kind made from the weather values of a real texel of the dump (CloudWeatherExplore's
    // cover_<kind>.f32: the texel at the 90th percentile of that kind's cover between 60 S and 60 N), on a 10.24 km block at 40 m in the
    // kind's own height range; the amount or cover made against asked. Runs when UNITFIELD_OUT (holding the cover maps) is set.
    [TestClass]
    public class RegionCloudsExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void EachKindMadeAgainstAsked()
        {
            string dir = Environment.GetEnvironmentVariable("UNITFIELD_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when UNITFIELD_OUT is set.");
            const int W = 512, H = 256, N = 256; const double D = 40.0;
            Func<string, float[]> map = n => { byte[] b = File.ReadAllBytes(Path.Combine(dir, "cover_" + n + ".f32")); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; };
            float[] cu = map("Cumulus"), sh = map("Sheets"), la = map("Layers"), dp = map("Deep"), tr = map("Trails");
            Func<float[], double> p90 = m => { var v = new List<double>(); for (int i = 43 * W; i < 213 * W; i++) v.Add(m[i]); v.Sort(); return v[(int)(0.9 * (v.Count - 1))]; };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            UnitVolume cuVol = UnitVolume.Compute(RegionClouds.CuBase, RegionClouds.CuLid), dpVol = UnitVolume.Compute(RegionClouds.DeepBase, 2550.0);
            Console.WriteLine("volume tables " + watch.ElapsedMilliseconds + " ms");
            var w = new WeatherAtPlace
            {
                CumulusAmount = CoverAmount.Amount(p90(cu), false), SheetsCover = p90(sh), LayersCover = p90(la),
                DeepCover = p90(dp), DeepAmount = CoverAmount.Amount(p90(dp), true), TrailsCover = p90(tr),
            };
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "asked (90th percentiles): cumulus cover {0:F3} -> amount {1:F3}; sheets cover {2:F3}; layers {3:F3}; deep cover {4:F3} -> amount {5:F3}; trails {6:F3}",
                p90(cu), w.CumulusAmount, w.SheetsCover, w.LayersCover, w.DeepCover, w.DeepAmount, w.TrailsCover));
            Func<double, double, WeatherAtPlace> weather = (x, y) => w;
            foreach (ulong seed in new ulong[] { 1, 2, 3, 4, 5, 6 })
            {
                var rc = new RegionClouds(seed, cuVol, dpVol);
                // cumulus, 0 .. 2560 m
                var g = new UnitGrid(N, N, 64, D, periodic: true);
                SpectralNoise.Pair(N, N, g.Nz, seed, out float[] co, out float[] fi);
                float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
                rc.Cumulus(g, weather, qf, qr); UnitFill.Extinction(g, qf, qr, co, fi, RegionClouds.CuBase, ext);
                Report(seed, "cumulus amount", Tau(g, ext).Item1, w.CumulusAmount);
                // sheets, 1600 .. 2880 m
                g = new UnitGrid(N, N, 32, D, periodic: true, z0: 1600.0); SpectralNoise.Pair(N, N, g.Nz, seed + 10, out co, out fi); ext = new float[g.Count];
                rc.Sheet(SheetKind.Low, g, (x, y) => w.SheetsCover, RegionClouds.ShThick, RegionClouds.ShLid, RegionClouds.ShWater, co, fi, ext, 0x5E);
                var t = Tau(g, ext); Report(seed, "sheets cover (columns above 0.3)", t.Item2, w.SheetsCover); Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "      sheets: optical depth of the cloudy columns {0:F1} (G1: 5 to 14 for thin sheets)", t.Item3));
                // layers, 3400 .. 4680 m
                g = new UnitGrid(N, N, 32, D, periodic: true, z0: 3400.0); SpectralNoise.Pair(N, N, g.Nz, seed + 20, out co, out fi); ext = new float[g.Count];
                rc.Sheet(SheetKind.Layer, g, (x, y) => w.LayersCover, RegionClouds.LayThick, RegionClouds.LayBase + RegionClouds.LayThick, RegionClouds.LayTau / RegionClouds.LayThick, co, fi, ext, 0x1A);
                t = Tau(g, ext); Report(seed, "layers cover", t.Item2, w.LayersCover); Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "      layers: optical depth of the cloudy columns {0:F1} (G4: 15)", t.Item3));
                // deep: its cumulus 0 .. 2560 m, its anvil 6000 .. 12400 m at 40 m
                g = new UnitGrid(N, N, 64, D, periodic: true); SpectralNoise.Pair(N, N, g.Nz, seed + 30, out co, out fi);
                qf = UnitFill.Empty(g); qr = UnitFill.Empty(g); ext = new float[g.Count];
                rc.DeepCumulus(g, weather, qf, qr); UnitFill.Extinction(g, qf, qr, co, fi, RegionClouds.DeepBase, ext);
                Report(seed, "deep cumulus amount", Tau(g, ext).Item1, w.DeepAmount);
                g = new UnitGrid(N, N, 160, D, periodic: true, z0: 6000.0); SpectralNoise.Pair(N, N, g.Nz, seed + 40, out co, out fi); ext = new float[g.Count];
                double anvilCover = Math.Min(0.95, w.DeepCover * RegionClouds.AnvilPerCover);
                rc.Sheet(SheetKind.Anvil, g, (x, y) => anvilCover, RegionClouds.AnvilThick, RegionClouds.DeepLid, RegionClouds.AnvilWater, co, fi, ext, 0xA1);
                t = Tau(g, ext); Report(seed, "anvil cover", t.Item2, anvilCover); Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "      anvil: optical depth of the cloudy columns {0:F1} (773: 5.4 to 6.6)", t.Item3));
                // trails, heads at 8 km: 51.2 km at 100 m (a group of trails is longer than 10 km), 5600 .. 8800 m
                if (seed > 3) continue;
                const int NT = 512;
                g = new UnitGrid(NT, NT, 32, 100.0, periodic: true, z0: 5600.0); var e = new float[g.Count];
                rc.Trails(g, weather, e);
                double cov = 0, mean = 0; for (int c = 0; c < NT * NT; c++) { double s = 0; for (int k = 0; k < g.Nz; k++) s += e[c * g.Nz + k]; s *= g.D; if (s > 0.05) cov++; mean += s; }
                mean /= NT * NT / (double)(N * N);
                Report(seed, "trails cover (above 0.05)", cov / (NT * NT), w.TrailsCover); Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "      trails: mean optical depth {0:F2}", mean / (N * N)));
            }
        }

        private static Tuple<double, double, double> Tau(UnitGrid g, float[] ext)
        {
            double mean = 0, cover = 0, cloudy = 0; int n = g.Nx * g.Ny;
            for (int c = 0; c < n; c++) { double s = 0; for (int k = 0; k < g.Nz; k++) s += ext[c * g.Nz + k]; s *= g.D; mean += s; if (s > 0.3) { cover++; cloudy += s; } }
            return Tuple.Create(mean / n, cover / n, cover > 0 ? cloudy / cover : 0.0);
        }

        private static void Report(ulong seed, string what, double made, double asked) =>
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "seed {0}: {1}: made {2:F3} asked {3:F3} ({4:+0;-0} %)", seed, what, made, asked, asked > 0 ? 100 * (made / asked - 1) : 0));
    }
}
