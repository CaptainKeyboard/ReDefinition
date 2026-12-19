using System;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace ReDefinition.WeatherPlayer
{
    // S0 P20a THE WARM PROBE AND THE TIMED SLICE (S0-PLAN P20 ADDED 12-12 "before game wiring: a warm probe plus a timed 24 576-texel slice";
    // D-P19-3 (c); P19-FINAL-CHECK 4b: the 366 ms of P19's 64-texel probe could not be split into driver compile and GPU time). Kerbin's
    // skeleton (seed 0x5EED, s_v 3.5) with the home raster from -terrainDir. Steps, each dispatch timed by wall clock up to a one-element
    // readback (the readback waits for the GPU; a GPU timestamp is P21's T2):
    //   0. the snapshot window of the key UT built on the RdfSnapshotWorker (P20): wall time to a full window, the main thread's longest
    //      EnsureSnapshots call per frame (uploads only) -> rows p20t.window_fill_s, p20t.main_ensure_ms_max;
    //   1. COLD probe: 64 texels, first use of the kernel (compile + run) -> p20t.cold_probe_ms;
    //   2. WARM probes: the same 64 texels, 3 times -> p20t.warm_probe_ms (median), the per-thread latency of one trajectory triple;
    //   3. TIMED SLICES: the plan's slice (L0Cube.Count / 16 = 24 576 texels, 384 groups), 3 times, after one warm-up slice ->
    //      p20t.slice_ms (median), p20t.slice_ms_max, the TDR margin p20t.slice_ms_max <= 2 000 (the Windows TDR default), and the frame
    //      budget p20t.slice_ms vs P2 T2's 0.5 ms (information: the bar is P21's T2).
    // -mode scene -scene p20-rdf-timing [-terrainDir <folder>] [-p20Ut s]. No proxy, no upscaler. KSP must not run; GPU lock.
    [WeatherScene("p20-rdf-timing")]
    public sealed class P20RdfTimingScene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        // the warm 64-texel probe above which the slice is not dispatched: 2 000 ms TDR / 4 (up to ~3 waves + margin) [CLAUDE]
        internal const double WarmProbeLimitMs = 500.0;

        private static double Arg(string name, double fallback)
        {
            string v = WeatherPass.Argument(name);
            double d;
            return v != null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : fallback;
        }

        private static double Median(double[] v)
        {
            var s = (double[])v.Clone();
            Array.Sort(s);
            return s[s.Length / 2];
        }

        public override IEnumerator Run()
        {
            ComputeShader cs = Resources.Load<ComputeShader>(RdfKeyframeGpu.ComputeName);
            Sink.Flag("p20t.compute_loaded", cs != null);
            if (cs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("p20t.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            var sk = new Skeleton(body);
            double keyUt = Math.Floor(Arg("-p20Ut", 12445600.0) / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds;
            var plan = new RdfKeyframePlan(WeatherLattice.Reference);

            using (var worker = new RdfSnapshotWorker(sk))
            using (var gpu = new RdfKeyframeGpu(cs, body, sk, 64, worker))
            {
                // ---- 0. the window on the worker; the main thread only uploads (budget 8 per frame)
                var fill = Stopwatch.StartNew();
                double mainMax = 0.0;
                int frames = 0;
                while (true)
                {
                    var m = Stopwatch.StartNew();
                    bool all = gpu.EnsureSnapshots(keyUt, 8);
                    mainMax = Math.Max(mainMax, m.Elapsed.TotalMilliseconds);
                    frames++;
                    if (all) break;
                    if (fill.Elapsed.TotalSeconds > 600.0) break;
                    yield return null;
                }
                Sink.Info("p20t.window_fill_s", fill.Elapsed.TotalSeconds);
                Sink.Info("p20t.window_frames", frames);
                Sink.Info("p20t.snapshots_built", worker.Built);
                Sink.Info("p20t.main_ensure_ms_max", mainMax);
                bool ready = gpu.Slots.Ready(keyUt);
                Sink.Flag("p20t.window_ready", ready);
                if (!ready) yield break;

                var rng = new System.Random(20);
                var texels = new int[64];
                for (int i = 0; i < texels.Length; i++) texels[i] = rng.Next(L0Cube.Count);
                var one = new Vector4[1];

                // ---- 1. cold probe
                var w = Stopwatch.StartNew();
                gpu.DispatchList(texels, keyUt, false);
                gpu.ListRh.GetData(one, 0, 0, 1);
                Sink.Info("p20t.cold_probe_ms", w.Elapsed.TotalMilliseconds);
                yield return null;

                // ---- 2. warm probes
                var warm = new double[3];
                for (int k = 0; k < warm.Length; k++)
                {
                    w = Stopwatch.StartNew();
                    gpu.DispatchList(texels, keyUt, false);
                    gpu.ListRh.GetData(one, 0, 0, 1);
                    warm[k] = w.Elapsed.TotalMilliseconds;
                    yield return null;
                }
                Sink.Info("p20t.warm_probe_ms", Median(warm));
                double warmMax = Math.Max(warm[0], Math.Max(warm[1], warm[2]));
                Sink.Info("p20t.warm_probe_ms_max", warmMax);
                // THE GUARD BEFORE THE SLICE (P20A-CHECK C5d; TDR history: a > 2 s dispatch resets the driver): the 64-texel probe is one group,
                // i.e. about one wave's latency; the 384-group slice runs in about 1-3 waves at the kernel's low occupancy (P19-FINAL-CHECK 4b),
                // so with a factor 4 for safety the slice stays under the 2 000 ms TDR only while the warm probe stays under WarmProbeLimitMs
                Sink.AtMost("p20t.warm_probe_safe_for_slice", warmMax, WarmProbeLimitMs);
                if (!(warmMax <= WarmProbeLimitMs))
                {
                    Debug.LogWarning("WEATHERPLAYER p20t: warm probe " + warmMax.ToString("0.0", CultureInfo.InvariantCulture) + " ms > " + WarmProbeLimitMs
                                     + " ms: the 24 576-texel slice is NOT dispatched (TDR guard)");
                    Sink.Flag("p20t.slice_skipped_by_guard", false);
                    yield break;
                }

                // ---- 3. timed slices of the plan's size (slice 0 of the keyframe at keyUt, buffer 0), one warm-up first
                int first, count;
                plan.SliceRange(0, out first, out count);
                Sink.Info("p20t.slice_texels", count);
                var work = new RdfSliceWork { Any = true, Buffer = 0, KeyUt = keyUt, Slice = 0, First = first, Count = count };
                gpu.Dispatch(work);
                gpu.KeyframeRh(0).GetData(one, 0, first, 1);
                yield return null;
                var slice = new double[3];
                for (int k = 0; k < slice.Length; k++)
                {
                    w = Stopwatch.StartNew();
                    bool ok = gpu.Dispatch(work);
                    gpu.KeyframeRh(0).GetData(one, 0, first, 1);
                    slice[k] = ok ? w.Elapsed.TotalMilliseconds : double.NaN;
                    yield return null;
                }
                double sMax = Math.Max(slice[0], Math.Max(slice[1], slice[2]));
                Sink.Info("p20t.slice_ms", Median(slice));
                Sink.AtMost("p20t.slice_ms_max", sMax, 2000.0);
                Sink.Info("p20t.slice_ms_over_frame_budget_0_5", Median(slice) / 0.5);
                Debug.Log("WEATHERPLAYER p20t: warm probe " + Median(warm).ToString("0.00", CultureInfo.InvariantCulture) + " ms, slice "
                          + Median(slice).ToString("0.00", CultureInfo.InvariantCulture) + " ms");
            }
            Sink.Flag("p20t.completed", true);
        }
    }
}
