using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Tests.Atmospheres.B09;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P08 THE RUNNER'S TABLES WARM-UP (DECISIONS D-TABLES-1: "the S0 runner warms the cache before K1"). Not a test of the suite: category
    // Explore (left out by tools/dotnet_test.py's default filter) and it does nothing without the environment variable
    // REDEFINITION_S0_TABLES_DIR. tools/atmo_series.py (warm_tables) runs it for a series with "fieldTablesWarm": true before the deploying
    // build, calling dotnet test DIRECTLY (tools/dotnet_test.py would wait on the runner's own exclusive lock), with a 900 s limit:
    //   dotnet test tests/ReDefinition.Tests/ReDefinition.Tests.csproj -c Release -p:DeployToGameData=false
    //     --filter "FullyQualifiedName~S0TablesWarmUp"   with REDEFINITION_S0_TABLES_DIR=<store>
    // The runner accepts exit 0 only with a fresh warm-up.txt that names a tables file standing in the store.
    // It builds the product field exactly as the game host does (S0FieldHost's worker: ScaleSheet.ForHomeBody with the home body's numbers,
    // StubI1.Paint at StubPlace, WeatherDefinitionPart.Compute with the home raster's hash from REDEFINITION_S0_TERRAIN_DIR (S0 P11; 0 when
    // the store has none), FieldTables.BuildProduct into the folder), with the
    // SurfaceTemperatureProfile filled from the G0 census dump of the game's own calls (P07: the same profile bits and definition hash as the
    // game's thermal table, P07SurfaceTemperatureTests). A hit returns in the bakes' seconds; a miss calibrates (~255 s) and writes the file
    // the game's host then reads. The runner copies the store into the game's PluginData/field-tables before the start.
    [TestClass]
    public class S0TablesWarmUp
    {
        internal const string DirVariable = "REDEFINITION_S0_TABLES_DIR";
        // S0 P11: the runner's terrain store (the game's PluginData/terrain of the last start), for the home raster's hash.
        internal const string TerrainDirVariable = "REDEFINITION_S0_TERRAIN_DIR";
        // The home body's numbers as the game gives them (full-facts-Kerbin.json; P07SurfaceTemperatureTests).
        internal const double HomeRadiusM = 600000.0, HomeRotationPeriodS = 21549.425183089825, HomeSeaLevelKpa = 101.324996948242;

        [TestMethod, TestCategory("Explore")]
        public void WarmTheFieldTablesCache()
        {
            string dir = Environment.GetEnvironmentVariable(DirVariable);
            if (string.IsNullOrEmpty(dir))
            {
                Assert.Inconclusive(DirVariable + " is not set: the warm-up runs only for tools/atmo_series.py");
                return;
            }
            Directory.CreateDirectory(dir);
            SurfaceTemperatureProfile surface = SurfaceTemperatureFill.FromSamples(FromDump());
            ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeRotationPeriodS, true, true, HomeSeaLevelKpa, ScaleSheet.ProductVariant);
            StubI1 stub = StubI1.Paint(sheet, surface.ColumnAt(StubPlace.LatitudeDeg));
            // S0 P11 (D10, D-TABLES-1): the home raster's hash from the runner's terrain store (the game's cache of an earlier start); 0 with a
            // note when the store holds none (the first start after P11 builds the raster: its tables are a miss in the game, written back)
            string terrainNote;
            ulong rasterHash = TerrainRasterCache.HomeRasterHash(Environment.GetEnvironmentVariable(TerrainDirVariable), out terrainNote);
            ulong hash = WeatherDefinitionPart.Compute(sheet, surface, rasterHash);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float[] ceiling;
            string note;
            DensityFieldSlice field = FieldTables.BuildProduct(stub, hash, dir, out ceiling, out note);
            ulong key = FieldTables.Key(field, stub, hash);
            string line = "S0 tables warm-up: " + note + "; " + terrainNote + "; definition hash " + hash.ToString("x16") + "; file " + Path.GetFileName(FieldTables.PathFor(dir, key))
                          + "; " + watch.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
            File.WriteAllText(Path.Combine(dir, "warm-up.txt"), line + Environment.NewLine);
            Console.WriteLine(line);
            Assert.IsTrue(File.Exists(FieldTables.PathFor(dir, key)), "the tables file stands in the store: " + note);
        }

        private static string RepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            return dir;
        }

        // The daily-mean layout filled from the G0 dump, as ThermalProbe.Session fills it in the game (P07SurfaceTemperatureTests.FromDump).
        internal static ThermalSamples FromDump()
        {
            string path = Path.Combine(RepoRoot(), "tests", "data", "census", "dumps", "full-facts-Kerbin.json");
            var dump = (Dictionary<string, object>)MiniJson.Parse(File.ReadAllText(path));
            var rows = (List<object>)dump["tableByHourLatitude"];
            ThermalSamples s = SurfaceTemperatureFill.DailyMeanLayout();
            s.Kelvin = new double[s.Phases * s.LongitudeDeg.Length * s.AltitudeM.Length * s.LatitudeDeg.Length];
            for (int h = 0; h < 8; h++)
                for (int l = 0; l < 19; l++)
                    s.Kelvin[(h * s.AltitudeM.Length + 0) * s.LatitudeDeg.Length + l] = (double)((List<object>)rows[h * 19 + l])[0];
            return s;
        }
    }
}
