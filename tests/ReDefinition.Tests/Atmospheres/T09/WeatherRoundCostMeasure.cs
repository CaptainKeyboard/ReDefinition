using System;
using System.Diagnostics;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Tests.Atmospheres.C25;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // Item 9 step 3 (12-01): the weather round of the game's Kerbin (the shipped cfg's parameters) at the gate's time, timed, with the convective systems on
    // and off: the gate's map did not settle in the game after step 3.
    [TestClass]
    public class WeatherRoundCostMeasure
    {
        public TestContext TestContext { get; set; }

        [TestMethod, TestCategory("Explore")]
        public void TheWeatherRoundOfTheGamesKerbinIsTimed()
        {
            BodyClimate climate;
            GeneratorField field = SkyMapsExplore.KerbinField(664216370, out climate);
            GeneratorState s = field.StateOf(FieldFixture.BodyIndex);
            Assert.IsNotNull(s);
            BodyParams p = s.Parameters;
            TestContext.WriteLine("ConvSystemShare " + p.ConvSystemShare + ", RowDepths " + p.ConvSystemRowDepths + ", TropopauseM " + p.TropopauseM + ", RadiusM " + p.RadiusM
                + ", BucketS " + p.ConvSystemBucketS + ", ItczLift " + p.ItczLift);
            foreach (double ut in new[] { 1450463.0, 2048041.0 })
            {
                var into = new GeneratorMaps.Weather2D();
                into.EnsureSky();
                into.EnsureFlow();
                var sw = Stopwatch.StartNew();
                bool ok = GeneratorMaps.RenderWeather(s, ut, into);
                TestContext.WriteLine("ut " + ut + ": " + sw.ElapsedMilliseconds + " ms, ok " + ok);
                var list = new System.Collections.Generic.List<ConvectiveSystem>();
                s.Generator.Systems(ut, list);
                TestContext.WriteLine("  systems alive " + list.Count);
            }
        }
    }
}
