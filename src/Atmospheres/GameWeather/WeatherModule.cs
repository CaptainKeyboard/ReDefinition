using System;
using UnityEngine;

namespace ReDefinition.Atmospheres.GameWeather
{
    // THE WEATHER'S MODULE: it owns the ONE WeatherHost and gives it its tick, after the time service (0) and the terrain rasters (958) and
    // before every reader (the dome field's host 960). Nobody else steps, stops or releases the weather; a cloud renderer attaches to Host as
    // a reader (IWeatherReader) and may come, go, fail or be switched off while the weather runs on.
    [AtmospheresModule(959)]
    internal sealed class WeatherModule : IAtmospheresModule
    {
        internal static readonly WeatherHost Host = new WeatherHost();

        private static volatile bool enabled = true;

        // On in the product. Only the test DLL switches it off (S0HostSwitch: a probe's baseline without our weather), with the clouds
        internal static bool Enabled
        {
            get { return enabled; }
            set { enabled = value; }
        }

        private readonly Func<WeatherScene> look;
        private readonly Func<double> lastFrameMs;

        public WeatherModule() : this(Look, LastFrameMs)
        {
        }

        // the tests' game: the scene and the frame time without the engine
        internal WeatherModule(Func<WeatherScene> look, Func<double> lastFrameMs)
        {
            this.look = look;
            this.lastFrameMs = lastFrameMs;
        }

        public void Init()
        {
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Tick(float dt)
        {
            bool on = enabled;
            try
            {
                Host.Tick(on ? look() : default(WeatherScene), on, lastFrameMs);
                lastError = "";
            }
            catch (Exception e)
            {
                // the registry counts it (ModuleRegistry.TickFailureLimit in a row switch the module off for the session: Shutdown)
                lastError = "the weather module failed: " + e.GetType().Name + ": " + e.Message;
                throw;
            }
        }

        // why the last tick failed ("": it did not), what the readers are told if the module ends on it
        private string lastError = "";

        public void Shutdown()
        {
            Host.End(lastError);
        }

        private static double LastFrameMs()
        {
            return Time.unscaledDeltaTime * 1000.0;
        }

        // GF5 / GF-PKG-4 code check F2: in flight the active vessel's body, in the tracking station the home body (a weather a flight left on
        // another body goes home there), elsewhere no active body
        private static WeatherScene Look()
        {
            GameScenes scene = GameGlobals.Scene;
            bool flight = scene == GameScenes.FLIGHT, station = scene == GameScenes.TRACKSTATION, menu = scene == GameScenes.MAINMENU;
            Planetarium p = Planetarium.fetch;
            return new WeatherScene
            {
                Scene = scene,
                Role = LoadPath.SceneOf(flight, station, menu, scene == GameScenes.SPACECENTER, scene == GameScenes.EDITOR),
                Present = GameGlobals.Present, InFlight = flight, MainMenu = menu,
                Thermal = LoadPath.ThermalReady(p != null, p != null && p.Sun != null),
                Active = flight ? GameGlobals.MainBody : station ? GameGlobals.HomeBody : null,
                HomeBody = GameGlobals.HomeBody,
            };
        }
    }
}
