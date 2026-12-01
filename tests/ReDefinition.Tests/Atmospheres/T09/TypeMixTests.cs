using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Core;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // E40 L3: the cover and type maps of a layer have the sizes of a planet of Kerbin's radius and a mix of types that differs by region. The numbers of the measured test are the audit's targets
    // (E40-type-mix-audit.md section 5) with margin, taken from tools/e40_type_mix.py on the same maps; TVC's base maps on the same grid are 74 / 48 km correlation length, fields of 238 km.
    [TestClass]
    public class TypeMixTests
    {
        private const int W = 512, H = 256;

        private static CloudLayerDef Cumulus() { return TypeMixFixture.ShippedLayers()[1]; }
        private static CloudLayerDef Cirrus() { return TypeMixFixture.ShippedLayers()[3]; }

        private static CloudMesoInputs Inputs(byte[] precip, byte[] humidity, byte[] surface, double ut = 3.0e6, double drift = 0.0, ulong seed = 1UL)
        {
            return TypeMixFixture.HomeScales(new CloudMesoInputs { Width = W, Height = H, Precip = precip, Humidity = humidity, Surface = surface, Ut = ut, DriftRadS = drift, Seed = seed });
        }

        private static byte[] Flat(byte v)
        {
            var b = new byte[W * H];
            for (int i = 0; i < b.Length; i++) b[i] = v;
            return b;
        }

        private static double Mean(byte[] a, int rowFrom = 40, int rowTo = 216)
        {
            double s = 0.0;
            int n = 0;
            for (int j = rowFrom; j < rowTo; j++) for (int i = 0; i < W; i++) { s += a[j * W + i] / 255.0; n++; }
            return s / n;
        }

        // ---- the cover pattern ----

        [TestMethod]
        public void TheCoverPatternKeepsTheMeanOfARegionAndMakesFieldsAndGaps()
        {
            CloudLayerDef cumulus = Cumulus();
            foreach (byte level in new byte[] { 51, 128, 204 })
            {
                byte[] cover = Flat(level), coverOut = null, typeOut = null;
                CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128)), cover, Flat(64), ref coverOut, ref typeOut);
                Assert.AreEqual(level / 255.0, Mean(coverOut), 0.03, "the mean cover of a region of " + level / 255.0);
                double lo = 0, hi = 0;
                for (int j = 40; j < 216; j++) for (int i = 0; i < W; i++) { double v = coverOut[j * W + i] / 255.0; if (v < 0.05) lo++; if (v > 0.95) hi++; }
                double n = 176.0 * W;
                Assert.IsTrue(lo / n > 0.05 || level > 200, "clear gaps appear in a region of cover " + level / 255.0 + ": " + lo / n);
                Assert.IsTrue(hi / n > 0.05 || level < 60, "closed fields appear in a region of cover " + level / 255.0 + ": " + hi / n);
            }
        }

        // The sky from the weather map (2026-11-28): the stage breaks the map's share into fields and gaps and leaves the types the map sky chose.
        [TestMethod]
        public void TheCoverOnlyStageMakesTheSamePatternAndKeepsTheTypesItWasHanded()
        {
            CloudLayerDef cumulus = Cumulus();
            byte[] cover = Flat(128), type = Flat(64), both = null, bothType = null, only = null, onlyType = null;
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128)), cover, type, ref both, ref bothType);
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128)), cover, type, ref only, ref onlyType, true);
            CollectionAssert.AreEqual(both, only, "the cover pattern is the same with and without the types");
            Assert.AreSame(type, onlyType, "the types handed in come back untouched");
            Assert.AreNotSame(type, bothType, "the full stage chooses the types of a layer with a climate");
        }

        // WOLKEN-KONZEPT N4a: the pattern modulates the share smoothly (Gaussian space) and keeps a region's cover; the decision cloud or gap is left to the cloud field below the texel.
        // Until 2026-11-30 the stage decided it per texel (a narrow ramp and a per-texel cell step): the cover maps were near binary, their texel steps the straight edges from space.
        [TestMethod]
        public void ThePatternModulatesTheShareSmoothlyAndKeepsTheRegionsCover()
        {
            CloudLayerDef cumulus = Cumulus();
            foreach (byte level in new byte[] { 51, 102, 153, 204 })
            {
                byte[] cover = null, t = null;
                CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128)), Flat(level), Flat(64), ref cover, ref t);
                double m = level / 255.0, a = cumulus.Meso.Amount;
                Assert.AreEqual(m, Mean(cover), 0.02, "the mean cover of a region of " + m);
                double mid = 0, inner = 0, worstStep = 0, big = 0, pairs = 0;
                for (int j = 40; j < 216; j++)
                    for (int i = 0; i < W; i++)
                    {
                        double v = cover[j * W + i] / 255.0;
                        inner++;
                        if (v > 0.05 && v < 0.95) mid++;
                        if (i == 0) continue;
                        double step = Math.Abs(v - cover[j * W + i - 1] / 255.0);
                        worstStep = Math.Max(worstStep, step);
                        pairs++;
                        if (step > 0.5) big++;
                    }
                Console.WriteLine("share " + m.ToString("0.00") + ": texels between 0.05 and 0.95 " + (mid / inner).ToString("0.00") + ", largest step to the next texel " + worstStep.ToString("0.00")
                                  + ", steps above 0.5 " + (big / pairs).ToString("0.0000"));
                // clear gaps and closed cores are real (a strong pattern at a low share leaves half the region clear); what must not be is a binary map of texel steps: a ramp
                // of the field's share over a few texels (the field draws the outline in it); a step above half the range only where the pattern itself is steep
                Assert.IsTrue(mid / inner > 0.3, "the share is a field's share, not cloud or gap per texel: " + mid / inner);
                Assert.IsTrue(big / pairs < 0.005 * a, "steps above 0.5 between neighbouring texels: " + big / pairs);
            }
        }

        [TestMethod]
        public void ClearStaysClearAndClosedStaysClosed()
        {
            CloudLayerDef cumulus = Cumulus();
            byte[] coverOut = null, typeOut = null;
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128)), Flat(0), Flat(0), ref coverOut, ref typeOut);
            Assert.AreEqual(0, coverOut.Max(), "no cloud is made from a clear sky");
            coverOut = null;
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128)), Flat(255), Flat(0), ref coverOut, ref typeOut);
            Assert.AreEqual(255, coverOut.Min(), "a closed sky stays closed");
        }

        [TestMethod]
        public void TheStageIsDeterministicAndTheSeedChangesThePattern()
        {
            CloudLayerDef cumulus = Cumulus();
            byte[] a = null, b = null, c = null, t = null;
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128), seed: 5UL), Flat(128), Flat(64), ref a, ref t);
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128), seed: 5UL), Flat(128), Flat(64), ref b, ref t);
            CollectionAssert.AreEqual(a, b, "the same inputs, the same bytes");
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128), seed: 6UL), Flat(128), Flat(64), ref c, ref t);
            Assert.IsFalse(a.SequenceEqual(c), "another seed, another pattern");
        }

        [TestMethod]
        public void ThePatternMovesWithTheLayerWind()
        {
            CloudLayerDef cumulus = Cumulus();
            // a shift of a quarter of the globe: 128 columns of the 512 (the drift is the angle, so the same at every latitude)
            double quarter = Math.PI / 2.0;
            byte[] still = null, moved = null, t = null;
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128), ut: 0.0, drift: 0.0), Flat(128), Flat(64), ref still, ref t);
            CloudMesoStage.Apply(cumulus, Inputs(Flat(0), Flat(128), Flat(128), ut: 1000.0, drift: quarter / 1000.0), Flat(128), Flat(64), ref moved, ref t);
            double same = 0.0, shifted = 0.0;
            int n = 0;
            for (int j = 40; j < 216; j++)
                for (int i = 0; i < W; i++)
                {
                    double v = moved[j * W + i];
                    same += Math.Abs(v - still[j * W + i]);
                    shifted += Math.Abs(v - still[j * W + (i + W - 128) % W]);
                    n++;
                }
            Assert.IsTrue(shifted / n < 0.1 * same / n, "the pattern is the same one, east by a quarter of the globe: " + shifted / n + " against " + same / n);
        }

        [TestMethod]
        public void ARainyTexelKeepsItsCoverAndALayerWithoutTheNodeIsUnchanged()
        {
            CloudLayerDef cumulus = Cumulus();
            byte[] cover = Flat(180), precip = Flat(200), coverOut = null, typeOut = null;
            cumulus.Meso.RainKeep = 1f;
            CloudMesoStage.Apply(cumulus, Inputs(precip, Flat(200), Flat(128)), cover, Flat(64), ref coverOut, ref typeOut);
            for (int k = 0; k < coverOut.Length; k++) Assert.IsTrue(coverOut[k] >= 180 - 1, "where it rains the cover is not opened up (rainKeep 1): " + coverOut[k]);
            // the cumulonimbus of the file keeps half of it
            CloudLayerDef cb = TypeMixFixture.ShippedLayers()[2];
            coverOut = null;
            CloudMesoStage.Apply(cb, Inputs(precip, Flat(200), Flat(128)), cover, Flat(64), ref coverOut, ref typeOut);
            for (int k = 0; k < coverOut.Length; k++) Assert.IsTrue(coverOut[k] >= 90 - 1, "the cumulonimbus keeps rainKeep of the cover under rain: " + coverOut[k]);
            // no rain: the cover of the same layer is opened up
            coverOut = null;
            CloudMesoStage.Apply(cb, Inputs(Flat(0), Flat(200), Flat(128)), cover, Flat(64), ref coverOut, ref typeOut);
            Assert.IsTrue(coverOut.Min() < 30, "without rain the pattern has gaps");
            CloudLayerDef rain = TypeMixFixture.ShippedLayers()[0];
            rain.Meso = null;
            byte[] c2 = null, t2 = null, ci = Flat(100), ti = Flat(77);
            CloudMesoStage.Apply(rain, Inputs(Flat(0), null, null), ci, ti, ref c2, ref t2);
            Assert.AreSame(ci, c2, "a layer without the node (the low stratiform rain layer with it taken away) has no pattern: the cover is the very same array");
            Assert.AreSame(ti, t2, "and no climate: the type is the very same array");
        }

        // ---- the types ----

        private static byte[] TypeMap(CloudLayerDef layer, byte[] humidity, byte[] surface, byte[] precip, byte[] altoMid = null, byte[] altoLow = null)
        {
            byte[] coverOut = null, typeOut = null;
            CloudMesoInputs inp = Inputs(precip, humidity, surface);
            inp.AltoMid = altoMid;
            inp.AltoLow = altoLow;
            CloudMesoStage.Apply(layer, inp, Flat(128), Flat(64), ref coverOut, ref typeOut);
            return typeOut;
        }

        private static double[] Shares(byte[] type, int count, int rowFrom, int rowTo)
        {
            var s = new double[count];
            int n = 0;
            for (int j = rowFrom; j < rowTo; j++)
                for (int i = 0; i < W; i++)
                {
                    s[Math.Max(0, Math.Min(count - 1, (int)Math.Round(type[j * W + i] / 255.0 * (count - 1))))]++;
                    n++;
                }
            for (int k = 0; k < count; k++) s[k] /= n;
            return s;
        }

        [TestMethod]
        public void StratocumulusAndCongestusAreReachableAndSeveralTypesShareARegion()
        {
            CloudLayerDef cumulus = Cumulus();
            int n = cumulus.Types.Count;
            // cool humid air over the sea at high latitude: stratocumulus is among the types; the humid warm belt over land: congestus is.
            double[] sea = Shares(TypeMap(cumulus, Flat(220), Flat(0), Flat(0)), n, 20, 60);
            Assert.IsTrue(sea[0] > 0.05, "stratocumulus over the cool humid sea at high latitude: " + sea[0]);
            double[] tropics = Shares(TypeMap(cumulus, Flat(230), Flat(150), Flat(90)), n, 100, 156);
            Assert.IsTrue(tropics[3] > 0.05, "congestus in the humid wet tropics over land: " + tropics[3]);
            Assert.IsTrue(sea.Count(x => x > 0.05) >= 2 && tropics.Count(x => x > 0.05) >= 2, "a region holds more than one type");
        }

        [TestMethod]
        public void LatitudeAndLandAgainstSeaChangeTheMix()
        {
            CloudLayerDef cumulus = Cumulus();
            int n = cumulus.Types.Count;
            byte[] humid = Flat(160);
            double[] seaMid = Shares(TypeMap(cumulus, humid, Flat(0), Flat(20)), n, 70, 100);
            double[] landMid = Shares(TypeMap(cumulus, humid, Flat(128), Flat(20)), n, 70, 100);
            Assert.IsTrue(seaMid[0] > landMid[0] + 0.10, "more stratocumulus over the sea than over land: " + seaMid[0] + " against " + landMid[0]);
            Assert.IsTrue(landMid[2] + landMid[3] > seaMid[2] + seaMid[3] + 0.10, "more growing cumulus over land: " + (landMid[2] + landMid[3]) + " against " + (seaMid[2] + seaMid[3]));
            double[] tropics = Shares(TypeMap(cumulus, humid, Flat(128), Flat(20)), n, 100, 156);
            double[] polar = Shares(TypeMap(cumulus, humid, Flat(128), Flat(20)), n, 10, 40);
            Assert.IsTrue(tropics[3] > polar[3] + 0.05, "congestus in the tropics, not at high latitude: " + tropics[3] + " against " + polar[3]);
            Assert.IsTrue(polar[0] > tropics[0] + 0.05, "stratocumulus further from the equator: " + polar[0] + " against " + tropics[0]);
        }

        [TestMethod]
        public void TheMidLevelSheetIsAShareCutHardAndNeverBlendedThroughTheClimateTypes()
        {
            CloudLayerDef cumulus = Cumulus();
            int n = cumulus.Types.Count;
            byte[] mid = Flat(200), low = Flat(10);
            // (item 1b: the alto type is altocumulus at the alto index, no longer the table's last type; the altostratus types after it are the weather's)
            int alto = MapSkyRegions.AltoIndex(cumulus);
            double[] sheet = Shares(TypeMap(cumulus, Flat(128), Flat(128), Flat(0), mid, low), n, 20, 236);
            Assert.IsTrue(sheet[alto] > 0.85, "where the air aloft is moist and the low air is not, the sheet shows: " + sheet[alto]);
            double[] none = Shares(TypeMap(cumulus, Flat(128), Flat(128), Flat(0), low, mid), n, 20, 236);
            Assert.IsTrue(none[alto] < 0.01, "no sheet where the low air has more cloud: " + none[alto]);
            // the type walk of the other types: between two neighbouring patches the type value passes no third type, except where a type has no weight at all
            byte[] type = TypeMap(cumulus, Flat(128), Flat(128), Flat(0));
            int bad = 0, steps = 0;
            for (int j = 100; j < 156; j++)
                for (int i = 0; i < W - 1; i++)
                {
                    double a = type[j * W + i] / 255.0 * (n - 1), b = type[j * W + i + 1] / 255.0 * (n - 1);
                    steps++;
                    if (Math.Abs(a - b) > 1.01) bad++;
                }
            Assert.IsTrue(bad < steps * 0.002, "neighbouring texels differ by more than one type step in " + bad + " of " + steps + " steps");
        }

        // ---- the measured maps of the generator ----

        // The cloud maps of a game day on the home planet (radius 600 km, troposphere 10.5 km) and on a second body of another size and atmosphere (radius 500 km, troposphere 7.5 km, a day twice
        // as long): the sizes of the features of each layer and the mix of its types are bounded in the units of the body, the troposphere's depth d (and, for the low stratiform rain layer, the length of the
        // body's own weather systems), so one set of bounds holds for both. Measured over 2 seeds x 2 times (d = 10.5 / 7.5 km):
        //   layer          corr length zonal / meridional (d)   variance under 9.5 d   field (d)   largest field   types in 28.6 d   dominant   largest type component
        //   cumulus home   3.9-5.1 / 3.3-4.5                    0.28-0.32              16-36       0.19-0.29       4.0-4.1           0.39-0.40  0.03-0.05
        //   cumulus second 2.5-3.2 / 2.2-2.8                    0.37-0.40              (cover .54: one sheet)                         4.0        0.39-0.41  0.06-0.09
        //   cb home        12-20 / 9-11                         0.18-0.20              16-48       0.26-0.31       1.7-1.8           0.73-0.80  0.27-0.33
        //   cb second      9-13 / 7-10                          0.22-0.26              (cover .45)                                    1.8        0.64-0.75  0.54-0.74
        //   cirrus home    8-10 / 4-6                           0.06-0.07              26-37       0.25-0.30       1.8-1.9           0.67-0.73  0.09-0.20
        //   cirrus second  6.5-7.9 / 3.0-4.1                    0.10-0.11              (cover .52)                                    1.9-2.0    0.51-0.56  0.12-0.19
        //   low stratiform rain layer home 14-17 / 11-16                       (the zonal belt: 0.75-0.80 of the variance over 28.6 d; one connected sheet of 160-170 d)
        //   low stratiform rain layer second 12.5-15.6 / 9.6-13.1
        // With the scattered edge of the fields (E40 L5 maps: the edge is a density of small cells, so two fields joined by a thin fringe of cells are one connected component of the map) the
        // same four maps of the home planet give field diameters of cumulus 17-44 d, cb 16-50 d and cirrus 25-68 d (before: 17-36, 16-48, 26-37), the mean cover and the corr lengths as before
        // (cumulus 3.1 / 2.9 d). Cumulus and cirrus fields are bounded by 55 d and 75 d for that (before the fix the cumulus fields were 125 d).
        // The bounds are these with the spread of single maps. Field diameters and the largest field are bounded only where the layer's mean cover stays under 0.4: a sky of more cover is one
        // connected sheet whatever the pattern.
        private static void CheckTheMapsOfABody(Func<int, GeneratorField> makeField, CloudLayerDef[] layers, double radiusKm, double depthKm, double dayS, string name)
        {
            LayerWindOptions.SteeringOverride = LayerSteeringMode.MapsOnly;
            try
            {
                CheckTheMapsOfABodyWithFixedOptions(makeField, layers, radiusKm, depthKm, dayS, name);
            }
            finally
            {
                LayerWindOptions.SteeringOverride = null;
            }
        }

        // The layer wind options stay as CheckTheMapsOfABody set them, so the layer maps of a field and time are cached.
        private static void CheckTheMapsOfABodyWithFixedOptions(Func<int, GeneratorField> makeField, CloudLayerDef[] layers, double radiusKm, double depthKm, double dayS, string name)
        {
            using (TypeMixFixture.CachedLayers())
            {
                CloudLayerDef lowStratiform = layers[0], cumulus = layers[1], cb = layers[2], cirrus = layers[3];
                foreach (int seed in new[] { 1, 2 })
                {
                    GeneratorField field = makeField(seed);
                    int body = FieldFixture.BodyIndex;
                    // the shortest wavelength of this body's weather systems: 3 r 0.7, r the system radius (BodyDerived), in km
                    double lambdaMinKm = field.SystemWavelengthMinKm(body);
                    foreach (double ut in new[] { 3.0e6, 3.0e6 + 0.5 * dayS })
                    {
                        TypeMixFixture.Shared shared = TypeMixFixture.Maps(field, body, ut);
                        string tag = " (" + name + ", seed " + seed + ", ut " + ut + ")";
                        using (TypeMixMetrics.Use(radiusKm, depthKm))
                        {
                            byte[] offCover, offType, onCover, onType;
                            TypeMixFixture.Layer(field, body, shared, cumulus, false, out offCover, out offType);
                            TypeMixFixture.Layer(field, body, shared, cumulus, true, out onCover, out onType);
                            TypeMixMetrics.Sizes on = TypeMixMetrics.Of(onCover, 0.5), off = TypeMixMetrics.Of(offCover, 0.5);
                            Assert.AreEqual(Mean(offCover, 0, H), Mean(onCover, 0, H), 0.03, "the mean cover of the layer stays" + tag);
                            TypeMixMetrics.Mix mixSeen = TypeMixMetrics.MixOf(onCover, onType, cumulus.Types.Count, 0.2);
                            Console.WriteLine("TYPEMIX cumulus" + tag + ": mean " + Mean(onCover, 0, H).ToString("0.000") + ", corr " + on.CorrZonalKm.ToString("0") + " / " + on.CorrMeridionalKm.ToString("0")
                                + " km (" + (on.CorrZonalKm / depthKm).ToString("0.0") + " / " + (on.CorrMeridionalKm / depthKm).ToString("0.0") + " d), before " + off.CorrZonalKm.ToString("0") + " km, variance under 9.5 d "
                                + on.VarianceUnder100.ToString("0.000") + ", fields " + on.FieldDiameterKm.ToString("0") + " km, largest " + on.LargestFieldShare.ToString("0.00") + ", types "
                                + mixSeen.TypesIn300kmWindow.ToString("0.0") + ", dominant " + mixSeen.DominantShare.ToString("0.00") + ", largest type component " + mixSeen.LargestTypeComponentShare.ToString("0.000")
                                + ", type corr " + (mixSeen.TypeCorrZonalKm / depthKm).ToString("0.0") + " / " + (mixSeen.TypeCorrMeridionalKm / depthKm).ToString("0.0") + " d");
                            if (Environment.GetEnvironmentVariable("TYPEMIX_PRINT_ONLY") == "1")
                            {
                                foreach (CloudLayerDef other in new[] { cb, cirrus, lowStratiform })
                                {
                                    byte[] oc, ot;
                                    TypeMixFixture.Layer(field, body, shared, other, true, out oc, out ot);
                                    TypeMixMetrics.Sizes os = TypeMixMetrics.Of(oc, 0.5);
                                    TypeMixMetrics.Mix om = TypeMixMetrics.MixOf(oc, ot, other.Types.Count, 0.2);
                                    Console.WriteLine("TYPEMIX " + other.Name + tag + ": mean " + Mean(oc, 0, H).ToString("0.000") + ", corr " + (os.CorrZonalKm / depthKm).ToString("0.0") + " / "
                                        + (os.CorrMeridionalKm / depthKm).ToString("0.0") + " d, variance under 9.5 d " + os.VarianceUnder100.ToString("0.000") + ", fields " + os.FieldDiameterKm.ToString("0")
                                        + " km, largest " + os.LargestFieldShare.ToString("0.00") + ", types " + om.TypesIn300kmWindow.ToString("0.0") + ", lambda min / max "
                                        + lambdaMinKm.ToString("0") + " / " + field.SystemWavelengthMaxKm(body).ToString("0") + " km");
                                }
                                continue;
                            }
                            // Measured over 3 seeds x 8 times by tools/e40_type_mix.py on the home planet: corr length 45 / 41 km, 31 % of the variance under 100 km, fields 267 km, largest 26 %;
                            // before 330 / 198, 2 %, 1318, 73 %. TVC's base maps on the same grid: 74 / 48 km, 32 %, 238 km, 14 %. 100 km is 9.5 d, 450 km 43 d.
                            // Since the generator's round 7 (2026-11-28) the column's layer is closed where the lift saturates it, so a front's deck is one sheet in the layer map taken at
                            // this height (EVE's layers and the pass without the map sky read these maps; a frontal deck is one connected sheet in the real sky). Measured on these 8 maps:
                            // corr length 7.7 to 13.0 / 6.8 to 11.0 depths (9.5 / 8.6 before), variance under 9.5 depths 0.167 to 0.254 (0.2), fields 1216 to 1763 km and the largest
                            // field up to 0.99 of the area (a sheet as wide as the systems: up to 1.89 of their longest wavelength), the largest single-type component 0.17 to 0.42 (0.15). The bounds follow, the rest is unchanged.
                            // WOLKEN-KONZEPT 1a + 1b (2026-11-30): the layer's large features are the synoptic templates' decks, whose scale is a share of the body radius
                            // (SystemWavelengthMinKm = 2.4 x the smallest scale L: 374 km home, 312 km second body), not of the troposphere's depth. Measured on these 8 maps:
                            // corr length home 163 to 289 / 77 to 146 km (0.44 to 0.77 of the shortest wavelength), second body 157 to 328 / 110 to 245 km (0.50 to 1.05).
                            // The bound follows in the systems' units; the depth bound of before (14 / 12 d) was the old wave field's.
                            Assert.IsTrue(on.CorrZonalKm < 1.2 * lambdaMinKm && on.CorrMeridionalKm < 1.2 * lambdaMinKm, "cumulus corr length " + on.CorrZonalKm + " / " + on.CorrMeridionalKm + " km against the systems' shortest wavelength " + lambdaMinKm + " (before " + off.CorrZonalKm + " / " + off.CorrMeridionalKm + ")" + tag);
                            // The meso pattern lies inside the partial share; a map that is one sheet (the largest field over 0.6 of the field area: the second body's
                            // maps, 0.46 to 0.90 with a mean cover of 0.35 to 0.62) holds too little of it for the two checks below, which the home planet's maps (largest
                            // field 0.35 to 0.58) keep.
                            // (and, as for the field diameters below, a map of a mean cover of 0.4 or more: the second body's seed 2 at 0.59 has 0.044 under 9.5 d)
                            bool oneSheet = on.LargestFieldShare > 0.6 || Mean(onCover, 0, H) >= 0.4;
                            // WOLKEN-KONZEPT N4a (2026-11-30, PRUEFPROTOKOLL 457): the map carries the smooth regional share; the structure below a few texels (cells, lanes, a
                            // field's frayed edge) is the cloud field's below the texel, so the MAP's variance under 9.5 d fell (0.08 to 0.15 on these maps, 0.17 to 0.25 with the
                            // per-texel decision). The bound keeps the meso pattern's own share in it (several times the stage-off map's). With the texel's exact area mean
                            // (the pattern's mean and variance over the texel, PRUEFPROTOKOLL 459) 0.0697 on one map against 0.08 with four point reads: the bound 0.06.
                            if (!oneSheet)
                            {
                                // (1b, 2026-11-30: the stage-off map carries the templates' own texture down to three texels, 0.065 on home seed 1 against 0.099 with the stage,
                                // so the stage's share is no longer three times the rest; asked stays that it adds small-scale structure, on top of the absolute floor)
                                Assert.IsTrue(on.VarianceUnder100 >= 0.06 && on.VarianceUnder100 > 1.2 * off.VarianceUnder100, "variance under 9.5 d " + on.VarianceUnder100 + " (before " + off.VarianceUnder100 + ")" + tag);
                                Assert.IsTrue(on.CorrZonalKm < 0.8 * off.CorrZonalKm, "the stage makes the cumulus pattern finer: " + on.CorrZonalKm + " against " + off.CorrZonalKm + " km" + tag);
                            }
                            if (Mean(onCover, 0, H) < 0.4)
                                Assert.IsTrue(on.FieldDiameterKm < 2.0 * field.SystemWavelengthMaxKm(body), "field diameter " + on.FieldDiameterKm + " km against the systems' longest wavelength " + field.SystemWavelengthMaxKm(body) + " (before " + off.FieldDiameterKm + ")" + tag);
                            TypeMixMetrics.Mix mix = mixSeen;
                            Assert.IsTrue(mix.TypesIn300kmWindow >= 3.2, "types in a window of 28.6 d " + mix.TypesIn300kmWindow + tag);
                            // WOLKEN-KONZEPT F1-D8 (2026-11-29, the cloud's presence by the relative humidity; the land floor on the lift only, PRUEFPROTOKOLL 452): the closed
                            // decks reach the cold latitudes, so the layer's sheet type (stratocumulus) leads it and joins over more of it; measured on these 8 maps: dominant
                            // 0.56 to 0.58 (home planet) and 0.48 to 0.51 (second body), largest single-type component 0.48 to 0.55 and 0.45 to 0.48, the layer's mean cover
                            // 0.78 to 0.90. The bounds follow (0.55 and 0.45 before D8).
                            Assert.IsTrue(mix.DominantShare <= 0.60, "dominant type " + mix.DominantShare + tag);
                            Assert.IsTrue(mix.LargestTypeComponentShare <= 0.57, "largest single-type component " + mix.LargestTypeComponentShare + tag);
                            Assert.IsTrue(mix.TypeCorrZonalKm < 12.4 * depthKm && mix.TypeCorrMeridionalKm < 11.4 * depthKm, "type map corr length " + mix.TypeCorrZonalKm + " / " + mix.TypeCorrMeridionalKm + tag);
                            Assert.IsTrue(mix.ShareOfType[0] > 0.0 && mix.ShareOfType[3] > 0.0, "stratocumulus " + mix.ShareOfType[0] + " and congestus " + mix.ShareOfType[3] + " are reachable" + tag);

                            // cumulonimbus: storm cells and the systems that carry them
                            byte[] cbCover, cbType;
                            TypeMixFixture.Layer(field, body, shared, cb, true, out cbCover, out cbType);
                            TypeMixMetrics.Sizes cbs = TypeMixMetrics.Of(cbCover, 0.5);
                            Assert.IsTrue(cbs.CorrZonalKm < 26.0 * depthKm && cbs.CorrMeridionalKm < 20.0 * depthKm, "cumulonimbus corr length " + cbs.CorrZonalKm + " / " + cbs.CorrMeridionalKm + " km" + tag);
                            Assert.IsTrue(cbs.VarianceUnder100 >= 0.12, "cumulonimbus variance under 9.5 d " + cbs.VarianceUnder100 + tag);
                            if (Mean(cbCover, 0, H) < 0.3)
                            {
                                Assert.IsTrue(cbs.FieldDiameterKm < 60.0 * depthKm, "cumulonimbus field diameter " + cbs.FieldDiameterKm + " km" + tag);
                                // (1a + 1b, 2026-11-30: the storms gather in the templates' cold-front bands, so one band's cells join into a larger share: 0.42 on the second
                                // body, seed 1; the bound 0.5 keeps the cells from being one sheet)
                                Assert.IsTrue(cbs.LargestFieldShare <= 0.5, "cumulonimbus largest field " + cbs.LargestFieldShare + tag);
                            }
                            Assert.IsTrue(TypeMixMetrics.MixOf(cbCover, cbType, cb.Types.Count, 0.2).TypesIn300kmWindow >= 1.5, "cumulonimbus types in a window of 28.6 d" + tag);

                            // cirrus: filaments and veils
                            byte[] cirrusCover, cirrusType;
                            TypeMixFixture.Layer(field, body, shared, cirrus, true, out cirrusCover, out cirrusType);
                            TypeMixMetrics.Sizes cs = TypeMixMetrics.Of(cirrusCover, 0.5);
                            // Since 2026-11-28 (the generator's round 7 closes a front's deck in the layer maps; the cirrus pattern has no lane network) measured on these 8 maps:
                            // 9.0 to 12.9 / 6.5 to 10.5 depths (13 / 9 before), fields 1303 to 1771 km where the mean is under 0.4 on the home planet up to 1.75 of the systems'
                            // longest wavelength
                            // 1b + N8 (2026-11-30): the cirrus is the templates' shields and the jet's bands, so its length follows the systems too; measured on these 8 maps
                            // 21 to 34 d home (0.59 to 0.94 of the shortest wavelength), 23 to 43 d on the second body (0.55 to 1.04). The depth bound (14 / 11.5 d) was the old field's.
                            Assert.IsTrue(cs.CorrZonalKm < 1.2 * lambdaMinKm && cs.CorrMeridionalKm < 1.2 * lambdaMinKm, "cirrus corr length " + cs.CorrZonalKm + " / " + cs.CorrMeridionalKm + " km against the systems' shortest wavelength " + lambdaMinKm + tag);
                            Assert.IsTrue(cs.CorrZonalKm > cs.CorrMeridionalKm, "cirrus filaments are longer along the parallel than across it" + tag);
                            // the veil of a front is as wide as its system (since 2026-11-28 the pattern has no lane network that cut it into fields of 75 depths): at most twice
                            // the longest system's wavelength
                            double lambdaMaxKm = field.SystemWavelengthMaxKm(body);
                            if (Mean(cirrusCover, 0, H) < 0.4)
                            {
                                Assert.IsTrue(cs.FieldDiameterKm < 2.0 * lambdaMaxKm, "cirrus field diameter " + cs.FieldDiameterKm + " km against the systems' longest wavelength " + lambdaMaxKm + tag);
                                Assert.IsTrue(cs.LargestFieldShare <= 0.9, "cirrus largest field " + cs.LargestFieldShare + tag);
                            }
                            Assert.IsTrue(TypeMixMetrics.MixOf(cirrusCover, cirrusType, 2, 0.2).TypesIn300kmWindow >= 1.5, "cirrus types in a window of 28.6 d" + tag);

                            // the low stratiform rain layer follows its systems (E40 L5 maps): its pattern is smaller than half the shortest wavelength of the body's weather systems, and the overcast sheets are about as wide as
                            // the longest system's wavelength, not as wide as the body: measured over the same 4 maps of the home planet, field diameter (m >= 0.5, area-weighted median) 650-1190 km against
                            // 1690-1770 km before (the floor made every halo of rain one sheet), largest field 0.46-0.81 against 0.94-0.99; the longest wavelength is 3 r 1.5 (BodyDerived).
                            byte[] lowStratiformCover, lowStratiformType;
                            TypeMixFixture.Layer(field, body, shared, lowStratiform, true, out lowStratiformCover, out lowStratiformType);
                            TypeMixMetrics.Sizes ds = TypeMixMetrics.Of(lowStratiformCover, 0.5);
                            // no rain from a clear sky: until 2026-11-28 a floor under rain (rainMin) held it; since the generator's round 7 the rain falls only from its own closed
                            // sheet and the shipped pattern has no floor (MapSkyRainTests checks both: the rain on the sky the game draws, and the floor for a layer that asks for it)
                            if (Mean(lowStratiformCover, 0, H) < 0.4)
                            {
                                Assert.IsTrue(ds.FieldDiameterKm < 1.6 * lambdaMaxKm, "low stratiform rain layer field diameter " + ds.FieldDiameterKm + " km against the systems' longest wavelength " + lambdaMaxKm + tag);
                                Assert.IsTrue(ds.LargestFieldShare <= 0.9, "low stratiform rain layer largest field " + ds.LargestFieldShare + " of the field area" + tag);
                            }
                            Assert.IsTrue(ds.CorrZonalKm < 0.5 * lambdaMinKm && ds.CorrMeridionalKm < 0.5 * lambdaMinKm, "low stratiform rain layer corr length " + ds.CorrZonalKm + " / " + ds.CorrMeridionalKm + " km against the systems' shortest wavelength " + lambdaMinKm + tag);
                        }
                    }
                }
            }
        }

        // A frontal low stratiform layer's pattern is sized by the body's weather systems (E40 L5 maps), not by its troposphere: the same cfg on a body with smaller systems gives a smaller pattern.
        [TestMethod]
        public void ThePatternOfAFrontalLowStratiformFollowsTheSystemsOfTheBody()
        {
            var meso = new CloudMesoSpec { ScaleSystems = 0.6f, ScaleDepths = 5f, Amount = 1f };
            var inp = new CloudMesoInputs { Width = W, Height = H, RadiusKm = 600.0, DepthKm = 10.5, SystemKm = 400.0 };
            Assert.AreEqual(0.6 * 400.0, CloudMesoStage.PatternKm(meso, inp), 1e-3);
            inp.SystemKm = 250.0;
            Assert.AreEqual(0.6 * 250.0, CloudMesoStage.PatternKm(meso, inp), 1e-3, "smaller systems, smaller pattern");
            inp.SystemKm = 0.0;
            Assert.AreEqual(5.0 * 10.5, CloudMesoStage.PatternKm(meso, inp), 1e-3, "no system size: the depths");
            meso.ScaleKm = 70f;
            inp.SystemKm = 400.0;
            Assert.AreEqual(70.0, CloudMesoStage.PatternKm(meso, inp), 1e-3, "an explicit size in km wins");
        }

        [TestMethod, TestCategory("TypeMix")]
        public void TheCloudMapsOfAGameDayHaveTheSizesAndTheMixOfAPlanetOfKerbinsRadius()
        {
            CheckTheMapsOfABody(seed => FieldFixture.Field(seed), TypeMixFixture.ShippedLayers(), 600.0, 10.5, TypeMixFixture.Day, "home planet");
        }

        [TestMethod, TestCategory("TypeMix")]
        public void TheCloudMapsOfASecondBodyOfAnotherSizeHaveTheSameSizesInItsOwnUnits()
        {
            BodyFacts f = FieldFixture.SecondFacts();
            CheckTheMapsOfABody(seed => FieldFixture.SecondField(seed), TypeMixFixture.ShippedLayersScaled(7.5 / 10.5), f.RadiusM / 1000.0, 7.5, f.DaySeconds, "second body");
        }

        [TestMethod, TestCategory("TypeMix")]
        public void ThePatternsOfTheStageAreFinerOnABodyWithAShallowerTroposphere()
        {
            // the same cover through the same layer on two bodies: the pattern's correlation length in km follows the troposphere depth (10.5 / 7.5 km), within the spread of one noise
            CloudLayerDef cumulus = Cumulus();
            double[] lengthKm = new double[2];
            for (int b = 0; b < 2; b++)
            {
                double radius = b == 0 ? 600.0 : 500.0, depth = b == 0 ? 10.5 : 7.5;
                var inp = new CloudMesoInputs { Width = W, Height = H, Precip = Flat(0), Humidity = Flat(128), Surface = Flat(128), Ut = 3.0e6, Seed = 5UL, RadiusKm = radius, DepthKm = depth, Edge1Rad = Math.PI / 6.0, Edge2Rad = Math.PI / 3.0 };
                byte[] coverOut = null, typeOut = null;
                CloudMesoStage.Apply(cumulus, inp, Flat(128), Flat(64), ref coverOut, ref typeOut);
                using (TypeMixMetrics.Use(radius, depth))
                {
                    TypeMixMetrics.Sizes s = TypeMixMetrics.Of(coverOut, 0.5);
                    lengthKm[b] = 0.5 * (s.CorrZonalKm + s.CorrMeridionalKm);
                    Assert.IsTrue(lengthKm[b] > 0.0);
                }
            }
            // the second body's patterns are 7.5 / 10.5 = 0.71 of the home planet's, not the radii's 0.83 and not the same 1.0
            Assert.AreEqual(7.5 / 10.5, lengthKm[1] / lengthKm[0], 0.12, "pattern size in km: " + lengthKm[0] + " on the home planet, " + lengthKm[1] + " on the second body");
        }
    }
}
