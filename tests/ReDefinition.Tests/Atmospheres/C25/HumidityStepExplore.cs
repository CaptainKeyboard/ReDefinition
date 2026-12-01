using System;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.C25
{
    // 12-01 (PRUEFPROTOKOLL 523): the low level's humidity at texel 83182 changed by 0.104 in 10 s of UT with the templates' envelope at 1.2
    // (SkyColumnTests.TheSkyMapsLeaveTheOtherMapsAsTheyWereAndAreSmoothInSpaceAndTime): the sample's parts at both times, to find what jumps.
    [TestClass]
    public class HumidityStepExplore
    {
        public TestContext TestContext { get; set; }

        [TestMethod, TestCategory("Explore")]
        public void TheLowHumidityStepsPartsAtTheTexel()
        {
            // STEP_ENVELOPE=<share>: the templates' envelope share for this measure (set before the field is built; restored at the end)
            double envelopeBefore = AtmoSim.Core.SynopticTemplate.EnvelopeShareDefault;
            string envText = Environment.GetEnvironmentVariable("STEP_ENVELOPE");
            if (!string.IsNullOrEmpty(envText)) AtmoSim.Core.SynopticTemplate.EnvelopeShareDefault = double.Parse(envText, System.Globalization.CultureInfo.InvariantCulture);
            try { Measure(); } finally { AtmoSim.Core.SynopticTemplate.EnvelopeShareDefault = envelopeBefore; }
        }

        private void Measure()
        {
            GeneratorField field = FieldFixture.Field();
            WeatherGenerator g = field.StateOf(FieldFixture.BodyIndex).Generator;
            const int W = 512, H = 256;
            string texText = Environment.GetEnvironmentVariable("STEP_TEXEL");
            int texel = string.IsNullOrEmpty(texText) ? 83182 : int.Parse(texText);
            int row = texel / W, col = texel % W;
            double lat = (90.0 - (row + 0.5) * 180.0 / H) * Math.PI / 180.0, lon = (-180.0 + (col + 0.5) * 360.0 / W) * Math.PI / 180.0;
            foreach (double ut in new[] { 4.0e6, 4.0e6 + 5.0, 4.0e6 + 10.0 })
            {
                Weather w;
                g.Sample(lat, lon, 0.0, ut, out w, true);
                SkyColumn c;
                SkyColumn.Derive(g.Body, ref w, out c);
                TestContext.WriteLine("ut " + ut + ": rh low " + c.RhLow.ToString("F4") + ", level low " + w.LevelLow.ToString("F4") + " mid " + w.LevelMid.ToString("F4")
                    + ", descent " + w.Descent01.ToString("F4") + ", rain sheet " + w.RainSheet01.ToString("F4") + ", precip " + w.PrecipMmH.ToString("F4") + ", uplift "
                    + w.Uplift.ToString("F4") + ", cover " + w.Coverage.ToString("F4") + ", lift sat " + w.LiftSat01.ToString("F4")
                    + ", ascent low " + w.AscentLow.ToString("F4") + " mid " + w.AscentMid.ToString("F4"));
                var parts = new double[64];
                g.DebugTemplateAscents(lat, lon, ut, parts);
                var sb = new System.Text.StringBuilder();
                for (int k = 0; k < parts.Length; k++) if (parts[k] > 1e-3) sb.Append(k + ":" + parts[k].ToString("F4") + " ");
                TestContext.WriteLine("   templates' low ascent (uncut): " + sb);
                // the spatial slope: the same templates 1 km east, west, north and south at the same time (advection at 25 m/s moves 125 m in 5 s)
                double dLat = 1000.0 / g.Body.RadiusM, dLon = dLat / Math.Cos(lat);
                foreach (var d in new[] { (dLat, 0.0, "N"), (-dLat, 0.0, "S"), (0.0, dLon, "E"), (0.0, -dLon, "W") })
                {
                    var q = new double[64];
                    g.DebugTemplateAscents(lat + d.Item1, lon + d.Item2, ut, q);
                    var sq = new System.Text.StringBuilder();
                    for (int k = 0; k < q.Length; k++) if (q[k] > 1e-3) sq.Append(k + ":" + q[k].ToString("F4") + " ");
                    TestContext.WriteLine("   1 km " + d.Item3 + ": " + sq);
                }
            }
        }
    }
}
