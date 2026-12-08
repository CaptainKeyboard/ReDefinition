using System;
using System.Collections.Generic;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // The measured base (P9-v4 3.1 T1, without PresentMon): per view A-B-A-B, A with the stand-in load off and B with it on, each window cut
    // into 10 batches; the A windows give the base, the B windows the stand-in's direct timings, B minus A its on-minus-off. The window is
    // 10 s; after the first A window it is raised to 20 or 40 s where the GPU half-width (P9-v4 2.1: <= 0.22 ms for the fps rule) needs it
    // and the start's time allows.
    internal sealed partial class G0Probe
    {
        private static readonly double[] WindowLengths = { 10.0, 20.0, 40.0 };

        // The base views in the order the scenario measures them (G0-PLAN's standard views that one start reaches: KSC ground, tracking
        // station, a flight view at the ground, 10 km, orbit day, map view, and the terminator where the budget leaves room for it; the
        // inside-cloud stand-in and the heavy-cover spot need the new clouds or a forced weather and are not part of this base).
        internal static readonly string[] BaseViews = { "ksc", "tracking", "flight_ground", "flight_10km", "orbit_day", "terminator", "map" };

        // The view that is measured only where the budget leaves room (fix round 1, NEW 2).
        internal const string OptionalView = "terminator";
        private const double FirstWindowSeconds = 10.0, SwitchSettleSeconds = 1.5, ViewSettleSeconds = 4.0;

        // One view at 10 s windows: the settle and four windows with their settles.
        private const double MinimumViewSeconds = ViewSettleSeconds + 4.0 * (FirstWindowSeconds + SwitchSettleSeconds);

        // The dummy pass's target and the most blits it may take.
        private const double DummyTargetMs = 2.0;
        private const int DummyMaxBlits = 400, DummyStartBlits = 8, DummyFallbackBlits = 12;

        // Whether the proxy's timestamps arrive (set by the calibration).
        private bool gpuLive;

        // The dummy: blits of a float target of the screen's size, scaled until the pass takes about 2 ms of GPU time where the timestamps
        // are there; a fixed count without them (its cost is then known only from the frame time's on-minus-off, and only where the GPU
        // bounds the frame).
        private IEnumerable<ProbeWait> CalibrateDummy()
        {
            int width = Math.Max(64, Screen.width), height = Math.Max(64, Screen.height);
            double end = Time.realtimeSinceStartup + 5.0;
            while (Time.realtimeSinceStartup < end && sampler.GpuFramesRead < 10) yield return ProbeWait.Frames(1);
            gpuLive = sampler.GpuTimed && sampler.GpuFramesRead >= 10;
            Emit("G0.base.gpu_timestamps", gpuLive);
            EmitText("G0.base.gpu_source", gpuLive ? "dxgi proxy D3D11 timestamp queries (KspProfRead)" : "none: " + (sampler.GpuProblem ?? "no proxy frames were read"));
            Emit("G0.C09.player_loop_recorder_valid", sampler.RecorderValid);
            int blits = gpuLive ? DummyStartBlits : DummyFallbackBlits;
            double measured = double.NaN;
            for (int round = 0; round < (gpuLive ? 3 : 0); round++)
            {
                sampler.BuildDummy(blits, width, height);
                sampler.DummyOn = true;
                yield return ProbeWait.Seconds(1.0);
                sampler.BeginWindow();
                yield return ProbeWait.Seconds(2.0);
                G0Window window = sampler.EndWindow();
                sampler.DummyOn = false;
                measured = G0Stats.Summarise(window.GpuBatches(g => g.DummyMs)).Mean;
                Say("dummy calibration round " + round + ": " + blits + " blits of " + width + "x" + height + " take " + Num(measured) + " ms");
                int next = G0Stats.ScaleCount(blits, measured, DummyTargetMs, DummyMaxBlits);
                if (next == blits) break;
                blits = next;
            }
            sampler.BuildDummy(blits, width, height);
            Emit("G0.base.dummy_blits", blits);
            EmitText("G0.base.dummy_target", width + "x" + height + " ARGBFloat ping-pong");
            Emit("G0.base.dummy_calibration_ms", measured);
            Emit("G0.base.cpu_load_target_ms", sampler.CpuLoadMs);
        }

        // One view of the base.
        private IEnumerable<ProbeWait> MeasureView(string view)
        {
            sampler.DummyOn = false;
            sampler.CpuLoadOn = false;
            // The base state (fix round 2): EVE's objects cleaned and kept clean through the view's windows.
            string clean = EveBaseClean();
            StartEveGuard();
            EmitText("G0.base." + view + ".eve_clean", clean);
            yield return ProbeWait.Seconds(ViewSettleSeconds);
            var off = new List<G0Window>();
            var on = new List<G0Window>();
            double w = FirstWindowSeconds;
            foreach (ProbeWait x in Window(false, w, off)) yield return x;

            // The window for the rest of the view from the first window's half-widths (fix round 1, F3): the one of G and M that is further
            // above its limit decides (G: the GPU span where it is timed, else the frame time; limits 0.22 and 0.3 ms, P9-v4 3.1 T1).
            double hw = gpuLive ? G0Stats.Summarise(off[0].GpuBatches(g => g.SpanMs)).HalfWidth : G0Stats.Summarise(off[0].FrameBatches(f => f.FrameMs)).HalfWidth;
            double hwMain = G0Stats.Summarise(off[0].FrameBatches(f => f.MainMs)).HalfWidth;
            double chosen = G0Stats.WindowForBoth(hw, G0Stats.GpuHalfWidthLimitMs, hwMain, G0Stats.MainHalfWidthLimitMs, w, WindowLengths);
            // Three more windows must fit before the step budget (counted from the main menu, F1), with a margin for the base views still to
            // come (each at 10 s windows; the optional terminator is not reserved), the scene loads before the flight and the tail.
            int index = Array.IndexOf(BaseViews, view);
            int remaining = 0;
            for (int i = index + 1; index >= 0 && i < BaseViews.Length; i++)
            {
                if (BaseViews[i] != OptionalView) remaining++;
            }
            double margin = TailReserveSeconds + remaining * (MinimumViewSeconds + 15.0) + (index >= 0 && index <= 1 ? 120.0 : 0.0);
            while (chosen > w && ScenarioElapsed + 3.0 * (chosen + SwitchSettleSeconds) + margin > StepBudgetSeconds) chosen /= 2.0;
            if (chosen < w) chosen = w;
            Emit("G0.base." + view + ".first_window_hw_ms", hw);
            Emit("G0.base." + view + ".first_window_main_hw_ms", hwMain);
            Emit("G0.base." + view + ".window_s", chosen);

            foreach (ProbeWait x in Window(true, chosen, on)) yield return x;
            foreach (ProbeWait x in Window(false, chosen, off)) yield return x;
            foreach (ProbeWait x in Window(true, chosen, on)) yield return x;
            sampler.DummyOn = false;
            sampler.CpuLoadOn = false;
            Emit("G0.base." + view + ".eve_guard_cleans", eveGuardCleans);
            Emit("G0.base." + view + ".eve_guard_ms_per_frame", EveGuardMsPerFrame);
            if (evePresent) Emit("G0.base." + view + ".eve_cloud_objects_at_end", CloudsObjectCount());
            StopEveGuard();
            Report(view, off, on, chosen);
        }

        private IEnumerable<ProbeWait> Window(bool load, double seconds, List<G0Window> into)
        {
            sampler.DummyOn = load;
            sampler.CpuLoadOn = load;
            yield return ProbeWait.Seconds(SwitchSettleSeconds);
            sampler.BeginWindow();
            yield return ProbeWait.Seconds(seconds);
            into.Add(sampler.EndWindow());
        }

        private static BatchSummary FramePool(List<G0Window> windows, Func<G0FrameSample, double> pick)
        {
            var all = new List<double>();
            foreach (G0Window w in windows) all.AddRange(w.FrameBatches(pick));
            return G0Stats.Summarise(all);
        }

        private static BatchSummary GpuPool(List<G0Window> windows, Func<G0GpuSample, double> pick)
        {
            var all = new List<double>();
            foreach (G0Window w in windows) all.AddRange(w.GpuBatches(pick));
            return G0Stats.Summarise(all);
        }

        private void EmitSummary(string prefix, BatchSummary s)
        {
            Emit(prefix + "_ms", s.Mean);
            Emit(prefix + "_hw_ms", s.HalfWidth);
        }

        // The rows and the dump of one view.
        private void Report(string view, List<G0Window> off, List<G0Window> on, double windowSeconds)
        {
            string p = "G0.base." + view + ".";
            BatchSummary frame = FramePool(off, f => f.FrameMs);
            BatchSummary main = FramePool(off, f => f.MainMs);
            BatchSummary physics = FramePool(off, f => f.PhysicsMs);
            BatchSummary recorder = FramePool(off, f => f.RecorderMs);
            BatchSummary instr = FramePool(off, f => f.InstrMs);
            BatchSummary span = GpuPool(off, g => g.SpanMs);
            BatchSummary p2p = GpuPool(off, g => g.PresentToPresentMs);
            BatchSummary pair = GpuPool(off, g => g.PairMs);

            BatchSummary frameOn = FramePool(on, f => f.FrameMs);
            BatchSummary mainOn = FramePool(on, f => f.MainMs);
            BatchSummary spanOn = GpuPool(on, g => g.SpanMs);
            BatchSummary dummyDirect = GpuPool(on, g => g.DummyMs);
            BatchSummary cpuDirect = FramePool(on, f => f.CpuLoadMs);

            int frames = 0, gpuFrames = 0;
            foreach (G0Window w in off)
            {
                frames += w.Frames.Length;
                gpuFrames += w.Gpu.Length;
            }

            EmitSummary(p + "frame", frame);
            Emit(p + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
            EmitSummary(p + "main", main);
            EmitSummary(p + "physics", physics);
            EmitSummary(p + "recorder_playerloop", recorder);
            EmitSummary(p + "gpu_span", span);
            EmitSummary(p + "gpu_present_to_present", p2p);
            // The fps rule's criterion is on G: the span where it is timed (P9-v4 3.1 T1).
            Emit(p + "gpu_hw_ms", gpuLive ? span.HalfWidth : double.NaN);
            Emit(p + "main_hw_ms", main.HalfWidth);
            Emit(p + "frames", frames);
            Emit(p + "gpu_frames", gpuFrames);
            EmitText(p + "render_thread", "not measured: R needs PresentMon (not installed); R = M only if census item 9 finds no render thread");

            double gpuBase = gpuLive ? span.Mean : double.NaN;
            double s = G0Stats.Slack(frame.Mean, main.Mean, double.NaN, gpuBase);
            Emit(p + "slack_ms", s);
            Emit(p + "budget_gpu_ms", gpuLive ? G0Stats.Budget(s, gpuBase) : double.NaN);
            Emit(p + "budget_main_ms", G0Stats.Budget(s, main.Mean));

            // The stand-in: the dummy's on-minus-off in the GPU span (or, untimed, in the frame time) against its direct timing; the busy
            // loop's on-minus-off in the main thread's time against its own Stopwatch.
            BatchDifference frameDiff = G0Stats.Difference(frameOn, frame);
            BatchDifference mainDiff = G0Stats.Difference(mainOn, main);
            BatchDifference spanDiff = G0Stats.Difference(spanOn, span);
            Emit(p + "frame_on_minus_off_ms", frameDiff.Mean);
            Emit(p + "frame_on_minus_off_hw_ms", frameDiff.HalfWidth);
            EmitSummary(p + "dummy_direct", dummyDirect);
            Emit(p + "dummy_on_minus_off_ms", gpuLive ? spanDiff.Mean : frameDiff.Mean);
            Emit(p + "dummy_on_minus_off_hw_ms", gpuLive ? spanDiff.HalfWidth : frameDiff.HalfWidth);
            double gap = double.NaN, gapHw = double.NaN;
            bool dummyAgrees = gpuLive && G0Stats.StandInAgrees(spanDiff, dummyDirect, out gap, out gapHw);
            Emit(p + "dummy_gap_ms", gap);
            Emit(p + "dummy_gap_hw_ms", gapHw);
            Emit(p + "dummy_agrees", dummyAgrees);
            EmitSummary(p + "cpu_direct", cpuDirect);
            Emit(p + "cpu_on_minus_off_ms", mainDiff.Mean);
            Emit(p + "cpu_on_minus_off_hw_ms", mainDiff.HalfWidth);
            double cgap, cgapHw;
            bool cpuAgrees = G0Stats.StandInAgrees(mainDiff, cpuDirect, out cgap, out cgapHw);
            Emit(p + "cpu_gap_ms", cgap);
            Emit(p + "cpu_agrees", cpuAgrees);

            // The profiler's own cost: the empty marker pair on the GPU, the sampler's own main-thread work.
            Emit(p + "profiler_gpu_ms", gpuLive ? pair.Mean : double.NaN);
            Emit(p + "profiler_main_ms", instr.Mean);

            // Which resource bounds the view, and the stand-in agreement judged only for that resource (fix round 2): the loop hides in the
            // main thread's idle time where the GPU bounds the frame, the dummy in the GPU's idle time where the main thread does.
            string bound = G0Stats.Bound(frame.Mean, main.Mean, gpuBase);
            EmitText(p + "bound", bound);
            if (bound == "gpu") Emit(p + "dummy_agrees_judged", dummyAgrees);
            if (bound == "main") Emit(p + "cpu_agrees_judged", cpuAgrees);

            // The game's log during the windows (fix round 2): any error or exception there means the base is not a clean frame.
            int logErrors = 0;
            string firstLog = "";
            foreach (List<G0Window> set in new[] { off, on })
            {
                foreach (G0Window w in set)
                {
                    logErrors += w.LogErrors;
                    if (firstLog.Length == 0) firstLog = w.FirstLogError;
                }
            }
            Emit(p + "log_errors", logErrors);
            EmitText(p + "log_first_error", firstLog);

            // Every foreign log line per second over the windows and the three loudest sources (fix round 3), and in the flight the
            // vessels loaded (the base wants our pod alone).
            int foreign = 0;
            double seconds = 0.0;
            var sources = new Dictionary<string, int>();
            foreach (List<G0Window> set in new[] { off, on })
            {
                foreach (G0Window w in set)
                {
                    foreign += w.ForeignLogLines;
                    seconds += w.Seconds;
                    foreach (KeyValuePair<string, int> kv in w.LogSources)
                    {
                        int n;
                        sources.TryGetValue(kv.Key, out n);
                        sources[kv.Key] = n + kv.Value;
                    }
                }
            }
            Emit(p + "foreign_log_lines_per_s", seconds > 0 ? foreign / seconds : double.NaN);
            EmitText(p + "log_top_sources", TopSources(sources, 3, seconds));
            if (HighLogic.LoadedScene == GameScenes.FLIGHT) Emit(p + "vessels_loaded", LoadedVessels());
            EmitText("G0.base.state_name", BaseStateName);

            // Memory.
            // Memory (fix round 3: Windows' counters through G0Memory; the managed Process read gave 0 in the game).
            G0Memory.Reading mem = G0Memory.Read();
            Emit(p + "mem_managed_mb", GC.GetTotalMemory(false) / 1048576.0);
            Emit(p + "mem_unity_allocated_mb", mem.UnityAllocatedMb);
            Emit(p + "mem_unity_reserved_mb", mem.UnityReservedMb);
            Emit(p + "mem_graphics_driver_mb", mem.GraphicsDriverMb);
            Emit(p + "mem_process_private_mb", mem.PrivateMb);
            Emit(p + "mem_process_working_set_mb", mem.WorkingSetMb);
            EmitText(p + "mem_method", mem.Method + "; graphics driver counter: Unity's (0 in a release player [VERIFY])");

            int camW = 0, camH = 0;
            bool flight = HighLogic.LoadedScene == GameScenes.FLIGHT && FlightGlobals.ready;
            if (flight) world.CameraPixelSize(out camW, out camH);
            EmitText(p + "state", "scene " + HighLogic.LoadedScene + (MapViewOpen() ? " (map view)" : "") + ", screen " + Screen.width + "x" + Screen.height
                     + (flight ? ", flight camera target " + camW + "x" + camH : "") + ", cloudSource " + AtmospheresSettings.CloudSource + ", ownClouds "
                     + AtmospheresSettings.OwnClouds + ", EVE objects " + EveCountText() + ", sampler fallback frames " + sampler.FallbackFrames);

            var json = new ReconJson().BeginObject().Text("view", view).Text("scene", HighLogic.LoadedScene.ToString()).Number("windowSeconds", windowSeconds)
                .Flag("gpuTimed", gpuLive).Number("dummyBlits", sampler.DummyBlits).Number("cpuLoadMs", sampler.CpuLoadMs);
            DumpWindows(json, "off", off);
            DumpWindows(json, "on", on);
            json.EndObject();
            Save(json, "base-" + view + ".json");
            Say("base " + view + ": frame " + Num(frame.Mean) + " +- " + Num(frame.HalfWidth) + " ms, main " + Num(main.Mean) + " +- " + Num(main.HalfWidth)
                + ", GPU span " + Num(span.Mean) + " +- " + Num(span.HalfWidth) + ", dummy direct " + Num(dummyDirect.Mean) + " vs on-off " + Num(spanDiff.Mean)
                + ", loop direct " + Num(cpuDirect.Mean) + " vs on-off " + Num(mainDiff.Mean));
        }

        // The loudest log sources as "source: lines (per s)", loudest first.
        internal static string TopSources(Dictionary<string, int> sources, int count, double seconds)
        {
            var list = new List<KeyValuePair<string, int>>(sources);
            list.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < list.Count && i < count; i++)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(list[i].Key).Append(": ").Append(list[i].Value);
                if (seconds > 0) sb.Append(" (").Append((list[i].Value / seconds).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)).Append("/s)");
            }
            return sb.Length > 0 ? sb.ToString() : "none";
        }

        // The batch means of every window, per quantity, so that the reading can be redone offline.
        private static void DumpWindows(ReconJson json, string name, List<G0Window> windows)
        {
            json.BeginArray(name);
            foreach (G0Window w in windows)
            {
                json.BeginObject().Number("seconds", w.Seconds).Number("frames", w.Frames.Length).Number("gpuFrames", w.Gpu.Length);
                json.Numbers("frameMs", Floats(w.FrameBatches(f => f.FrameMs)), 4);
                json.Numbers("mainMs", Floats(w.FrameBatches(f => f.MainMs)), 4);
                json.Numbers("physicsMs", Floats(w.FrameBatches(f => f.PhysicsMs)), 4);
                json.Numbers("cpuLoadMs", Floats(w.FrameBatches(f => f.CpuLoadMs)), 4);
                json.Numbers("instrMs", Floats(w.FrameBatches(f => f.InstrMs)), 5);
                json.Numbers("recorderMs", Floats(w.FrameBatches(f => f.RecorderMs)), 4);
                json.Numbers("gpuSpanMs", Floats(w.GpuBatches(g => g.SpanMs)), 4);
                json.Numbers("gpuPresentToPresentMs", Floats(w.GpuBatches(g => g.PresentToPresentMs)), 4);
                json.Numbers("gpuDummyMs", Floats(w.GpuBatches(g => g.DummyMs)), 4);
                json.Numbers("gpuPairMs", Floats(w.GpuBatches(g => g.PairMs)), 5);
                json.EndObject();
            }
            json.EndArray();
        }

        private static List<float> Floats(double[] values)
        {
            var list = new List<float>(values.Length);
            foreach (double v in values) list.Add((float)v);
            return list;
        }
    }
}
