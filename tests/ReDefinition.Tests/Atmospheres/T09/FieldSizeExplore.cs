using System;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // 12-01 (PRUEFPROTOKOLL 529): the cumulus layer's field sizes (TypeMixMetrics as TypeMixTests measures them: the home planet, seeds 1 and 2, its two times)
    // and the cover, for the templates' texture contrast (SynopticTemplate.TextureContrast from FIELDSIZE_CONTRAST; restored after the measure).
    [TestClass]
    public class FieldSizeExplore
    {
        public TestContext TestContext { get; set; }

        [TestMethod, TestCategory("Explore")]
        public void TheFieldSizesForTheTexturesContrast()
        {
            string text = Environment.GetEnvironmentVariable("FIELDSIZE_CONTRAST");
            double keep = SynopticTemplate.TextureContrast;
            if (!string.IsNullOrEmpty(text)) SynopticTemplate.TextureContrast = double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
            LayerWindOptions.SteeringOverride = LayerSteeringMode.MapsOnly;
            try
            {
                CloudLayerDef cumulus = TypeMixFixture.ShippedLayers()[1];
                // FIELDSIZE_MESO=<scaleDepths>,<edge>: the cumulus layer's meso stage for the measure
                string mesoText = Environment.GetEnvironmentVariable("FIELDSIZE_MESO");
                if (!string.IsNullOrEmpty(mesoText) && cumulus.Meso != null)
                {
                    string[] v = mesoText.Split(',');
                    cumulus.Meso.ScaleDepths = float.Parse(v[0], System.Globalization.CultureInfo.InvariantCulture);
                    cumulus.Meso.Edge = float.Parse(v[1], System.Globalization.CultureInfo.InvariantCulture);
                }
                const int H = GeneratorMaps.Height;
                foreach (int seed in new[] { 1, 2 })
                {
                    GeneratorField field = FieldFixture.Field(seed);
                    int body = FieldFixture.BodyIndex;
                    foreach (double ut in new[] { 3.0e6, 3.0e6 + 0.5 * TypeMixFixture.Day })
                    {
                        TypeMixFixture.Shared shared = TypeMixFixture.Maps(field, body, ut);
                        using (TypeMixMetrics.Use(600.0, 10.5))
                        {
                            byte[] onCover, onType;
                            TypeMixFixture.Layer(field, body, shared, cumulus, true, out onCover, out onType);
                            TypeMixMetrics.Sizes on = TypeMixMetrics.Of(onCover, 0.5);
                            TypeMixMetrics.Mix mix = TypeMixMetrics.MixOf(onCover, onType, cumulus.Types.Count, 0.2);
                            double mean = 0; foreach (byte b in onCover) mean += b / 255.0; mean /= onCover.Length;
                            double sharedMean = 0; foreach (float v in shared.Cover.Values) sharedMean += v; sharedMean /= shared.Cover.Values.Length;
                            TestContext.WriteLine("contrast " + SynopticTemplate.TextureContrast + ", seed " + seed + ", ut " + ut + ": cumulus mean " + mean.ToString("0.000")
                                + ", shared cover " + sharedMean.ToString("0.000") + ", fields " + on.FieldDiameterKm.ToString("0") + " km (bound " + (2.0 * field.SystemWavelengthMaxKm(body)).ToString("0")
                                + "), largest " + on.LargestFieldShare.ToString("0.00") + ", type corr " + mix.TypeCorrZonalKm.ToString("0") + " / " + mix.TypeCorrMeridionalKm.ToString("0") + " km (bound 130 / 120)");
                        }
                    }
                }
            }
            finally
            {
                LayerWindOptions.SteeringOverride = null;
                SynopticTemplate.TextureContrast = keep;
            }
        }
    }
}
