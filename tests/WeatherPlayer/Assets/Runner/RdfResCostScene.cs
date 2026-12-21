using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
    // D-GF-9 STEP 1, THE GENERATOR'S GPU UPPER BOUND PER RESOLUTION: the production generator (GeneratorI1Host: RDF rasters, init, trace,
    // upsample, regime pass) ALONE, no rendering, at the resolution this player was BUILT with (RdfGrid.RasterN / NodeN, L0Cube.N and the
    // shaders' RDF_GridRasterN / RDF_GridNodeN / RDF_CUBE_N are compile-time; a variant is a rebuild). Rows "rc.*", table rdf-res-cost.txt:
    // 1. layout: raster / node / L0 face sizes, trajectories, L0 texels, ring, slices, the I1 keyframe bytes (= the CPU readback), VRAM.
    // 2. cold start (CallsPerFrame host frames per player frame, untimed; -rcCalls): wall s to the bracket.
    // 3. -rcKeys steady R0 keyframes (one dispatch per frame, each timed by the proxy's GPU timestamps, as p21-t2 section 3): per kind sums
    //    and dispatch counts, the median keyframe total, the per-raster ms, the dispatch max per kind.
    // 4. the trace's iterations per trajectory after the last keyframe (the trajectory state's iter, a1.w): mean, p50, p99, max.
    // Terrain: the home raster from -terrainDir when its N matches L0Cube.N, else (or with -rcSynthetic 1) a synthetic height field of the
    // same N (smooth continents, ~40 % land) so every variant reads tables of its own size.
    // The trace's iteration budget is scaled by trajectories / the 1x trajectories (-rcBudgetScale overrides; 0 = auto) so a round does the
    // same iterations per trajectory as at 1x (the total work, not the split, is the question).
    // -mode scene -scene rdf-res-cost [-terrainDir <folder>] [-rcSynthetic 0|1] [-rcKeys n] [-rcCalls n] [-rcBudgetScale x] [-rcUt u]
    [WeatherScene("rdf-res-cost")]
    public sealed class RdfResCostScene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private const int MarkStart = 121, MarkEnd = 122;
        // the 1x trajectories (NodeN 85): 3 levels x 6 faces x 87^2
        private const int BaseTrajectories = 3 * 6 * 87 * 87;

        private readonly float[] segments = new float[64];

        private static string Fs(double v, string f = "0.000") { return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture); }

        private static int ArgI(string name, int dflt)
        {
            int v;
            string s = WeatherPass.Argument(name);
            return s != null && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static double ArgD(string name, double dflt)
        {
            double v;
            string s = WeatherPass.Argument(name);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static double Median(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            var a = v.OrderBy(x => x).ToArray();
            return a[a.Length / 2];
        }

        private IEnumerator ReadSegment(double[] into)
        {
            into[0] = double.NaN;
            // up to 12 frames (40 lost as many; a lost dispatch counts with its kind's mean, as p21-t2)
            for (int f = 0; f < 12; f++)
            {
                yield return null;
                float tot;
                int num;
                if (!WeatherGpuTimer.Read(segments, out tot, out num)) continue;
                float sg = segments[MarkEnd - WeatherGpuTimer.SlabStart];
                if (sg >= 0f)
                {
                    into[0] = sg;
                    yield break;
                }
            }
        }

        // smooth continents on the L0 cube of this build (m above sea level)
        private static TerrainRaster Synthetic(ScaleSheet sheet)
        {
            var h = new float[L0Cube.Count];
            for (int i = 0; i < h.Length; i++)
            {
                double la, lo;
                L0Cube.LatLon(i, out la, out lo);
                la *= Math.PI / 180.0;
                lo *= Math.PI / 180.0;
                double v = Math.Sin(2.0 * la + 0.4) * Math.Cos(3.0 * lo) + 0.45 * Math.Sin(5.0 * lo + 2.0 * la) + 0.25 * Math.Cos(7.0 * la - 4.0 * lo) - 0.25;
                h[i] = (float)(v > 0.0 ? 2500.0 * v : 3000.0 * v);
            }
            var r = new TerrainRaster("Kerbin", true, h);
            r.Derive(sheet);
            return r;
        }

        // the home raster file (TerrainRasterCache's format) at its own face size n0, nearest-resampled to this build's L0Cube.N: a texel
        // (face, row, col) at N lies inside the texel (face, row n0 / N, col n0 / N) at n0 (both equal-angle lattices on the same faces).
        // null when there is no file or it is not at a size that divides N.
        private static TerrainRaster Resampled(ScaleSheet sheet)
        {
            // HomeFile peeks with this build's N and finds nothing at another N: the home file by name
            string dir = WeatherPass.Argument("-terrainDir");
            string path = dir != null ? Path.Combine(dir, "terrain-Kerbin.bin") : null;
            if (path == null || !File.Exists(path)) return null;
            using (var r = new BinaryReader(new MemoryStream(File.ReadAllBytes(path)), System.Text.Encoding.UTF8))
            {
                r.ReadUInt32();
                r.ReadInt32();
                r.ReadUInt64();
                string name = r.ReadString();
                int flags = r.ReadByte();
                r.ReadInt32();
                int n0 = r.ReadInt32();
                if (n0 <= 0 || L0Cube.N % n0 != 0) return null;
                for (int i = 0; i < TerrainFingerprint.Count; i++) r.ReadDouble();
                var src = new float[6 * n0 * n0];
                for (int i = 0; i < src.Length; i++) src[i] = r.ReadSingle();
                var h = new float[L0Cube.Count];
                int n = L0Cube.N, k = n / n0;
                for (int i = 0; i < h.Length; i++)
                {
                    int face, row, col;
                    L0Cube.Split(i, out face, out row, out col);
                    h[i] = src[(face * n0 + row / k) * n0 + col / k];
                }
                var t = new TerrainRaster(name, (flags & 1) != 0, h);
                t.Derive(sheet);
                return t;
            }
        }

        public override IEnumerator Run()
        {
            ComputeShader rdfCs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            ComputeShader regCs = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
            Sink.Flag("rc.compute_loaded", rdfCs != null && regCs != null);
            if (rdfCs == null || regCs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            bool forceSynthetic = ArgI("-rcSynthetic", 0) != 0;
            TerrainRaster raster = forceSynthetic ? null : P20SceneCommon.Raster(sheet);
            bool resampled = false;
            if (raster == null && !forceSynthetic)
            {
                raster = Resampled(sheet);
                resampled = raster != null;
            }
            bool synthetic = raster == null;
            if (synthetic) raster = Synthetic(sheet);
            Sink.Info("rc.synthetic_terrain", synthetic ? 1 : 0);
            Sink.Info("rc.resampled_terrain", resampled ? 1 : 0);
            Sink.Info("rc.land_share", raster.LandShare);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            double u0 = ArgD("-rcUt", 12445200.0);
            // G6: Kerbin's keyframe lattice (the reference lattice, 600 s)
            double lat0 = WeatherLattice.Reference.KeyframeSeconds;
            double ut0 = Math.Floor(u0 / lat0) * lat0;
            int keys = Math.Max(2, ArgI("-rcKeys", 4));
            int calls = Math.Max(1, ArgI("-rcCalls", 32));
            double budgetScale = ArgD("-rcBudgetScale", 0.0);
            // GPF-1 item 1: the production budget by default (the split per dispatch is now the question too); -rcBudgetScale 0 scales as
            // the D-GF-9 variants did
            if (budgetScale == 0.0 && WeatherPass.Argument("-rcBudgetScale") != null) budgetScale = Math.Max(1.0, RdfGrid.Trajectories / (double)BaseTrajectories);
            if (!(budgetScale > 0.0)) budgetScale = 1.0;
            var table = new List<string>();
            bool timer = WeatherGpuTimer.Start();
            Sink.Info("rc.gpu_timer_available", timer ? 1 : 0);
            string res = "raster " + RdfGrid.RasterN + ", nodes " + RdfGrid.NodeN + ", L0 " + L0Cube.N;
            table.Add("rdf-res-cost on " + SystemInfo.graphicsDeviceName + ", " + res + ", key UT " + Fs(ut0, "0") + (synthetic ? ", synthetic terrain" : resampled ? ", home raster resampled to N" : ", home raster"));

            // ---- 1. layout
            double kmPer = 0.5 * Math.PI * KerbinRadius / 1000.0;
            Sink.Info("rc.raster_n", RdfGrid.RasterN);
            Sink.Info("rc.node_n", RdfGrid.NodeN);
            Sink.Info("rc.l0_n", L0Cube.N);
            Sink.Info("rc.raster_km", kmPer / RdfGrid.RasterN);
            Sink.Info("rc.node_km", kmPer / RdfGrid.NodeN);
            Sink.Info("rc.l0_km", kmPer / L0Cube.N);
            Sink.Info("rc.trajectories", RdfGrid.Trajectories);
            Sink.Info("rc.l0_texels", L0Cube.Count);
            Sink.Info("rc.i1_keyframe_mb", I1Layout.KeyframeBytes() / 1048576.0);
            Sink.Info("rc.budget_scale", budgetScale);

            // the game's generator: packed state only, no 120 B records (D-GF-33)
            using (var host = new GeneratorI1Host(rdfCs, regCs, body, lv, false))
            {
                host.Rdf.Sequencer.IterationBudget = (int)Math.Min(int.MaxValue, RdfGridSequencer.DefaultIterationBudget * budgetScale);
                Sink.Info("rc.iteration_budget", host.Rdf.Sequencer.IterationBudget);
                Sink.Info("rc.ring_rasters", host.Rdf.Sequencer.Ring.Size);
                Sink.Info("rc.rasters_per_keyframe", host.Rdf.Sequencer.RastersPerKeyframe);
                // D-GF-97: the dispatches per raster on the players' path (no pot: each step at the dispatch bar by the cost model) and the
                // model's mean ms per raster at that count
                Sink.Info("rc.raster_dispatches", RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity));
                Sink.Info("rc.raster_model_ms", RdfGridSequencer.RasterMs(RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity)));
                Sink.Info("rc.regime_slices", host.Regime.Sequence.Slices);
                Sink.Info("rc.schedule_steps", host.Rdf.Schedule.Steps);
                Sink.Info("rc.vram.rdf_mb", host.Rdf.VramMb);
                Sink.Info("rc.vram.regime_mb", host.Regime.VramMb);
                Sink.Info("rc.vram.total_mb", host.VramMb);
                table.Add("1. " + res + " (" + Fs(kmPer / RdfGrid.RasterN, "0.00") + " / " + Fs(kmPer / RdfGrid.NodeN, "0.00") + " / " + Fs(kmPer / L0Cube.N, "0.00") + " km): "
                          + RdfGrid.Trajectories + " trajectories, " + L0Cube.Count + " L0 texels, I1 keyframe " + Fs(I1Layout.KeyframeBytes() / 1048576.0, "0.0") + " MB, VRAM rdf "
                          + Fs(host.Rdf.VramMb, "0.0") + " MB + regime " + Fs(host.Regime.VramMb, "0.0") + " MB; ring " + host.Rdf.Sequencer.Ring.Size + ", rasters per keyframe "
                          + host.Rdf.Sequencer.RastersPerKeyframe + ", steps " + host.Rdf.Schedule.Steps + ", iteration budget " + host.Rdf.Sequencer.IterationBudget);

                // ---- 2. cold start
                var t = new TimeRecord { WeatherUt = ut0 + 1.0, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                // D-GF-98: the cold start is a body's first load (the cold raster steps); the steady keyframes run in flight
                host.FirstLoad = true;
                double traceMedian = double.NaN, regimeMedian = double.NaN;
                var cw = Stopwatch.StartNew();
                bool ready = false;
                int a, b, frames = 0;
                double alpha;
                while (!ready && cw.Elapsed.TotalSeconds < 600.0)
                {
                    for (int c = 0; c < calls && !ready; c++)
                    {
                        host.Frame(t);
                        ready = host.TryBracket(t.WeatherUt, out a, out b, out alpha);
                    }
                    if (ready) break;
                    frames++;
                    yield return null;
                }
                if (ready)
                {
                    host.TryBracket(t.WeatherUt, out a, out b, out alpha);
                    // the GPU idle sync on the keyframe's output: the packed state (the game's generator keeps no 120 B records)
                    var one = new uint[4];
                    host.Regime.Packed(b).GetData(one, 0, 0, 4);
                }
                Sink.Flag("rc.cold.bracket_ready", ready);
                Sink.Info("rc.cold.wall_s", cw.Elapsed.TotalSeconds);
                Sink.Info("rc.cold.frames", frames);
                Sink.Info("rc.cold.key_cell_overflows", host.KeyCellOverflows);
                Sink.Info("rc.cold.key_pack_overflows", host.KeyPackOverflows);
                table.Add("2. cold start: " + Fs(cw.Elapsed.TotalSeconds, "0.00") + " s wall, " + frames + " frames (" + calls + " host frames each), ready " + ready);

                // ---- 3. steady keyframes
                string[] kinds = { "raster", "init", "trace", "upsample", "regime" };
                host.FirstLoad = false;
                if (ready && timer)
                {
                    host.Rdf.BeforeDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkStart);
                    host.Rdf.AfterDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkEnd);
                    host.Regime.BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart);
                    host.Regime.AfterDispatch = cb => WeatherGpuTimer.Mark(cb, MarkEnd);
                    var perKey = new List<double[]>();
                    var perKeyCounts = new List<int[]>();
                    var rasterCounts = new List<int>();
                    var kindMax = new double[kinds.Length];
                    int lost = 0;
                    var seg = new double[1];
                    for (int k = 0; k <= keys; k++)
                    {
                        t.WeatherUt = ut0 + 1.0 + k * lat0;
                        int before = host.KeyframesReady;
                        var sums = new double[kinds.Length];
                        var counts = new int[kinds.Length];
                        var timed = new int[kinds.Length];
                        var rasters = new HashSet<long>();
                        var kw = Stopwatch.StartNew();
                        int idle = 0, idleMax = k == 0 ? 60 : 3000;
                        while (host.KeyframesReady == before && kw.Elapsed.TotalMinutes < 8.0 && idle < idleMax)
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
                            IEnumerator rs = ReadSegment(seg);
                            while (rs.MoveNext()) yield return rs.Current;
                            counts[kind]++;
                            if (double.IsNaN(seg[0]))
                            {
                                lost++;
                                continue;
                            }
                            timed[kind]++;
                            sums[kind] += seg[0];
                            kindMax[kind] = Math.Max(kindMax[kind], seg[0]);
                        }
                        if (k == 0) continue;
                        for (int i = 0; i < kinds.Length; i++) if (timed[i] > 0) sums[i] *= counts[i] / (double)timed[i];
                        Sink.Flag("rc.key" + k + ".built", host.KeyframesReady > before);
                        perKey.Add(sums);
                        perKeyCounts.Add(counts);
                        rasterCounts.Add(rasters.Count);
                        table.Add("3. steady keyframe " + k + ": " + string.Join(", ", kinds.Select((nm, i) => nm + " " + Fs(sums[i], "0.000") + " (" + counts[i] + ")"))
                                  + " ms (dispatches); rasters " + rasters.Count + "; total " + Fs(sums.Sum(), "0.000") + " ms in " + counts.Sum() + " dispatches");
                    }
                    host.Rdf.BeforeDispatch = host.Rdf.AfterDispatch = null;
                    host.Regime.BeforeDispatch = host.Regime.AfterDispatch = null;
                    var totals = perKey.Select(s => s.Sum()).ToList();
                    double keyGpu = Median(totals);
                    var perRaster = perKey.Select((s, i) => rasterCounts[i] > 0 ? s[0] / rasterCounts[i] : double.NaN).Where(x => !double.IsNaN(x)).ToList();
                    double rasterMs = Median(perRaster);
                    Sink.Info("rc.key.gpu_ms", keyGpu);
                    Sink.Info("rc.key.gpu_max_ms", totals.Count > 0 ? totals.Max() : double.NaN);
                    Sink.Info("rc.key.raster_ms", rasterMs);
                    Sink.Info("rc.key.dispatches", Median(perKeyCounts.Select(c => (double)c.Sum()).ToList()));
                    for (int i = 0; i < kinds.Length; i++)
                    {
                        int ii = i;
                        Sink.Info("rc.key." + kinds[i] + "_median_ms", Median(perKey.Select(s => s[ii]).ToList()));
                        Sink.Info("rc.key." + kinds[i] + "_dispatches", Median(perKeyCounts.Select(c => (double)c[ii]).ToList()));
                        Sink.Info("rc.key." + kinds[i] + "_dispatch_max_ms", kindMax[i]);
                    }
                    Sink.Info("rc.key.lost_timestamps", lost);
                    traceMedian = Median(perKey.Select(s => s[2]).ToList());
                    regimeMedian = Median(perKey.Select(s => s[4]).ToList());
                    table.Add("3. steady keyframe GPU median " + Fs(keyGpu, "0.000") + " ms, per raster " + Fs(rasterMs, "0.000") + " ms; dispatch max per kind "
                              + string.Join(", ", kinds.Select((nm, i) => nm + " " + Fs(kindMax[i], "0.000"))) + " ms; lost " + lost);
                    for (int n = 0; n < 4; n++)
                    {
                        double cn = keyGpu + ((1 << n) - 1) * rasterMs;
                        double keep = lat0 * (1 << n) * RateClasses.GpuMsPerRealSecond / cn;
                        Sink.Info("rc.class.r" + n + ".c_ms", cn);
                        Sink.Info("rc.class.r" + n + ".keep_pace", keep);
                        table.Add("   R" + n + ": C_n " + Fs(cn, "0.000") + " ms, keep-pace at 0.1 ms/frame " + Fs(keep, "0.0") + "x");
                    }
                }

                // ---- 4. iterations per trajectory (the state of the last keyframe's trace)
                {
                    int tr = RdfGrid.Trajectories;
                    const int chunk = 1 << 18;
                    var buf = new Vector4[chunk];
                    var iters = new List<double>(tr);
                    for (int first = 0; first < tr; first += chunk / RdfGridGpu.StateFloat4)
                    {
                        int n = Math.Min(chunk / RdfGridGpu.StateFloat4, tr - first);
                        host.Rdf.StateBuffer.GetData(buf, 0, first * RdfGridGpu.StateFloat4, n * RdfGridGpu.StateFloat4);
                        for (int i = 0; i < n; i++)
                            iters.Add(BitConverter.ToInt32(BitConverter.GetBytes(buf[i * RdfGridGpu.StateFloat4 + 1].w), 0));
                        yield return null;
                    }
                    iters.Sort();
                    double mean = iters.Average();
                    Sink.Info("rc.iter.mean", mean);
                    Sink.Info("rc.iter.p50", iters[iters.Count / 2]);
                    Sink.Info("rc.iter.p99", iters[(int)(iters.Count * 0.99)]);
                    Sink.Info("rc.iter.max", iters[iters.Count - 1]);
                    Sink.Info("rc.iter.total_m", mean * tr / 1e6);
                    table.Add("4. iterations per trajectory: mean " + Fs(mean, "0.0") + ", p50 " + iters[iters.Count / 2] + ", p99 " + iters[(int)(iters.Count * 0.99)] + ", max "
                              + iters[iters.Count - 1] + "; total " + Fs(mean * tr / 1e6, "0.00") + " M");
                }

                // ---- 5. D-GF-98 THE COLD PATH'S RASTERS: after a cut, the first load's cold catch-up again, its first ColdTimedRasters rasters
                // timed per dispatch (rc.cold.raster_ms the median per raster, rc.cold.raster_dispatches, rc.cold.raster_dispatch_max_ms), and
                // E1 = rasters per keyframe x rc.cold.raster_ms + 2 x (trace x 0.05 + regime) + 81 from this run's steady medians (rc.e1_ms)
                if (ready && timer)
                {
                    const int ColdTimedRasters = 12;
                    host.Reset();
                    host.FirstLoad = true;
                    t.WeatherUt = ut0 + 1.0;
                    t.Cut = CutReason.None;
                    host.Rdf.BeforeDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkStart);
                    host.Rdf.AfterDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkEnd);
                    var perRaster = new Dictionary<long, double>();
                    var order = new List<long>();
                    var stepsOf = new Dictionary<long, int>();
                    var timedOf = new Dictionary<long, int>();
                    int coldDispatches = 0, coldLost = 0;
                    double coldMax = 0.0;
                    var seg = new double[1];
                    var cwatch = Stopwatch.StartNew();
                    while (cwatch.Elapsed.TotalMinutes < 5.0)
                    {
                        host.Frame(t);
                        RdfGridStep st = host.Rdf.LastStep;
                        if (host.LastDispatch != 1 || st.Kind != RdfGridStepKind.Raster)
                        {
                            if (host.LastDispatch != 0) break;
                            yield return null;
                            continue;
                        }
                        if (!perRaster.ContainsKey(st.RasterIndex))
                        {
                            if (order.Count >= ColdTimedRasters) break;
                            perRaster[st.RasterIndex] = 0.0;
                            order.Add(st.RasterIndex);
                        }
                        IEnumerator rs = ReadSegment(seg);
                        while (rs.MoveNext()) yield return rs.Current;
                        coldDispatches++;
                        int c0;
                        stepsOf.TryGetValue(st.RasterIndex, out c0);
                        stepsOf[st.RasterIndex] = c0 + 1;
                        if (double.IsNaN(seg[0]))
                        {
                            coldLost++;
                            continue;
                        }
                        int t0;
                        timedOf.TryGetValue(st.RasterIndex, out t0);
                        timedOf[st.RasterIndex] = t0 + 1;
                        perRaster[st.RasterIndex] += seg[0];
                        coldMax = Math.Max(coldMax, seg[0]);
                    }
                    host.Rdf.BeforeDispatch = host.Rdf.AfterDispatch = null;
                    // the complete rasters only; a lost timestamp counts with its raster's mean step (as section 3)
                    var whole = order.Where(i => host.Rdf.Sequencer.Ring.Ready(i) && timedOf.ContainsKey(i))
                        .Select(i => perRaster[i] * stepsOf[i] / timedOf[i]).ToList();
                    double coldRaster = Median(whole);
                    int rpk = host.Rdf.Sequencer.RastersPerKeyframe;
                    double e1 = rpk * coldRaster + 2.0 * (traceMedian * 0.05 + regimeMedian) + 81.0;
                    Sink.Info("rc.cold.raster_dispatches", RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity, true, rpk));
                    Sink.Info("rc.cold.raster_ms", coldRaster);
                    Sink.Info("rc.cold.raster_dispatch_max_ms", coldMax);
                    Sink.Info("rc.cold.lost_timestamps", coldLost);
                    Sink.Info("rc.e1_ms", e1);
                    Sink.Info("rc.e1_model_ms", RdfGridSequencer.ColdCatchUpMs(rpk, RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity, true, rpk)));
                    table.Add("5. cold path: " + RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity, true, rpk) + " steps per raster, " + whole.Count
                              + " rasters timed (" + coldDispatches + " dispatches, lost " + coldLost + "): median " + Fs(coldRaster, "0.000") + " ms per raster, step max "
                              + Fs(coldMax, "0.000") + " ms; E1 " + Fs(e1, "0.0") + " ms (bar " + Fs(RdfGridSequencer.E1BarMs, "0.0") + ")");
                }
            }

            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "rdf-res-cost.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            foreach (string line in table) Debug.Log("WEATHERPLAYER rc: " + line);
            Sink.Flag("rc.completed", true);
        }
    }
}
