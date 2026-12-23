using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.T07
{
    // The switches of the wet overlay and the droplets (T08) and of the lightning (T07) have a key, a help text, a contract row and a matrix rendering, and they
    // are off where they are a quality or cost change.
    [TestClass]
    public class EffectSwitchTests
    {
        private static readonly string[] EffectKeys =
        {
            "wetSurfaces", "windowDroplets", "lightning", "lightningMaxPerSecond", "lightningBrightness", "lightningBolts", "lightningTerrainLight",
            "lightningCloudFlash", "lightningThunder", "lightningRealisticDelay"
        };

        private static Func<string, double> Defaults(params object[] pairs)
        {
            var overrides = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < pairs.Length; i += 2) overrides[(string)pairs[i]] = Convert.ToDouble(pairs[i + 1]);
            return key =>
            {
                double value;
                if (overrides.TryGetValue(key, out value)) return value;
                SettingDef def = AtmospheresSettings.Definition(key);
                return def.Kind == SettingKind.Text ? 0.0 : def.Default;
            };
        }

        [TestCleanup]
        public void Clean()
        {
            LightningSwitches.Reset();
        }

        [TestMethod]
        public void EveryKeyHasAHelpTextAContractRowAndAMatrixRendering()
        {
            string root = RepoRoot.Root("src", "ReDefinition.csproj");
            string contract = File.ReadAllText(Path.Combine(root, "src", "Atmospheres", "CONTRACT.md"));
            string matrix = File.ReadAllText(Path.Combine(root, "tools", "benchmark_matrix.json"));
            var gaps = new List<string>();
            foreach (string key in EffectKeys)
            {
                SettingDef def = AtmospheresSettings.Definition(key);
                Assert.IsNotNull(def, key);
                if (SettingHelp.For(key).Length < 40) gaps.Add(key + " (help)");
                if (!Regex.IsMatch(contract, @"^\| `" + key + @"` \|", RegexOptions.Multiline)) gaps.Add(key + " (contract)");
                if (!Regex.IsMatch(matrix, "\"id\": \"weather-" + key + "\"")) gaps.Add(key + " (matrix id)");
                if (matrix.IndexOf("\"atmo." + key + "\": \"", StringComparison.Ordinal) < 0) gaps.Add(key + " (matrix key)");
            }
            Assert.AreEqual(0, gaps.Count, string.Join(", ", gaps));
        }

        [TestMethod]
        public void TheQualityAndCostSwitchesAreOffByDefault()
        {
            foreach (string key in new[] { "wetSurfaces", "windowDroplets", "lightning" })
                Assert.AreEqual(0.0, AtmospheresSettings.Definition(key).Default, key + " waits for the owner's agreement");
        }

        [TestMethod]
        public void TheLightningKeysReachTheSwitchesUnlessAProbeHoldsThem()
        {
            LightningSwitches.Apply(Defaults());
            Assert.IsFalse(LightningSwitches.Enabled, "lightning is off by default");
            LightningSwitches.Apply(Defaults("lightning", 1, "lightningMaxPerSecond", 2, "lightningBrightness", 0.5, "lightningBolts", 0, "lightningThunder", 0,
                "lightningRealisticDelay", 0));
            Assert.IsTrue(LightningSwitches.Enabled);
            Assert.AreEqual(2, LightningSwitches.MaxBumpsPerSecond);
            Assert.AreEqual(0.5f, LightningSwitches.Brightness, 1e-6f);
            Assert.IsFalse(LightningSwitches.Bolts);
            Assert.IsFalse(LightningSwitches.Thunder);
            Assert.IsFalse(LightningSwitches.ThunderSettings.RealisticDelay);
            Assert.IsTrue(LightningSwitches.TerrainLight);
            Assert.IsTrue(LightningSwitches.CloudFlash);

            LightningSwitches.Reset();
            LightningSwitches.Manual = true;
            LightningSwitches.Enabled = true;
            LightningSwitches.Apply(Defaults());
            Assert.IsTrue(LightningSwitches.Enabled, "a probe's fields are left alone");
        }

        [TestMethod]
        public void TheLightningGreyReasonHangsOnTheLightningSwitch()
        {
            WindowEnvironment env = WindowEnvironment.Alone();
            RowState off = Dependencies.Evaluate(AtmospheresSettings.Definition("lightningBolts"), Defaults("weatherEffects", 1), env);
            Assert.IsFalse(off.Enabled);
            Assert.AreEqual(AtmospheresSettings.GreyReasons.NeedsLightning, off.ReasonId);
            Assert.IsTrue(Dependencies.Evaluate(AtmospheresSettings.Definition("lightningBolts"), Defaults("weatherEffects", 1, "lightning", 1), env).Enabled);
        }
    }
}
