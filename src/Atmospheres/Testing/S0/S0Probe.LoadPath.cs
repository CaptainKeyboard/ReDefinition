using System;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // LOAD PATH IN GAME (D-GF-105 "Vorab rechnen + einblenden"; .local/work/s0/global-feed/LOAD-PATH-DESIGN.md; start k20l, S0Cells.K20l):
    //   lp.menu       the host switched on in the main menu (the rasters released): after LoadMenuSeconds the phase it reached, the scene its
    //                 field build started in, the menu's fps and the pot's rows (producers are held on the menu clock);
    //   lp.ksc        the probe save loaded THE MAIN MENU'S WAY (LoadSFSFile, LoadGameCfg, UpdateScenarioModules, onGameStatePostLoad, the
    //                 Space Center: KSP MainMenu.OnLoadDialogPipelineFinished / Game.Start, decompiled 1.12), so the load is a GameLoaded
    //                 cut as a player's; the noon search; then the pre-warm until the chain's first front is shown and its fade ended
    //                 (<= LoadKscWaitSeconds): the seconds from the Space Center's arrival to the field built, bound, the generator started,
    //                 its first keyframe, the first front; the Space Center's fps, frame p95 / p99 / max (real frames) and the pot's rows;
    //   lp.flight     after scene.flight: the first flight tick against the first frame that drew clouds from a chain front (seconds and
    //                 frames; target 0), whether the front and the generator's bracket were there at the entry, the generator's cuts kept;
    //   lp.standin    at the cell's view the test switch ColdRestart (the generator's keyframes and the tier's states dropped, the chain's
    //                 next front forced): seconds to the tier's stand-in front and to the generator's front, the fades, their real seconds and
    //                 largest weight step, fps and frame p95 over the event, the pot's rows, a picture of the stand-in and of the detail;
    //   lp.quickload  KSP's quicksave (startScene FLIGHT) and, LoadQuickRunSeconds later, KSP's quickload path (LoadSFSFile, LoadGameCfg,
    //                 UpdateScenarioModules, onGameStatePostLoad, StartAndFocusVessel: QuickSaveLoad.onQuickloadPipelineFinished): the reset
    //                 seen, the keyframes kept or dropped, the cross-fade's start and end after the flight is ready, its real seconds, fps,
    //                 a picture. The quicksave file is deleted at the end.
    internal sealed partial class S0Probe
    {
        private const string QuickName = "s0-loadpath-quick";

        private IEnumerable<ProbeWait> LoadMenuCell(string p)
        {
            Row(p + "scene", HighLogic.LoadedScene.ToString());
            // check F5 (b): what the main menu has of the game's objects (the host's preconditions: GameGlobals.Present, the thermal probe's
            // Planetarium and its Sun, the home body)
            MenuObjectRows(p + "at_start.");
            TerrainRasterModule.Hold = false;
            // the KSC baseline start (k20lb) keeps the host off: the same menu and Space Center without the pre-warm
            bool baseline = S0Cells.LoadBaseline(start);
            Emit(p + "baseline", baseline);
            if (!baseline) S0HostSwitch.Set(true);
            double t0 = WeatherHost.PotClockS();
            var frames = new FrameLog();
            double end = Time.realtimeSinceStartup + S0Cells.LoadMenuSeconds;
            while (Time.realtimeSinceStartup < end)
            {
                frames.Add(Time.unscaledDeltaTime * 1000.0);
                yield return ProbeWait.Frames(1);
            }
            MenuObjectRows(p + "at_end.");
            Row(p + "host_status", S0FieldHost.Status ?? "");
            Row(p + "build_scene", S0FieldHost.BuildScene ?? "");
            Row(p + "bind_scene", S0FieldHost.BindScene ?? "");
            Emit(p + "field_built", S0FieldHost.Built != null);
            Emit(p + "bound", S0FieldHost.Running);
            FrameRows(p, frames);
            BackgroundGpuPot pot = WeatherHost.Pot;
            if (pot != null) PotRows(p, pot.WindowOf(t0, WeatherHost.PotClockS()));
        }

        private IEnumerable<ProbeWait> LoadKscCell(string p)
        {
            LoadingRows();
            TerrainRasterModule.Hold = false;
            string folder = G0Scenes.SaveFolderName;
            string name = File.Exists(Path.Combine(Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, "saves"), folder), "probe.sfs")) ? "probe" : "persistent";
            ConfigNode node = GamePersistence.LoadSFSFile(name, folder);
            Game game = node != null ? GamePersistence.LoadGameCfg(node, name, true, false) : null;
            if (game == null)
            {
                Row(p + "error", "no save " + folder + "/" + name);
                yield break;
            }
            long resets0 = TimeService.Running ? TimeService.Current.GameResetCounter : 0;
            double tLoad = Time.realtimeSinceStartup;
            GamePersistence.UpdateScenarioModules(game);
            HighLogic.SaveFolder = folder;
            HighLogic.CurrentGame = game;
            GameEvents.onGameStatePostLoad.Fire(node);
            HighLogic.LoadScene(GameScenes.SPACECENTER);
            foreach (ProbeWait w in scenes.WaitFor(() => HighLogic.LoadedScene == GameScenes.SPACECENTER, 240.0)) yield return w;
            Emit(p + "arrived", scenes.Waited);
            Emit(p + "load_s", Time.realtimeSinceStartup - tLoad);
            if (!scenes.Waited) yield break;
            double arrival = WeatherHost.PotClockS();
            Row(p + "host_status_at_arrival", S0FieldHost.Status ?? "");
            Emit(p + "field_built_at_arrival", S0FieldHost.Built != null);
            Emit(p + "bound_at_arrival", S0FieldHost.Running);
            foreach (ProbeWait w in scenes.NoonSearch(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, NoonElevationDeg)) yield return w;
            Preconditions("spacecenter");
            // the pre-warm: each step's first time after the arrival (s; 0 when it stood already)
            double built = double.NaN, bound = double.NaN, genStarted = double.NaN, keyframe = double.NaN, front = double.NaN;
            var frames = new FrameLog();
            double end = Time.realtimeSinceStartup + S0Cells.LoadKscWaitSeconds;
            bool done = false, baseline = S0Cells.LoadBaseline(start);
            Emit(p + "baseline", baseline);
            while (Time.realtimeSinceStartup < end)
            {
                double now = WeatherHost.PotClockS() - arrival;
                // the baseline (host off): the same window from the arrival as the pre-warm's
                if (baseline)
                {
                    if (now >= S0Cells.LoadKscBaselineSeconds) break;
                    frames.Add(Time.unscaledDeltaTime * 1000.0);
                    yield return ProbeWait.Frames(1);
                    continue;
                }
                if (double.IsNaN(built) && S0FieldHost.Built != null) built = now;
                if (double.IsNaN(bound) && S0FieldHost.Running) bound = now;
                if (double.IsNaN(genStarted) && (WeatherHost.GeneratorStatus ?? "").StartsWith("started", StringComparison.Ordinal)) genStarted = now;
                if (double.IsNaN(keyframe) && WeatherHost.GeneratorKeyframesReady > 0) keyframe = now;
                if (double.IsNaN(front) && S0FieldHost.ChainBound) front = now;
                if (S0FieldHost.ChainBound && !S0FieldHost.ChainFading && !WeatherHost.StandInWanted)
                {
                    done = true;
                    break;
                }
                frames.Add(Time.unscaledDeltaTime * 1000.0);
                yield return ProbeWait.Frames(1);
            }
            double tEnd = WeatherHost.PotClockS();
            Emit(p + "prewarm_done", done);
            Emit(p + "prewarm_s", tEnd - arrival);
            Emit(p + "field_built_s", built);
            Emit(p + "bound_s", bound);
            Emit(p + "generator_started_s", genStarted);
            Emit(p + "first_keyframe_s", keyframe);
            Emit(p + "first_front_s", front);
            Emit(p + "game_resets", TimeService.Running ? TimeService.Current.GameResetCounter - resets0 : -1);
            Row(p + "build_scene", S0FieldHost.BuildScene ?? "");
            Row(p + "bind_scene", S0FieldHost.BindScene ?? "");
            Row(p + "generator_status", WeatherHost.GeneratorStatus ?? "");
            Emit(p + "field_build_s", S0FieldHost.BuildSeconds);
            Row(p + "tables", S0FieldHost.TablesNote ?? "none");
            Emit(p + "initial_builds", WeatherHost.InitialBuilds);
            Emit(p + "fades", S0FieldHost.ChainFades);
            Emit(p + "standin_fronts", S0FieldHost.StandInFronts);
            Emit(p + "vram.weather_total_mb", WeatherHost.GeneratorVramMb + WeatherHost.WarpTierVramMb + S0FieldHost.ChainVramMb + S0FieldHost.TerrainChainVramMb
                                              + S0FieldHost.FieldGpuBytes / 1048576.0);
            // the Space Center's own frames while it pre-warmed (50 fps rule, D-FPS-8): the real frame times and the pot's B / guard
            FrameRows(p, frames);
            BackgroundGpuPot pot = WeatherHost.Pot;
            if (pot != null)
            {
                PotRows(p, pot.WindowOf(arrival, tEnd));
                Emit(p + "pot.guard_triggers", pot.GuardTriggers);
            }
        }

        private IEnumerable<ProbeWait> LoadFlightCell(string p)
        {
            foreach (ProbeWait w in scenes.WaitFor(() => !double.IsNaN(S0FieldHost.FlightCloudS), 30.0)) yield return w;
            Emit(p + "entries", S0FieldHost.FlightEntries);
            Emit(p + "front_at_entry", S0FieldHost.FlightEntryHadFront);
            Emit(p + "generator_warm_at_entry", S0FieldHost.FlightEntryWarm);
            Emit(p + "clouds_drawn", !double.IsNaN(S0FieldHost.FlightCloudS));
            // the first flight frame to the first cloud frame (target 0: the pre-warmed shown pair on the first drawn flight frame)
            Emit(p + "to_clouds_s", S0FieldHost.FlightCloudS - S0FieldHost.FlightEntryS);
            Emit(p + "to_clouds_frames", double.IsNaN(S0FieldHost.FlightCloudS) ? double.NaN : S0FieldHost.FlightCloudFrame - S0FieldHost.FlightEntryFrame);
            Emit(p + "generator_cuts_kept", WeatherHost.GeneratorCutsKept);
            Emit(p + "generator_cuts_dropped", WeatherHost.GeneratorCutsDropped);
            Emit(p + "initial_builds", WeatherHost.InitialBuilds);
            Emit(p + "reset_initial_builds", WeatherHost.ResetInitialBuilds);
            Emit(p + "fades", S0FieldHost.ChainFades);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
        }

        private IEnumerable<ProbeWait> LoadStandInCell(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            int fades0 = S0FieldHost.ChainFades, fronts0 = S0FieldHost.StandInFronts;
            long standIn0 = WeatherHost.StandInFrames, fadeMixes0 = S0FieldHost.FadeStepMixes;
            int genFronts0 = S0FieldHost.GeneratorFronts;
            double t0 = WeatherHost.PotClockS();
            WeatherHost.ColdRestartWanted = true;
            var frames = new FrameLog();
            double tier = double.NaN, firstFade = double.NaN;
            double end = Time.realtimeSinceStartup + S0Cells.LoadEventWaitSeconds;
            while (Time.realtimeSinceStartup < end)
            {
                double now = WeatherHost.PotClockS() - t0;
                if (double.IsNaN(firstFade) && S0FieldHost.ChainFades > fades0) firstFade = now;
                if (S0FieldHost.StandInFronts > fronts0 && !S0FieldHost.ChainFading)
                {
                    tier = now;
                    break;
                }
                if (S0FieldHost.ChainFades > fades0 && !S0FieldHost.ChainFading && !WeatherHost.StandInWanted && !S0FieldHost.ChainShowsWarpTier) break;
                frames.Add(Time.unscaledDeltaTime * 1000.0);
                yield return ProbeWait.Frames(1);
            }
            Emit(p + "first_fade_s", firstFade);
            Emit(p + "standin_shown_s", tier);
            double standinFadeS = S0FieldHost.ChainLastFadeS;
            if (!double.IsNaN(tier))
            {
                foreach (ProbeWait w in Picture(p, "standin")) yield return w;
            }
            double detail = double.NaN;
            end = Time.realtimeSinceStartup + S0Cells.LoadEventWaitSeconds;
            while (Time.realtimeSinceStartup < end)
            {
                if (S0FieldHost.ChainFades > fades0 && !S0FieldHost.ChainFading && !WeatherHost.StandInWanted && !S0FieldHost.ChainShowsWarpTier)
                {
                    detail = WeatherHost.PotClockS() - t0;
                    break;
                }
                frames.Add(Time.unscaledDeltaTime * 1000.0);
                yield return ProbeWait.Frames(1);
            }
            double tEnd = WeatherHost.PotClockS();
            Emit(p + "detail_shown_s", detail);
            GeneratorFrontRows(p, t0, genFronts0);
            Emit(p + "fade_step_mixes", S0FieldHost.FadeStepMixes - fadeMixes0);
            Emit(p + "cold_restarts", WeatherHost.ColdRestarts);
            Emit(p + "fades", S0FieldHost.ChainFades - fades0);
            Emit(p + "standin_fronts", S0FieldHost.StandInFronts - fronts0);
            Emit(p + "standin_frames", WeatherHost.StandInFrames - standIn0);
            Emit(p + "standin_fade_real_s", standinFadeS);
            Emit(p + "detail_fade_real_s", S0FieldHost.ChainLastFadeS);
            Emit(p + "fade_max_step_w", S0FieldHost.ChainFadeMaxStepW);
            Emit(p + "fade_s_design", DensityField.Chain.FieldChainClock.FieldFadeS);
            Row(p + "warp_tier_status", WeatherHost.WarpTierStatus ?? "");
            FrameRows(p, frames);
            BackgroundGpuPot pot = WeatherHost.Pot;
            if (pot != null) PotRows(p, pot.WindowOf(t0, tEnd));
            foreach (ProbeWait w in Picture(p, "detail")) yield return w;
        }

        private IEnumerable<ProbeWait> LoadQuickloadCell(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            string folder = HighLogic.SaveFolder;
            // KSP's quicksave (QuickSaveLoad.quickSave: the game updated, startScene FLIGHT)
            Game save = HighLogic.CurrentGame.Updated();
            save.startScene = GameScenes.FLIGHT;
            GamePersistence.SaveGame(save, QuickName, folder, SaveMode.OVERWRITE);
            yield return ProbeWait.Seconds(S0Cells.LoadQuickRunSeconds);
            int fades0 = S0FieldHost.ChainFades, kept0 = WeatherHost.GeneratorCutsKept, dropped0 = WeatherHost.GeneratorCutsDropped;
            int fronts0 = S0FieldHost.StandInFronts, genFronts0 = S0FieldHost.GeneratorFronts;
            long fadeMixes0 = S0FieldHost.FadeStepMixes;
            double seen0 = WeatherHost.ResetSeenAtS;
            int taken0 = WeatherHost.Initials.Resets;
            world.StopHold();
            double tLoad = Time.realtimeSinceStartup;
            try
            {
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                // KSP's quickload path (QuickSaveLoad.onQuickloadPipelineFinished; this game's version needs no upgrade pipeline)
                ConfigNode node = GamePersistence.LoadSFSFile(QuickName, folder);
                Game game = node != null ? GamePersistence.LoadGameCfg(node, QuickName, true, false) : null;
                if (game == null || game.flightState == null)
                {
                    Row(p + "error", "the quicksave could not be read");
                    yield break;
                }
                GamePersistence.UpdateScenarioModules(game);
                GameEvents.onGameStatePostLoad.Fire(node);
                FlightDriver.StartAndFocusVessel(game, game.flightState.activeVesselIdx);
                foreach (ProbeWait w in scenes.WaitFor(scenes.FlightReady, 60.0)) yield return w;
            }
            finally
            {
                MarkProbeWork(false);
                DeleteQuicksave(folder);
            }
            Emit(p + "flight_ready", scenes.Waited);
            Emit(p + "load_s", Time.realtimeSinceStartup - tLoad);
            if (!scenes.Waited) yield break;
            foreach (ProbeWait w in scenes.WaitFor(() => !(WeatherHost.ResetSeenAtS == seen0) && !double.IsNaN(WeatherHost.ResetSeenAtS),
                         S0Cells.ResetSeenWaitSeconds)) yield return w;
            Emit(p + "reset_seen", scenes.Waited);
            double tReset = WeatherHost.ResetSeenAtS;
            foreach (ProbeWait w in scenes.OnlyOurPod()) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            // the cross-fade: its start and the end of the last fade (old -> new; old -> stand-in -> detail when the bracket was dropped)
            var frames = new FrameLog();
            double firstFade = double.NaN, caught = double.NaN;
            double end = Time.realtimeSinceStartup + S0Cells.LoadEventWaitSeconds;
            while (Time.realtimeSinceStartup < end)
            {
                double now = WeatherHost.PotClockS() - tReset;
                if (double.IsNaN(firstFade) && S0FieldHost.ChainFades > fades0) firstFade = now;
                if (S0FieldHost.ChainFades > fades0 && !S0FieldHost.ChainFading && !WeatherHost.StandInWanted && !S0FieldHost.ChainShowsWarpTier)
                {
                    caught = now;
                    break;
                }
                frames.Add(Time.unscaledDeltaTime * 1000.0);
                yield return ProbeWait.Frames(1);
            }
            double tEnd = WeatherHost.PotClockS();
            // the weather took the load once (one owner)
            Emit(p + "resets_taken", WeatherHost.Initials.Resets - taken0);
            Emit(p + "first_fade_s", firstFade);
            Emit(p + "caught_up_s", caught);
            GeneratorFrontRows(p, tReset, genFronts0);
            Emit(p + "fade_step_mixes", S0FieldHost.FadeStepMixes - fadeMixes0);
            Emit(p + "fades", S0FieldHost.ChainFades - fades0);
            Emit(p + "standin_fronts", S0FieldHost.StandInFronts - fronts0);
            Emit(p + "generator_cuts_kept", WeatherHost.GeneratorCutsKept - kept0);
            Emit(p + "generator_cuts_dropped", WeatherHost.GeneratorCutsDropped - dropped0);
            Emit(p + "last_fade_real_s", S0FieldHost.ChainLastFadeS);
            Emit(p + "fade_max_step_w", S0FieldHost.ChainFadeMaxStepW);
            Emit(p + "reset_initial_builds", WeatherHost.ResetInitialBuilds);
            FrameRows(p, frames);
            BackgroundGpuPot pot = WeatherHost.Pot;
            if (pot != null && !double.IsNaN(tReset)) PotRows(p, pot.WindowOf(tReset, tEnd));
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            foreach (ProbeWait w in Picture(p, double.IsNaN(caught) ? "catching_up" : "caught_up")) yield return w;
        }

        private void MenuObjectRows(string q)
        {
            Emit(q + "flight_globals", GameGlobals.Present);
            Emit(q + "planetarium", Planetarium.fetch != null);
            Emit(q + "sun", Planetarium.fetch != null && Planetarium.fetch.Sun != null);
            Emit(q + "home_body", GameGlobals.HomeBody != null);
        }

        private static void DeleteQuicksave(string folder)
        {
            string dir = Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, "saves"), folder);
            foreach (string ext in new[] { ".sfs", ".loadmeta" })
            {
                try
                {
                    string f = Path.Combine(dir, QuickName + ext);
                    if (File.Exists(f)) File.Delete(f);
                }
                catch (Exception)
                {
                    // a file left behind is the runner's to restore; the rows do not depend on it
                }
            }
        }

        // the real frames of a wait (ms): count, fps from their sum, p95 / p99 / max; LOAD PATH k20l 215558 (KSC p99 66.7, max 808.8 ms
        // while the host's tick never went above 21.7 ms): per slow frame (> 20 ms) whether a garbage collection ran in it and what the
        // field host's tick and its staged starts took in it, so the next run names the cause
        private void FrameRows(string p, FrameLog frames)
        {
            List<double> ms = frames.Ms;
            Emit(p + "frames.count", ms.Count);
            if (ms.Count == 0) return;
            double sum = 0.0;
            foreach (double f in ms) sum += f;
            var s = new List<double>(ms);
            s.Sort();
            Emit(p + "frames.fps", sum > 0.0 ? 1000.0 * ms.Count / sum : double.NaN);
            Emit(p + "frames.p95_ms", s[Math.Min(s.Count - 1, (int)Math.Ceiling(0.95 * s.Count) - 1)]);
            Emit(p + "frames.p99_ms", s[Math.Min(s.Count - 1, (int)Math.Ceiling(0.99 * s.Count) - 1)]);
            Emit(p + "frames.max_ms", s[s.Count - 1]);
            int slow = 0, slowGc = 0, slowHost = 0, gcFrames = 0;
            double gcMax = double.NaN, slowNoGcNoHostMax = double.NaN, hostMax = double.NaN;
            for (int i = 0; i < ms.Count; i++)
            {
                bool gc = frames.Gc[i];
                if (gc)
                {
                    gcFrames++;
                    gcMax = double.IsNaN(gcMax) ? ms[i] : Math.Max(gcMax, ms[i]);
                }
                if (ms[i] <= BackgroundGpuPot.FrameTargetMs) continue;
                slow++;
                bool host = frames.HostMs[i] > 0.25 * ms[i];
                if (gc) slowGc++;
                if (host) slowHost++;
                hostMax = double.IsNaN(hostMax) ? frames.HostMs[i] : Math.Max(hostMax, frames.HostMs[i]);
                if (!gc && !host) slowNoGcNoHostMax = double.IsNaN(slowNoGcNoHostMax) ? ms[i] : Math.Max(slowNoGcNoHostMax, ms[i]);
            }
            Emit(p + "frames.gc_frames", gcFrames);
            Emit(p + "frames.gc_frame_ms_max", gcMax);
            Emit(p + "frames.over20", slow);
            Emit(p + "frames.over20_with_gc", slowGc);
            Emit(p + "frames.over20_host_quarter", slowHost);
            Emit(p + "frames.over20_host_tick_ms_max", hostMax);
            Emit(p + "frames.over20_other_ms_max", slowNoGcNoHostMax);
            // core contention (check (3), k20l 220647): the busy cores of the process in the "other" slow frames against the ordinary ones
            double otherCores = 0.0, okCores = 0.0;
            int otherN = 0, okN = 0;
            for (int i = 0; i < ms.Count; i++)
            {
                double cores = frames.Cores[i];
                if (double.IsNaN(cores)) continue;
                if (ms[i] <= BackgroundGpuPot.FrameTargetMs)
                {
                    okCores += cores;
                    okN++;
                }
                else if (!frames.Gc[i] && !(frames.HostMs[i] > 0.25 * ms[i]))
                {
                    otherCores += cores;
                    otherN++;
                }
            }
            Emit(p + "frames.cores_mean", okN > 0 ? okCores / okN : double.NaN);
            Emit(p + "frames.over20_other_cores_mean", otherN > 0 ? otherCores / otherN : double.NaN);
            Emit(p + "frames.cpu_cores_machine", Environment.ProcessorCount);
            // the bytes allocated over the window (managed heap growth between frames, all threads) and the heap at its end
            Emit(p + "frames.alloc_mb", frames.AllocatedBytes / 1048576.0);
            Emit(p + "frames.heap_mb", frames.HeapBytes / 1048576.0);
            Emit(p + "frames.worker_cap", WeatherHost.CapThreads);
        }

        // the frames of a wait: each frame's real ms (Time.unscaledDeltaTime read in the frame after), whether a gen-0 garbage collection
        // ran since the last sample, and the field host's tick ms of the frame measured (S0FieldHost.LastTickMs, read one frame earlier:
        // the probe's module ticks after the host's in the same Update)
        private sealed class FrameLog
        {
            internal readonly List<double> Ms = new List<double>(), HostMs = new List<double>(), Cores = new List<double>();
            internal readonly List<bool> Gc = new List<bool>();
            private int gcCount = GC.CollectionCount(0);
            private double hostPrev = double.NaN;
            // the process's CPU time (all threads): its growth over a frame / the frame's real ms = the cores the game and our workers kept busy
            private readonly System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess();
            private double cpuPrev = double.NaN;

            internal void Add(double ms)
            {
                int c = GC.CollectionCount(0);
                Ms.Add(ms);
                Gc.Add(c != gcCount);
                gcCount = c;
                HostMs.Add(double.IsNaN(hostPrev) ? 0.0 : hostPrev);
                hostPrev = S0FieldHost.LastTickMs;
                process.Refresh();
                double cpu = process.TotalProcessorTime.TotalMilliseconds;
                Cores.Add(double.IsNaN(cpuPrev) || !(ms > 0.0) ? double.NaN : (cpu - cpuPrev) / ms);
                cpuPrev = cpu;
                // the managed heap's growth between samples (all threads; a collection's drop is not counted): the bytes allocated
                long heap = GC.GetTotalMemory(false);
                if (heapPrev >= 0 && heap > heapPrev) AllocatedBytes += heap - heapPrev;
                heapPrev = heap;
                HeapBytes = heap;
            }

            private long heapPrev = -1;
            internal long AllocatedBytes, HeapBytes;
        }
    }
}
