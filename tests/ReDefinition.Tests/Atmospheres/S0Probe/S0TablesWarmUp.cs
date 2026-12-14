using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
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
    // It builds the product field with the game host's own steps (S0FieldHost's worker and this class both go through FieldBuildInputs:
    // Sheet, Stub, DefinitionHash; then FieldTables.BuildProduct into the folder) on the game's own inputs: the record the game host wrote
    // into its tables folder (FieldBuildInputs.RecordFile; the runner keeps it in the store), with the home raster's hash from
    // REDEFINITION_S0_TERRAIN_DIR (S0 P11). S0 P20 R3: the G0 census dump is only the stand-in without a record (its 1 mK values differ
    // from the game's in one sample at +-50 deg, so its definition hash 4f2ef760cbbfbd8e was never the game's 3b4f9492f765616a). A hit
    // returns in the bakes' seconds; a miss calibrates (~255 s) and writes the file the game's host then reads. The runner copies the store
    // into the game's PluginData/field-tables before the start.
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
            string inputsNote;
            FieldBuildInputs inputs = Inputs(dir, Environment.GetEnvironmentVariable(TerrainDirVariable), out inputsNote);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float[] ceiling;
            string note;
            ulong hash, key;
            DensityFieldSlice field = Build(inputs, dir, out hash, out key, out ceiling, out note);
            // the warm-up's key trace (compare with the game's field-tables-<key>.key.txt when a start misses)
            FieldTables.WriteKeyTrace(Path.Combine(dir, "warm-up-key.txt"), field, inputs.Stub(inputs.Sheet()), hash);
            string line = "S0 tables warm-up: " + note + "; " + inputsNote + "; definition hash " + hash.ToString("x16") + "; file " + Path.GetFileName(FieldTables.PathFor(dir, key))
                          + "; " + watch.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s";
            File.WriteAllText(Path.Combine(dir, "warm-up.txt"), line + Environment.NewLine);
            Console.WriteLine(line);
            Assert.IsTrue(File.Exists(FieldTables.PathFor(dir, key)), "the tables file stands in the store: " + note);
        }

        // S0 P20 R3: the warm-up's inputs. The game's own record (FieldBuildInputs.RecordFile, written by S0FieldHost into its tables folder
        // and kept by the runner in the store): the game's body numbers and its surface temperatures at full precision. Without a record the
        // G0 census dump (the game's numbers rounded to 1 mK: its definition hash is not the game's; named in the note). The home raster's
        // hash from the runner's terrain store where it holds one (S0 P11, D10: the raster the game loads next), else the record's.
        internal static FieldBuildInputs Inputs(string tablesDir, string terrainDir, out string note)
        {
            string why;
            FieldBuildInputs inputs = FieldBuildInputs.TryLoad(Path.Combine(tablesDir, FieldBuildInputs.RecordFile), out why);
            if (inputs != null)
                note = "the game's build inputs (" + FieldBuildInputs.RecordFile + ")";
            else
            {
                inputs = new FieldBuildInputs
                {
                    RadiusM = HomeRadiusM, SiderealDayS = HomeRotationPeriodS, Solid = true, Ocean = true, SurfaceKpa = HomeSeaLevelKpa,
                    SurfaceK = FieldBuildInputs.Values(SurfaceTemperatureFill.FromSamples(FromDump())),
                };
                note = "STAND-IN inputs: " + why + "; the census dump's surface temperatures (not the game's key)";
            }
            if (!string.IsNullOrEmpty(terrainDir))
            {
                string terrainNote;
                ulong store = TerrainRasterCache.HomeRasterHash(terrainDir, out terrainNote);
                if (store != 0UL)
                {
                    if (inputs.RasterHash != 0UL && inputs.RasterHash != store)
                        note += "; the terrain store's raster " + store.ToString("x16") + " replaces the record's " + inputs.RasterHash.ToString("x16");
                    inputs.RasterHash = store;
                }
                note += "; " + terrainNote;
            }
            return inputs;
        }

        // The game host's steps on the inputs (S0FieldHost's worker: FieldBuildInputs.Sheet, Stub, DefinitionHash, FieldTables.BuildProduct).
        internal static DensityFieldSlice Build(FieldBuildInputs inputs, string tablesDir, out ulong hash, out ulong key, out float[] ceiling, out string note)
        {
            ScaleSheet sheet = inputs.Sheet();
            StubI1 stub = inputs.Stub(sheet);
            hash = inputs.DefinitionHash();
            DensityFieldSlice field = FieldTables.BuildProduct(stub, hash, tablesDir, out ceiling, out note);
            key = FieldTables.Key(field, stub, hash);
            return field;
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
