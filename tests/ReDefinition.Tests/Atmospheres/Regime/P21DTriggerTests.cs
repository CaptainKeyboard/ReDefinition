using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using P17I1LayoutTests = ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests;
using R = ReDefinition.Atmospheres.Regime.RegimeReference;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21D (D-P21D-1..3; P21D-DESIGN.md section 4 with the fixes of P21D-DESIGN-CHECK): THE TRIGGER OVER THE UNRESOLVED SPREAD.
    // T4 (a) the closed-form expected smoothstep against quadrature, (b) the drive against a full 2-D quadrature of the bivariate Gaussian,
    // (c) the zero-spread, zero-offset identity with P21C's law (bit for bit, the explicit branch) and the quadrature path at a vanishing
    // spread (tolerance); T5 the exact pre-rejection (the list with and without it bit for bit; the bound above the drive, F7 margin);
    // T6 the table's provenance (ClimateTable.Trigger*Derived == the two committed logs).
    [TestClass]
    public class P21DTriggerTests
    {
        [TestMethod]
        public void ConvectionIsSharedWithinEachBodyAndHandlesAbsentSurfaceClasses()
        {
            var home = P19RdfTests.Kerbin().Body;
            foreach (bool ocean in new[] { false, true })
            {
                var body = new SkeletonBody(home.Sheet, home.RadiusM, home.ObliquityRad, home.YearS,
                    home.Seed, oceanWithoutRaster: ocean, weather: home.RequiredWeather);
                var task = body.Climate.PrepareConvection();
                Assert.AreSame(task, body.Climate.PrepareConvection());
                var climate = task.GetAwaiter().GetResult();
                Assert.AreSame(climate, body.Climate.Convection);
                Assert.AreNotSame(home.Climate.Convection, climate);
                Assert.IsTrue((ocean ? climate.Land : climate.Ocean).All(x => x == 0));
                Assert.IsTrue((ocean ? climate.Ocean : climate.Land).Any(x => x > 0));
                foreach (double x in climate.Offset) Assert.IsTrue(!double.IsNaN(x) && !double.IsInfinity(x));
            }
        }

        [TestMethod]
        public void TheClimateDriveIsBoundedAndContinuousAcrossBands()
        {
            var climate = P19RdfTests.Kerbin().Body.Climate;
            Assert.IsNotNull(climate.Convection);
            Assert.AreSame(climate.Convection, climate.Convection);
            foreach (double water in new[] { 0.0, .35, 1.0 })
            for (int j = 0; j <= 180; j++)
            {
                double lat = (j - 90) * Math.PI / 180;
                var s = climate.DeepSpread(lat, water);
                var mirror = climate.DeepSpread(-lat, water);
                Assert.IsTrue(s.HasClimateRate);
                Assert.AreEqual(s.ClimateRate, mirror.ClimateRate);
                Assert.AreEqual(s.Oh, mirror.Oh);
                Assert.IsTrue(s.ClimateRate >= 0 && s.ClimateRate <= 1);
                if (j % 5 == 0 && j > 0 && j < 180)
                {
                    var left = climate.DeepSpread(lat - 1e-10, water);
                    var right = climate.DeepSpread(lat + 1e-10, water);
                    Assert.AreEqual(left.ClimateRate, right.ClimateRate, 1e-8);
                    Assert.AreEqual(left.Oh, right.Oh, 1e-4);
                }
                foreach (double z in new[] { -5.0, -1.0, 0.0, 1.0, 5.0 })
                {
                    var di = new RegimeDiagnosis.DeepInput { ExcessJ = z * s.Sh - s.Oh };
                    double drive = RegimeDiagnosis.DeepDrive(di, .5, s, out double conditional);
                    double probability = s.Sh > 0 ? RegimeDiagnosis.NormCdf(z) : 0;
                    Assert.AreEqual(probability * s.ClimateRate, drive, 1e-12);
                    Assert.AreEqual(probability > 0 ? s.ClimateRate : 0, conditional);
                    Assert.IsTrue(drive <= RegimeDiagnosis.DeepDriveBound(di.ExcessJ, s) + 1e-12);
                }
            }
        }

        [TestMethod]
        public void ClimateTranslationPreservesTheTableAtNodesAndFadesToZero()
        {
            const int nh = DeepResponseData.EnergySteps, nr = DeepResponseData.HumiditySteps;
            int next = 0;
            for (int row = 0; row < 2 * ClimateTable.Bands; row++)
            for (int i = -1; i <= nh; i++)
            for (int j = -1; j <= nr; j++)
            {
                double h = DeepResponseData.Climate[2 * row] + 2500 * (i - nh / 2);
                double r = DeepResponseData.Climate[2 * row + 1] + .05 * (j - nr / 2);
                double expected = 0;
                if (i >= 0 && i < nh && j >= 0 && j < nr && next < DeepResponseData.Indices.Length &&
                    DeepResponseData.Indices[next] == (row * nh + i) * nr + j)
                    expected = DeepResponseData.Response[next++];
                Assert.AreEqual(expected, DeepClimate.Demand(row, h, r), 1e-12);
            }
            Assert.AreEqual(DeepResponseData.Response.Length, next);
        }

        [TestMethod]
        public void TheComparisonLevelFollowsTheSurfaceOverHighTerrain()
        {
            var weather = P19RdfTests.Kerbin().Body.RequiredWeather;
            var a = weather.Composition;
            foreach (double h in new[] { 0.0, 3200.0, 5200.0 })
            {
                const double lat = 1.1;
                double t0 = RegimeDiagnosis.ColumnT(weather, lat, h, 0, 0);
                RegimeDiagnosis.Convective(weather, lat, h, t0, 0, 0, 0, out _, out _, out var di);
                double tm = RegimeDiagnosis.ColumnT(weather, lat, h + 5000, 0, 0);
                double pm = RegimeDiagnosis.PressureHpa(weather, lat, h + 5000);
                double qm = RegimeDiagnosis.Qs(weather, tm, pm);
                Assert.AreEqual(tm, di.TmK);
                Assert.AreEqual(a.Cp * (t0 - tm) - a.G * 5000 - a.Condensable.LatentHeatJKg * qm, di.ExcessJ, 1e-8);
            }
        }

        private static double Quad(Func<double, double> f, double a, double b, int n)
        {
            double h = (b - a) / (n - 1), s = 0.0;
            for (int i = 0; i < n; i++) s += (i == 0 || i == n - 1 ? 0.5 : 1.0) * f(a + i * h);
            return s * h;
        }

        private static double Phi(double x) { return Math.Exp(-0.5 * x * x) / Math.Sqrt(2.0 * Math.PI); }

        // T4 (a)
        [TestMethod]
        public void TheExpectedSmoothstepMeetsQuadrature()
        {
            const double c = R.CapeDeepJ;
            double worst = 0.0;
            foreach (double m in new[] { -6000.0, -2610.0, -800.0, -100.0, 0.0, 300.0, 800.0, 1500.0, 3000.0, 9000.0 })
                foreach (double s in new[] { 1.0, 50.0, 400.0, 1313.0, 4000.0, 12000.0 })
                {
                    double q = Quad(y => RegimeDiagnosis.Smooth(0.0, c, y) * Phi((y - m) / s) / s, m - 10.0 * s, m + 10.0 * s, 20001);
                    double e = RegimeDiagnosis.ExpectedSmooth(m, s, c);
                    worst = Math.Max(worst, Math.Abs(e - q));
                    Assert.AreEqual(q, e, 1e-4, "m " + m + ", s " + s);
                }
            Console.WriteLine("largest |closed form - quadrature| " + worst.ToString("0.0e0", CultureInfo.InvariantCulture));
            // the normal tail (Hart 1968 algorithm 5666 as given by West 2005): verified against Simpson quadrature, absolute 1e-12 and
            // relative 1e-9 in the tail
            foreach (double x in new[] { 0.0, 0.1, 0.4, 1.0, 2.0, 3.0, 5.0, 6.9, 7.2, 9.0, 12.0 })
            {
                double q = Simpson(t => Phi(t), x, x + 30.0, 600001);
                Assert.AreEqual(q, RegimeDiagnosis.NormTail(x), Math.Max(1e-15, 1e-9 * q), "Q(" + x + ")");
                Assert.AreEqual(q, RegimeDiagnosis.NormTail(x), 1e-12, "Q(" + x + ") absolute");
            }
            Assert.AreEqual(0.5, RegimeDiagnosis.NormCdf(0.0), 1e-14);
            Assert.AreEqual(1.0 - RegimeDiagnosis.NormTail(1.3), RegimeDiagnosis.NormCdf(1.3), 0.0);
        }

        private static double Simpson(Func<double, double> f, double a, double b, int n)
        {
            double h = (b - a) / (n - 1), s = f(a) + f(b);
            for (int i = 1; i < n - 1; i++) s += (i % 2 == 1 ? 4.0 : 2.0) * f(a + i * h);
            return s * h / 3.0;
        }

        private static RegimeDiagnosis.DeepInput Input(double excess, double tm)
        {
            return new RegimeDiagnosis.DeepInput { ExcessJ = excess, CpMoist = 1004.0 * 2.2, TmK = tm, G = 9.81 };
        }

        // T4 (b): the composite Gauss-Legendre over r with the closed form over Delta h against a 2-D trapezoid quadrature (+-8 sd, 801 x 801),
        // the design's bar 2e-3; five set cases (one at M's cap) and 60 random ones in the table's range
        [TestMethod]
        public void TheDriveMeetsTheBivariateQuadrature()
        {
            double worst = 0.0;
            var rnd = new Random(31);
            var random = Enumerable.Range(0, 60).Select(_ => new
            {
                E = -25000.0 + 35000.0 * rnd.NextDouble(), R = 0.3 + 0.65 * rnd.NextDouble(),
                S = new ClimateTable.TriggerSpread
                {
                    Oh = 0.0, Sh = 2000.0 + 8000.0 * rnd.NextDouble(), Or = 0.0, Sr = 0.03 + 0.27 * rnd.NextDouble(), Rho = -0.2 + 0.95 * rnd.NextDouble()
                },
            });
            foreach (var cs in new[]
                     {
                         new { E = -20000.0, R = 0.6, S = new ClimateTable.TriggerSpread { Oh = 500.0, Sh = 8000.0, Or = 0.02, Sr = 0.18, Rho = 0.5 } },
                         new { E = -8000.0, R = 0.55, S = new ClimateTable.TriggerSpread { Oh = -1500.0, Sh = 6000.0, Or = -0.05, Sr = 0.2, Rho = 0.6 } },
                         new { E = 2000.0, R = 0.75, S = new ClimateTable.TriggerSpread { Oh = 0.0, Sh = 4000.0, Or = 0.0, Sr = 0.09, Rho = 0.35 } },
                         new { E = 9000.0, R = 0.8, S = new ClimateTable.TriggerSpread { Oh = 200.0, Sh = 5000.0, Or = 0.01, Sr = 0.1, Rho = -0.2 } },
                         new { E = -3000.0, R = 0.4, S = new ClimateTable.TriggerSpread { Oh = 0.0, Sh = 10000.0, Or = 0.0, Sr = 0.3, Rho = 0.7 } },
                         new { E = 2000.0, R = 0.736, S = new ClimateTable.TriggerSpread { Oh = 0.0, Sh = 6000.0, Or = 0.0, Sr = 0.25, Rho = 0.6 } },
                     }.Concat(random))
            {
                RegimeDiagnosis.DeepInput di = Input(cs.E, 255.0);
                double cond;
                double d = RegimeDiagnosis.DeepDrive(di, cs.R, cs.S, out cond);
                var s = cs.S;
                double sq = Math.Sqrt(1.0 - s.Rho * s.Rho);
                double q = Quad(z2 => Phi(z2) * RegimeDiagnosis.DeepMoisture(Math.Max(0.0, Math.Min(1.0, cs.R + s.Or + s.Sr * z2)))
                                       * Quad(z1 => Phi(z1) * RegimeDiagnosis.Smooth(0.0, R.CapeDeepJ, di.Cape(cs.E + s.Oh + s.Sh * (s.Rho * z2 + sq * z1))), -8.0, 8.0, 801),
                    -8.0, 8.0, 801);
                worst = Math.Max(worst, Math.Abs(d - q));
                Assert.AreEqual(q, d, 2e-3, "excess " + cs.E);
                Assert.IsTrue(cond >= d - 1e-15 && cond <= 1.0, "the conditional drive lies between the drive and 1");
            }
            Console.WriteLine("largest |drive - 2-D quadrature| " + worst.ToString("0.0e0", CultureInfo.InvariantCulture));
        }

        // T4 (c): spreads AND offsets 0 -> P21C's law smoothstep(0, CapeDeepJ, CAPE) M(r) bit for bit (the explicit branch); a vanishing
        // spread on the quadrature path -> the same within 1e-12
        [TestMethod]
        public void AtZeroSpreadAndOffsetTheDriveIsTheUnspreadLaw()
        {
            SkeletonBody body = P19RdfTests.Kerbin().Body;
            var bw = body.RequiredWeather;
            var rng = new Random(17);
            int n = 0;
            for (int k = 0; k < 4000; k++)
            {
                double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), hE = rng.NextDouble() * 3000.0, rh = rng.NextDouble(), r = rng.NextDouble();
                double tAnom = 6.0 * (rng.NextDouble() - 0.5), warm = rng.NextDouble();
                double t0 = RegimeDiagnosis.ColumnT(bw, lat, hE, tAnom, warm);
                double idx, cape;
                RegimeDiagnosis.DeepInput di;
                RegimeDiagnosis.Convective(bw, lat, hE, t0, rh, tAnom, warm, out idx, out cape, out di);
                double law = RegimeDiagnosis.Smooth(0.0, R.CapeDeepJ, cape) * RegimeDiagnosis.DeepMoisture(r);
                double cond;
                double d = RegimeDiagnosis.DeepDrive(di, r, new ClimateTable.TriggerSpread(), out cond);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(law), BitConverter.DoubleToInt64Bits(d), "bit for bit");
                Assert.AreEqual(cape > 0.0 ? law : 0.0, cond, 0.0, "conditional = the law where CAPE > 0");
                double tiny = RegimeDiagnosis.DeepDrive(di, r, new ClimateTable.TriggerSpread { Sh = 1e-9, Sr = 1e-15, Rho = 0.4 }, out cond);
                Assert.AreEqual(law, tiny, 1e-12, "the quadrature path at a vanishing spread");
                if (cape > 0.0) n++;
            }
            Assert.IsTrue(n > 100, "CAPE > 0 sampled");
        }

        // T5: the pre-rejection is exact (the list bit for bit with every candidate evaluated, 12 UTs) and the bound lies above the drive
        [TestMethod]
        public void ThePreRejectionLeavesTheListBitIdentical()
        {
            Skel s0 = P19RdfTests.Kerbin();
            int cells = 0;
            foreach (double ut in P19RdfTests.KeyUts(12, 66))
            {
                var ska = new Skel(s0.Body);
                var a = new WeatherCellList(ska);
                a.At(ut, ska.At(ut));
                var skb = new Skel(s0.Body);
                var b = new WeatherCellList(skb) { EvaluateEveryCandidate = true };
                b.At(ut, skb.At(ut));
                Assert.AreEqual(b.Count, a.Count, "count at " + ut);
                for (int i = 0; i < a.Count; i++)
                {
                    Assert.AreEqual(b.Cells[i].Id, a.Cells[i].Id);
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(b.Cells[i].Drive), BitConverter.DoubleToInt64Bits(a.Cells[i].Drive));
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(b.Cells[i].TopM), BitConverter.DoubleToInt64Bits(a.Cells[i].TopM));
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(b.Cells[i].LatRad), BitConverter.DoubleToInt64Bits(a.Cells[i].LatRad));
                }
                Assert.IsTrue(a.DrivesSkipped > 0, "the bound rejects somewhere");
                cells += a.Count;
            }
            Console.WriteLine("12 UTs, " + cells + " list entries identical");
            // the bound (MayDrive) above the drive at the same place (F7: both sides carry the CDF polynomial)
            var sk = new Skel(s0.Body);
            var cl = new WeatherCellList(sk);
            var rng = new Random(23);
            SkeletonSnapshot snap = sk.At(P19RdfTests.KeyUts(1, 70)[0]);
            int rejected = 0;
            for (int k = 0; k < 3000; k++)
            {
                double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                double d = cl.Drive(snap, lat, lon);
                if (cl.MayDrive(snap, lat, lon)) continue;
                rejected++;
                Assert.IsTrue(d < 1.0 / WeatherCellList.Quantum, "a rejected candidate's drive lies below one quantum: " + d);
            }
            Console.WriteLine("rejected " + rejected + " of 3000");
            // the bound's property itself on synthetic inputs over the whole range (|Rho| up to TrigRhoMax, the tails included)
            var rs = new Random(41);
            double worstRatio = 0.0;
            for (int k = 0; k < 200000; k++)
            {
                var s = new ClimateTable.TriggerSpread
                {
                    Oh = 4000.0 * (rs.NextDouble() - 0.5), Sh = 100.0 + 12000.0 * rs.NextDouble(), Or = 0.1 * (rs.NextDouble() - 0.5),
                    Sr = 0.4 * rs.NextDouble(), Rho = 2.0 * R.TrigRhoMax * (rs.NextDouble() - 0.5),
                };
                double excess = -40.0 * s.Sh * rs.NextDouble() + 6.0 * s.Sh * rs.NextDouble();
                RegimeDiagnosis.DeepInput di = Input(excess, 230.0 + 80.0 * rs.NextDouble());
                double cond;
                double d = RegimeDiagnosis.DeepDrive(di, rs.NextDouble(), s, out cond);
                double bound = RegimeDiagnosis.DeepDriveBound(excess, s);
                Assert.IsTrue(d <= bound + 1e-12, "bound " + bound + " < drive " + d);
                if (d > 1e-12) worstRatio = Math.Max(worstRatio, d / (bound / R.TrigBoundFactor));
            }
            Console.WriteLine("largest drive / exact trigger probability " + worstRatio.ToString("0.0000", CultureInfo.InvariantCulture) + " (bound factor " + R.TrigBoundFactor + ")");
        }

        // T6: THE TABLE'S PROVENANCE: ClimateTable.Trigger*Derived = NCEP R1 (spread_derivation.txt, its table hash) minus the generator's own
        // part (skeleton_spread.txt): Sh = sqrt(max(0, Sh_R1^2 - Sh_gen^2)), Sr likewise, Oh = Oh_R1 - Oh_gen, Or likewise, Rho = Rho_R1;
        // rounded to 0.1 J/kg and 1e-4
        [TestMethod]
        public void TheTriggerTableIsTheDerivationMinusTheGeneratorsPart()
        {
            string dir = Path.Combine(P17I1LayoutTests.RepoRoot(), "tests", "ReDefinition.Tests", "Atmospheres", "Regime", "P21D");
            string[] r1 = File.ReadAllLines(Path.Combine(dir, "spread_derivation.txt"));
            string[] gen = File.ReadAllLines(Path.Combine(dir, "skeleton_spread.txt"));
            string table = string.Join("", r1.Where(l => l.StartsWith("Ocean ") || l.StartsWith("Land ")).Select(l => l + "\n"));
            string sha;
            using (var h = SHA256.Create()) sha = string.Concat(h.ComputeHash(Encoding.ASCII.GetBytes(table)).Select(x => x.ToString("x2")));
            StringAssert.Contains(string.Join("\n", r1), "# table sha256 " + sha, "the R1 table is the tool's output");
            Func<string[], string, double[]> row = (lines, key) => lines.First(l => l.StartsWith(key + ":")).Substring(key.Length + 1).Split(',')
                .Select(s => double.Parse(s.Trim(), CultureInfo.InvariantCulture)).ToArray();
            foreach (var cls in new[] { new { Name = "Ocean", T = ClimateTable.TriggerOceanDerived }, new { Name = "Land", T = ClimateTable.TriggerLandDerived } })
            {
                double[] ohE = row(r1, cls.Name + " Oh"), shE = row(r1, cls.Name + " Sh"), orE = row(r1, cls.Name + " Or"), srE = row(r1, cls.Name + " Sr");
                double[] rhoE = row(r1, cls.Name + " Rho");
                double[] ohM = row(gen, cls.Name + " Oh"), shM = row(gen, cls.Name + " Sh"), orM = row(gen, cls.Name + " Or"), srM = row(gen, cls.Name + " Sr");
                for (int b = 0; b < ClimateTable.Bands; b++)
                {
                    Assert.AreEqual(Math.Round(ohE[b] - ohM[b], 1), cls.T[b], 1e-9, cls.Name + " Oh " + b);
                    Assert.AreEqual(Math.Round(Math.Sqrt(Math.Max(0.0, shE[b] * shE[b] - shM[b] * shM[b])), 1), cls.T[ClimateTable.Bands + b], 1e-9, cls.Name + " Sh " + b);
                    Assert.AreEqual(Math.Round(orE[b] - orM[b], 4), cls.T[2 * ClimateTable.Bands + b], 1e-9, cls.Name + " Or " + b);
                    Assert.AreEqual(Math.Round(Math.Sqrt(Math.Max(0.0, srE[b] * srE[b] - srM[b] * srM[b])), 4), cls.T[3 * ClimateTable.Bands + b], 1e-9, cls.Name + " Sr " + b);
                    Assert.AreEqual(rhoE[b], cls.T[4 * ClimateTable.Bands + b], 1e-9, cls.Name + " Rho " + b);
                }
            }
        }
    }
}
