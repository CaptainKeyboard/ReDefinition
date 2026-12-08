using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Units
{
    // BUILD B4.4 (AKTUELLER-PLAN H): THE TRAINING DATA OF THE COARSE LIGHT. C# fields at 40 m (256 x 256 x 88) of every kind; per sun
    // (30, 12 degrees), axis view and coarse cell (160, 640 m) one "picture" file: per cloudy coarse cell the 25 inputs (CoarseLight), the
    // target log(s* / s), the true contribution s* x W and the coarse twin's own s x W (s* = the effective source that reproduces the
    // fine picture, W the coarse step weight). coarse_train.py trains and evaluates. Runs when COARSE_OUT names the output folder.
    [TestClass]
    public class CoarseLightData
    {
        private sealed class Spec { public string Name; public double Z0; public Func<UnitGrid, float[]> Make; }

        // B4.6 (COARSE_ESTIMATE=1): the cells inside the domes or between a sheet's base and top, written by Cumulus and Sheet; the coarse
        // cell's share of them is the far volumes' ESTIMATE of the cloud fraction, -log10 of it the estimate of the clumping
        private static float[] inside;

        [TestMethod, TestCategory("Explore")]
        public void WriteTheTrainingData()
        {
            string dir = Environment.GetEnvironmentVariable("COARSE_OUT");
            if (string.IsNullOrEmpty(dir)) Assert.Inconclusive("A measurement run: it runs only when COARSE_OUT is set.");
            Directory.CreateDirectory(dir);
            const int N = 256, NZ = 88; const double D = 40.0;
            UnitVolume vol = UnitVolume.Compute(RegionClouds.CuBase, RegionClouds.CuLid);
            var specs = new List<Spec>();
            foreach (double a in new[] { 0.25, 0.5, 1.0, 2.0, 4.0 })
                foreach (ulong s in new ulong[] { 1, 2 })
                {
                    double am = a; ulong sd = s;
                    specs.Add(new Spec { Name = string.Format(CultureInfo.InvariantCulture, "cumulus_{0}_s{1}", am, sd), Z0 = 0, Make = g => Cumulus(g, vol, am, sd) });
                }
            foreach (double c in new[] { 0.3, 0.6, 0.9 }) { double cv = c; specs.Add(new Spec { Name = "sheets_" + cv.ToString(CultureInfo.InvariantCulture), Z0 = 1200, Make = g => Sheet(g, SheetKind.Low, cv, RegionClouds.ShThick, RegionClouds.ShLid, RegionClouds.ShWater, 0x5E) }); }
            specs.Add(new Spec { Name = "mid", Z0 = 0, Make = g => { float[] e = Cumulus(g, vol, 0.5, 3); Sheet(g, SheetKind.Low, 0.3, 380.0, 2150.0, 0.16, 0x5F, e); return e; } });
            foreach (double c in new[] { 0.4, 0.8 }) { double cv = c; specs.Add(new Spec { Name = "layers_" + cv.ToString(CultureInfo.InvariantCulture), Z0 = 3000, Make = g => Sheet(g, SheetKind.Layer, cv, RegionClouds.LayThick, RegionClouds.LayBase + RegionClouds.LayThick, RegionClouds.LayTau / RegionClouds.LayThick, 0x1A) }); }
            foreach (double c in new[] { 0.2, 0.5 }) { double cv = c; specs.Add(new Spec { Name = "anvil_" + cv.ToString(CultureInfo.InvariantCulture), Z0 = 8800, Make = g => Sheet(g, SheetKind.Anvil, cv, RegionClouds.AnvilThick, RegionClouds.DeepLid, RegionClouds.AnvilWater, 0xA1) }); }
            // COARSE_SET=2: a second set of fields (other seeds and values) for more training pictures; the held-out names do not occur in it
            if (Environment.GetEnvironmentVariable("COARSE_SET") == "2")
            {
                specs.Clear();
                foreach (double a in new[] { 0.35, 0.7, 1.4, 2.8 })
                    foreach (ulong s in new ulong[] { 11, 12 })
                    {
                        double am = a; ulong sd = s;
                        specs.Add(new Spec { Name = string.Format(CultureInfo.InvariantCulture, "cumulus_{0}_s{1}", am, sd), Z0 = 0, Make = g => Cumulus(g, vol, am, sd) });
                    }
                foreach (double c in new[] { 0.45, 0.75, 0.95 }) { double cv = c; specs.Add(new Spec { Name = "sheets_" + cv.ToString(CultureInfo.InvariantCulture), Z0 = 1200, Make = g => Sheet(g, SheetKind.Low, cv, RegionClouds.ShThick, RegionClouds.ShLid, RegionClouds.ShWater, 0x6E) }); }
                specs.Add(new Spec { Name = "mid2", Z0 = 0, Make = g => { float[] e = Cumulus(g, vol, 1.0, 13); Sheet(g, SheetKind.Low, 0.5, 380.0, 2150.0, 0.16, 0x6F, e); return e; } });
                foreach (double c in new[] { 0.25, 0.6 }) { double cv = c; specs.Add(new Spec { Name = "layers_" + cv.ToString(CultureInfo.InvariantCulture), Z0 = 3000, Make = g => Sheet(g, SheetKind.Layer, cv, RegionClouds.LayThick, RegionClouds.LayBase + RegionClouds.LayThick, RegionClouds.LayTau / RegionClouds.LayThick, 0x2A) }); }
                foreach (double c in new[] { 0.1, 0.35, 0.7 }) { double cv = c; specs.Add(new Spec { Name = "anvil_" + cv.ToString(CultureInfo.InvariantCulture), Z0 = 8800, Make = g => Sheet(g, SheetKind.Anvil, cv, RegionClouds.AnvilThick, RegionClouds.DeepLid, RegionClouds.AnvilWater, 0xB1) }); }
            }
            foreach (Spec spec in specs)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var g = new UnitGrid(N, N, NZ, D, periodic: true, z0: spec.Z0);
                inside = new float[g.Count];
                float[] ext = spec.Make(g);
                // B4.6: the water's spread inside the cloud, log10(mean(b^2) / mean(b)^2) over the cloudy cells (COARSE_SPREAD=1 adds it to the
                // clumping estimate; printed per field to see whether a kind's value is about one constant)
                double sb = 0, sb2 = 0; int nb = 0;
                foreach (float e in ext) if (e > 1e-4f) { sb += e; sb2 += (double)e * e; nb++; }
                double spreadField = nb > 0 ? Math.Log10(sb2 * nb / (sb * sb)) : 0.0;
                double spread = Environment.GetEnvironmentVariable("COARSE_SPREAD") == "1" ? spreadField : 0.0;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0}: the water's spread inside the cloud log10(1 + cv^2) = {1:F3}", spec.Name, spreadField));
                var beta = new double[ext.Length]; for (int i = 0; i < ext.Length; i++) beta[i] = ext[i];
                double[][] means = LightTwin.Means(beta, N, N, NZ, D);
                foreach (double mu0 in new[] { 0.5, 0.2 })
                {
                    double[] light = LightTwin.Sunlight(beta, N, N, NZ, D, mu0);
                    double K = 6e6 / Math.Pow(N * D, 2) * D * D * D;
                    double[] sun = { Math.Sqrt(1 - mu0 * mu0), 0, -mu0 };
                    var coarse = new Dictionary<int, Tuple<CoarseBlock, double[], double[][]>>();
                    foreach (int s in new[] { 4, 16, 64 })
                    {
                        CoarseBlock cb = CoarseBlock.From(beta, N, N, NZ, D, s);
                        coarse[s] = Tuple.Create(cb, LightTwin.Sunlight(cb.Mean, cb.Nx, cb.Ny, cb.Nz, cb.D, mu0), LightTwin.Means(cb.Mean, cb.Nx, cb.Ny, cb.Nz, cb.D));
                    }
                    for (int v = 0; v < 4; v++)
                    {
                        double[] dv = LightTwin.Views[v];
                        double hg = LightTwin.Hg(sun[0] * dv[0] + sun[1] * dv[1] + sun[2] * dv[2]);
                        double[] later = LightTwin.LaterSource(beta, N, N, NZ, D, mu0, v, means, light);
                        double[] tv = LightTwin.ToViewer(beta, N, N, NZ, D, v);
                        foreach (int s in new[] { 4, 16, 64 })
                        {
                            CoarseBlock cb = coarse[s].Item1; double[] cl = coarse[s].Item2;
                            int n = cb.Nx * cb.Ny * cb.Nz;
                            var fineSum = new double[n];
                            for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < cb.Nz * s; k++)
                            {
                                int f = (i * N + j) * NZ + k; double b = beta[f]; if (b <= 0) continue;
                                double src = K * b * hg / mu0 * light[f] + later[f];
                                double bv = Math.Max(b * D, 1e-9);
                                fineSum[((i / s) * cb.Ny + j / s) * cb.Nz + k / s] += src * Math.Exp(-(tv[f] - 0.5 * bv)) * (1 - Math.Exp(-bv)) / bv;
                            }
                            double Kc = 6e6 / Math.Pow(cb.Nx * cb.D, 2) * cb.D * cb.D * cb.D;
                            double[] laterC = LightTwin.LaterSource(cb.Mean, cb.Nx, cb.Ny, cb.Nz, cb.D, mu0, v, coarse[s].Item3, cl);
                            double[] tvc = LightTwin.ToViewer(cb.Mean, cb.Nx, cb.Ny, cb.Nz, cb.D, v);
                            float[] x = CoarseLight.Features(cb, mu0, v, cl, out int[] cells);
                            if (Environment.GetEnvironmentVariable("COARSE_ESTIMATE") == "1")
                            {
                                var ins = new double[inside.Length]; for (int i = 0; i < ins.Length; i++) ins[i] = inside[i];
                                CoarseBlock ib = CoarseBlock.From(ins, N, N, NZ, D, s);
                                for (int r = 0; r < cells.Length; r++)
                                {
                                    double fe = ib.Mean[cells[r]];
                                    x[r * CoarseLight.Inputs + 1] = (float)fe;
                                    x[r * CoarseLight.Inputs + 2] = (float)Math.Max(0.0, -Math.Log10(Math.Max(fe, 1e-3)) + spread);
                                }
                            }
                            var y = new float[cells.Length]; var ct = new float[cells.Length]; var cs = new float[cells.Length];
                            for (int r = 0; r < cells.Length; r++)
                            {
                                int c = cells[r]; double b = cb.Mean[c], bv = Math.Max(b * cb.D, 1e-9);
                                double w = Math.Exp(-(tvc[c] - 0.5 * bv)) * (1 - Math.Exp(-bv)) / bv;
                                double own = Kc * b * hg / mu0 * cl[c] + laterC[c];
                                double star = w > 1e-30 ? fineSum[c] / w : 0.0;
                                y[r] = (float)Math.Log(Math.Max(1e-3, Math.Min(1e3, (star + 1e-30) / Math.Max(own, 1e-30))));
                                ct[r] = (float)fineSum[c]; cs[r] = (float)(own * w);
                            }
                            string tag = string.Format(CultureInfo.InvariantCulture, "{0}_mu{1}_v{2}_c{3}", spec.Name, mu0, v, (int)cb.D);
                            using (var bw = new BinaryWriter(File.Create(Path.Combine(dir, tag + ".bin"))))
                            {
                                bw.Write(cells.Length); bw.Write(CoarseLight.Inputs);
                                foreach (float a in x) bw.Write(a);
                                foreach (float a in y) bw.Write(a);
                                foreach (float a in ct) bw.Write(a);
                                foreach (float a in cs) bw.Write(a);
                            }
                        }
                    }
                }
                Console.WriteLine(spec.Name + ": " + watch.ElapsedMilliseconds + " ms");
            }
        }

        private static float[] Cumulus(UnitGrid g, UnitVolume vol, double amount, ulong seed)
        {
            var p = new CumulusPlacement(vol, seed);
            var placed = new List<PlacedUnit>(); p.Units(0, 0, g.Nx * g.D, g.Ny * g.D, (x, y) => amount, placed);
            float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
            var domes = new List<UnitSphere>();
            foreach (PlacedUnit u in placed) { domes.Clear(); var rng = new UnitRandom(u.Seed); CumulusUnit.Build(ref rng, u.X, u.Y, u.R, RegionClouds.CuBase, RegionClouds.CuLid, 0.0, domes); UnitFill.Put(g, domes, qf, qr); }
            SpectralNoise.Pair(g.Nx, g.Ny, g.Nz, seed, out float[] co, out float[] fi);
            UnitFill.Extinction(g, qf, qr, co, fi, RegionClouds.CuBase, ext);
            if (inside != null) for (int i = 0; i < ext.Length; i++) if (qf[i] > 0f || qr[i] > 0f) inside[i] = 1f;
            return ext;
        }

        private static float[] Sheet(UnitGrid g, SheetKind kind, double cover, double thick, double lid, double water, ulong salt, float[] into = null)
        {
            float[] ext = into ?? new float[g.Count];
            SpectralNoise.Pair(g.Nx, g.Ny, g.Nz, salt, out float[] co, out float[] fi);
            new RegionClouds(salt, null, null).Sheet(kind, g, (x, y) => cover, thick, lid, water, co, fi, ext, salt, inside);
            return ext;
        }
    }
}
