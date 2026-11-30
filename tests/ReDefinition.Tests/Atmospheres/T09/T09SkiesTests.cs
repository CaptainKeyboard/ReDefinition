using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // THE FPS GATE IN ONE START (the owner 2026-11-29: one KSP start per test, everything switched in it): the probe's -t09Skies list and the series' gate start.
    [TestClass]
    public class T09SkiesTests
    {
        [TestMethod]
        public void TheSkyListGivesEachSkyItsTimeItsViewsAndItsVariants()
        {
            List<T09Probe.Sky> skies = T09Probe.ParseSkies("standard@1486800@near@plain+plain2;space@1486800@far@plain+airoff+plain2");
            Assert.AreEqual(2, skies.Count);
            Assert.AreEqual("standard", skies[0].Name);
            CollectionAssert.AreEqual(new[] { "-t09Ut", "1486800", "-t09DrawnCover", "-t09DrawnMin", "0.4" }, skies[0].Args);
            CollectionAssert.AreEqual(new[] { "plain", "plain2" }, skies[0].Variants);
            CollectionAssert.AreEqual(new[] { "-t09Ut", "1486800", "-t09FarViews" }, skies[1].Args);
            CollectionAssert.AreEqual(new[] { "plain", "airoff", "plain2" }, skies[1].Variants);
        }

        [TestMethod]
        public void AMalformedSkyListIsRefused()
        {
            Assert.IsNull(T09Probe.ParseSkies("standard@1486800@near"));
            Assert.IsNull(T09Probe.ParseSkies("standard@x@near@plain"));
            Assert.IsNull(T09Probe.ParseSkies("standard@1486800@low@plain"));
            Assert.IsNull(T09Probe.ParseSkies("standard@1486800@near@plain+"));
            Assert.AreEqual(0, T09Probe.ParseSkies("").Count);
        }

        // The gate's start holds the four skies the former four starts held (their times and views), in one start.
        [TestMethod]
        public void TheGateStartRunsTheFourSkiesInOneStart()
        {
            string text = File.ReadAllText(Path.Combine(RepoRoot.Root("tests", "series", "K-T2.json"), "tests", "series", "K-T2.json"));
            Match m = Regex.Match(text, "\"id\": \"perfNpic2560dlssq48gate\".*?\"-t09Skies\", \"([^\"]+)\"", RegexOptions.Singleline);
            Assert.IsTrue(m.Success, "the gate start and its -t09Skies");
            List<T09Probe.Sky> skies = T09Probe.ParseSkies(m.Groups[1].Value);
            CollectionAssert.AreEqual(new[] { "standard", "dense", "storm", "space" }, skies.Select(s => s.Name).ToArray());
            // the storm's time since WOLKEN-KONZEPT F1-D8's weather (the former 3171600 put a low stratus over KSC; PRUEFPROTOKOLL 452)
            CollectionAssert.AreEqual(new[] { "1486800", "1767600", "2091600", "1486800" }, skies.Select(s => s.Args[1]).ToArray());
            Assert.IsTrue(skies[3].Args.Contains("-t09FarViews") && skies.Take(3).All(s => s.Args.Contains("-t09DrawnCover")));
        }
    }
}
