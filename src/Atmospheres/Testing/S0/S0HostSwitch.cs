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
    // The weather is a module of its own (GameWeather.WeatherModule): Set switches both, so that a baseline holds nothing of ours;
    // SetClouds switches the dome field alone and leaves the weather running (S0Probe's host.off_check shows it).
    [AtmospheresModule(959)]
    internal sealed class S0HostSwitch : IAtmospheresModule
    {
        internal const string StartSwitch = "-atmoS0Host";

        // The dome field and the weather on or off; both follow in the next frame.
        internal static void Set(bool on)
        {
            GameWeather.WeatherModule.Enabled = on;
            S0FieldHost.Enabled = on;
            AtmospheresLog.Say("S0 host switch: " + (on ? "on" : "off"));
        }

        // The dome field alone.
        internal static void SetClouds(bool on)
        {
            S0FieldHost.Enabled = on;
            AtmospheresLog.Say("S0 host switch: clouds " + (on ? "on" : "off") + ", the weather as it is");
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
            GameWeather.WeatherModule.Enabled = false;
            S0FieldHost.Enabled = false;
            GameWeather.WeatherHost.ForceOvercast = false;
        }
    }
}
