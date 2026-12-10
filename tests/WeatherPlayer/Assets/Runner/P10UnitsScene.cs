using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 P10 THE M2 UNIT COSTS IN THE PLAYER (S0-PLAN P10 done: "player ns/sample for 7 kernels x 4 resolutions, >= 1 000 frames, empty
    // subtracted"; P9-v4 3.4 M2). The scene loads G0UnitCost.compute from the Atmospheres bundle through the game's loader (AtmosphereShaders,
    // "-atmoBundle <atmospheres.shaders>") and runs the game's own host of the kernels (G0UnitCost, linked from src by P10.txt) as S0Probe's
    // cell menu.m2_kernels does: per pixel count of G0UnitTable 30 warm frames, then every kernel once per frame between the proxy's markers
    // (WeatherGpuTimer, ids 101 + slot: 101 before the first kernel, 102 + k after kernel k), order rotated per frame, until every kernel has
    // >= 1 000 timed frames (cap 60 s here). Then THE METHOD CHECK at 1920x1080: each kernel alone in its frame (single dispatch, 300 frames)
    // against its interleaved time (p10.single.<id>.vs_interleaved).
    // Rows (Sink): p10.<WxH>.frames (>= 1 000), p10.<id>.<WxH>.{ms_mean, ms_median, ms_p99, ns_per_sample, ns_per_sample_median, vs_plan,
    // vs_field_query}, p10.u5.<WxH>.fetch_share, p10.single.<id>.{ms_mean, ns_per_sample, vs_interleaved}; a table in p10-units.txt.
    // -mode scene -scene p10-units -atmoBundle <file>. Needs the dxgi proxy beside the player's exe (the timestamps). KSP is not involved.
    [WeatherScene("p10-units")]
    public sealed class P10UnitsScene : WeatherSceneBase
    {
        internal const int MarkerBase = 101;
        internal const double PlayerCapSeconds = 60.0;
        private const int SingleFrames = 300;

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            Sink.Flag("p10.bundle_given", !string.IsNullOrEmpty(bundle) && File.Exists(bundle));
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle)) yield break;
            AtmosphereShaders.Reset(bundle);
            bool timed = WeatherGpuTimer.Start();
            Sink.Flag("p10.timers_available", timed);
            string error;
            G0UnitCost units = G0UnitCost.Create(out error);
            Sink.Flag("p10.compute_loaded", units != null);
            if (units == null)
            {
                Debug.Log("WEATHERPLAYER p10: " + error);
                AtmosphereShaders.Reset();
                yield break;
            }
            if (!timed)
            {
                units.Dispose();
                AtmosphereShaders.Reset();
                yield break;
            }
            Sink.Info("p10.setup_s", units.SetupSeconds);
            Sink.Flag("p10.bc4", units.Bc4);
            Debug.Log("WEATHERPLAYER p10: " + units.Bc4Note);
            var table = new List<string> { "# p10-units (S0 P10, M2 unit costs; G0UnitTable): kernel ms and ns per sample, the empty kernel subtracted" };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var base1080 = new G0UnitResult[0];
            int frame = 0;
            foreach (G0UnitResolution res in G0UnitTable.Resolutions)
            {
                var run = new UnitRun();
                yield return Measure(units, res, frame, G0UnitTable.FramesPerResolution, PlayerCapSeconds, false, -1, run);
                frame = run.NextFrame;
                Report(Sink, "p10.", res, run, units.Active, table);
                Sink.Info("p10.u5." + res.Label + ".fetch_share", G0UnitData.U5FetchShare(units.OccupancyBytes, res.Width, res.Height, 16));
                if (res.Width == 1920) base1080 = run.Results;
            }
            Sink.Info("p10.all_resolutions_s", watch.Elapsed.TotalSeconds);

            // THE METHOD CHECK: each kernel alone in its frame at 1920x1080, against its interleaved mean
            G0UnitResolution r0 = G0UnitTable.Resolutions[0];
            bool[] active = units.Active;
            double singleEmpty = double.NaN;
            for (int k = 0; k < G0UnitTable.Kernels.Length; k++)
            {
                if (!active[k]) continue;
                var run = new UnitRun();
                yield return Measure(units, r0, frame, SingleFrames, PlayerCapSeconds, true, k, run);
                frame = run.NextFrame;
                G0UnitResult s = run.Results[k];
                string q = "p10.single." + G0UnitTable.Ids[k] + ".";
                Sink.Info(q + "frames", s.Frames);
                Sink.Info(q + "ms_mean", s.MeanMs);
                if (k == G0UnitTable.EmptyIndex) singleEmpty = s.MeanMs;
                else Sink.Info(q + "ns_per_sample", G0UnitTable.NsPerSample(s.MeanMs, singleEmpty, r0.Pixels));
                if (base1080.Length > k) Sink.Info(q + "vs_interleaved", s.MeanMs / base1080[k].MeanMs);
                table.Add("single " + r0.Label + " " + G0UnitTable.Ids[k] + " ms " + s.MeanMs.ToString("0.0000", CultureInfo.InvariantCulture)
                          + (base1080.Length > k ? " (interleaved " + base1080[k].MeanMs.ToString("0.0000", CultureInfo.InvariantCulture) + ")" : ""));
            }
            Directory.CreateDirectory(Output);
            File.WriteAllLines(Path.Combine(Output, "p10-units.txt"), table.ToArray());
            units.Dispose();
            AtmosphereShaders.Reset();
            Sink.Flag("p10.completed", true);
        }

        // One measured window's results and where the frame counter stands after it.
        internal sealed class UnitRun
        {
            internal G0UnitResult[] Results = new G0UnitResult[0];
            internal int Frames, NextFrame;
            internal double Seconds;
        }

        // One pixel count: warm frames, then frames until every kernel has `frames` timed frames (or the cap); single >= 0: that kernel alone.
        // The segments come from WeatherGpuTimer (slot = marker id - MarkerBase).
        internal static IEnumerator Measure(G0UnitCost units, G0UnitResolution res, int frame, int frames, double cap, bool single, int kernel, UnitRun into)
        {
            units.SetResolution(res.Width, res.Height);
            Action<CommandBuffer, int> mark = (cb, k) => WeatherGpuTimer.Mark(cb, MarkerBase + k);
            bool[] active = units.Active;
            bool[] counted = single ? new bool[active.Length] : active;
            if (single) counted[kernel] = true;
            var ms = new List<double>[G0UnitTable.Kernels.Length];
            for (int k = 0; k < ms.Length; k++) ms[k] = new List<double>();
            var seg = new float[16];
            var segD = new double[16];
            for (int i = 0; i < G0UnitTable.WarmFrames; i++)
            {
                Run(units, frame++, single, kernel, mark);
                yield return null;
                float total;
                int number;
                WeatherGpuTimer.Read(seg, out total, out number);
            }
            float t0 = Time.realtimeSinceStartup;
            int got = 0;
            while (got < frames && Time.realtimeSinceStartup - t0 < cap)
            {
                Run(units, frame++, single, kernel, mark);
                yield return null;
                float total;
                int number;
                if (!WeatherGpuTimer.Read(seg, out total, out number)) continue;
                for (int s = 0; s < 16; s++) segD[s] = seg[s] >= 0f ? seg[s] : double.NaN;
                if (!G0UnitTable.Complete(segD, counted)) continue;
                for (int k = 0; k < ms.Length; k++)
                    if (counted[k]) ms[k].Add(segD[G0UnitTable.Slot(k)]);
                got++;
            }
            into.Seconds = Time.realtimeSinceStartup - t0;
            into.Frames = got;
            into.NextFrame = frame;
            into.Results = G0UnitTable.Evaluate(res, ms);
        }

        private static void Run(G0UnitCost units, int frame, bool single, int kernel, Action<CommandBuffer, int> mark)
        {
            if (single) units.ExecuteSingle(kernel, mark);
            else units.Execute(frame, mark);
        }

        // The rows of one pixel count and its lines in the table.
        internal static void Report(MetricSink sink, string prefix, G0UnitResolution res, UnitRun run, bool[] active, List<string> table)
        {
            sink.AtLeast(prefix + res.Label + ".frames", G0UnitTable.MinFrames(run.Results, active), G0UnitTable.FramesPerResolution);
            sink.Info(prefix + res.Label + ".seconds", run.Seconds);
            for (int k = 0; k < run.Results.Length; k++)
            {
                if (!active[k]) continue;
                G0UnitResult r = run.Results[k];
                sink.Info(G0UnitTable.Row(prefix, k, res, "ms_mean"), r.MeanMs);
                sink.Info(G0UnitTable.Row(prefix, k, res, "ms_median"), r.MedianMs);
                sink.Info(G0UnitTable.Row(prefix, k, res, "ms_p99"), r.P99Ms);
                if (k != G0UnitTable.EmptyIndex)
                {
                    sink.Info(G0UnitTable.Row(prefix, k, res, "ns_per_sample"), r.NsPerSample);
                    sink.Info(G0UnitTable.Row(prefix, k, res, "ns_per_sample_median"), r.NsPerSampleMedian);
                    sink.Info(G0UnitTable.Row(prefix, k, res, "vs_plan"), r.NsPerSample / G0UnitTable.PlanNs[k]);
                    sink.Info(G0UnitTable.Row(prefix, k, res, "vs_field_query"), r.NsPerSample / G0UnitTable.FieldQueryNs);
                }
                string line = G0UnitTable.Line(r, res, k);
                if (table != null) table.Add(line);
                Debug.Log("WEATHERPLAYER p10: " + line);
            }
        }
    }
}
