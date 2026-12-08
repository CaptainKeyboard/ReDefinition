using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 package P05: the minimal F4 march + one-depth composite on P03's PAINTED STUB I1 ("stub", scaffolding only; never acceptance /
    // T1 / T0 / M2), FLAT LIGHT STAND-IN (constant J; P06 adds the stand-in light). Product code: CloudMarch.cginc,
    // ReDefinitionAtmospheresMarch.compute, ReDefinitionAtmospheresComposite.shader, src/Atmospheres/CloudRender (frame core, twins); the
    // field is P04's variant (i) + P04c's site lists. This scene is the host (P07 writes the game's).
    // Pipeline per frame at 1707 x 960 (D2): plain background (S0MarchBackground pass 0 / 1: Camera 00 depth + scaled-space depth) ->
    // merged distance R32F -> march (compute) -> d_c depth write -> composite into the Gamma ARGBHalf target -> contribution-weighted MV.
    // Measures at S0's poses (S0MarchPoses: orbit_nadir, limb, map): FT3 limb error (GPU two-float shell form vs the double limb; the naive
    // form beside it), FT3 static edge jitter (16 frames with a moving world origin, frame-core double path and a float path; STBN slice
    // fixed; the STBN-running case reported), MV vs double reprojection, the transparent probe against the depth write (orbit), cap hits,
    // samples per pixel, NaN/Inf canaries, GPU ms per pass (proxy timestamps, 300 frames after 30), and a PNG per pose (Output folder).
    // -mode scene -scene s0-march. Output lines p05.*.
    [WeatherScene("s0-march")]
    public sealed class S0MarchScene : WeatherSceneBase
    {
        private const int W = S0MarchPoses.Width, H = S0MarchPoses.Height;
        private const int Warm = 30, Timed = 300, JitterFrames = 16, TileSize = 128;
        // KSP's cameras as the G0 census dump has them: Camera 00 near / far (m), the scaled-space camera near / far (scaled units).
        private const float Near00 = 0.21f, Far00 = 750000f, NearScaled = 0.2f, FarScaled = 1e9f;
        private const float CoveredAlpha = 0.01f;   // (own value) "cloud-covered pixel" for the cap-hit share
        private static readonly Color SeaColour = new Color(0.06f, 0.16f, 0.30f, 1f);

        private ComputeShader march;
        private int kMarch, kDiag;
        private Material comp, bg;
        private RenderTexture colour, depth00, depthScaled, merged, cloud, stats, steps, diag, mv, mask, bgCopy, probe;
        private StubI1 stubField;
        private readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();

        public override IEnumerator Run()
        {
            march = Resources.Load<ComputeShader>("ReDefinitionAtmospheresMarch");
            Shader compShader = Shader.Find("Hidden/ReDefinition/AtmospheresComposite");
            Shader bgShader = Shader.Find("Hidden/ReDefinition/S0MarchBackground");
            ComputeShader siteCs = Resources.Load<ComputeShader>("ReDefinitionAtmospheresSiteLists");
            bool ready = march != null && compShader != null && compShader.isSupported && bgShader != null && bgShader.isSupported && siteCs != null;
            Sink.Flag("p05.shaders_loaded", ready);
            bool timers = WeatherGpuTimer.Start();
            Sink.Flag("p05.timers_available", timers);
            if (!ready) yield break;
            kMarch = march.FindKernel("March");
            kDiag = march.FindKernel("ShellDiag");
            comp = new Material(compShader);
            bg = new Material(bgShader);

            // ---------------------------------------------------------------- field: P03's stub, P04's variant (i), P04c's lists
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
            ProceduralField field = ProceduralField.ForStub(stub, TileSize, 16384, 20000, 0x50345030u);
            ActivationTable table = ActivationTable.Build(CumulusPopulation.Standard, 0x7a1b1e5U, CumulusField.GroupCu, 800, 1);
            float spacing = CumulusPopulation.Standard.SpacingM(sheet);
            Sink.Info("p05.field_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER stub I1 (" + StubI1.Label + "): " + StubPlace.ViewDataLine);
            Debug.Log("WEATHERPLAYER p05 light: FLAT STAND-IN J (constant), no light model (P06 adds it)");

            watch.Reset();
            watch.Start();
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            Sink.Info("p05.stbn_build_s", watch.Elapsed.TotalSeconds);
            Texture3D stbn = StbnTexture(noise);
            yield return Frames(1);

            Texture2DArray keyA = BindField(march, kMarch, field);
            var q = new ComputeBuffer(table.Q.Length, 4);
            q.SetData(table.Q);
            FieldMaps maps = field.Maps;
            SiteListLayout layout = SiteListLayout.Covering(maps.OriginXM, maps.OriginYM, maps.OriginXM + maps.Nx * maps.TexelM,
                maps.OriginYM + maps.Ny * maps.TexelM, spacing);
            SiteRecordMap rec03 = maps.SiteRecords(Genus.Cu);
            var lists = new S0FieldQueryCostScene.GpuSiteLists(siteCs, layout, q, keyA, new Vector4(maps.OriginXM, maps.OriginYM, rec03.InvTexel, (int)Genus.Cu),
                new Vector4(maps.Nx, maps.Ny, 1f / (maps.TexelM * maps.Nx), 1f / (maps.TexelM * maps.Ny)), spacing, StubI1.Seed);
            uint entries = lists.BuildNow();
            Sink.Info("p05.site_entries", entries);
            float gx, gy, gnx, gny;
            layout.Grid(out gx, out gy, out gnx, out gny);
            march.SetBuffer(kMarch, "_SiteEntries", lists.Entries);
            march.SetBuffer(kMarch, "_SiteHeads", lists.Heads);
            march.SetVector("_MarchSiteGrid", new Vector4(gx, gy, gnx, gny));
            march.SetVector("_MarchSites", new Vector4(0f, 0f, spacing, 0f));
            march.SetTexture(kMarch, "_MarchStbn", stbn);
            march.SetVector("_MarchMeasure", Vector4.zero);
            march.SetVector("_MarchStbnSize", new Vector4(noise.Size, noise.Size, noise.Slices, 0f));

            // The occupied region (ColumnBounds stand-in): altitude range of the painted genera, bounding sphere of the painted map region.
            PlaceFrame place = S0MarchPoses.Place;
            double bottom = Math.Min(stub.Cu.BaseM, stub.Sc.BaseM), top = Math.Max(stub.Cu.TopM, stub.Sc.TopM);
            double cx = maps.OriginXM + 0.5 * maps.Nx * maps.TexelM, cy = maps.OriginYM + 0.5 * maps.Ny * maps.TexelM;
            double clat, clon;
            StubPlace.FromLocal(cx, cy, out clat, out clon);
            double radius = Math.Sqrt(Math.Pow(0.5 * maps.Nx * maps.TexelM, 2) + Math.Pow(0.5 * maps.Ny * maps.TexelM, 2)) + 1000.0;
            var region = new OccupiedRegion(bottom, top, place.Point(clat, clon, 0.5 * (bottom + top)), radius, stub.HEffM);
            stubField = stub;
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            var settings = new MarchSettings();
            Sink.Info("p05.region.bottom_m", bottom);
            Sink.Info("p05.region.top_m", top);
            Sink.Info("p05.region.radius_m", radius);
            Sink.Info("p05.lv_m", lv);
            Sink.Info("p05.n_max", settings.NMax);

            CreateTargets();
            comp.SetTexture("_Depth00", depth00);
            comp.SetTexture("_DepthScaled", depthScaled);
            comp.SetTexture("_MergedDistance", merged);
            comp.SetTexture("_CloudColour", cloud);
            comp.SetTexture("_CloudStats", stats);
            comp.SetTexture("_Background", bgCopy);
            comp.SetTexture("_Final", colour);
            comp.SetVector("_MvRule", new Vector4(MotionVectorRule.FeaturelessGradient, MotionVectorRule.DifferPx, MotionVectorRule.AMin, 0f));
            comp.SetVector("_CloudVelocity", Vector4.zero);
            foreach (Material m in new[] { comp, bg })
            {
                m.SetVector("_Depth00Range", new Vector4(Near00, Far00, 0f, 0f));
                m.SetVector("_DepthScaledRange", new Vector4(NearScaled, FarScaled, (float)MarchCamera.ScaledSpaceFactor, 0f));
            }
            bg.SetVector("_Sea", SeaColour);
            bg.SetVector("_Space", new Vector4(0f, 0f, 0f, 1f));
            march.SetTexture(kMarch, "_MarchDistance", merged);
            march.SetTexture(kMarch, "_MarchColour", cloud);
            march.SetTexture(kMarch, "_MarchStats", stats);
            march.SetTexture(kMarch, "_MarchSteps", steps);
            march.SetTexture(kDiag, "_MarchDiag", diag);

            foreach (string pose in S0MarchPoses.Names)
            {
                // A failure in one pose (e.g. a GPU timeout) is logged and the next pose runs.
                IEnumerator p = Pose(pose, place, region, settings, lv);
                while (true)
                {
                    bool more;
                    try
                    {
                        more = p.MoveNext();
                    }
                    catch (Exception e)
                    {
                        Sink.Flag("p05." + pose + ".completed", false);
                        Debug.Log("WEATHERPLAYER p05 pose " + pose + " failed: " + e);
                        break;
                    }
                    if (!more)
                    {
                        Sink.Flag("p05." + pose + ".completed", true);
                        break;
                    }
                    yield return p.Current;
                }
            }

            lists.Dispose();
            q.Release();
            foreach (UnityEngine.Object o in owned) UnityEngine.Object.Destroy(o);
            Sink.Flag("p05.run_completed", true);
        }

        private IEnumerator Pose(string name, PlaceFrame place, OccupiedRegion region, MarchSettings settings, float lv)
        {
            string key = "p05." + name;
            MarchCamera cam = S0MarchPoses.Pose(name, region.TopM);
            MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, settings, lv, 0);
            Sink.Info(key + ".shell_bottom_m", k.ShellBottomM);
            Sink.Info(key + ".shell_top_m", k.ShellTopM);
            Sink.Info(key + ".theta_disp", k.Footprint[0]);
            Sink.Info(key + ".h_cell_m", k.Step[2]);
            Upload(k);
            Upload(k, k);

            // ---------------------------------------------------------------- FT3 limb error (shell-top sphere)
            {
                var cmd = new CommandBuffer { name = "p05 diag" };
                cmd.DispatchCompute(march, kDiag, (W + 7) / 8, (H + 7) / 8, 1);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                float[] dg = Read(diag, TextureFormat.RGBAFloat);
                double rTop = place.RadiusM + k.ShellTopM;
                LimbErrors(key, cam, dg, rTop);
            }

            // ---------------------------------------------------------------- the frame: picture, stats, canaries
            RunFrame(k, true);
            float[] st = Read(stats, TextureFormat.RGBAFloat);
            float[] cl = Read(cloud, TextureFormat.RGBAFloat);
            float[] fin = Read(colour, TextureFormat.RGBAFloat);
            Stats(key, st, cl, fin);
            StepLog(key, st, cl, Read(steps, TextureFormat.RGBAFloat));
            Canaries(key, st, Read(mv, TextureFormat.RGFloat), Read(mask, TextureFormat.RFloat));
            DeckInterior(key, cam, place, cl);
            WritePng(fin, "p05-stub-" + name + ".png");

            // ---------------------------------------------------------------- transparent probe against the depth write (orbit: d_c < Camera 00 far)
            if (name == "orbit_nadir") ProbeCheck(key, cam, cl, st);

            // ---------------------------------------------------------------- FT3 static edge jitter
            Jitter(key, cam, place, region, settings, lv);

            // ---------------------------------------------------------------- MV vs double reprojection
            {
                const double dt = 1.0 / 60.0;
                MarchCamera prev = S0MarchPoses.Previous(name, cam, dt);
                MarchConstants kp = MarchConstants.Build(prev, S0MarchPoses.DisplayHeight, place, region, settings, lv, 0);
                Upload(k);
                Upload(k, kp, cam.Position - prev.Position, dt);
                RunFrame(k, true);
                MvCheck(key, cam, prev, Read(mv, TextureFormat.RGFloat), Read(stats, TextureFormat.RGBAFloat), Read(cloud, TextureFormat.RGBAFloat),
                    Read(merged, TextureFormat.RFloat), Read(colour, TextureFormat.RGBAFloat), Read(bgCopy, TextureFormat.RGBAFloat));
                Upload(k, k);
            }

            // ---------------------------------------------------------------- GPU ms per pass (static camera, STBN slice per frame)
            // Cell "no_sites" first (measurement switch: the Cu site query off; the cost split for the lever rows), then "full" (product);
            // at orbit also "full_hcell_max_w" (measurement switch: run 2's withdrawn h_cell = max(shell / 4, w), the one factor that
            // separates the 1.60 -> 1.95 ms rise). Per cell one frame's samples, re-queries and binding bounds are logged first.
            var cellList = new List<string> { "no_sites", "full" };
            if (name == "orbit_nadir") cellList.Add("full_hcell_max_w");
            foreach (string cell in cellList)
            {
                if (!WeatherGpuTimer.Available) break;
                march.SetVector("_MarchMeasure", new Vector4(cell == "no_sites" ? 1f : 0f, cell == "full_hcell_max_w" ? 1f : 0f, 0f, 0f));
                string tk = key + "." + cell;
                RunFrame(k, true);
                float[] cst = Read(stats, TextureFormat.RGBAFloat), ccl = Read(cloud, TextureFormat.RGBAFloat);
                StepLog(tk, cst, ccl, Read(steps, TextureFormat.RGBAFloat));
                var cmd = new CommandBuffer { name = "p05 timed" };
                Record(cmd, true);
                Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
                var seg = new float[8];
                var parts = new List<double>[5];
                for (int i = 0; i < 5; i++) parts[i] = new List<double>();
                for (int i = 0; i < Warm + 3 * Timed && parts[4].Count < Timed; i++)
                {
                    march.SetVector("_MarchLimits", new Vector4(k.Limits[0], k.Limits[1], k.Limits[2], i % SpatioTemporalBlueNoise.DefaultSlices));
                    yield return Frames(1);
                    float tot;
                    int frame;
                    if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < Warm) continue;
                    if (seg[1] < 0f || seg[2] < 0f || seg[3] < 0f || seg[4] < 0f) continue;
                    parts[0].Add(seg[1]);
                    parts[1].Add(seg[2]);
                    parts[2].Add(seg[3]);
                    parts[3].Add(seg[4]);
                    parts[4].Add(seg[1] + seg[2] + seg[3] + seg[4]);
                }
                Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
                cmd.Release();
                string[] names = { "merged_distance", "march", "depth_write", "composite_mv", "total" };
                for (int i = 0; i < 5; i++)
                {
                    parts[i].Sort();
                    Sink.Info(tk + ".ms." + names[i] + ".frames", parts[i].Count);
                    Sink.Info(tk + ".ms." + names[i] + ".median", parts[i].Count > 0 ? parts[i][parts[i].Count / 2] : double.NaN);
                    Sink.Info(tk + ".ms." + names[i] + ".p99", parts[i].Count > 0 ? parts[i][Math.Min(parts[i].Count - 1, (int)(parts[i].Count * 0.99))] : double.NaN);
                }
                march.SetVector("_MarchLimits", new Vector4(k.Limits[0], k.Limits[1], k.Limits[2], 0f));
            }
            march.SetVector("_MarchMeasure", Vector4.zero);
        }

        // ---------------------------------------------------------------- pipeline

        private void Draw(CommandBuffer cmd, Material m, int pass)
        {
            cmd.DrawProcedural(Matrix4x4.identity, m, pass, MeshTopology.Triangles, 3, 1);
        }

        private void Record(CommandBuffer cmd, bool timed)
        {
            cmd.SetRenderTarget(colour, depth00);
            Draw(cmd, bg, 0);
            cmd.SetRenderTarget(colour, depthScaled);
            Draw(cmd, bg, 1);
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
            cmd.SetRenderTarget(merged);
            Draw(cmd, comp, 0);
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
            cmd.DispatchCompute(march, kMarch, (W + 7) / 8, (H + 7) / 8, 1);
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabComposited);
            cmd.SetRenderTarget(colour, depth00);
            Draw(cmd, comp, 1);
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioStart);
            cmd.CopyTexture(colour, bgCopy);
            cmd.SetRenderTarget(colour);
            Draw(cmd, comp, 2);
            cmd.SetRenderTarget(new RenderTargetIdentifier[] { mv, mask }, mv);
            Draw(cmd, comp, 3);
            if (timed) WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.PraecipitatioEnd);
        }

        private void RunFrame(MarchConstants k, bool unused)
        {
            var cmd = new CommandBuffer { name = "p05 frame" };
            Record(cmd, false);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Release();
        }

        private static Vector4 V(float[] a)
        {
            return new Vector4(a[0], a[1], a[2], a[3]);
        }

        // The march constants into the compute shader and (as globals) into the composite and background materials.
        private void Upload(MarchConstants k)
        {
            var pairs = new[]
            {
                new KeyValuePair<string, float[]>("_MarchCamHi", k.CamHi), new KeyValuePair<string, float[]>("_MarchCamLo", k.CamLo),
                new KeyValuePair<string, float[]>("_MarchCamFwd", k.CamFwd), new KeyValuePair<string, float[]>("_MarchCamRight", k.CamRight),
                new KeyValuePair<string, float[]>("_MarchCamUp", k.CamUp), new KeyValuePair<string, float[]>("_MarchTarget", k.Target),
                new KeyValuePair<string, float[]>("_MarchShellC", k.ShellC), new KeyValuePair<string, float[]>("_MarchShellR", k.ShellR),
                new KeyValuePair<string, float[]>("_MarchPlaceE", k.PlaceE), new KeyValuePair<string, float[]>("_MarchPlaceN", k.PlaceN),
                new KeyValuePair<string, float[]>("_MarchPlaceU", k.PlaceU), new KeyValuePair<string, float[]>("_MarchPlaceA", k.PlaceA),
                new KeyValuePair<string, float[]>("_MarchPlaceP", k.PlaceP), new KeyValuePair<string, float[]>("_MarchPlaceLat", k.PlaceLat),
                new KeyValuePair<string, float[]>("_MarchBounds", k.Bounds), new KeyValuePair<string, float[]>("_MarchFootprint", k.Footprint),
                new KeyValuePair<string, float[]>("_MarchStep", k.Step), new KeyValuePair<string, float[]>("_MarchLimits", k.Limits),
                new KeyValuePair<string, float[]>("_MarchLight", k.Light), new KeyValuePair<string, float[]>("_MarchOverlap", k.Overlap),
            };
            foreach (KeyValuePair<string, float[]> p in pairs)
            {
                march.SetVector(p.Key, V(p.Value));
                comp.SetVector(p.Key, V(p.Value));
                bg.SetVector(p.Key, V(p.Value));
            }
        }

        // The previous unjittered camera for the MV pass (static: the same camera, dt 0).
        private void Upload(MarchConstants now, MarchConstants prev, Double3 delta = default(Double3), double dt = 0.0)
        {
            comp.SetVector("_PrevFwd", V(prev.CamFwd));
            comp.SetVector("_PrevRight", V(prev.CamRight));
            comp.SetVector("_PrevUp", V(prev.CamUp));
            comp.SetVector("_PrevDelta", new Vector4((float)delta.X, (float)delta.Y, (float)delta.Z, (float)dt));
        }

        private void CreateTargets()
        {
            colour = Rt(RenderTextureFormat.ARGBHalf, false, "p05 target (Gamma ARGBHalf)");
            depth00 = new RenderTexture(W, H, 32, RenderTextureFormat.Depth) { name = "p05 camera 00 depth" };
            depth00.Create();
            depthScaled = new RenderTexture(W, H, 32, RenderTextureFormat.Depth) { name = "p05 scaled depth" };
            depthScaled.Create();
            merged = Rt(RenderTextureFormat.RFloat, false, "p05 merged distance R32F");
            cloud = Rt(RenderTextureFormat.ARGBHalf, true, "p05 march colour");
            stats = Rt(RenderTextureFormat.ARGBFloat, true, "p05 march stats");
            steps = Rt(RenderTextureFormat.ARGBFloat, true, "p05 march step bounds");
            diag = Rt(RenderTextureFormat.ARGBFloat, true, "p05 shell diag");
            mv = Rt(RenderTextureFormat.RGHalf, false, "p05 motion vectors");
            mask = Rt(RenderTextureFormat.R8, false, "p05 mask");
            bgCopy = Rt(RenderTextureFormat.ARGBHalf, false, "p05 background copy");
            probe = Rt(RenderTextureFormat.R8, false, "p05 probe");
            foreach (RenderTexture r in new[] { colour, depth00, depthScaled, merged, cloud, stats, steps, diag, mv, mask, bgCopy, probe }) owned.Add(r);
        }

        private static RenderTexture Rt(RenderTextureFormat f, bool random, string name)
        {
            var r = new RenderTexture(W, H, 0, f, RenderTextureReadWrite.Linear) { name = name, enableRandomWrite = random, filterMode = FilterMode.Point };
            r.Create();
            return r;
        }

        private static float[] Read(RenderTexture rt, TextureFormat f)
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, f);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("readback failed: " + rt.name);
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        private Texture3D StbnTexture(SpatioTemporalBlueNoise n)
        {
            Texture3D tex;
            if (SystemInfo.SupportsTextureFormat(TextureFormat.R16))
            {
                tex = new Texture3D(n.Size, n.Size, n.Slices, TextureFormat.R16, false);
                tex.SetPixelData(n.ToR16Bytes(), 0);
                Sink.Info("p05.stbn_format_r16", 1);
            }
            else
            {
                tex = new Texture3D(n.Size, n.Size, n.Slices, TextureFormat.RFloat, false);
                tex.SetPixelData(n.Values, 0);
                Sink.Info("p05.stbn_format_r16", 0);
            }
            tex.filterMode = FilterMode.Point;
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.Apply(false, true);
            owned.Add(tex);
            Sink.Info("p05.stbn_bytes", (double)n.Size * n.Size * n.Slices * (SystemInfo.SupportsTextureFormat(TextureFormat.R16) ? 2 : 4));
            return tex;
        }

        // P04's upload (S0FieldQueryCostScene.Bind) for a compute kernel.
        private Texture2DArray BindField(ComputeShader cs, int kernel, ProceduralField f)
        {
            TextureOctaves o = f.Octaves;
            cs.SetTexture(kernel, "_FqTileCoarse", S0FieldQueryCostScene.Tile(o.Coarse, owned));
            cs.SetTexture(kernel, "_FqTileFine", S0FieldQueryCostScene.Tile(o.Fine, owned));
            FieldMaps m = f.Maps;
            Texture2DArray keyA = S0FieldQueryCostScene.MapArray(m.KeyA, m.Nx, m.Ny, owned);
            cs.SetTexture(kernel, "_FqKeyA", keyA);
            cs.SetTexture(kernel, "_FqKeyB", S0FieldQueryCostScene.MapArray(m.KeyB, m.Nx, m.Ny, owned));
            cs.SetTexture(kernel, "_FqType", S0FieldQueryCostScene.MapArray(m.Type, m.Nx, m.Ny, owned));
            Texture2D part = S0FieldQueryCostScene.Raw(m.Partition, m.Nx, m.Ny, TextureFormat.RGHalf, FilterMode.Point);
            owned.Add(part);
            cs.SetTexture(kernel, "_FqPartition", part);
            Texture2D knee = S0FieldQueryCostScene.Raw(f.Knee.Rgba, KneeTable.Columns, KneeTable.Rows, TextureFormat.RGBAHalf, FilterMode.Bilinear);
            owned.Add(knee);
            cs.SetTexture(kernel, "_FqKnee", knee);
            cs.SetVector("_FqMap", new Vector4(m.OriginXM, m.OriginYM, 1f / m.TexelM, 0f));
            cs.SetVector("_FqMapSize", new Vector4(m.Nx, m.Ny, 1f / (m.TexelM * m.Nx), 1f / (m.TexelM * m.Ny)));
            cs.SetVector("_FqTile", new Vector4(1f / o.CoarsePeriodM, 1f / o.FinePeriodM, 1f / o.CoarseCellM, 1f / o.FineCellM));
            cs.SetVector("_FqTileLevels", new Vector4(o.Coarse.Levels - 1, o.Fine.Levels - 1, 0f, 0f));
            cs.SetVector("_FqScaleC", S0FieldQueryCostScene.V(o.Coarse.Scale));
            cs.SetVector("_FqBiasC", S0FieldQueryCostScene.V(o.Coarse.Bias));
            cs.SetVector("_FqScaleF", S0FieldQueryCostScene.V(o.Fine.Scale));
            cs.SetVector("_FqBiasF", S0FieldQueryCostScene.V(o.Fine.Bias));
            cs.SetVectorArray("_FqVarC", S0FieldQueryCostScene.Variances(o.Coarse.MipVariance, o.Coarse.Levels));
            cs.SetVectorArray("_FqVarF", S0FieldQueryCostScene.Variances(o.Fine.MipVariance, o.Fine.Levels));
            cs.SetVectorArray("_FqCovC", S0FieldQueryCostScene.Variances(o.Coarse.MipCovariance, o.Coarse.Levels));
            cs.SetVectorArray("_FqCovF", S0FieldQueryCostScene.Variances(o.Fine.MipCovariance, o.Fine.Levels));
            cs.SetVectorArray("_FqMeanC", S0FieldQueryCostScene.Variances(o.Coarse.MeanOffset, o.Coarse.Levels));
            cs.SetVectorArray("_FqMeanF", S0FieldQueryCostScene.Variances(o.Fine.MeanOffset, o.Fine.Levels));
            FieldMotion st = FieldMotion.Static;
            float norm = 1f / Mathf.Sqrt(Mathf.Max(st.WA * st.WA + st.WB * st.WB, 1e-12f));
            cs.SetVector("_FqPhaseA", new Vector4(st.DAx, st.DAy, st.DAz, st.WA * norm));
            cs.SetVector("_FqShiftA", new Vector4(st.ShiftAx, st.ShiftAy, st.ShiftAz, 0f));
            cs.SetVector("_FqPhaseB", new Vector4(st.DBx, st.DBy, st.DBz, st.WB * norm));
            cs.SetVector("_FqShiftB", new Vector4(st.ShiftBx, st.ShiftBy, st.ShiftBz, 0f));
            cs.SetVector("_FqKeyOffsets", new Vector4(st.KeyAx, st.KeyAy, st.KeyBx, st.KeyBy));
            cs.SetVector("_FqKeyWeight", new Vector4(st.KeyW, 0f, 0f, 0f));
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
            cs.SetVectorArray("_FqAmpC", ampC);
            cs.SetVectorArray("_FqAmpF", ampF);
            cs.SetVectorArray("_FqGenus", gen);
            cs.SetVector("_FqKneeCoord", new Vector4(KneeTable.XRange, KneeTable.UMax, KneeTable.Columns, KneeTable.Rows));
            cs.SetVector("_FqVertical", new Vector4(f.Query.VerticalFilterMaxM, f.Query.GroundM, 0f, 0f));
            Sink.Info("p05.fq_vertical_max_m", f.Query.VerticalFilterMaxM);
            Sink.Info("p05.fq_ground_m", f.Query.GroundM);
            return keyA;
        }

        // ---------------------------------------------------------------- measurements

        // FT3 limb: per column, the sub-pixel row where r - |q| changes sign (linear between the two pixel centres), against the exact double
        // limb (LimbReference), for the march's two-float form (x) and the naive one-float form (y).
        private void LimbErrors(string key, MarchCamera cam, float[] dg, double r)
        {
            for (int form = 0; form < 2; form++)
            {
                var errs = new List<double>();
                for (int x = 0; x < W; x++)
                {
                    for (int y = 0; y + 1 < H; y++)
                    {
                        float f0 = dg[(y * W + x) * 4 + form], f1 = dg[((y + 1) * W + x) * 4 + form];
                        if (f0 == 0f || f1 == 0f || Math.Sign(f0) == Math.Sign(f1)) continue;
                        double yG = y + 0.5 + f0 / (double)(f0 - f1);
                        double yR = LimbReference.CrossingRow(cam, x + 0.5, y - 1.0, y + 2.0, r);
                        if (!double.IsNaN(yR)) errs.Add(Math.Abs(yG - yR));
                    }
                }
                errs.Sort();
                string k = key + ".ft3.limb." + (form == 0 ? "two_float" : "naive_float");
                Sink.Info(k + ".crossings", errs.Count);
                Sink.Info(k + ".max_px", errs.Count > 0 ? errs[errs.Count - 1] : double.NaN);
                Sink.Info(k + ".p99_px", errs.Count > 0 ? errs[Math.Min(errs.Count - 1, (int)(errs.Count * 0.99))] : double.NaN);
                Sink.Info(k + ".median_px", errs.Count > 0 ? errs[errs.Count / 2] : double.NaN);
            }
        }

        private void Stats(string key, float[] st, float[] cl, float[] fin)
        {
            int covered = 0, capped = 0, cappedAll = 0, marched = 0, nonFinite = 0, entered = 0;
            var samples = new List<double>();
            var samplesAll = new List<double>();
            double alphaSum = 0;
            for (int i = 0; i < W * H; i++)
            {
                float a = cl[i * 4 + 3], n = st[i * 4 + 1], cap = st[i * 4 + 2];
                for (int c = 0; c < 4; c++)
                {
                    if (float.IsNaN(cl[i * 4 + c]) || float.IsInfinity(cl[i * 4 + c]) || float.IsNaN(st[i * 4 + c]) || float.IsNaN(fin[i * 4 + c]) ||
                        float.IsInfinity(fin[i * 4 + c]))
                        nonFinite++;
                }
                if (n > 0f)
                {
                    marched++;
                    samplesAll.Add(n);
                    if (cap > 0f) cappedAll++;
                }
                if (st[i * 4 + 3] > 0f) entered++;
                alphaSum += a;
                if (a < CoveredAlpha) continue;
                covered++;
                samples.Add(n);
                if (cap > 0f) capped++;
            }
            samples.Sort();
            samplesAll.Sort();
            Sink.Info(key + ".pixels_marched", marched);
            Sink.Info(key + ".pixels_cloud_covered", covered);
            Sink.Info(key + ".pixels_entered", entered);
            Sink.Info(key + ".alpha_mean_screen", alphaSum / (W * H));
            Sink.Info(key + ".cap_hits_covered", capped);
            Sink.Info(key + ".cap_hit_share_covered", covered > 0 ? capped / (double)covered : 0.0);
            Sink.Info(key + ".cap_hits_marched", cappedAll);
            Sink.Info(key + ".samples_covered_mean", Mean(samples));
            Sink.Info(key + ".samples_covered_p99", Pct(samples, 0.99));
            Sink.Info(key + ".samples_marched_mean", Mean(samplesAll));
            Sink.Info(key + ".samples_marched_p99", Pct(samplesAll, 0.99));
            Sink.Info(key + ".samples_marched_max", samplesAll.Count > 0 ? samplesAll[samplesAll.Count - 1] : 0.0);
            Sink.Info(key + ".samples_per_screen_pixel", Sum(samplesAll) / (W * H));
            Sink.Info(key + ".canary_non_finite", nonFinite);
        }

        // Per frame over the marched pixels and over the cloud-covered ones: samples, re-queries, steps, and the share of steps whose
        // length the opacity bound (a), the footprint bound (b), the vertical bound (c) or the floor / segment end set (R4).
        private void StepLog(string key, float[] st, float[] cl, float[] sb)
        {
            for (int set = 0; set < 2; set++)
            {
                double px = 0, samples = 0, req = 0, nA = 0, nB = 0, nC = 0, nSteps = 0;
                for (int i = 0; i < W * H; i++)
                {
                    float n = st[i * 4 + 1];
                    if (!(n > 0f)) continue;
                    if (set == 1 && cl[i * 4 + 3] < CoveredAlpha) continue;
                    px++;
                    samples += n;
                    req += sb[i * 4];
                    nA += sb[i * 4 + 1];
                    nB += sb[i * 4 + 2];
                    nC += sb[i * 4 + 3];
                    nSteps += n - sb[i * 4] - st[i * 4 + 2];   // samples minus re-queries minus the cap's remainder step
                }
                string k = key + ".steps." + (set == 0 ? "marched" : "covered");
                Sink.Info(k + ".pixels", px);
                Sink.Info(k + ".samples_mean", px > 0 ? samples / px : 0.0);
                Sink.Info(k + ".requeries_mean", px > 0 ? req / px : 0.0);
                Sink.Info(k + ".steps_mean", px > 0 ? nSteps / px : 0.0);
                Sink.Info(k + ".share_a", nSteps > 0 ? nA / nSteps : 0.0);
                Sink.Info(k + ".share_b", nSteps > 0 ? nB / nSteps : 0.0);
                Sink.Info(k + ".share_c", nSteps > 0 ? nC / nSteps : 0.0);
                Sink.Info(k + ".share_floor_or_end", nSteps > 0 ? (nSteps - nA - nB - nC) / nSteps : 0.0);
            }
        }

        // NaN / Inf over the stats (all four channels), the MV and the mask targets (R6).
        private void Canaries(string key, float[] st, float[] mvs, float[] mk)
        {
            int bad = 0;
            foreach (float v in st) if (float.IsNaN(v) || float.IsInfinity(v)) bad++;
            Sink.Info(key + ".canary_non_finite_stats", bad);
            bad = 0;
            foreach (float v in mvs) if (float.IsNaN(v) || float.IsInfinity(v)) bad++;
            Sink.Info(key + ".canary_non_finite_mv", bad);
            bad = 0;
            foreach (float v in mk) if (float.IsNaN(v) || float.IsInfinity(v)) bad++;
            Sink.Info(key + ".canary_non_finite_mask", bad);
        }

        // D3-P05 test on the GPU: pixels whose internal footprint (theta_int t, stretched by 1 / |cos zenith| along the view) lies wholly
        // inside the closed deck patch (x 0..20 km, y -10..10 km at the deck's mid height): alpha must be >= 0.95 (as near).
        private void DeckInterior(string key, MarchCamera cam, PlaceFrame place, float[] cl)
        {
            double zMid = 0.5 * (stubField.Sc.BaseM + stubField.Sc.TopM), r = place.RadiusM + zMid;
            int count = 0, below = 0;
            double minA = 1.0, sumA = 0.0;
            for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                Double3 d = cam.Ray(x + 0.5, y + 0.5);
                double b = Double3.Dot(cam.Position, d), c = Double3.Dot(cam.Position, cam.Position) - r * r, disc = b * b - c;
                if (disc < 0) continue;
                double t = -b - Math.Sqrt(disc);
                if (t <= 0) continue;
                Double3 p = cam.Position + d * t;
                double cx, cy, cz;
                place.Chart(p, out cx, out cy, out cz);
                double cosZ = Math.Abs(Double3.Dot(d, p.Normalized));
                double half = 0.5 * cam.ThetaInternal * t / Math.Max(cosZ, 1e-3);
                if (cx < half || cx > StubI1.PatchSideM - half || Math.Abs(cy) > 0.5 * StubI1.PatchSideM - half) continue;
                double a = cl[(y * W + x) * 4 + 3];
                count++;
                sumA += a;
                minA = Math.Min(minA, a);
                if (a < 0.95) below++;
            }
            Sink.Info(key + ".deck_interior.pixels", count);
            Sink.Info(key + ".deck_interior.alpha_min", count > 0 ? minA : double.NaN);
            Sink.Info(key + ".deck_interior.alpha_mean", count > 0 ? sumA / count : double.NaN);
            Sink.Info(key + ".deck_interior.pixels_below_0.95", below);
        }

        private static double Mean(List<double> v)
        {
            return v.Count > 0 ? Sum(v) / v.Count : 0.0;
        }

        private static double Sum(List<double> v)
        {
            double s = 0;
            foreach (double x in v) s += x;
            return s;
        }

        private static double Pct(List<double> sorted, double p)
        {
            return sorted.Count > 0 ? sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * p))] : 0.0;
        }

        private void WritePng(float[] rgba, string file)
        {
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false, true);
            var px = new Color32[W * H];
            for (int i = 0; i < W * H; i++)
            {
                px[i] = new Color32(B(rgba[i * 4]), B(rgba[i * 4 + 1]), B(rgba[i * 4 + 2]), 255);
            }
            tex.SetPixels32(px);
            tex.Apply();
            string path = Path.Combine(Output, file);
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
            Debug.Log("WEATHERPLAYER p05 picture (stub, no light yet): " + path);
        }

        private static byte B(float v)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }

        // The transparent probe after the depth write: at an eye depth between the cloud (d_c) and the sea it must be hidden where a >= 0.5
        // and drawn where a < 0.5; in front of the cloud it must be drawn everywhere.
        private void ProbeCheck(string key, MarchCamera cam, float[] cl, float[] st)
        {
            // Eye depths of the opaque cloud pixels.
            var dcs = new List<double>();
            for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                if (cl[i * 4 + 3] >= 0.5f) dcs.Add(st[i * 4] * Double3.Dot(cam.Ray(x + 0.5, y + 0.5), cam.Forward));
            }
            dcs.Sort();
            if (dcs.Count == 0)
            {
                Sink.Info(key + ".probe.cloud_pixels", 0);
                return;
            }
            // "behind": between the median cloud and the median sea eye depth over the cloud pixels (discriminating where the sea lies behind
            // the probe and the cloud in front of it; counted separately).
            float[] mergedFirst = Read(merged, TextureFormat.RFloat);
            var seas = new List<double>();
            for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                if (cl[i * 4 + 3] >= 0.5f) seas.Add(mergedFirst[i] * Double3.Dot(cam.Ray(x + 0.5, y + 0.5), cam.Forward));
            }
            seas.Sort();
            double behind = 0.5 * (dcs[dcs.Count / 2] + seas[seas.Count / 2]);
            double front = 0.5 * dcs[0];
            foreach (var probeCase in new[] { new KeyValuePair<string, double>("behind", behind), new KeyValuePair<string, double>("front", front) })
            {
                var cmd = new CommandBuffer { name = "p05 probe" };
                Record(cmd, false);
                cmd.SetRenderTarget(probe, depth00);
                cmd.ClearRenderTarget(false, true, Color.clear);
                bg.SetVector("_Probe", new Vector4((float)probeCase.Value, 0f, 0f, 0f));
                Draw(cmd, bg, 2);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                float[] pr = Read(probe, TextureFormat.RFloat);
                float[] mergedNow = Read(merged, TextureFormat.RFloat);
                int overCloud = 0, cloudPx = 0, hiddenClear = 0, clearPx = 0, discriminating = 0, discriminatingWrong = 0;
                for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    Double3 d = cam.Ray(x + 0.5, y + 0.5);
                    double cosF = Double3.Dot(d, cam.Forward);
                    double zProbe = probeCase.Value;
                    double zScene = mergedNow[i] * cosF;
                    bool drawn = pr[i] > 0.5f;
                    if (cl[i * 4 + 3] >= 0.5f)
                    {
                        cloudPx++;
                        bool shouldDraw = zProbe <= st[i * 4] * cosF;
                        if (drawn != shouldDraw) overCloud++;
                        if (!shouldDraw && zScene > zProbe * 1.0001)
                        {
                            // Only the cloud's depth write can hide the probe here.
                            discriminating++;
                            if (drawn) discriminatingWrong++;
                        }
                    }
                    else if (zScene > zProbe * 1.0001)
                    {
                        clearPx++;
                        if (!drawn) hiddenClear++;
                    }
                }
                string k = key + ".probe." + probeCase.Key;
                Sink.Info(k + ".eye_depth_m", probeCase.Value);
                Sink.Info(k + ".cloud_pixels", cloudPx);
                Sink.Info(k + ".cloud_pixels_wrong", overCloud);
                Sink.Info(k + ".cloud_pixels_sea_behind_probe_behind_cloud", discriminating);
                Sink.Info(k + ".cloud_pixels_sea_behind_probe_behind_cloud_wrong", discriminatingWrong);
                Sink.Info(k + ".clear_pixels_before_scene", clearPx);
                Sink.Info(k + ".clear_pixels_wrongly_hidden", hiddenClear);
            }
        }

        // FT3 static edge jitter: 16 frames, camera static to the body, the world origin moving (Krakensbane-type: the body's world position
        // moves by 2.2 km/s x 1/60 s per frame and wraps every 8 frames; the camera's world position stays near the origin). Path "frame_core":
        // body frame = camWorld - bodyWorld in double (MarchCamera.BodyFrameFromWorld); path "float_world": both world positions rounded to
        // float before the difference (what a float pipeline would see). STBN slice fixed at 0 (precision only); path "stbn_running" = the
        // frame-core path with the slice advancing (temporal sampling change, FT2's domain; reported only). Edges: a = 0.5 crossings along
        // rows and columns, sub-pixel by linear interpolation; jitter = |position(frame f) - position(frame 0)|.
        private void Jitter(string key, MarchCamera cam, PlaceFrame place, OccupiedRegion region, MarchSettings settings, float lv)
        {
            Double3 east = Double3.Cross(place.North, cam.Position.Normalized).Normalized;
            Double3 smallCam = new Double3(12.25, -3.5, 7.75);
            foreach (string path in new[] { "frame_core", "float_world", "stbn_running" })
            {
                float[] first = null;
                double[] limb0 = null;
                var errs = new List<double>();
                var limbErrs = new List<double>();
                double alphaMax = 0;
                int lost = 0, crossings0 = 0;
                for (int f = 0; f < JitterFrames; f++)
                {
                    // Camera and body move together in the world (camera static to the body); the body sits ~|o| from the origin.
                    Double3 shift = east * (-S0MarchPoses.OrbitSpeedMs / 60.0 * (f % 8));
                    Double3 camWorld = smallCam + shift;
                    Double3 bodyWorld = smallCam + shift - cam.Position;
                    Double3 body;
                    if (path == "float_world")
                    {
                        var cw = new Double3((float)camWorld.X, (float)camWorld.Y, (float)camWorld.Z);
                        var bw = new Double3((float)bodyWorld.X, (float)bodyWorld.Y, (float)bodyWorld.Z);
                        body = new Double3((float)(cw.X - bw.X), (float)(cw.Y - bw.Y), (float)(cw.Z - bw.Z));
                    }
                    else
                    {
                        body = MarchCamera.BodyFrameFromWorld(camWorld, bodyWorld);
                    }
                    MarchConstants kf = MarchConstants.Build(cam.At(body), S0MarchPoses.DisplayHeight, place, region, settings, lv,
                        path == "stbn_running" ? f % SpatioTemporalBlueNoise.DefaultSlices : 0);
                    Upload(kf);
                    Upload(kf, kf);
                    RunFrame(kf, true);
                    float[] cl = Read(cloud, TextureFormat.RGBAFloat);
                    // The shell-top limb the march bounds its rays with (ShellDiag, two-float form): the sub-pixel crossing row per column.
                    var dcmd = new CommandBuffer { name = "p05 diag jitter" };
                    dcmd.DispatchCompute(march, kDiag, (W + 7) / 8, (H + 7) / 8, 1);
                    Graphics.ExecuteCommandBuffer(dcmd);
                    dcmd.Release();
                    float[] dg = Read(diag, TextureFormat.RGBAFloat);
                    var limb = new double[W];
                    for (int x = 0; x < W; x++)
                    {
                        limb[x] = double.NaN;
                        for (int y = 0; y + 1 < H; y++)
                        {
                            float f0 = dg[(y * W + x) * 4], f1 = dg[((y + 1) * W + x) * 4];
                            if (f0 == 0f || f1 == 0f || Math.Sign(f0) == Math.Sign(f1)) continue;
                            limb[x] = y + 0.5 + f0 / (double)(f0 - f1);
                            break;
                        }
                    }
                    if (f == 0)
                    {
                        first = cl;
                        limb0 = limb;
                        continue;
                    }
                    for (int x = 0; x < W; x++)
                        if (!double.IsNaN(limb0[x]) && !double.IsNaN(limb[x])) limbErrs.Add(Math.Abs(limb[x] - limb0[x]));
                    for (int i = 0; i < W * H; i++)
                        if (first[i * 4 + 3] > 0f || cl[i * 4 + 3] > 0f) alphaMax = Math.Max(alphaMax, Math.Abs(cl[i * 4 + 3] - first[i * 4 + 3]));
                    for (int dir = 0; dir < 2; dir++)
                    {
                        int nOuter = dir == 0 ? H : W, nInner = dir == 0 ? W : H;
                        for (int o = 0; o < nOuter; o++)
                        for (int i = 0; i + 1 < nInner; i++)
                        {
                            int i0 = dir == 0 ? o * W + i : i * W + o, i1 = dir == 0 ? o * W + i + 1 : (i + 1) * W + o;
                            float a0 = first[i0 * 4 + 3] - 0.5f, a1 = first[i1 * 4 + 3] - 0.5f;
                            if (a0 * a1 >= 0f) continue;
                            if (f == 1) crossings0++;
                            float b0 = cl[i0 * 4 + 3] - 0.5f, b1 = cl[i1 * 4 + 3] - 0.5f;
                            if (b0 * b1 >= 0f)
                            {
                                lost++;
                                continue;
                            }
                            double p0 = i + a0 / (double)(a0 - a1), pf = i + b0 / (double)(b0 - b1);
                            errs.Add(Math.Abs(pf - p0));
                        }
                    }
                }
                errs.Sort();
                string k = key + ".ft3.jitter." + path;
                Sink.Info(k + ".edge_crossings_frame0", crossings0);
                Sink.Info(k + ".compared", errs.Count);
                Sink.Info(k + ".lost_crossings", lost);
                Sink.Info(k + ".max_px", errs.Count > 0 ? errs[errs.Count - 1] : 0.0);
                Sink.Info(k + ".p99_px", Pct(errs, 0.99));
                Sink.Info(k + ".median_px", Pct(errs, 0.5));
                limbErrs.Sort();
                Sink.Info(k + ".shell_limb_compared", limbErrs.Count);
                Sink.Info(k + ".shell_limb_max_px", limbErrs.Count > 0 ? limbErrs[limbErrs.Count - 1] : 0.0);
                Sink.Info(k + ".shell_limb_p99_px", Pct(limbErrs, 0.99));
                Sink.Info(k + ".alpha_abs_max", alphaMax);
            }
            MarchConstants k0 = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, settings, lv, 0);
            Upload(k0);
            Upload(k0, k0);
        }

        // GPU MV against the double reprojection of the vector the rule chose (cloud at d_c, or background at the merged distance / the
        // direction), per pixel; the rule's choice recomputed from the read-back a, s_c, background gradient.
        private void MvCheck(string key, MarchCamera cam, MarchCamera prev, float[] mvs, float[] st, float[] cl, float[] mg, float[] fin, float[] bgc)
        {
            var errs = new List<double>();
            int cloudChosen = 0, backChosen = 0, ruleMismatch = 0, nanErr = 0;
            for (int y = 0; y < H; y += 2)
            for (int x = 0; x < W; x += 2)
            {
                int i = y * W + x;
                float a = cl[i * 4 + 3];
                float lf = Luma(fin, i), lc = Luma(cl, i);
                float sc = lf > 1e-6f ? Mathf.Clamp01(lc / lf) : (a > 0f ? 1f : 0f);
                float l0 = Luma(bgc, y * W + Math.Max(x - 1, 0)), l1 = Luma(bgc, y * W + Math.Min(x + 1, W - 1));
                float l2 = Luma(bgc, Math.Max(y - 1, 0) * W + x), l3 = Luma(bgc, Math.Min(y + 1, H - 1) * W + x);
                float grad = 0.5f * Math.Max(Math.Abs(l1 - l0), Math.Abs(l3 - l2));
                bool noGeometry = mg[i] >= 0.5e30f;
                bool useCloud = a > 0f && MotionVectorRule.UseCloud(a, sc, noGeometry, grad);
                double t = useCloud ? st[i * 4] : mg[i];
                Double3 d = cam.Ray(x + 0.5, y + 0.5);
                double ex, ey, qx, qy;
                Double3 delta = cam.Position - prev.Position;
                if (t >= 0.5e30)
                {
                    cam.Project(d, out ex, out ey);
                    prev.Project(d, out qx, out qy);
                }
                else
                {
                    Double3 p = d * t;
                    cam.Project(p, out ex, out ey);
                    prev.Project(p + delta, out qx, out qy);
                }
                double gu = mvs[i * 2] * W, gv = mvs[i * 2 + 1] * H;
                double err = Math.Max(Math.Abs(gu - (ex - qx)), Math.Abs(gv - (ey - qy)));
                if (double.IsNaN(err) || double.IsInfinity(err))
                {
                    nanErr++;
                    continue;
                }
                errs.Add(err);
                if (useCloud) cloudChosen++;
                else backChosen++;
                if (err > 0.5) ruleMismatch++;
            }
            errs.Sort();
            Sink.Info(key + ".mv.pixels", errs.Count);
            Sink.Info(key + ".mv.cloud_vector_pixels", cloudChosen);
            Sink.Info(key + ".mv.background_vector_pixels", backChosen);
            Sink.Info(key + ".mv.max_err_px", errs.Count > 0 ? errs[errs.Count - 1] : double.NaN);
            Sink.Info(key + ".mv.p99_err_px", Pct(errs, 0.99));
            Sink.Info(key + ".mv.pixels_over_0.5px", ruleMismatch);
            Sink.Info(key + ".mv.pixels_non_finite", nanErr);
        }

        private static float Luma(float[] rgba, int i)
        {
            return 0.2126f * rgba[i * 4] + 0.7152f * rgba[i * 4 + 1] + 0.0722f * rgba[i * 4 + 2];
        }
    }
}
