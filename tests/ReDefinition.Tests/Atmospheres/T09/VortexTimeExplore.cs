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

        // The planet's rain share over time (the generator's precipitation above 0.1 mm/h on a 128 x 64 grid, area-weighted), 60 times 7 hours apart: its mean,
        // its lowest and its spread (the Earth's is about 0.1 and steady, Trenberth and Zhang 2018)
        [TestMethod, TestCategory("Explore")]
        public void ThePlanetsRainShareOverTime()
        {
            BodyClimate climate;
            GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
            WeatherGenerator g = field.StateOf(FieldFixture.BodyIndex).Generator;
            // RAINSHARE_SLOTS=<n>: the same body with n template slots a hemisphere (a calibration measure)
            // RAINSHARE_SPACING=<s>: the occupancy's spacing (TemplateSpacing)
            string slotsText = Environment.GetEnvironmentVariable("RAINSHARE_SLOTS"), spacingText = Environment.GetEnvironmentVariable("RAINSHARE_SPACING");
            if (!string.IsNullOrEmpty(slotsText) || !string.IsNullOrEmpty(spacingText))
            {
                BodyParams p = field.StateOf(FieldFixture.BodyIndex).Parameters.Clone();
                if (!string.IsNullOrEmpty(slotsText)) p.TemplateSlots = int.Parse(slotsText);
                if (!string.IsNullOrEmpty(spacingText)) p.TemplateSpacing = double.Parse(spacingText, System.Globalization.CultureInfo.InvariantCulture);
                g = new WeatherGenerator(p, field.StateOf(FieldFixture.BodyIndex).Seed);
            }
            double sum = 0, sum2 = 0, lo = 1, hi = 0, coverSum = 0, tropSum = 0, midRain = 0, midDeck = 0, midDeckRain = 0; int n = 0;
            for (int k = 0; k < 60; k++)
            {
                double ut = 1450000.0 + k * 25200.0, rain = 0, all = 0, rainConv = 0, rainTrop = 0, allTrop = 0, allMid = 0, deckMid = 0, deckRainMid = 0, rainMid = 0;
                for (int j = 0; j < 64; j++)
                {
                    double lat = (90.0 - (j + 0.5) * 180.0 / 64) * Math.PI / 180.0, wgt = Math.Cos(lat);
                    for (int i = 0; i < 128; i++)
                    {
                        Weather w;
                        g.Sample(lat, (-180.0 + (i + 0.5) * 360.0 / 128) * Math.PI / 180.0, 0.0, ut, out w, true);
                        all += wgt;
                        bool tropics = Math.Abs(lat) < 20.0 * Math.PI / 180.0;
                        if (tropics) allTrop += wgt;
                        else
                        {
                            allMid += wgt;
                            if (w.LiftSat01 > 0.5) deckMid += wgt;
                            if (w.LiftSat01 > 0.5 && w.PrecipMmH > 0.1) deckRainMid += wgt;
                            if (w.PrecipMmH > 0.1) rainMid += wgt;
                        }
                        if (w.PrecipMmH > 0.1)
                        {
                            rain += wgt;
                            if (w.ConvectiveShare > 0.5) rainConv += wgt;
                            if (tropics) rainTrop += wgt;
                        }
                        coverSum += wgt * w.Coverage;
                    }
                }
                double share = rain / all;
                int active = 0; double ampSum = 0.0;
                for (int hemi = 0; hemi < 2; hemi++)
                    for (int slot = 0; slot < WeatherGenerator.SlotsPerHemisphere; slot++)
                    {
                        double la, lo2, L, wind, rh, amp, decay;
                        if (g.SystemHead(hemi, slot, ut, out la, out lo2, out L, out wind, out rh, out amp, out decay)) { active++; ampSum += amp; }
                    }
                int emptyN = 0, yieldN = 0, betweenN = 0; double wSum = 0.0;
                for (int hemi = 0; hemi < 2; hemi++)
                {
                    int sl, em, yi, be; double ws;
                    g.TemplateCensus(hemi, ut, out sl, out em, out yi, out be, out ws);
                    emptyN += em; yieldN += yi; betweenN += be; wSum += ws;
                }
                tropSum += rainTrop / allTrop;
                midRain += rainMid / allMid; midDeck += deckMid / allMid; midDeckRain += deckMid > 0 ? deckRainMid / deckMid : 0.0;
                TestContext.WriteLine("ut " + ut + ": rain share " + share.ToString("F3") + ", convective " + (rainConv / all).ToString("F3") + ", tropics' own " + (rainTrop / allTrop).ToString("F3") + ", systems " + active + ", amplitude sum " + ampSum.ToString("F2")
                    + ", empty " + emptyN + ", yielded " + yieldN + ", between " + betweenN + ", window sum " + wSum.ToString("F2"));
                sum += share; sum2 += share * share; n++;
                lo = Math.Min(lo, share); hi = Math.Max(hi, share);
            }
            double mean = sum / n, sd = Math.Sqrt(Math.Max(0.0, sum2 / n - mean * mean));
            TestContext.WriteLine("rain share over 60 times: mean " + mean.ToString("F3") + ", sd " + sd.ToString("F3") + ", lowest " + lo.ToString("F3") + ", highest " + hi.ToString("F3")
                + "; cover mean " + (coverSum / (n * 128.0 * 64.0 * 0.6366)).ToString("F3") + " (approx., area-weighted); the tropics' (|lat| < 20) own rain share "
                + (tropSum / n).ToString("F3") + "; the extratropics' rain share " + (midRain / n).ToString("F3") + ", closed deck " + (midDeck / n).ToString("F3")
                + ", of the closed deck raining " + (midDeckRain / n).ToString("F3"));
        }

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
            // the generator's sun against the game's light (12-01): the site was lit at 2048000, the head at 38.9 N, 50.4 W stood on the terminator at 2390813
            TestContext.WriteLine("check: sun sin at the site at 2048000 " + g.SunSinAt(siteLat, siteLon, 2048000.0).ToString("F2") + ", at 38.9 N 50.4 W at 2390813 "
                + g.SunSinAt(38.9 * Math.PI / 180.0, -50.4 * Math.PI / 180.0, 2390813.0).ToString("F2"));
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
                            // (in daylight at the head: the second choice, 2390813, stood on the terminator; the sun at least 35 degrees up)
                            double sunSin = g.SunSinAt(lat, lon, ut);
                            if (sunSin < 0.57) continue;
                            double east = (lon - siteLon) * 180.0 / Math.PI;
                            east -= 360.0 * Math.Floor((east + 180.0) / 360.0);
                            double latDeg = lat * 180.0 / Math.PI;
                            if (ut == 2390813.0 && hemi == 0 && slot == 4)
                                TestContext.WriteLine("check: the generator's sun at the 2390813 head (seen on the terminator in the game): sin " + g.SunSinAt(lat, lon, ut).ToString("F2"));
                            // in the far views' disc (east of the site, not at the limb), wound up at least 1.5 turns' worth and a large head (12 texels and more)
                            double texel = 2.0 * Math.PI * 600000.0 / 512.0;
                            if (Math.Abs(latDeg) > 55.0 || wind < 1.5 * Math.PI || rh < 12.0 * texel) continue;
                            TestContext.WriteLine("ut " + ut.ToString("0") + ": hemisphere " + hemi + " slot " + slot + " at lat " + latDeg.ToString("F1") + ", " + east.ToString("F1")
                                + " deg east of the site (lon " + (lon * 180.0 / Math.PI).ToString("F1") + "), amp " + amp.ToString("F2") + ", L " + (L / 1000.0).ToString("F0") + " km, winding " + (wind / Math.PI).ToString("F2") + " pi, head " + (rh / texel).ToString("F1") + " texels");
                            found++;
                        }
                }
            TestContext.WriteLine("candidates: " + found);
        }
    }
}
