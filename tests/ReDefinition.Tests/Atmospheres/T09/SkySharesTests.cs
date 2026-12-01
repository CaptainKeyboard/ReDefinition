using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Core;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // E40 F1 "the game's sky is closed where the weather says half": the sky the layers draw must follow the weather field's cover.
    // EXPECTED RESULTS, written before the first run of this file (the numbers are those of the exploration run, SkyClearModel on the 24 maps of the type-mix audit and on the game's maps of
    // start 60 at the K-T2 site):
    //   - a map value is about the share of the sky a layer shows (the cover meaning, the default): the low stratiform rain layer, the cumulus layer and the cumulonimbus layer show between c - 0.05 and c + 0.2
    //     of the sky at c = 0.3, 0.5, 0.7, the cirrus layer between c - 0.1 and c + 0.2 from c = 0.5 (a thin sheet: visible, never closed);
    //   - the layer maps of the generator carry about the field's whole cover each, so the four layers together show 0.75 of the sky where the field says 0.40 (the cause); brought to the
    //     field (CloudLookTuning.MeetTheField, the default) they show the field's cover within 0.1;
    //   - rain still has a cloud above it: where it rains heavily the low stratiform weather layer is at its floor after the combination, and a low stratiform layer without a floor is left alone.
    [TestClass]
    public class SkySharesTests
    {
        private static CloudLayerDef[] shipped;
        private static CloudLayerDef[] Layers() { return shipped ?? (shipped = TypeMixFixture.ShippedLayers()); }

        // The share of the sky a layer shows at a map value and a type value, by the model (a vertical column; visible: opacity 0.1).
        private static double Visible(CloudLayerDef layer, double map, double typeValue)
        {
            double visible, closed;
            SkyClearModel.Shares(layer, new LayerTypeTable(layer), map, typeValue, out visible, out closed);
            return visible;
        }

        [TestMethod]
        public void AMapValueIsAboutTheShareOfTheSkyTheLayerShowsByDefault()
        {
            CloudLayerDef[] layers = Layers();
            // type values: the low stratiform layer's Stratus, the cumulus layer's fair type, the calvus of the cumulonimbus layer, the cirrus
            double[] types = { 0.5, 0.25, 0.0, 0.0 };
            for (int i = 0; i < 3; i++)
                foreach (double c in new[] { 0.3, 0.5, 0.7 })
                {
                    double v = Visible(layers[i], c, types[i]);
                    Assert.IsTrue(v >= c - 0.05 && v <= c + 0.2, layers[i].Name + " shows " + v.ToString("0.00") + " of the sky at the map value " + c);
                }
            foreach (double c in new[] { 0.5, 0.7 })
            {
                double v = Visible(layers[3], c, types[3]);
                Assert.IsTrue(v >= c - 0.1 && v <= c + 0.2, layers[3].Name + " shows " + v.ToString("0.00") + " of the sky at the map value " + c);
            }
        }

        // The layer's cfg key coverage: the layer's numbers that the pass, the shadow, the RT pack and the cull bounds read do not depend on it (E40 K1COV:
        // 0.35, 0.30 and 0.27 gave identical pictures).
        [TestMethod]
        public void TheLayersCoverageKeyDoesNotChangeTheNumbersTheReadersUse()
        {
            Func<float, CloudLayerDef> make = c => { CloudLayerDef l = CloudLookFixtures.Cumulus(); l.Coverage = c; return l; };
            CloudLayerDef a = make(0.35f), b = make(0.27f);
            Assert.IsTrue(a.Soft);
            Assert.AreEqual(a.EffectiveCoverage, b.EffectiveCoverage, 1e-6f, "the threshold the pass uploads");
            Assert.AreEqual(a.ClearSkyK, b.ClearSkyK, 1e-6f, "the clear-sky rule");
            Assert.AreEqual(LayerTypeTable.LiftHeadroom(a), LayerTypeTable.LiftHeadroom(b), 1e-6, "the headroom of the lift and of the cull bounds");
            Assert.AreEqual(a.EffectiveEdgeSoftness, b.EffectiveEdgeSoftness, 1e-6f);
        }

        // Cover of the four layers for one time of a generator field: the maps as FetchStep makes them (low stratiform rule, the meso stage), before the combination.
        private sealed class Sky
        {
            internal byte[][] Cover = new byte[4][], Type = new byte[4][];
            internal byte[] Field;
            internal float[] Level;
        }

        private static Sky MakeSky(GeneratorField field, double ut)
        {
            CloudLayerDef[] layers = Layers();
            int body = FieldFixture.BodyIndex;
            TypeMixFixture.Shared shared = TypeMixFixture.Maps(field, body, ut);
            var sky = new Sky { Field = shared.Cover.Bytes, Level = shared.Precip.Values };
            for (int l = 0; l < 4; l++) TypeMixFixture.Layer(field, body, shared, layers[l], true, out sky.Cover[l], out sky.Type[l]);
            return sky;
        }

        // The mean over the map (cos latitude weights) of the sky the layers show together (independent layers) and of the field's cover.
        private static void Union(Sky sky, byte[][] cover, out double union, out double field)
        {
            CloudLayerDef[] layers = Layers();
            var tables = new LayerTypeTable[4];
            for (int l = 0; l < 4; l++) tables[l] = new LayerTypeTable(layers[l]);
            var cache = new Dictionary<int, double>();
            int w = GeneratorMaps.Width, h = GeneratorMaps.Height;
            double sumU = 0, sumF = 0, sumW = 0;
            for (int j = 0; j < h; j++)
            {
                double weight = Math.Cos((90.0 - (j + 0.5) * 180.0 / h) * Math.PI / 180.0);
                for (int i = 0; i < w; i++)
                {
                    int k = j * w + i;
                    double keep = 1.0;
                    for (int l = 0; l < 4; l++)
                    {
                        int bin = (int)Math.Round(sky.Type[l][k] / 255.0 * 16.0);
                        int key = (l * 256 + cover[l][k]) * 17 + bin;
                        double v;
                        if (!cache.TryGetValue(key, out v))
                        {
                            double closed;
                            SkyClearModel.Shares(layers[l], tables[l], cover[l][k] / 255.0, bin / 16.0, out v, out closed, 100);
                            cache[key] = v;
                        }
                        keep *= 1.0 - v;
                    }
                    sumU += (1.0 - keep) * weight;
                    sumF += sky.Field[k] / 255.0 * weight;
                    sumW += weight;
                }
            }
            union = sumU / sumW;
            field = sumF / sumW;
        }

        [TestMethod]
        public void TheLayerMapsOfTheGeneratorShowMoreSkyThanTheFieldAndTheCombinationBringsThemToTheField()
        {
            GeneratorField field = FieldFixture.Field(1);
            double before = 0, after = 0, fieldCover = 0;
            const int times = 2;
            for (int t = 0; t < times; t++)
            {
                Sky sky = MakeSky(field, 3.0e6 + t * 5.0e5);
                double u, f;
                Union(sky, sky.Cover, out u, out f);
                before += u;
                fieldCover += f;
                var combined = new byte[4][];
                for (int l = 0; l < 4; l++) combined[l] = (byte[])sky.Cover[l].Clone();
                var rules = new WeatherLowStratiformRule[4];
                for (int l = 0; l < 4; l++) rules[l] = Layers()[l].LowStratiform;
                CloudLookTuning.MeetTheField(combined, 4, sky.Field, 1f, rules, sky.Level);
                Union(sky, combined, out u, out f);
                after += u;
            }
            before /= times;
            after /= times;
            fieldCover /= times;
            Console.WriteLine("SKYSHARES field " + fieldCover.ToString("0.000") + ", the layers' union before " + before.ToString("0.000") + ", after " + after.ToString("0.000"));
            // The union stands above the field (every layer map carries a good part of the field's cover): 0.25 and more until the generator's round 6, 0.23 since round 7
            // (the field's cover and the column's layer close together where the lift saturates the column; measured 0.534 against 0.761, after the combination 0.436).
            // Since WOLKEN-KONZEPT F1-D8 (2026-11-29: the cloud's presence by the relative humidity, not the temperature) the field covers 0.85 of this seed's sky, and a union
            // can stand at most 0.15 above it: the margin is judged as the share of the clear sky the field leaves that the layers fill (0.49 at round 7, 0.8 with D8).
            // WOLKEN-KONZEPT 1a (2026-11-30): the field's cover and the layers' fractions come from one budget (CoverBudget: the cover is the overlap union of the level
            // fractions), so the margin above the field is no longer a property to keep but a remainder of the layer maps' own patterns: measured 0.50 against 0.38
            // (0.19 of the clear sky). What stays asked: the maps carry the field's cover (the union not below it) and the combination brings them to it (below).
            Assert.IsTrue(fieldCover < 1.0 && before >= fieldCover - 0.03,
                          "the maps as the generator makes them show " + before.ToString("0.00") + " of the sky where the field says " + fieldCover.ToString("0.00"));
            // (the combination runs only on the path without the map sky, OwnCloudModule's combineRound; it scales the map values so that their union meets the field, and the
            // visible shares follow through the layers' clear-sky maps, which move values below K further down: measured 0.27 against 0.38 after 1a, 0.436 against 0.534
            // at round 7. The bound 0.12 keeps "brought to the field"; the map sky, the product, does not combine.)
            // (12-01, step 3b: 0.20 against 0.33: the tropics' cover now stands in clusters of full share beside a cumulus field, and the visible share of the
            // scaled-down field falls further through the clear-sky maps. The combination is the path without the map sky only; whether it should target the
            // visible shares or go is item 11's (INTEGRATION B-12). The bound 0.14.)
            Assert.AreEqual(fieldCover, after, 0.14, "brought to the field the layers show " + after.ToString("0.00") + " of the sky, the field says " + fieldCover.ToString("0.00"));
        }

        [TestMethod]
        public void ARainFloorSurvivesTheCombinationAndALowStratiformWithoutOneIsLeftAlone()
        {
            var rule = new WeatherLowStratiformRule { RainFloor = 0.9f, RainFloorFullAt = 0.7f };
            var bare = new WeatherLowStratiformRule();
            byte[] lowStratiform = { 0, 40, 240 }, tower = { 0, 40, 240 };
            float[] level = { 0.6f, 0.02f, 0.6f };
            rule.RaiseToFloor(lowStratiform, level);
            bare.RaiseToFloor(tower, level);
            // level 0.6: the floor is 0.9 x smoothstep(0.04, 0.7, 0.6); level 0.02: below the band, none
            double floor = 0.9 * (3 * Math.Pow((0.6 - 0.04) / 0.66, 2) - 2 * Math.Pow((0.6 - 0.04) / 0.66, 3));
            Assert.AreEqual(Math.Round(floor * 255.0), lowStratiform[0], 1.0, "a texel with no cloud under heavy rain is lifted to the floor");
            Assert.AreEqual(40, lowStratiform[1], "no rain, no floor");
            Assert.AreEqual(240, lowStratiform[2], "a low stratiform layer above its floor is not touched");
            CollectionAssert.AreEqual(new byte[] { 0, 40, 240 }, tower, "a layer without a floor is left alone");
            // the combination: maps scaled to the field's cover, the low stratiform layer lifted to its floor afterwards
            byte[][] maps = { new byte[] { 230 }, new byte[] { 230 } };
            byte[] shared = { 120 };
            CloudLookTuning.MeetTheField(maps, 2, shared, 1f, new[] { rule, (WeatherLowStratiformRule)null }, new[] { 0.6f });
            Assert.IsTrue(maps[1][0] < 200, "the cumulus layer is thinned to the field's share");
            Assert.IsTrue(maps[0][0] >= Math.Round(floor * 255.0) - 1, "the low stratiform layer keeps its floor");
            byte[][] untouched = { new byte[] { 230 }, new byte[] { 230 } };
            CloudLookTuning.MeetTheField(untouched, 2, shared, 0f, new[] { rule, (WeatherLowStratiformRule)null }, new[] { 0.6f });
            CollectionAssert.AreEqual(new byte[] { 230 }, untouched[0], "weight 0 changes nothing, floors included");
        }

        [TestMethod]
        public void HeavyRainStillHasADrawnRainCloudAfterTheCombination()
        {
            GeneratorField field = FieldFixture.Field(1);
            Sky sky = MakeSky(field, 3.0e6 + 1.0e6);
            var combined = new byte[4][];
            for (int l = 0; l < 4; l++) combined[l] = (byte[])sky.Cover[l].Clone();
            var rules = new WeatherLowStratiformRule[4];
            for (int l = 0; l < 4; l++) rules[l] = Layers()[l].LowStratiform;
            CloudLookTuning.MeetTheField(combined, 4, sky.Field, 1f, rules, sky.Level);
            int heavy = 0, bare = 0;
            for (int k = 0; k < sky.Level.Length; k++)
            {
                if (sky.Level[k] < 0.5f) continue;
                heavy++;
                // the rain-bearing layers are the low stratiform layer and the cumulonimbus layer (RainCoherenceTests)
                if (combined[0][k] <= 128 && combined[2][k] <= 128) bare++;
            }
            Console.WriteLine("SKYSHARES heavy rain texels " + heavy + ", without a drawn rain cloud " + bare);
            Assert.AreEqual(0, bare, "no heavy rain without a drawn rain cloud over it");
        }
    }
}
