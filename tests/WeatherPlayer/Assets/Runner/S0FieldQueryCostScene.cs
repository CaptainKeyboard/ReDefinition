using System;
using System.Collections;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 package P04, T3 for variant (i) (P3-v4 3.4 T3; P9-v4 3.4 unit-cost method): GPU time per field query near / mid, and of P03's Cu
    // site query near / mid / orbit nadir, at D2's internal resolution 1707 x 960 (Medium 1440p), 64 queries per pixel, >= 1 000 timed frames
    // per cell, the empty kernel subtracted; the proxy's timestamp queries (WeatherGpuTimer) bracket one full-screen pass per frame.
    // Field: P03's painted STUB I1 (west patch Cu 0.3, east patch closed Sc deck; "stub", scaffolding only, never acceptance/T1/T0/M2).
    // Also a parity pass: 4 096 query points on the GPU against the CPU twin (ProceduralQuery).
    // S0 P04c (DECISIONS D3-P04b): the Cu site query is CloudSitesListSample over active-site lists built on the GPU by
    // ReDefinitionAtmospheresSiteLists.compute (SiteListRun below): GPU vs twin set and value parity at Cu 0.3 (seed StubI1.Seed, which a
    // float conversion changes by +44) and at the densest stub cover (Cu 1), the seed's uint path, the activation change of the explicit
    // float bilinear record against the hardware filter, GPU build time and memory at both covers (output lines p04c.*).
    // -mode scene -scene s0-field-query-cost. Output lines p04.<view>.<pass>.{ms_median,ms_mean,ms_p99,frames,ps_per_query} and p04.parity.*.
    // The variant-(i) cells only (parity, then the empty and query_i passes of every view): -scene s0-field-query-cost-i (fix round 1 of P04).
    [WeatherScene("s0-field-query-cost-i")]
    public sealed class S0FieldQueryOnlyCostScene : S0FieldQueryCostScene
    {
        protected override int[] Passes { get { return new[] { 0, 1 }; } }
    }

    [WeatherScene("s0-field-query-cost")]
    public class S0FieldQueryCostScene : WeatherSceneBase
    {
        // The timed passes (indices into PassNames); pass 0 (empty) first.
        protected virtual int[] Passes { get { return new[] { 0, 1, 2, 3 }; } }

        private new const int Width = 1707;
        private new const int Height = 960;
        private const int Samples = 64, Warm = 30, Frames1000 = 1000, TileSize = 128;
        private const float ThetaDisp = 0.727e-3f;
        private static readonly string[] PassNames = { "empty", "query_i", "site", "full" };

        internal const double HomeRadiusM = 600000.0;
        internal const double HomeSiderealDayS = 21549.425183089825;
        internal const double HomeSurfacePressureKpa = 101.324996948242;

        internal static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private struct View
        {
            internal string Name;
            internal Vector3 Pos, Fwd, Right, Up;
            internal float TanX, TanY, ShellLo, ShellHi, TNear, TFar;
        }

        private static View Make(string name, Vector3 pos, Vector3 fwd, Vector3 upHint, float tanY, float lo, float hi, float tNear, float tFar)
        {
            fwd.Normalize();
            Vector3 right = Vector3.Cross(fwd, upHint).normalized;
            Vector3 up = Vector3.Cross(right, fwd).normalized;
            return new View { Name = name, Pos = pos, Fwd = fwd, Right = right, Up = up, TanY = tanY, TanX = tanY * Width / Height, ShellLo = lo, ShellHi = hi, TNear = tNear, TFar = tFar };
        }

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/S0FieldQueryCost");
            bool ready = shader != null && shader.isSupported && WeatherGpuTimer.Start();
            Sink.Flag("cost_timers_available", ready);
            if (!ready) yield break;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
            ProceduralField field = ProceduralField.ForStub(stub, TileSize, 16384, 20000, 0x50345030u);
            ActivationTable table = ActivationTable.Build(CumulusPopulation.Standard, 0x7a1b1e5U, CumulusField.GroupCu, 800, 1);
            float spacing = CumulusPopulation.Standard.SpacingM(sheet);
            Sink.Info("p04.cpu_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER stub I1 (" + StubI1.Label + "): " + StubPlace.ViewDataLine);
            yield return Frames(1);

            var mat = new Material(shader);
            var textures = new List<UnityEngine.Object>();
            Texture2DArray keyA = Bind(mat, field, textures);
            var q = new ComputeBuffer(table.Q.Length, 4);
            q.SetData(table.Q);
            // S0 P04c: no seed in the material; it reaches only the list build, through the uint parameter buffer.
            mat.SetVector("_Sites", new Vector4(0f, 0f, spacing, ThetaDisp));
            Sink.Info("p04.cu_spacing_m", spacing);
            Sink.Info("p04.q_at_0.3", table.Probability(0.3f));

            // ---------------------------------------------------------------- P04c: active-site lists (GPU build + twin), checks, build cost
            var siteRun = new SiteListRun(this, sheet, table, q, field.Maps, keyA, spacing, textures);
            IEnumerator siteSteps = siteRun.Run(mat);
            while (siteSteps.MoveNext()) yield return siteSteps.Current;
            if (!siteRun.Ok)
            {
                Sink.Flag("p04c.lists_ready", false);
                yield break;
            }

            // ---------------------------------------------------------------- parity: GPU query vs the CPU twin at 4 096 points
            const int pn = 64;
            var pts = new Vector4[pn * pn];
            var rng = new System.Random(41);
            for (int i = 0; i < pts.Length; i++)
            {
                float x = (float)(rng.NextDouble() * 41000.0 - 20500.0), y = (float)(rng.NextDouble() * 21000.0 - 10500.0);
                if (i % 4 == 0) x = (float)(rng.NextDouble() * 600.0 - 300.0); // the two-genus band
                pts[i] = new Vector4(x, y, (float)(100.0 + rng.NextDouble() * 300.0), (float)Math.Exp(Math.Log(0.1) + rng.NextDouble() * Math.Log(1000.0)));
            }
            var pbuf = new ComputeBuffer(pts.Length, 16);
            pbuf.SetData(pts);
            mat.SetBuffer("_Points", pbuf);
            mat.SetVector("_Target", new Vector4(pn, pn, 0f, 0f));
            var prt = new RenderTexture(pn, pn, 0, RenderTextureFormat.ARGBFloat) { name = "p04 parity" };
            prt.Create();
            Graphics.Blit(null, prt, mat, 4);
            var read = new Texture2D(pn, pn, TextureFormat.RGBAFloat, false, true);
            RenderTexture.active = prt;
            read.ReadPixels(new Rect(0, 0, pn, pn), 0, 0);
            read.Apply();
            RenderTexture.active = null;
            Color[] gpu = read.GetPixels();
            var dC = new List<double>();
            var dK = new List<double>();
            var dR = new List<double>();
            var dRw = new List<double>();
            var dO = new List<double>();
            int countMismatch = 0, fetch9 = 0, fetch13 = 0;
            for (int i = 0; i < pts.Length; i++)
            {
                QueryResult t = field.Query.Sample(pts[i].x, pts[i].y, pts[i].z, pts[i].w, pts[i].w, 0f, 0f, -1f, FieldMotion.Static);
                if (t.Fetches == 9) fetch9++;
                if (t.Fetches == 13) fetch13++;
                Color g = gpu[i];
                int gCount = (int)Math.Floor(g.a / 10f + 0.05f);
                if (gCount != t.Count) { countMismatch++; continue; }
                if (t.Count == 0) continue;
                dC.Add(Math.Abs(g.r - t.P0.CTex));
                dK.Add(Math.Abs(g.g - t.P0.KIn) / Math.Max(1e-3, t.P0.Kappa));
                dR.Add(Math.Abs(g.b - t.P0.R));
                dRw.Add(t.P0.CTex * Math.Abs(g.b - t.P0.R));
                dO.Add(Math.Abs(g.a - 10f * gCount - t.P0.CObj));
            }
            Sink.Info("p04.parity.count_mismatches", countMismatch);
            Sink.Info("p04.parity.points_compared", dC.Count);
            Percentiles("p04.parity.abs_ctex", dC);
            Percentiles("p04.parity.rel_kin", dK);
            Percentiles("p04.parity.abs_r", dR);
            Percentiles("p04.parity.ctex_weighted_abs_r", dRw);
            Percentiles("p04.parity.abs_cobj", dO);
            Sink.Info("p04.parity.points_9_fetches", fetch9);
            Sink.Info("p04.parity.points_13_fetches", fetch13);
            prt.Release();

            // ---------------------------------------------------------------- timing
            float tan30 = Mathf.Tan(30f * Mathf.Deg2Rad);
            var views = new[]
            {
                Make("near_cu", new Vector3(-10000f, 0f, 250f), new Vector3(1f, 0f, 0f), Vector3.forward, tan30, 150f, 350f, 20f, 2000f),
                Make("near_sc", new Vector3(10000f, 0f, 280f), new Vector3(1f, 0f, 0f), Vector3.forward, tan30, 150f, 350f, 20f, 2000f),
                Make("mid", new Vector3(0f, -10000f, 3000f), new Vector3(0f, 1f, -1f), Vector3.forward, tan30, 150f, 350f, 0f, 1e5f),
                Make("orbit_nadir", new Vector3(-10000f, 0f, 100000f), new Vector3(0f, 0f, -1f), Vector3.up, 9000f / 100000f * Height / Width, 150f, 350f, 0f, 1e6f),
            };
            var rt = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGBHalf) { name = "p04 cost target" };
            rt.Create();
            var cmd = new CommandBuffer { name = "p04 field query cost" };
            Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
            var segments = new float[8];
            double queries = (double)Width * Height * Samples;
            // P04c attempt 2: the same harness with CloudSitesSector on fxc's atan2 intrinsic (cost split of the explicit atan2), same run.
            Shader intrinsicShader = Shader.Find("Hidden/ReDefinition/S0FieldQueryCostIntrinsic");
            Material matI = null;
            if (intrinsicShader != null && intrinsicShader.isSupported && Passes.Length > 2)
            {
                matI = new Material(intrinsicShader);
                matI.CopyPropertiesFromMaterial(mat);
                siteRun.BindQuery(matI);
            }
            Sink.Flag("p04c.intrinsic_shader_ready", matI != null);
            var cells = new List<KeyValuePair<Material, int>>();
            var cellNames = new List<string>();
            foreach (int pass in Passes)
            {
                cells.Add(new KeyValuePair<Material, int>(mat, pass));
                cellNames.Add(PassNames[pass]);
            }
            if (matI != null)
            {
                string[] namesI = { "empty", "site_atan_intrinsic", "full_atan_intrinsic" };
                for (int p = 0; p < 3; p++)
                {
                    cells.Add(new KeyValuePair<Material, int>(matI, p));
                    cellNames.Add(namesI[p]);
                }
            }
            foreach (View v in views)
            {
                foreach (Material m in matI != null ? new[] { mat, matI } : new[] { mat })
                {
                    m.SetVector("_CamPos", v.Pos);
                    m.SetVector("_CamRight", new Vector4(v.Right.x, v.Right.y, v.Right.z, v.TanX));
                    m.SetVector("_CamUp", new Vector4(v.Up.x, v.Up.y, v.Up.z, v.TanY));
                    m.SetVector("_CamFwd", v.Fwd);
                    m.SetVector("_Shell", new Vector4(v.ShellLo, v.ShellHi, v.TNear, v.TFar));
                }
                double emptyMedian = double.NaN;
                for (int c = 0; c < cells.Count; c++)
                {
                    Material cellMat = cells[c].Key;
                    int pass = cells[c].Value;
                    string cellName = cellNames[c] + (cellMat == matI && pass == 0 ? "_intrinsic_shader" : "");
                    var ms = new List<double>();
                    for (int i = 0; i < Warm + 3 * Frames1000 && ms.Count < Frames1000; i++)
                    {
                        cmd.Clear();
                        WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
                        cmd.Blit(null, rt, cellMat, pass);
                        WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
                        yield return Frames(1);
                        float total;
                        int number;
                        if (i < Warm || !WeatherGpuTimer.Read(segments, out total, out number)) continue;
                        float m = segments[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                        if (m >= 0f) ms.Add(m);
                    }
                    ms.Sort();
                    double sum = 0;
                    foreach (double x in ms) sum += x;
                    string key = "p04." + v.Name + "." + cellName;
                    double median = ms.Count > 0 ? ms[ms.Count / 2] : double.NaN;
                    Sink.Info(key + ".frames", ms.Count);
                    Sink.Info(key + ".ms_median", median);
                    Sink.Info(key + ".ms_mean", ms.Count > 0 ? sum / ms.Count : double.NaN);
                    Sink.Info(key + ".ms_p99", ms.Count > 0 ? ms[Math.Min(ms.Count - 1, (int)(ms.Count * 0.99))] : double.NaN);
                    if (pass == 0)
                        emptyMedian = median;
                    else
                        Sink.Info(key + ".ps_per_query", (median - emptyMedian) * 1e9 / queries);
                }
            }
            Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
            rt.Release();
            if (matI != null) UnityEngine.Object.Destroy(matI);
            siteRun.Dispose();
            q.Release();
            pbuf.Release();
            foreach (UnityEngine.Object o in textures) UnityEngine.Object.Destroy(o);
            Sink.Flag("cost_run_completed", true);
        }

        // ---------------------------------------------------------------- P04c: the active-site lists (D3-P04b)

        // The GPU build's buffers and dispatches (the host side of ReDefinitionAtmospheresSiteLists.compute; P07's host takes the same
        // contract: SiteListLayout.Params through a uint buffer, n + 1 uint heads, 48-byte entries, the capacity grown from heads[n]).
        internal sealed class GpuSiteLists : IDisposable
        {
            internal readonly SiteListLayout Layout;
            internal readonly ComputeBuffer Params, Candidates, Boxes, Heads, BlockSums;
            internal ComputeBuffer Entries;
            internal uint Capacity;
            private readonly ComputeShader cs;
            private readonly int kBuild, kCount, kScanBlocks, kScanSums, kScanAdd, kFill;
            private readonly uint seed;

            internal GpuSiteLists(ComputeShader cs, SiteListLayout layout, ComputeBuffer q, Texture records, Vector4 recordMap, Vector4 recordSize,
                float spacing, uint seed)
            {
                this.cs = cs;
                this.seed = seed;
                Layout = layout;
                kBuild = cs.FindKernel("SiteBuild");
                kCount = cs.FindKernel("ListCount");
                kScanBlocks = cs.FindKernel("ScanBlocks");
                kScanSums = cs.FindKernel("ScanSums");
                kScanAdd = cs.FindKernel("ScanAdd");
                kFill = cs.FindKernel("ListFill");
                Params = new ComputeBuffer(SiteListLayout.ParamCount, 4);
                Candidates = new ComputeBuffer(layout.CandidateCells, CloudSiteEntry.Stride);
                Boxes = new ComputeBuffer(layout.CandidateCells, 16);
                Heads = new ComputeBuffer(layout.ListCells + 1, 4, ComputeBufferType.Raw);
                BlockSums = new ComputeBuffer(layout.ScanBlocks, 4);
                Entries = new ComputeBuffer(1, CloudSiteEntry.Stride);
                Capacity = 0;
                Bind(q, records, recordMap, recordSize, spacing);
                Params.SetData(layout.Params(seed, 0u, Capacity));
            }

            // The settings of this instance (the compute shader is shared by the instances).
            internal void Bind(ComputeBuffer q, Texture records, Vector4 recordMap, Vector4 recordSize, float spacing)
            {
                cs.SetBuffer(kBuild, "_QTable", q);
                cs.SetTexture(kBuild, "_SiteRecords", records);
                cs.SetVector("_SiteRecordMap", recordMap);
                cs.SetVector("_SiteRecordSize", recordSize);
                cs.SetFloat("_SiteSpacingM", spacing);
                foreach (int k in new[] { kBuild, kCount, kScanBlocks, kScanSums, kScanAdd, kFill })
                    cs.SetBuffer(k, "_SiteParams", Params);
                cs.SetBuffer(kBuild, "_SiteCandidates", Candidates);
                cs.SetBuffer(kBuild, "_SiteBoxes", Boxes);
                foreach (int k in new[] { kCount, kFill })
                {
                    cs.SetBuffer(k, "_SiteBoxes", Boxes);
                    cs.SetBuffer(k, "_SiteCandidates", Candidates);
                    cs.SetBuffer(k, "_SiteEntries", Entries);
                }
                foreach (int k in new[] { kCount, kScanBlocks, kScanAdd, kFill })
                    cs.SetBuffer(k, "_SiteHeads", Heads);
                foreach (int k in new[] { kScanBlocks, kScanSums, kScanAdd })
                    cs.SetBuffer(k, "_SiteBlockSums", BlockSums);
            }

            private int GroupsCand { get { return SiteListLayout.Groups(Layout.CandidateCells, SiteListLayout.GroupSize); } }
            private int GroupsCount { get { return SiteListLayout.Groups(Layout.ListCells + 1, SiteListLayout.GroupSize); } }
            private int GroupsFill { get { return SiteListLayout.Groups(Layout.ListCells, SiteListLayout.GroupSize); } }

            // One full build now (immediate dispatches); when the entries overflow the capacity, the buffer grows to heads[n] and the build
            // runs again (the host's grow rule). Returns the entry total.
            internal uint BuildNow()
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    cs.Dispatch(kBuild, GroupsCand, 1, 1);
                    cs.Dispatch(kCount, GroupsCount, 1, 1);
                    cs.Dispatch(kScanBlocks, Layout.ScanBlocks, 1, 1);
                    cs.Dispatch(kScanSums, 1, 1, 1);
                    cs.Dispatch(kScanAdd, Layout.ScanBlocks, 1, 1);
                    cs.Dispatch(kFill, GroupsFill, 1, 1);
                    var total = new uint[1];
                    Heads.GetData(total, 0, Layout.ListCells, 1);
                    if (total[0] <= Capacity)
                        return total[0];
                    Entries.Release();
                    Capacity = total[0];
                    Entries = new ComputeBuffer((int)Math.Max(1u, Capacity), CloudSiteEntry.Stride);
                    cs.SetBuffer(kCount, "_SiteEntries", Entries);
                    cs.SetBuffer(kFill, "_SiteEntries", Entries);
                    Params.SetData(Layout.Params(seed, 0u, Capacity));
                }
                throw new InvalidOperationException("list build did not fit after growing");
            }

            // The build into a command buffer with the proxy's markers: 101 | SiteBuild | 102 | ListCount | 103 | scan | 104 | ListFill | 105.
            internal void Record(CommandBuffer cmd)
            {
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
                cmd.DispatchCompute(cs, kBuild, GroupsCand, 1, 1);
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
                cmd.DispatchCompute(cs, kCount, GroupsCount, 1, 1);
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabComposited);
                cmd.DispatchCompute(cs, kScanBlocks, Layout.ScanBlocks, 1, 1);
                cmd.DispatchCompute(cs, kScanSums, 1, 1, 1);
                cmd.DispatchCompute(cs, kScanAdd, Layout.ScanBlocks, 1, 1);
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioStart);
                cmd.DispatchCompute(cs, kFill, GroupsFill, 1, 1);
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioEnd);
            }

            // Persistent list bytes (heads + entries at the build's total) and the transient build buffers.
            internal double ListBytes(uint total)
            {
                return (Layout.ListCells + 1) * 4.0 + total * (double)CloudSiteEntry.Stride;
            }

            internal double TransientBytes
            {
                get { return Layout.CandidateCells * (double)(CloudSiteEntry.Stride + 16) + Layout.ScanBlocks * 4.0 + SiteListLayout.ParamCount * 4.0; }
            }

            public void Dispose()
            {
                Params.Release();
                Candidates.Release();
                Boxes.Release();
                Heads.Release();
                BlockSums.Release();
                Entries.Release();
            }
        }

        // The P04c part of the run: GPU build + twin at Cu 0.3 (seed StubI1.Seed, changed +44 by a float) and at the densest stub cover (Cu
        // 1), set and value parity, the seed's uint path, the realisation change of the explicit bilinear record against the hardware
        // filter, build time and memory. Leaves the Cu 0.3 lists bound to the material for the query timing.
        private sealed class SiteListRun : IDisposable
        {
            private const int BuildWarm = 30, BuildFrames = 300;
            private readonly S0FieldQueryCostScene scene;
            private readonly ScaleSheet sheet;
            private readonly ActivationTable table;
            private readonly ComputeBuffer q;
            private readonly FieldMaps maps;
            private readonly Texture2DArray keyA;
            private readonly float spacing;
            private readonly List<UnityEngine.Object> owned;
            private GpuSiteLists cu03;
            internal bool Ok;

            internal SiteListRun(S0FieldQueryCostScene scene, ScaleSheet sheet, ActivationTable table, ComputeBuffer q, FieldMaps maps, Texture2DArray keyA,
                float spacing, List<UnityEngine.Object> owned)
            {
                this.scene = scene;
                this.sheet = sheet;
                this.table = table;
                this.q = q;
                this.maps = maps;
                this.keyA = keyA;
                this.spacing = spacing;
                this.owned = owned;
            }

            private MetricSink Sink { get { return scene.Sink; } }

            internal IEnumerator Run(Material mat)
            {
                ComputeShader cs = Resources.Load<ComputeShader>("ReDefinitionAtmospheresSiteLists");
                ComputeShader check = Resources.Load<ComputeShader>("ReDefinitionS0SiteListCheck");
                Sink.Flag("p04c.compute_loaded", cs != null && check != null);
                if (cs == null || check == null) yield break;

                SiteListLayout layout = SiteListLayout.Covering(maps.OriginXM, maps.OriginYM, maps.OriginXM + maps.Nx * maps.TexelM,
                    maps.OriginYM + maps.Ny * maps.TexelM, spacing);
                Sink.Info("p04c.list_cells", layout.ListCells);
                Sink.Info("p04c.candidate_cells", layout.CandidateCells);
                Sink.Info("p04c.seed_float_rounding", (double)(uint)(float)StubI1.Seed - StubI1.Seed);

                // Cu 0.3: the production path (keyframe A's Cu slice of _FqKeyA).
                SiteRecordMap rec03 = maps.SiteRecords(Genus.Cu);
                var map03 = new Vector4(maps.OriginXM, maps.OriginYM, rec03.InvTexel, (int)Genus.Cu);
                var size03 = new Vector4(maps.Nx, maps.Ny, 1f / (maps.TexelM * maps.Nx), 1f / (maps.TexelM * maps.Ny));
                cu03 = new GpuSiteLists(cs, layout, q, keyA, map03, size03, spacing, StubI1.Seed);
                IEnumerator a = Case("cu03", cs, check, cu03, rec03, keyA, map03, size03, StubI1.Seed, true);
                while (a.MoveNext()) yield return a.Current;

                // Densest stub cover: Cu amount 1 (q = 1, every site active), its own one-slice record array.
                StubI1 dense = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg), 0f, 1f);
                SiteRecordMap recDense = SiteRecordMap.Paint(dense, sheet, Genus.Cu, maps.OriginXM, maps.OriginYM, maps.TexelM, maps.Nx, maps.Ny,
                    maps.ZoneTexels);
                Texture2DArray texDense = MapArray(new[] { recDense.Rgba }, maps.Nx, maps.Ny, owned);
                var mapDense = new Vector4(maps.OriginXM, maps.OriginYM, recDense.InvTexel, 0f);
                using (var denseLists = new GpuSiteLists(cs, layout, q, texDense, mapDense, size03, spacing, StubI1.Seed))
                {
                    IEnumerator b = Case("cu10", cs, check, denseLists, recDense, texDense, mapDense, size03, StubI1.Seed, false);
                    while (b.MoveNext()) yield return b.Current;
                }

                // Leave the Cu 0.3 lists bound (the dense build changed the shared compute settings).
                cu03.Bind(q, keyA, map03, size03, spacing);
                float gx, gy, gnx, gny;
                layout.Grid(out gx, out gy, out gnx, out gny);
                mat.SetBuffer("_SiteHeads", cu03.Heads);
                mat.SetBuffer("_SiteEntries", cu03.Entries);
                mat.SetVector("_SiteListGrid", new Vector4(gx, gy, gnx, gny));

                // Query parity: GPU CloudSitesListSample vs the twin's SiteLists.Sample at 4 096 points (Cu patch, its edges, w_f 1 cm - 73 m).
                var twin = SiteLists.Build(new CumulusField(rec03, sheet, CumulusPopulation.Standard, table, StubI1.Seed), layout);
                QueryParity(mat, twin);
                Ok = true;
            }

            private IEnumerator Case(string name, ComputeShader cs, ComputeShader check, GpuSiteLists gpu, SiteRecordMap rec, Texture records,
                Vector4 recordMap, Vector4 recordSize, uint seed, bool hardwareCompare)
            {
                string key = "p04c." + name;
                gpu.Bind(q, records, recordMap, recordSize, spacing);
                uint total = gpu.BuildNow();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var field = new CumulusField(rec, sheet, CumulusPopulation.Standard, table, seed);
                SiteLists twin = SiteLists.Build(field, gpu.Layout);
                Sink.Info(key + ".twin_build_s", watch.Elapsed.TotalSeconds);
                Sink.Info(key + ".active_sites_twin", twin.ActiveSites);
                Sink.Info(key + ".entries_twin", twin.Entries.Length);
                Sink.Info(key + ".entries_gpu", total);
                Sink.Info(key + ".entries_per_cell", total / (double)gpu.Layout.ListCells);
                Sink.Info(key + ".max_per_cell_twin", twin.MaxPerCell);
                Sink.Info(key + ".bytes_lists", gpu.ListBytes(total));
                Sink.Info(key + ".bytes_lists_per_cell", gpu.ListBytes(total) / gpu.Layout.ListCells);
                Sink.Info(key + ".bytes_transient", gpu.TransientBytes);

                // Set parity: activity per candidate cell, heads, entries.
                int cn = gpu.Layout.CandidateCells;
                var boxes = new int[cn * 4];
                gpu.Boxes.GetData(boxes);
                int activeGpu = 0, activeMismatch = 0, boxMismatch = 0;
                for (int i = 0; i < cn; i++)
                {
                    bool act = boxes[i * 4] <= boxes[i * 4 + 2];
                    if (act) activeGpu++;
                    if (act != twin.Active[i]) activeMismatch++;
                    for (int c = 0; c < 4; c++)
                        if (act && boxes[i * 4 + c] != twin.Boxes[i * 4 + c]) { boxMismatch++; break; }
                }
                Sink.Info(key + ".active_sites_gpu", activeGpu);
                Sink.Info(key + ".parity.active_mismatches", activeMismatch);
                Sink.Info(key + ".parity.box_mismatches", boxMismatch);

                // Run 2 diagnostics: the site geometry per active candidate (independent of list offsets), each box mismatch in detail, and
                // the per-cell membership of the lists as sets of site centres.
                var cands = new CloudSiteEntry[cn];
                gpu.Candidates.GetData(cands);
                int geomExact = 0, xyExact = 0, printed = 0;
                double gAxis = 0, gAxes = 0, gHeights = 0, gKappa = 0, gXY = 0;
                for (int i = 0; i < cn; i++)
                {
                    if (!twin.Active[i]) continue;
                    CloudSiteEntry g = cands[i], t = twin.Candidates[i];
                    if (g.X == t.X && g.Y == t.Y) xyExact++;
                    if (g.X == t.X && g.Y == t.Y && g.Cos == t.Cos && g.Sin == t.Sin && g.Major == t.Major && g.Minor == t.Minor && g.Base == t.Base &&
                        g.Top == t.Top && g.Kappa == t.Kappa)
                        geomExact++;
                    gXY = Math.Max(gXY, Math.Max(Math.Abs(g.X - t.X), Math.Abs(g.Y - t.Y)));
                    gAxis = Math.Max(gAxis, Math.Max(Math.Abs(g.Cos - t.Cos), Math.Abs(g.Sin - t.Sin)));
                    gAxes = Math.Max(gAxes, Math.Max(Math.Abs(g.Major - t.Major) / t.Major, Math.Abs(g.Minor - t.Minor) / t.Minor));
                    gHeights = Math.Max(gHeights, Math.Max(Math.Abs(g.Base - t.Base), Math.Abs(g.Top - t.Top)));
                    gKappa = Math.Max(gKappa, Math.Abs(g.Kappa - t.Kappa) / Math.Max(1e-9, t.Kappa));
                    bool boxDiff = false;
                    for (int c = 0; c < 4; c++)
                        if (boxes[i * 4 + c] != twin.Boxes[i * 4 + c]) boxDiff = true;
                    if (boxDiff && printed < 20)
                    {
                        printed++;
                        float a = spacing;
                        Debug.Log("WEATHERPLAYER-DIAG " + key + " box mismatch cand " + i + " gpu (" + boxes[i * 4] + "," + boxes[i * 4 + 1] + "," + boxes[i * 4 + 2] +
                                  "," + boxes[i * 4 + 3] + ") twin (" + twin.Boxes[i * 4] + "," + twin.Boxes[i * 4 + 1] + "," + twin.Boxes[i * 4 + 2] + "," +
                                  twin.Boxes[i * 4 + 3] + ") centre " + t.X.ToString("R") + "," + t.Y.ToString("R") + " cos " + g.Cos.ToString("R") + "/" +
                                  t.Cos.ToString("R") + " major " + g.Major.ToString("R") + "/" + t.Major.ToString("R") + " minor " + g.Minor.ToString("R") +
                                  "/" + t.Minor.ToString("R") + " spacing " + a.ToString("R"));
                    }
                }
                Sink.Info(key + ".parity.sites_geometry_bit_identical", geomExact);
                Sink.Info(key + ".parity.sites_centre_bit_identical", xyExact);
                Sink.Info(key + ".parity.sites_max_abs_centre_m", gXY);
                Sink.Info(key + ".parity.sites_max_abs_axis", gAxis);
                Sink.Info(key + ".parity.sites_max_rel_semi_axes", gAxes);
                Sink.Info(key + ".parity.sites_max_abs_base_top_m", gHeights);
                Sink.Info(key + ".parity.sites_max_rel_kappa", gKappa);
                var heads = new uint[gpu.Layout.ListCells + 1];
                gpu.Heads.GetData(heads);
                int headMismatch = 0;
                for (int t = 0; t < heads.Length; t++)
                    if (heads[t] != twin.Heads[t]) headMismatch++;
                Sink.Info(key + ".parity.head_mismatches", headMismatch);
                {
                    // Membership per list cell as sets of site centres (bits), independent of the offsets.
                    var all = new CloudSiteEntry[Math.Max(1u, total)];
                    gpu.Entries.GetData(all, 0, 0, (int)total);
                    int cellsDiffer = 0, extraGpu = 0, extraTwin = 0;
                    var set = new HashSet<long>();
                    for (int t = 0; t < gpu.Layout.ListCells; t++)
                    {
                        set.Clear();
                        for (uint k = heads[t]; k < heads[t + 1]; k++) set.Add(SiteLists.SiteId(all[k].X, all[k].Y));
                        int common = 0;
                        for (uint k = twin.Heads[t]; k < twin.Heads[t + 1]; k++)
                            if (set.Contains(SiteLists.SiteId(twin.Entries[k].X, twin.Entries[k].Y))) common++;
                        int nG = (int)(heads[t + 1] - heads[t]), nT = (int)(twin.Heads[t + 1] - twin.Heads[t]);
                        if (common != nG || common != nT) cellsDiffer++;
                        extraGpu += nG - common;
                        extraTwin += nT - common;
                    }
                    Sink.Info(key + ".parity.cells_membership_differs", cellsDiffer);
                    Sink.Info(key + ".parity.entries_only_gpu", extraGpu);
                    Sink.Info(key + ".parity.entries_only_twin", extraTwin);
                }
                if (total == twin.Entries.Length)
                {
                    var entries = new CloudSiteEntry[total];
                    gpu.Entries.GetData(entries, 0, 0, (int)total);
                    int exact = 0, cellMismatch = 0;
                    double dXY = 0, dAxis = 0, dAxes = 0, dHeights = 0, dKappa = 0;
                    for (int k = 0; k < total; k++)
                    {
                        CloudSiteEntry g = entries[k], t = twin.Entries[k];
                        if (g.X == t.X && g.Y == t.Y && g.Cos == t.Cos && g.Sin == t.Sin && g.Major == t.Major && g.Minor == t.Minor &&
                            g.Base == t.Base && g.Top == t.Top && g.Kappa == t.Kappa && g.Sx0 == t.Sx0 && g.Sy0 == t.Sy0)
                            exact++;
                        if (g.Sx0 != t.Sx0 || g.Sy0 != t.Sy0) cellMismatch++;
                        dXY = Math.Max(dXY, Math.Max(Math.Abs(g.X - t.X), Math.Abs(g.Y - t.Y)));
                        dAxis = Math.Max(dAxis, Math.Max(Math.Abs(g.Cos - t.Cos), Math.Abs(g.Sin - t.Sin)));
                        dAxes = Math.Max(dAxes, Math.Max(Math.Abs(g.Major - t.Major) / t.Major, Math.Abs(g.Minor - t.Minor) / t.Minor));
                        dHeights = Math.Max(dHeights, Math.Max(Math.Abs(g.Base - t.Base), Math.Abs(g.Top - t.Top)));
                        dKappa = Math.Max(dKappa, Math.Abs(g.Kappa - t.Kappa) / Math.Max(1e-9, t.Kappa));
                    }
                    Sink.Info(key + ".parity.entries_bit_identical", exact);
                    Sink.Info(key + ".parity.entry_first_cell_mismatches", cellMismatch);
                    Sink.Info(key + ".parity.max_abs_centre_m", dXY);
                    Sink.Info(key + ".parity.max_abs_axis", dAxis);
                    Sink.Info(key + ".parity.max_rel_semi_axes", dAxes);
                    Sink.Info(key + ".parity.max_abs_base_top_m", dHeights);
                    Sink.Info(key + ".parity.max_rel_kappa", dKappa);
                }
                Sink.Flag(key + ".parity.site_set_identical", activeMismatch == 0 && boxMismatch == 0 && headMismatch == 0 && total == twin.Entries.Length);

                // The seed's uint path and the realisation change against the hardware filter (Cu 0.3 only).
                if (hardwareCompare)
                {
                    var outBuf = new ComputeBuffer(Math.Max(cn, SiteListLayout.ParamCount), 4);
                    int kEcho = check.FindKernel("SeedEcho"), kHeads = check.FindKernel("HeadsCompare");
                    check.SetBuffer(kEcho, "_SiteParams", gpu.Params);
                    check.SetBuffer(kEcho, "_CheckOut", outBuf);
                    check.Dispatch(kEcho, 1, 1, 1);
                    var echo = new uint[SiteListLayout.ParamCount];
                    outBuf.GetData(echo, 0, 0, echo.Length);
                    uint[] sent = gpu.Layout.Params(seed, 0u, gpu.Capacity);
                    int wordMismatch = 0;
                    for (int i = 0; i < echo.Length; i++)
                        if (echo[i] != sent[i]) wordMismatch++;
                    Sink.Info(key + ".seed_echo", echo[SiteListLayout.ParamSeed]);
                    Sink.Info(key + ".seed_sent", seed);
                    Sink.Info(key + ".param_word_mismatches", wordMismatch);
                    Sink.Flag(key + ".seed_uint_round_trip", echo[SiteListLayout.ParamSeed] == seed && wordMismatch == 0);

                    check.SetBuffer(kHeads, "_SiteParams", gpu.Params);
                    check.SetBuffer(kHeads, "_QTable", q);
                    check.SetTexture(kHeads, "_SiteRecords", records);
                    check.SetVector("_SiteRecordMap", recordMap);
                    check.SetVector("_SiteRecordSize", recordSize);
                    check.SetFloat("_SiteSpacingM", spacing);
                    check.SetBuffer(kHeads, "_CheckOut", outBuf);
                    check.Dispatch(kHeads, SiteListLayout.Groups(cn, 256), 1, 1);
                    var flags = new uint[cn];
                    outBuf.GetData(flags, 0, 0, cn);
                    int hwActive = 0, flips = 0, flipsAtEdge = 0, explicitVsBuild = 0;
                    for (int i = 0; i < cn; i++)
                    {
                        bool ex = (flags[i] & 1u) != 0, hw = (flags[i] & 2u) != 0;
                        if (hw) hwActive++;
                        if (ex != twin.Active[i]) explicitVsBuild++;
                        if (ex == hw) continue;
                        flips++;
                        int ix = gpu.Layout.CandX0 + i % gpu.Layout.CandNx, iy = gpu.Layout.CandY0 + i / gpu.Layout.CandNx;
                        float cx = (ix + 0.5f) * spacing, cy = (iy + 0.5f) * spacing;
                        double edge = Math.Min(Math.Min(Math.Abs(cx + StubI1.PatchSideM), Math.Abs(cx)),
                            Math.Min(Math.Abs(cy + 0.5 * StubI1.PatchSideM), Math.Abs(cy - 0.5 * StubI1.PatchSideM)));
                        if (edge <= 0.5 * maps.TexelM + spacing) flipsAtEdge++;
                    }
                    Sink.Info(key + ".hwfilter.active_sites", hwActive);
                    Sink.Info(key + ".hwfilter.activation_flips", flips);
                    Sink.Info(key + ".hwfilter.flips_within_half_texel_of_patch_edge", flipsAtEdge);
                    Sink.Info(key + ".hwfilter.flip_share_of_active", flips / Math.Max(1.0, activeGpu));
                    Sink.Info(key + ".check_kernel_vs_twin_mismatches", explicitVsBuild);
                    outBuf.Release();
                }

                // GPU build time (full build, every kernel; proxy timestamps), median of BuildFrames after BuildWarm.
                var cmd = new CommandBuffer { name = "p04c list build " + name };
                gpu.Record(cmd);
                scene.Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
                var seg = new float[8];
                var parts = new List<double>[5];
                for (int p = 0; p < 5; p++) parts[p] = new List<double>();
                for (int i = 0; i < BuildWarm + 3 * BuildFrames && parts[4].Count < BuildFrames; i++)
                {
                    yield return scene.Frames(1);
                    float tot;
                    int frame;
                    bool readOk = WeatherGpuTimer.Read(seg, out tot, out frame);
                    // Attempt 2: every frame of the Cu 0.3 series (warm-up included), to place the slow frames behind the p99.
                    if (hardwareCompare)
                        Debug.Log("WEATHERPLAYER-FRAME " + key + " i " + i + " read " + readOk + " proxyframe " + frame + " unityframe " +
                                  Time.frameCount + " gpu_total_ms " + tot.ToString("R") + " build " + seg[1].ToString("R") + " count " +
                                  seg[2].ToString("R") + " scan " + seg[3].ToString("R") + " fill " + seg[4].ToString("R") + " realtime_s " +
                                  Time.realtimeSinceStartup.ToString("R"));
                    if (i < BuildWarm || !readOk) continue;
                    if (seg[1] < 0f || seg[2] < 0f || seg[3] < 0f || seg[4] < 0f) continue;
                    parts[0].Add(seg[1]);
                    parts[1].Add(seg[2]);
                    parts[2].Add(seg[3]);
                    parts[3].Add(seg[4]);
                    parts[4].Add(seg[1] + seg[2] + seg[3] + seg[4]);
                }
                scene.Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
                string[] names = { "site_build", "list_count", "scan", "list_fill", "total" };
                for (int p = 0; p < 5; p++)
                {
                    parts[p].Sort();
                    Sink.Info(key + ".build_ms." + names[p] + ".frames", parts[p].Count);
                    Sink.Info(key + ".build_ms." + names[p] + ".median", parts[p].Count > 0 ? parts[p][parts[p].Count / 2] : double.NaN);
                    Sink.Info(key + ".build_ms." + names[p] + ".p99", parts[p].Count > 0 ? parts[p][Math.Min(parts[p].Count - 1, (int)(parts[p].Count * 0.99))] : double.NaN);
                }
                // The timed builds rewrote the same lists: still the twin's?
                var heads2 = new uint[gpu.Layout.ListCells + 1];
                gpu.Heads.GetData(heads2);
                int changed = 0;
                for (int t = 0; t < heads2.Length; t++)
                    if (heads2[t] != twin.Heads[t]) changed++;
                Sink.Info(key + ".parity.head_mismatches_after_timing", changed);
            }

            private void QueryParity(Material mat, SiteLists twin)
            {
                const int pn = 64;
                var pts = new Vector4[pn * pn];
                var rng = new System.Random(43);
                float baseM = 0f, topM = 0f;
                SiteRecord r = maps.SiteRecords(Genus.Cu).Record(-10000f, 0f);
                baseM = r.BaseM;
                topM = r.TopM;
                for (int i = 0; i < pts.Length; i++)
                {
                    float x = (float)(-19500.0 + 19000.0 * rng.NextDouble()), y = (float)(rng.NextDouble() * 19000.0 - 9500.0);
                    if (i % 4 == 0) x = (float)(rng.NextDouble() * 600.0 - 300.0 - (i % 8 == 0 ? 0.0 : 20000.0)); // the patch's east / west edge
                    float z = baseM + (float)((rng.NextDouble() * 1.1 - 0.05) * (topM - baseM));
                    pts[i] = new Vector4(x, y, z, (float)Math.Exp(Math.Log(0.01) + rng.NextDouble() * Math.Log(7300.0)));
                }
                var dir = new Vector3(0.3f, 0.2f, -0.93f).normalized;
                var pbuf = new ComputeBuffer(pts.Length, 16);
                pbuf.SetData(pts);
                mat.SetBuffer("_Points", pbuf);
                mat.SetVector("_Target", new Vector4(pn, pn, 0f, 0f));
                mat.SetVector("_SiteDir", dir);
                var prt = new RenderTexture(pn, pn, 0, RenderTextureFormat.ARGBFloat) { name = "p04c site parity" };
                prt.Create();
                Graphics.Blit(null, prt, mat, 5);
                var read = new Texture2D(pn, pn, TextureFormat.RGBAFloat, false, true);
                RenderTexture.active = prt;
                read.ReadPixels(new Rect(0, 0, pn, pn), 0, 0);
                read.Apply();
                RenderTexture.active = null;
                Color[] gpu = read.GetPixels();
                int withSites = 0, presenceMismatch = 0;
                double dC = 0, dK = 0, dL = 0, sumDC = 0;
                // By footprint: < 0.1 m, 0.1-1 m, 1-8 m (shortcuts on), > 8 m.
                var binMax = new double[4];
                var binPresence = new int[4];
                var binCount = new int[4];
                var binSites = new int[4];
                for (int i = 0; i < pts.Length; i++)
                {
                    CoverageSample t = twin.Sample(pts[i].x, pts[i].y, pts[i].z, pts[i].w, dir.x, dir.y, dir.z);
                    Color g = gpu[i];
                    int bin = pts[i].w < 0.1f ? 0 : (pts[i].w < 1f ? 1 : (pts[i].w <= CumulusSiteKernel.FastOverlapMaxWfM ? 2 : 3));
                    binCount[bin]++;
                    if (t.CVol > 0f || g.r > 0f) binSites[bin]++;
                    binMax[bin] = Math.Max(binMax[bin], Math.Abs(g.r - t.CVol));
                    if ((t.CVol > 0f) != (g.r > 0f)) binPresence[bin]++;
                    if (Math.Abs(g.r - t.CVol) > 1e-3)
                        Debug.Log("WEATHERPLAYER-DIAG p04c.query_parity point " + i + " x " + pts[i].x.ToString("R") + " y " + pts[i].y.ToString("R") +
                                  " z " + pts[i].z.ToString("R") + " wF " + pts[i].w.ToString("R") + " gpu c " + g.r.ToString("R") + " L " +
                                  g.a.ToString("R") + " twin c " + t.CVol.ToString("R") + " L " + t.LPar.ToString("R"));
                    if ((t.CVol > 0f) != (g.r > 0f)) presenceMismatch++;
                    if (t.CVol > 0f) withSites++;
                    dC = Math.Max(dC, Math.Abs(g.r - t.CVol));
                    sumDC += Math.Abs(g.r - t.CVol);
                    if (t.CVol > 1e-6f && g.r > 1e-6f)
                    {
                        dK = Math.Max(dK, Math.Abs(g.g - t.K) / t.K);
                        dL = Math.Max(dL, Math.Abs(g.a - t.LPar) / Math.Max(1e-3f, t.LPar));
                    }
                }
                Sink.Info("p04c.query_parity.points", pts.Length);
                Sink.Info("p04c.query_parity.points_with_sites", withSites);
                Sink.Info("p04c.query_parity.presence_mismatches", presenceMismatch);
                Sink.Info("p04c.query_parity.max_abs_cvol", dC);
                Sink.Info("p04c.query_parity.mean_abs_cvol", sumDC / pts.Length);
                Sink.Info("p04c.query_parity.max_rel_k", dK);
                Sink.Info("p04c.query_parity.max_rel_lpar", dL);
                string[] bins = { "wf_lt_0.1m", "wf_0.1_1m", "wf_1_8m", "wf_gt_8m" };
                for (int b = 0; b < 4; b++)
                {
                    Sink.Info("p04c.query_parity." + bins[b] + ".points", binCount[b]);
                    Sink.Info("p04c.query_parity." + bins[b] + ".points_with_sites", binSites[b]);
                    Sink.Info("p04c.query_parity." + bins[b] + ".max_abs_cvol", binMax[b]);
                    Sink.Info("p04c.query_parity." + bins[b] + ".presence_mismatches", binPresence[b]);
                }
                prt.Release();
                pbuf.Release();
                UnityEngine.Object.Destroy(read);
            }

            // The Cu 0.3 lists on another material (buffers are not copied by CopyPropertiesFromMaterial).
            internal void BindQuery(Material m)
            {
                float gx, gy, gnx, gny;
                cu03.Layout.Grid(out gx, out gy, out gnx, out gny);
                m.SetBuffer("_SiteHeads", cu03.Heads);
                m.SetBuffer("_SiteEntries", cu03.Entries);
                m.SetVector("_SiteListGrid", new Vector4(gx, gy, gnx, gny));
            }

            public void Dispose()
            {
                if (cu03 != null) cu03.Dispose();
            }
        }

        // p50 / p90 / p95 / p99 / max of a list (nearest rank).
        private void Percentiles(string key, List<double> values)
        {
            values.Sort();
            if (values.Count == 0)
            {
                Sink.Info(key + ".count", 0);
                return;
            }
            foreach (int p in new[] { 50, 90, 95, 99 })
                Sink.Info(key + ".p" + p, values[Math.Min(values.Count - 1, (int)Math.Ceiling(p / 100.0 * values.Count) - 1)]);
            Sink.Info(key + ".max", values[values.Count - 1]);
        }

        // ---------------------------------------------------------------- upload (the host packing P07 takes over)

        private static Texture2DArray Bind(Material mat, ProceduralField f, List<UnityEngine.Object> owned)
        {
            TextureOctaves o = f.Octaves;
            mat.SetTexture("_FqTileCoarse", Tile(o.Coarse, owned));
            mat.SetTexture("_FqTileFine", Tile(o.Fine, owned));
            FieldMaps m = f.Maps;
            Texture2DArray keyA = MapArray(m.KeyA, m.Nx, m.Ny, owned);
            mat.SetTexture("_FqKeyA", keyA);
            mat.SetTexture("_FqKeyB", MapArray(m.KeyB, m.Nx, m.Ny, owned));
            mat.SetTexture("_FqType", MapArray(m.Type, m.Nx, m.Ny, owned));
            Texture2D part = Raw(m.Partition, m.Nx, m.Ny, TextureFormat.RGHalf, FilterMode.Point);
            owned.Add(part);
            mat.SetTexture("_FqPartition", part);
            Texture2D knee = Raw(f.Knee.Rgba, KneeTable.Columns, KneeTable.Rows, TextureFormat.RGBAHalf, FilterMode.Bilinear);
            owned.Add(knee);
            mat.SetTexture("_FqKnee", knee);

            mat.SetVector("_FqMap", new Vector4(m.OriginXM, m.OriginYM, 1f / m.TexelM, 0f));
            mat.SetVector("_FqMapSize", new Vector4(m.Nx, m.Ny, 1f / (m.TexelM * m.Nx), 1f / (m.TexelM * m.Ny)));
            mat.SetVector("_FqTile", new Vector4(1f / o.CoarsePeriodM, 1f / o.FinePeriodM, 1f / o.CoarseCellM, 1f / o.FineCellM));
            mat.SetVector("_FqTileLevels", new Vector4(o.Coarse.Levels - 1, o.Fine.Levels - 1, 0f, 0f));
            mat.SetVector("_FqScaleC", V(o.Coarse.Scale));
            mat.SetVector("_FqBiasC", V(o.Coarse.Bias));
            mat.SetVector("_FqScaleF", V(o.Fine.Scale));
            mat.SetVector("_FqBiasF", V(o.Fine.Bias));
            mat.SetVectorArray("_FqVarC", Variances(o.Coarse.MipVariance, o.Coarse.Levels));
            mat.SetVectorArray("_FqVarF", Variances(o.Fine.MipVariance, o.Fine.Levels));
            mat.SetVectorArray("_FqCovC", Variances(o.Coarse.MipCovariance, o.Coarse.Levels));
            mat.SetVectorArray("_FqCovF", Variances(o.Fine.MipCovariance, o.Fine.Levels));
            mat.SetVectorArray("_FqMeanC", Variances(o.Coarse.MeanOffset, o.Coarse.Levels));
            mat.SetVectorArray("_FqMeanF", Variances(o.Fine.MeanOffset, o.Fine.Levels));
            FieldMotion st = FieldMotion.Static;
            float norm = 1f / Mathf.Sqrt(Mathf.Max(st.WA * st.WA + st.WB * st.WB, 1e-12f));
            mat.SetVector("_FqPhaseA", new Vector4(st.DAx, st.DAy, st.DAz, st.WA * norm));
            mat.SetVector("_FqShiftA", new Vector4(st.ShiftAx, st.ShiftAy, st.ShiftAz, 0f));
            mat.SetVector("_FqPhaseB", new Vector4(st.DBx, st.DBy, st.DBz, st.WB * norm));
            mat.SetVector("_FqShiftB", new Vector4(st.ShiftBx, st.ShiftBy, st.ShiftBz, 0f));
            mat.SetVector("_FqKeyOffsets", new Vector4(st.KeyAx, st.KeyAy, st.KeyBx, st.KeyBy));
            mat.SetVector("_FqKeyWeight", new Vector4(st.KeyW, 0f, 0f, 0f));
            var ampC = new Vector4[10];
            var ampF = new Vector4[10];
            var gen = new Vector4[10];
            for (int g = 0; g < 10; g++)
            {
                GenusTexture t = f.Genera[g];
                if (t == null) continue;
                ampC[g] = new Vector4(t.Amplitudes[0], t.Amplitudes[1], t.Amplitudes[2], t.Amplitudes[3]);
                ampF[g] = new Vector4(t.Amplitudes[4], t.Amplitudes[5], t.Amplitudes[6], t.Amplitudes[7]);
                gen[g] = new Vector4((int)t.Kind, 1f / t.KneeWidth, t.LParCapM, 0f);
            }
            mat.SetVectorArray("_FqAmpC", ampC);
            mat.SetVectorArray("_FqAmpF", ampF);
            mat.SetVectorArray("_FqGenus", gen);
            mat.SetVector("_FqKneeCoord", new Vector4(KneeTable.XRange, KneeTable.UMax, KneeTable.Columns, KneeTable.Rows));
            // DECISIONS D3-P05 (P05 fix round 1): the sheet's vertical filter width cap (shell / 4) and the ground, as the twin's.
            mat.SetVector("_FqVertical", new Vector4(f.Query.VerticalFilterMaxM, f.Query.GroundM, 0f, 0f));
            return keyA;
        }

        internal static Vector4 V(float[] a)
        {
            return new Vector4(a[0], a[1], a[2], a[3]);
        }

        // Per-level values [channel][level] as 8 float4 (channels in xyzw).
        internal static Vector4[] Variances(float[][] perChannel, int levels)
        {
            var v = new Vector4[8];
            for (int k = 0; k < 8; k++)
            {
                int l = Math.Min(k, levels - 1);
                v[k] = new Vector4(perChannel[0][l], perChannel[1][l], perChannel[2][l], perChannel[3][l]);
            }
            return v;
        }

        internal static Texture3D Tile(WaveletNoiseTile t, List<UnityEngine.Object> owned)
        {
            var tex = new Texture3D(t.Size, t.Size, t.Size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
            for (int k = 0; k < t.Levels; k++)
                tex.SetPixelData(t.Mips[k], k);
            tex.Apply(false, true);
            owned.Add(tex);
            return tex;
        }

        // One RGBAHalf slice per genus: each slice uploaded as a Texture2D and copied on the GPU (Graphics.CopyTexture), bytes unchanged.
        internal static Texture2DArray MapArray(float[][] slices, int nx, int ny, List<UnityEngine.Object> owned)
        {
            var tex = new Texture2DArray(nx, ny, slices.Length, TextureFormat.RGBAHalf, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int s = 0; s < slices.Length; s++)
            {
                Texture2D slice = Raw(slices[s], nx, ny, TextureFormat.RGBAHalf, FilterMode.Bilinear);
                Graphics.CopyTexture(slice, 0, 0, tex, s, 0);
                UnityEngine.Object.Destroy(slice);
            }
            owned.Add(tex);
            return tex;
        }

        internal static Texture2D Raw(float[] values, int nx, int ny, TextureFormat format, FilterMode filter)
        {
            var bytes = new byte[values.Length * 2];
            for (int i = 0; i < values.Length; i++)
            {
                ushort h = HalfPrecision.ToBits(values[i]);
                bytes[2 * i] = (byte)(h & 0xff);
                bytes[2 * i + 1] = (byte)(h >> 8);
            }
            var tex = new Texture2D(nx, ny, format, false, true) { filterMode = filter, wrapMode = TextureWrapMode.Clamp };
            tex.LoadRawTextureData(bytes);
            tex.Apply(false, false);
            return tex;
        }
    }
}
