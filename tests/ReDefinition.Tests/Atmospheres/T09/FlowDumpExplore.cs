using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Core;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // A measurement run for the concept (AKTUELLER-PLAN A8, PRUEFPROTOKOLL 639): the weather generator's own flow and cover of one time as raw float32 maps (512 x 256,
    // row 0 as the generator stores it), so that the offline try of the large weather's pattern (a field wound up by the flow, .local/work/von-null/scripts/synop1.py) can use
    // the generator's flow instead of a toy one. It runs only when FLOWDUMP_OUT names a directory. Nothing here is product code.
    [TestClass]
    public class FlowDumpExplore
    {
        [TestMethod, TestCategory("Explore")]
        public void DumpTheFlowOfOneTime()
        {
            string folder = Environment.GetEnvironmentVariable("FLOWDUMP_OUT");
            if (string.IsNullOrEmpty(folder)) Assert.Inconclusive("A measurement run: it runs only when FLOWDUMP_OUT is set.");
            Directory.CreateDirectory(folder);
            // FLOWDUMP_BODY=second: the second body of the P1 tests (FieldFixture.SecondFacts) instead of the home planet
            bool second = Environment.GetEnvironmentVariable("FLOWDUMP_BODY") == "second";
            GeneratorField field = second ? FieldFixture.SecondField(1) : FieldFixture.Field(1);
            int body = FieldFixture.BodyIndex;
            double day = second ? FieldFixture.SecondFacts().DaySeconds : TypeMixFixture.Day;
            File.WriteAllText(Path.Combine(folder, "meta.txt"), "day " + day.ToString(System.Globalization.CultureInfo.InvariantCulture) + " second " + second);
            var kinds = new[] { WeatherMapKind.Coverage, WeatherMapKind.FlowLowEast, WeatherMapKind.FlowLowNorth, WeatherMapKind.FlowMidEast, WeatherMapKind.FlowMidNorth, WeatherMapKind.FlowHighEast, WeatherMapKind.FlowHighNorth };
            // FLOWDUMP_SKY=1: only the sky's maps of the newest time (what a regime could be read from)
            if (Environment.GetEnvironmentVariable("FLOWDUMP_SKY") == "1")
            {
                var sky = new[] { WeatherMapKind.Coverage, WeatherMapKind.Precipitation, WeatherMapKind.Humidity, WeatherMapKind.HumidityLow, WeatherMapKind.HumidityMid, WeatherMapKind.HumidityHigh, WeatherMapKind.Uplift, WeatherMapKind.Descent, WeatherMapKind.Instability, WeatherMapKind.ConvectiveAmount, WeatherMapKind.StratiformAmount, WeatherMapKind.LowStratiformAmount, WeatherMapKind.ConvectiveBase, WeatherMapKind.ConvectiveTop, WeatherMapKind.StableShare, WeatherMapKind.CellReach };
                var m = new WeatherMap();
                foreach (WeatherMapKind kind in sky) field.GetMap(body, kind, 3.0e6, m);
                field.Maps.RenderNow(body, 3.0e6);
                foreach (WeatherMapKind kind in sky)
                {
                    if (!field.GetMap(body, kind, 3.0e6, m)) continue;
                    var bytes = new byte[m.Values.Length * 4];
                    Buffer.BlockCopy(m.Values, 0, bytes, 0, bytes.Length);
                    File.WriteAllBytes(Path.Combine(folder, "sky_" + kind + ".f32"), bytes);
                }
                return;
            }
            // twelve days back, a quarter of a day apart: the flow's change is what winds a field
            for (int k = 0; k < 49; k++)
            {
                double ut = 3.0e6 - k * day / 4.0;
                var map = new WeatherMap();
                foreach (WeatherMapKind kind in kinds) field.GetMap(body, kind, ut, map);   // the first ask says what is wanted
                field.Maps.RenderNow(body, ut);
                foreach (WeatherMapKind kind in kinds)
                {
                    // the cover of every time too (its mean over the twelve days is the smooth, calibrated amount of PRUEFPROTOKOLL 702), unless FLOWDUMP_COVERONCE=1
                    if (kind == WeatherMapKind.Coverage && k > 0 && Environment.GetEnvironmentVariable("FLOWDUMP_COVERONCE") == "1") continue;
                    Assert.IsTrue(field.GetMap(body, kind, ut, map), kind + " at step " + k);
                    var bytes = new byte[map.Values.Length * 4];
                    Buffer.BlockCopy(map.Values, 0, bytes, 0, bytes.Length);
                    File.WriteAllBytes(Path.Combine(folder, "t" + k + "_" + kind + ".f32"), bytes);
                }
            }
        }
    }
}
