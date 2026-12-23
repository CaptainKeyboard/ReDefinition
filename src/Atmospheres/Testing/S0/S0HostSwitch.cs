using System;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // S0 P07: the test DLL's switch of the game's S0 field host (S0FieldHost, ON by default in the atmospheres DLL since a-items item 1,
    // S0-PLAN O8). A series start (-atmoProbe or -atmoSeries on the command line) begins with the host OFF, as before item 1, so that
    // every probe's scenario owns the switch (P08's S0Probe A-B-A-B on / off, the old layer pass series with the host off); the start
    // parameter -atmoS0Host keeps it on in such a start. Without a series start the product default stands. Never in a shipped build: the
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

        // The host's state at the start for a command line: off in a series start without -atmoS0Host, else null (the default stands).
        internal static bool? AtStart(string[] args)
        {
            if (CommandLine.Has(args, StartSwitch, true)) return true;
            if (CommandLine.Has(args, SeriesProbe.OnlySwitch, true) || CommandLine.Has(args, SeriesProbe.SeriesSwitch, true)) return false;
            return null;
        }

        public void Init()
        {
            bool? at = AtStart(Environment.GetCommandLineArgs());
            if (at.HasValue) Set(at.Value);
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
            GameWeather.WeatherHost.ForceOvercast = false;
        }
    }
}
