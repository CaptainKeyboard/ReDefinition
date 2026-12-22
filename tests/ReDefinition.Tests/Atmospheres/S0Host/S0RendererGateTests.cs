using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // THE RENDERER GATE (R31 "never both drawn"; S0-PLAN O8; REQUIREMENTS-TRACE A1 / B3 / P0, a-items item 1). The S0 field host is the
    // product's renderer of the cloud source ReDefinition and is on by default, so a new install shows the field: CloudGates.S0FieldMayDraw
    // opens under the product defaults. Over every combination of the product switches (enabled, cloudSource, the body's cloudSource,
    // ownClouds, weatherEffects, volumePass), EVE's block and the layer pass's runtime state, an open gate never meets a drawn old cloud
    // renderer: the old renderers of ReDefinition (the layer pass, the storm slab, the 2D shell) yield while the host is on
    // (CloudGates.OldOwnRenderersMayDraw), and EVE's layers stand behind Eve or Both in force, which close the gate.
    [TestClass]
    public class S0RendererGateTests
    {
        private static Func<string, double> Settings(double enabled, CloudSourceKind source, double ownClouds, double weatherEffects, double volumePass)
        {
            var d = new Dictionary<string, double>
            {
                { AtmospheresSettings.Keys.Enabled, enabled },
                { AtmospheresSettings.Keys.CloudSource, (int)source },
                { AtmospheresSettings.Keys.OwnClouds, ownClouds },
                { AtmospheresSettings.Keys.WeatherEffects, weatherEffects },
                { AtmospheresSettings.Keys.VolumePass, volumePass },
            };
            return k => d.TryGetValue(k, out double v) ? v : 0.0;
        }

        // The settings of a new install: every key at its SettingDef default (no settings file; the shipped GameData carries none).
        private static double Default(string key)
        {
            return AtmospheresSettings.Definition(key).Default;
        }

        private static readonly CloudSourceKind[] Sources = { CloudSourceKind.ReDefinition, CloudSourceKind.Eve, CloudSourceKind.Both, CloudSourceKind.None };

        [TestMethod]
        public void ANewInstallDrawsTheField()
        {
            // A1 / P0: the product defaults open the gate, with and without EVE installed, for a body without a cloudSource of its own
            foreach (bool eveBlocked in new[] { false, true })
            {
                Assert.IsTrue(CloudGates.S0FieldMayDraw(Default, null, eveBlocked, false), "eveBlocked " + eveBlocked + ": " + CloudGates.S0FieldGateWhy(Default, null, eveBlocked, false));
                Assert.AreEqual("", CloudGates.S0FieldGateWhy(Default, null, eveBlocked, false));
            }
            // and the host is on by default (only the test DLL's S0HostSwitch switches it off)
            string source = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot.Root("src", "ReDefinition.csproj"), "src", "Atmospheres", "DensityField", "HostGame", "S0FieldHost.cs"));
            Assert.IsTrue(source.Contains("private static volatile bool enabled = true;"), "S0FieldHost.Enabled is not on by default");
            // the old renderers of ReDefinition yield to it
            Assert.IsFalse(CloudGates.OldOwnRenderersMayDraw(true));
            Assert.IsTrue(CloudGates.OldOwnRenderersMayDraw(false));
        }

        [TestMethod]
        public void TheKS0PreconditionsOpenTheGate()
        {
            // S0Probe.Preconditions: cloudSource ReDefinition, ownClouds 1, weatherEffects 0; EVE moved out by the mod set (blocked)
            Func<string, double> v = Settings(1, CloudSourceKind.ReDefinition, 1, 0, 1);
            Assert.IsTrue(CloudGates.S0FieldMayDraw(v, null, true, false));
            Assert.AreEqual("", CloudGates.S0FieldGateWhy(v, null, true, false));
            Assert.IsFalse(CloudGates.GeneratorInstalled(v) || CloudGates.EvePainterOn(v), "the old generator or the painter on in K-S0");
        }

        [TestMethod]
        public void AnOpenGateNeverMeetsADrawnOldCloudRenderer()
        {
            var bodySources = new List<CloudSourceKind?> { null };
            foreach (CloudSourceKind s in Sources) bodySources.Add(s);
            int open = 0, closed = 0;
            foreach (double enabled in new[] { 0.0, 1.0 })
            foreach (CloudSourceKind global in Sources)
            foreach (CloudSourceKind? body in bodySources)
            foreach (double own in new[] { 0.0, 1.0 })
            foreach (double effects in new[] { 0.0, 1.0 })
            foreach (double volume in new[] { 0.0, 1.0 })
            foreach (bool eveBlocked in new[] { false, true })
            foreach (bool layerDrawing in new[] { false, true })
            {
                Func<string, double> v = Settings(enabled, global, own, effects, volume);
                bool gate = CloudGates.S0FieldMayDraw(v, body, eveBlocked, layerDrawing);
                string why = CloudGates.S0FieldGateWhy(v, body, eveBlocked, layerDrawing);
                string where = "enabled " + enabled + ", cloudSource " + global + ", body " + (body.HasValue ? body.Value.ToString() : "-") + ", ownClouds " + own
                               + ", weatherEffects " + effects + ", volumePass " + volume + ", eveBlocked " + eveBlocked + ", layer pass drawing " + layerDrawing;
                Assert.AreEqual(gate, why.Length == 0, "the gate and its reason disagree: " + where);
                if (!gate)
                {
                    closed++;
                    continue;
                }
                open++;
                // the field draws only for the source ReDefinition in force for the body
                CloudSourceKind layerSource = CloudModeModel.Effective(body ?? global, eveBlocked);
                Assert.AreEqual(CloudSourceKind.ReDefinition, layerSource, "the field draws for another source: " + where);
                // the old renderers of ReDefinition (the layer pass: OwnCloudModule; the slab: VolumePass; the 2D shell: EveCloudModule.ShellWanted)
                // ask OldOwnRenderersMayDraw with the host on
                bool oldOwn = enabled != 0.0 && (OwnCloudOptions.Active(v, layerSource) || volume != 0.0) && CloudGates.OldOwnRenderersMayDraw(true);
                // EVE's layers (Eve or Both in force for the body)
                bool eve = layerSource == CloudSourceKind.Eve || layerSource == CloudSourceKind.Both;
                Assert.IsFalse(layerDrawing || oldOwn || eve, "the S0 field and an old cloud renderer both drawn: " + where);
            }
            Assert.IsTrue(open > 0 && closed > 0, "the enumeration covers both gate states (open " + open + ", closed " + closed + ")");
        }

        [TestMethod]
        public void ASourceOtherThanReDefinitionOwnCloudsOffOrTheModOffClosesTheGate()
        {
            foreach (CloudSourceKind s in new[] { CloudSourceKind.Eve, CloudSourceKind.Both, CloudSourceKind.None })
            {
                Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, s, 1, 0, 0), null, false, false), "global " + s);
                Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.ReDefinition, 1, 0, 0), s, false, false), "body " + s);
            }
            // EVE not installed: Eve and Both fall back to ReDefinition (CloudModeModel.Effective), None stays no clouds
            Assert.IsTrue(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.Eve, 1, 0, 0), null, true, false), "Eve with EVE blocked");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.None, 1, 0, 0), null, true, false), "None with EVE blocked");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.ReDefinition, 0, 0, 0), null, false, false), "ownClouds off");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(0, CloudSourceKind.ReDefinition, 1, 0, 0), null, false, false), "the mod off");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.ReDefinition, 1, 0, 0), null, false, true), "the layer pass drawing");
        }

        [TestMethod]
        public void ASeriesStartBeginsWithTheHostOffUnlessItAsksForIt()
        {
            Assert.IsNull(S0HostSwitch.AtStart(new[] { "KSP_x64.exe" }), "a player's start keeps the product default");
            Assert.AreEqual(false, S0HostSwitch.AtStart(new[] { "KSP_x64.exe", "-atmoProbe", "S0Probe" }));
            Assert.AreEqual(false, S0HostSwitch.AtStart(new[] { "KSP_x64.exe", "-atmoSeries", "K-T2" }));
            Assert.AreEqual(true, S0HostSwitch.AtStart(new[] { "KSP_x64.exe", "-atmoProbe", "S0Probe", "-atmoS0Host" }));
        }
    }
}
