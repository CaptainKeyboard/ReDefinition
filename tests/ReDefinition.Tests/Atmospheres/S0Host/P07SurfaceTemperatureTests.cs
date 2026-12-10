using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.B09;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // S0 P07 (P01-CHECK plan gap): SurfaceTemperatureProfile filled from the game's curves the way the host asks the game
    // (ThermalProbe.Session with SurfaceTemperatureFill.DailyMeanLayout), checked against the G0 census dump of the same calls
    // (tests/data/census/dumps/full-facts-Kerbin.json "tableByHourLatitude": GetFullTemperature(0 m, offset of GetAtmoThermalStats),
    // ThermalProbe geometry, 8 hours x 19 latitudes, rows hour-major, column 0 = sea level) and against P01's home profile (the mean of the
    // dump's 8 hours, WP2-REST rule 1).
    [TestClass]
    public class P07SurfaceTemperatureTests
    {
        // P01's home profile (ScaleSheetAndColumnTests.HomeSurfaceK).
        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private static string RepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            return dir;
        }

        // The layout filled from the dump, as ThermalProbe.Session would fill it from the game: index ((0 x hours + h) x 1 + 0) x 19 + l.
        private static ThermalSamples FromDump(out Dictionary<string, object> dump)
        {
            string path = Path.Combine(RepoRoot(), "tests", "data", "census", "dumps", "full-facts-Kerbin.json");
            dump = (Dictionary<string, object>)MiniJson.Parse(File.ReadAllText(path));
            Assert.AreEqual(8.0, (double)dump["hours"]);
            Assert.AreEqual(10.0, (double)dump["latitudeStepDeg"]);
            var rows = (List<object>)dump["tableByHourLatitude"];
            Assert.AreEqual(8 * 19, rows.Count);
            ThermalSamples s = SurfaceTemperatureFill.DailyMeanLayout();
            s.Kelvin = new double[s.Phases * s.LongitudeDeg.Length * s.AltitudeM.Length * s.LatitudeDeg.Length];
            for (int h = 0; h < 8; h++)
                for (int l = 0; l < 19; l++)
                    s.Kelvin[(h * s.AltitudeM.Length + 0) * s.LatitudeDeg.Length + l] = (double)((List<object>)rows[h * 19 + l])[0];
            return s;
        }

        [TestMethod]
        public void TheLayoutIsTheCensusGrid()
        {
            ThermalSamples s = SurfaceTemperatureFill.DailyMeanLayout();
            Assert.AreEqual(19, s.LatitudeDeg.Length);
            Assert.AreEqual(-90.0, s.LatitudeDeg[0]);
            Assert.AreEqual(90.0, s.LatitudeDeg[18]);
            CollectionAssert.AreEqual(new[] { 0.0 }, s.AltitudeM);
            // G0Probe.Facts: hour = h 2 pi / 8 from the sun's direction (0 = noon); ThermalProbe's longitude is that angle
            CollectionAssert.AreEqual(new[] { 0.0, 45.0, 90.0, 135.0, 180.0, 225.0, 270.0, 315.0 }, s.LongitudeDeg);
        }

        [TestMethod]
        public void TheProfileFromTheGamesTableIsTheG0DumpsDailyMean()
        {
            Dictionary<string, object> dump;
            SurfaceTemperatureProfile p = SurfaceTemperatureFill.FromSamples(FromDump(out dump));
            Assert.AreEqual(19, p.Count);
            Assert.AreEqual(10.0, p.LatitudeStepDeg);
            for (int l = 0; l < 19; l++)
                Assert.AreEqual(HomeSurfaceK[l], p.ValueAt(l), 1e-9, "latitude " + (-90 + 10 * l) + ": P01's home profile");
            // the definition hash part of the filled profile is P01's within the dump's rounding: the same hash where the values agree in
            // every bit, else the values differ by float-sum rounding only (asserted above)
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            bool bitwise = true;
            for (int l = 0; l < 19; l++) bitwise &= BitConverter.DoubleToInt64Bits(HomeSurfaceK[l]) == BitConverter.DoubleToInt64Bits(p.ValueAt(l));
            if (bitwise)
                Assert.AreEqual(WeatherDefinitionPart.Compute(sheet, new SurfaceTemperatureProfile(HomeSurfaceK), 0UL), WeatherDefinitionPart.Compute(sheet, p, 0UL));
            // the stub's column at the stub place comes out of the same profile (A3)
            Assert.AreEqual(new SurfaceTemperatureProfile(HomeSurfaceK).At(-0.1), p.At(-0.1), 1e-9);
        }

        [TestMethod]
        public void TwoSeparatelyFilledTablesGiveOneDefinitionHash()
        {
            // review S5: the game's thermal values may differ in their last bits between starts (float transforms in ThermalProbe's
            // geometry). Two fills with different low-bit noise (up to 1e-7 K) give the same profile bits and so the same definition hash
            // (the tables' cache key) as P01's home profile: the samples are rounded to the definition's stored precision (1 mK).
            Dictionary<string, object> dump;
            ThermalSamples a = FromDump(out dump), b = FromDump(out dump);
            var rnd = new Random(7);
            for (int i = 0; i < a.Kelvin.Length; i++)
            {
                a.Kelvin[i] += (rnd.NextDouble() - 0.5) * 2e-7;
                b.Kelvin[i] += (rnd.NextDouble() - 0.5) * 2e-7;
            }
            SurfaceTemperatureProfile pa = SurfaceTemperatureFill.FromSamples(a), pb = SurfaceTemperatureFill.FromSamples(b);
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            for (int l = 0; l < 19; l++)
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(pa.ValueAt(l)), BitConverter.DoubleToInt64Bits(pb.ValueAt(l)), "latitude index " + l);
            ulong ha = WeatherDefinitionPart.Compute(sheet, pa, 0UL), hb = WeatherDefinitionPart.Compute(sheet, pb, 0UL);
            Assert.AreEqual(ha, hb, "one definition hash for both starts");
            Assert.AreEqual(ha, WeatherDefinitionPart.Compute(sheet, SurfaceTemperatureFill.FromSamples(FromDump(out dump)), 0UL), "and the dump's own");
        }

        [TestMethod]
        public void ARaggedOrUnevenTableIsRefused()
        {
            Dictionary<string, object> dump;
            ThermalSamples s = FromDump(out dump);
            s.LatitudeDeg = (double[])s.LatitudeDeg.Clone();
            s.LatitudeDeg[3] += 1.0;
            Assert.ThrowsException<ArgumentException>(() => SurfaceTemperatureFill.FromSamples(s));
            ThermalSamples t = FromDump(out dump);
            t.Kelvin = new double[5];
            Assert.ThrowsException<ArgumentException>(() => SurfaceTemperatureFill.FromSamples(t));
        }
    }
}
