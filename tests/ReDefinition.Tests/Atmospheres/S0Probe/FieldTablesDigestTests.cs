using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P20 R4 (FIELD-I1-R3-CHECK C1): THE TABLES' COMPUTED STATE IS PINNED TO TablesVersion. Since R3 the tables key hashes the field's inputs
    // only (FieldTables.Key); a changed COMPUTATION of what the calibration reads (the FieldType parameters, the footprint and billow bakes,
    // the weather map's bytes, the calibration's march rule, the static readonly scalars of the key's classes) would reuse stale tables
    // silently. This test pins the digest of that computed state (FieldTables.ComputedDigest, in this test runtime) for the game's k1 inputs
    // beside TablesVersion: a changed digest without a TablesVersion bump fails, and a bump without a renewed pin fails as well. To renew:
    // bump FieldTables.TablesVersion, set PinnedVersion to it and PinnedDigest to the digest this test prints.
    [TestClass]
    public class FieldTablesDigestTests
    {
        // 2026-12-19 gf-pkg-7: version 3 (the calibration's method changed; the computed state's digest is the same)
        private const int PinnedVersion = 3;
        // 2026-12-21 gf-bugs-4: renewed without a version bump, no computed value changed. The digest moved at 50b351c8 (gf-bugs-3 merge)
        // only by the NAME of the new class DensityField.BodyNoiseLattice (no static readonly scalar; with it left out of the key classes
        // 50b351c8 gives 0x5e1f4864d25bed71 again), and ComputedDigest now tags a class only before its first hashed scalar, so a class
        // without one no longer moves it. Before: 0x5e1f4864d25bed71 (pinned 2026-12-13 on the R4 worktree, net48 test runtime), then
        // 0xb9d2c96156180904 (50b351c8 .. f9806cf8, red).
        private const ulong PinnedDigest = 0xac9866f209c108d8UL;

        [TestMethod]
        public void TheComputedTablesStateIsPinnedToTablesVersion()
        {
            FieldBuildInputs inputs = S0TablesKeyTests.Game(S0TablesKeyTests.GameSurfaceK);
            StubI1 stub = inputs.Stub(inputs.Sheet());
            DensityFieldSlice f = DensityFieldSlice.Build(stub, calibrateCover: false);
            ulong digest = FieldTables.ComputedDigest(f, stub);
            Console.WriteLine("TablesVersion " + FieldTables.TablesVersion + ", computed-state digest 0x" + digest.ToString("x16"));

            // the digest is a function of the inputs: a second build gives the same bits
            DensityFieldSlice g = DensityFieldSlice.Build(stub, calibrateCover: false);
            Assert.AreEqual(digest.ToString("x16"), FieldTables.ComputedDigest(g, stub).ToString("x16"), "two builds of one input");

            // EXPECTATION BASELINE (must differ): one computed value changed each - a type parameter, a footprint mip half, a map byte
            float topLo = g.Types[1].TopLo;
            g.Types[1].TopLo = topLo + 1e-3f;
            Assert.AreNotEqual(digest, FieldTables.ComputedDigest(g, stub), "a changed type parameter");
            g.Types[1].TopLo = topLo;
            g.Foot.Mips[0][7] ^= 1;
            Assert.AreNotEqual(digest, FieldTables.ComputedDigest(g, stub), "a changed footprint bake");
            g.Foot.Mips[0][7] ^= 1;
            g.Map.Rgba[11] ^= 1;
            Assert.AreNotEqual(digest, FieldTables.ComputedDigest(g, stub), "a changed map byte");
            g.Map.Rgba[11] ^= 1;
            Assert.AreEqual(digest, FieldTables.ComputedDigest(g, stub), "restored");

            // THE PIN
            if (FieldTables.TablesVersion == PinnedVersion)
                Assert.AreEqual(PinnedDigest.ToString("x16"), digest.ToString("x16"),
                    "the tables' computed state changed without a TablesVersion bump: bump FieldTables.TablesVersion, then renew PinnedVersion / PinnedDigest");
            else
                Assert.Fail("TablesVersion is " + FieldTables.TablesVersion + " but the pin is for " + PinnedVersion + ": renew PinnedVersion and PinnedDigest (0x"
                            + digest.ToString("x16") + ")");
        }
    }
}
