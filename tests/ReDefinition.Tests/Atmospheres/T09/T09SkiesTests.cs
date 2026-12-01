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
            // (items 1a + 1b, 12-01: the near skies' times chosen again at the Space Centre on the new weather, PRUEFPROTOKOLL 466: standard 2004800, dense 2285600,
            // storm 1940000; 1486800 had 0.29 drawn cover against the check's 0.40; again after step 3b's tropical systems: standard 2048000 (cover 0.64, dry),
            // dense 2328800 (closed, 6.4 mm/h stratiform)); then with the probe save's seed 664216370 and Kerbin's parsed climate (the earlier scans used seed 1,
            // PRUEFPROTOKOLL 471): dense 2004800 (closed, 4.9 mm/h), storm 2188400 (7.1 mm/h convective, reach 0.63); the standard sky passed at 2048000
            // (the storm at 2188400 stood at night, sun -38.9 degrees, and 2395400 at 68.9 degrees, out of the probe's band: 3301200, a whole number of
            // 21600 s solar days after 1486800 (the sun at its 45.5 degrees), 5.4 mm/h convective, reach 0.42)
            // (the space sky at 2048000 since 12-01: at 1486800 the Space Centre's sky had 0.17 cover, below the probe's "the sky is covered" check)
            // (the space sky at 1983600 since 12-01 07:4x: after 5a step 1's day the Space Centre's cover at 2048000 was 0.28; 1983600 = 1486800 + 23 days, the same sun,
            // cover 0.85, MapSkySearchExplore, PRUEFPROTOKOLL 483)
            CollectionAssert.AreEqual(new[] { "2048000", "2004800", "3301200", "1983600" }, skies.Select(s => s.Args[1]).ToArray());
            Assert.IsTrue(skies[3].Args.Contains("-t09FarViews") && skies.Take(3).All(s => s.Args.Contains("-t09DrawnCover")));
        }
    }
}
