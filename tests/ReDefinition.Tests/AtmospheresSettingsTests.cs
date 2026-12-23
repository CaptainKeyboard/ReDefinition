using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests
{
    // The settings of the atmospheres: one table gives every setting its key, default, range, tooltip, category, greyed-out reason and
    // profile row; every value is brought into its range or ignored, the file lists the keys of the table, and the file is made when it
    // is missing. (The comparison with the player guide returns when the documentation package rewrites the guide for the new keys.)
    [TestClass]
    public class AtmospheresSettingsTests
    {
        private static readonly Regex FileLine = new Regex(@"^[ \t]*(?<key>\w+)[ \t]*=[ \t]*(?<value>.*?)[ \t\r]*$", RegexOptions.Multiline);

        // The settings after reading a file with that one line, written out again as key to value.
        private static Dictionary<string, string> ReadBack(string line)
        {
            string folder = Path.Combine(Path.GetTempPath(), "atmospheres-table-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            ConfigNode saved = AtmospheresSettings.Snapshot();
            try
            {
                AtmospheresSettings.ResetToDefaults();
                string input = Path.Combine(folder, "in.cfg");
                File.WriteAllText(input, line + "\n");
                AtmospheresSettings.Read(input);
                string output = Path.Combine(folder, "out.cfg");
                AtmospheresSettings.Write(output);
                return Parse(File.ReadAllText(output));
            }
            finally
            {
                AtmospheresSettings.Restore(saved);
                Directory.Delete(folder, true);
            }
        }

        private static Dictionary<string, string> Parse(string text)
        {
            var values = new Dictionary<string, string>();
            foreach (Match m in FileLine.Matches(text)) values[m.Groups["key"].Value] = m.Groups["value"].Value;
            return values;
        }

        // The special cases: not-a-number and infinity, the seed's whole int range, the phase that wraps, bools, choices and texts. The plain clamps of every
        // number setting from both sides and a word that is no number are EveryNumberSettingIsBroughtIntoItsRangeFromBothSides.
        [DataTestMethod]
        [DataRow("yearLengthFactor", "NaN", "1")]
        [DataRow("yearLengthFactor", "Infinity", "1")]
        [DataRow("coverStrength", "NaN", "1")]
        [DataRow("heavyShare", "NaN", "1")]
        [DataRow("genSeed", "-7", "-7")]
        [DataRow("genSeed", "2147483647", "2147483647")]
        [DataRow("blizzardVisibilityM", "NaN", "60")]
        [DataRow("skyDimming", "NaN", "0.6")]
        [DataRow("lightCount", "NaN", "4")]
        [DataRow("orbitMapWidth", "NaN", "2048")]
        [DataRow("forceLevel", "NaN", "-1")]
        [DataRow("enabled", "maybe", "True")]
        [DataRow("weatherEffects", "0", "False")]
        [DataRow("weatherEffects", "True", "True")]
        [DataRow("audioDistantStorm", "True", "True")]
        [DataRow("cloudSource", "nonsense", "ReDefinition")]
        [DataRow("cloudSource", "Both", "Both")]
        [DataRow("cloudSource", "none", "None")]
        [DataRow("weatherCompose", "Host", "Host")]
        [DataRow("windSource", "Foreign", "Foreign")]
        [DataRow("vehicleCover", "Always", "Always")]
        [DataRow("seaIce", "Physical", "Physical")]
        [DataRow("alertMinLevel", "Blizzard", "Blizzard")]
        [DataRow("alertMinLevel", "None", "Heavy")]
        [DataRow("qualityTier", "Max", "Max")]
        [DataRow("alertSites", "Home;Pad", "Home;Pad")]
        public void EveryValueIsBroughtIntoItsRangeOrIgnored(string key, string input, string expected)
        {
            Dictionary<string, string> written = ReadBack(key + " = " + input);
            Assert.AreEqual(expected, written[key], key + " = " + input);
        }

        [TestMethod]
        public void EveryNumberSettingIsBroughtIntoItsRangeFromBothSides()
        {
            foreach (SettingDef def in AtmospheresSettings.Definitions.Where(d => d.Kind == SettingKind.Float || d.Kind == SettingKind.Int))
            {
                string low = def.Format(def.Min);
                string high = def.Format(def.Max);
                Assert.AreEqual(low, ReadBack(def.Key + " = -1e30")[def.Key], def.Key + " below");
                Assert.AreEqual(high, ReadBack(def.Key + " = 1e30")[def.Key], def.Key + " above");
                Assert.AreEqual(def.Format(def.Default), ReadBack(def.Key + " = oops")[def.Key], def.Key + " not a number");
            }
        }

        [TestMethod]
        public void TheKeysClassAndTheTableAgreeKeyForKey()
        {
            var constants = typeof(AtmospheresSettings.Keys).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()).ToList();
            var keys = AtmospheresSettings.Definitions.Select(d => d.Key).ToList();
            CollectionAssert.AreEquivalent(constants, keys);
            Assert.AreEqual(keys.Count, new HashSet<string>(keys).Count, "no key twice");
            // the exact number: a setting that comes or goes is meant to change this line
            Assert.AreEqual(98, keys.Count);
            foreach (string key in keys) Assert.IsTrue(Regex.IsMatch(key, "^[a-z][a-zA-Z0-9]*$"), key + " is lowerCamelCase");
        }

        [TestMethod]
        public void EveryKeyTheBriefsNameIsPreDeclared()
        {
            string[] named =
            {
                "weatherEffects", "cloudSource", "weatherCompose", "qualityTier", "lightWeatherFrequency", "heavyShare", "typeByTemperature", "useEveWeather",
                "eveLayerCap", "windSource", "windInjection", "windForces", "windStrength", "windOnLanded", "gustStrength", "windShear", "layerWindSteering", "verticalMotion", "anvilTilt", "solarDimming", "solarDimmingStrength",
                "visibilityExport", "genEnabled", "simGrid", "genSeed", "volumePass", "ownClouds", "precipDensity",
                "visibilityExtinctionBrightness", "lightInMedium", "lightCount", "lightInMediumStrength", "aurora", "auroraAmbientTint", "cameraFrost",
                "weatherAudio", "weatherAudioVolume", "audioWind", "audioPrecip", "audioFootsteps", "audioFootstepsSurface", "audioDistantStorm", "audioQuietSnow",
                "audioMuffling", "eveSound", "audioBedSource", "audioProbeSolo", "groundCover", "vehicleCover", "vehicleCoverMethod", "tracks", "coverDrift", "seaIce", "iceDrawDistanceKm",
                "forecastEnabled", "alertsEnabled", "alertLeadHours", "alertMinLevel", "alertWindMs", "alertWarpStop", "alertKac", "alertMessageApp", "alertScreenMessage", "forecastOverlay",
                "alertSites", "forecastHorizonHours", "forecastUncertainty", "launchMaxLevel", "launchMaxWindMs", "launchMinVisibilityM", "launchLeadHours",
                "orbitBodies", "forceLevel", "forceType"
            };
            foreach (string key in named) Assert.IsNotNull(AtmospheresSettings.Definition(key), key);
        }

        [TestMethod]
        public void AKeyThatIsNoSettingIsNeitherReadNorWritten()
        {
            Assert.IsNull(AtmospheresSettings.Definition("stormFrequency"));
            Assert.IsFalse(ReadBack("stormFrequency = 1.5").ContainsKey("stormFrequency"), "an unknown key in a player's file is neither read nor written");
        }

        // The seven settings removed on 2026-11-25 (owner: nothing read them): a player's file that still holds them loads without an error, the keys
        // are dropped when the file is written again, and the settings beside them are read as before.
        [TestMethod]
        public void AFileWithTheRemovedSettingsStillLoads()
        {
            string[] removed = { "qualityGovernor", "simLevels", "simSliceMs", "stormCullDistance", "iceCollision", "forceBody", "atmoDebug" };
            foreach (string key in removed) Assert.IsNull(AtmospheresSettings.Definition(key), key);
            Dictionary<string, string> written = ReadBack("qualityGovernor = True\nsimLevels = 12\nsimSliceMs = 2\nstormCullDistance = True\niceCollision = True\n"
                                                          + "forceBody = Duna\natmoDebug = Contrib\ncoverStrength = 0.25");
            foreach (string key in removed) Assert.IsFalse(written.ContainsKey(key), key + " is not written back");
            Assert.AreEqual("0.25", written["coverStrength"], "the setting beside them is read");
        }

        // The settings of the old cloud layers and of the storm slab, removed with them on 2026-12-23, and the lightning's flash inside those clouds. ownClouds was one of their group and stays: it switches our clouds.
        private static readonly string[] OldCloudLines =
        {
            "layerCap = 2", "layerStepQuality = High", "layerStepGrowth = 3", "cloudNoise = False", "cloudNoiseUntile = False", "cloudNoiseCurl = False", "cloudNoiseTier = High",
            "cloudNoiseDistanceLod = False", "cloudFineDetail = False", "cloudSoftness = 0.9", "cloudSamples = 48", "cloudLightQuality = Low", "cloudSunTint = False", "cloudMoonLights = 1",
            "cloudAmbientTaps = True", "cloudAmbientReuse = 2", "cloudLightCache = True", "cloudShadows = False", "cloudShadowQuality = Low", "cloudShadowFloor = 0.5", "cloudReconMode = Block",
            "cloudResolution = 4", "cloudRotation = False", "sceneWhiteBalance = 1", "cloudSkipEmpty = True", "cloudLayerCapDistance = 50", "rtOwnClouds = False", "rtOwnCloudsLayerCap = 1",
            "cloudShortSunMarch = True", "cloudSunWhiteBalance = True", "cloudAerialPerspective = True", "cloudFarShapeMean = True", "spaceAirLevel = 0.3", "cloudFarMinSamples = 8",
            "cloudFarPolicy = True", "cloudFarMapFade = True", "cloudBaseVariation = False", "cloudBasePhysics = False", "cloudTopFromUpdraft = False", "baseRagged = False",
            "volumeResolution = 0.5", "volumeSteps = 16", "volumeCompose = PostUpscale", "lightningCloudFlash = False"
        };

        // A player's file from before (every remaining setting moved off its default, the removed ones between them) loads, loses none of the remaining values, and is written
        // back without the removed keys. The atmospheres keep no setting in a save; a snapshot node with the removed keys is read the same way.
        [TestMethod]
        public void AFileWithEverySettingOfTheOldCloudsLoadsAndLosesNoOtherValue()
        {
            Assert.AreEqual(40 + 3 + 1, OldCloudLines.Length);
            var removed = OldCloudLines.Select(l => l.Substring(0, l.IndexOf(' '))).ToList();
            foreach (string key in removed) Assert.IsNull(AtmospheresSettings.Definition(key), key);
            var lines = new List<string>();
            foreach (SettingDef def in AtmospheresSettings.Definitions)
            {
                lines.Add(OldCloudLines[lines.Count / 2 % OldCloudLines.Length]);
                lines.Add(def.Key + " = " + (def.Kind == SettingKind.Text ? "a;b" : def.Format(def.Limit(Moved(def)))));
            }
            foreach (string line in OldCloudLines) CollectionAssert.Contains(lines, line);

            string folder = Path.Combine(Path.GetTempPath(), "atmospheres-oldclouds-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            ConfigNode saved = AtmospheresSettings.Snapshot();
            try
            {
                string file = Path.Combine(folder, "settings.cfg"), back = Path.Combine(folder, "back.cfg");
                File.WriteAllText(file, string.Join("\n", lines) + "\n");
                AtmospheresSettings.ResetToDefaults();
                Assert.IsFalse(AtmospheresSettings.LoadFrom(file), "the file is read, not made anew");
                CheckMoved("the file");
                Assert.IsTrue(AtmospheresSettings.Write(back));
                Dictionary<string, string> written = Parse(File.ReadAllText(back));
                Assert.AreEqual(AtmospheresSettings.Definitions.Count, written.Count);
                foreach (string key in removed) Assert.IsFalse(written.ContainsKey(key), key + " is not written back");

                ConfigNode snapshot = AtmospheresSettings.Snapshot();
                foreach (string line in OldCloudLines) snapshot.AddValue(line.Substring(0, line.IndexOf(' ')), line.Substring(line.IndexOf('=') + 2));
                AtmospheresSettings.Restore(snapshot);
                CheckMoved("the node");
            }
            finally
            {
                AtmospheresSettings.Restore(saved);
                Directory.Delete(folder, true);
            }
        }

        private static void CheckMoved(string where)
        {
            foreach (SettingDef def in AtmospheresSettings.Definitions)
            {
                if (def.Kind == SettingKind.Text) Assert.AreEqual("a;b", AtmospheresSettings.Text(def.Key), where + ": " + def.Key);
                else Assert.AreEqual(def.Limit(Moved(def)), AtmospheresSettings.Number(def.Key), where + ": " + def.Key);
            }
        }

        // seasonMode and forcePhase, removed on 2026-11-25 (owner: only SeasonState read them, and nothing called SeasonState): a player's file
        // that still holds them loads, the keys are dropped when the file is written again, and the setting beside them is read.
        [TestMethod]
        public void AFileWithTheRemovedSeasonSettingsStillLoads()
        {
            string[] removed = { "seasonMode", "forcePhase" };
            foreach (string key in removed) Assert.IsNull(AtmospheresSettings.Definition(key), key);
            Dictionary<string, string> written = ReadBack("seasonMode = GlobalWinter\nforcePhase = 0.3\ncoverStrength = 0.25");
            foreach (string key in removed) Assert.IsFalse(written.ContainsKey(key), key + " is not written back");
            Assert.AreEqual("0.25", written["coverStrength"], "the setting beside them is read");
        }

        [TestMethod]
        public void EveryKeyHasADefaultInRangeATooltipInTitleCaseACategoryAndKnownIds()
        {
            var words = new Regex(@"^[A-Z0-9]");
            var problems = new List<string>();
            foreach (SettingDef def in AtmospheresSettings.Definitions)
            {
                if (def.Kind != SettingKind.Text && (def.Default < def.Min || def.Default > def.Max)) problems.Add(def.Key + ": default outside the range");
                if (string.IsNullOrWhiteSpace(def.Tooltip)) problems.Add(def.Key + ": no tooltip");
                else
                {
                    foreach (string word in def.Tooltip.Split(' '))
                    {
                        if (word.Length > 0 && !words.IsMatch(word)) problems.Add(def.Key + ": tooltip word not in Title Case: " + word);
                    }
                    if (def.Tooltip.EndsWith(".")) problems.Add(def.Key + ": tooltip ends with a full stop");
                }
                if (Array.IndexOf(AtmospheresSettings.Categories.All, def.Category) < 0) problems.Add(def.Key + ": category " + def.Category);
                if (def.GreyReason.Length > 0 && Array.IndexOf(AtmospheresSettings.GreyReasons.All, def.GreyReason) < 0) problems.Add(def.Key + ": grey reason " + def.GreyReason);
                if (def.ProfileRow.Length > 0 && Array.IndexOf(AtmospheresSettings.ProfileRows.All, def.ProfileRow) < 0) problems.Add(def.Key + ": profile row " + def.ProfileRow);
                if (def.Kind == SettingKind.Choice && (def.Choices == null || def.Choices.Length < 2)) problems.Add(def.Key + ": choices");
                if (def.Kind != SettingKind.Choice && def.Choices != null) problems.Add(def.Key + ": choices on a non-choice");
            }
            Assert.AreEqual(0, problems.Count, string.Join("\n", problems));
            foreach (string category in AtmospheresSettings.Categories.All)
            {
                Assert.IsTrue(AtmospheresSettings.Definitions.Any(d => d.Category == category), "an empty category: " + category);
            }
        }

        // The mod is unreleased: no old name is kept as a C# alias either (owner 2026-11-23).
        [TestMethod]
        public void NoObsoleteAliasIsLeft()
        {
            const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            int count = typeof(AtmospheresSettings).GetMembers(all)
                .Count(m => m.GetCustomAttributes(typeof(ObsoleteAttribute), false).Length > 0);
            Assert.AreEqual(0, count, "the settings keep no [Obsolete] alias");
        }

        [TestMethod]
        public void GustStrengthZeroIsOff()
        {
            Assert.AreEqual(0.0, AtmospheresSettings.Definition("gustStrength").Min, "0 is off");
        }

        [TestMethod]
        public void TheDefaultsAreTheOnesTheContractNames()
        {
            ConfigNode saved = AtmospheresSettings.Snapshot();
            try
            {
                AtmospheresSettings.ResetToDefaults();
                Assert.IsFalse(AtmospheresSettings.AudioDistantStorm, "distant storm sound is off");
                Assert.AreEqual(LevelChoice.Heavy, AtmospheresSettings.LaunchMaxLevel);
                Assert.AreEqual(10f, AtmospheresSettings.LaunchMaxWindMs);
                Assert.AreEqual(1000f, AtmospheresSettings.LaunchMinVisibilityM);
                Assert.AreEqual(2f, AtmospheresSettings.LaunchLeadHours);
                Assert.AreEqual(AuroraMode.Auto, AtmospheresSettings.Aurora);
                Assert.AreEqual(ReDefinition.Core.QualityTier.Auto, AtmospheresSettings.QualityTier);
                Assert.AreEqual(VehicleCoverMode.Landed, AtmospheresSettings.VehicleCover);
                Assert.AreEqual(-1f, AtmospheresSettings.ForceLevel);
                Assert.AreEqual(ReDefinition.Core.PrecipBand.Heavy, AtmospheresSettings.BandOf(LevelChoice.Heavy));
                Assert.AreEqual(ReDefinition.Core.PrecipBand.Flurries, AtmospheresSettings.BandOf(LevelChoice.Flurries));
                Assert.IsTrue(AtmospheresSettings.PrecipTypeDrawn(ReDefinition.Core.PrecipType.FreezingRain));
                Assert.IsFalse(AtmospheresSettings.PrecipTypeDrawn(ReDefinition.Core.PrecipType.None));
            }
            finally
            {
                AtmospheresSettings.Restore(saved);
            }
        }

        [TestMethod]
        public void ChoicesHaveTheNamesOfTheirEnumInOrder()
        {
            var pairs = new Dictionary<string, Type>
            {
                { "cloudSource", typeof(CloudSourceKind) }, { "weatherCompose", typeof(WeatherCompose) }, { "windSource", typeof(WindSourceMode) },
                { "windInjection", typeof(WindInjection) }, { "aurora", typeof(AuroraMode) },
                { "audioMuffling", typeof(AudioMuffling) }, { "eveSound", typeof(EveSoundPolicy) }, { "audioBedSource", typeof(AudioBedSource) },
                { "vehicleCover", typeof(VehicleCoverMode) }, { "vehicleCoverMethod", typeof(VehicleCoverMethod) }, { "seaIce", typeof(SeaIceMode) }, { "orbitBodies", typeof(OrbitBodiesMode) },
                { "simGrid", typeof(SimGridChoice) }, { "alertMinLevel", typeof(LevelChoice) }, { "launchMaxLevel", typeof(LevelChoice) },
                { "forceType", typeof(ForceType) }, { "qualityTier", typeof(ReDefinition.Core.QualityTier) }
            };
            foreach (KeyValuePair<string, Type> pair in pairs)
            {
                SettingDef def = AtmospheresSettings.Definition(pair.Key);
                CollectionAssert.AreEqual(Enum.GetNames(pair.Value), def.Choices, pair.Key);
                Array values = Enum.GetValues(pair.Value);
                for (int i = 0; i < values.Length; i++) Assert.AreEqual(i, Convert.ToInt32(values.GetValue(i)), pair.Key + " is numbered from 0 in order");
            }
            // Our own clouds are the standard of a new install (the owner 2026-11-26; it was Eve).
            Assert.AreEqual(CloudSourceKind.ReDefinition, AtmospheresSettings.CloudSource);
            // A file from before the rename names the choice "Ours": still read as it.
            Assert.AreEqual((int)CloudSourceKind.ReDefinition, AtmospheresSettings.Definition("cloudSource").ChoiceIndex("Ours"));
            Assert.AreEqual((int)WindSourceMode.ReDefinition, AtmospheresSettings.Definition("windSource").ChoiceIndex("ours"));
            Assert.AreEqual((int)EveSoundPolicy.ReDefinition, AtmospheresSettings.Definition("eveSound").ChoiceIndex("Ours"));
            Assert.AreEqual("ReDefinition", AtmospheresSettings.Definition("cloudSource").Format((int)CloudSourceKind.ReDefinition), "written back under the new name");
        }

        [TestMethod]
        public void EverySettingComesBackAsItWasWritten()
        {
            ConfigNode saved = AtmospheresSettings.Snapshot();
            string folder = Path.Combine(Path.GetTempPath(), "atmospheres-roundtrip-" + Guid.NewGuid().ToString("N"));
            try
            {
                AtmospheresSettings.ResetToDefaults();
                // Move every setting off its default, to the top of its range or the last choice.
                foreach (SettingDef def in AtmospheresSettings.Definitions)
                {
                    if (def.Kind == SettingKind.Text) AtmospheresSettings.SetText(def.Key, "a;b");
                    else AtmospheresSettings.SetNumber(def.Key, Moved(def));
                }
                string file = Path.Combine(folder, "settings.cfg");
                Assert.IsTrue(AtmospheresSettings.Write(file));
                ConfigNode written = AtmospheresSettings.Snapshot();
                AtmospheresSettings.ResetToDefaults();
                AtmospheresSettings.Read(file);
                foreach (SettingDef def in AtmospheresSettings.Definitions)
                {
                    if (def.Kind == SettingKind.Text) Assert.AreEqual("a;b", AtmospheresSettings.Text(def.Key), def.Key);
                    else Assert.AreEqual(def.Limit(Moved(def)), AtmospheresSettings.Number(def.Key), def.Key);
                }
                Assert.AreEqual(written.values.Count, AtmospheresSettings.Definitions.Count);
            }
            finally
            {
                AtmospheresSettings.Restore(saved);
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        // A value other than the default: the top of the range, or the bottom where the default is the top.
        private static double Moved(SettingDef def)
        {
            return def.Default == def.Max ? def.Min : def.Max;
        }

        [TestMethod]
        public void AFileThatIsMissingIsMadeWithTheDefaultsAndOneThatExistsIsNotTouched()
        {
            string folder = Path.Combine(Path.GetTempPath(), "atmospheres-load-" + Guid.NewGuid().ToString("N"));
            ConfigNode saved = AtmospheresSettings.Snapshot();
            try
            {
                string file = Path.Combine(folder, "PluginData", "settings.cfg");
                AtmospheresSettings.ResetToDefaults();
                Assert.IsTrue(AtmospheresSettings.LoadFrom(file), "made");
                Assert.IsTrue(File.Exists(file));
                Assert.AreEqual("2048", Parse(File.ReadAllText(file))["orbitMapWidth"]);

                File.WriteAllText(file, "coverStrength = 0.25\n");
                Assert.IsFalse(AtmospheresSettings.LoadFrom(file), "read, not made");
                Assert.AreEqual(0.25f, AtmospheresSettings.CoverStrength);
                Assert.AreEqual("coverStrength = 0.25\n", File.ReadAllText(file), "the player's file is left as it is");
            }
            finally
            {
                AtmospheresSettings.Restore(saved);
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [TestMethod]
        public void SnapshotAndRestoreBringBackEverythingAndTheDefaultsAreTheDefaults()
        {
            ConfigNode before = AtmospheresSettings.Snapshot();
            try
            {
                AtmospheresSettings.ResetToDefaults();
                Assert.IsTrue(AtmospheresSettings.Enabled);
                Assert.AreEqual(2048, AtmospheresSettings.OrbitMapWidth);
                Assert.AreEqual(-1f, AtmospheresSettings.ForceLevel);

                AtmospheresSettings.SetNumber("genSeed", 99);
                AtmospheresSettings.SetNumber("orbitMapWidth", 1024);
                AtmospheresSettings.SetText("alertSites", "Eve");
                ConfigNode changed = AtmospheresSettings.Snapshot();
                AtmospheresSettings.ResetToDefaults();
                Assert.AreEqual(1, AtmospheresSettings.GenSeed);
                Assert.AreEqual("", AtmospheresSettings.AlertSites);
                AtmospheresSettings.Restore(changed);
                Assert.AreEqual(99, AtmospheresSettings.GenSeed);
                Assert.AreEqual(1024, AtmospheresSettings.OrbitMapWidth);
                Assert.AreEqual("Eve", AtmospheresSettings.AlertSites);
            }
            finally
            {
                AtmospheresSettings.Restore(before);
            }
        }

        [TestMethod]
        public void ASetterBringsTheValueIntoItsRangeAndRefusesWhatIsNotASetting()
        {
            ConfigNode saved = AtmospheresSettings.Snapshot();
            try
            {
                Assert.IsTrue(AtmospheresSettings.SetNumber("lightCount", 99));
                Assert.AreEqual(8, AtmospheresSettings.LightCount);
                Assert.IsTrue(AtmospheresSettings.SetNumber("cameraFrost", 0));
                Assert.IsFalse(AtmospheresSettings.CameraFrost);
                Assert.IsFalse(AtmospheresSettings.SetNumber("lightCount", double.NaN));
                Assert.IsFalse(AtmospheresSettings.SetNumber("noSuchKey", 1));
                Assert.IsFalse(AtmospheresSettings.SetNumber("alertSites", 1), "a text setting is not a number");
                Assert.IsFalse(AtmospheresSettings.SetText("lightCount", "x"));
                Assert.IsFalse(AtmospheresSettings.SetText("alertSites", null));
            }
            finally
            {
                AtmospheresSettings.Restore(saved);
            }
        }

        [TestMethod]
        public void TheIntegerLimitIsTheSameClampAsTheFloatOne()
        {
            Assert.AreEqual(5, AtmospheresSettings.Limit(2, 5, 9));
            Assert.AreEqual(9, AtmospheresSettings.Limit(20, 5, 9));
            Assert.AreEqual(7, AtmospheresSettings.Limit(7, 5, 9));
            Assert.AreEqual(5f, AtmospheresSettings.Limit(2f, 5f, 9f));
        }
    }
}
