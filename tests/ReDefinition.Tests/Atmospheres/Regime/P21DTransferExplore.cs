using System;
using System.IO;
using System.Linq;
using System.Globalization;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;
using D = ReDefinition.Atmospheres.Regime.RegimeDiagnosis;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    [TestClass]
    public class P21DTransferExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void MeasureIndependentDeepClimate()
        {
            var body = P19RdfTests.Kerbin().Body;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var climate = new DeepClimate(body);
            Console.WriteLine("Setup ms " + watch.ElapsedMilliseconds);
            foreach (var row in new[] { climate.Offset, climate.Ocean, climate.Land })
                Console.WriteLine(string.Join(" ", row.Select(x => x.ToString("R", CultureInfo.InvariantCulture))));
        }

        // D-P21D-175. Replay the fixed count-test births independently of the
        // acceptance law. Validate the original survivors before offline use.
        [TestMethod, TestCategory("Explore")]
        public void ExportDeepCountCandidates()
        {
            var body = P19RdfTests.Kerbin().Body;
            const double step = WeatherCellList.BucketS;
            const ulong parent = 0xCE11CE11UL, child = 0xC411D0A5UL;
            double span = body.BodyTime(WeatherCellList.ClusterSpanE);
            double stc = body.Sheet.Stc;
            double area = 4 * Math.PI * body.RadiusM * body.RadiusM;
            var path = Path.Combine(Path.GetTempPath(), "P21D-count-" + Guid.NewGuid().ToString("N") + ".bin");
            using (var output = new BinaryWriter(File.Open(path, FileMode.CreateNew)))
            foreach (double ut in P19RdfTests.KeyUts(12, 66))
            {
                var sk = new Skel(body);
                var list = new WeatherCellList(sk);
                list.At(ut, sk.At(ut));
                Assert.AreEqual(0, list.Overflow);
                int expected = list.Cells.Take(list.Count).Count(c => c.Kind == WeatherCellKind.DeepCell);
                int actual = 0;
                long first = (long)Math.Floor((ut - (span + WeatherCellList.LifeMaxE / stc)) / step);
                for (long b = first; b <= (long)Math.Floor(ut / step); b++)
                {
                    var snap = sk.At(b * step);
                    int parents = WeatherCellList.Poisson(list.ParentRatePerM2S * area * step, Hash.Of(body.Seed ^ parent, b, 0, 1));
                    for (int j = 0; j < parents; j++)
                    {
                        ulong hp = Hash.Of(body.Seed ^ parent, b, j, 2);
                        double tp = b * step + step * Hash.Draw(hp, 2);
                        int kids = WeatherCellList.Poisson(WeatherCellList.MuOffspring, Hash.Of(body.Seed ^ child, b, j, 4));
                        int alive = 0;
                        for (int c = 0; c < kids; c++)
                        {
                            ulong hc = Hash.Of(body.Seed ^ child, b, j * 4096 + c, 3);
                            double life = (WeatherCellList.LifeMinE + (WeatherCellList.LifeMaxE - WeatherCellList.LifeMinE) * Hash.Draw(hc, 2)) / stc;
                            double birth = tp + span * Hash.Draw(hc, 3);
                            if (ut >= birth && ut < birth + life) alive++;
                        }
                        if (alive == 0) continue;
                        double lat = Math.Asin(2 * Hash.Draw(hp, 0) - 1), lon = Math.PI * (2 * Hash.Draw(hp, 1) - 1);
                        double water = Math.Max(0, Math.Min(1, body.WaterAt(lat, lon)));
                        list.TriggerInputs(snap, lat, lon, out var input, out double r);
                        var spread = (body.Climate ?? ClimateTable.Reference).Spread(lat, water);
                        double draw = Hash.Draw(hp, 3), q = WeatherCellList.Quantum;
                        if (draw < Math.Floor(q * list.Drive(snap, lat, lon)) / q) actual += alive;
                        foreach (double x in new[] { ut, lat, water, input.ExcessJ + spread.Oh, spread.Sh,
                            r + spread.Or, spread.Sr, spread.Rho, draw, alive, list.Count - expected }) output.Write(x);
                    }
                }
                Assert.AreEqual(expected, actual);
            }
            Console.WriteLine(path);
        }

        // D-P21D-60. Equal-area skeleton columns for offline comparison with the Earth inputs.
        // One 36-double row per point. Keep negative excess rows for the support test.
        [TestMethod, TestCategory("Explore")]
        public void ExportDeepTransferColumns()
        {
            Export(false, false);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExportContrastColumns()
        {
            Export(true, false);
            Export(false, true);
            Export(true, true);
        }

        // D-P21D-122. Sample the environment directly below the LCL as well.
        // The companion file shares the original ordering and four alignment keys.
        [TestMethod, TestCategory("Explore")]
        public void ExportDeepEnvironmentLevels()
        {
            Export(false, false, environmentOnly: true);
        }

        // D-P21D-130. Hold the sampled dynamics and water mask fixed while
        // evaluating the same local column at zero terrain height.
        [TestMethod, TestCategory("Explore")]
        public void ExportDeepTerrainControl()
        {
            Export(false, false, terrainOnly: true);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExportDeepSetupClimate()
        {
            Export(false, false, setupOnly: true);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExportIndependentDeepClimate()
        {
            Export(false, false, setupOnly: true, independent: true);
        }

        private static void Export(bool contrast, bool spread, bool environmentOnly = false, bool terrainOnly = false,
            bool setupOnly = false, bool independent = false)
        {
            var body = P19RdfTests.Kerbin().Body;
            var c = body.RequiredWeather;
            var air = c.Composition;
            var rng = new Random(independent ? 2178 : 2121);
            var noise = new Random(2159);
            var climate = body.Climate ?? ClimateTable.Reference;
            // Ground-relative NCEP means in P21D/spread_derivation.txt.
            double[] shift = { 4526.7, 237.5, -4779.1, -6834.7, -11068.5, -13584.2, -18295.0, -26593.6, -31010.5 };
            double anchor = 0;
            for (int b = 0; b < 9; ++b)
            {
                double mass = 0, sum = 0;
                for (int y = 0; y < 10; ++y)
                for (int sign = -1; sign <= 1; sign += 2)
                for (int x = 0; x < 360; ++x)
                {
                    double phi = sign * (10 * b + y + .5) * Math.PI / 180, lambda = (x - 179.5) * Math.PI / 180;
                    double terrain = Math.Max(0, body.HEffAt(phi, lambda) * body.Sv);
                    double rh = SkeletonMoisture.Low(c, climate, phi, terrain, body.WaterAt(phi, lambda), 0);
                    D.Convective(c, phi, terrain, D.ColumnT(c, phi, terrain, 0, 0), rh, 0, 0, out _, out _, out var input);
                    mass += Math.Cos(phi);
                    sum += Math.Cos(phi) * input.ExcessJ;
                }
                shift[b] -= sum / mass;
                anchor += shift[b] * (Math.Sin((b + 1) * Math.PI / 18) - Math.Sin(b * Math.PI / 18));
            }
            string Numbers(double[] values) => string.Join(" ", values.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
            Console.WriteLine("Shift " + Numbers(shift.Select(v => v - anchor).ToArray()));
            Console.WriteLine("Target " + Numbers(new P21DBandShareTests.Target(P21DBandShareTests.LandFraction(body)).Combined));
            var sample = new SkeletonSample();
            double wf = body.WFactor > 0 ? body.WFactor : 1;
            string prefix = setupOnly ? "P21D-setup-" : terrainOnly ? "P21D-terrain-" :
                environmentOnly ? "P21D-environment-" : "P21D-columns-";
            var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N") + ".bin");
            using (var output = new BinaryWriter(File.Open(path, FileMode.CreateNew)))
            {
                foreach (double ut in P19RdfTests.KeyUts(independent ? 64 : 96, independent ? 178 : 77))
                {
                    var sk = new Skel(body);
                    var cells = new WeatherCellList(sk);
                    var snap = sk.At(ut);
                    int count = independent ? 1024 : 3000;
                    for (int i = 0; i < count; ++i)
                    {
                        double fraction = independent ? (i + rng.NextDouble()) / count : rng.NextDouble();
                        double lat = Math.Asin(2 * fraction - 1), lon = Math.PI * (2 * rng.NextDouble() - 1);
                        cells.TriggerInputs(snap, lat, lon, out var di, out double r);
                        sk.Sample(snap, lat, lon, sample);
                        double water = Math.Max(0, Math.Min(1, body.WaterAt(lat, lon)));
                        double h = Math.Max(0, body.HEffAt(lat, lon) * body.Sv);
                        double low = SkeletonMoisture.Low(c, body.Climate, lat, h, water, sample.W[0] / wf);
                        double mid = SkeletonMoisture.Mid(c, body.Climate, lat, h, water, sample.W[1] / wf, sample.DryMid);
                        double high = SkeletonMoisture.High(c, body.Climate, lat, h, water, sample.W[2] / wf, sample.DryHigh);
                        double warm = Math.Max(0, Math.Min(1, sample.WarmFront));
                        double T(double z) => D.ColumnT(c, lat, h + z, sample.TAnomK, warm);
                        double P(double z) => D.PressureHpa(c, lat, h + z);
                        double t = T(0), q = low * D.Qs(c, t, P(0));
                        double excess = air.Cp * (t - T(5000)) - air.G * 5000
                            + air.Condensable.LatentHeatJKg * (q - D.Qs(c, T(5000), P(5000)));
                        Assert.AreEqual(di.ExcessJ, excess, 1e-8);
                        if (setupOnly)
                        {
                            // Keep terrain and water, remove transient lift, drying and thermal anomalies.
                            double l = SkeletonMoisture.Low(c, body.Climate, lat, h, water, 0);
                            double m = SkeletonMoisture.Mid(c, body.Climate, lat, h, water, 0, 0);
                            double u = SkeletonMoisture.High(c, body.Climate, lat, h, water, 0, 0);
                            D.Convective(c, lat, h, D.ColumnT(c, lat, h, 0, 0), l, 0, 0, out _, out _, out var calm);
                            double column = D.ColumnRh(c, lat, 0, 0, h, h + RdfReference.LevelRefM(0),
                                Math.Max(RdfReference.LevelRefM(1), h + RdfReference.LevelGroundClearE),
                                Math.Max(RdfReference.LevelRefM(2), h + RdfReference.LevelGroundClearE), l, m, u);
                            Assert.IsTrue(column >= 0 && column <= 1);
                            foreach (double x in new[] { lat, water, t, excess, calm.ExcessJ, column,
                                D.ColumnT(c, lat, h + 5000, 0, 0) }) output.Write(x);
                            continue;
                        }
                        if (terrainOnly)
                        {
                            double flatLow = SkeletonMoisture.Low(c, body.Climate, lat, 0, water, sample.W[0] / wf);
                            double flatSurface = T(-h), flatTop = T(5000 - h);
                            D.Convective(c, lat, 0, flatSurface, flatLow, sample.TAnomK, warm, out _, out _, out var flat);
                            double heat = air.Cp * ((t - T(5000)) - (flatSurface - flatTop));
                            double lv = air.Condensable.LatentHeatJKg;
                            double surface = lv * flatLow * (D.Qs(c, t, P(0)) - D.Qs(c, flatSurface, P(-h)));
                            double humidityChange = lv * (low - flatLow) * D.Qs(c, t, P(0));
                            double top = lv * (D.Qs(c, flatTop, P(5000 - h)) - D.Qs(c, T(5000), P(5000)));
                            Assert.AreEqual(excess, flat.ExcessJ + heat + surface + humidityChange + top, 1e-8);
                            foreach (double x in new[] { lat, water, t, excess, flat.ExcessJ, heat, surface, humidityChange, top })
                                output.Write(x);
                            continue;
                        }
                        if (environmentOnly)
                        {
                            foreach (double x in new[] { lat, water, t, excess, T(1400), T(1800), T(2500),
                                P(2500), sample.W[0] / wf, sample.W[1] / wf, sample.W[2] / wf })
                            {
                                Assert.IsFalse(double.IsNaN(x) || double.IsInfinity(x));
                                output.Write(x);
                            }
                            continue;
                        }
                        double delta = 0;
                        if (contrast)
                        {
                            var b = ClimateTable.BandWeights(lat);
                            delta = b.W0 * shift[b.I0] + b.W1 * shift[b.I1] + b.W2 * shift[b.I2] + b.W3 * shift[b.I3] - anchor;
                        }
                        if (spread)
                        {
                            var s = climate.Spread(lat, water);
                            double radius = Math.Sqrt(-2 * Math.Log(1 - noise.NextDouble()));
                            double angle = 2 * Math.PI * noise.NextDouble();
                            double zr = radius * Math.Cos(angle), zh = radius * Math.Sin(angle);
                            delta += s.Oh + s.Sh * (zr * s.Rho + zh * Math.Sqrt(1 - s.Rho * s.Rho));
                            r = Math.Max(0, Math.Min(1, r + s.Or + s.Sr * zr));
                        }
                        // Lift the scalar trigger perturbation to a parcel at fixed surface RH.
                        // Leave the environmental temperature profile unchanged.
                        if (delta != 0)
                        {
                            double lv = air.Condensable.LatentHeatJKg;
                            double goal = air.Cp * t + lv * q + delta;
                            double lo = Math.Min(t, t + delta / air.Cp), hi = Math.Max(t, t + delta / air.Cp);
                            for (int j = 0; j < 42; ++j)
                            {
                                t = (lo + hi) / 2;
                                q = low * D.Qs(c, t, P(0));
                                if (air.Cp * t + lv * q < goal) lo = t;
                                else hi = t;
                            }
                            Assert.AreEqual(goal, air.Cp * t + lv * q, 1e-6);
                            excess += delta;
                        }
                        double left = 0, right = 5000;
                        for (int j = 0; j < 32; ++j)
                        {
                            double z = (left + right) / 2;
                            if (D.Qs(c, t - air.G * z / air.Cp, P(z)) > q) left = z;
                            else right = z;
                        }
                        var heights = new[] { RdfReference.LevelRefM(0),
                            Math.Max(RdfReference.LevelRefM(1) - h, RdfReference.LevelGroundClearE),
                            Math.Max(RdfReference.LevelRefM(2) - h, RdfReference.LevelGroundClearE) };
                        var humidity = new[] { low, mid, high };
                        Array.Sort(heights, humidity);
                        foreach (double x in new[] { lat, t, q, right, water, low, humidity[0], humidity[1], humidity[2],
                            excess, heights[0], heights[1], heights[2], P(0), r, h, air.Cp, air.G }) output.Write(x);
                        for (int j = 0; j <= 8; ++j)
                        {
                            double z = right + (5000 - right) * j / 8;
                            output.Write(T(z));
                            output.Write(P(z));
                        }
                    }
                }
            }
            Console.WriteLine(path);
            Console.WriteLine(FormattableString.Invariant($"Lv={air.Condensable.LatentHeatJKg} epsilon={air.Condensable.Epsilon} Rd={air.Rd}"));
        }
    }
}
