using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // THE RENDERER GATE (R31 "never both drawn"; S0-PLAN O8; REQUIREMENTS-TRACE A1 / B3 / P0, a-items item 1). The S0 field host is the
    // product's renderer of the cloud source ReDefinition and is on by default, so a new install shows the field: CloudGates.S0FieldMayDraw
    // opens under the product defaults. Over every combination of the product switches (enabled, cloudSource, the body's cloudSource,
    // ownClouds, weatherEffects), EVE's block and the host's state, a drawn field never meets another drawn cloud renderer: the own 2D
    // shell stands in only under Eve and Both, EVE's own layers of the home body yield in every frame the field draws it (the host's one
    // draw result CloudGates.FieldDrawsHome handed to EveBodyYield.HandOver in that frame; a-items F1, R1, R2), and EVE's painted layers
    // stand behind Eve or Both in force, which close the gate. The hand-over order is pinned by TheHostHandsItsOneDrawResultToEvesYield.
    [TestClass]
    public class S0RendererGateTests
    {
        private static Func<string, double> Settings(double enabled, CloudSourceKind source, double ownClouds, double weatherEffects)
        {
            var d = new Dictionary<string, double>
            {
                { AtmospheresSettings.Keys.Enabled, enabled },
                { AtmospheresSettings.Keys.CloudSource, (int)source },
                { AtmospheresSettings.Keys.OwnClouds, ownClouds },
                { AtmospheresSettings.Keys.WeatherEffects, weatherEffects },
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
                Assert.IsTrue(CloudGates.S0FieldMayDraw(Default, null, eveBlocked), "eveBlocked " + eveBlocked + ": " + CloudGates.S0FieldGateWhy(Default, null, eveBlocked));
                Assert.AreEqual("", CloudGates.S0FieldGateWhy(Default, null, eveBlocked));
            }
            // and the host is on by default (only the test DLL's S0HostSwitch switches it off)
            string source = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot.Root("src", "ReDefinition.csproj"), "src", "Atmospheres", "DensityField", "HostGame", "S0FieldHost.cs"));
            Assert.IsTrue(source.Contains("private static volatile bool enabled = true;"), "S0FieldHost.Enabled is not on by default");
        }

        [TestMethod]
        public void TheKS0PreconditionsOpenTheGate()
        {
            // S0Probe.Preconditions: cloudSource ReDefinition, ownClouds 1, weatherEffects 0; under ReDefinition EVE's state does not matter
            // (eveBlocked = EveRenderCompat.Blocked: EVE cannot render, NoScatterer or RenderFailing; it changes only Eve and Both)
            Func<string, double> v = Settings(1, CloudSourceKind.ReDefinition, 1, 0);
            foreach (bool eveBlocked in new[] { false, true })
            {
                Assert.IsTrue(CloudGates.S0FieldMayDraw(v, null, eveBlocked));
                Assert.AreEqual("", CloudGates.S0FieldGateWhy(v, null, eveBlocked));
            }
            Assert.IsFalse(CloudGates.GeneratorInstalled(v) || CloudGates.EvePainterOn(v), "the old generator or the painter on in K-S0");
        }

        [TestMethod]
        public void AnOpenGateNeverMeetsAnotherDrawnCloudRenderer()
        {
            var bodySources = new List<CloudSourceKind?> { null };
            foreach (CloudSourceKind s in Sources) bodySources.Add(s);
            int open = 0, closed = 0;
            foreach (double enabled in new[] { 0.0, 1.0 })
            foreach (CloudSourceKind global in Sources)
            foreach (CloudSourceKind? body in bodySources)
            foreach (double own in new[] { 0.0, 1.0 })
            foreach (double effects in new[] { 0.0, 1.0 })
            foreach (bool eveBlocked in new[] { false, true })
            foreach (bool hostOn in new[] { false, true })
            {
                Func<string, double> v = Settings(enabled, global, own, effects);
                bool gate = CloudGates.S0FieldMayDraw(v, body, eveBlocked);
                string why = CloudGates.S0FieldGateWhy(v, body, eveBlocked);
                string where = "enabled " + enabled + ", cloudSource " + global + ", body " + (body.HasValue ? body.Value.ToString() : "-") + ", ownClouds " + own
                               + ", weatherEffects " + effects + ", eveBlocked " + eveBlocked + ", host on " + hostOn;
                Assert.AreEqual(gate, why.Length == 0, "the gate and its reason disagree: " + where);
                // the field draws where the host is on (S0FieldHost.Enabled) and its gate is open
                bool field = hostOn && gate;
                if (!field)
                {
                    closed++;
                    continue;
                }
                open++;
                // the field draws only for the source ReDefinition in force for the body
                CloudSourceKind layerSource = CloudModeModel.Effective(body ?? global, eveBlocked);
                Assert.AreEqual(CloudSourceKind.ReDefinition, layerSource, "the field draws for another source: " + where);
                bool shell = CloudModeModel.ShellWanted(layerSource, false);
                // EVE's own layers of the home body: EveBodyYield.HandOver takes the host's per-frame result of FieldDrawsHome (flight view
                // over the home body, a star) and yields them in that frame
                bool eveOwn = !CloudGates.FieldDrawsHome(hostOn, true, false, false, true, true, gate, true);
                // EVE's layers driven by the painter (Eve or Both in force for the body)
                bool evePainted = layerSource == CloudSourceKind.Eve || layerSource == CloudSourceKind.Both;
                Assert.IsFalse(shell || eveOwn || evePainted, "the S0 field and another cloud renderer both drawn: " + where);
            }
            Assert.IsTrue(open > 0 && closed > 0, "the enumeration covers both gate states (open " + open + ", closed " + closed + ")");
        }

        [TestMethod]
        public void ASourceOtherThanReDefinitionOwnCloudsOffOrTheModOffClosesTheGate()
        {
            foreach (CloudSourceKind s in new[] { CloudSourceKind.Eve, CloudSourceKind.Both, CloudSourceKind.None })
            {
                Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, s, 1, 0), null, false), "global " + s);
                Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.ReDefinition, 1, 0), s, false), "body " + s);
            }
            // EVE cannot render (EveRenderCompat.Blocked: NoScatterer or RenderFailing): Eve and Both fall back to ReDefinition
            // (CloudModeModel.Effective), None stays no clouds
            Assert.IsTrue(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.Eve, 1, 0), null, true), "Eve with EVE blocked");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.None, 1, 0), null, true), "None with EVE blocked");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.ReDefinition, 0, 0), null, false), "ownClouds off");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(0, CloudSourceKind.ReDefinition, 1, 0), null, false), "the mod off");
        }

        private static string Source(params string[] path)
        {
            var parts = new List<string> { RepoRoot.Root("src", "ReDefinition.csproj"), "src", "Atmospheres" };
            parts.AddRange(path);
            return System.IO.File.ReadAllText(System.IO.Path.Combine(parts.ToArray()));
        }

        [TestMethod]
        public void TheHostHandsItsOneDrawResultToEvesYield()
        {
            // a-items R1 / R2: the host computes its draw result once (FieldDrawsHome), hands it to EVE's yield before the not-drawn return,
            // and the field's march is recorded only after it
            string host = Source("DensityField", "HostGame", "S0FieldHost.cs");
            Assert.IsTrue(host.Contains("CloudGates.S0FieldMayDraw(AtmospheresSettings.Number, bodySource, eveBlocked)"), "the host does not ask its gate");
            int draws = host.IndexOf("bool draws = CloudGates.FieldDrawsHome(enabled, activeIsHome, ts, mapMode, TrackingStationOn, MapViewOn, gateOpen, star != null);", StringComparison.Ordinal);
            int hand = host.IndexOf("EveBodyYield.HandOver(draws, home != null ? home.bodyName : \"\");", StringComparison.Ordinal);
            int notDrawn = host.IndexOf("if (!draws)", StringComparison.Ordinal);
            int march = host.IndexOf("var pose = new HostPose", StringComparison.Ordinal);
            Assert.IsTrue(draws > 0 && hand > draws && notDrawn > hand && march > notDrawn, "EVE's yield does not take the field's own draw result before the draw");
            Assert.AreEqual(1, Count(host, "CloudGates.FieldDrawsHome("), "the draw condition is evaluated more than once");
            string yield = Source("Eve", "EveBodyYield.cs");
            Assert.IsFalse(yield.Contains("FieldDrawsHome(") || yield.Contains("S0FieldHost.Running") || yield.Contains("S0FieldHost.Enabled")
                           || yield.Contains("S0FieldMayDraw("), "EVE's yield computes its own copy of the draw condition");
        }

        private static int Count(string text, string what)
        {
            int n = 0;
            for (int i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        [TestMethod]
        public void TheFieldDrawsTheHomeBodyOnlyWhereItIsAtItAndItsViewIsOn()
        {
            // the flight view over the home body with the gate open and a star: drawn (EVE's own clouds of it yield)
            Assert.IsTrue(CloudGates.FieldDrawsHome(true, true, false, false, true, true, true, true));
            // a-items R1: at the Mun / Minmus (the active body is not the home body) the field draws nothing, so EVE keeps Kerbin's clouds
            Assert.IsFalse(CloudGates.FieldDrawsHome(true, false, false, false, true, true, true, true), "away from the home body");
            Assert.IsFalse(CloudGates.FieldDrawsHome(true, false, false, true, true, true, true, true), "the map view away from the home body");
            // the view switches
            Assert.IsFalse(CloudGates.FieldDrawsHome(true, true, false, true, true, false, true, true), "the map view switch off");
            Assert.IsTrue(CloudGates.FieldDrawsHome(true, true, false, true, false, true, true, true), "the map view is not the tracking station's switch");
            Assert.IsFalse(CloudGates.FieldDrawsHome(true, true, true, false, false, true, true, true), "the tracking station switch off");
            // the host, the gate, the star
            Assert.IsFalse(CloudGates.FieldDrawsHome(false, true, false, false, true, true, true, true), "the host off");
            Assert.IsFalse(CloudGates.FieldDrawsHome(true, true, false, false, true, true, false, true), "the gate closed");
            Assert.IsFalse(CloudGates.FieldDrawsHome(true, true, false, false, true, true, true, false), "no star");
        }

        [TestMethod]
        public void ASeriesStartBeginsWithTheHostOffUnlessItAsksForIt()
        {
            Assert.IsNull(S0HostSwitch.AtStart(new[] { "KSP_x64.exe" }), "a player's start keeps the product default");
            Assert.AreEqual(false, S0HostSwitch.AtStart(new[] { "KSP_x64.exe", "-atmoProbe", "S0Probe" }));
            Assert.AreEqual(false, S0HostSwitch.AtStart(new[] { "KSP_x64.exe", "-atmoSeries", "K-W1" }));
            Assert.AreEqual(true, S0HostSwitch.AtStart(new[] { "KSP_x64.exe", "-atmoProbe", "S0Probe", "-atmoS0Host" }));
        }
    }
}
