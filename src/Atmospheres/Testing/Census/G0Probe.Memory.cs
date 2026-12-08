using System;
using System.Collections.Generic;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // The memory-isolation start of K-G0 (start id "memory", G0-RESULTS' open item): in both clean starts the memory grew inside the base
    // windows only (+0.1 to +2.1 GB per view, +0.9 GB in the tracking station, which has no terrain; also without EVE and Scatterer). In the
    // tracking station and then in flight at 10 km, consecutive 45 s idle windows with exactly one thing on:
    //   a  nothing: the sampler destroyed (its hooks, markers, pair buffer, proxy reads, recorder and the proxy's queries off)
    //   f  our generator and painter off (weatherEffects 0: CloudGates.GeneratorInstalled and EvePainterOn), sampler destroyed
    //   b  the sampler only, recording as in a base window
    //   c  the sampler and the dummy GPU pass on, steady
    //   d  the sampler and the dummy toggled on and off every 11.5 s, as the base's A-B does
    //   e  the sampler and the 1.0 ms main-thread loop, steady
    // Memory (working set, private bytes, Unity allocated and reserved, Mono used) is read at the window's edges only, and the growth per second
    // written. Nothing is judged. a and f come first so that the sampler is made once afterwards.
    internal sealed partial class G0Probe
    {
        private const double MemoryWindowSeconds = 45.0, MemorySettleSeconds = 3.0, MemoryToggleSeconds = 11.5;

        // The dummy's blit count of the calibration, kept to rebuild the dummy when the sampler is made again.
        private int keptDummyBlits = DummyFallbackBlits;

        private IEnumerator<ProbeWait> MemoryScenario()
        {
            foreach (ProbeWait w in WaitFor(() => HighLogic.LoadedScene == GameScenes.MAINMENU, 450)) yield return w;
            if (!waited)
            {
                Fail("the main menu did not come up");
                yield break;
            }
            scenarioT0 = Elapsed;
            Emit("G0.scene.mainmenu.reached_after_s", scenarioT0);
            yield return ProbeWait.Seconds(5);
            Run("Env", ReportEnvironment);
            Run("Base.switches", CloudsOffAndNoCap);
            sampler = G0Sampler.Get();
            yield return ProbeWait.Seconds(2);
            foreach (ProbeWait w in Guard("Base.calibrate", CalibrateDummy())) yield return w;
            keptDummyBlits = sampler.DummyBlits;

            foreach (ProbeWait w in Guard("scene.spacecenter", ToSpaceCenter())) yield return w;
            if (HighLogic.LoadedScene != GameScenes.SPACECENTER)
            {
                EndScenario();
                Fail("the Space Center did not come up");
                yield break;
            }
            foreach (ProbeWait w in Guard("scene.trackingstation", ToScene(GameScenes.TRACKSTATION))) yield return w;
            if (HighLogic.LoadedScene == GameScenes.TRACKSTATION)
            {
                Run("Base.switches", CloudsOffAndNoCap);
                foreach (ProbeWait w in Guard("M.tracking", MemoryWindows("tracking"))) yield return w;
            }
            foreach (ProbeWait w in Guard("scene.spacecenter2", ToScene(GameScenes.SPACECENTER))) yield return w;
            foreach (ProbeWait w in Guard("scene.flight", ToFlight())) yield return w;
            if (!FlightReady())
            {
                EndScenario();
                Fail("the flight did not start");
                yield break;
            }
            Run("Base.switches", CloudsOffAndNoCap);
            foreach (ProbeWait w in Guard("flight.vessels", OnlyOurPod())) yield return w;
            foreach (ProbeWait w in Guard("place.flight_10km", Place("flight_10km", PadLatitude, PadLongitude, 10000.0, false, 60.0, 30.0, 90.0))) yield return w;
            foreach (ProbeWait w in Guard("M.flight_10km", MemoryWindows("flight_10km"))) yield return w;
            EndScenario();
        }

        // The six windows of one place.
        private IEnumerable<ProbeWait> MemoryWindows(string place)
        {
            EmitText("G0.M." + place + ".gates_before", CloudGates.Describe(AtmospheresSettings.Number));
            // The base's EVE state: cleaned once here (no guard: EVE re-creates its objects at scene loads only, and the guard would be one more
            // thing on); the count at each window's end says whether it stayed clean.
            EmitText("G0.M." + place + ".eve_clean", EveBaseClean());
            // a: nothing.
            SamplerOff();
            foreach (ProbeWait w in MemoryWindow(place, "a_nothing", null)) yield return w;

            // f: the generator and the painter off as well.
            double weatherEffects = AtmospheresSettings.Number(AtmospheresSettings.Keys.WeatherEffects);
            SetSetting(AtmospheresSettings.Keys.WeatherEffects, 0.0);
            EmitText("G0.M." + place + ".f_switch", "weatherEffects " + Num(weatherEffects) + " -> 0 (" + CloudGates.Describe(AtmospheresSettings.Number)
                     + "; generator installed " + CloudGates.GeneratorInstalled(AtmospheresSettings.Number) + ", painter " + CloudGates.EvePainterOn(AtmospheresSettings.Number) + ")");
            foreach (ProbeWait w in MemoryWindow(place, "f_generator_painter_off", null)) yield return w;
            SetSetting(AtmospheresSettings.Keys.WeatherEffects, weatherEffects);

            // b to e: the sampler again, recording.
            SamplerOn();
            foreach (ProbeWait w in MemoryWindow(place, "b_sampler", null)) yield return w;
            sampler.DummyOn = true;
            foreach (ProbeWait w in MemoryWindow(place, "c_sampler_dummy", null)) yield return w;
            sampler.DummyOn = false;
            foreach (ProbeWait w in MemoryWindow(place, "d_sampler_dummy_toggled", ToggleDummy())) yield return w;
            sampler.DummyOn = false;
            sampler.CpuLoadOn = true;
            foreach (ProbeWait w in MemoryWindow(place, "e_sampler_loop", null)) yield return w;
            sampler.CpuLoadOn = false;
            EmitText("G0.M." + place + ".gates_after", CloudGates.Describe(AtmospheresSettings.Number));
        }

        private void SamplerOff()
        {
            G0Sampler.Release();
            sampler = null;
        }

        private void SamplerOn()
        {
            if (sampler != null) return;
            sampler = G0Sampler.Get();
            sampler.BuildDummy(keptDummyBlits, Math.Max(64, Screen.width), Math.Max(64, Screen.height));
        }

        // The dummy switched every 11.5 s over the window (the base's A-B rhythm).
        private IEnumerable<ProbeWait> ToggleDummy()
        {
            double end = Time.realtimeSinceStartup + MemoryWindowSeconds;
            bool on = false;
            while (Time.realtimeSinceStartup < end)
            {
                on = !on;
                sampler.DummyOn = on;
                yield return ProbeWait.Seconds(Math.Min(MemoryToggleSeconds, Math.Max(0.1, end - Time.realtimeSinceStartup)));
            }
        }

        // One window: memory at the start and the end, the sampler recording where it exists, body (the toggling) or a plain wait.
        private IEnumerable<ProbeWait> MemoryWindow(string place, string what, IEnumerable<ProbeWait> body)
        {
            yield return ProbeWait.Seconds(MemorySettleSeconds);
            G0Memory.Reading before = G0Memory.Read();
            double t0 = Time.realtimeSinceStartup;
            int frame0 = Time.frameCount;
            if (sampler != null) sampler.BeginWindow();
            if (body != null)
            {
                foreach (ProbeWait w in body) yield return w;
            }
            else
            {
                yield return ProbeWait.Seconds(MemoryWindowSeconds);
            }
            G0Window window = sampler != null ? sampler.EndWindow() : null;
            double seconds = Time.realtimeSinceStartup - t0;
            G0Memory.Reading after = G0Memory.Read();
            string p = "G0.M." + place + "." + what + ".";
            Emit(p + "seconds", seconds);
            EmitMemoryPair(p + "working_set", before.WorkingSetMb, after.WorkingSetMb, seconds);
            EmitMemoryPair(p + "private", before.PrivateMb, after.PrivateMb, seconds);
            EmitMemoryPair(p + "unity_allocated", before.UnityAllocatedMb, after.UnityAllocatedMb, seconds);
            EmitMemoryPair(p + "unity_reserved", before.UnityReservedMb, after.UnityReservedMb, seconds);
            EmitMemoryPair(p + "mono_used", before.MonoUsedMb, after.MonoUsedMb, seconds);
            EmitText(p + "method", after.Method);
            if (window != null)
            {
                Emit(p + "frames", window.Frames.Length);
                Emit(p + "frame_ms", G0Stats.Summarise(window.FrameBatches(f => f.FrameMs)).Mean);
                Emit(p + "foreign_log_lines_per_s", seconds > 0 ? window.ForeignLogLines / seconds : double.NaN);
            }
            else
            {
                Emit(p + "frames", Time.frameCount - frame0);
            }
            if (evePresent) Emit(p + "eve_cloud_objects", CloudsObjectCount());
            Say("memory " + place + " " + what + ": working set " + Num(before.WorkingSetMb) + " -> " + Num(after.WorkingSetMb) + " MB, Unity allocated "
                + Num(before.UnityAllocatedMb) + " -> " + Num(after.UnityAllocatedMb) + " MB in " + Num(seconds) + " s");
        }

        private void EmitMemoryPair(string prefix, double before, double after, double seconds)
        {
            Emit(prefix + "_before_mb", before);
            Emit(prefix + "_after_mb", after);
            Emit(prefix + "_mb_per_s", seconds > 0 ? (after - before) / seconds : double.NaN);
        }
    }
}
