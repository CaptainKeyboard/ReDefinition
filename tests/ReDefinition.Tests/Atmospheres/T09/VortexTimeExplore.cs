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

        // 1a's acceptance means (konzepte/1a.md section 6.3 and 6.4) on the game's Kerbin over 12 times a day and a half apart: C_total global, ocean and land, by zone,
        // and the levels' fractions (12-01, PRUEFPROTOKOLL 519: C_total 0.325 against 0.60-0.70)
        [TestMethod, TestCategory("Explore")]
        public void TheCoverBudgetsMeans()
        {
            BodyClimate climate;
            GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
            WeatherGenerator g = field.StateOf(FieldFixture.BodyIndex).Generator;
            // COVER_R0=<low>,<mid>,<high> (and COVER_RHC=<low>,<mid>,<high>): the budget's coefficients for a calibration measure
            string r0Text = Environment.GetEnvironmentVariable("COVER_R0"), rhcText = Environment.GetEnvironmentVariable("COVER_RHC");
            if (!string.IsNullOrEmpty(r0Text) || !string.IsNullOrEmpty(rhcText))
            {
                BodyParams p = field.StateOf(FieldFixture.BodyIndex).Parameters.Clone();
                var k = p.Cover;
                if (!string.IsNullOrEmpty(r0Text))
                {
                    string[] v = r0Text.Split(',');
                    k.R0Low = double.Parse(v[0], System.Globalization.CultureInfo.InvariantCulture); k.R0Mid = double.Parse(v[1], System.Globalization.CultureInfo.InvariantCulture);
                    k.R0High = double.Parse(v[2], System.Globalization.CultureInfo.InvariantCulture);
                }
                if (!string.IsNullOrEmpty(rhcText))
                {
                    string[] v = rhcText.Split(',');
                    k.RhcLow = double.Parse(v[0], System.Globalization.CultureInfo.InvariantCulture); k.RhcMid = double.Parse(v[1], System.Globalization.CultureInfo.InvariantCulture);
                    k.RhcHigh = double.Parse(v[2], System.Globalization.CultureInfo.InvariantCulture);
                }
                p.Cover = k;
                g = new WeatherGenerator(p, field.StateOf(FieldFixture.BodyIndex).Seed);
            }
            double rainSum = 0;
            // COVER_ENVELOPE=<share>: the templates' broad weak ascent (SynopticTemplate.EnvelopeShareDefault), restored after the measure
            string envText = Environment.GetEnvironmentVariable("COVER_ENVELOPE");
            double envKeep = SynopticTemplate.EnvelopeShareDefault, rainKeep = SynopticTemplate.EnvelopeRainShare;
            if (!string.IsNullOrEmpty(envText)) SynopticTemplate.EnvelopeShareDefault = double.Parse(envText, System.Globalization.CultureInfo.InvariantCulture);
            string envRainText = Environment.GetEnvironmentVariable("COVER_ENVRAIN");
            if (!string.IsNullOrEmpty(envRainText)) SynopticTemplate.EnvelopeRainShare = double.Parse(envRainText, System.Globalization.CultureInfo.InvariantCulture);
            // COVER_CONTRAST=<c>: the envelope's texture contrast (SynopticTemplate.TextureContrast)
            double contrastKeep = SynopticTemplate.TextureContrast;
            string contrastText = Environment.GetEnvironmentVariable("COVER_CONTRAST");
            if (!string.IsNullOrEmpty(contrastText)) SynopticTemplate.TextureContrast = double.Parse(contrastText, System.Globalization.CultureInfo.InvariantCulture);
            try { MeasureCover(g, TestContext); }
            finally { SynopticTemplate.EnvelopeShareDefault = envKeep; SynopticTemplate.EnvelopeRainShare = rainKeep; SynopticTemplate.TextureContrast = contrastKeep; }
        }

        private static void MeasureCover(WeatherGenerator g, TestContext tc)
        {
            double rainSum = 0;
            double[] edges = { -90, -60, -35, -15, 15, 35, 60, 90 };
            var zc = new double[7]; var zw = new double[7];
            var hist = new double[10]; double histW = 0;
            var zo = new double[7]; var zr = new double[7];
            var bo = new double[18]; var br = new double[18]; var bc = new double[18]; var bw = new double[18]; var bv = new double[18];
            var bl = new double[18]; var bm = new double[18]; var bh = new double[18]; var bu = new double[18];
            var bsl = new double[18]; var bsc = new double[18];
            double all = 0, cov = 0, ocW = 0, ocC = 0, laW = 0, laC = 0, lo = 0, mi = 0, hi = 0, cu = 0, op = 0;
            for (int k = 0; k < 12; k++)
            {
                double ut = 1486800.0 + k * 129600.0;
                for (int j = 0; j < 64; j++)
                {
                    double latDeg = 90.0 - (j + 0.5) * 180.0 / 64, lat = latDeg * Math.PI / 180.0, wgt = Math.Cos(lat);
                    int z = 0; while (z < 6 && latDeg > edges[z + 1]) z++;
                    for (int i = 0; i < 128; i++)
                    {
                        Weather w;
                        g.Sample(lat, (-180.0 + (i + 0.5) * 360.0 / 128) * Math.PI / 180.0, 0.0, ut, out w, true);
                        all += wgt; cov += wgt * w.Coverage; op += wgt * w.CoverOpaque;
                        if (w.PrecipMmH > 0.1) rainSum += wgt;
                        lo += wgt * w.LevelLow; mi += wgt * w.LevelMid; hi += wgt * w.LevelHigh; cu += wgt * w.CumuliformFraction;
                        ocW += wgt * w.OceanFraction; ocC += wgt * w.OceanFraction * w.Coverage;
                        laW += wgt * (1 - w.OceanFraction); laC += wgt * (1 - w.OceanFraction) * w.Coverage;
                        zc[z] += wgt * w.Coverage; zw[z] += wgt;
                        if (w.OceanFraction > 0.5) { zo[z] += wgt; if (w.PrecipMmH > 0.1) zr[z] += wgt; }
                        int b10 = Math.Min(17, (int)((latDeg + 90.0) / 10.0));
                        if (w.OceanFraction > 0.5) { bo[b10] += wgt; if (w.PrecipMmH > 0.1) { br[b10] += wgt; if (w.ConvectiveShare > 0.5) bv[b10] += wgt; } }
                        bc[b10] += wgt * w.Coverage; bw[b10] += wgt;
                        bl[b10] += wgt * w.LevelLow; bm[b10] += wgt * w.LevelMid; bh[b10] += wgt * w.LevelHigh; bu[b10] += wgt * w.CumuliformFraction;
                        if (w.OceanFraction > 0.5) { bsl[b10] += wgt * w.LevelLow; bsc[b10] += wgt * w.Coverage; }
                        if (Math.Abs(latDeg) > 35.0 && Math.Abs(latDeg) < 60.0) { hist[Math.Min(9, (int)(w.Coverage * 10.0))] += wgt; histW += wgt; }
                    }
                }
            }
            var zones = new System.Text.StringBuilder();
            for (int z = 0; z < 7; z++) zones.Append(edges[z] + ".." + edges[z + 1] + ": " + (zc[z] / zw[z]).ToString("F2") + "  ");
            tc.WriteLine("C_total " + (cov / all).ToString("F3") + " (opaque " + (op / all).ToString("F3") + "), ocean " + (ocC / ocW).ToString("F3") + ", land " + (laC / laW).ToString("F3")
                + "; levels low " + (lo / all).ToString("F3") + ", middle " + (mi / all).ToString("F3") + ", high " + (hi / all).ToString("F3") + ", cumuliform " + (cu / all).ToString("F3"));
            tc.WriteLine("by zone: " + zones + "; rain share " + (rainSum / all).ToString("F3"));
            var hs = new System.Text.StringBuilder();
            for (int b = 0; b < 10; b++) hs.Append((hist[b] / histW).ToString("F2") + " ");
            tc.WriteLine("storm tracks (35-60) C_total histogram by tenths: " + hs);
            var rz = new System.Text.StringBuilder();
            double ro = 0, rr = 0;
            for (int z = 0; z < 7; z++) { rz.Append(edges[z] + ".." + edges[z + 1] + ": " + (zo[z] > 0 ? zr[z] / zo[z] : 0).ToString("F3") + "  "); ro += zo[z]; rr += zr[z]; }
            var bands = new System.Text.StringBuilder();
            for (int q = 0; q < 18; q++) bands.Append((q * 10 - 90) + ": " + (bo[q] > 0 ? br[q] / bo[q] : 0).ToString("F2") + "/" + (bw[q] > 0 ? bc[q] / bw[q] : 0).ToString("F2") + "  ");
            tc.WriteLine("by 10 degrees from 90 S (sea rain frequency / all-surface cover): " + bands);
            var conv = new System.Text.StringBuilder();
            for (int q = 0; q < 18; q++) conv.Append((q * 10 - 90) + ": " + (bo[q] > 0 ? bv[q] / bo[q] : 0).ToString("F2") + "  ");
            tc.WriteLine("by 10 degrees, the sea's convective rain frequency (convective share > 0.5): " + conv);
            var lev = new System.Text.StringBuilder();
            for (int q = 0; q < 18; q++)
                lev.Append((q * 10 - 90) + ": " + (bl[q] / bw[q]).ToString("F2") + "/" + (bm[q] / bw[q]).ToString("F2") + "/" + (bh[q] / bw[q]).ToString("F2") + "/" + (bu[q] / bw[q]).ToString("F2") + "  ");
            tc.WriteLine("by 10 degrees, low / middle / high / cumuliform: " + lev);
            var sea = new System.Text.StringBuilder();
            for (int q = 0; q < 18; q++) sea.Append((q * 10 - 90) + ": " + (bo[q] > 0 ? bsl[q] / bo[q] : 0).ToString("F2") + "/" + (bo[q] > 0 ? bsc[q] / bo[q] : 0).ToString("F2") + "  ");
            tc.WriteLine("by 10 degrees over the sea, low / total: " + sea);
            tc.WriteLine("rain frequency over the sea (> 0.1 mm/h) by zone: " + rz + "; all the sea " + (rr / ro).ToString("F3") + " (Ellis et al. 2009: 0.109, rain alone 0.087; above 0.2 in the ITCZ and poleward of 40)");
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
            // the game's sun phase for Kerbin (measured 12-01, the probe's log: -90.1 degrees; the fixture has no game to read it from)
            {
                BodyParams p = field.StateOf(FieldFixture.BodyIndex).Parameters.Clone();
                p.SunLonOffsetRad = -90.1 * Math.PI / 180.0;
                g = new WeatherGenerator(p, field.StateOf(FieldFixture.BodyIndex).Seed);
            }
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
