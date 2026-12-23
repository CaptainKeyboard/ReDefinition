using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.GameWeather
{
    // THE WEATHER HOST (WeatherHost, taken out of the dome field's S0FieldHost). The game path is not run here; checked is what holds without the
    // engine: it names nothing of the dome field, and switched off it does no work and tells its reader before it releases anything.
    [TestClass]
    public class WeatherHostTests
    {
        private sealed class Reader : IWeatherReader
        {
            internal int Ends, Rebuilt;
            public bool HasFront { get { return false; } }
            public bool WantsNextAtOnce { get { return true; } }
            public bool ShowsWarpTier { get { return false; } }
            public void KeyframesRebuilt(bool forced) { Rebuilt++; }
            public void SourceEnds() { Ends++; }
            public I11Force OvercastDeck() { return null; }
        }

        [TestMethod]
        public void ItsSourcesNameNothingOfTheDomeField()
        {
            string root = Path.Combine(P17I1LayoutTests.RepoRoot(), "src", "Atmospheres");
            var files = new List<string>();
            // the host and what makes its keyframes (the regime pass, the warp tier)
            foreach (string dir in new[] { "GameWeather", "Regime" }) files.AddRange(Directory.GetFiles(Path.Combine(root, dir), "*.cs"));
            Assert.IsTrue(files.Count > 11, files.Count + " files");
            var old = new Regex(@"\b(DensityField|CloudRender|MarchLibrary|FieldQuery|FieldHost\w*|FieldChain\w*|CoverUnion|StubPlace|StubI1|DensityFieldSlice)\b|\bSites\.");
            foreach (string f in files)
            {
                string code = Regex.Replace(File.ReadAllText(f), @"//[^\n]*", "");
                Match m = old.Match(code);
                Assert.IsFalse(m.Success, Path.GetFileName(f) + " names " + m.Value);
            }
        }

        [TestMethod]
        public void OffItRunsNothingAndEndsItsReaderFirst()
        {
            Action<string> say = AtmospheresLog.SayLine;
            AtmospheresLog.SayLine = s => { };
            try
            {
                var reader = new Reader();
                var host = new WeatherHost(reader);
                host.BeginTick(false);
                host.EndTick(false, false, false);
                Assert.IsFalse(host.Runs || host.Starting || host.Tried);
                Assert.AreEqual(WeatherHost.BodyState.None, host.State);
                Assert.IsFalse(host.BracketsAt(0.0), "no generator, no bracket");
                Assert.IsFalse(host.Holds(false, 0, 1, 0.0, 1.0, null, null));
                Assert.AreEqual(0, reader.Ends);
                host.Release("off");
                Assert.AreEqual(1, reader.Ends);
                Assert.AreEqual(0, reader.Rebuilt);
                Assert.IsFalse(host.Runs || host.Starting || host.Tried);
            }
            finally
            {
                AtmospheresLog.SayLine = say;
            }
        }
    }
}
