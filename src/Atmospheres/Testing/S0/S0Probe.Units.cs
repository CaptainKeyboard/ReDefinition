using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // S0 P10's cell of the probe (S0-PLAN P10; P9-v4 3.4 M2; rows tests/series/rows/S0-P10.json):
    //   menu.m2_kernels  in the main menu, after the dummy's calibration and before the rasters: G0UnitCost.compute from the bundle
    //                    (G0UnitCost), per pixel count of G0UnitTable (1920x1080 first) 30 warm frames, then a window until every running
    //                    kernel has >= 1 000 timed frames (capped at the count's pixel share of 120 s, >= 15 s): every kernel once per frame between the proxy's segment markers
    //                    (G0Sampler.MarkSegment; slot 1 + k after kernel k), the order rotated per frame. Rows per kernel and pixel count:
    //                    S0.m2.<id>.<WxH>.ms_mean / ms_median / ms_p99 / ns_per_sample / ns_per_sample_median (empty kernel subtracted),
    //                    and the share of U5's steps that fetch (its CPU twin). The kernels touch no field and no weather (Purpose Record).
    internal sealed partial class S0Probe
    {
        internal const string UnitRowPrefix = "S0.m2.";

        private IEnumerable<ProbeWait> UnitsCell(string p)
        {
            if (!gpuLive || sampler == null)
            {
                Row(p + "state", "not run: no GPU timestamps (" + (sampler != null ? sampler.GpuProblem ?? "no proxy frames" : "no sampler") + ")");
                Emit(p + "gpu_timed", false);
                yield break;
            }
            Emit(p + "gpu_timed", true);
            string error;
            G0UnitCost units = G0UnitCost.Create(out error);
            Emit(p + "compute_loaded", units != null);
            if (units == null)
            {
                Row(p + "state", "not run: " + error);
                yield break;
            }
            try
            {
                Emit(p + "setup_s", units.SetupSeconds);
                Emit(p + "bc4", units.Bc4);
                Row(p + "bc4_note", units.Bc4Note);
                Emit(p + "occupied_share", units.OccupiedCells / (double)(G0UnitData.OccN * G0UnitData.OccN * G0UnitData.OccN));
                bool[] active = units.Active;
                Action<CommandBuffer, int> mark = (cb, k) => sampler.MarkSegment(cb, k);
                Func<G0GpuSample, bool> complete = g => G0UnitTable.Complete(g.Segments, active);
                int frame = 0, minFrames = int.MaxValue;
                foreach (G0UnitResolution res in G0UnitTable.Resolutions)
                {
                    units.SetResolution(res.Width, res.Height);
                    for (int i = 0; i < G0UnitTable.WarmFrames; i++)
                    {
                        units.Execute(frame++, mark);
                        yield return ProbeWait.Frames(1);
                    }
                    sampler.BeginWindow();
                    float t0 = Time.realtimeSinceStartup;
                    double cap = G0UnitTable.CapSeconds(res);
                    while (Time.realtimeSinceStartup - t0 < cap && sampler.GpuCount(complete) < G0UnitTable.FramesPerResolution)
                    {
                        units.Execute(frame++, mark);
                        yield return ProbeWait.Frames(1);
                    }
                    G0Window w = sampler.EndWindow();
                    double seconds = Time.realtimeSinceStartup - t0;
                    var ms = new List<double>[G0UnitTable.Kernels.Length];
                    for (int k = 0; k < ms.Length; k++) ms[k] = new List<double>();
                    foreach (G0GpuSample g in w.Gpu)
                    {
                        if (!complete(g)) continue;
                        for (int k = 0; k < ms.Length; k++)
                            if (active[k]) ms[k].Add(g.Segments[G0UnitTable.Slot(k)]);
                    }
                    G0UnitResult[] results = G0UnitTable.Evaluate(res, ms);
                    string q = p + res.Label + ".";
                    int frames = G0UnitTable.MinFrames(results, active);
                    minFrames = Math.Min(minFrames, frames);
                    Emit(q + "frames", frames);
                    Emit(q + "gpu_frames", w.Gpu.Length);
                    Emit(q + "seconds", seconds);
                    Emit(q + "cap_s", cap);
                    Emit(q + "log_errors", w.LogErrors);
                    for (int k = 0; k < results.Length; k++)
                    {
                        if (!active[k]) continue;
                        G0UnitResult r = results[k];
                        Emit(G0UnitTable.Row(UnitRowPrefix, k, res, "ms_mean"), r.MeanMs);
                        Emit(G0UnitTable.Row(UnitRowPrefix, k, res, "ms_median"), r.MedianMs);
                        Emit(G0UnitTable.Row(UnitRowPrefix, k, res, "ms_p99"), r.P99Ms);
                        if (k == G0UnitTable.EmptyIndex) continue;
                        Emit(G0UnitTable.Row(UnitRowPrefix, k, res, "ns_per_sample"), r.NsPerSample);
                        Emit(G0UnitTable.Row(UnitRowPrefix, k, res, "ns_per_sample_median"), r.NsPerSampleMedian);
                        Say("M2 " + G0UnitTable.Line(r, res, k));
                    }
                    Emit(UnitRowPrefix + "u5." + res.Label + ".fetch_share", G0UnitData.U5FetchShare(units.OccupancyBytes, res.Width, res.Height, 16));
                }
                Emit(p + "frames_min", minFrames == int.MaxValue ? 0 : minFrames);
            }
            finally
            {
                units.Dispose();
            }
        }
    }
}
