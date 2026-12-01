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
            string utText = Environment.GetEnvironmentVariable("SKYMAPS_UTS");
            double[] uts = string.IsNullOrEmpty(utText) ? new[] { 1450463.0, 2048041.0 }
                : Array.ConvertAll(utText.Split(','), x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture));
            foreach (double ut in uts)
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
                // item 9 step 4.2: the tower maps (SKYMAPS_OUT: written as bytes, 512 x 256, row 0 north)
                double sum = 0.0; int touched = 0; float most = 0f, weightMax = 0f;
                for (int i = 0; i < into.TowerShare.Length; i++)
                {
                    sum += into.TowerShare[i];
                    if (into.TowerShare[i] > 0f) touched++;
                    most = Math.Max(most, into.TowerShare[i]);
                    weightMax = Math.Max(weightMax, into.SystemWeight[i]);
                }
                TestContext.WriteLine("  tower texels " + touched + ", summed share " + sum.ToString("F1") + ", largest " + most.ToString("F2") + ", largest weight " + weightMax.ToString("F2"));
                string folder = Environment.GetEnvironmentVariable("SKYMAPS_OUT");
                if (!string.IsNullOrEmpty(folder))
                {
                    System.IO.Directory.CreateDirectory(folder);
                    foreach (var pair in new[] { Tuple.Create("towers", into.TowerShare), Tuple.Create("stage", into.TowerStage), Tuple.Create("weight", into.SystemWeight), Tuple.Create("cumuliform", into.ConvectiveAmount), Tuple.Create("reach", into.CellReach),
                        Tuple.Create("descent", into.Descent), Tuple.Create("levelLow", into.LevelLow), Tuple.Create("levelMid", into.LevelMid), Tuple.Create("levelHigh", into.LevelHigh),
                        Tuple.Create("coverage", into.Coverage) })
                    {
                        var bytes = new byte[pair.Item2.Length];
                        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)Math.Round(255.0 * Math.Max(0f, Math.Min(1f, pair.Item2[i])));
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, "u" + (long)ut + "-" + pair.Item1 + ".u8"), bytes);
                    }
                }
            }
        }
    }
}
