using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 P20b THE GENERATOR'S I1 ON THE GAME PATH (GeneratorI1Host: keyframe plan + gridded RDF WITH the snapshot worker + the regime pass).
    // Rows "i1.*":
    // 1. COLD START AND TIMING: from an empty host at -i1Ut (default 12445200, the P19 / P20 key) every dispatch timed by the proxy's GPU
    //    timestamps (one per frame, each read before the next): i1.gpu.<rdf|regime>.count / max_ms / median_ms / sum_ms, i1.gpu.dispatch_max_ms
    //    (the STEADY / in-flight phase, <= 0.5 ms any frame, P2-v4 8; gate G2 with the regime pass included; D-GF-98: the cold phase runs as a
    //    body's first load, host.FirstLoad, and its maximum is the record row i1.gpu.first_load.dispatch_max_ms), i1.gpu.lost.<rdf|regime>, i1.cold.frames and i1.cold_s (the
    //    first bracket ready; P2-v4 cold start row 1.5 s is P21's), i1.worker.built, i1.pack_overflows, i1.keypack_waits; then one STEADY
    //    keyframe (WeatherUt + 600 s): i1.steady.* the same.
    // 2. PARITY in COUNT FORM (D-RDF-3 (b)) of the regime pass against the double twin (RegimeTexel over Skeleton.Sample at the keyframe's
    //    snapshot, with the GPU keyframe's own RDF RH read back), both through the I1 encoding (I1Layout.Pack / Unpack), at -i1Texels random
    //    grid-L0 texels (seed 20): i1.parity.<genus | total_cover>.share_above_0_01 (<= 0.001), .mean (<= 0.001), .max; information rows for
    //    heights, precipitation, T surface, freezing level, EIS, CAPE, winds.
    // 3. GATE G4 (D-P20-2 (3)): the HLSL column rule I1ColumnCover (kernel RegimeColumnCover) on the double reference's amounts and heights
    //    against OverlapRule.ColumnCoverRef: i1.g4.share_above_0_01 (<= 0.001), .mean (<= 0.001), .max.
    // 4. I11-FORCE ON THE GPU (P9 T6): T6's Ns + Sc regime (radius 200 km, 250 km east of KSC, cover 0.8) on the next new keyframe:
    //    i1.force.reachable, i1.force.keyframe_ready, i1.force.mean_cover over the core texels, i1.force.cover_miss_abs (<= 0.05).
    // 5. P21D-2: replay that key with overlapping Ns + Sc and Cu in both orders on RDF and W. Check partial weights
    //    separately for isolated edges, two edges and a core under an edge, using the same count form as row 2.
    // -mode scene -scene p20b-i1-parity [-terrainDir <folder>] [-i1Ut u] [-i1Texels n]. Table p20b-i1-parity.txt.
    [WeatherScene("p20b-i1-parity")]
    public sealed class P20bI1ParityScene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private const int MarkStart = 119, MarkLoad = 118;
        private const int MarkSplit = 4000, LoadParts = 100;
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceCounter(out long value);

        private static long Stamp(bool detailed)
        {
            if (!detailed) return System.Diagnostics.Stopwatch.GetTimestamp();
            long qpc;
            if (!QueryPerformanceCounter(out qpc)) throw new InvalidOperationException("No QPC timestamp");
            return qpc;
        }
        private const double DispatchBarMs = 0.5, GuardMs = 500.0;
        private static readonly string[] Names = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

        // D-P20-3, as in RdfGridGatesScene. The frame load follows the dispatch end timestamp.
        private sealed class FrameLoad : IDisposable
        {
            private readonly CommandBuffer commands;
            private readonly RenderTexture a, b;
            private readonly int previousQueueDepth;

            internal FrameLoad(int blits)
            {
                if (blits <= 0) return;
                commands = new CommandBuffer { name = "I1 parity frame load" };
                a = RenderTexture.GetTemporary(1920, 1080, 0, RenderTextureFormat.ARGBHalf);
                b = RenderTexture.GetTemporary(1920, 1080, 0, RenderTextureFormat.ARGBHalf);
                commands.SetRenderTarget(a);
                commands.ClearRenderTarget(false, true, Color.black);
                bool detailed = Arg("-i1SplitLoad", 0) == 1;
                if (detailed && blits != 2 * LoadParts) throw new InvalidOperationException("Expected 200 load blits");
                for (int i = 0; i < blits; i++)
                {
                    commands.Blit(i % 2 == 0 ? a : b, i % 2 == 0 ? b : a);
                    if (detailed && i % 2 == 1 && i + 1 < blits) WeatherGpuTimer.Mark(commands, MarkSplit + i / 2);
                }
                WeatherGpuTimer.Mark(commands, MarkLoad);
                // The profiler exposes only the latest completed frame. Limit
                // render-ahead while collecting the loaded timing sequence.
                previousQueueDepth = QualitySettings.maxQueuedFrames;
                QualitySettings.maxQueuedFrames = 1;
            }

            internal void Submit()
            {
                if (commands != null) Graphics.ExecuteCommandBuffer(commands);
            }

            public void Dispose()
            {
                if (commands != null) QualitySettings.maxQueuedFrames = previousQueueDepth;
                if (commands != null) commands.Release();
                if (a != null) RenderTexture.ReleaseTemporary(a);
                if (b != null) RenderTexture.ReleaseTemporary(b);
            }
        }

        private static string Fs(double v, string f = "0.000") { return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture); }

        private static int Arg(string name, int dflt)
        {
            int v;
            string s = WeatherPass.Argument(name);
            return s != null && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static double Median(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            var a = v.OrderBy(x => x).ToArray();
            return a[a.Length / 2];
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        private void CountForm(string prefix, List<double> v, bool gate, List<string> table)
        {
            if (v.Count == 0) return;
            double share = v.Count(x => x > 0.01) / (double)v.Count, mean = v.Average(), max = v.Max();
            Sink.Info(prefix + ".n", v.Count);
            Sink.Info(prefix + ".max", max);
            Sink.Info(prefix + ".above_0_01", v.Count(x => x > 0.01));
            if (gate)
            {
                Sink.AtMost(prefix + ".share_above_0_01", share, 0.001);
                Sink.AtMost(prefix + ".mean", mean, 0.001);
            }
            else
            {
                Sink.Info(prefix + ".share_above_0_01", share);
                Sink.Info(prefix + ".mean", mean);
            }
            table.Add(prefix.PadRight(28) + " n " + v.Count + ": > 0.01 " + v.Count(x => x > 0.01) + " (" + Fs(100.0 * share, "0.000") + " %), mean "
                      + Fs(mean, "0.000000") + ", max " + Fs(max, "0.0000"));
        }

        public override IEnumerator Run()
        {
            ComputeShader rdfCs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            ComputeShader regCs = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
            Sink.Flag("i1.compute_loaded", rdfCs != null && regCs != null);
            if (rdfCs == null || regCs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("i1.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            // the scene's own skeleton for the double reference (the host's worker owns another instance)
            var sk = new Skeleton(body);
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            string us = WeatherPass.Argument("-i1Ut");
            double u0;
            if (us == null || !double.TryParse(us, NumberStyles.Float, CultureInfo.InvariantCulture, out u0)) u0 = 12445200.0;
            double ut0 = Math.Floor(u0 / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds;
            int n = Math.Max(64, Arg("-i1Texels", 4096));
            var table = new List<string>();
            table.Add("frequency " + System.Diagnostics.Stopwatch.Frequency);
            var segments = new float[4096];
            int endMarker = 120;
            int blits = Math.Max(0, Arg("-i1GpuLoadBlits", 0));
            bool detailed = Arg("-i1SplitLoad", 0) == 1;
            Sink.Info("i1.gpu.load_parts", detailed ? LoadParts : 1);
            Sink.Info("i1.gpu.load_blits", blits);
            bool timer = WeatherGpuTimer.Start();
            Sink.Info("i1.gpu_timer_available", timer ? 1 : 0);

            var coldWatch = System.Diagnostics.Stopwatch.StartNew();
            var endOfFrame = new WaitForEndOfFrame();
            using (var host = new GeneratorI1Host(rdfCs, regCs, body, lv))
            {
                Sink.Info("i1.vram_mb", host.VramMb);
                Sink.Info("i1.regime_slices", host.Regime.Sequence.Slices);
                host.Rdf.BeforeDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkStart);
                host.Rdf.AfterDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, endMarker);
                host.Regime.BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart);
                host.Regime.AfterDispatch = cb => WeatherGpuTimer.Mark(cb, endMarker);
                double dispatchMax = 0.0, coldDispatchMax = double.NaN, steadyDispatchMax = double.NaN;
                bool guard = false;
                using (var load = new FrameLoad(blits))
                foreach (string phase in new[] { "cold", "steady" })
                {
                    var loadMs = new List<double>();
                    var ms = new[] { new List<double>(), new List<double>() };
                    var lost = new int[2];
                    var t = new TimeRecord { WeatherUt = ut0 + (phase == "cold" ? 1.0 : 1.0 + WeatherLattice.Reference.KeyframeSeconds), RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                    int readyBefore = host.KeyframesReady;
                    int frames = 0;
                    // D-GF-98: the cold phase is a body's first-load cold catch-up (the cold raster steps), the steady phase is in flight
                    host.FirstLoad = phase == "cold";
                    double phaseMaxBefore = dispatchMax;
                    dispatchMax = 0.0;
                    var watch = phase == "cold" ? coldWatch : System.Diagnostics.Stopwatch.StartNew();
                    // D-P20-3 saw 20 slow raster dispatches on an idle GPU.
                    // Model an already rendering game with 20 background frames,
                    // counted in cold time. Climate setup is running, but raster
                    // prefetch and all measured dispatches still follow.
                    if (phase == "cold" && blits > 0)
                    {
                        const int backgroundFrames = 20;
                        for (int i = 0; i < backgroundFrames; i++)
                        {
                            frames++;
                            load.Submit();
                            yield return null;
                        }
                        Sink.Info("i1.cold.background_frames", backgroundFrames);
                        Sink.Info("i1.cold.queue_depth", QualitySettings.maxQueuedFrames);
                    }
                    while (watch.Elapsed.TotalMinutes < 30.0)
                    {
                        int a, b;
                        double alpha;
                        // cold: until the bracket and the keyframe ahead are ready; steady: until the new keyframe ahead is ready
                        if (phase == "cold" ? host.KeyframesReady >= 3 : host.KeyframesReady > readyBefore)
                            if (host.TryBracket(t.WeatherUt, out a, out b, out alpha)) break;
                        frames++;
                        int observedFinished = host.Rdf.Sequencer.Finished;
                        long submitted = Stamp(detailed);
                        host.Frame(t);
                        load.Submit();
                        int kind = host.LastDispatch - 1;
                        if (kind < 0 || !timer)
                        {
                            yield return null;
                            continue;
                        }
                        bool got = false;
                        // Never accept a delayed result for the preceding dispatch. The end markers wrap within [121, MarkSplit): the cold start
                        // of 2026-12-21 (gen1-tropics on atmo/s0 5732ca13) took more than the 3 879 timed dispatches the range holds; Read clears every slot per
                        // frame and each result is awaited (<= 12 frames), so a marker reused 3 879 dispatches later cannot meet a stale value.
                        // (wrapped after the increment: this frame's dispatches already marked endMarker, the next frame's take the new value)
                        int slotEnd = endMarker++ - WeatherGpuTimer.SlabStart;
                        if (endMarker >= MarkSplit) endMarker = 121;
                        int reads = 0;
                        int frameNumber = -1;
                        float before = -1, after = -1, elapsed = -1;
                        for (int f = 0; f < 12 && !got; f++)
                        {
                            reads++;
                            if (f > 0) load.Submit();
                            float tot;
                            int num;
                            // Poll both sides of Present, still at most 12 frames.
                            // Always resume at the next Update before issuing work.
                            yield return endOfFrame;
                            bool found = WeatherGpuTimer.Read(segments, out tot, out num) && segments[slotEnd] >= 0f;
                            yield return null;
                            if (!found && !WeatherGpuTimer.Read(segments, out tot, out num)) continue;
                            float sg = segments[slotEnd];
                            if (sg < 0f) continue;
                            float background = segments[MarkLoad - WeatherGpuTimer.SlabStart];
                            if (!(segments[MarkStart - WeatherGpuTimer.SlabStart] >= 0f) ||
                                (blits > 0 && !(background >= 0f)) || float.IsNaN(sg) || float.IsInfinity(sg))
                                throw new InvalidOperationException("Incomplete GPU interval");
                            if (detailed)
                            {
                                if (!(background >= 0f) || float.IsInfinity(background))
                                    throw new InvalidOperationException("Missing final load marker");
                                for (int k = 0; k < LoadParts - 1; k++)
                                {
                                    float part = segments[MarkSplit + k - WeatherGpuTimer.SlabStart];
                                    if (!(part >= 0f) || float.IsInfinity(part))
                                        throw new InvalidOperationException("Missing load marker");
                                    background += part;
                                }
                            }
                            frameNumber = num;
                            before = segments[MarkStart - WeatherGpuTimer.SlabStart];
                            after = background;
                            elapsed = tot;
                            if (background >= 0f) loadMs.Add(background);
                            ms[kind].Add(sg);
                            dispatchMax = Math.Max(dispatchMax, sg);
                            got = true;
                        }
                        long received = Stamp(detailed);
                        if (got && detailed)
                        {
                            var parts = new System.Text.StringBuilder("split " + (endMarker - 1));
                            for (int k = 0; k < LoadParts; k++)
                            {
                                int id = k == LoadParts - 1 ? MarkLoad : MarkSplit + k;
                                parts.Append(" ").Append(Fs(segments[id - WeatherGpuTimer.SlabStart], "0.000000"));
                            }
                            table.Add(parts.ToString());
                        }
                        if (!got) lost[kind]++;
                        RdfGridStep step = host.Rdf.LastStep;
                        // The CPU's last async observation bounds active work. It may lag the GPU list.
                        table.Add("profile " + (endMarker - 1) + " " + submitted + " " + received + " " +
                            frameNumber + " " + Fs(before, "0.000000") + " " + Fs(after, "0.000000") + " " +
                            Fs(elapsed, "0.000000") + " " + step.Budget + " " + observedFinished);
                        table.Add("dispatch " + phase + " " + (endMarker - 1) + " " +
                            (kind == 0 ? step.Kind + " " + step.RasterIndex + " " + step.First + " " + step.Count : "Regime - - -") +
                            " " + reads + " " + (got ? Fs(ms[kind].Last(), "0.000000") : "lost"));
                        if (dispatchMax > GuardMs)
                        {
                            guard = true;
                            break;
                        }
                    }
                    Sink.Flag("i1." + phase + ".guard_ok", !guard);
                    // D-GF-98 (3): the first-load row is a record (judged by the k20 first-load fps rows), the in-flight row carries the bar
                    if (phase == "cold") coldDispatchMax = dispatchMax;
                    else steadyDispatchMax = dispatchMax;
                    dispatchMax = Math.Max(dispatchMax, phaseMaxBefore);
                    if (blits > 0)
                    {
                        Sink.Info("i1." + phase + ".load_median_ms", Median(loadMs));
                        Sink.Flag("i1." + phase + ".load_measured", loadMs.Count == ms[0].Count + ms[1].Count && loadMs.Count > 0);
                    }
                    Sink.Info("i1." + phase + ".frames", frames);
                    Sink.Info("i1." + phase + "_s", watch.Elapsed.TotalSeconds);
                    Sink.Info("i1." + phase + ".keyframes_ready", host.KeyframesReady - readyBefore);
                    for (int k = 0; k < 2; k++)
                    {
                        string p = "i1.gpu." + phase + "." + (k == 0 ? "rdf" : "regime");
                        Sink.Info(p + ".count", ms[k].Count);
                        Sink.Info(p + ".max_ms", ms[k].Count > 0 ? ms[k].Max() : double.NaN);
                        Sink.Info(p + ".median_ms", Median(ms[k]));
                        Sink.Info(p + ".sum_ms", ms[k].Sum());
                        Sink.Info(p + ".over_0_5", ms[k].Count(x => x > DispatchBarMs));
                        Sink.Info("i1.gpu.lost." + phase + "." + (k == 0 ? "rdf" : "regime"), lost[k]);
                    }
                    table.Add(phase + ": " + frames + " frames, " + Fs(watch.Elapsed.TotalSeconds, "0.0") + " s; rdf " + ms[0].Count + " dispatches max " + Fs(ms[0].Count > 0 ? ms[0].Max() : double.NaN)
                              + " ms; regime " + ms[1].Count + " dispatches max " + Fs(ms[1].Count > 0 ? ms[1].Max() : double.NaN) + " ms, sum " + Fs(ms[1].Sum(), "0.00") + " ms");
                    if (guard) break;
                }
                if (timer)
                {
                    Sink.Info("i1.gpu.first_load.dispatch_max_ms", coldDispatchMax);
                    Sink.AtMost("i1.gpu.dispatch_max_ms", steadyDispatchMax, DispatchBarMs);
                }
                Sink.Info("i1.first_load.raster_dispatches", RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity, true, host.Rdf.Sequencer.RastersPerKeyframe));
                Sink.Info("i1.worker.built", host.SnapshotsBuilt);
                Sink.Info("i1.pack_overflows", host.PackOverflows);
                Sink.Info("i1.keypack_waits", host.KeyPackWaits);
                Sink.Info("i1.keypack_overflow_frames", host.KeyPackOverflows);
                host.Rdf.BeforeDispatch = host.Rdf.AfterDispatch = null;
                host.Regime.BeforeDispatch = host.Regime.AfterDispatch = null;

                int bufA = -1, bufB = -1;
                double al = 0.0;
                // the steady phase's bracket (its first keyframe was built cold, at ut0 + 600)
                double tParity = ut0 + 1.0 + WeatherLattice.Reference.KeyframeSeconds;
                bool bracket = !guard && host.TryBracket(tParity, out bufA, out bufB, out al);
                Sink.Flag("i1.bracket_ready", bracket);
                if (bracket)
                {
                    double keyUt = host.Plan.KeyUt(bufA);
                    Sink.Info("i1.parity_key_ut", keyUt);
                    // ---- read back the GPU keyframe: I1 and its RDF RH
                    var words = new uint[(int)(I1Layout.KeyframeBytes() / 4)];
                    host.I1(bufA).GetData(words);
                    var bytes = new byte[words.Length * 4];
                    Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
                    var rh = new Vector4[L0Cube.Count];
                    host.Rdf.KeyframeRh(bufA).GetData(rh);
                    float[] ll = WarpTierGrid.LatLonTable(L0Cube.N);
                    var rng = new System.Random(20);
                    var texels = new int[n];
                    for (int i = 0; i < n; i++) texels[i] = rng.Next(L0Cube.Count);
                    SkeletonSnapshot snap = sk.At(keyUt);
                    // P22 round 2: the keyframe's alive cell list (pure in (body, seed, UT): the same bits as the host's cell worker) for the
                    // CPU twin; the first texels sit on alive deep cells ("cell within reach" rows)
                    var cellList = new WeatherCellList(sk);
                    cellList.At(keyUt, snap);
                    var keyCells = new CellSteeringPack();
                    keyCells.Build(cellList, body, L0Cube.N, keyUt);
                    Sink.Info("i1.cells.alive_deep", keyCells.Count);
                    Sink.Info("i1.cells.list_overflow", keyCells.ListOverflow + keyCells.ItemOverflow);
                    Sink.Info("i1.cells.key_waits", host.KeyCellWaits);
                    Sink.Info("i1.cells.key_overflows", host.KeyCellOverflows);
                    int onCells = 0;
                    for (int ci = 0; ci < cellList.Count && onCells < n / 4; ci++)
                    {
                        WeatherCell wc = cellList.Cells[ci];
                        if (wc.Kind != WeatherCellKind.DeepCell || !(wc.Stage > 0.3)) continue;
                        texels[onCells++] = L0Cube.TexelAt(wc.LatRad * 180.0 / Math.PI, wc.LonRad * 180.0 / Math.PI);
                    }
                    Sink.Info("i1.cells.parity_texels_on_cells", onCells);
                    var refQ = new I1Record[n];
                    var refD = new I1Record[n];
                    Parallel.For(0, n, () => new SkeletonSample(), (i, st, sc) =>
                    {
                        int tx = texels[i];
                        Vector4 r = rh[tx];
                        var rec = new I1Record();
                        RegimeTexel.Diagnose(sk, snap, ll[2 * tx], ll[2 * tx + 1], Clamp01(r.x), Clamp01(r.y), Clamp01(r.z), sc, rec, lv,
                            cells: keyCells);
                        var tmp = new byte[I1Layout.StrideBytes];
                        I1Layout.Pack(rec, tmp, 0);
                        refQ[i] = I1Layout.Unpack(tmp, 0);
                        refD[i] = rec;
                        return sc;
                    }, sc => { });
                    var q = new List<double>[11];
                    for (int k = 0; k < 11; k++) q[k] = new List<double>();
                    var info = new Dictionary<string, List<double>>();
                    foreach (string nm in new[] { "base_rel", "top_rel", "precip_rate", "t_surface", "freezing_level", "eis", "cape", "wind", "w_mid", "rh" })
                        info[nm] = new List<double>();
                    for (int i = 0; i < n; i++)
                    {
                        I1Record g = I1Layout.Unpack(bytes, texels[i] * I1Layout.StrideBytes), c = refQ[i];
                        for (int k = 0; k < 10; k++)
                        {
                            q[k].Add(Math.Abs(g.Amount[k] - c.Amount[k]));
                            if (c.Amount[k] > 0f)
                            {
                                info["base_rel"].Add(Math.Abs(g.BaseM[k] - c.BaseM[k]) / Math.Max(1.0, Math.Abs(c.BaseM[k])));
                                info["top_rel"].Add(Math.Abs(g.TopM[k] - c.TopM[k]) / Math.Max(1.0, Math.Abs(c.TopM[k])));
                            }
                        }
                        q[10].Add(Math.Abs(g["total_cover"] - c["total_cover"]));
                        foreach (string nm in new[] { "precip_rate", "t_surface", "freezing_level", "eis", "cape", "w_mid" })
                            info[nm].Add(Math.Abs(g[nm] - c[nm]));
                        for (int k = 0; k < 4; k++)
                            info["wind"].Add(Math.Max(Math.Abs(g["wind_u" + k] - c["wind_u" + k]), Math.Abs(g["wind_v" + k] - c["wind_v" + k])));
                        info["rh"].Add(Math.Max(Math.Abs(g["rh_low"] - c["rh_low"]), Math.Max(Math.Abs(g["rh_mid"] - c["rh_mid"]), Math.Abs(g["rh_high"] - c["rh_high"]))));
                    }
                    for (int k = 0; k < 11; k++) CountForm("i1.parity." + (k < 10 ? Names[k] : "total_cover"), q[k], true, table);
                    // the texels off by more than 0.01 in any genus: their inputs and both records (to find a discrete GPU / CPU switch)
                    for (int i = 0; i < n; i++)
                    {
                        bool off = false;
                        for (int k = 0; k < 10; k++) off |= q[k][i] > 0.01;
                        if (!off) continue;
                        int tx = texels[i];
                        double la = ll[2 * tx], lo = ll[2 * tx + 1];
                        I1Record g = I1Layout.Unpack(bytes, tx * I1Layout.StrideBytes), c = refQ[i];
                        table.Add("off texel " + tx + " lat " + Fs(la * 180.0 / Math.PI, "0.000") + " lon " + Fs(lo * 180.0 / Math.PI, "0.000") + " water "
                                  + Fs(body.WaterAt(la, lo), "0.0000") + " hEff " + Fs(body.HEffAt(la, lo), "0.0") + " rh " + Fs(rh[tx].x, "0.00000") + " "
                                  + Fs(rh[tx].y, "0.00000") + " " + Fs(rh[tx].z, "0.00000"));
                        table.Add("   gpu " + string.Join(" ", Enumerable.Range(0, 10).Select(k => Names[k] + " " + Fs(g.Amount[k], "0.0000")))
                                  + " | eis " + Fs(g["eis"], "0.00") + " cape " + Fs(g["cape"], "0") + " rh_low " + Fs(g["rh_low"], "0.0000"));
                        table.Add("   ref " + string.Join(" ", Enumerable.Range(0, 10).Select(k => Names[k] + " " + Fs(c.Amount[k], "0.0000")))
                                  + " | eis " + Fs(c["eis"], "0.00") + " cape " + Fs(c["cape"], "0") + " rh_low " + Fs(c["rh_low"], "0.0000"));
                    }
                    foreach (var kv in info)
                    {
                        List<double> v = kv.Value;
                        if (v.Count == 0) continue;
                        var sorted = v.OrderBy(x => x).ToArray();
                        Sink.Info("i1.info." + kv.Key + ".max", sorted[sorted.Length - 1]);
                        Sink.Info("i1.info." + kv.Key + ".p99", sorted[(int)(0.99 * (sorted.Length - 1))]);
                        table.Add("info " + kv.Key.PadRight(16) + " max " + Fs(sorted[sorted.Length - 1], "0.0000") + ", p99 " + Fs(sorted[(int)(0.99 * (sorted.Length - 1))], "0.0000"));
                    }
                    // the generator's totals at the parity texels (information; the cover package P21C judges them)
                    for (int k = 0; k < 10; k++) Sink.Info("i1.mean." + Names[k], Enumerable.Range(0, n).Average(i => (double)I1Layout.Unpack(bytes, texels[i] * I1Layout.StrideBytes).Amount[k]));
                    Sink.Info("i1.mean.total_cover", Enumerable.Range(0, n).Average(i => (double)I1Layout.Unpack(bytes, texels[i] * I1Layout.StrideBytes)["total_cover"]));

                    // ---- gate G4: the HLSL column rule on the double reference's amounts and heights
                    int kc = regCs.FindKernel("RegimeColumnCover");
                    var colIn = new float[30 * n];
                    for (int i = 0; i < n; i++)
                        for (int k = 0; k < 10; k++)
                        {
                            colIn[30 * i + k] = refD[i].Amount[k];
                            colIn[30 * i + 10 + k] = refD[i].BaseM[k];
                            colIn[30 * i + 20 + k] = refD[i].TopM[k];
                        }
                    using (var inBuf = new ComputeBufferScope(30 * n, 4))
                    using (var outBuf = new ComputeBufferScope(n, 4))
                    {
                        inBuf.Buffer.SetData(colIn);
                        regCs.SetInts("_RegDispatch", 0, n, 0, 0);
                        regCs.SetVector("_RegParams", new Vector4(lv, 0f, 0f, 0f));
                        regCs.SetBuffer(kc, "_RegColumnIn", inBuf.Buffer);
                        regCs.SetBuffer(kc, "_RegColumnOut", outBuf.Buffer);
                        regCs.Dispatch(kc, (n + 63) / 64, 1, 1);
                        var gpu = new float[n];
                        outBuf.Buffer.GetData(gpu);
                        var g4 = new List<double>();
                        for (int i = 0; i < n; i++)
                        {
                            var am = new double[10];
                            var bb = new double[10];
                            var tb = new double[10];
                            for (int k = 0; k < 10; k++)
                            {
                                am[k] = refD[i].Amount[k];
                                bb[k] = refD[i].BaseM[k];
                                tb[k] = refD[i].TopM[k];
                            }
                            g4.Add(Math.Abs(gpu[i] - OverlapRule.ColumnCoverRef(am, bb, tb, lv)));
                        }
                        CountForm("i1.g4", g4, true, table);
                    }

                    // ---- I11-Force on the GPU (P9 T6): T6's Ns + Sc regime, radius 200 km, 250 km east of KSC, cover 0.8, active from the next
                    // keyframe ahead; the forced keyframe's I1 over the force's core (weight 1): mean total cover within 5 % absolute
                    // (keyUt + 1 200 s is already built unforced by the steady phase; the next new keyframe is keyUt + 1 800 s)
                    double keyF = keyUt + 3.0 * WeatherLattice.Reference.KeyframeSeconds;
                    var force = new I11Force
                    {
                        Kind = I11RegimeKind.NsSc, LatRad = -0.0972 * Math.PI / 180.0, LonRad = (-74.5577 + 250000.0 / KerbinRadius * 180.0 / Math.PI) * Math.PI / 180.0,
                        RadiusM = 200000.0, Ut0 = keyF, Cover = 0.8,
                    };
                    force.Solve(sk, sk.At(keyF), lv);
                    Sink.Flag("i1.force.reachable", force.Reachable);
                    host.Forces = new[] { force };
                    var tf = new TimeRecord { WeatherUt = keyF - 2.0 * WeatherLattice.Reference.KeyframeSeconds + 1.0, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                    int readyF = host.KeyframesReady;
                    var fw = System.Diagnostics.Stopwatch.StartNew();
                    int fa = -1, fb = -1;
                    double falpha;
                    while (fw.Elapsed.TotalMinutes < 10.0 && !(host.KeyframesReady > readyF && host.TryBracket(tf.WeatherUt, out fa, out fb, out falpha)))
                    {
                        host.Frame(tf);
                        yield return null;
                    }
                    int fbuf = -1;
                    for (int k = 0; k < RdfKeyframePlan.Held; k++) if (host.Plan.KeyUt(k) == keyF && host.Plan.State(k) == RdfKeyState.Ready) fbuf = k;
                    Sink.Flag("i1.force.keyframe_ready", fbuf >= 0);
                    if (fbuf >= 0)
                    {
                        host.I1(fbuf).GetData(words);
                        Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
                        var coreCover = new List<double>();
                        for (int tx = 0; tx < L0Cube.Count; tx++)
                        {
                            double la = ll[2 * tx], lo = ll[2 * tx + 1];
                            double c = Math.Sin(la) * Math.Sin(force.LatRad) + Math.Cos(la) * Math.Cos(force.LatRad) * Math.Cos(lo - force.LonRad);
                            if (Math.Acos(Math.Max(-1.0, Math.Min(1.0, c))) * KerbinRadius <= I11Force.EdgeShare * force.RadiusM)
                                coreCover.Add(I1Layout.Unpack(bytes, tx * I1Layout.StrideBytes)["total_cover"]);
                        }
                        double mc = coreCover.Count > 0 ? coreCover.Average() : double.NaN;
                        Sink.Info("i1.force.core_texels", coreCover.Count);
                        Sink.Info("i1.force.mean_cover", mc);
                        Sink.AtMost("i1.force.cover_miss_abs", Math.Abs(mc - force.Cover), 0.05);
                        table.Add("I11-Force Ns+Sc: requested 0.8, solved x " + Fs(force.X, "0.0000") + "; GPU core mean cover " + Fs(mc, "0.0000") + " over " + coreCover.Count + " texels");

                        // The host no longer advances. Reuse its last I1 buffer and leave its RDF inputs untouched.
                        host.Rdf.KeyframeRh(fbuf).GetData(rh);
                        var forcedSnap = sk.At(keyF);
                        var cu = new I11Force
                        {
                            Kind = I11RegimeKind.CumulusAlone, LatRad = force.LatRad, LonRad = force.LonRad + 120000.0 / KerbinRadius,
                            RadiusM = force.RadiusM, Ut0 = keyF, Cover = 0.3,
                        };
                        cu.Solve(sk, forcedSnap, lv);
                        // The Cu-only diagnosis may saturate below the request. Check the solver and actual cover.
                        var single = new I1Record();
                        RegimeTexel.Diagnose(sk, forcedSnap, cu.LatRad, cu.LonRad, 0.5, 0.4, 0.3,
                            new SkeletonSample(), single, lv, null, new[] { cu });
                        Sink.Info("i1.force.cu_reachable", cu.Reachable ? 1 : 0);
                        Sink.Info("i1.force.cu_reached", cu.ReachedCover);
                        Sink.Flag("i1.force.cu_solution", Math.Abs(single["total_cover"] - cu.ReachedCover) <= 1e-6 &&
                            (cu.Reachable ? Math.Abs(cu.ReachedCover - cu.Cover) <= 1e-3 : cu.X == 1 && cu.ReachedCover < cu.Cover));
                        // P9 T6 checks I2 statistics over the core. Report the solver's point deficit separately.
                        Sink.Info("i1.force.cu_miss_abs", Math.Abs(cu.ReachedCover - cu.Cover));
                        Sink.Flag("i1.force.cu_only", single.Amount[RegimeDiagnosis.Cu] > 0 &&
                            Enumerable.Range(0, 10).All(g => g == RegimeDiagnosis.Cu || single.Amount[g] == 0));
                        var warpBuilder = new WarpTierBuilder(new Skeleton(body));
                        var frame = new WarpTierFrame();
                        warpBuilder.Build(keyF, frame);
                        double catMs;
                        var warpSnap = warpBuilder.Snapshot(keyF, out catMs);
                        var slot = new float[RdfPackLayout.SlotFloats];
                        bool fits = RdfPack.PackSnapshot(body, forcedSnap, slot, 0) && frame.Fits;
                        // the force key's alive cells (P22 round 2): the RDF pass gets them uploaded, both twins read them (the W frame's pack
                        // is the same list at the tier grid)
                        var forceCellList = new WeatherCellList(sk);
                        forceCellList.At(keyF, forcedSnap);
                        var forceCells = new CellSteeringPack();
                        forceCells.Build(forceCellList, body, L0Cube.N, keyF);
                        fits &= forceCells.Fits && frame.CellPack.Fits;
                        Sink.Flag("i1.force.packs_fit", fits);
                        if (fits)
                        using (var warp = new WarpTierGpu(regCs, body, lv, tables: host.Rdf))
                        {
                            warp.Upload(frame);
                            var warpWords = new uint[(int)((long)warp.Texels * I1Layout.StrideBytes / 4)];
                            var warpBytes = new byte[warpWords.Length * 4];
                            float[] warpLl = WarpTierGrid.LatLonTable(warp.GridN);
                            foreach (var pair in new[] { new[] { force, cu }, new[] { cu, force } })
                            {
                                string order = pair[0] == force ? "ns_cu" : "cu_ns";
                                host.Forces = warp.Forces = pair;
                                host.Regime.Sequence.Reset();
                                host.Regime.Sequence.Begin(keyF, fbuf);
                                host.Regime.UploadCells(forceCells);
                                host.Regime.UploadPack(slot);
                                while (host.Regime.Step(host.Rdf.KeyframeRh(fbuf))) yield return null;
                                Sink.Flag("i1.force.rdf." + order + ".complete", host.Regime.Sequence.Complete);
                                host.I1(fbuf).GetData(words);
                                Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
                                ForceParity("i1.force.rdf." + order, sk, forcedSnap, pair, lv, ll, rh, bytes, table, forceCells);

                                bool sent = warp.Dispatch(0, warp.Texels);
                                Sink.Flag("i1.force.w." + order + ".complete", sent);
                                if (!sent) continue;
                                yield return null;
                                // the W tier runs at its own grid (WarpTierGrid.DefaultN 256), the RDF keyframe at L0Cube.N (512): the scene's
                                // L0-sized read failed on 2026-12-21 (188 743 680 bytes asked of a 47 185 920-byte W buffer)
                                warp.I1.GetData(warpWords);
                                Buffer.BlockCopy(warpWords, 0, warpBytes, 0, warpBytes.Length);
                                ForceParity("i1.force.w." + order, sk, warpSnap, pair, lv, warpLl, null, warpBytes, table, frame.CellPack);
                            }
                        }
                    }
                    host.Forces = null;

                    // ---- SKELETON PROBE (P21C merge check item 3): SkelRegime's mid-level w terms on the GPU against Skeleton.Sample's at the
                    // parity texels whose w_mid differs by more than 0.003 or whose genera are off by more than 0.01 (information rows)
                    var probeIdx = new List<int>();
                    for (int i = 0; i < n; i++)
                    {
                        bool off = info["w_mid"][i] > 0.003;
                        for (int k = 0; k < 10; k++) off |= q[k][i] > 0.01;
                        if (off) probeIdx.Add(i);
                    }
                    if (probeIdx.Count > 64) probeIdx = probeIdx.GetRange(0, 64);
                    if (probeIdx.Count > 0)
                    {
                        var slotF = new float[RdfPackLayout.SlotFloats];
                        bool packed = RdfPack.PackSnapshot(body, snap, slotF, 0);
                        var places = probeIdx.Select(i => new Vector2(ll[2 * texels[i]], ll[2 * texels[i] + 1])).ToArray();
                        float[] pg = host.Regime.ProbeSkeleton(slotF, places);
                        var smp = new SkeletonSample();
                        table.Add("skeleton probe (packed " + packed + "): gpu w0 w1 w2 | front belts highs tc mcs ek oro wraw comp asc env desc ; ref W0 W1 W2 | frontal belts highs tc mcs env ekman oro");
                        for (int j = 0; j < probeIdx.Count; j++)
                        {
                            int i = probeIdx[j];
                            sk.Sample(snap, places[j].x, places[j].y, smp);
                            table.Add("probe texel " + texels[i] + " lat " + Fs(places[j].x * 180.0 / Math.PI, "0.000") + " lon " + Fs(places[j].y * 180.0 / Math.PI, "0.000")
                                      + " dw_mid " + Fs(info["w_mid"][i], "0.00000"));
                            table.Add("   gpu " + string.Join(" ", Enumerable.Range(0, 15).Select(k => Fs(pg[16 * j + k], "0.00000"))));
                            table.Add("   ref " + string.Join(" ", new[] { smp.W[0], smp.W[1], smp.W[2], smp.WFrontal[1], smp.WBelts[1], smp.WHighs[1], smp.WTc[1], smp.WMcs[1],
                                smp.WEnvelope[1], smp.WEkman, smp.WOrographic }.Select(v => Fs(v, "0.00000"))));
                        }
                    }
                }
            }
            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "p20b-i1-parity.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            Sink.Flag("i1.completed", true);
        }

        private void ForceParity(string prefix, Skeleton sk, SkeletonSnapshot snap, I11Force[] pair, float lv,
            float[] ll, Vector4[] rh, byte[] gpu, List<string> table, CellSteeringPack cells)
        {
            var groups = new[] { "edge", "overlap", "core_edge", "core" };
            var cuCore = new List<double>();
            double foreignMax = 0;
            var errors = new List<double>[groups.Length, 11];
            for (int j = 0; j < groups.Length; j++)
                for (int k = 0; k < 11; k++) errors[j, k] = new List<double>();
            var scratch = new SkeletonSample();
            var packed = new byte[I1Layout.StrideBytes];
            // the texels of the grid `ll` belongs to (L0Cube for the RDF pass, the W tier's own grid for W)
            for (int tx = 0; tx < ll.Length / 2; tx++)
            {
                double lat = ll[2 * tx], lon = ll[2 * tx + 1];
                double a = pair[0].Weight(lat, lon, KerbinRadius), b = pair[1].Weight(lat, lon, KerbinRadius);
                if (a == 0 && b == 0) continue;
                int group = b == 1 || (a == 1 && b == 0) ? 3 : a == 1 ? 2 : a > 0 && b > 0 ? 1 : 0;
                var rec = new I1Record();
                if (rh == null)
                    WarpTierTexel.Diagnose(sk, snap, lat, lon, scratch, rec, lv, pair, cells);
                else
                    RegimeTexel.Diagnose(sk, snap, lat, lon, Clamp01(rh[tx].x), Clamp01(rh[tx].y), Clamp01(rh[tx].z),
                        scratch, rec, lv, forces: pair, cells: cells);
                I1Layout.Pack(rec, packed, 0);
                var cpu = I1Layout.Unpack(packed, 0);
                var actual = I1Layout.Unpack(gpu, tx * I1Layout.StrideBytes);
                if (b == 1 && pair[1].Kind == I11RegimeKind.CumulusAlone)
                {
                    cuCore.Add(actual["total_cover"]);
                    for (int k = 0; k < 10; k++)
                        if (k != RegimeDiagnosis.Cu) foreignMax = Math.Max(foreignMax, actual.Amount[k]);
                }
                for (int k = 0; k < 10; k++) errors[group, k].Add(Math.Abs(actual.Amount[k] - cpu.Amount[k]));
                errors[group, 10].Add(Math.Abs(actual["total_cover"] - cpu["total_cover"]));
            }
            if (pair[1].Kind == I11RegimeKind.CumulusAlone)
            {
                Sink.Info(prefix + ".cu_core_texels", cuCore.Count);
                double mean = cuCore.Count > 0 ? cuCore.Average() : double.NaN;
                Sink.Info(prefix + ".cu_core_mean", mean);
                Sink.AtMost(prefix + ".cu_core_miss_abs", Math.Abs(mean - pair[1].Cover), 0.05);
                Sink.AtMost(prefix + ".cu_foreign_max", foreignMax, 0);
            }
            for (int j = 0; j < groups.Length; j++)
            {
                string key = prefix + "." + groups[j] + ".";
                Sink.Flag(key + "sampled", errors[j, 10].Count > 0);
                for (int k = 0; k < 11; k++)
                    CountForm(key + (k < 10 ? Names[k] : "total_cover"), errors[j, k], true, table);
            }
        }

        // a ComputeBuffer released at the end of a using block
        private sealed class ComputeBufferScope : IDisposable
        {
            internal readonly ComputeBuffer Buffer;

            internal ComputeBufferScope(int count, int stride) { Buffer = new ComputeBuffer(count, stride); }

            public void Dispose() { Buffer.Release(); }
        }
    }
}
