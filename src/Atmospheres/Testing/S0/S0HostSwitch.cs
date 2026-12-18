using System;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Atmospheres
{
    // S0 P07: the test DLL's switch of the game's S0 field host (S0FieldHost, off by default in the atmospheres DLL). The start parameter
    // -atmoS0Host switches it on when the game starts; a probe (P08's S0Probe, A-B-A-B on / off) calls Set. Never in a shipped build: the
    // test DLL is not packed (ModuleRegistry.ProbeAssemblyName).
    [AtmospheresModule(959)]
    internal sealed class S0HostSwitch : IAtmospheresModule
    {
        internal const string StartSwitch = "-atmoS0Host";

        // On or off; the host follows in the next frame.
        internal static void Set(bool on)
        {
            S0FieldHost.Enabled = on;
            AtmospheresLog.Say("S0 host switch: " + (on ? "on" : "off"));
        }

        public void Init()
        {
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (string.Equals(a, StartSwitch, StringComparison.OrdinalIgnoreCase))
                {
                    Set(true);
                    return;
                }
            }
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Tick(float dt)
        {
        }

        public void Shutdown()
        {
            S0FieldHost.Enabled = false;
            S0FieldHost.ForceOvercast = false;
        }
    }
}
