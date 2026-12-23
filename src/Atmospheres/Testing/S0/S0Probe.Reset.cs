using System.Collections.Generic;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // AUDIT 2026-12-21 H2 / H4 IN GAME (bugs-a2; DESIGN-GPU-FIELD-REV4 B1 guard, B3 initial build, C.1 event classes). The k20r start's
    // cell a2.reset:
    //   first_load  the pot's record over the host's time so far (BackgroundGpuPot.WindowOf over every recorded frame): the frames of the
    //               body's open first load (bind -> initial build) and of them the frames under the guard (H2: 0 by construction), the
    //               initial-build frames, the guard's triggers;
    //   before      at the cell's view (low_above, a heavy view: ordinary B well below B_init) ResetRunSeconds of ordinary weather: the
    //               pot's B over them (the ordinary budget the catch-up would have without H4);
    //   revert      a post-init snapshot taken by the probe (FlightDriver.PostInitState: the game as it stands, the pod held at the view),
    //               ResetRunSeconds later KSP's own revert (FlightDriver.RevertToLaunch: onGameStatePostLoad, OnRevertToLaunchFlightState,
    //               the flight scene loaded again; the UT goes back, a Revert cut, the generator's keyframes dropped: a cold catch-up);
    //               the wait for the host's reset (WeatherHost.ResetInitialBuilds, ResetSeenAtS), the pod placed at the view again, the
    //               wait for the first chain bake after the reset (the cold catch-up on screen, bound ResetCatchUpWaitSeconds);
    //               rows: reset_seen, initial_started, catch_up_s (reset -> first bake), the pot over the first InitialRealS after the
    //               reset (initial frames, B mean / min, guard frames, fps from the pot's frames) and over the whole catch-up, and a picture.
    // Expected (rev 4 C.3): the catch-up runs at B_init (min(2.31, 22.22 - 0.05 - p95 base) ms) for <= 3 s, ~45 fps allowed, no guard frame.
    internal sealed partial class S0Probe
    {
        private IEnumerable<ProbeWait> GameResetCell(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            BackgroundGpuPot pot = WeatherHost.Pot;
            if (pot == null)
            {
                Row(p + "state", "not run: no pot (the host is not running)");
                yield break;
            }
            // H2: the first load's frames (the host's whole record so far: the bind is part of host.build)
            PotWindow all = pot.WindowOf(double.NegativeInfinity, double.PositiveInfinity);
            Emit(p + "first_load.frames", all.FirstLoadFrames);
            Emit(p + "first_load.guard_frames", all.FirstLoadGuardFrames);
            Emit(p + "first_load.initial_frames", all.InitialFrames);
            Emit(p + "first_load.guard_frames_all", all.GuardFrames);
            Emit(p + "first_load.guard_triggers", pot.GuardTriggers);
            Emit(p + "first_load.initial_builds", WeatherHost.InitialBuilds);

            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            // the snapshot the revert goes back to (KSP takes it at a launch; the probe's flight comes from a saved game, so it has none)
            FlightDriver.PostInitState = new GameBackup(HighLogic.CurrentGame.Updated());
            double before0 = WeatherHost.PotClockS();
            yield return ProbeWait.Seconds(S0Cells.ResetRunSeconds);
            PotRows(p + "before.", pot.WindowOf(before0, WeatherHost.PotClockS()));
            Emit(p + "before.guard_triggers", pot.GuardTriggers);

            int resets0 = WeatherHost.ResetInitialBuilds, initials0 = WeatherHost.InitialBuilds;
            long guards0 = pot.GuardTriggers;
            double seen0 = WeatherHost.ResetSeenAtS;
            long gameResets0 = TimeService.Current.GameResetCounter;
            int taken0 = WeatherHost.Initials.Resets;
            world.StopHold();
            double t0 = Time.realtimeSinceStartup;
            try
            {
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                FlightDriver.RevertToLaunch();
                foreach (ProbeWait w in scenes.WaitFor(scenes.FlightReady, 60.0)) yield return w;
            }
            finally
            {
                MarkProbeWork(false);
            }
            Emit(p + "revert.flight_ready", scenes.Waited);
            Emit(p + "revert.load_s", Time.realtimeSinceStartup - t0);
            if (!scenes.Waited) yield break;
            foreach (ProbeWait w in scenes.WaitFor(() => !(WeatherHost.ResetSeenAtS == seen0) && !double.IsNaN(WeatherHost.ResetSeenAtS),
                         S0Cells.ResetSeenWaitSeconds)) yield return w;
            bool seen = scenes.Waited;
            Emit(p + "revert.reset_seen", seen);
            Emit(p + "revert.game_resets", TimeService.Current.GameResetCounter - gameResets0);
            Emit(p + "revert.initial_started", WeatherHost.ResetInitialBuilds - resets0);
            Emit(p + "revert.initial_builds", WeatherHost.InitialBuilds - initials0);
            if (!seen) yield break;
            double tReset = WeatherHost.ResetSeenAtS;
            int bakes0 = S0FieldHost.ChainBakes, fronts0 = S0FieldHost.GeneratorFronts;
            foreach (ProbeWait w in scenes.OnlyOurPod()) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            // the cold catch-up on screen: the first chain bake after the reset (its bracket needs the generator's keyframes at the new UT)
            // LOAD PATH: the generator's own front (not the warp tier's stand-in), its fade ended
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChainBakes > bakes0 && GeneratorWeatherShown(),
                         S0Cells.ResetCatchUpWaitSeconds)) yield return w;
            double tCaught = WeatherHost.PotClockS();
            Emit(p + "revert.caught_up", scenes.Waited);
            // the weather took the revert once (one owner)
            Emit(p + "revert.resets_taken", WeatherHost.Initials.Resets - taken0);
            GeneratorFrontRows(p + "revert.", tReset, fronts0);
            Emit(p + "revert.catch_up_s", tCaught - tReset);
            // the initial window (B_init, <= InitialRealS) and the whole catch-up; fps from the pot's frames over each window's seconds
            double initialEnd = System.Math.Min(tCaught, tReset + BackgroundGpuPot.InitialRealS);
            PotWindow initial = pot.WindowOf(tReset, initialEnd), catchUp = pot.WindowOf(tReset, tCaught);
            PotRows(p + "initial.", initial);
            Emit(p + "initial.fps", initialEnd > tReset ? initial.Frames / (initialEnd - tReset) : double.NaN);
            PotRows(p + "catch_up.", catchUp);
            Emit(p + "catch_up.fps", tCaught > tReset ? catchUp.Frames / (tCaught - tReset) : double.NaN);
            Emit(p + "revert.guard_triggers", pot.GuardTriggers - guards0);
            Emit(p + "revert.initial_cap_ms", BackgroundGpuPot.InitialCapMs);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "chain_status", S0FieldHost.ChainStatus ?? "");
            Emit(p + "chain_failures", S0FieldHost.ChainFailures);
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in Picture(p, scenes.Waited ? "caught_up" : "catching_up")) yield return w;
        }

        // one pot window's rows: frames, the window's real seconds by its frames' clock and fps, B mean / min / p95, the realised spend,
        // the initial, guard and first-load frames
        private void PotRows(string q, PotWindow x)
        {
            Emit(q + "pot.frames", x.Frames);
            Emit(q + "pot.b_ms_mean", x.BMean);
            Emit(q + "pot.b_ms_min", x.BMin);
            Emit(q + "pot.b_ms_p95", x.BP95);
            Emit(q + "pot.spent_ms_mean", x.SpentMean);
            Emit(q + "pot.spent_ms_p95", x.SpentP95);
            Emit(q + "pot.initial_frames", x.InitialFrames);
            Emit(q + "pot.guard_frames", x.GuardFrames);
            Emit(q + "pot.first_load_frames", x.FirstLoadFrames);
        }
    }
}
