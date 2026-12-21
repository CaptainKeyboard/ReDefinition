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
    // THE GATES OF THE GRIDDED PRODUCTION RDF (D-RDF-3; RdfGridGpu, ReDefinitionAtmospheresRdfGrid.compute). Rows "rdfgrid.*":
    // 1. TIMING (first UT, unless -rgSkipTiming 1; the proxy's GPU timestamps, one dispatch per frame, each read before the next):
    //    every dispatch of the cold keyframe's trace (init, trace rounds, upsample) and of its first -rgTimedRasters rasters, then the
    //    STEADY keyframe at UT + 600 (one new raster + init + trace + upsample) in full: gpu.dispatch_max_ms (the max per frame, <= 0.5
    //    ms, P2-v4 8), per kind max / median, gpu.keyframe_steady_ms (the R0 keyframe total), gpu.raster_ms (one raster, all slices),
    //    gpu.trace_rounds; the class table rows gpu.keyframe_class<n>_ms = steady + (2^n - 1) x raster.
    // 2. THE SPLIT ON THE GPU (first UT): the keyframe traced again with an unsplit trace (one dispatch) and with at most 3 iterations
    //    per dispatch: split.<pattern>.nodes_differ (bitwise against the adaptive split; expected 0).
    // 3. PARITY in COUNT FORM per UT (-rgUts, default the P19 / P20 keys 12445200, 10231800, 12362400) at -rgTexels random grid-L0 texels
    //    (seed 20, as the removed p20-amount-parity had): the GPU keyframe against the CPU DOUBLE twin over the GPU's own rasters (read back): per
    //    quantity (RH per level, the ten genera, total cover; the RegimeTexel diagnosis of both) parity.<q>.share_above_0_01 (<= 0.001),
    //    .mean (<= 0.001), .max; node parity (RH at the nodes); upsample.max (GPU upsample vs its float twin over the GPU's nodes); raster
    //    parity (GPU halves vs RdfGridRaster.Build of three rasters); the TC split (texels within a TC's reach at the key, C4).
    // 4. PURITY: after the other UTs the first UT once more (its rasters rebuilt in another ring state): purity.nodes_differ (0).
    // 5. THE P20a AMOUNT TOTALS per genus and per 10-deg band (|lat|) of the GPU keyframe at the parity texels, and of the analytic
    //    double RDF (the test reference, -rgAnalytic 1) at the same texels: p20a.<grid|analytic>.<genus>, .total_cover, .band<b>.
    // 6. GATE G2 ON THE GAME PATH (P20b; D-RDF-4 condition 1, D-P20-2 (3)): -rgWorker 1 (default) builds every snapshot pack on the
    //    RdfSnapshotWorker over its own Skeleton (the worker is that skeleton's only user; the scene's parity reads its own instance) and
    //    prefetches each keyframe's packs before its rasters start, as the game host does: no main-thread pack build and no CPU gap before
    //    a raster's first slice. -rgWorker 0: the old main-thread build (runs 1-7 of D-RDF-4). -rgGpuLoadBlits n: a game-like GPU load (n
    //    full-screen blits) issued AFTER the End marker on every frame of the timed phases, so the GPU never idles between dispatches
    //    (the game renders every frame); its own time is row gpu.load_ms (between End and marker 121), it never enters a dispatch segment.
    //    Rows: rdfgrid.worker, worker.prefetch_s.<ut>, worker.built; gpu.lost.<kind> (timed dispatches whose frame was never read, per
    //    kind); gpu.cold.slow<i>.* for each slow cold dispatch (kind, ms, position, raster, upload); gpu.cold.first20.max_ms and
    //    gpu.cold.rest.max_ms (the first 20 timed cold dispatches against the rest, MERGE-DECISION-CHECK 6.2); gpu.frame_total.max_ms.
    // -mode scene -scene rdf-grid-gates [-terrainDir <folder>] [-rgUts a,b,c] [-rgTexels n] [-rgAnalytic 0|1] [-rgSkipTiming 0|1]
    //   [-rgTimedRasters n] [-rgStepsPerFrame n] [-rgIterationBudget n] [-rgMaxIterations n] [-rgWorker 0|1]
    //   [-rgGpuLoadBlits n]. Table rdf-grid-gates.txt.
    [WeatherScene("rdf-grid-gates")]
    public sealed class RdfGridGatesScene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private const int MarkStart = 119, MarkEnd = 120, MarkLoad = 121;
        private CommandBuffer loadCb;
        private RenderTexture loadA, loadB;
        private int loadBlits;

        // the game-like GPU load after the End marker (nothing when -rgGpuLoadBlits is 0)
        private void Load()
        {
            if (loadBlits <= 0) return;
            if (loadCb == null)
            {
                loadCb = new CommandBuffer { name = "rdf-grid-gates load" };
                loadA = new RenderTexture(1920, 1080, 0, RenderTextureFormat.ARGBHalf);
                loadB = new RenderTexture(1920, 1080, 0, RenderTextureFormat.ARGBHalf);
            }
            loadCb.Clear();
            for (int b = 0; b < loadBlits; b++) loadCb.Blit(b % 2 == 0 ? loadA : loadB, b % 2 == 0 ? loadB : loadA);
            WeatherGpuTimer.Mark(loadCb, MarkLoad);
            Graphics.ExecuteCommandBuffer(loadCb);
        }

        private void ReleaseLoad()
        {
            if (loadCb != null) loadCb.Release();
            if (loadA != null) loadA.Release();
            if (loadB != null) loadB.Release();
            loadCb = null;
            loadA = loadB = null;
        }
        private const double DispatchBarMs = 0.5, GuardMs = 500.0;
        private static readonly string[] Names = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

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

        private static uint Bits(float f) { return BitConverter.ToUInt32(BitConverter.GetBytes(f), 0); }

        private static RdfSliceWork Work(double ut, int buffer) { return new RdfSliceWork { Any = true, Buffer = buffer, KeyUt = ut, Slice = 0, First = 0, Count = 1 }; }

        // D-GF-97 purity diagnosis: an FNV-1a hash per raster of the keyframe's window (its ring slot) and per TC slot, read back from the GPU
        private static ulong[] WindowHashes(RdfGridGpu host, RdfGridSequencer seq, double ut)
        {
            int perRaster = 3 * RdfGrid.RasterTexels;
            var buf = new ulong[perRaster];
            var tcBuf = new Vector4[RdfGridRaster.TcFloat4];
            var h = new ulong[2 * seq.RastersPerKeyframe];
            long key = WeatherLattice.Reference.KeyIndex(ut);
            for (int k = 0; k < seq.RastersPerKeyframe; k++)
            {
                int slot = seq.Ring.SlotOf(key - k);
                host.RasterBuffer.GetData(buf, 0, slot * perRaster, perRaster);
                ulong a = 14695981039346656037UL;
                for (int e = 0; e < perRaster; e++) a = (a ^ buf[e]) * 1099511628211UL;
                host.TcBuffer.GetData(tcBuf, 0, slot * RdfGridRaster.TcFloat4, RdfGridRaster.TcFloat4);
                ulong b = 14695981039346656037UL;
                foreach (Vector4 v in tcBuf)
                    for (int c = 0; c < 4; c++) b = (b ^ (ulong)(uint)BitConverter.ToInt32(BitConverter.GetBytes(v[c]), 0)) * 1099511628211UL;
                h[2 * k] = a;
                h[2 * k + 1] = b;
            }
            return h;
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        public override IEnumerator Run()
        {
            ComputeShader cs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            Sink.Flag("rdfgrid.compute_loaded", cs != null);
            if (cs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("rdfgrid.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            var sk = new Skeleton(body);
            double lv = CoverUnion.DecorrelationLengthM(sheet);
            var uts = new List<double>();
            foreach (string s in (WeatherPass.Argument("-rgUts") ?? "12445200,10231800,12362400").Split(','))
            {
                double u;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out u)) uts.Add(Math.Floor(u / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds);
            }
            int n = Math.Max(64, Arg("-rgTexels", 4096));
            bool analytic = Arg("-rgAnalytic", 1) != 0, skipTiming = Arg("-rgSkipTiming", 0) != 0;
            int timedRasters = Math.Max(1, Arg("-rgTimedRasters", 2)), perFrame = Math.Max(1, Arg("-rgStepsPerFrame", 8));
            var rng = new System.Random(20);
            var texels = new int[n];
            for (int i = 0; i < n; i++) texels[i] = rng.Next(L0Cube.Count);
            int[] nodesOfTexels = RdfGrid.NodesFor(texels);
            var table = new List<string>();
            var segments = new float[64];
            bool timer = !skipTiming && WeatherGpuTimer.Start();
            Sink.Info("rdfgrid.gpu_timer_available", timer ? 1 : 0);
            bool useWorker = Arg("-rgWorker", 1) != 0;
            loadBlits = Math.Max(0, Arg("-rgGpuLoadBlits", 0));
            Sink.Info("rdfgrid.worker", useWorker ? 1 : 0);
            Sink.Info("rdfgrid.gpu.load_blits", loadBlits);
            // the game path: the worker owns its own Skeleton of the same body (Skeleton.At of that instance only on the worker thread)
            RdfSnapshotWorker worker = useWorker ? new RdfSnapshotWorker(new Skeleton(body)) : null;

            using (worker)
            using (var host = new RdfGridGpu(cs, body, sk, worker, Arg("-rgIterationBudget", RdfGridSequencer.DefaultIterationBudget),
                       Arg("-rgMaxIterations", RdfGridSequencer.DefaultMaxIterations)))
            {
                RdfGridSequencer seq = host.Sequencer;
                Sink.Info("rdfgrid.ring_rasters", seq.Ring.Size);
                Sink.Info("rdfgrid.rasters_per_keyframe", seq.RastersPerKeyframe);
                // D-GF-97: the raster's steps follow the cost model and the dispatch bar (no fixed slice count)
                Sink.Info("rdfgrid.raster_dispatches", RdfGridSequencer.RasterDispatchesWithin(double.PositiveInfinity));
                Sink.Info("rdfgrid.iteration_budget", seq.IterationBudget);
                Sink.Info("rdfgrid.max_iterations", seq.MaxIterations);
                Sink.Info("rdfgrid.trajectories", RdfGrid.Trajectories);
                Sink.Info("rdfgrid.vram_mb", host.VramMb);
                var kindMs = new Dictionary<RdfGridStepKind, List<double>>();
                foreach (RdfGridStepKind k in Enum.GetValues(typeof(RdfGridStepKind))) kindMs[k] = new List<double>();
                double dispatchMax = 0.0, frameTotalMax = 0.0, steadyMax = double.NaN;
                int missed = 0, timedSeq = 0, uploadTimed = 0, uploadSlow = 0, slowRows = 0;
                var lostByKind = new Dictionary<RdfGridStepKind, int>();
                foreach (RdfGridStepKind k in Enum.GetValues(typeof(RdfGridStepKind))) lostByKind[k] = 0;
                var coldSeq = new List<double>();
                var loadMs = new List<double>();
                bool guardTripped = false;
                double[] firstNodes = null;
                ulong[] firstHashes = null;
                var parityQ = new List<double>[14];
                for (int q = 0; q < 14; q++) parityQ[q] = new List<double>();
                var parityTc = new List<double>[14];
                var parityNoTc = new List<double>[14];
                for (int q = 0; q < 14; q++)
                {
                    parityTc[q] = new List<double>();
                    parityNoTc[q] = new List<double>();
                }
                var nodeD = new List<double>();
                double upMax = 0.0;
                var p20Grid = new List<double[]>();
                var p20Ana = new List<double[]>();
                var p20Lat = new List<double>();

                for (int ki = 0; ki < uts.Count; ki++)
                {
                    double ut = uts[ki];
                    string key = ut.ToString(CultureInfo.InvariantCulture);
                    RdfSliceWork w = Work(ut, 0);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    bool timing = ki == 0 && timer;
                    int rastersTimed = 0;
                    if (worker != null)
                    {
                        // the game host's cold start: every pack of the window asked for on the worker before the rasters start
                        var pf = System.Diagnostics.Stopwatch.StartNew();
                        host.Prefetch(ut, seq.RastersPerKeyframe);
                        worker.WaitIdle();
                        Sink.Info("rdfgrid.worker.prefetch_s." + key, pf.Elapsed.TotalSeconds);
                    }
                    seq.Begin(w.KeyUt, w.Buffer);
                    // D-GF-98: the first UT's keyframe is the first load's cold catch-up (its raster steps from E1 and the allowance); every
                    // later build (steady, split, the other UTs, purity) runs in flight - so purity also compares two step patterns
                    seq.ColdCatchUp = ki == 0;
                    // D-GF-97: the game-like load runs for 20 frames BEFORE the first timed dispatch, as p20b-i1-parity's background frames
                    // do (the prefetch above leaves the GPU idle ~2 s; the first timed raster step measured 4.39 ms on the clock ramp)
                    if (timing && loadBlits > 0)
                        for (int f = 0; f < 20; f++)
                        {
                            Load();
                            yield return null;
                        }
                    // ---- the keyframe (timed dispatches where asked; otherwise several steps per frame)
                    while (true)
                    {
                        // a peek (the same step Step will take; the packs are built on this thread, so no WaitPack)
                        RdfGridStep next = seq.Next(i => true);
                        if (next.Kind == RdfGridStepKind.Raster && next.UploadPack && timing) rastersTimed++;
                        bool timeThis = timing && (next.Kind != RdfGridStepKind.Raster || rastersTimed <= timedRasters);
                        bool done;
                        if (timeThis)
                        {
                            host.BeforeDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkStart);
                            host.AfterDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkEnd);
                            done = host.Step(w);
                            RdfGridStepKind kind = host.LastStep.Kind;
                            host.BeforeDispatch = host.AfterDispatch = null;
                            Load();
                            bool got = kind == RdfGridStepKind.None;
                            if (got) yield return null;
                            for (int f = 0; f < 12 && !got; f++)
                            {
                                yield return null;
                                float tot;
                                int num;
                                if (!WeatherGpuTimer.Read(segments, out tot, out num))
                                {
                                    Load();
                                    continue;
                                }
                                float sg = segments[MarkEnd - WeatherGpuTimer.SlabStart];
                                if (sg < 0f)
                                {
                                    Load();
                                    continue;
                                }
                                kindMs[kind].Add(sg);
                                dispatchMax = Math.Max(dispatchMax, sg);
                                frameTotalMax = Math.Max(frameTotalMax, tot);
                                float lg = segments[MarkLoad - WeatherGpuTimer.SlabStart];
                                if (lg >= 0f) loadMs.Add(lg);
                                got = true;
                                // diagnosis of the any-frame bar: every slow cold dispatch with what it was and how many frames the read took
                                timedSeq++;
                                coldSeq.Add(sg);
                                if (kind == RdfGridStepKind.Raster) { if (next.UploadPack) uploadTimed++; }
                                if (sg > DispatchBarMs)
                                {
                                    if (kind == RdfGridStepKind.Raster && next.UploadPack) uploadSlow++;
                                    table.Add("slow cold dispatch #" + timedSeq + ": " + kind + " " + Fs(sg, "0.000") + " ms, raster " + next.RasterIndex + " slot "
                                              + next.RingSlot + " first " + next.First + " count " + next.Count + " upload " + next.UploadPack + ", read after "
                                              + (f + 1) + " frames, frame dt " + Fs(Time.unscaledDeltaTime * 1000.0, "0.0") + " ms");
                                    if (slowRows < 32)
                                    {
                                        string sr = "rdfgrid.gpu.cold.slow" + slowRows + ".";
                                        Sink.Info(sr + "kind", (int)kind);
                                        Sink.Info(sr + "ms", sg);
                                        Sink.Info(sr + "position", timedSeq);
                                        Sink.Info(sr + "raster", next.RasterIndex);
                                        Sink.Info(sr + "upload", next.UploadPack ? 1 : 0);
                                        slowRows++;
                                    }
                                }
                            }
                            if (!got)
                            {
                                missed++;
                                lostByKind[kind]++;
                            }
                            if (dispatchMax > GuardMs)
                            {
                                guardTripped = true;
                                break;
                            }
                        }
                        else
                        {
                            done = false;
                            for (int s = 0; s < perFrame && !done; s++) done = host.Step(w);
                            yield return null;
                        }
                        if (done) break;
                        if (watch.Elapsed.TotalMinutes > 30.0) break;
                    }
                    Sink.Flag("rdfgrid.guard_ok." + key, !guardTripped);
                    if (guardTripped) break;
                    Sink.Flag("rdfgrid.keyframe_complete." + key, seq.Complete);
                    Sink.Info("rdfgrid.keyframe_wall_s." + key, watch.Elapsed.TotalSeconds);
                    Sink.Info("rdfgrid.pack_overflows." + key, host.PackOverflows);
                    if (!seq.Complete) continue;
                    var nodes = new float[RdfGrid.Trajectories];
                    host.NodeBuffer.GetData(nodes);
                    var l0 = new Vector4[L0Cube.Count];
                    host.KeyframeRh(0).GetData(l0);

                    if (ki == 0)
                    {
                        firstNodes = nodes.Select(x => (double)x).ToArray();
                        firstHashes = WindowHashes(host, seq, ut);
                        if (timing)
                        {
                            Sink.Info("rdfgrid.gpu.cold.trace_rounds", kindMs[RdfGridStepKind.Trace].Count);
                            Sink.Info("rdfgrid.gpu.cold.trace_ms_sum", kindMs[RdfGridStepKind.Trace].Sum());
                            // which kind and which position in the cold keyframe carries the cold maximum (diagnosis of the any-frame bar)
                            Sink.Info("rdfgrid.gpu.cold.dispatch_max_ms", dispatchMax);
                            Sink.Info("rdfgrid.gpu.cold.upload_slices_timed", uploadTimed);
                            Sink.Info("rdfgrid.gpu.cold.upload_slices_slow", uploadSlow);
                            foreach (RdfGridStepKind k in new[] { RdfGridStepKind.Raster, RdfGridStepKind.Init, RdfGridStepKind.Trace, RdfGridStepKind.Upsample })
                            {
                                List<double> lk = kindMs[k];
                                string kn = k.ToString().ToLowerInvariant();
                                Sink.Info("rdfgrid.gpu.cold." + kn + ".count", lk.Count);
                                Sink.Info("rdfgrid.gpu.cold." + kn + ".max_ms", lk.Count > 0 ? lk.Max() : double.NaN);
                                Sink.Info("rdfgrid.gpu.cold." + kn + ".argmax", lk.Count > 0 ? lk.IndexOf(lk.Max()) : -1);
                                Sink.Info("rdfgrid.gpu.cold." + kn + ".over_0_5", lk.Count(x => x > DispatchBarMs));
                            }
                            table.Add("cold keyframe trace rounds " + string.Join(" ", kindMs[RdfGridStepKind.Trace].Select(x => Fs(x, "0.000"))));
                            // MERGE-DECISION-CHECK 6.2: the first 20 timed cold dispatches against the rest
                            Sink.Info("rdfgrid.gpu.cold.first20.max_ms", coldSeq.Count > 0 ? coldSeq.Take(20).Max() : double.NaN);
                            Sink.Info("rdfgrid.gpu.cold.first20.over_0_5", coldSeq.Take(20).Count(x => x > DispatchBarMs));
                            Sink.Info("rdfgrid.gpu.cold.rest.max_ms", coldSeq.Count > 20 ? coldSeq.Skip(20).Max() : double.NaN);
                            Sink.Info("rdfgrid.gpu.cold.rest.over_0_5", coldSeq.Skip(20).Count(x => x > DispatchBarMs));
                            Sink.Info("rdfgrid.gpu.cold.slow_count", coldSeq.Count(x => x > DispatchBarMs));
                            // ---- the steady keyframe at UT + 600 (one new raster), every dispatch timed; its pack prefetched on the worker
                            // while the cold keyframe ran (the game host asks for the next keyframe's raster ahead)
                            foreach (var l in kindMs.Values) l.Clear();
                            seq.ColdCatchUp = false;
                            RdfSliceWork ws = Work(ut + WeatherLattice.Reference.KeyframeSeconds, 1);
                            if (worker != null)
                            {
                                host.Prefetch(ws.KeyUt, 1);
                                worker.WaitIdle();
                            }
                            double total = 0.0;
                            int dispatches = 0;
                            while (true)
                            {
                                host.BeforeDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkStart);
                                host.AfterDispatch = (cb, s) => WeatherGpuTimer.Mark(cb, MarkEnd);
                                bool done = host.Step(ws);
                                RdfGridStepKind kind = host.LastStep.Kind;
                                host.BeforeDispatch = host.AfterDispatch = null;
                                Load();
                                if (kind != RdfGridStepKind.None)
                                {
                                    dispatches++;
                                    bool got = false;
                                    for (int f = 0; f < 12 && !got; f++)
                                    {
                                        yield return null;
                                        float tot;
                                        int num;
                                        if (!WeatherGpuTimer.Read(segments, out tot, out num))
                                        {
                                            Load();
                                            continue;
                                        }
                                        float sg = segments[MarkEnd - WeatherGpuTimer.SlabStart];
                                        if (sg < 0f)
                                        {
                                            Load();
                                            continue;
                                        }
                                        kindMs[kind].Add(sg);
                                        total += sg;
                                        dispatchMax = Math.Max(dispatchMax, sg);
                                        frameTotalMax = Math.Max(frameTotalMax, tot);
                                        float lg = segments[MarkLoad - WeatherGpuTimer.SlabStart];
                                        if (lg >= 0f) loadMs.Add(lg);
                                        got = true;
                                    }
                                    if (!got)
                                    {
                                        missed++;
                                        lostByKind[kind]++;
                                    }
                                }
                                else yield return null;
                                if (done || dispatchMax > GuardMs) break;
                            }
                            double rasterMs = kindMs[RdfGridStepKind.Raster].Sum();
                            Sink.Info("rdfgrid.gpu.keyframe_steady_ms", total);
                            Sink.Info("rdfgrid.gpu.keyframe_steady_dispatches", dispatches);
                            Sink.Info("rdfgrid.gpu.raster_ms", rasterMs);
                            Sink.Info("rdfgrid.gpu.trace_rounds", kindMs[RdfGridStepKind.Trace].Count);
                            steadyMax = kindMs.Values.Where(l => l.Count > 0).Select(l => l.Max()).DefaultIfEmpty(double.NaN).Max();
                            Sink.Info("rdfgrid.gpu.steady.dispatch_max_ms", steadyMax);
                            for (int c = 0; c < 4; c++) Sink.Info("rdfgrid.gpu.keyframe_class" + c + "_ms", total + ((1 << c) - 1) * rasterMs);
                            foreach (RdfGridStepKind k in new[] { RdfGridStepKind.Raster, RdfGridStepKind.Init, RdfGridStepKind.Trace, RdfGridStepKind.Upsample })
                            {
                                string kn = k.ToString().ToLowerInvariant();
                                Sink.Info("rdfgrid.gpu." + kn + ".count", kindMs[k].Count);
                                Sink.Info("rdfgrid.gpu." + kn + ".median_ms", Median(kindMs[k]));
                                Sink.Info("rdfgrid.gpu." + kn + ".max_ms", kindMs[k].Count > 0 ? kindMs[k].Max() : double.NaN);
                            }
                            table.Add("steady keyframe (UT " + (ut + WeatherLattice.Reference.KeyframeSeconds) + "): " + dispatches + " dispatches, GPU " + Fs(total, "0.00") + " ms; trace rounds "
                                      + string.Join(" ", kindMs[RdfGridStepKind.Trace].Select(x => Fs(x, "0.000"))));
                        }
                        // D-GF-98 (3): the bar on the in-flight (steady) dispatches; the cold keyframe's maximum is the first-load record row
                        // rdfgrid.gpu.cold.dispatch_max_ms (judged by the k20 first-load fps rows)
                        if (timer) Sink.AtMost("rdfgrid.gpu.dispatch_max_ms", steadyMax, DispatchBarMs);
                        else Sink.Info("rdfgrid.gpu.dispatch_max_ms", double.NaN);
                        Sink.Info("rdfgrid.gpu.missed_reads", missed);
                        foreach (RdfGridStepKind k in new[] { RdfGridStepKind.Raster, RdfGridStepKind.Init, RdfGridStepKind.Trace, RdfGridStepKind.Upsample })
                            Sink.Info("rdfgrid.gpu.lost." + k.ToString().ToLowerInvariant(), lostByKind[k]);
                        Sink.Info("rdfgrid.gpu.frame_total.max_ms", frameTotalMax);
                        Sink.Info("rdfgrid.gpu.load_ms.median", Median(loadMs));
                        if (worker != null) Sink.Info("rdfgrid.worker.built", worker.Built);

                        // ---- the split on the GPU: the same key, unsplit and with tiny budgets, into buffers 1 and 2
                        int budget0 = seq.IterationBudget, max0 = seq.MaxIterations;
                        foreach (var pat in new[] { new KeyValuePair<string, int>("unsplit", RdfGridTraceFloat.Guard + 1), new KeyValuePair<string, int>("max3", 3) })
                        {
                            seq.IterationBudget = int.MaxValue;
                            seq.MaxIterations = pat.Value;
                            RdfSliceWork wp = Work(ut, pat.Key == "unsplit" ? 1 : 2);
                            var pw = System.Diagnostics.Stopwatch.StartNew();
                            bool done = false;
                            while (!done && pw.Elapsed.TotalMinutes < 30.0)
                            {
                                for (int s = 0; s < perFrame && !done; s++) done = host.Step(wp);
                                yield return null;
                            }
                            var pn = new float[RdfGrid.Trajectories];
                            host.NodeBuffer.GetData(pn);
                            int differ = 0;
                            for (int i = 0; i < pn.Length; i++) if (Bits(pn[i]) != Bits(nodes[i])) differ++;
                            Sink.Flag("rdfgrid.split." + pat.Key + ".complete", done);
                            Sink.AtMost("rdfgrid.split." + pat.Key + ".nodes_differ", differ, 0);
                        }
                        seq.IterationBudget = budget0;
                        seq.MaxIterations = max0;
                    }

                    // ---- parity: the CPU double twin over the GPU's rasters
                    var pw2 = System.Diagnostics.Stopwatch.StartNew();
                    var cache = new RdfGridRasterCache(sk);
                    long kIdx = WeatherLattice.Reference.KeyIndex(ut);
                    int perRaster = 3 * RdfGrid.RasterTexels;
                    var buf = new ulong[perRaster];
                    for (int k = 0; k < seq.RastersPerKeyframe; k++)
                    {
                        long index = kIdx - k;
                        int slot = seq.Ring.SlotOf(index);
                        host.RasterBuffer.GetData(buf, 0, slot * perRaster, perRaster);
                        var halves = new ushort[RdfGrid.RasterHalves];
                        for (int e = 0; e < perRaster; e++)
                        {
                            ulong v = buf[e];
                            halves[4 * e] = (ushort)(v & 0xFFFF);
                            halves[4 * e + 1] = (ushort)((v >> 16) & 0xFFFF);
                            halves[4 * e + 2] = (ushort)((v >> 32) & 0xFFFF);
                            halves[4 * e + 3] = (ushort)(v >> 48);
                        }
                        cache.Put(RdfGridRaster.FromHalves(sk, index, halves));
                    }
                    // raster parity: three rasters against the CPU raster twin (double, fp16)
                    foreach (int k in new[] { 0, seq.RastersPerKeyframe / 2, seq.RastersPerKeyframe - 1 })
                    {
                        RdfGridRaster g = cache.Get(kIdx - k), c = RdfGridRaster.Build(sk, kIdx - k);
                        int differ = 0;
                        double maxW = 0.0, maxWind = 0.0;
                        for (int e = 0; e < perRaster; e++)
                        {
                            int bb = 4 * e;
                            for (int q = 0; q < 4; q++) if (g.Halves[bb + q] != c.Halves[bb + q]) differ++;
                            maxWind = Math.Max(maxWind, Math.Max(Math.Abs(g.E1(bb) - c.E1(bb)), Math.Abs(g.E2(bb) - c.E2(bb))));
                            maxW = Math.Max(maxW, Math.Abs(g.W(bb) - c.W(bb)));
                        }
                        Sink.Info("rdfgrid.raster_parity.k" + k + ".halves_differ_share." + key, differ / (4.0 * perRaster));
                        Sink.Info("rdfgrid.raster_parity.k" + k + ".wind_max." + key, maxWind);
                        Sink.Info("rdfgrid.raster_parity.k" + k + ".w_max_mm_s." + key, 1000.0 * maxW);
                    }
                    var cpu = new RdfGridCpu(sk, ut, cache.Get);
                    SkeletonSnapshot snap = sk.At(ut);
                    var tcs = snap.Systems.Where(y => y.Kind == SystemKind.TropicalCyclone).Select(y => y.Tc).ToArray();
                    var dq = new double[n][];
                    var tcIn = new bool[n];
                    var gridA = new double[n][];
                    var anaA = new double[n][];
                    var lats = new double[n];
                    SkeletonRdfField ana = null;
                    if (analytic)
                    {
                        ana = new SkeletonRdfField(sk, cpu.Schedule, ut, false);
                        ana.Prepare();
                    }
                    Parallel.For(0, n, () => new SkeletonSample(), (i, ls, sc) =>
                    {
                        double la, lo;
                        L0Cube.LatLon(texels[i], out la, out lo);
                        la *= Math.PI / 180.0;
                        lo *= Math.PI / 180.0;
                        lats[i] = la;
                        var rd = new double[3];
                        for (int m = 0; m < 3; m++) rd[m] = cpu.TexelDouble(texels[i], m);
                        var rg = new[] { (double)l0[texels[i]].x, l0[texels[i]].y, l0[texels[i]].z };
                        var recD = new I1Record();
                        var recG = new I1Record();
                        RegimeTexel.Diagnose(sk, snap, la, lo, Clamp01(rd[0]), Clamp01(rd[1]), Clamp01(rd[2]), sc, recD, lv);
                        RegimeTexel.Diagnose(sk, snap, la, lo, Clamp01(rg[0]), Clamp01(rg[1]), Clamp01(rg[2]), sc, recG, lv);
                        var r = new double[14];
                        for (int m = 0; m < 3; m++) r[m] = Math.Abs(rg[m] - rd[m]);
                        for (int q = 0; q < 10; q++) r[3 + q] = Math.Abs(recG.Amount[q] - recD.Amount[q]);
                        r[13] = Math.Abs(recG["total_cover"] - recD["total_cover"]);
                        dq[i] = r;
                        var ga = new double[11];
                        for (int q = 0; q < 10; q++) ga[q] = recG.Amount[q];
                        ga[10] = recG["total_cover"];
                        gridA[i] = ga;
                        foreach (TropicalCycloneState tc in tcs)
                        {
                            double rr, brg, gam;
                            if (TropicalCyclones.Polar(tc, body.RadiusM, Math.Sin(la), Math.Cos(la), lo, out rr, out brg, out gam)) tcIn[i] = true;
                        }
                        if (ana != null)
                        {
                            var ra = new double[3];
                            for (int m = 0; m < 3; m++) ra[m] = RdfTrace.Trace(ana, cpu.Schedule, body.Sv, body.St, body.RadiusM, la, lo, m).Rh;
                            var recA = new I1Record();
                            RegimeTexel.Diagnose(sk, snap, la, lo, Clamp01(ra[0]), Clamp01(ra[1]), Clamp01(ra[2]), sc, recA, lv);
                            var aa = new double[11];
                            for (int q = 0; q < 10; q++) aa[q] = recA.Amount[q];
                            aa[10] = recA["total_cover"];
                            anaA[i] = aa;
                        }
                        return sc;
                    }, sc => { });
                    for (int i = 0; i < n; i++)
                        for (int q = 0; q < 14; q++)
                        {
                            parityQ[q].Add(dq[i][q]);
                            (tcIn[i] ? parityTc[q] : parityNoTc[q]).Add(dq[i][q]);
                        }
                    foreach (int nd in nodesOfTexels)
                        for (int m = 0; m < 3; m++) nodeD.Add(Math.Abs(nodes[m * RdfGrid.NodeCount + nd] - cpu.NodeDouble(nd, m)));
                    for (int i = 0; i < n; i++)
                        for (int m = 0; m < 3; m++)
                        {
                            int mm = m;
                            float up = RdfGrid.UpsampleF(texels[i], b => nodes[mm * RdfGrid.NodeCount + b]);
                            float gv = m == 0 ? l0[texels[i]].x : (m == 1 ? l0[texels[i]].y : l0[texels[i]].z);
                            upMax = Math.Max(upMax, Math.Abs(up - gv));
                        }
                    for (int i = 0; i < n; i++)
                    {
                        p20Grid.Add(gridA[i]);
                        if (analytic) p20Ana.Add(anaA[i]);
                        p20Lat.Add(lats[i]);
                    }
                    Sink.Info("rdfgrid.tc_texels." + key, tcIn.Count(x => x));
                    Sink.Info("rdfgrid.cpu_twins_s." + key, pw2.Elapsed.TotalSeconds);
                    Sink.Info("rdfgrid.twin_nodes." + key, cpu.NodesTracedDouble);
                }

                // ---- purity: the first UT again (its rasters rebuilt after the other keys moved the ring), in flight (the first build was the
                // cold path). D-GF-98 (4): TWICE - pass 1 in the ring the other keys left, pass 2 after a cut (Reset: every raster rebuilt in an
                // empty ring) - so a nondeterminism (24 nodes on 0ae21b89, 0 on bc21b984, cause not found) shows; rows rdfgrid.purity.* and
                // rdfgrid.purity2.*
                for (int pass = 1; pass <= 2 && uts.Count > 1 && firstNodes != null && !guardTripped; pass++)
                {
                    string pp = pass == 1 ? "rdfgrid.purity." : "rdfgrid.purity2.";
                    if (pass == 2) host.Reset();
                    seq.ColdCatchUp = false;
                    RdfSliceWork w0 = Work(uts[0], 0);
                    var pw = System.Diagnostics.Stopwatch.StartNew();
                    bool done = false;
                    while (!done && pw.Elapsed.TotalMinutes < 30.0)
                    {
                        for (int s = 0; s < perFrame && !done; s++) done = host.Step(w0);
                        yield return null;
                    }
                    var again = new float[RdfGrid.Trajectories];
                    host.NodeBuffer.GetData(again);
                    int differ = 0;
                    for (int i = 0; i < again.Length; i++) if (Bits(again[i]) != Bits((float)firstNodes[i])) differ++;
                    Sink.Flag(pp + "complete", done);
                    Sink.AtMost(pp + "nodes_differ", differ, 0);
                    // D-GF-97 diagnosis: which input differs - the window's rasters or TC slots (GPU-built again), or neither (then the trace)
                    if (firstHashes != null)
                    {
                        ulong[] h = WindowHashes(host, seq, uts[0]);
                        int rastersDiffer = 0, tcDiffer = 0;
                        var which = new List<string>();
                        for (int k = 0; k < seq.RastersPerKeyframe; k++)
                        {
                            bool r = h[2 * k] != firstHashes[2 * k], c = h[2 * k + 1] != firstHashes[2 * k + 1];
                            if (r) rastersDiffer++;
                            if (c) tcDiffer++;
                            if ((r || c) && which.Count < 16) which.Add("k" + k + (r ? "R" : "") + (c ? "T" : ""));
                        }
                        Sink.Info(pp + "rasters_differ", rastersDiffer);
                        Sink.Info(pp + "tc_differ", tcDiffer);
                        table.Add("purity pass " + pass + ": " + differ + " nodes differ; window rasters differ " + rastersDiffer + ", TC slots differ " + tcDiffer + ": "
                                  + string.Join(" ", which.ToArray()));
                        int shown = 0;
                        for (int i = 0; i < again.Length && shown < 24; i++)
                        {
                            if (Bits(again[i]) == Bits((float)firstNodes[i])) continue;
                            table.Add("purity pass " + pass + " node " + i + " (level " + i / RdfGrid.NodeCount + "): first " + Fs(firstNodes[i], "0.000000") + " again " + Fs(again[i], "0.000000"));
                            shown++;
                        }
                    }
                }

                // ---- the count-form rows
                string[] qn = { "rh_level0", "rh_level1", "rh_level2" };
                for (int q = 0; q < 14; q++)
                {
                    string nm = q < 3 ? qn[q] : (q < 13 ? Names[q - 3] : "total_cover");
                    foreach (var part in new[] { new KeyValuePair<string, List<double>>("parity", parityQ[q]), new KeyValuePair<string, List<double>>("parity_tc", parityTc[q]),
                                 new KeyValuePair<string, List<double>>("parity_notc", parityNoTc[q]) })
                    {
                        List<double> v = part.Value;
                        if (v.Count == 0) continue;
                        double share = v.Count(x => x > 0.01) / (double)v.Count, mean = v.Average(), max = v.Max();
                        string p = "rdfgrid." + part.Key + "." + nm;
                        Sink.Info(p + ".n", v.Count);
                        Sink.Info(p + ".max", max);
                        Sink.Info(p + ".above_0_01", v.Count(x => x > 0.01));
                        if (part.Key == "parity")
                        {
                            Sink.AtMost(p + ".share_above_0_01", share, 0.001);
                            Sink.AtMost(p + ".mean", mean, 0.001);
                            table.Add("parity " + nm.PadRight(12) + " n " + v.Count + ": > 0.01 " + v.Count(x => x > 0.01) + " (" + Fs(100.0 * share, "0.000") + " %), mean "
                                      + Fs(mean, "0.000000") + ", max " + Fs(max, "0.0000"));
                        }
                        else
                        {
                            Sink.Info(p + ".share_above_0_01", share);
                            Sink.Info(p + ".mean", mean);
                        }
                    }
                }
                if (nodeD.Count > 0)
                {
                    Sink.Info("rdfgrid.node_parity.n", nodeD.Count);
                    Sink.Info("rdfgrid.node_parity.share_above_0_01", nodeD.Count(x => x > 0.01) / (double)nodeD.Count);
                    Sink.Info("rdfgrid.node_parity.mean", nodeD.Average());
                    Sink.Info("rdfgrid.node_parity.max", nodeD.Max());
                }
                Sink.AtMost("rdfgrid.upsample.max", upMax, 1e-5);

                // ---- the P20a amount totals per genus and per 10-deg band
                foreach (var set in new[] { new KeyValuePair<string, List<double[]>>("grid", p20Grid), new KeyValuePair<string, List<double[]>>("analytic", p20Ana) })
                {
                    if (set.Value.Count == 0) continue;
                    var parts = new List<string>();
                    for (int q = 0; q < 11; q++)
                    {
                        string nm = q < 10 ? Names[q] : "total_cover";
                        double mean = set.Value.Average(a => a[q]);
                        Sink.Info("rdfgrid.p20a." + set.Key + "." + nm, mean);
                        parts.Add(nm + " " + Fs(mean));
                    }
                    var bands = new List<string>();
                    for (int bd = 0; bd < 9; bd++)
                    {
                        var idx = Enumerable.Range(0, set.Value.Count).Where(i => Math.Abs(p20Lat[i]) * 180.0 / Math.PI >= 10 * bd && Math.Abs(p20Lat[i]) * 180.0 / Math.PI < 10 * (bd + 1)).ToList();
                        double v = idx.Count > 0 ? idx.Average(i => set.Value[i][10]) : double.NaN;
                        Sink.Info("rdfgrid.p20a." + set.Key + ".band" + (10 * bd), v);
                        bands.Add(Fs(v, "0.00"));
                    }
                    table.Add("p20a " + set.Key + " (" + set.Value.Count + " texels): " + string.Join("  ", parts) + "; total cover per 10-deg band " + string.Join(" ", bands));
                }
            }
            ReleaseLoad();
            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "rdf-grid-gates.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            Sink.Flag("rdfgrid.completed", true);
        }
    }
}
