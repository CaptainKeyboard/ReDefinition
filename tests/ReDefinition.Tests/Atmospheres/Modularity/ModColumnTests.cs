using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.Modularity
{
    // MOD G2: THE GENERATOR'S COLUMN IS THE BODY'S A3 COLUMN (GeneratorColumn). Exactness against ReferenceColumn on the nodes and between
    // them, the float twin against the double, the HLSL grid defines, the inverse pressure height, and the anchoring at the game's air.
    [TestClass]
    public class ModColumnTests
    {
        private static GeneratorColumn Kerbin() { return StockBodies.Weather("Kerbin").Column; }

        private static string F(double v, string fmt = "0.0000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        [TestMethod]
        public void TheColumnIsTheA3ColumnOnItsNodesAndCloseBetweenThem()
        {
            SurfaceTemperatureProfile p = StockBodies.Get("Kerbin").Surface;
            GeneratorColumn c = Kerbin();
            for (int i = 0; i < GeneratorColumn.LatRows; i++)
            {
                ReferenceColumn r = p.ColumnAt(-90.0 + GeneratorColumn.LatStepDeg * i);
                for (int j = 0; j < c.ZRows; j++)
                {
                    Assert.AreEqual(r.TemperatureK(j * GeneratorColumn.DzE), c.NodeT(i, j), 0.0, "node T");
                    Assert.AreEqual(Math.Log(r.PressureHpa(j * GeneratorColumn.DzE)), c.NodeLnP(i, j), 0.0, "node ln p");
                }
            }
            // between the nodes: against the A3 column at the exact latitude (the bilinear rule's error)
            var rng = new Random(5);
            double maxT = 0.0, maxP = 0.0;
            for (int n = 0; n < 20000; n++)
            {
                double latDeg = -90.0 + 180.0 * rng.NextDouble(), z = c.TopE * rng.NextDouble();
                ReferenceColumn r = p.ColumnAt(latDeg);
                double la = latDeg * Math.PI / 180.0;
                maxT = Math.Max(maxT, Math.Abs(c.TemperatureK(la, z) - r.TemperatureK(z)));
                maxP = Math.Max(maxP, Math.Abs(c.PressureHpa(la, z) / r.PressureHpa(z) - 1.0));
            }
            Console.WriteLine("Kerbin generator column vs the A3 column at the exact latitude: T max " + F(maxT) + " K, p max rel " + F(maxP, "0.000000"));
            // [CLAUDE bar] the grid's own error: 0.25 K and 0.1 % (the profile is linear between its 10-degree nodes; the A3 blend is not)
            Assert.IsTrue(maxT < 0.25, "T between the nodes");
            Assert.IsTrue(maxP < 1e-3, "p between the nodes");
        }

        [TestMethod]
        public void TheFloatTwinOfTheColumnMatchesTheDouble()
        {
            BodyWeather w = StockBodies.Weather("Kerbin");
            GeneratorColumn c = w.Column;
            var rng = new Random(6);
            double maxT = 0.0, maxQ = 0.0;
            for (int n = 0; n < 20000; n++)
            {
                double la = Math.Asin(2.0 * rng.NextDouble() - 1.0), z = -500.0 + 12500.0 * rng.NextDouble();
                maxT = Math.Max(maxT, Math.Abs(c.TemperatureKF((float)la, (float)z) - c.TemperatureK(la, z)));
                double q = RdfReference.SaturationQ(w, la, z);
                maxQ = Math.Max(maxQ, Math.Abs(RdfReference.SaturationQF(w, (float)la, (float)z) / q - 1.0));
            }
            Console.WriteLine("float twin: T max " + F(maxT, "0.000000") + " K, q_s max rel " + F(maxQ, "0.0000000"));
            Assert.IsTrue(maxT < 1e-3, "T in float");
            Assert.IsTrue(maxQ < 2e-5, "q_s in float");
        }

        [TestMethod]
        public void TheColumnDefinesEqualTheCpuConstants()
        {
            string text = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "RdfTraceCommon.cginc"));
            var d = new Dictionary<string, double>();
            foreach (Match m in Regex.Matches(text, @"#define\s+COL_(\w+)\s+(-?[0-9.]+)\s*$", RegexOptions.Multiline))
                d[m.Groups[1].Value] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            Assert.AreEqual(GeneratorColumn.LatRows, d["LatRows"]);
            Assert.AreEqual(GeneratorColumn.LatStepDeg, d["LatStepDeg"]);
            Assert.AreEqual(GeneratorColumn.DzE, d["DzE"]);
            StringAssert.Contains(text, "StructuredBuffer<float2> _RdfColumn;");
            // no stand-in column is left in the generator's shaders
            foreach (string f in new[] { "RdfTraceCommon.cginc", "I1Regime.cginc", "ReDefinitionAtmospheresRdf.compute", "ReDefinitionAtmospheresRdfGrid.compute" })
            {
                string s = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", f));
                foreach (string gone in new[] { "TsEquatorK", "TsContrastK", "LapseRateKPerM", "BarometricExponent", "SurfacePressureHpa" })
                    Assert.IsFalse(s.Contains(gone), f + " still names the stand-in " + gone);
            }
        }

        [TestMethod]
        public void TheHeightOfAPressureInvertsThePressure()
        {
            GeneratorColumn c = Kerbin();
            foreach (double latDeg in new[] { -89.0, -45.0, 0.0, 13.0, 61.0 })
                foreach (double p in new[] { 950.0, 850.0, 700.0, 500.0, 300.0 })
                {
                    double la = latDeg * Math.PI / 180.0;
                    double z = c.HeightOfPressure(la, p);
                    Assert.AreEqual(p, c.PressureHpa(la, z), 1e-6 * p, "p(z(p)) at " + latDeg + " deg, " + p + " hPa");
                }
        }

        // the generator's sea-level temperature IS the game's daily mean (A3 anchors there); the former stand-in was 300 - 45 sin^2(lat)
        [TestMethod]
        public void TheGeneratorSurfaceTemperatureIsTheGamesAir()
        {
            foreach (string name in new[] { "Kerbin", "Laythe" })
            {
                SurfaceTemperatureProfile p = StockBodies.Get(name).Surface;
                GeneratorColumn c = StockBodies.Weather(name).Column;
                double worst = 0.0, worstOld = 0.0;
                for (double latDeg = -90.0; latDeg <= 90.0; latDeg += 1.0)
                {
                    double la = latDeg * Math.PI / 180.0, s = Math.Sin(la);
                    worst = Math.Max(worst, Math.Abs(c.SurfaceTemperatureK(la) - p.At(latDeg)));
                    worstOld = Math.Max(worstOld, Math.Abs(300.0 - 45.0 * s * s - p.At(latDeg)));
                }
                Console.WriteLine(name + ": generator T_s vs the game's daily mean: max " + F(worst, "0.000") + " K (the former stand-in: " + F(worstOld, "0.0") + " K)");
                Assert.IsTrue(worst < 0.05, name + ": the generator reads the body's air");
            }
        }
    }
}
