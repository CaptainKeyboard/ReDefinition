using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // CLEAN-1 THE RENDERER GATE (R31 "never both drawn"): S0FieldHost draws only where CloudGates.S0FieldMayDraw is open. Over every
    // combination of the product switches (enabled, cloudSource, the body's cloudSource, ownClouds, weatherEffects, volumePass), EVE's block
    // and the layer pass's runtime state, an open gate never meets a selected old cloud renderer: the own layer pass (the settings half of
    // OwnCloudModule's gate with the body's source), the storm slab (VolumePass: volumePass, the global source in force Ours) or EVE's
    // layers (source Eve or Both in force). K-S0's preconditions keep it open.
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

        private static readonly CloudSourceKind[] Sources = { CloudSourceKind.ReDefinition, CloudSourceKind.Eve, CloudSourceKind.Both, CloudSourceKind.None };

        [TestMethod]
        public void TheKS0PreconditionsOpenTheGate()
        {
            // S0Probe.Preconditions: cloudSource None, ownClouds 0, weatherEffects 0 (the mod on, Kerbin without a cloudSource of its own)
            Func<string, double> v = Settings(1, CloudSourceKind.None, 0, 0, 1);
            Assert.IsTrue(CloudGates.S0FieldMayDraw(v, null, false));
            Assert.AreEqual("", CloudGates.S0FieldGateWhy(v, null, false));
        }

        [TestMethod]
        public void AnOpenGateNeverMeetsASelectedOldCloudRenderer()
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
                bool gate = CloudGates.S0FieldMayDraw(v, body, layerDrawing);
                string why = CloudGates.S0FieldGateWhy(v, body, layerDrawing);
                string where = "enabled " + enabled + ", cloudSource " + global + ", body " + (body.HasValue ? body.Value.ToString() : "-") + ", ownClouds " + own
                               + ", weatherEffects " + effects + ", volumePass " + volume + ", eveBlocked " + eveBlocked + ", layer pass drawing " + layerDrawing;
                Assert.AreEqual(gate, why.Length == 0, "the gate and its reason disagree: " + where);
                if (!gate)
                {
                    closed++;
                    continue;
                }
                open++;
                // the own layer pass (OwnCloudModule: the body's source, else the setting; EVE's block makes Eve and Both Ours)
                CloudSourceKind layerSource = CloudModeModel.Effective(body ?? global, eveBlocked);
                bool layerPass = enabled != 0.0 && OwnCloudOptions.Active(v, layerSource);
                // the storm slab (VolumePass.Run: volumePass, the mod on, the global source in force Ours)
                bool slab = volume != 0.0 && enabled != 0.0 && CloudModeModel.Effective(global, eveBlocked) == CloudSourceKind.ReDefinition;
                // EVE's layers (Eve or Both in force, globally or for the body)
                bool eve = IsEve(CloudModeModel.Effective(global, eveBlocked)) || IsEve(layerSource);
                Assert.IsFalse(layerDrawing || layerPass || slab || eve, "the S0 field and an old cloud renderer both drawn: " + where);
            }
            Assert.IsTrue(open > 0 && closed > 0, "the enumeration covers both gate states (open " + open + ", closed " + closed + ")");
        }

        private static bool IsEve(CloudSourceKind s)
        {
            return s == CloudSourceKind.Eve || s == CloudSourceKind.Both;
        }

        [TestMethod]
        public void ASourceOtherThanNoneOrTheModOffClosesTheGate()
        {
            foreach (CloudSourceKind s in new[] { CloudSourceKind.ReDefinition, CloudSourceKind.Eve, CloudSourceKind.Both })
            {
                Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, s, 0, 0, 0), null, false), "global " + s);
                Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.None, 0, 0, 0), s, false), "body " + s);
            }
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(0, CloudSourceKind.None, 0, 0, 0), null, false), "the mod off");
            Assert.IsFalse(CloudGates.S0FieldMayDraw(Settings(1, CloudSourceKind.None, 0, 0, 0), null, true), "the layer pass drawing");
        }
    }
}
