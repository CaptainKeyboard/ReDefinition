using System;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // A time for the probe's space views with a large wound-up comma head in view (12-01, the owner: "einen richtigen Wirbel mit mehreren Armen seh ich noch
    // keinen"): the far views stand over the launch site and look east at the limb, lit at UT 2048000; the times searched are that one plus whole solar days and
    // a few hours either way. Prints the best candidates (a measure, no assertion on the weather).
    [TestClass]
    public class VortexTimeExplore
    {
        public TestContext TestContext { get; set; }

        // The systems at the rain test's two times (MapSkyRainTests: 0.139 and 0.050 of the planet rain): their count, stages and cloud amplitudes
        [TestMethod, TestCategory("Explore")]
        public void TheSystemsAtTheRainTestsTimes()
        {
            BodyClimate climate;
            GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
            WeatherGenerator g = field.StateOf(FieldFixture.BodyIndex).Generator;
            foreach (double ut in new[] { 1486800.0, 1767600.0 })
            {
                int n = 0; double ampSum = 0.0, ampL2 = 0.0;
                for (int hemi = 0; hemi < 2; hemi++)
                    for (int slot = 0; slot < WeatherGenerator.SlotsPerHemisphere; slot++)
                    {
                        double lat, lon, L, wind, rh, amp, decay;
                        if (!g.SystemHead(hemi, slot, ut, out lat, out lon, out L, out wind, out rh, out amp, out decay)) continue;
                        n++; ampSum += amp; ampL2 += amp * L * L;
                        TestContext.WriteLine("ut " + ut + " hemi " + hemi + " slot " + slot + ": lat " + (lat * 180 / Math.PI).ToString("F0") + ", L " + (L / 1000).ToString("F0")
                            + " km, amp " + amp.ToString("F2") + ", winding " + (wind / Math.PI).ToString("F1") + " pi, decay " + decay.ToString("F2"));
                    }
                TestContext.WriteLine("ut " + ut + ": " + n + " systems, amplitude sum " + ampSum.ToString("F2") + ", amp x L^2 sum " + (ampL2 / 1e10).ToString("F2") + " x 1e10 m2");
            }
        }

        [TestMethod, TestCategory("Explore")]
        public void FindATimeWithAVortexInTheFarViews()
        {
            BodyClimate climate;
            GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
            WeatherGenerator g = field.StateOf(FieldFixture.BodyIndex).Generator;
            const double siteLat = -0.0972 * Math.PI / 180.0, siteLon = -74.5577 * Math.PI / 180.0;
            const double solarDay = 21650.8;
            int found = 0;
            for (int n = 0; n < 200 && found < 12; n++)
                for (int hr = -3; hr <= 3; hr++)
                {
                    double ut = 2048000.0 + n * solarDay + hr * 3600.0;
                    for (int hemi = 0; hemi < 2; hemi++)
                        for (int slot = 0; slot < WeatherGenerator.SlotsPerHemisphere; slot++)
                        {
                            double lat, lon, L, wind, rh, amp, decay;
                            if (!g.SystemHead(hemi, slot, ut, out lat, out lon, out L, out wind, out rh, out amp, out decay)) continue;
                            // (a strong cloud and not in decay: the first choice, 2091302, was a dying system, wound up but nearly clear)
                            if (amp < 0.6 || decay > 0.3) continue;
                            double east = (lon - siteLon) * 180.0 / Math.PI;
                            east -= 360.0 * Math.Floor((east + 180.0) / 360.0);
                            double latDeg = lat * 180.0 / Math.PI;
                            // in the far views' disc (east of the site, not at the limb), wound up at least 1.5 turns' worth and a large head (12 texels and more)
                            double texel = 2.0 * Math.PI * 600000.0 / 512.0;
                            if (east < 10.0 || east > 45.0 || Math.Abs(latDeg) > 55.0 || wind < 1.5 * Math.PI || rh < 12.0 * texel) continue;
                            TestContext.WriteLine("ut " + ut.ToString("0") + ": hemisphere " + hemi + " slot " + slot + " at lat " + latDeg.ToString("F1") + ", " + east.ToString("F1")
                                + " deg east of the site (lon " + (lon * 180.0 / Math.PI).ToString("F1") + "), amp " + amp.ToString("F2") + ", L " + (L / 1000.0).ToString("F0") + " km, winding " + (wind / Math.PI).ToString("F2") + " pi, head " + (rh / texel).ToString("F1") + " texels");
                            found++;
                        }
                }
            TestContext.WriteLine("candidates: " + found);
        }
    }
}
