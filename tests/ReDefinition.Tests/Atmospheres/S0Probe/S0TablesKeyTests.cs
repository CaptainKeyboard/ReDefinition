using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P20 R3 (FIELD-I1-R3-REPORT 1, PRUEFPROTOKOLL 884 "tables_hit 0"): the tables warm-up's key is the game path's key. The game host
    // (S0FieldHost's worker) fills its profile from the game's thermal samples, builds through FieldBuildInputs and writes the record;
    // the warm-up reads the record and goes through the same FieldBuildInputs steps.
    [TestClass]
    public class S0TablesKeyTests
    {
        // The game's own build inputs of k1 (2026-12-10 14:25, .local\work\s0\series\K-S0\20261210-142522-k1\k1-capture-V5_stub_nadir\
        // capture.txt: build.body, build.surface_k, build.raster_hash) and the definition hash the game logged for them (also on 12-13, k20).
        internal static readonly double[] GameSurfaceK =
        {
            240.65000000000003, 246.36000000000001, 256.91300000000001, 262.15787499999999, 267.998625, 278, 294.75999999999999, 299.76299999999998,
            305.41725000000002, 309.64999999999998, 305.41725000000002, 299.76299999999998, 294.75999999999999, 278, 267.998625, 262.15787499999999,
            256.91300000000001, 246.36000000000001, 240.65000000000003,
        };
        private const ulong GameRasterHash = 0xec19542203ac4bf1UL;
        private const ulong GameDefinitionHash = 0x3b4f9492f765616aUL;

        private static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "redefinition-r3-key-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        internal static FieldBuildInputs Game(double[] surfaceK)
        {
            return new FieldBuildInputs
            {
                RadiusM = S0TablesWarmUp.HomeRadiusM, SiderealDayS = S0TablesWarmUp.HomeRotationPeriodS, Solid = true, Ocean = true,
                SurfaceKpa = S0TablesWarmUp.HomeSeaLevelKpa, SurfaceK = surfaceK, RasterHash = GameRasterHash,
            };
        }

        // The key of the inputs' product field, without the 255 s calibration (the key needs the uncalibrated field only).
        private static ulong KeyOf(FieldBuildInputs inputs, out ulong definition)
        {
            ScaleSheet sheet = inputs.Sheet();
            StubI1 stub = inputs.Stub(sheet);
            definition = inputs.DefinitionHash();
            return FieldTables.Key(DensityFieldSlice.Build(stub, calibrateCover: false), stub, definition);
        }

        [TestMethod]
        public void TheWarmUpBuildsTheGamesDefinitionHashAndKeyFromTheGamesRecord()
        {
            // the game path: thermal samples with the game's full-precision bits (no 1 mK grid: offsets of a few ppm per hour and latitude),
            // SurfaceTemperatureFill.FromSamples as S0FieldHost, the inputs as its worker, the record written into the tables folder
            ThermalSamples s = S0TablesWarmUp.FromDump();
            for (int i = 0; i < s.Kelvin.Length; i++)
                if (s.Kelvin[i] > 0.0) s.Kelvin[i] += 1e-4 * Math.Sin(0.7 * i + 0.3);
            FieldBuildInputs game = Game(FieldBuildInputs.Values(SurfaceTemperatureFill.FromSamples(s)));
            ulong gameDefinition;
            ulong gameKey = KeyOf(game, out gameDefinition);
            string dir = TempDir();
            try
            {
                game.Save(Path.Combine(dir, FieldBuildInputs.RecordFile));
                string note;
                FieldBuildInputs warm = S0TablesWarmUp.Inputs(dir, null, out note);
                StringAssert.StartsWith(note, "the game's build inputs", note);
                ulong warmDefinition;
                ulong warmKey = KeyOf(warm, out warmDefinition);
                Assert.AreEqual(gameDefinition.ToString("x16"), warmDefinition.ToString("x16"), "the warm-up's definition hash is the game path's");
                Assert.AreEqual(gameKey.ToString("x16"), warmKey.ToString("x16"), "the warm-up's tables key is the game path's");
                CollectionAssert.AreEqual(game.SurfaceK, warm.SurfaceK, "the profile's bits round-trip through the record");

                // EXPECTATION BASELINE (must differ): the census dump's stand-in, the warm-up before R3
                string why;
                FieldBuildInputs standIn = S0TablesWarmUp.Inputs(TempDir(), null, out why);
                StringAssert.StartsWith(why, "STAND-IN", why);
                Assert.AreNotEqual(gameDefinition, standIn.DefinitionHash(), "the dump's 1 mK profile is not the game's");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void TheRecordOfTheGamesK1InputsGivesTheDefinitionHashTheGameLogged()
        {
            FieldBuildInputs game = Game(GameSurfaceK);
            Assert.AreEqual(GameDefinitionHash.ToString("x16"), game.DefinitionHash().ToString("x16"), "the game's logged definition hash");
            string dir = TempDir();
            try
            {
                string path = Path.Combine(dir, FieldBuildInputs.RecordFile);
                game.Save(path);
                string why;
                FieldBuildInputs back = FieldBuildInputs.TryLoad(path, out why);
                Assert.IsNotNull(back, why);
                Assert.AreEqual(GameDefinitionHash.ToString("x16"), back.DefinitionHash().ToString("x16"), "read back");
                // the dump's stand-in differs in the +-50 deg mean by 1/8 mK (P07: 267.99875 vs the game's 267.998625)
                ulong dump = Game(FieldBuildInputs.Values(SurfaceTemperatureFill.FromSamples(S0TablesWarmUp.FromDump()))).DefinitionHash();
                Assert.AreEqual("4f2ef760cbbfbd8e", dump.ToString("x16"), "the warm-up's former definition hash (warm-up.txt of 12-13)");

                // a record whose numbers do not give its stated hash is refused, never used
                File.WriteAllText(path, File.ReadAllText(path).Replace(GameDefinitionHash.ToString("x16"), "0000000000000001"));
                Assert.IsNull(FieldBuildInputs.TryLoad(path, out why), "a wrong stated hash");
                StringAssert.Contains(why, "definition hash");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void TheKeyOfOneInputIsTheSameForTwoSeparateBuilds()
        {
            // the key depends on the inputs only: two builds of the same inputs give one key (the bakes are not hashed); the key trace has
            // no computed type, footprint, billow or map value
            FieldBuildInputs game = Game(GameSurfaceK);
            ulong d1, d2;
            Assert.AreEqual(KeyOf(game, out d1), KeyOf(game, out d2));
            var trace = new System.Collections.Generic.List<string>();
            StubI1 stub = game.Stub(game.Sheet());
            FieldTables.Key(DensityFieldSlice.Build(stub, calibrateCover: false), stub, d1, trace.Add);
            Assert.IsFalse(trace.Exists(l => l.StartsWith(typeof(FootprintField).FullName + ".Mips", StringComparison.Ordinal)), "no baked mips");
            Assert.IsFalse(trace.Exists(l => l.StartsWith(typeof(FieldLightVolume).FullName + ".Log2Ratio ", StringComparison.Ordinal)), "no computed static scalar");
            Assert.IsFalse(trace.Exists(l => l.StartsWith(typeof(FieldLight).FullName + ".TapXi ", StringComparison.Ordinal)), "no per-query static");
            Assert.IsTrue(trace.Exists(l => l.StartsWith(typeof(GenusRecord).FullName + ".BaseM ", StringComparison.Ordinal)), "the stub's records");
            Assert.IsTrue(trace.Exists(l => l.StartsWith(typeof(StubI1).FullName + ".Seed ", StringComparison.Ordinal)), "the stub's constants");
        }

        // GF1 (D-GF-1; DESIGN-CHECK R8 "key-hash unit before GF1 lands"): the tables key of the game's K1 inputs, pinned on atmo/s0 831afb05
        // (before GF1). GF1 keeps StubPlace in the key (the stub is still painted there) and adds no static to the key's namespaces, so the
        // key and with it the cached tables stay as they were.
        // D-GF-11 (gf-pkg-7, 2026-12-19): renewed for TablesVersion 3. The key's only changed inputs are FieldTables.TablesVersion (2 -> 3) and
        // the new DensityFieldSlice.ThresholdCalNearColumns (8000); the computed-state digest is unchanged (FieldTablesDigestTests). Before:
        // 0xd4981ae625719206.
        // GPF-1 (2026-12-20): renewed for the terrain chain's DensityFieldSlice.LiftStepLevel const (64b6e84d); the key hashes every const
        // of the field namespaces, so the tables re-bake once. The part-2 removals leave the key unchanged. Before: 0x43a5bb63a8eced7d.
        // gf-bugs-2 (2026-12-20, D-GF-44): renewed for the V8 march's DensityFieldSlice.NoBodyWidthM const (the march's horizontal overlap
        // cap, no table input; FieldTablesDigestTests unchanged), the tables re-bake once. Before: 0x6715210b1eb93a8c.
        // gf-bugs-4 (2026-12-21): renewed for new consts of the hashed DensityField namespace (the key hashes every const there; the tables
        // re-bake once): BodyNoiseLattice's consts and tables (50b351c8, GPF-2 lattice, not wired, no table input): 0xba8b43082664d768 ->
        // 0x22334db093ce51fc; FieldLightVolume.StoredFrameFrom / FrameRes (01f056c8, D-GF-51, no table input): -> 0x23e4ee0c211d81fd;
        // DensityFieldSlice.FarSoftDownK (f9806cf8, D-GF-58 B: the soft mean's ramp changes FootReadLod above 300 m, which the calibration
        // reads; the re-bake is wanted): -> 0xb9ce3fdccafc9ce9. Before: 0xba8b43082664d768.
        // gf-bugs-4 (2026-12-21, D-GF-63): gf-orbit2 reverted out of the package (git revert -m 1 f9806cf8); FarSoftDownK is gone, so the
        // key is 01f056c8's again: 0xb9ce3fdccafc9ce9 -> 0x23e4ee0c211d81fd (FieldTablesDigestTests unchanged). Before: 0xb9ce3fdccafc9ce9.
        private const ulong KeyBeforeGf1 = 0x23e4ee0c211d81fdUL;

        [TestMethod]
        public void TheTablesKeyIsTheOneBeforeTheFollowWork()
        {
            ulong definition;
            ulong key = KeyOf(Game(GameSurfaceK), out definition);
            Console.WriteLine("tables key of the game's K1 inputs: " + key.ToString("x16") + " (definition " + definition.ToString("x16") + ")");
            Assert.AreEqual(KeyBeforeGf1.ToString("x16"), key.ToString("x16"), "the tables key before GF1");
        }
    }
}
