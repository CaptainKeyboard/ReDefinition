using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Core;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // The generator's round 7 as the game's sky shows it (the owner 2026-11-28: "Es soll nur bei Regenwolken regnen können, und selbst bei Regenwolken regnet es nicht immer"): on
    // Kerbin's shipped layers, with the game's seed, the maps the layer pass gets (MapSkyRegions.Plan and Layer, the low stratiform rule's fog part, the meso stage's pattern).
    [TestClass]
    public class MapSkyRainTests
    {
        // Precipitation that the rain shows (the first flurries' level).
        private const float RainFrom = 0.04f;

        // The pattern's floor under rain (MESO rainMin) is a key a layer may still ask for (Kerbin's shipped layers do not since 2026-11-28): a pattern with a lane network over
        // a cover of 0.3 leaves at least rainMin wherever precipitation reaches rainMinFullAt, and opens gaps elsewhere.
        [TestMethod]
        public void APatternsFloorUnderRainHoldsWhereALayerAsksForIt()
        {
            LayerWindOptions.SteeringOverride = LayerSteeringMode.MapsOnly;
            try
            {
                BodyClimate climate;
                GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
                CloudLayerDef rainLayer = null;
                foreach (CloudLayerDef l in TypeMixFixture.ShippedLayers())
                    if (WeatherMapSky.RoleOf(l) == WeatherMapSky.Role.LowStratiform && rainLayer == null) rainLayer = l;
                Assert.IsNotNull(rainLayer);
                rainLayer.Meso = new CloudMesoSpec
                {
                    ScaleSystems = 0.6f, Octaves = 2, Amount = 1f, Edge = 0.5f, Shoulder = 3f, Cells = true, Stretch = 1f, RainKeep = 0f, RainMin = 0.45f, RainMinFrom = 0.04f,
                    RainMinFullAt = 0.08f, Scatter = 1f, ScatterDepths = 3f
                };
                int body = FieldFixture.BodyIndex;
                const double ut = 1486800.0;
                TypeMixFixture.Shared s = TypeMixFixture.Maps(field, body, ut);
                int n = s.Cover.Values.Length;
                var cover = new byte[n];
                var type = new byte[n];
                // a cover of 0.3 everywhere: the pattern keeps the mean and breaks it into fields and gaps
                for (int k = 0; k < n; k++) cover[k] = 77;
                var inp = new CloudMesoInputs
                {
                    Width = GeneratorMaps.Width, Height = GeneratorMaps.Height, Precip = s.Precip.Bytes, Humidity = s.Humidity.Bytes, Surface = s.Surface.Bytes,
                    Ut = ut, DriftRadS = field.CloudDriftRadS(body, CloudBridgeStack.MidHeightM(rainLayer)), Seed = field.SeedOf(body)
                };
                Assert.IsTrue(field.CloudScalesOf(body, inp), "the field's body has its scales");
                byte[] coverOut = null, typeOut = null;
                CloudMesoStage.Apply(rainLayer, inp, cover, type, ref coverOut, ref typeOut, true);
                int rainTexels = 0, belowFloor = 0, gaps = 0;
                for (int k = 0; k < n; k++)
                {
                    if (s.Precip.Bytes[k] / 255.0 >= 0.08) { rainTexels++; if (coverOut[k] / 255.0 < 0.45 - 0.01) belowFloor++; }
                    else if (s.Precip.Bytes[k] == 0 && coverOut[k] < 128) gaps++;
                }
                Assert.IsTrue(rainTexels > 100, "rain texels " + rainTexels);
                Assert.AreEqual(0, belowFloor, "rain texels below the floor, of " + rainTexels);
                Assert.IsTrue(gaps > 100, "the pattern opens the sheet (below one half) where no rain falls: " + gaps + " texels");
            }
            finally
            {
                LayerWindOptions.SteeringOverride = null;
            }
        }

        [TestMethod]
        public void OnKerbinItRainsOnlyUnderARainCloudAndNotUnderAllOfIt()
        {
            LayerWindOptions.SteeringOverride = LayerSteeringMode.MapsOnly;
            try
            {
                BodyClimate climate;
                GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
                CloudLayerDef[] layers = TypeMixFixture.ShippedLayers();
                int body = FieldFixture.BodyIndex;
                WeatherMapKind[] kinds =
                {
                    WeatherMapKind.ConvectiveAmount, WeatherMapKind.StratiformAmount, WeatherMapKind.LowStratiformAmount, WeatherMapKind.ConvectiveBase, WeatherMapKind.ConvectiveTop,
                    WeatherMapKind.StableShare, WeatherMapKind.LevelLow, WeatherMapKind.LevelMid, WeatherMapKind.LevelHigh, WeatherMapKind.CellReach
                };
                CloudLayerDef cumuliform = null, tall = null, rainLayer = null;
                foreach (CloudLayerDef l in layers)
                {
                    WeatherMapSky.Role role = WeatherMapSky.RoleOf(l);
                    if (role == WeatherMapSky.Role.Cumuliform && cumuliform == null) cumuliform = l;
                    if (role == WeatherMapSky.Role.Tall && tall == null) tall = l;
                    if (role == WeatherMapSky.Role.LowStratiform && rainLayer == null) rainLayer = l;
                }
                Assert.IsNotNull(rainLayer, "the shipped set has a low stratiform rain layer");
                const int W = GeneratorMaps.Width, H = GeneratorMaps.Height;
                foreach (double ut in new[] { 1486800.0, 1767600.0 })
                {
                    TypeMixFixture.Shared s = TypeMixFixture.Maps(field, body, ut);
                    var maps = new WeatherMap[kinds.Length];
                    for (int k = 0; k < kinds.Length; k++)
                    {
                        maps[k] = new WeatherMap();
                        Assert.IsTrue(field.GetMap(body, kinds[k], ut, maps[k]), "the field gives " + kinds[k]);
                    }
                    int n = s.Cover.Values.Length;
                    var m0 = new MapSkyRegions.Inputs
                    {
                        Width = W, Height = H, Cover = s.Cover.Values, Cumuliform = maps[0].Values, Stratiform = maps[1].Values,
                        LowStratiform = maps[2].Values, BaseShare = maps[3].Values, TopShare = maps[4].Values, StableShare = maps[5].Values, LevelLow = maps[6].Values,
                        LevelMid = maps[7].Values, LevelHigh = maps[8].Values, Reach = maps[9].Values, PrecipLevel = s.Precip.Values,
                        TropopauseM = field.StateOf(body).Parameters.TropopauseM, Ut = ut
                    };
                    MapSkyRegions.Parts p = MapSkyRegions.Plan(m0, cumuliform, tall);

                    // the rain layer as the pass gets it: the plan's sheet, no fog part (a clear night's fog is no rain cloud), then the pattern
                    byte[] scratch = null;
                    byte[] todayType = CloudLookTuning.TypeBytes(s.Precip.Bytes, rainLayer.FairType, -1f, ref scratch, rainLayer.RainType);
                    var cover = new byte[n];
                    var type = new byte[n];
                    Assert.IsTrue(MapSkyRegions.Layer(rainLayer, WeatherMapSky.Role.LowStratiform, p, todayType, null, null, cover, type), "the map drives " + rainLayer.Name);
                    byte[] coverOut = cover, typeOut = type;
                    if (rainLayer.Meso != null && rainLayer.Meso.On)
                    {
                        var inp = new CloudMesoInputs
                        {
                            Width = W, Height = H, Precip = s.Precip.Bytes, Humidity = s.Humidity.Bytes, Surface = s.Surface.Bytes,
                            Ut = ut, DriftRadS = field.CloudDriftRadS(body, CloudBridgeStack.MidHeightM(rainLayer)), Seed = field.SeedOf(body)
                        };
                        Assert.IsTrue(field.CloudScalesOf(body, inp), "the field's body has its scales");
                        coverOut = null;
                        typeOut = null;
                        CloudMesoStage.Apply(rainLayer, inp, cover, type, ref coverOut, ref typeOut, true);
                    }

                    double all = 0, rain = 0, sheet = 0, sheetRain = 0, deck = 0, deckRain = 0, rainNoCloud = 0, rainConvectiveOnly = 0;
                    for (int j = 0; j < H; j++)
                    {
                        double weight = Math.Cos((0.5 - (j + 0.5) / H) * Math.PI);
                        for (int i = 0; i < W; i++)
                        {
                            int k = j * W + i;
                            bool rains = s.Precip.Values[k] >= RainFrom;
                            bool underSheet = coverOut[k] >= 128;
                            bool underConvective = p.Tall[k] + p.Rising[k] > 0.02f;
                            bool underDeck = p.High[k] >= 0.5f && p.Ac[k] >= 0.5f;
                            all += weight;
                            if (rains) rain += weight;
                            if (underSheet) { sheet += weight; if (rains) sheetRain += weight; }
                            if (underDeck) { deck += weight; if (rains) deckRain += weight; }
                            if (rains && !underSheet) { if (underConvective) rainConvectiveOnly += weight; else rainNoCloud += weight; }
                        }
                    }
                    Console.WriteLine("MAPSKYRAIN ut " + ut + ": rain on " + (rain / all).ToString("0.000") + " of the planet; the rain layer's sheet on " + (sheet / all).ToString("0.000")
                        + ", of it " + (sheetRain / sheet).ToString("0.000") + " rains; the deck (middle and high sheet) on " + (deck / all).ToString("0.000") + ", of it "
                        + (deckRain / deck).ToString("0.000") + " rains; rain outside the sheet under convective cloud " + (rainConvectiveOnly / all).ToString("0.0000") + ", under neither "
                        + (rainNoCloud / all).ToString("0.0000"));
                    Assert.IsTrue(rainNoCloud / all <= 0.002, "rain under no rain cloud on " + (rainNoCloud / all) + " of the planet");
                    Assert.IsTrue(sheet > 0.0 && sheetRain / sheet < 0.9, "it rains under " + (sheetRain / sheet) + " of the rain layer's sheet");
                    Assert.IsTrue(deck > 0.0 && deckRain / deck > 0.15 && deckRain / deck < 0.7, "it rains under " + (deckRain / deck) + " of the deck");
                    // the Earth's is about a tenth of the time outside the convergence zones and the deserts (Trenberth and Zhang 2018, hourly data at 0.25 degrees); until round 6
                    // this was 0.48 to 0.54
                    Assert.IsTrue(rain / all > 0.05 && rain / all < 0.25, "rain on " + (rain / all) + " of the planet");
                }
            }
            finally
            {
                LayerWindOptions.SteeringOverride = null;
            }
        }
    }
}
