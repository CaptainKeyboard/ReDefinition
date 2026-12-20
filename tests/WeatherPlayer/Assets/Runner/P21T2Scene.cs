using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace ReDefinition.WeatherPlayer
{
    // S0 P21 P2 T2 COST (S0-PLAN P21 Done "T2 thresholds (CPU <= 30 ms/keyframe/body; W share <= 1.3 ms; GPU <= 0.1 ms average, W <= 0.1 ms
    // total; cold start <= 1.5 s); P10 class table recomputed ONCE (C4)"; P2-v4 T2; D-P16-1 (5) the map cost row). Kerbin (seed 0x5EED) with
    // the home raster from -terrainDir, as p20b-i1-parity. Rows "t2.*", table p21-t2.txt:
    // 1. CPU PER KEYFRAME (main thread of the Mono player, one fresh Skeleton): per R0 keyframe on the 600 s lattice the snapshot of its one
    //    new raster (Skeleton.At + RdfPack, the worker's work) + the cell and system list at the key UT; the first keyframe is the cold list
    //    (all buckets of its span), then -t2Keys steady ones: t2.cpu.r0.max_ms (<= 30). An R3 keyframe (4 800 s step: 8 new rasters + the
    //    list): t2.cpu.r3.max_ms (<= 30, the row names R0-R3).
    // 2. COLD START (GeneratorI1Host from empty, UNSLICED: up to CallsPerFrame host frames per player frame, the loading-screen case of P10-v4
    //    2.4): wall time until the bracket at -t2Ut is ready and the GPU finished it (a readback): t2.cold.wall_s (<= 1.5).
    // 3. STEADY KEYFRAMES (the same host, one dispatch per frame, each timed by the proxy's GPU timestamps): per keyframe the summed ms per
    //    kind (raster, init, trace, upsample, regime) and the rasters it built: t2.key.gpu_ms (the measured C of the class table),
    //    t2.key.raster_ms (per raster), t2.key.dispatch_max_ms (<= 0.5, any frame).
    // 4. WARP TIER per frame at the rates -t2Rates: the CPU part (WarpTierWorker: catalogue, balance, pack, cell list) and the GPU tier
    //    (WarpTierI1) at each grid of -t2Grids (256 = the plan's grid L0; smaller = lever L-F2-7): t2.w.<rate>.cpu.max_ms (<= 1.3, after
    //    WarmFrames), t2.w.<n>.gpu.max_ms (<= 0.1 per frame in total; one body here).
    // 5. WARP TIER PARITY (information; the kernel against its double twin WarpTierTexel) at -t2Parity random texels of the 256 grid.
    // 6. MAP MODE NODE BUILD under W (AdvectMapNodes) at stretch 0 (1 000x) and 4 (100 000x): t2.map.s<m>.gpu_ms, the per-frame share, and the
    //    node parity against AdvectMap (CPU double, the same wind) in metres (information, O3 0.5 texel = 1 841 m).
    // 7. THE CLASS TABLE recomputed from rows 3 (P10-v4 2.2 formula): C_n = C + (2^n - 1) raster, keep-pace = 600 2^n 4.8 / C_n, margin 1.25.
    // -mode scene -scene p21-t2 [-terrainDir <folder>] [-t2Ut u] [-t2Keys n] [-t2Rates a,b,c] [-t2Grids a,b] [-t2WFrames n] [-t2Parity n].
    // No proxy upscaler; the proxy dxgi.dll beside the player gives the timestamps. KSP must not run; GPU lock, exclusive.
    [WeatherScene("p21-t2")]
    public sealed class P21T2Scene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private const int MarkStart = 121, MarkEnd = 122;
        // [CLAUDE] host frames per player frame in the unsliced cold start (each does at most one dispatch; loading screen, no frame shown)
        private const int CallsPerFrame = 256;
        // [CLAUDE] warp-tier frames at each rate before the timed ones (the cell list's cold buckets and the JIT)
        private const int WarmFrames = 8;
        // [P2-v4 T2] the bars
        private const double CpuKeyframeBarMs = 30.0, WCpuBarMs = 1.3, WGpuBarMs = 0.1, AnyFrameBarMs = 0.5, ColdBarS = 1.5;
        // [P10-v4 2.2] the GPU budget per real second per active body (0.1 ms x 48 fps) and the class margin
        private const double GpuMsPerRealSecond = 4.8, Margin = 1.25, Fps = 48.0;
        private static readonly string[] Names = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

        private readonly float[] segments = new float[64];

        private static string Fs(double v, string f = "0.000") { return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture); }

        private static int ArgI(string name, int dflt)
        {
            int v;
            string s = WeatherPass.Argument(name);
            return s != null && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static double[] ArgList(string name, double[] dflt)
        {
            string s = WeatherPass.Argument(name);
            if (s == null) return dflt;
            return s.Split(',').Select(x => double.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        }

        private static double Median(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            var a = v.OrderBy(x => x).ToArray();
            return a[a.Length / 2];
        }

        private static double Max(List<double> v) { return v.Count > 0 ? v.Max() : double.NaN; }

        // the segment of a marker pair after the frame was presented (up to 12 frames); NaN when lost
        private IEnumerator ReadSegments(int[] ends, double[] into)
        {
            for (int k = 0; k < into.Length; k++) into[k] = double.NaN;
            for (int f = 0; f < 12; f++)
            {
                yield return null;
                float tot;
                int num;
                if (!WeatherGpuTimer.Read(segments, out tot, out num)) continue;
                bool all = true;
                for (int k = 0; k < ends.Length; k++)
                {
                    float sg = segments[ends[k] - WeatherGpuTimer.SlabStart];
                    if (sg >= 0f) into[k] = sg;
                    else all = false;
                }
                if (all) yield break;
            }
        }

        public override IEnumerator Run()
        {
            ComputeShader rdfCs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            ComputeShader regCs = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
            ComputeShader mapCs = Resources.Load<ComputeShader>(AdvectMapGpu.ComputeName);
            Sink.Flag("t2.compute_loaded", rdfCs != null && regCs != null && mapCs != null);
            if (rdfCs == null || regCs == null || mapCs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("t2.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            string us = WeatherPass.Argument("-t2Ut");
            double u0;
            if (us == null || !double.TryParse(us, NumberStyles.Float, CultureInfo.InvariantCulture, out u0)) u0 = 12445200.0;
            double ut0 = Math.Floor(u0 / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds;
            int keys = Math.Max(2, ArgI("-t2Keys", 6));
            double[] rates = ArgList("-t2Rates", new[] { 1000.0, 10000.0, 100000.0 });
            int[] grids = ArgList("-t2Grids", new[] { 256.0, 128.0, 64.0 }).Select(x => (int)x).ToArray();
            int wFrames = Math.Max(4, ArgI("-t2WFrames", 48));
            int nParity = Math.Max(64, ArgI("-t2Parity", 1024));
            var table = new List<string>();
            bool timer = WeatherGpuTimer.Start();
            Sink.Info("t2.gpu_timer_available", timer ? 1 : 0);
            table.Add("P21 T2 on " + SystemInfo.graphicsDeviceName + ", " + SystemInfo.processorType + ", Unity " + Application.unityVersion + ", key UT " + Fs(ut0, "0"));

            // ================================================================ 1. CPU per keyframe (main thread)
            var sk = new Skeleton(body);
            {
                var cl = new WeatherCellList(sk);
                var pack = new float[RdfPackLayout.SlotFloats];
                var r0 = new List<double>();
                double cold = double.NaN, coldCells = double.NaN;
                var snapMs = new List<double>();
                var cellMs = new List<double>();
                for (int k = 0; k <= keys; k++)
                {
                    double key = ut0 + k * WeatherLattice.Reference.KeyframeSeconds;
                    var w = Stopwatch.StartNew();
                    SkeletonSnapshot snap = sk.At(key);
                    RdfPack.PackSnapshot(body, snap, pack, 0);
                    double ts = w.Elapsed.TotalMilliseconds;
                    cl.At(key, snap);
                    cl.Forget(key);
                    double tc = w.Elapsed.TotalMilliseconds - ts;
                    if (k == 0)
                    {
                        cold = ts + tc;
                        coldCells = tc;
                    }
                    else
                    {
                        r0.Add(ts + tc);
                        snapMs.Add(ts);
                        cellMs.Add(tc);
                    }
                    yield return null;
                }
                Sink.Info("t2.cpu.cold_list_ms", cold);
                Sink.Info("t2.cpu.r0.snapshot_median_ms", Median(snapMs));
                Sink.Info("t2.cpu.r0.cells_median_ms", Median(cellMs));
                Sink.Info("t2.cpu.r0.median_ms", Median(r0));
                // D-P21-1 (1): P10-v4 2.2 "C = 30 ms CPU per keyframe (not binding)": information against the 30 ms row
                Sink.Info("t2.cpu.r0.max_ms", Max(r0));
                Sink.Info("t2.cpu.r0.max_over_30_ms_row", Max(r0) / CpuKeyframeBarMs);
                Sink.Info("t2.cpu.drives_skipped", cl.DrivesSkipped);
                Sink.Info("t2.cpu.drives_evaluated", cl.DrivesEvaluated);
                table.Add("1. CPU per R0 keyframe (1 raster snapshot + cell list): median " + Fs(Median(r0), "0.00") + " ms, max " + Fs(Max(r0), "0.00")
                          + " ms (snapshot median " + Fs(Median(snapMs), "0.00") + ", cell list median " + Fs(Median(cellMs), "0.00") + "); cold list "
                          + Fs(cold, "0.0") + " ms (cells " + Fs(coldCells, "0.0") + ")");
                // R3: 8 new rasters per keyframe step + the list
                var r3 = new List<double>();
                double keyR3 = ut0 + (keys + 1) * WeatherLattice.Reference.KeyframeSeconds;
                for (int k = 0; k < 3; k++)
                {
                    double key = keyR3 + (k + 1) * WeatherLattice.Reference.KeyframeStep(3);
                    var w = Stopwatch.StartNew();
                    SkeletonSnapshot snap = null;
                    for (int j = 7; j >= 0; j--)
                    {
                        snap = sk.At(key - j * WeatherLattice.Reference.KeyframeSeconds);
                        RdfPack.PackSnapshot(body, snap, pack, 0);
                    }
                    cl.At(key, snap);
                    cl.Forget(key);
                    r3.Add(w.Elapsed.TotalMilliseconds);
                    yield return null;
                }
                Sink.Info("t2.cpu.r3.median_ms", Median(r3));
                Sink.Info("t2.cpu.r3.max_ms", Max(r3));
                table.Add("1. CPU per R3 keyframe (8 raster snapshots + cell list): median " + Fs(Median(r3), "0.0") + " ms, max " + Fs(Max(r3), "0.0") + " ms");
            }

            // ================================================================ 2. + 3. cold start, steady keyframes
            double keyGpu = double.NaN, rasterMs = double.NaN;
            using (var host = new GeneratorI1Host(rdfCs, regCs, body, lv))
            {
                Sink.Info("t2.vram.generator_mb", host.VramMb);
                var t = new TimeRecord { WeatherUt = ut0 + 1.0, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                var cw = Stopwatch.StartNew();
                int frames = 0;
                bool ready = false;
                int a, b;
                double alpha;
                while (!ready && cw.Elapsed.TotalSeconds < 120.0)
                {
                    for (int c = 0; c < CallsPerFrame && !ready; c++)
                    {
                        host.Frame(t);
                        ready = host.TryBracket(t.WeatherUt, out a, out b, out alpha);
                    }
                    if (ready) break;
                    frames++;
                    yield return null;
                }
                double coldDispatched = cw.Elapsed.TotalSeconds;
                if (ready)
                {
                    host.TryBracket(t.WeatherUt, out a, out b, out alpha);
                    var one = new uint[1];
                    host.I1(b).GetData(one, 0, 0, 1);
                }
                double coldS = cw.Elapsed.TotalSeconds;
                Sink.Flag("t2.cold.bracket_ready", ready);
                Sink.Info("t2.cold.frames", frames);
                Sink.Info("t2.cold.snapshots_built", host.SnapshotsBuilt);
                Sink.Info("t2.cold.dispatched_s", coldDispatched);
                Sink.AtMost("t2.cold.wall_s", coldS, ColdBarS);
                table.Add("2. cold start (unsliced, " + CallsPerFrame + " host frames per player frame): " + Fs(coldS, "0.000") + " s wall to the bracket incl. GPU ("
                          + frames + " frames, " + host.SnapshotsBuilt + " snapshots on the worker)");

                // steady keyframes, every dispatch timed (one per frame)
                if (ready && timer)
                {
                    host.Rdf.BeforeDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkStart);
                    host.Rdf.AfterDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkEnd);
                    host.Regime.BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart);
                    host.Regime.AfterDispatch = cb => WeatherGpuTimer.Mark(cb, MarkEnd);
                    string[] kinds = { "raster", "init", "trace", "upsample", "regime" };
                    var perKey = new List<double[]>();
                    var rasterCounts = new List<int>();
                    double dispatchMax = 0.0;
                    // the longest dispatch per kind (D-P21-6 (1): which kind sets the any-frame maximum)
                    var kindMax = new double[kinds.Length];
                    int lost = 0;
                    var seg = new double[1];
                    var ends = new[] { MarkEnd };
                    // keyframe 0 finishes the one ahead the cold phase began (not timed in full); keyframes 1..keys are timed
                    for (int k = 0; k <= keys; k++)
                    {
                        t.WeatherUt = ut0 + 1.0 + k * WeatherLattice.Reference.KeyframeSeconds;
                        int before = host.KeyframesReady;
                        var sums = new double[kinds.Length];
                        var counts = new int[kinds.Length];
                        var timed = new int[kinds.Length];
                        var rasters = new HashSet<long>();
                        var kw = Stopwatch.StartNew();
                        // keyframe 0 may have been finished by the cold phase already: it stops after 60 frames without a dispatch
                        int idle = 0, idleMax = k == 0 ? 60 : 3000;
                        while (host.KeyframesReady == before && kw.Elapsed.TotalMinutes < 5.0 && idle < idleMax)
                        {
                            host.Frame(t);
                            if (host.LastDispatch == 0) idle++;
                            else idle = 0;
                            int kind = -1;
                            if (host.LastDispatch == 2) kind = 4;
                            else if (host.LastDispatch == 1)
                            {
                                RdfGridStep st = host.Rdf.LastStep;
                                switch (st.Kind)
                                {
                                    case RdfGridStepKind.Raster:
                                        kind = 0;
                                        rasters.Add(st.RasterIndex);
                                        break;
                                    case RdfGridStepKind.Init: kind = 1; break;
                                    case RdfGridStepKind.Trace: kind = 2; break;
                                    case RdfGridStepKind.Upsample: kind = 3; break;
                                }
                            }
                            if (kind < 0)
                            {
                                yield return null;
                                continue;
                            }
                            IEnumerator rs = ReadSegments(ends, seg);
                            while (rs.MoveNext()) yield return rs.Current;
                            counts[kind]++;
                            if (double.IsNaN(seg[0]))
                            {
                                lost++;
                                continue;
                            }
                            timed[kind]++;
                            sums[kind] += seg[0];
                            dispatchMax = Math.Max(dispatchMax, seg[0]);
                            kindMax[kind] = Math.Max(kindMax[kind], seg[0]);
                        }
                        if (k == 0) continue;
                        // a dispatch whose timestamp was lost counts with its kind's mean in this keyframe (raw sums in the table line)
                        string raw = string.Join(", ", kinds.Select((nm, i) => nm + " " + Fs(sums[i], "0.000") + " (" + timed[i] + "/" + counts[i] + ")"));
                        for (int i = 0; i < kinds.Length; i++) if (timed[i] > 0) sums[i] *= counts[i] / (double)timed[i];
                        table.Add("3. keyframe " + k + " raw timed sums (timed/dispatched): " + raw);
                        Sink.Flag("t2.key" + k + ".built", host.KeyframesReady > before);
                        perKey.Add(sums);
                        rasterCounts.Add(rasters.Count);
                        table.Add("3. steady keyframe " + k + ": " + string.Join(", ", kinds.Select((nm, i) => nm + " " + Fs(sums[i], "0.000"))) + " ms; rasters " + rasters.Count
                                  + "; total " + Fs(sums.Sum(), "0.000") + " ms");
                    }
                    host.Rdf.BeforeDispatch = host.Rdf.AfterDispatch = null;
                    host.Regime.BeforeDispatch = host.Regime.AfterDispatch = null;
                    var totals = perKey.Select(s => s.Sum()).ToList();
                    keyGpu = Median(totals);
                    var perRaster = perKey.Select((s, i) => rasterCounts[i] > 0 ? s[0] / rasterCounts[i] : double.NaN).Where(x => !double.IsNaN(x)).ToList();
                    rasterMs = Median(perRaster);
                    Sink.Info("t2.key.gpu_ms", keyGpu);
                    Sink.Info("t2.key.gpu_max_ms", Max(totals));
                    Sink.Info("t2.key.raster_ms", rasterMs);
                    for (int i = 0; i < kinds.Length; i++) Sink.Info("t2.key." + kinds[i] + "_median_ms", Median(perKey.Select(s => s[i]).ToList()));
                    Sink.Info("t2.key.lost_timestamps", lost);
                    Sink.AtMost("t2.key.dispatch_max_ms", dispatchMax, AnyFrameBarMs);
                    for (int i = 0; i < kinds.Length; i++) Sink.Info("t2.key." + kinds[i] + "_dispatch_max_ms", kindMax[i]);
                    table.Add("3. dispatch max per kind: " + string.Join(", ", kinds.Select((nm, i) => nm + " " + Fs(kindMax[i], "0.000"))) + " ms");
                    table.Add("3. steady keyframe GPU: median " + Fs(keyGpu, "0.000") + " ms (max " + Fs(Max(totals), "0.000") + "), per raster " + Fs(rasterMs, "0.000")
                              + " ms, dispatch max " + Fs(dispatchMax, "0.000") + " ms, lost timestamps " + lost);
                }
            }
            yield return null;

            // ================================================================ 4. the warp tier per frame
            var wsk = new Skeleton(body);
            var gpus = new List<WarpTierGpu>();
            WarpTierFrame lastFrame = null;
            using (var worker = new WarpTierWorker(wsk))
            {
                try
                {
                    foreach (int n in grids) gpus.Add(new WarpTierGpu(regCs, body, lv, n));
                    for (int g = 0; g < gpus.Count; g++)
                    {
                        int gi = g;
                        Sink.Info("t2.vram.w" + grids[g] + "_mb", gpus[g].VramMb);
                        gpus[g].BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart + 2 * (gi + 1));
                        gpus[g].AfterDispatch = cb => WeatherGpuTimer.Mark(cb, MarkEnd + 2 * (gi + 1));
                    }
                    var ends = Enumerable.Range(0, gpus.Count).Select(g => MarkEnd + 2 * (g + 1)).ToArray();
                    var seg = new double[gpus.Count];
                    var gpuMs = gpus.Select(_ => new List<double>()).ToArray();
                    foreach (double rate in rates)
                    {
                        double ut = ut0 + 1.0;
                        double dt = rate / Fps;
                        var cpu = new List<double>();
                        var cat = new List<double>();
                        var bal = new List<double>();
                        var pk = new List<double>();
                        var cel = new List<double>();
                        double firstCpu = double.NaN;
                        int cellsMax = 0, overflowMax = 0, buckets = 0;
                        double busy0 = double.NaN;
                        for (int f = 0; f < WarmFrames + wFrames; f++)
                        {
                            if (f == WarmFrames) busy0 = worker.BusyMs;
                            worker.Request(ut);
                            worker.WaitIdle();
                            WarpTierFrame fr;
                            if (!worker.TryTake(out fr))
                            {
                                Sink.Flag("t2.w.frame_built", false);
                                yield break;
                            }
                            if (f == 0) firstCpu = fr.TotalMs;
                            if (f >= WarmFrames)
                            {
                                cpu.Add(fr.TotalMs);
                                cat.Add(fr.CatalogueMs);
                                bal.Add(fr.BalanceMs);
                                pk.Add(fr.PackMs);
                                cel.Add(fr.CellsMs);
                                buckets += fr.BucketsBuilt;
                            }
                            cellsMax = Math.Max(cellsMax, fr.Cells);
                            overflowMax = Math.Max(overflowMax, fr.CellOverflow);
                            foreach (WarpTierGpu gp in gpus)
                            {
                                gp.Upload(fr);
                                gp.Dispatch(0, gp.Texels);
                            }
                            if (lastFrame != null) worker.Recycle(lastFrame);
                            lastFrame = fr;
                            if (timer)
                            {
                                IEnumerator rs = ReadSegments(ends, seg);
                                while (rs.MoveNext()) yield return rs.Current;
                                if (f >= WarmFrames)
                                    for (int g = 0; g < gpus.Count; g++)
                                        if (!double.IsNaN(seg[g])) gpuMs[g].Add(seg[g]);
                            }
                            else yield return null;
                            ut += dt;
                        }
                        // the worker's whole load per frame (frames + the lattice prefetch; D-P21-1 item 2): the W share of P2 T2
                        double load = (worker.BusyMs - busy0) / wFrames;
                        string p = "t2.w." + rate.ToString("0", CultureInfo.InvariantCulture);
                        // round 2's per-frame mode (a state every frame): information beside the strided states of 4c (D-P21-4)
                        Sink.Info(p + ".perframe.cpu.load_per_frame_ms", load);
                        Sink.Info(p + ".cpu.first_ms", firstCpu);
                        Sink.Info(p + ".cpu.median_ms", Median(cpu));
                        Sink.Info(p + ".cpu.catalogue_median_ms", Median(cat));
                        Sink.Info(p + ".cpu.balance_median_ms", Median(bal));
                        Sink.Info(p + ".cpu.pack_median_ms", Median(pk));
                        Sink.Info(p + ".cpu.cells_median_ms", Median(cel));
                        Sink.Info(p + ".cells_max", cellsMax);
                        Sink.Info(p + ".cell_overflow_max", overflowMax);
                        Sink.Info(p + ".buckets_per_frame", cpu.Count > 0 ? buckets / (double)cpu.Count : double.NaN);
                        Sink.Info(p + ".cpu.max_ms", Max(cpu));
                        table.Add("4. W at " + rate.ToString("0", CultureInfo.InvariantCulture) + "x: worker load per frame " + Fs(load, "0.00") + " ms (frames + lattice prefetch); frame path median "
                                  + Fs(Median(cpu), "0.00") + " ms, max " + Fs(Max(cpu), "0.00")
                                  + " (catalogue " + Fs(Median(cat), "0.00") + ", balance " + Fs(Median(bal), "0.00") + ", pack " + Fs(Median(pk), "0.00") + ", cells "
                                  + Fs(Median(cel), "0.00") + "; buckets per frame " + Fs(cpu.Count > 0 ? buckets / (double)cpu.Count : double.NaN, "0.00") + "); first frame "
                                  + Fs(firstCpu, "0.0") + " ms; cells max " + cellsMax + ", overflow max " + overflowMax);
                    }
                    for (int g = 0; g < gpus.Count; g++)
                    {
                        string p = "t2.w.gpu." + grids[g];
                        Sink.Info(p + ".count", gpuMs[g].Count);
                        Sink.Info(p + ".median_ms", Median(gpuMs[g]));
                        if (grids[g] == WarpTierGrid.DefaultN) Sink.AtMost(p + ".max_ms", Max(gpuMs[g]), WGpuBarMs);
                        else Sink.Info(p + ".max_ms", Max(gpuMs[g]));
                        table.Add("4. W GPU per frame, grid " + grids[g] + "^2 per face (" + gpus[g].Texels + " texels): median " + Fs(Median(gpuMs[g]), "0.000") + " ms, max "
                                  + Fs(Max(gpuMs[g]), "0.000") + " ms over " + gpuMs[g].Count + " frames");
                    }

                    // ================================================================ 4b. the 256 tier SLICED over k frames (D-P21-1 item 6)
                    // k from the bar: the whole-grid median over 0.1 ms; slice s of k dispatched in frame s (one frame's state uploaded per k
                    // frames); every texel is then refreshed every k frames: its state lags by up to k frames of game time (k x rate / 48)
                    int g256 = Array.IndexOf(grids, WarpTierGrid.DefaultN);
                    if (g256 >= 0 && lastFrame != null && gpuMs[g256].Count > 0 && timer)
                    {
                        WarpTierGpu gp = gpus[g256];
                        int ks = (int)Math.Ceiling(Median(gpuMs[g256]) / WGpuBarMs);
                        var sliceMs = new List<double>();
                        var sseg = new double[1];
                        var send = new[] { MarkEnd + 2 * (g256 + 1) };
                        gp.Upload(lastFrame);
                        for (int f = 0; f < 3 * ks; f++)
                        {
                            int s = f % ks;
                            int first = (int)((long)gp.Texels * s / ks), count = (int)((long)gp.Texels * (s + 1) / ks) - first;
                            gp.Dispatch(first, count);
                            IEnumerator rs = ReadSegments(send, sseg);
                            while (rs.MoveNext()) yield return rs.Current;
                            if (f >= ks && !double.IsNaN(sseg[0])) sliceMs.Add(sseg[0]);
                        }
                        Sink.Info("t2.w.sliced.k", ks);
                        Sink.Info("t2.w.sliced.median_ms", Median(sliceMs));
                        Sink.AtMost("t2.w.sliced.max_ms", Max(sliceMs), WGpuBarMs);
                        string lag = string.Join(", ", rates.Select(r => r.ToString("0", CultureInfo.InvariantCulture) + "x " + Fs(ks * r / Fps, "0") + " s"));
                        foreach (double r in rates) Sink.Info("t2.w.sliced.lag_s_at_" + r.ToString("0", CultureInfo.InvariantCulture), ks * r / Fps);
                        table.Add("4b. W 256^2 sliced over k = " + ks + " frames: slice median " + Fs(Median(sliceMs), "0.000") + " ms, max " + Fs(Max(sliceMs), "0.000")
                                  + " ms over " + sliceMs.Count + " slices; state lag up to k frames of game time: " + lag);
                    }

                    // ================================================================ 5. parity of the tier kernel (grid 256) against its twin
                    if (g256 >= 0 && lastFrame != null)
                    {
                        WarpTierGpu gp = gpus[g256];
                        gp.BeforeDispatch = gp.AfterDispatch = null;
                        gp.Upload(lastFrame);
                        gp.Dispatch(0, gp.Texels);
                        var words = new uint[gp.I1.count];
                        gp.I1.GetData(words);
                        var bytes = new byte[words.Length * 4];
                        Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
                        float[] ll = WarpTierGrid.LatLonTable(WarpTierGrid.DefaultN);
                        var rng = new System.Random(21);
                        var texels = new int[nParity];
                        for (int i = 0; i < nParity; i++) texels[i] = rng.Next(gp.Texels);
                        // the tier's own catalogue at the frame's UT (closure interpolated between the lattice snapshots), built on this thread
                        double catMs;
                        SkeletonSnapshot snap = new WarpTierBuilder(sk).Snapshot(lastFrame.Ut, out catMs);
                        var refQ = new I1Record[nParity];
                        Parallel.For(0, nParity, () => new SkeletonSample(), (i, st, sc) =>
                        {
                            int tx = texels[i];
                            var rec = new I1Record();
                            // P22 round 2: the frame's alive cells, as uploaded (WarpTierGpu.Upload; none if the pack did not fit)
                            WarpTierTexel.Diagnose(sk, snap, ll[2 * tx], ll[2 * tx + 1], sc, rec, lv, null,
                                lastFrame.CellPack.Fits && lastFrame.CellPack.GridN == gp.GridN ? lastFrame.CellPack : null);
                            var tmp = new byte[I1Layout.StrideBytes];
                            I1Layout.Pack(rec, tmp, 0);
                            refQ[i] = I1Layout.Unpack(tmp, 0);
                            return sc;
                        }, sc => { });
                        var q = new List<double>[12];
                        for (int k = 0; k < q.Length; k++) q[k] = new List<double>();
                        for (int i = 0; i < nParity; i++)
                        {
                            I1Record gr = I1Layout.Unpack(bytes, texels[i] * I1Layout.StrideBytes), c = refQ[i];
                            for (int k = 0; k < 10; k++) q[k].Add(Math.Abs(gr.Amount[k] - c.Amount[k]));
                            q[10].Add(Math.Abs(gr["total_cover"] - c["total_cover"]));
                            q[11].Add(Math.Max(Math.Abs(gr["rh_low"] - c["rh_low"]), Math.Max(Math.Abs(gr["rh_mid"] - c["rh_mid"]), Math.Abs(gr["rh_high"] - c["rh_high"]))));
                        }
                        for (int k = 0; k < q.Length; k++)
                        {
                            string nm = k < 10 ? Names[k] : (k == 10 ? "total_cover" : "rh");
                            double share = q[k].Count(x => x > 0.01) / (double)q[k].Count;
                            Sink.Info("t2.wparity." + nm + ".share_above_0_01", share);
                            Sink.Info("t2.wparity." + nm + ".max", q[k].Max());
                            table.Add("5. W parity " + nm.PadRight(12) + " n " + q[k].Count + ": > 0.01 " + Fs(100.0 * share, "0.000") + " %, mean " + Fs(q[k].Average(), "0.000000")
                                      + ", max " + Fs(q[k].Max(), "0.0000"));
                        }
                        double mc = Enumerable.Range(0, nParity).Average(i => (double)I1Layout.Unpack(bytes, texels[i] * I1Layout.StrideBytes)["total_cover"]);
                        Sink.Info("t2.w.mean_total_cover", mc);
                        table.Add("5. W tier mean total cover at the parity texels (UT " + Fs(lastFrame.Ut, "0") + "): " + Fs(mc, "0.000") + " (information; the emulator calibration is T4's)");
                    }
                }
                finally
                {
                    foreach (WarpTierGpu gp in gpus) gp.Dispose();
                }
            }
            yield return null;

            // ================================================================ 4c. THE STRIDED W STATES (D-P21-4) on the game path (WarpTierHost)
            // per rate: the host at the player's frames capped to 48 fps (the game's pace; the worker gets the real time a game frame has),
            // WeatherUt advancing rate / 48 per frame, -t2HostFrames frames. Rows: the worker's load per frame (<= 1.3 ms, the W share), the
            // stride the rule chose (exponent, seconds), whether it met the share, states completed, the reader's lag (TryBracket: UT beyond
            // the newest complete state) max and the frames without a bracket after the first, the GPU slices (timed in a separate short
            // pass: one slice per frame with timestamps).
            {
                int hostFrames = Math.Max(96, ArgI("-t2HostFrames", 480));
                int fpsBefore = Application.targetFrameRate;
                Application.targetFrameRate = (int)Fps;
                // the tier reads the generator host's body tables (D-P21-6 (2): one upload per body)
                using (var gen = new GeneratorI1Host(rdfCs, regCs, body, lv))
                using (var host = new WarpTierHost(regCs, body, lv, WarpTierGrid.DefaultN, WarpTierHost.DefaultSlices, gen))
                {
                    Sink.Info("t2.wh.vram_mb", host.Gpu.VramMb);
                    Sink.Info("t2.wh.slices", host.Slices);
                    foreach (double rate in rates)
                    {
                        host.Reset();
                        double ut = ut0 + 1.0;
                        var t = new TimeRecord { WeatherUt = ut, RateClass = RateClass.W, PrefetchClass = RateClass.W, FilteredRate = rate, Speed = double.NaN };
                        double busy0 = host.WorkerBusyMs;
                        int states0 = host.Frames, noBracket = 0, firstBracket = -1;
                        double lagMax = 0.0;
                        var lags = new List<double>();
                        for (int f = 0; f < hostFrames; f++)
                        {
                            t.WeatherUt = ut;
                            host.Frame(t);
                            int a, b;
                            double alpha, lag;
                            if (host.TryBracket(ut, out a, out b, out alpha, out lag))
                            {
                                if (firstBracket < 0) firstBracket = f;
                                lagMax = Math.Max(lagMax, lag);
                                lags.Add(lag);
                            }
                            else if (firstBracket >= 0) noBracket++;
                            yield return null;
                            ut += rate / Fps;
                        }
                        double load = (host.WorkerBusyMs - busy0) / hostFrames;
                        string p = "t2.wh." + rate.ToString("0", CultureInfo.InvariantCulture);
                        Sink.AtMost(p + ".cpu.load_per_frame_ms", load, WCpuBarMs);
                        Sink.Info(p + ".stride_exp", host.Plan.StrideExp);
                        Sink.Info(p + ".stride_s", host.Plan.StrideS);
                        Sink.Info(p + ".within_share", host.WithinShare ? 1 : 0);
                        Sink.Info(p + ".states", host.Frames - states0);
                        Sink.Info(p + ".state_cpu_ms", host.LastCpuMs);
                        Sink.Info(p + ".first_bracket_frame", firstBracket);
                        Sink.Info(p + ".frames_without_bracket", noBracket);
                        Sink.Info(p + ".lag_max_s", lagMax);
                        Sink.Info(p + ".lag_median_s", Median(lags));
                        Sink.Info(p + ".cell_overflow", host.CellOverflow);
                        table.Add("4c. W strided states at " + rate.ToString("0", CultureInfo.InvariantCulture) + "x: worker load per frame " + Fs(load, "0.00") + " ms; stride 2^"
                                  + host.Plan.StrideExp + " x 600 s = " + Fs(host.Plan.StrideS, "0") + " s (W share " + (host.WithinShare ? "met" : "NOT met, keep-pace stride") + "); "
                                  + (host.Frames - states0) + " states (last CPU " + Fs(host.LastCpuMs, "0.0") + " ms); first bracket at frame " + firstBracket
                                  + ", frames without bracket after it " + noBracket + "; lag median " + Fs(Median(lags), "0") + " s, max " + Fs(lagMax, "0")
                                  + " s game time; cell overflow " + host.CellOverflow);
                    }
                    // the GPU slices, timed: one state's slices with timestamps
                    if (timer)
                    {
                        host.Gpu.BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart);
                        host.Gpu.AfterDispatch = cb => WeatherGpuTimer.Mark(cb, MarkEnd);
                        var sl = new List<double>();
                        var sseg = new double[1];
                        var send = new[] { MarkEnd };
                        var t = new TimeRecord { WeatherUt = ut0 + 1.0, RateClass = RateClass.W, PrefetchClass = RateClass.W, FilteredRate = 1000.0, Speed = double.NaN };
                        host.Reset();
                        int before = host.Gpu.Dispatches;
                        for (int f = 0; f < 400 && sl.Count < 3 * host.Slices; f++)
                        {
                            host.Frame(t);
                            if (host.Gpu.Dispatches > before)
                            {
                                before = host.Gpu.Dispatches;
                                IEnumerator rs = ReadSegments(send, sseg);
                                while (rs.MoveNext()) yield return rs.Current;
                                if (!double.IsNaN(sseg[0])) sl.Add(sseg[0]);
                            }
                            else yield return null;
                        }
                        host.Gpu.BeforeDispatch = host.Gpu.AfterDispatch = null;
                        Sink.Info("t2.wh.gpu.slice_median_ms", Median(sl));
                        Sink.Info("t2.wh.gpu.slice_max_ms", Max(sl));
                        table.Add("4c. W state GPU slices (" + host.Slices + " per state, 256^2): median " + Fs(Median(sl), "0.000") + " ms, max " + Fs(Max(sl), "0.000") + " ms over "
                                  + sl.Count + " slices (the W GPU bar stays open until K5, D-P21-2)");
                    }
                }
                Application.targetFrameRate = fpsBefore;
            }
            yield return null;

            // ================================================================ 6. map mode node build under W
            using (var mg = new AdvectMapGpu(mapCs, body))
            {
                Sink.Info("t2.vram.map_mb", mg.VramMb);
                mg.BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart);
                mg.AfterDispatch = cb => WeatherGpuTimer.Mark(cb, MarkEnd);
                var steer = new ClimatologicalSteering(body);
                var seg = new double[1];
                var ends = new[] { MarkEnd };
                foreach (double rate in new[] { 1000.0, 100000.0 })
                {
                    int m = AdvectGroups.Stretch(AdvectGroups.CuPhaseSeconds, RateClass.W, rate);
                    AdvectPhase ph = AdvectPhase.At(AdvectGroup.Cu, 0, ut0 + 1.0, m, true);
                    // D-P21-1 item 5: the build sliced over the frames of the half phase (AdvectMapGpu.SlicesFor), one slice per frame
                    int nSl = AdvectMapGpu.SlicesFor(ph, rate / Fps);
                    var ms = new List<double>();
                    var slMs = new List<double>();
                    for (int k = 0; k < 4; k++)
                    {
                        double sum = 0.0;
                        bool all = true;
                        for (int sl = 0; sl < nSl; sl++)
                        {
                            mg.BuildSlice(ph, sl, nSl);
                            if (timer)
                            {
                                IEnumerator rs = ReadSegments(ends, seg);
                                while (rs.MoveNext()) yield return rs.Current;
                                if (double.IsNaN(seg[0])) all = false;
                                else if (k > 0)
                                {
                                    slMs.Add(seg[0]);
                                    sum += seg[0];
                                }
                            }
                            else yield return null;
                        }
                        if (k > 0 && all) ms.Add(sum);
                    }
                    Sink.Info("t2.map.s" + m + ".slices", nSl);
                    Sink.Info("t2.map.s" + m + ".slice_median_ms", Median(slMs));
                    Sink.AtMost("t2.map.s" + m + ".slice_max_ms", Max(slMs), AnyFrameBarMs);
                    table.Add("6. map build sliced over " + nSl + " frames: slice median " + Fs(Median(slMs), "0.000") + " ms, max " + Fs(Max(slMs), "0.000") + " ms");
                    // node parity against AdvectMap (CPU double, the same wind and substeps)
                    var nodes = new Vector4[mg.Nodes * AdvectMap.Snapshots];
                    mg.NodeBuffer.GetData(nodes);
                    var cpuMap = new AdvectMap(steer, body.RadiusM, ph, mg.Cells);
                    var rng = new System.Random(16);
                    double dMax = 0.0;
                    for (int s = 0; s < 64; s++)
                    {
                        int f = rng.Next(6), i = rng.Next(mg.Cells + 1), j = rng.Next(mg.Cells + 1);
                        Vec3d c = cpuMap.NodeSnapshot(f, i, j, AdvectMap.Snapshots - 1);
                        Vector4 gq = nodes[mg.NodeIndex(f, i, j) * AdvectMap.Snapshots + AdvectMap.Snapshots - 1];
                        dMax = Math.Max(dMax, Sphere.Distance(c, new Vec3d(gq.x, gq.y, gq.z).Normalized(), body.RadiusM));
                    }
                    // a new phase every T_eff / 2 (two phases staggered by half a phase): the per-frame share at this rate
                    double framesPerBuild = 0.5 * ph.Length / (rate / Fps);
                    string p = "t2.map.s" + m;
                    Sink.Info(p + ".steps", mg.SegmentSteps * (AdvectMap.Snapshots - 1));
                    Sink.Info(p + ".gpu_ms", Median(ms));
                    Sink.Info(p + ".gpu_max_ms", Max(ms));
                    Sink.Info(p + ".per_frame_ms", Median(ms) / framesPerBuild);
                    Sink.Info(p + ".parity_max_m", dMax);
                    table.Add("6. map node build at " + rate.ToString("0", CultureInfo.InvariantCulture) + "x (stretch " + m + ", T_eff " + Fs(ph.Length, "0") + " s, "
                              + mg.SegmentSteps * (AdvectMap.Snapshots - 1) + " RK2 steps, " + mg.Nodes + " nodes): GPU median " + Fs(Median(ms), "0.000") + " ms, max "
                              + Fs(Max(ms), "0.000") + " ms; one build per " + Fs(framesPerBuild, "0.0") + " frames -> " + Fs(Median(ms) / framesPerBuild, "0.0000")
                              + " ms per frame per group and body; node parity max " + Fs(dMax, "0.0") + " m");
                }
            }

            // ================================================================ 7. the class table from rows 3
            if (!double.IsNaN(keyGpu) && !double.IsNaN(rasterMs))
            {
                table.Add("7. class table (P10-v4 2.2 formula on the measured C = " + Fs(keyGpu, "0.000") + " ms, raster " + Fs(rasterMs, "0.000") + " ms):");
                for (int n = 0; n < 4; n++)
                {
                    double cn = keyGpu + ((1 << n) - 1) * rasterMs;
                    double dk = WeatherLattice.Reference.KeyframeSeconds * (1 << n);
                    double keep = dk * GpuMsPerRealSecond / cn;
                    Sink.Info("t2.class.r" + n + ".c_ms", cn);
                    Sink.Info("t2.class.r" + n + ".keep_pace", keep);
                    Sink.Info("t2.class.r" + n + ".margin_rate", keep / Margin);
                    table.Add("   R" + n + ": dk " + Fs(dk, "0") + " s, C_n " + Fs(cn, "0.000") + " ms, keep-pace " + Fs(keep, "0") + "x, margin rate " + Fs(keep / Margin, "0") + "x, GPU per frame at the margin rate "
                              + Fs(cn * keep / Margin / (dk * Fps), "0.0000") + " ms");
                }
            }

            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "p21-t2.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            foreach (string line in table) Debug.Log("WEATHERPLAYER p21: " + line);
            Sink.Flag("t2.completed", true);
        }
    }
}
