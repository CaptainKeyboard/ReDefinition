using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.BodyParameters
{
    // S0 package P01: the scale sheet, the reference column A3, the deck level H-geo, the extinction scale and the weather definition part.
    // Expected numbers: DECISIONS D9-WP2 (home body at s_v 3.0) and .local/work/p1/WP2-REST.md 1.2 / 1.3 (A3 table). Those tables were
    // computed on a 100 m reference-height grid (wp2rest.py: first grid point at or past a crossing; tropopause by np.gradient), so a
    // value there carries up to one grid step (100 m reference = 100 / s_v body metres) besides the rounding of its printed digits; the
    // code here finds the crossings exactly inside the piecewise-linear column.
    [TestClass]
    public class ScaleSheetAndColumnTests
    {
        // The home body's facts from the G0 census dump (tests/data/census/dumps/full-facts-Kerbin.json): radius, sidereal day, ocean,
        // sea-level pressure.
        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        // The game's daily-mean sea-level temperature per latitude, -90..90 every 10 degrees (mean of the dump's 8 hours at 0 m, as
        // WP2-REST rule 1 and its checker).
        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private static readonly SurfaceTemperatureProfile HomeSurface = new SurfaceTemperatureProfile(HomeSurfaceK);

        private static ScaleSheet Home(VerticalScaleVariant variant, double stc = 1.0)
        {
            return ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, variant, stc);
        }

        private static BodyColumn Column(double latitudeDeg, ScaleSheet sheet)
        {
            return new BodyColumn(HomeSurface.ColumnAt(latitudeDeg), sheet);
        }

        // |actual - stated| within half the stated value's last digit plus one source grid step on the body.
        private static void AssertStated(double statedM, double halfDigitM, double sv, double actualM, string what)
        {
            double tolerance = halfDigitM + 100.0 / sv + 1e-6;
            Assert.IsTrue(Math.Abs(actualM - statedM) <= tolerance,
                what + ": " + actualM.ToString("0.0") + " m, stated " + statedM + " m (tolerance " + tolerance.ToString("0.0") + " m)");
        }

        [TestMethod]
        public void TheHomeBodySheetHasTheFrozenFactors()
        {
            ScaleSheet h = Home(VerticalScaleVariant.WidthHorizontalSv30);
            Assert.AreEqual(DynamicsReference.Earth, h.Reference);
            Assert.AreEqual(10.6, h.Sh, 0.05, "D9-FREEZE-1: s_h 10.6 (6371.0 km / 600 km = 10.62, P1-v3 2.1).");
            Assert.AreEqual(3.0, h.Sv);
            Assert.AreEqual(WidthRule.Horizontal, h.Width);
            Assert.AreEqual(3.9984, h.St, 0.0005, "WP2-REST 3: s_t sidereal 3.9984.");
            Assert.AreEqual(1.0, h.Stc, "D9-WP2: s_tc stays 1.");
            Assert.AreEqual("", h.Clamped);

            ScaleSheet v = Home(VerticalScaleVariant.WidthVerticalSv35);
            Assert.AreEqual(3.5, v.Sv);
            Assert.AreEqual(WidthRule.Vertical, v.Width);
            Assert.AreEqual(h.Sh, v.Sh);
            Assert.AreEqual(h.St, v.St);
        }

        // D9-WP2: 0 C 1.87 km (equator) / 1.37 km (30 deg) / ground (50 deg); -38 C 3.6 / 3.4 / 2.3 km; anvil top 5.7 / 4.4 / 3.4 km at s_v 3.0.
        [TestMethod]
        public void TheHomeBodyLevelsEqualD9Wp2AtSv30()
        {
            ScaleSheet s = Home(VerticalScaleVariant.WidthHorizontalSv30);
            BodyColumn eq = Column(0, s), mid = Column(30, s), high = Column(50, s);

            AssertStated(1870, 5, s.Sv, eq.FreezingLevelM, "0 C equator");
            AssertStated(1370, 5, s.Sv, mid.FreezingLevelM, "0 C 30 deg");
            Assert.AreEqual(0.0, high.FreezingLevelM, "0 C at the ground at 50 deg (game surface below 0 C).");
            Assert.IsTrue(high.Reference.SurfaceTemperatureK < ReferenceColumn.FreezingK);

            AssertStated(3600, 50, s.Sv, eq.HomogeneousFreezingLevelM, "-38 C equator");
            AssertStated(3400, 50, s.Sv, mid.HomogeneousFreezingLevelM, "-38 C 30 deg");
            AssertStated(2300, 50, s.Sv, high.HomogeneousFreezingLevelM, "-38 C 50 deg");

            AssertStated(5700, 50, s.Sv, eq.AnvilTopM, "anvil top equator");
            AssertStated(4400, 50, s.Sv, mid.AnvilTopM, "anvil top 30 deg");
            AssertStated(3400, 50, s.Sv, high.AnvilTopM, "anvil top 50 deg");
        }

        // WP2-REST 1.3, s_v 3.5 columns (printed to the metre, computed on the 100 m reference grid).
        [TestMethod]
        public void TheHomeBodyLevelsEqualWp2RestAtSv35()
        {
            ScaleSheet s = Home(VerticalScaleVariant.WidthVerticalSv35);
            BodyColumn eq = Column(0, s), mid = Column(30, s), high = Column(50, s);
            AssertStated(1600, 0.5, s.Sv, eq.FreezingLevelM, "0 C equator");
            AssertStated(1171, 0.5, s.Sv, mid.FreezingLevelM, "0 C 30 deg");
            Assert.AreEqual(0.0, high.FreezingLevelM);
            AssertStated(3086, 0.5, s.Sv, eq.HomogeneousFreezingLevelM, "-38 C equator");
            AssertStated(2886, 0.5, s.Sv, mid.HomogeneousFreezingLevelM, "-38 C 30 deg");
            AssertStated(2000, 0.5, s.Sv, high.HomogeneousFreezingLevelM, "-38 C 50 deg");
            AssertStated(4857, 0.5, s.Sv, eq.AnvilTopM, "tropopause equator");
            AssertStated(3743, 0.5, s.Sv, mid.AnvilTopM, "tropopause 30 deg");
            AssertStated(2886, 0.5, s.Sv, high.AnvilTopM, "tropopause 50 deg");
        }

        // WP2-REST 1.2, A3 column: reference heights (m) of 0 / -10 / -20 / -38 C and the tropopause for 0..90 degrees (0 = ground).
        [TestMethod]
        public void TheReferenceColumnMatchesTheWp2RestTableAtEveryLatitude()
        {
            double[,] table =
            {
                { 5600, 7000, 8400, 10800, 17000 },
                { 5200, 6600, 8100, 10600, 17000 },
                { 4600, 6100, 7600, 10300, 17000 },
                { 4100, 5800, 7300, 10100, 13100 },
                { 1200, 3400, 5100, 8000, 10100 },
                { 0, 1900, 4100, 7000, 10100 },
                { 0, 0, 3500, 6400, 9100 },
                { 0, 0, 2800, 5900, 9000 },
                { 0, 0, 0, 5200, 9000 },
                { 0, 0, 0, 4700, 8100 },
            };
            double[] levels = { ReferenceColumn.FreezingK, ReferenceColumn.MinusTenK, ReferenceColumn.MinusTwentyK, ReferenceColumn.HomogeneousFreezingK };
            for (int row = 0; row < 10; row++)
            {
                ReferenceColumn c = HomeSurface.ColumnAt(10 * row);
                for (int k = 0; k < 4; k++)
                {
                    double z = c.LevelM(levels[k]);
                    if (table[row, k] == 0)
                        Assert.AreEqual(0.0, z, "lat " + 10 * row + " level " + k + " at the ground");
                    else
                        AssertStated(table[row, k], 0, 1.0, z, "lat " + 10 * row + " level " + k);
                }
                AssertStated(table[row, 4], 0, 1.0, c.TropopauseM, "lat " + 10 * row + " tropopause");
            }
        }

        [TestMethod]
        public void TheAfglMembersCarryTheirPublishedSurfaceAndTropopause()
        {
            // Published surface values (checker of WP2-REST, item 1) and the WMO tropopause on the 1 km table (17 / 13 / 10 / 10 / 9 km).
            Assert.AreEqual(299.7, AfglColumns.Tropical.SurfaceTemperatureK);
            Assert.AreEqual(294.2, AfglColumns.MidLatitudeSummer.SurfaceTemperatureK);
            Assert.AreEqual(272.2, AfglColumns.MidLatitudeWinter.SurfaceTemperatureK);
            Assert.AreEqual(287.2, AfglColumns.SubarcticSummer.SurfaceTemperatureK);
            Assert.AreEqual(257.2, AfglColumns.SubarcticWinter.SurfaceTemperatureK);
            Assert.AreEqual(17000, AfglColumns.Tropical.TropopauseM);
            Assert.AreEqual(13000, AfglColumns.MidLatitudeSummer.TropopauseM);
            Assert.AreEqual(10000, AfglColumns.MidLatitudeWinter.TropopauseM);
            Assert.AreEqual(10000, AfglColumns.SubarcticSummer.TropopauseM);
            Assert.AreEqual(9000, AfglColumns.SubarcticWinter.TropopauseM);
            for (int i = 1; i < AfglColumns.FamilyByWarmth.Count; i++)
                Assert.IsTrue(AfglColumns.FamilyByWarmth[i].SurfaceTemperatureK > AfglColumns.FamilyByWarmth[i - 1].SurfaceTemperatureK);
            Assert.AreEqual(1013.0, ReferenceColumn.ForSurfaceTemperature(299.7).PressureHpa(0), 1e-9);
        }

        [TestMethod]
        public void TheColumnMeetsTheGameSurfaceAndTapersToTheMember()
        {
            foreach (double ts in HomeSurfaceK)
                Assert.AreEqual(ts, ReferenceColumn.ForSurfaceTemperature(ts).TemperatureK(0), 1e-9, "A3: the column starts at the game's Ts.");
            // Outside the family: the offset is gone at the member's tropopause and above it.
            ReferenceColumn hot = ReferenceColumn.ForSurfaceTemperature(309.65);
            Assert.IsTrue(hot.Extrapolated);
            Assert.AreEqual(AfglColumns.Tropical.TemperatureK(17000), hot.TemperatureK(17000), 1e-9);
            Assert.AreEqual(AfglColumns.Tropical.TemperatureK(20000), hot.TemperatureK(20000), 1e-9);
            // Inside: a blend of the bracketing members.
            ReferenceColumn blend = ReferenceColumn.ForSurfaceTemperature(294.76);
            Assert.IsFalse(blend.Extrapolated);
            Assert.AreEqual("0.90 afglms + 0.10 afglt", blend.Description);
        }

        // Edge: the pole (coldest, extrapolated below the subarctic winter member with its surface inversion).
        [TestMethod]
        public void ThePoleHasEveryWaterLevelButHomogeneousFreezingAtTheGround()
        {
            ScaleSheet s = Home(VerticalScaleVariant.WidthHorizontalSv30);
            BodyColumn pole = Column(90, s);
            Assert.AreEqual(0.0, pole.FreezingLevelM);
            Assert.AreEqual(0.0, pole.LevelM(ReferenceColumn.MinusTenK));
            Assert.AreEqual(0.0, pole.LevelM(ReferenceColumn.MinusTwentyK));
            AssertStated(1567, 0.5, s.Sv, pole.HomogeneousFreezingLevelM, "-38 C pole (WP2-REST 1.3)");
            AssertStated(2700, 0.5, s.Sv, pole.AnvilTopM, "tropopause pole (WP2-REST 1.3)");
            Assert.AreEqual(Column(-90, s).HomogeneousFreezingLevelM, pole.HomogeneousFreezingLevelM, "symmetric game air");
            Assert.AreEqual(CloudPhase.Mixed, pole.PhaseAt(0));
            Assert.AreEqual(CloudPhase.Ice, pole.PhaseAt(pole.HomogeneousFreezingLevelM + 10));
        }

        // Edge: ground above the freezing level (terrain via h_eff x s_v): the level lies at the ground, the ground is below 0 C.
        [TestMethod]
        public void GroundAboveTheFreezingLevelPutsTheLevelAtTheGround()
        {
            ScaleSheet s = Home(VerticalScaleVariant.WidthHorizontalSv30);
            BodyColumn eq = Column(0, s);
            double freezing = eq.FreezingLevelM;

            double high = 2500.0;
            Assert.IsTrue(high > freezing);
            Assert.AreEqual(high, eq.LevelM(ReferenceColumn.FreezingK, high));
            Assert.IsTrue(eq.GroundTemperatureK(high) < ReferenceColumn.FreezingK);
            Assert.AreEqual(eq.Reference.TemperatureK(high * s.Sv), eq.GroundTemperatureK(high), 1e-12, "h_eff x s_v");

            double low = 1000.0;
            Assert.AreEqual(freezing, eq.LevelM(ReferenceColumn.FreezingK, low));
            Assert.IsTrue(eq.GroundTemperatureK(low) > ReferenceColumn.FreezingK);
            Assert.AreEqual(CloudPhase.Liquid, eq.PhaseAt(freezing - 1));
            Assert.AreEqual(CloudPhase.Mixed, eq.PhaseAt(freezing + 1));
        }

        // Fix round 1 (P01-CHECK F1): the pole column has a surface inversion (extrapolated from the subarctic-winter member: 240.65 K at
        // 0 m, 244.39 K at 1 km reference). Ground at h_eff 333 m body (999 m reference) is warmer than -30 C, so the level is the first
        // crossing above the ground, not the ground. Expected 637 m: the checker's chk_inversion.py (.local/work/s0/check-p01).
        [TestMethod]
        public void InAnInversionTheLevelIsSearchedUpwardFromTheGround()
        {
            ScaleSheet s = Home(VerticalScaleVariant.WidthHorizontalSv30);
            BodyColumn pole = Column(90, s);
            double minusThirty = 243.15;
            Assert.IsTrue(pole.GroundTemperatureK(333) > minusThirty);
            Assert.AreEqual(637.0, pole.LevelM(minusThirty, 333), 1.0, "first crossing above the ground");
            Assert.AreEqual(0.0, pole.LevelM(minusThirty), "the sea-level ground is colder than -30 C");
            // A level warmer than the ground: at the ground (checker's second row, -25 C).
            Assert.AreEqual(333.0, pole.LevelM(248.15, 333));
            // Ground above the tropopause and warmer than the level: none.
            Assert.IsTrue(double.IsNaN(pole.LevelM(200.0, 3000)));
        }

        // Exact values pinned at +-1 m (P01-CHECK 1: independent 1 m grid recompute, chk_p01-output.txt), so a regression of tens of
        // metres inside the source-grid tolerance above fails.
        [TestMethod]
        public void TheExactHomeBodyLevelsArePinned()
        {
            double[] lats = { 0, 30, 50 };
            double[,] sv30 = { { 1858, 3598, 5667 }, { 1357, 3350, 4333 }, { 0, 2314, 3333 } };
            double[,] sv35 = { { 1592, 3084, 4857 }, { 1163, 2871, 3714 }, { 0, 1983, 2857 } };
            foreach (var pair in new[] { Tuple.Create(VerticalScaleVariant.WidthHorizontalSv30, sv30), Tuple.Create(VerticalScaleVariant.WidthVerticalSv35, sv35) })
            {
                ScaleSheet s = Home(pair.Item1);
                for (int i = 0; i < lats.Length; i++)
                {
                    BodyColumn c = Column(lats[i], s);
                    string at = "s_v " + s.Sv + " lat " + lats[i];
                    Assert.AreEqual(pair.Item2[i, 0], c.FreezingLevelM, 1.0, at + " 0 C");
                    Assert.AreEqual(pair.Item2[i, 1], c.HomogeneousFreezingLevelM, 1.0, at + " -38 C");
                    Assert.AreEqual(pair.Item2[i, 2], c.AnvilTopM, 1.0, at + " anvil top");
                }
            }
        }

        [TestMethod]
        public void SwitchingSvScalesEveryHeightAndChangesTheHash()
        {
            ScaleSheet a = Home(VerticalScaleVariant.WidthHorizontalSv30), b = Home(VerticalScaleVariant.WidthVerticalSv35);
            foreach (double lat in new[] { 0.0, 30.0, 50.0, 90.0 })
            {
                BodyColumn ca = Column(lat, a), cb = Column(lat, b);
                Assert.AreEqual(ca.HomogeneousFreezingLevelM * 3.0 / 3.5, cb.HomogeneousFreezingLevelM, 1e-9);
                Assert.AreEqual(ca.AnvilTopM * 3.0 / 3.5, cb.AnvilTopM, 1e-9);
            }
            ulong ha = WeatherDefinitionPart.Compute(a, HomeSurface, 0UL);
            ulong hb = WeatherDefinitionPart.Compute(b, HomeSurface, 0UL);
            Assert.AreNotEqual(ha, hb, "s_v enters the weather definition.");
            Assert.AreEqual(ha, WeatherDefinitionPart.Compute(Home(VerticalScaleVariant.WidthHorizontalSv30), new SurfaceTemperatureProfile(HomeSurfaceK), 0UL),
                "Same inputs, same hash.");
            // s_v alone (same width rule) changes it too.
            var svOnly = new ScaleSheet(a.Sh, 3.5, a.St, a.Stc, a.Width, a.Reference);
            Assert.AreNotEqual(ha, WeatherDefinitionPart.Compute(svOnly, HomeSurface, 0UL));
        }

        [TestMethod]
        public void TheHashFollowsEveryWeatherInputItOwns()
        {
            ScaleSheet a = Home(VerticalScaleVariant.WidthHorizontalSv30);
            ulong h = WeatherDefinitionPart.Compute(a, HomeSurface, 0UL);
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(Home(VerticalScaleVariant.WidthHorizontalSv30, 2.0), HomeSurface, 0UL), "s_tc");
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(new ScaleSheet(a.Sh, a.Sv, a.St, a.Stc, WidthRule.Vertical, a.Reference), HomeSurface, 0UL), "width rule");
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(new ScaleSheet(a.Sh * 1.01, a.Sv, a.St, a.Stc, a.Width, a.Reference), HomeSurface, 0UL), "s_h");
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(new ScaleSheet(a.Sh, a.Sv, a.St * 1.01, a.Stc, a.Width, a.Reference), HomeSurface, 0UL), "s_t");
            double[] warmer = (double[])HomeSurfaceK.Clone();
            warmer[9] += 0.01;
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(a, new SurfaceTemperatureProfile(warmer), 0UL), "surface temperature");
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(a, HomeSurface, 1UL), "terrain raster");
            Assert.AreNotEqual(h, WeatherDefinitionPart.Compute(new ScaleSheet(a.Sh, a.Sv, a.St, a.Stc, a.Width, DynamicsReference.Mars), HomeSurface, 0UL), "dynamics reference");
        }

        [TestMethod]
        public void TheDeckLevelIsHGeo()
        {
            // WP2-REST 2: Sc top marine 1000 m -> 333 m (s_v 3.0) / 286 m (3.5); Ci 10000 m -> 3333 / 2857 m.
            ScaleSheet a = Home(VerticalScaleVariant.WidthHorizontalSv30), b = Home(VerticalScaleVariant.WidthVerticalSv35);
            Assert.AreEqual(333.3, a.BodyHeightM(1000), 0.05);
            Assert.AreEqual(285.7, b.BodyHeightM(1000), 0.05);
            Assert.AreEqual(3333.3, a.BodyHeightM(10000), 0.05);
            Assert.AreEqual(2857.1, b.BodyHeightM(10000), 0.05);
            Assert.AreEqual(1000.0, a.ReferenceHeightM(a.BodyHeightM(1000)), 1e-9);
            Assert.AreEqual("H-geo", ScaleSheet.DeckRule);
        }

        [TestMethod]
        public void OnlyCloudMaterialExtinctionIsScaled()
        {
            foreach (VerticalScaleVariant v in new[] { VerticalScaleVariant.WidthHorizontalSv30, VerticalScaleVariant.WidthVerticalSv35 })
            {
                ScaleSheet s = Home(v);
                Assert.AreEqual(0.05 * s.Sv, s.ExtinctionPerM(0.05, ExtinctionMedium.CloudMaterial), 1e-15, "E-a: sigma_ref x s_v");
                Assert.AreEqual(0.05, s.ExtinctionPerM(0.05, ExtinctionMedium.Fog), "C9: fog unscaled");
                Assert.AreEqual(0.05, s.ExtinctionPerM(0.05, ExtinctionMedium.Rain), "C9: rain unscaled");
                Assert.AreEqual(0.05, s.ExtinctionPerM(0.05, ExtinctionMedium.Snow), "C9: snow unscaled");
            }
        }

        [TestMethod]
        public void LengthsAndTimesFollowTheirFactors()
        {
            ScaleSheet h = Home(VerticalScaleVariant.WidthHorizontalSv30), v = Home(VerticalScaleVariant.WidthVerticalSv35);
            Assert.AreEqual(1000.0 / h.Sh, h.SingleCellWidthM(1000), 1e-12, "W-h: single cumulus width by s_h");
            Assert.AreEqual(1000.0 / 3.5, v.SingleCellWidthM(1000), 1e-12, "W-v: single cumulus width by s_v");
            Assert.AreEqual(30000.0 / h.Sh, v.OrganisedLengthM(30000), 1e-9, "C10: organised spacing by s_h under both rules");
            Assert.AreEqual(1000.0 / 3.0, h.SingleCellHeightM(1000), 1e-12);
            Assert.AreEqual(86400.0 / h.St, h.SystemTimeS(86400), 1e-9);
            Assert.AreEqual(1800.0, h.CellTimeS(1800), "s_tc 1: a cell grows in real time");
            Assert.AreEqual(10.0 * h.St / h.Sh, h.SystemSpeedMs(10), 1e-12);
        }

        [TestMethod]
        public void OutOfRangeFactorsAreClampedAndNamed()
        {
            ScaleSheet s = Home(VerticalScaleVariant.WidthHorizontalSv30, 10.0);
            Assert.AreEqual(s.St, s.Stc, "s_tc legal range [1, s_t]");
            Assert.AreEqual("s_tc", s.Clamped);
            var slow = new ScaleSheet(10, 3, 0.9, 1, WidthRule.Horizontal, DynamicsReference.Earth);
            Assert.AreEqual(1.0, slow.Stc);
            Assert.AreEqual("", slow.Clamped);
            var tall = new ScaleSheet(2, 3, 1, 1, WidthRule.Horizontal, DynamicsReference.Earth);
            Assert.AreEqual(2.0, tall.Sv, "s_v legal range [1, s_h]");
            Assert.AreEqual("s_v", tall.Clamped);
        }

        [TestMethod]
        public void TheDynamicsReferenceFollowsTheBodysFacts()
        {
            Assert.AreEqual(DynamicsReference.Earth, DynamicsReferences.For(true, true, 101.3));
            Assert.AreEqual(DynamicsReference.Mars, DynamicsReferences.For(true, false, 6.8));
            Assert.AreEqual(DynamicsReference.Jupiter, DynamicsReferences.For(false, false, 1000));
            Assert.AreEqual(DynamicsReference.Earth, DynamicsReferences.For(true, false, 506.6), "a dense dry body keeps Earth dynamics (Eve: P1-v3 2.8)");
        }

        [TestMethod]
        public void TheSurfaceProfileInterpolatesByLatitude()
        {
            Assert.AreEqual(309.65, HomeSurface.At(0), 1e-12);
            Assert.AreEqual(240.65, HomeSurface.At(90), 1e-9);
            Assert.AreEqual(240.65, HomeSurface.At(-95), 1e-9);
            Assert.AreEqual(0.5 * (294.76 + 278.0), HomeSurface.At(35), 1e-9);
            Assert.AreEqual(10.0, HomeSurface.LatitudeStepDeg, 1e-12);
        }
    }
}
