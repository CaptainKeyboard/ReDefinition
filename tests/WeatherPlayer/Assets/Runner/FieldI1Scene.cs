using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 P20 THE FIELD READS THE GENERATOR'S I1, IN THE PLAYER (D-P20-3 item (1)): the game host's path without KSP. The product field as
    // the host builds it (FieldTables, the vertical map from P11's raster, -terrainDir), bound to the game host's renderer
    // (FieldHostRenderer, the bundle through the game's loader, -atmoBundle) and driven by its frame core (FieldHostFrame) in a world frame
    // turned as the game's (P07HostScene's World); the generator (GeneratorI1Host, natural weather, seed 0x5EED) runs at the scene's
    // WeatherUt and its I1 reaches the field through THE GAME'S FEED (FieldI1Feed: chunked AsyncGPUReadback, decode and FieldI1Reader on a
    // worker with the O3 blend, apply, FieldHostRenderer.UpdateWeather). Then:
    //   PICTURES at 1920 x 1080 (own target; the player window may be smaller) at every S0 view (S0Views.PoseIds: V5_stub_nadir,
    //     orbit_slant, limb far; flight_20km, flight_3km, low_above, ground_up, near_side near), each after the lay and FrameSettle frames
    //     at a fixed RenderUt: field-i1-<view>.png; one stub picture at V5 before the feed (field-i1-V5_stub_nadir-stub.png, labelled stub).
    //   ROWS per 10-degree band of the field's chart (FieldI1Reader rows of the applied build): fi.band.<lo>.i1_total (I1's total cover, all
    //     ten genera), .i1_s0 (the S0 cover by the shared column rule I1ColumnCover on Cu + the deck Sc + St + Ns, D-P20-4), .map_cu /
    //     .map_sc (the deck type's channel), and .field_cpu: the
    //     FIELD'S REALISED projected cover on its CPU twin (-fiColumns columns per band at random chart points, weighted by cos(lat); a
    //     column counts when c_vol > 0.5 at any height through both types' real slabs, 10 m steps), with .field_minus_s0 (P3-v4 2.4's bar
    //     is 2 % abs against I1, judged in T5 / P22: an information row here).
    //   THE FALLBACK: before the first bracket the feed's status is the stub fallback with its reason (fi.status_before); after the views a
    //     cut (GeneratorI1Host.Reset) drops the bracket: fi.cut.falls_back (the stub comes back, its status starts "stub fallback") and a
    //     picture field-i1-V5_stub_nadir-after-cut.png.
    //   WORK ROWS (S0 P20 R4): per view the march's GPU work counters of its last frame (FieldWorkRows: fi.view.<view>.work.samples_per_px,
    //     cloudy / clear / taps / j_computed / iterations per px, marched_share, active_lanes), a "work:" line per view.
    //   TIMED VIEWS (S0 P20 march regression; -fiTime N, default 0 = off): after each view's picture N more frames at its still pose with
    //     the host renderer's GPU segment markers; per segment the median ms (fi.time.<view>.march_ms, light_fill, distance, accumulate,
    //     composite, field, frame_total), a "time" line per view. Pictures of later views are then not comparable to a run without it.
    //   APPLY FRAMES (APPLY HITCH; -fiApplies N, default 0 = off): after the timed views, N builds applied in one frame and N staged at
    //     -fiApplyView (default low_above), frame and main-thread ms per kind of frame (ApplyTiming), rows fi.apply.<sync|staged>.*.
    // -mode scene -scene field-i1 -atmoBundle <file> -terrainDir <folder> [-tablesDir <folder>] [-fiUt u] [-fiAlpha a] [-fiColumns n] [-fiTime n]
    // [-fiApplies n] [-fiApplyView id].
    // Table field-i1.txt. KSP is not involved; the in-game pictures are the k20 start's (K-S0).
    [WeatherScene("field-i1")]
    public sealed class FieldI1Scene : WeatherSceneBase
    {
        private const int W = 1920, H = 1080;
        private FieldChainFeed chain;
        // [CLAUDE] frames at a still pose after the lay: the 3 x 3 interleave and the history's convergence (FieldHostFrame.NewWeight)
        private const int FrameSettle = 96;
        private const double KerbinYear = 9203544.6;

        private static string Fs(double v, string f = "0.000")
        {
            return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture);
        }

        private static double ArgD(string name, double dflt)
        {
            double v;
            string s = WeatherPass.Argument(name);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        public override IEnumerator Run()
        {
            var table = new List<string>();
            string bundle = WeatherPass.Argument("-atmoBundle");
            Sink.Flag("fi.bundle_given", !string.IsNullOrEmpty(bundle) && File.Exists(bundle));
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle)) yield break;
            timeFrames = (int)Math.Max(0, ArgD("-fiTime", 0));
            // S0 P20 L4-2 the lane gate: -fiLanes auto (the product's), off (March only), on (MarchQueue only)
            string lanes = WeatherPass.Argument("-fiLanes") ?? "auto";
            FieldHostRenderer.LaneSetting = (int)(lanes == "on" ? FieldHostRenderer.LaneMode.On : lanes == "off" ? FieldHostRenderer.LaneMode.Off
                : lanes == "alt" ? FieldHostRenderer.LaneMode.Alternate : FieldHostRenderer.LaneMode.Auto);
            Sink.Info("fi.lanes_setting", FieldHostRenderer.LaneSetting);
            if (timeFrames > 0) Sink.Flag("fi.timers_available", WeatherGpuTimer.Start());
            if (timeFrames > 0 && !WeatherGpuTimer.Available) timeFrames = 0;
            AtmosphereShaders.Reset(bundle);
            string error;
            FieldHostRenderer renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("fi.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER field-i1: " + error);
                yield break;
            }
            ComputeShader rdfCs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            ComputeShader regCs = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
            Sink.Flag("fi.generator_compute_loaded", rdfCs != null && regCs != null);
            if (rdfCs == null || regCs == null) yield break;

            var target = new RenderTexture(W, H, 24, RenderTextureFormat.DefaultHDR) { name = "field-i1 target" };
            target.Create();
            Cam.targetTexture = target;
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.2f, 0.3f, 0.45f, 1f);
            Cam.cullingMask = 0;

            // the product field as the game host builds it (the home profile of P01 stands in for the game's thermal table)
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, ScaleSheet.ProductVariant);
            var surface = new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK);
            StubI1 stub = StubI1.Paint(sheet, surface.ColumnAt(StubPlace.LatitudeDeg));
            string tables = WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables");
            string note;
            float[] ceiling;
            DensityFieldSlice field = FieldTables.BuildProduct(stub, WeatherDefinitionPart.Compute(sheet, surface, 0UL), tables, out ceiling, out note);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("fi.raster_loaded", raster != null ? 1 : 0);
            field.Vertical = FieldBuildInputs.Vertical(field, stub, sheet, raster, S0FieldQueryCostScene.HomeRadiusM);
            Sink.Info("fi.vertical_map", field.Vertical != null ? 1 : 0);
            Sink.Info("fi.field_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER field-i1: tables " + note + "; vertical map " + (field.Vertical != null ? field.Vertical.Note : "none (no -terrainDir raster)"));
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            renderer.Bind(field, place, noise, ceiling);
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            // the quality tier (numeric QualityTier): -fiTier n, default Medium, the tier of the K starts on the A4500 (N_max per tier, D-FPS-2)
            int tier = (int)ArgD("-fiTier", FieldHostFrame.TierMedium);
            var core = new FieldHostFrame(place, FieldHostFrame.RegionOf(field, place, stub.HEffM), FieldHostFrame.ProductSettings(tier), lv);
            Sink.Info("fi.tier", tier);
            Sink.Info("fi.n_max", core.Settings.NMax);
            double sv = ScaleSheet.VerticalScale(ScaleSheet.ProductVariant);
            const double renderUt = 100.0;

            // ---- the stub picture at V5 (labelled stub), the reference before the feed
            yield return View(renderer, core, place, S0Views.V5StubNadir, sv, renderUt, "field-i1-" + S0Views.V5StubNadir + "-stub.png");

            // ---- the generator and the game's feed
            double u0 = ArgD("-fiUt", 12445200.0), alphaArg = Math.Max(0.0, Math.Min(0.999, ArgD("-fiAlpha", 0.5)));
            double weatherUt = Math.Floor(u0 / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds + alphaArg * WeatherLattice.Reference.KeyframeSeconds;
            Sink.Info("fi.weather_ut", weatherUt);
            var body = new SkeletonBody(sheet, S0FieldQueryCostScene.HomeRadiusM, 0.0, KerbinYear, S0FieldHostSeed, raster, true, P20SceneCommon.HomeWeather(sheet));
            using (var host = new GeneratorI1Host(rdfCs, regCs, body, lv))
            {
                // GPF-1 PRE-MEASURE (-fiOvercast 1): the k20 fixed-overcast force (S0FieldHost.OvercastDeck: NsSc over the field's map, cover 1)
                // on the generator before its first keyframe, so the timed views see the heavy-cloud case of the frozen baseline
                if (ArgD("-fiOvercast", 0) > 0.5)
                {
                    // the game-only S0FieldHost.OvercastDeck's force (no places: reach = the map's half diagonal + 100 km margin)
                    double reach = 0.5 * Math.Sqrt(2.0) * field.Map.Nx * field.Map.TexelM;
                    var force = new I11Force
                    {
                        Kind = I11RegimeKind.NsSc, LatRad = StubPlace.LatitudeDeg * Math.PI / 180.0, LonRad = StubPlace.LongitudeDeg * Math.PI / 180.0,
                        RadiusM = (reach + 100000.0) / I11Force.EdgeShare, Ut0 = 0.0, Ut1 = double.NaN, Cover = 1.0,
                    };
                    var sk = new ReDefinition.Atmospheres.Skeleton.Skeleton(body);
                    force.Solve(sk, sk.At(weatherUt), lv);
                    host.Forces = new[] { force };
                    Sink.Info("fi.overcast.reached_cover", force.ReachedCover);
                    table.Add("overcast force: radius " + Fs(force.RadiusM, "0") + " m, reached cover " + Fs(force.ReachedCover));
                }
                var feed = new FieldI1Feed(field, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, StubPlace.HomeRadiusM, lv);
                var t = new TimeRecord { WeatherUt = weatherUt, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                feed.Frame(host, weatherUt, Time.realtimeSinceStartup, null);
                string before = feed.Status;
                Debug.Log("WEATHERPLAYER field-i1: feed before the first keyframe: " + before);
                table.Add("feed before the first keyframe: " + before);
                Sink.Flag("fi.status_before_is_fallback", before.StartsWith("stub fallback", StringComparison.Ordinal));
                var gw = System.Diagnostics.Stopwatch.StartNew();
                int frames = 0, updates = 0, oneFrame = 0;
                double firstBracketS = double.NaN;
                while (gw.Elapsed.TotalMinutes < 30.0 && feed.Source != WeatherStateSource.Generator)
                {
                    host.Frame(t);
                    int a, b;
                    double al;
                    if (double.IsNaN(firstBracketS) && host.TryBracket(weatherUt, out a, out b, out al)) firstBracketS = gw.Elapsed.TotalSeconds;
                    feed.Frame(host, weatherUt, Time.realtimeSinceStartup, null);
                    // APPLY HITCH: the game's apply (staged into the back set, then applied and swapped in one frame)
                    FieldI1Feed.ApplyStep step = feed.ApplyFrame(renderer);
                    if (step == FieldI1Feed.ApplyStep.Swapped || step == FieldI1Feed.ApplyStep.Updated) updates++;
                    if (step == FieldI1Feed.ApplyStep.Updated) oneFrame++;
                    frames++;
                    yield return null;
                }
                Sink.Info("fi.one_frame_applies", oneFrame);
                Sink.Info("fi.back_set_mb", renderer.BackSetBytes / 1048576.0);
                bool reached = feed.Source == WeatherStateSource.Generator;
                Sink.Flag("fi.generator_reached_field", reached);
                Sink.Info("fi.frames_to_field", frames);
                Sink.Info("fi.s_to_first_bracket", firstBracketS);
                Sink.Info("fi.s_to_field", gw.Elapsed.TotalSeconds);
                Sink.Info("fi.readbacks", feed.Readbacks);
                Sink.Info("fi.readbacks_dropped", feed.ReadbacksDropped);
                Sink.Info("fi.weather_updates", updates);
                Sink.Info("fi.keyframes_ready", host.KeyframesReady);
                // CLEAN-1: the generator's buffers (MB, 2^20 B; GeneratorI1Host.VramMb, the shared body tables counted once)
                Sink.Info("fi.generator_vram_mb", host.VramMb);
                Sink.Info("fi.pack_overflows", host.PackOverflows);
                table.Add("feed after " + frames + " frames (" + Fs(gw.Elapsed.TotalSeconds, "0.0") + " s; first bracket at " + Fs(firstBracketS, "0.0") + " s): " + feed.Status);
                if (feed.LastError != null) table.Add("feed error: " + feed.LastError);
                if (!reached)
                {
                    Directory.CreateDirectory(Output);
                    File.AppendAllText(Path.Combine(Output, "field-i1.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
                    feed.Dispose();
                    renderer.Dispose();
                    AtmosphereShaders.Reset();
                    yield break;
                }
                // GPF-1 item 3: the field reads covers and base offsets from the weather chain (no chain: no clouds). The game host's
                // chain feed on the generator's bracket at the fixed weather UT, baked to its first front before the views
                ComputeShader chainCs = Resources.Load<ComputeShader>(FieldChainGpu.ComputeName);
                Sink.Flag("fi.chain.compute_loaded", chainCs != null);
                if (chainCs == null) yield break;
                chain = new FieldChainFeed(chainCs, L0Cube.N, StubPlace.HomeRadiusM);
                var cwBake = System.Diagnostics.Stopwatch.StartNew();
                int chainFrames = 0;
                while (!chain.Gpu.Ready && cwBake.Elapsed.TotalSeconds < 120.0)
                {
                    host.Frame(t);
                    int ca, cb;
                    double cal;
                    if (host.TryBracket(weatherUt, out ca, out cb, out cal))
                        chain.Frame(host.Regime.Packed(ca), host.Regime.Packed(cb), L0Cube.N, host.KeyUtOf(ca), host.KeyUtOf(cb), weatherUt, 0.0,
                            Time.unscaledDeltaTime, FieldChainFeed.SliceMsCap);
                    chainFrames++;
                    yield return null;
                }
                Sink.Flag("fi.chain.ready", chain.Gpu.Ready);
                Sink.Info("fi.chain.frames_to_front", chainFrames);
                Sink.Info("fi.chain.front_ut", chain.Gpu.FrontUt);
                if (chain.Gpu.Ready) renderer.SetChain(chain.Gpu.Cover, chain.Gpu.Height, chain.Gpu.N);
                table.Add("weather chain: " + (chain.Gpu.Ready ? "front baked after " + chainFrames + " frames, UT " + Fs(chain.Gpu.FrontUt, "0") : "NOT READY"));
                FieldI1Reader.Result r = feed.LastBuild;
                Sink.Info("fi.alpha", r.Alpha);
                Sink.Info("fi.key_ut_a", r.KeyUtA);
                Sink.Info("fi.build_s", r.Seconds);
                Sink.Info("fi.map_mean_cu", r.MeanCu);
                Sink.Info("fi.map_mean_sc", r.MeanSc);
                Sink.Info("fi.base_below_shell_texels", r.BaseBelowShellTexels);
                Sink.Info("fi.vertical_max_lift_m", field.Vertical != null ? field.Vertical.MaxLiftM : 0f);
                table.Add("build: bracket " + Fs(r.KeyUtA, "0") + " .. " + Fs(r.KeyUtB, "0") + ", a " + Fs(r.Alpha) + ", " + Fs(r.Seconds, "0.00") + " s; map means Cu "
                          + Fs(r.MeanCu) + " deck (Sc+St+Ns, D-P20-4) " + Fs(r.MeanSc) + "; texels with a base below the flat shell " + r.BaseBelowShellTexels);
                // S0 P20 R3: the light volume's height (32 slices) with the cover-weighted frame against type 0's frame before R3 (the same
                // ShellRange with type 0 at offset 0 and type 1 widened by delta_1 - delta_0)
                if (field.Vertical != null)
                {
                    float zb, zt, ob = float.MaxValue, ot = float.MinValue;
                    FieldLightVolume.ShellRange(field, out zb, out zt);
                    foreach (FieldType ft in field.Types)
                    {
                        float lo = ft.Index == 1 ? field.Vertical.SpreadLoM : 0f, hi = ft.Index == 1 ? field.Vertical.SpreadHiM : 0f;
                        ob = Math.Min(ob, ft.BaseM - DensityFieldSlice.LumpClamp * ft.BaseLumpM - 0.5f * ft.BandM + lo);
                        ot = Math.Max(ot, ft.TopM + 0.5f * ft.BandM + hi);
                    }
                    Sink.Info("fi.lv_dz_m", (zt - zb) / FieldLightVolume.GridNz);
                    Sink.Info("fi.lv_dz_m_type0_frame", (ot - ob) / FieldLightVolume.GridNz);
                    table.Add("light volume: " + Fs(zb, "0.0") + " .. " + Fs(zt, "0.0") + " m, slice " + Fs((zt - zb) / FieldLightVolume.GridNz, "0.00") + " m (R3 cover-weighted frame; "
                              + "Cu " + Fs(field.Vertical.FrameLoM(0), "0.0") + " .. " + Fs(field.Vertical.FrameHiM(0), "0.0") + ", deck " + Fs(field.Vertical.FrameLoM(1), "0.0") + " .. "
                              + Fs(field.Vertical.FrameHiM(1), "0.0") + " m); type 0's frame (before R3) " + Fs(ob, "0.0") + " .. " + Fs(ot, "0.0") + " m, slice "
                              + Fs((ot - ob) / FieldLightVolume.GridNz, "0.00") + " m");
                }

                // ---- the band rows and the field's realised cover on its CPU twin
                renderer.SetTime(renderUt);
                int columns = (int)Math.Max(50, ArgD("-fiColumns", 600));
                var rng = new System.Random(2020);
                foreach (FieldI1Band band in r.Bands)
                {
                    if (band.Samples == 0) continue;
                    string k = "fi.band." + band.LatLoDeg.ToString(CultureInfo.InvariantCulture);
                    double cpu = RealisedCover(field, band.LatLoDeg, columns, rng);
                    Sink.Info(k + ".i1_total", band.I1Total);
                    Sink.Info(k + ".i1_s0", band.I1S0);
                    Sink.Info(k + ".map_cu", band.MapCu);
                    Sink.Info(k + ".map_sc", band.MapSc);
                    Sink.Info(k + ".field_cpu", cpu);
                    Sink.Info(k + ".field_minus_s0", cpu - band.I1S0);
                    table.Add("lat " + band.LatLoDeg + ".." + (band.LatLoDeg + FieldI1Reader.BandDeg) + ": I1 total " + Fs(band.I1Total) + ", I1 S0 (Cu + deck Sc+St+Ns, I1ColumnCover) " + Fs(band.I1S0)
                              + ", map Cu " + Fs(band.MapCu) + " deck " + Fs(band.MapSc) + ", field realised (CPU twin, " + columns + " columns) " + Fs(cpu)
                              + " (field - S0 " + Fs(cpu - band.I1S0) + "; P3-v4 2.4 bar 0.02 abs, judged in T5 / P22)");
                }

                // ---- gf-pkg-6 item 1 THE V8 REPRODUCTION (-fiV8 n; 0 = off): the in-game V8 pose (5 000 km nadir, the coarse far level on,
                // the shell-wide bound) at fixed inputs, frame by frame; with it the S0 views are skipped (the cell is its own run)
                int v8Frames = (int)Math.Max(0, ArgD("-fiV8", 0));
                if (v8Frames > 0)
                {
                    IEnumerator v8 = V8Cell(feed, host, t, renderer, core, place, field, weatherUt, renderUt, v8Frames, table);
                    while (v8.MoveNext()) yield return v8.Current;
                }
                // ---- gf-pkg-6 item 3 THE MOTION TEST of the lever SparseRays (-fiMotion view[,view...]): skips the S0 views as well
                string motionArg = WeatherPass.Argument("-fiMotion");
                if (!string.IsNullOrEmpty(motionArg))
                {
                    v8Frames = Math.Max(v8Frames, 1);
                    foreach (string id in motionArg.Split(','))
                    {
                        IEnumerator mc = MotionCell(renderer, core, place, id.Trim(), sv, renderUt, table);
                        while (mc.MoveNext()) yield return mc.Current;
                    }
                }
                // ---- the pictures at every S0 view on the generator's I1
                // GPF-1 PRE-MEASURE (-fiViews id[,id...]): only these S0 views (default all)
                string viewsArg = WeatherPass.Argument("-fiViews");
                string[] viewIds = string.IsNullOrEmpty(viewsArg) ? S0Views.PoseIds : viewsArg.Split(',');
                if (v8Frames == 0)
                foreach (string id in viewIds)
                    yield return View(renderer, core, place, id.Trim(), sv, renderUt, "field-i1-" + id.Trim() + ".png");
                table.Add("pictures: " + string.Join(", ", S0Views.PoseIds) + " (field-i1-<view>.png, 1920x1080, generator I1, stand-in light)");
                // S0 P20 R4: the work rows per view (the stub view's first, then the generator views in picture order)
                table.AddRange(WorkLines);
                // S0 P20 march regression: the timed views (-fiTime N)
                table.AddRange(TimeLines);

                // ---- APPLY HITCH: the apply frames, one-frame against staged (-fiApplies N)
                int applyRuns = (int)Math.Max(0, ArgD("-fiApplies", 0));
                if (applyRuns > 0)
                {
                    IEnumerator at = ApplyTiming(feed, host, renderer, core, place, sv, renderUt, weatherUt, applyRuns, field);
                    while (at.MoveNext()) yield return at.Current;
                    table.AddRange(ApplyLines);
                }

                // ---- GF1 THE ANCHOR CELL (-fiAnchor lat,lon,heading; DECISIONS D-GF-1 "one player parity cell with an off-KSC anchor"): the
                // feed's next build in a rotated anchor chart, the frame core and the renderer switched with it, the field's realised cover
                // (CPU twin) against the reader's I1 S0 cover over the anchor's rect, and a nadir picture over the anchor
                string anchorArg = WeatherPass.Argument("-fiAnchor");
                if (!string.IsNullOrEmpty(anchorArg))
                {
                    IEnumerator ac = AnchorCell(anchorArg, feed, host, t, renderer, core, field, stub.HEffM, renderUt, weatherUt, table);
                    while (ac.MoveNext()) yield return ac.Current;
                }

                // ---- a cut: the bracket goes, the stub comes back with its status (staged: StageSteps frames before it applies; a
                // build still running finishes first)
                host.Reset();
                bool back = false;
                var cw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; (i < 20 || cw.Elapsed.TotalSeconds < 30.0) && !back; i++)
                {
                    feed.Frame(host, weatherUt, Time.realtimeSinceStartup, null);
                    FieldI1Feed.ApplyStep step = feed.ApplyFrame(renderer);
                    if (step == FieldI1Feed.ApplyStep.Swapped || step == FieldI1Feed.ApplyStep.Updated) back = feed.Source == WeatherStateSource.PaintedStub;
                    yield return null;
                }
                Sink.Flag("fi.cut.falls_back", back && feed.Status.StartsWith("stub fallback", StringComparison.Ordinal));
                table.Add("after a cut: " + feed.Status);
                // GF1: the stub's chart back with the stub (after an anchor cell; a no-op without one)
                if (!string.IsNullOrEmpty(anchorArg))
                {
                    core.SetChart(place, FieldHostFrame.RegionOf(field, place, stub.HEffM));
                    renderer.SetChart(place, 0f, 0f, false);
                }
                field.AdvectCos = 1.0;
                field.AdvectSin = 0.0;
                yield return View(renderer, core, place, S0Views.V5StubNadir, sv, renderUt, "field-i1-" + S0Views.V5StubNadir + "-after-cut.png");
                feed.Dispose();
            }
            if (chain != null) chain.Dispose();
            chain = null;
            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "field-i1.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            renderer.Dispose();
            AtmosphereShaders.Reset();
            Sink.Flag("fi.completed", true);
        }

        // the game host's generator seed (S0FieldHost.GeneratorSeed is game-only; the same value)
        private const ulong S0FieldHostSeed = 0x5EEDUL;

        // [CLAUDE] the settle frame whose screen targets are recorded (CLEAN-1; a few frames for the readbacks' callbacks)
        private const int WorkReleaseFrame = 6;

        // One view: the pose, the lay and FrameSettle frames still, the picture.
        private IEnumerator View(FieldHostRenderer renderer, FieldHostFrame core, PlaceFrame place, string id, double sv, double renderUt, string png)
        {
            return ViewPose(renderer, core, place, S0Views.Camera(id, core.Region.TopM, sv), id, renderUt, png);
        }

        // GF1 THE ANCHOR CELL (-fiAnchor lat,lon[,heading deg]; default heading 60): the anchor frame of a track leaving (lat, lon) at the
        // heading (P = up x v), the feed's next build in it (FieldI1Feed.Target), applied; the frame core, the renderer and the field's
        // wind turn follow (as S0FieldHost.FollowChart); rows fi.anchor.*: applied, frames, the I1 S0 cover of the rect (the reader's
        // bands, area-weighted) against the field's realised cover on its CPU twin over the rect; a nadir picture 100 km over the anchor.
        private IEnumerator AnchorCell(string arg, FieldI1Feed feed, GeneratorI1Host host, TimeRecord t, FieldHostRenderer renderer, FieldHostFrame core,
            DensityFieldSlice field, float hEffM, double renderUt, double weatherUt, List<string> table)
        {
            string[] parts = arg.Split(',');
            double lat = 70.0, lon = -74.6, heading = 60.0, v;
            if (parts.Length > 0 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) lat = v;
            if (parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) lon = v;
            if (parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) heading = v;
            double r = S0FieldQueryCostScene.HomeRadiusM;
            var g = new PlaceFrame(lat, lon, r);
            double h = heading * Math.PI / 180.0;
            Double3 vel = (g.North * Math.Cos(h) + g.East * Math.Sin(h)) * 2200.0;
            FieldChart target = FieldChart.Anchor(g.Up, vel, r, field.Map, feed.Applied);
            feed.Target = target;
            var w = System.Diagnostics.Stopwatch.StartNew();
            int frames = 0;
            while (!ReferenceEquals(feed.Applied, target) && w.Elapsed.TotalSeconds < 60.0)
            {
                host.Frame(t);
                feed.Frame(host, weatherUt, Time.realtimeSinceStartup, null);
                feed.ApplyFrame(renderer);
                frames++;
                yield return null;
            }
            bool applied = ReferenceEquals(feed.Applied, target);
            Sink.Flag("fi.anchor.applied", applied);
            Sink.Info("fi.anchor.frames", frames);
            if (!applied)
            {
                table.Add("anchor cell: not applied within 60 s (" + feed.Status + ")");
                feed.Target = null;
                yield break;
            }
            float ground = feed.LastBuild != null && !double.IsNaN(feed.LastBuild.HEffMinM) ? (float)feed.LastBuild.HEffMinM : hEffM;
            core.SetChart(target.Place, FieldHostFrame.RegionOf(field, target.Place, ground));
            renderer.SetChart(target.Place, 0f, 0f, false);
            field.AdvectCos = target.WindCos;
            field.AdvectSin = target.WindSin;
            renderer.SetTime(renderUt);
            FieldI1Reader.Result res = feed.LastBuild;
            double i1 = 0.0, wsum = 0.0;
            foreach (FieldI1Band band in res.Bands)
            {
                if (band.Samples == 0) continue;
                i1 += band.Weight * band.I1S0;
                wsum += band.Weight;
            }
            i1 = wsum > 0.0 ? i1 / wsum : double.NaN;
            double cpu = RealisedCoverRect(field, r, (int)Math.Max(50, ArgD("-fiColumns", 600)), new System.Random(2021));
            Sink.Info("fi.anchor.lat", lat);
            Sink.Info("fi.anchor.lon", lon);
            Sink.Info("fi.anchor.heading", heading);
            Sink.Info("fi.anchor.i1_s0", i1);
            Sink.Info("fi.anchor.field_cpu", cpu);
            Sink.Info("fi.anchor.field_minus_s0", cpu - i1);
            table.Add("anchor cell at lat " + Fs(lat) + " lon " + Fs(lon) + " heading " + Fs(heading, "0") + ": applied after " + frames + " frames; I1 S0 over the rect "
                      + Fs(i1) + ", field realised (CPU twin) " + Fs(cpu) + " (field - S0 " + Fs(cpu - i1) + "; P3-v4 2.4 bar 0.02 abs, judged in T5 / P22)");
            var pose = new MarchCamera(target.Place.Up * (r + 100000.0), target.Place.Up * -1.0, target.Place.North, S0MarchPoses.FovYDeg, S0MarchPoses.Width, S0MarchPoses.Height);
            yield return ViewPose(renderer, core, target.Place, pose, "anchor_nadir", renderUt, "field-i1-anchor-nadir.png");
            feed.Target = null;
        }

        // gf-pkg-6 item 1 THE V8 REPRODUCTION (-fiV8 n): k20c 20261219-104501 realised V8's cover at fixed inputs as .224 / .165 / .156 /
        // .183 / .169 (states 3 s apart, NaN pixels 0); in-game probing is exhausted, so the same host frame code, renderer, coarse cube (the
        // feed's, from the generator's I1 at a fixed key) and pose run here, deterministic. The pose: 5 000 km over the chart's place, nadir,
        // 60 deg FOV, 1920 x 1080; the coarse level on and the shell-wide bound at the renderer's LiftMaxM (as S0FieldHost.PreCull). Per
        // sampled frame the disc rows of S0Probe.PlanetCover: the accumulation's mean opacity over the disc (0.98 of its radius), the
        // drawable union of the cube at the layers' middle height on every 2nd pixel, both split inside / beyond the chart, and the march
        // lattice's mean opacity over the disc (before the reconstruction). Phases of n frames each, a row every V8Every frames:
        //   fixed    everything fixed (the feed idle, render UT fixed, camera still): any change is the renderer's own
        //   rebuild  the feed rebuilding with the weather UT stepping (a build every MinRebuildRealS, as the game at 1x over ~19 s), the
        //            cube re-uploaded per build as in game
        //   moving   the render UT running at 60 fps and the camera turning against the body at its sidereal rate (the game's pod)
        // Rows fi.v8.<phase>.{realised_min,max,mean,first,last, march_mean_*, drawable, inside/beyond}, pictures at the phase's first and
        // last sample. -fiV8Every k (default 4).
        private const double V8AltitudeM = 5000000.0, V8FovDeg = 60.0, V8DiscShare = 0.98, KerbinSiderealS = 21549.425;
        // D-GF-6 (2): V8 is judged on the inner (nadir) ring against the drawable cover; the ring's share of the disc radius (S0Probe's)
        private const double V8InnerShare = FieldHostFrame.DiscInnerShare;
        private static double LastInnerRealised = double.NaN, LastInnerDrawable = double.NaN;

        private IEnumerator V8Cell(FieldI1Feed feed, GeneratorI1Host host, TimeRecord t, FieldHostRenderer renderer, FieldHostFrame core, PlaceFrame place,
            DensityFieldSlice field, double weatherUt, double renderUt, int n, List<string> table)
        {
            int every = (int)Math.Max(1, ArgD("-fiV8Every", 4));
            float fov0 = Cam.fieldOfView;
            Cam.fieldOfView = (float)V8FovDeg;
            // the game's chart: an anchor chart at the place (GF1; the cube is built only in an anchor chart, never in the stub's), its build
            // with the cube (a wanted level without a cube asks for one at once); the frame core, the renderer and the wind follow it (as
            // AnchorCell / S0FieldHost.FollowChart)
            feed.BuildCoarse = true;
            var g = new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, place.RadiusM);
            FieldChart target = FieldChart.Anchor(g.Up, g.North * 2200.0, place.RadiusM, field.Map, feed.Applied);
            feed.Target = target;
            var w = System.Diagnostics.Stopwatch.StartNew();
            while ((feed.Coarse == null || !ReferenceEquals(feed.Applied, target)) && w.Elapsed.TotalSeconds < 120.0)
            {
                host.Frame(t);
                feed.Frame(host, weatherUt, Time.realtimeSinceStartup, null);
                feed.ApplyFrame(renderer);
                yield return null;
            }
            feed.Target = null;
            Sink.Flag("fi.v8.cube_built", feed.Coarse != null && ReferenceEquals(feed.Applied, target));
            if (feed.Coarse == null || !ReferenceEquals(feed.Applied, target))
            {
                table.Add("v8: no cube within 120 s (" + feed.Status + ")");
                Cam.fieldOfView = fov0;
                yield break;
            }
            place = target.Place;
            float ground = feed.LastBuild != null && !double.IsNaN(feed.LastBuild.HEffMinM) ? (float)feed.LastBuild.HEffMinM : 0f;
            core.SetChart(place, FieldHostFrame.RegionOf(field, place, ground));
            renderer.SetChart(place, 0f, 0f, false);
            field.AdvectCos = target.WindCos;
            field.AdvectSin = target.WindSin;
            FieldCoarseCube cube = feed.Coarse;
            Sink.Info("fi.v8.cube_global_s0", cube.GlobalS0);
            Sink.Info("fi.v8.cube_global_cu", cube.GlobalCu);
            Sink.Info("fi.v8.cube_global_deck", cube.GlobalDeck);
            Sink.Info("fi.v8.cube_lift_m", cube.MaxLiftM);
            double r = place.RadiusM;
            Double3 pos0 = place.Up * (r + V8AltitudeM);
            Double3 axis = new Double3(0.0, 0.0, 1.0);
            renderer.CoarseOn = true;
            core.Reset();
            // the bisection phases (-fiV8Phases a,b,...; default the three above): nojitter = fixed with the sub-pixel jitter 0 in every frame,
            // oneslice = fixed with the STBN slice held at 0 (the march's per-pixel step offset xi from one slice)
            string[] phases = (WeatherPass.Argument("-fiV8Phases") ?? "fixed,rebuild,moving").Split(',');
            double layerMid = 0.5 * (Math.Min(field.Types[0].BaseM, field.Types[1].BaseM) + Math.Max(field.Types[0].TopM, field.Types[1].TopM));
            double wu = weatherUt;
            foreach (string ph in phases)
            {
                var real = new List<double>();
                var march = new List<double>();
                var inside = new List<double>();
                var beyond = new List<double>();
                int applies = 0, uploads0 = renderer.CoarseUploads;
                double drawable = double.NaN, drawIn = double.NaN, drawOut = double.NaN, shareIn = double.NaN;
                string seq = "";
                double ut = renderUt, turn = 0.0;
                // settle: LayFrames + FrameSettle frames at the pose (the cube's upload inside), then n frames with a row every `every`
                int settle = FieldHostRenderer.LayFrames + FrameSettle;
                for (int i = 0; i < settle + n; i++)
                {
                    bool moving = ph == "moving" && i >= settle;
                    if (ph == "rebuild" && i >= settle)
                    {
                        // the weather UT one O3 step per 2 s (MinRebuildRealS) at 60 fps: a build as soon as the feed allows
                        wu += FieldI1FeedCore.BlendStep * WeatherLattice.Reference.KeyframeSeconds / 60.0;
                        host.Frame(t);
                        feed.Frame(host, wu, Time.realtimeSinceStartup, null);
                        FieldI1Feed.ApplyStep st = feed.ApplyFrame(renderer);
                        if (st == FieldI1Feed.ApplyStep.Swapped || st == FieldI1Feed.ApplyStep.Updated) applies++;
                    }
                    if (moving)
                    {
                        ut += 1.0 / 60.0;
                        turn -= 2.0 * Math.PI / KerbinSiderealS / 60.0;
                    }
                    Double3 pos = S0MarchPoses.Rotate(pos0, axis, turn);
                    var pose = new MarchCamera(pos, pos * -1.0, S0MarchPoses.Rotate(place.North, axis, turn), V8FovDeg, W, H);
                    renderer.SetCoarse(feed.Coarse, feed.CoarseVersion);
                    core.WideBound = renderer.CoarseReady;
                    core.WideLiftM = renderer.LiftMaxM;
                    HostFrame f = core.Step(World(pose, place, ut));
                    if (ph == "nojitter" || ph == "neither")
                    {
                        f.JitterX = 0f;
                        f.JitterY = 0f;
                    }
                    if (ph == "oneslice" || ph == "neither") f.Constants.Limits[3] = 0f;
                    renderer.SetTime(ut);
                    renderer.Frame(Cam, f, true, true);
                    yield return Frames(1);
                    if (i < settle || (i - settle) % every != 0) continue;
                    bool first = real.Count == 0, last = i + every >= settle + n;
                    double rin, rout, din, dout, sin;
                    double dr;
                    double rm = DiscRealised(renderer.AccumulatedColour, pose, cube = feed.Coarse, place, field, layerMid, out rin, out rout, out dr, out din, out dout, out sin);
                    double mm = DiscLattice(renderer.MarchColourLattice, r, V8AltitudeM, f.Slot, f.Cell);
                    real.Add(rm);
                    march.Add(mm);
                    inside.Add(rin);
                    beyond.Add(rout);
                    drawable = dr;
                    drawIn = din;
                    drawOut = dout;
                    shareIn = sin;
                    seq += " " + Fs(rm, "0.000");
                    if (first || last) WritePng(Read(Cam.targetTexture), "field-i1-v8-" + ph + (first ? "-first" : "-last") + ".png");
                }
                string p = "fi.v8." + ph + ".";
                Sink.Info(p + "samples", real.Count);
                Sink.Info(p + "realised_min", MinOf(real));
                Sink.Info(p + "realised_max", MaxOf(real));
                Sink.Info(p + "realised_mean", Mean(real));
                Sink.Info(p + "realised_first", real.Count > 0 ? real[0] : double.NaN);
                Sink.Info(p + "realised_last", real.Count > 0 ? real[real.Count - 1] : double.NaN);
                Sink.Info(p + "march_mean_min", MinOf(march));
                Sink.Info(p + "march_mean_max", MaxOf(march));
                Sink.Info(p + "realised_inside_mean", Mean(inside));
                Sink.Info(p + "realised_beyond_mean", Mean(beyond));
                Sink.Info(p + "realised_beyond_min", MinOf(beyond));
                Sink.Info(p + "realised_beyond_max", MaxOf(beyond));
                Sink.Info(p + "drawable", drawable);
                Sink.Info(p + "drawable_inside", drawIn);
                Sink.Info(p + "drawable_beyond", drawOut);
                Sink.Info(p + "inside_share", shareIn);
                // D-GF-6 (2): the inner (nadir) ring of the last sample
                Sink.Info(p + "inner_realised", LastInnerRealised);
                Sink.Info(p + "inner_drawable", LastInnerDrawable);
                Sink.Info(p + "inner_minus_drawable_abs", Math.Abs(LastInnerRealised - LastInnerDrawable));
                Sink.Info(p + "applies", applies);
                Sink.Info(p + "cube_uploads", renderer.CoarseUploads - uploads0);
                string line = "v8 " + ph + ": realised " + Fs(MinOf(real)) + " .. " + Fs(MaxOf(real)) + " (mean " + Fs(Mean(real)) + "), inside " + Fs(Mean(inside))
                              + " beyond " + Fs(MinOf(beyond)) + " .. " + Fs(MaxOf(beyond)) + "; march lattice " + Fs(MinOf(march)) + " .. " + Fs(MaxOf(march))
                              + "; drawable " + Fs(drawable) + " (inside " + Fs(drawIn) + ", beyond " + Fs(drawOut) + ", inside share " + Fs(shareIn) + "); applies "
                              + applies + ", cube uploads " + (renderer.CoarseUploads - uploads0) + "; every " + every + " frames:" + seq;
                table.Add(line);
                Debug.Log("WEATHERPLAYER field-i1 " + line);
            }
            Cam.fieldOfView = fov0;
            renderer.CoarseOn = false;
            core.WideBound = false;
        }

        // gf-pkg-6 item 3 THE MOTION TEST of SparseRays (FieldHostFrame.SparseRays: cell 4, 1/16 of the pixels per frame, against the
        // product's cell 3, 1/9): k20c measured -4 ms march / +12-14 fps in the overcast views with an equal STILL look; under motion the
        // temporal reconstruction holds each pixel's history longer (16 frames per full cycle instead of 9), so ghosting and smear are the
        // risk. Per view and cell, two motions from the view's pose at the game's rates [CLAUDE]: "pan" (a camera yaw of MotionPanDegS about
        // the local vertical, a mouse pan) and "fly" (MotionFlyMs along the camera's horizontal forward, an aircraft); render UT runs at 60
        // fps. At the motion's middle and last frame the accumulation (the cloud's premultiplied colour and opacity, before the composite) is
        // read and compared with a STILL reference at the same pose and render UT (LayFrames + FrameSettle frames of the same cell, the
        // converged history): err = mean |rgb + a| difference over the pixels with opacity > MotionMaskA in either, sharp = the moving
        // picture's mean opacity-gradient magnitude over the still's (1 = as sharp; smear < 1), and err3 against cell 3's still (the
        // product's look). Rows fi.motion.<view>.<motion>.c<cell>.{err,sharp,err_vs_c3}, pictures of the moving frames.
        private const double MotionPanDegS = 20.0, MotionFlyMs = 300.0, MotionFps = 60.0;
        private const int MotionFrames = 120;
        private const float MotionMaskA = 0.02f;

        private IEnumerator MotionCell(FieldHostRenderer renderer, FieldHostFrame core, PlaceFrame place, string id, double sv, double renderUt, List<string> table)
        {
            MarchCamera basePose = S0Views.Camera(id, core.Region.TopM, sv);
            int settle = FieldHostRenderer.LayFrames + FrameSettle;
            var stills3 = new Dictionary<string, float[]>();
            foreach (int cell in new[] { FieldHostFrame.Cell, FieldHostFrame.SparseCell })
            {
                FieldHostFrame.SparseRays = cell == FieldHostFrame.SparseCell;
                foreach (string motion in new[] { "pan", "fly" })
                {
                    core.Reset();
                    var moving = new List<float[]>();
                    var poses = new List<MarchCamera>();
                    var uts = new List<double>();
                    double ut = renderUt;
                    for (int i = 0; i < settle + MotionFrames; i++)
                    {
                        int m = Math.Max(0, i - settle);
                        if (i >= settle) ut += 1.0 / MotionFps;
                        MarchCamera pose = MotionPose(basePose, motion, m);
                        HostFrame f = core.Step(World(pose, place, ut));
                        renderer.SetTime(ut);
                        renderer.Frame(Cam, f, true, true);
                        yield return Frames(1);
                        if (i == settle + MotionFrames / 2 || i == settle + MotionFrames - 1)
                        {
                            moving.Add(Read(renderer.AccumulatedColour));
                            poses.Add(pose);
                            uts.Add(ut);
                            WritePng(Read(Cam.targetTexture), "field-i1-motion-" + id + "-" + motion + "-c" + cell + "-f" + m + ".png");
                        }
                    }
                    for (int k = 0; k < moving.Count; k++)
                    {
                        core.Reset();
                        for (int i = 0; i < settle; i++)
                        {
                            HostFrame f = core.Step(World(poses[k], place, uts[k]));
                            renderer.SetTime(uts[k]);
                            renderer.Frame(Cam, f, true, true);
                            yield return Frames(1);
                        }
                        float[] still = Read(renderer.AccumulatedColour);
                        string key = motion + k;
                        if (cell == FieldHostFrame.Cell)
                        {
                            stills3[key] = still;
                            WritePng(Read(Cam.targetTexture), "field-i1-motion-" + id + "-" + motion + "-still-k" + k + ".png");
                        }
                        double err, sharp, err3, sharp3, mask;
                        MotionCompare(moving[k], still, out err, out sharp, out mask);
                        MotionCompare(moving[k], stills3.ContainsKey(key) ? stills3[key] : still, out err3, out sharp3, out mask);
                        string p = "fi.motion." + id + "." + motion + ".c" + cell + ".k" + k + ".";
                        Sink.Info(p + "err", err);
                        Sink.Info(p + "sharp", sharp);
                        Sink.Info(p + "err_vs_c3", err3);
                        Sink.Info(p + "sharp_vs_c3", sharp3);
                        Sink.Info(p + "mask_share", mask);
                        string line = "motion " + id + " " + motion + " cell " + cell + " sample " + k + ": err " + Fs(err, "0.0000") + " sharp " + Fs(sharp, "0.000")
                                      + "; against cell 3's still: err " + Fs(err3, "0.0000") + " sharp " + Fs(sharp3, "0.000") + "; mask share " + Fs(mask, "0.000");
                        table.Add(line);
                        Debug.Log("WEATHERPLAYER field-i1 " + line);
                    }
                }
            }
            FieldHostFrame.SparseRays = false;
            core.Reset();
        }

        // the motion's pose at motion frame m: the view's pose turned about the local vertical (pan) or moved along its horizontal forward (fly)
        private static MarchCamera MotionPose(MarchCamera b, string motion, int m)
        {
            Double3 up = b.Position.Normalized;
            if (motion == "pan")
            {
                double a = MotionPanDegS / MotionFps * m * Math.PI / 180.0;
                return new MarchCamera(b.Position, S0MarchPoses.Rotate(b.Forward, up, a), S0MarchPoses.Rotate(b.Up, up, a), S0MarchPoses.FovYDeg, W, H);
            }
            Double3 h = b.Forward - up * Double3.Dot(b.Forward, up);
            if (!(h.Length > 1e-6)) h = b.Up - up * Double3.Dot(b.Up, up);
            Double3 pos = b.Position + h.Normalized * (MotionFlyMs / MotionFps * m);
            return new MarchCamera(pos, b.Forward, b.Up, S0MarchPoses.FovYDeg, W, H);
        }

        // err: mean |rgb + a| difference over the pixels with opacity > MotionMaskA in either picture; sharp: the moving picture's mean
        // opacity-gradient magnitude (right and upper neighbours) over the still's on that mask; mask: the mask's share of the screen
        private static void MotionCompare(float[] a, float[] b, out double err, out double sharp, out double mask)
        {
            double e = 0.0, ga = 0.0, gb = 0.0;
            int n = 0, w = W, h = H;
            for (int y = 0; y + 1 < h; y++)
                for (int x = 0; x + 1 < w; x++)
                {
                    int i = 4 * (y * w + x);
                    if (!(a[i + 3] > MotionMaskA) && !(b[i + 3] > MotionMaskA)) continue;
                    n++;
                    for (int c = 0; c < 4; c++) e += Math.Abs(a[i + c] - b[i + c]);
                    int r = i + 4, u = i + 4 * w;
                    ga += Math.Abs(a[r + 3] - a[i + 3]) + Math.Abs(a[u + 3] - a[i + 3]);
                    gb += Math.Abs(b[r + 3] - b[i + 3]) + Math.Abs(b[u + 3] - b[i + 3]);
                }
            err = n > 0 ? e / (4.0 * n) : double.NaN;
            sharp = gb > 0.0 ? ga / gb : double.NaN;
            mask = n / (double)((w - 1) * (h - 1));
        }

        private static double Mean(List<double> v)
        {
            double s = 0.0;
            int k = 0;
            foreach (double x in v)
                if (!double.IsNaN(x))
                {
                    s += x;
                    k++;
                }
            return k > 0 ? s / k : double.NaN;
        }

        private static double MinOf(List<double> v)
        {
            double m = double.NaN;
            foreach (double x in v) m = double.IsNaN(m) ? x : Math.Min(m, x);
            return m;
        }

        // the disc's pixel radius of a body of radius r seen from altitude h at the player's FOV (S0Probe.PlanetCover's rule)
        private static double DiscPx(double r, double h)
        {
            double ang = Math.Asin(Math.Min(1.0, r / (r + h)));
            return Math.Tan(ang) / Math.Tan(0.5 * V8FovDeg * Math.PI / 180.0) * 0.5 * H * V8DiscShare;
        }

        // The accumulation's mean opacity over the disc (centred: a nadir pose), split inside / beyond the chart's rect at the layers' middle
        // height, and the cube's drawable union 1 - (1 - Cu)(1 - deck) at the same points (every 2nd pixel per axis).
        private static double DiscRealised(RenderTexture acc, MarchCamera cam, FieldCoarseCube cube, PlaceFrame place, DensityFieldSlice field, double midM,
            out double rIn, out double rOut, out double drawable, out double dIn, out double dOut, out double shareIn)
        {
            rIn = rOut = drawable = dIn = dOut = shareIn = double.NaN;
            if (acc == null) return double.NaN;
            float[] px = Read(acc);
            int w = acc.width, h = acc.height;
            double r = place.RadiusM, rPx = DiscPx(r, cam.Position.Length - r) * h / (double)H;
            double cx = 0.5 * w, cy = 0.5 * h;
            Atmospheres.DensityField.Stub.FieldWeatherMap m = field.Map;
            double x0 = m.OriginXM, y0 = m.OriginYM, x1 = x0 + m.Nx * (double)m.TexelM, y1 = y0 + m.Ny * (double)m.TexelM;
            double sum = 0.0, sIn = 0.0, sOut = 0.0, dSum = 0.0, dSIn = 0.0, dSOut = 0.0;
            int k = 0, kIn = 0, kOut = 0, kd = 0, kdIn = 0, kdOut = 0;
            double rr = r + midM, oo = Double3.Dot(cam.Position, cam.Position), innerR = 0.0, innerD = 0.0;
            int innerK = 0, innerKd = 0;
            for (int y = 0; y < h; y++)
            {
                double dy = y + 0.5 - cy;
                for (int x = 0; x < w; x++)
                {
                    double dx = x + 0.5 - cx;
                    if (dx * dx + dy * dy > rPx * rPx) continue;
                    double a = px[4 * (y * w + x) + 3];
                    if (!(a >= 0.0)) a = 0.0;
                    a = Math.Min(a, 1.0);
                    sum += a;
                    k++;
                    // the ray's point on the layers' middle sphere (the screen's flips do not change the centred square's classes)
                    double sx = (2.0 * (x + 0.5) / w - 1.0) * cam.TanX, sy = (2.0 * (y + 0.5) / h - 1.0) * cam.TanY;
                    Double3 d = (cam.Forward + cam.Right * sx + cam.Up * sy).Normalized;
                    double b = Double3.Dot(cam.Position, d), c = oo - rr * rr, disc = b * b - c;
                    if (disc < 0.0) continue;
                    Double3 hit = cam.Position + d * (-b - Math.Sqrt(disc));
                    double cxm, cym;
                    place.ChartOf(hit, out cxm, out cym);
                    bool inChart = cxm >= x0 && cxm < x1 && cym >= y0 && cym < y1;
                    if (inChart)
                    {
                        sIn += a;
                        kIn++;
                    }
                    else
                    {
                        sOut += a;
                        kOut++;
                    }
                    bool inner = dx * dx + dy * dy <= V8InnerShare * V8InnerShare * rPx * rPx;
                    if (inner)
                    {
                        innerR += a;
                        innerK++;
                    }
                    if (cube != null && (x & 1) == 0 && (y & 1) == 0)
                    {
                        double cu, deck;
                        cube.SampleMap(hit.Normalized, out cu, out deck);
                        double u = 1.0 - (1.0 - cu) * (1.0 - deck);
                        if (inner)
                        {
                            innerD += u;
                            innerKd++;
                        }
                        dSum += u;
                        kd++;
                        if (inChart)
                        {
                            dSIn += u;
                            kdIn++;
                        }
                        else
                        {
                            dSOut += u;
                            kdOut++;
                        }
                    }
                }
            }
            rIn = kIn > 0 ? sIn / kIn : double.NaN;
            rOut = kOut > 0 ? sOut / kOut : double.NaN;
            drawable = kd > 0 ? dSum / kd : double.NaN;
            dIn = kdIn > 0 ? dSIn / kdIn : double.NaN;
            dOut = kdOut > 0 ? dSOut / kdOut : double.NaN;
            shareIn = k > 0 ? (double)kIn / (kIn + kOut) : double.NaN;
            LastInnerRealised = innerK > 0 ? innerR / innerK : double.NaN;
            LastInnerDrawable = innerKd > 0 ? innerD / innerKd : double.NaN;
            return k > 0 ? sum / k : double.NaN;
        }

        // The march lattice's mean opacity over the disc (lattice texel i, j at its cell's middle pixel; S0Probe.LatticeRows' rule).
        private static double DiscLattice(RenderTexture lat, double r, double h, int slot, int cell)
        {
            if (lat == null) return double.NaN;
            float[] px = Read(lat);
            double rPx = DiscPx(r, h), cx = 0.5 * W, cy = 0.5 * H, s = 0.0;
            int k = 0;
            for (int j = 0; j < lat.height; j++)
                for (int i = 0; i < lat.width; i++)
                {
                    double dx = cell * i + cell / 2 + 0.5 - cx, dy = cell * j + cell / 2 + 0.5 - cy;
                    if (dx * dx + dy * dy > rPx * rPx) continue;
                    double a = px[4 * (j * lat.width + i) + 3];
                    if (!(a >= 0.0)) a = 0.0;
                    s += Math.Min(a, 1.0);
                    k++;
                }
            return k > 0 ? s / k : double.NaN;
        }

        // The field's realised projected cover over the whole map rect on the CPU twin (as RealisedCover; the anchor chart's area weight
        // cos(y / R)).
        private static double RealisedCoverRect(DensityFieldSlice f, double r, int columns, System.Random rng)
        {
            FieldVerticalMap vm = f.Vertical;
            Atmospheres.DensityField.Stub.FieldWeatherMap m = f.Map;
            var s4 = new float[4];
            double hit = 0.0, wsum = 0.0;
            float clear;
            for (int c = 0; c < columns; c++)
            {
                float x = (float)(m.OriginXM + rng.NextDouble() * m.Nx * m.TexelM), y = (float)(m.OriginYM + rng.NextDouble() * m.Ny * m.TexelM);
                double w = Math.Cos(y / r);
                float zLo = float.MaxValue, zHi = float.MinValue;
                if (vm != null) vm.Sample(x, y, s4);
                foreach (FieldType t in f.Types)
                {
                    float lo = t.BaseM - 20f, hi = t.TopM + 20f;
                    if (vm != null)
                    {
                        lo = TerrainTransform.Forward(lo + s4[t.Index], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                        hi = TerrainTransform.Forward(hi + s4[t.Index], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                    }
                    zLo = Math.Min(zLo, lo);
                    zHi = Math.Max(zHi, hi);
                }
                bool covered = false;
                for (float z = zLo; z <= zHi && !covered; z += 10f)
                    covered = f.Sample(x, y, z, 2f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f;
                wsum += w;
                if (covered) hit += w;
            }
            return wsum > 0.0 ? hit / wsum : double.NaN;
        }

        // One view at a given pose (GF1: the anchor cell's nadir over its anchor).
        private IEnumerator ViewPose(FieldHostRenderer renderer, FieldHostFrame core, PlaceFrame place, MarchCamera pose, string id, double renderUt, string png)
        {
            core.Reset();
            int drawn = 0, queued = 0, firstQ = -1, lastQ = -1;
            int frames = FieldHostRenderer.LayFrames + FrameSettle;
            for (int i = 0; i < frames; i++)
            {
                HostFrame f = core.Step(World(pose, place, renderUt));
                renderer.SetTime(renderUt);
                // S0 P20 R4: the last frame also records the work kernel (after its composite, into its own targets: the picture is untouched)
                if (i == frames - 1) FieldHostRenderer.WorkRequests++;
                bool touched = FieldHostPlan.TouchesScreen(renderer.Frame(Cam, f, true, true));
                if (touched) drawn++;
                // CLEAN-1: the screen targets' VRAM in a settle frame without a work request (the previous view's work targets released
                // once their readbacks were in); recorded only, the frame is drawn as before
                if (i == WorkReleaseFrame)
                {
                    Sink.Info("fi.view." + id + ".targets_mb", renderer.TargetBytes / 1e6);
                    Sink.Info("fi.view." + id + ".work_targets_held", renderer.WorkTargetsHeld ? 1 : 0);
                }
                // S0 P20 L4-2 the settle frames the lane gate marched with MarchQueue
                if (touched && renderer.LastMarchQueued)
                {
                    queued++;
                    if (firstQ < 0) firstQ = i;
                    lastQ = i;
                }
                yield return Frames(1);
            }
            WorkLines.Add(id + " lane gate: " + queued + " of " + drawn + " drawn settle frames with MarchQueue (frames " + firstQ + " .. " + lastQ + " of "
                          + frames + ")");
            Sink.Info("fi.view." + id + ".frames_drawn", drawn);
            float[] px = Read(Cam.targetTexture);
            WritePng(px, png);
            Sink.Info("fi.view." + id + ".pixel_share_not_background", NotBackground(px));
            // S0 P20 R4 (FIELD-I1-R4 task 1): the march's work rows of the view's last frame (GPU counters, FieldWorkRows)
            FieldWorkRows work = renderer.ReadWorkNow();
            if (work != null)
            {
                work.Each("fi.view." + id + ".", (k, v) => Sink.Info(k, v));
                WorkLines.Add(id + " " + work.Line());
            }
            else WorkLines.Add(id + " work: not measured (the bundle has no MarchWork kernel)");
            // S0 P20 MARCH REGRESSION: the GPU segments at the still pose, after the picture (-fiTime N; 0 = off, the run as before)
            if (timeFrames > 0)
            {
                IEnumerator tv = TimeView(renderer, core, place, pose, id, renderUt);
                while (tv.MoveNext()) yield return tv.Current;
                // GPF-1 PRE-MEASURE (-fiRequeryAB 1): the same still pose with the march's re-queries off (MarchSettings.Requeries 0), the
                // upper bound of any deck-entry re-query saver (it can save at most the re-queried samples), and its work rows
                if (ArgD("-fiRequeryAB", 0) > 0.5)
                {
                    float keep = core.Settings.Requeries;
                    core.Settings.Requeries = 0f;
                    for (int i = 0; i < FrameSettle; i++)
                    {
                        HostFrame f = core.Step(World(pose, place, renderUt));
                        renderer.SetTime(renderUt);
                        renderer.Frame(Cam, f, true, true);
                        yield return Frames(1);
                    }
                    FieldWorkRows w0 = renderer.ReadWorkNow();
                    if (w0 != null)
                    {
                        w0.Each("fi.view." + id + "_req0.", (k, v) => Sink.Info(k, v));
                        WorkLines.Add(id + "_req0 " + w0.Line());
                    }
                    IEnumerator tv0 = TimeView(renderer, core, place, pose, id + "_req0", renderUt);
                    while (tv0.MoveNext()) yield return tv0.Current;
                    float[] px0 = Read(Cam.targetTexture);
                    WritePng(px0, png.Replace(".png", "-req0.png"));
                    core.Settings.Requeries = keep;
                }
            }
        }

        // S0 P20 MARCH REGRESSION THE TIMED VIEW (-fiTime N): N more frames at the view's still pose after its picture, with the host renderer's
        // segment markers (FieldHostRenderer.SegmentMark through the proxy's timestamp queries, WeatherGpuTimer; ids 101 + segment); the first
        // TimeWarm frames are dropped; per segment the median over the frames that carried every marker: fi.time.<view>.<segment>_ms
        // (light_fill, distance, march, accumulate, composite, field = their sum) and the frame's GPU total. The pictures stay those of the
        // settle frames (taken before); later views' pictures may differ from a run without -fiTime (more frames), so the picture check runs
        // without it.
        private int timeFrames;
        private const int TimeWarm = 16, TimeMarkerBase = 101;
        private readonly List<string> TimeLines = new List<string>();

        private IEnumerator TimeView(FieldHostRenderer renderer, FieldHostFrame core, PlaceFrame place, MarchCamera pose, string id, double renderUt)
        {
            FieldHostRenderer.SegmentMark = (cb, k) => WeatherGpuTimer.Mark(cb, TimeMarkerBase + k);
            var seg = new float[8];
            var parts = new List<double>[7];
            for (int i = 0; i < parts.Length; i++) parts[i] = new List<double>();
            int queued = 0, counted = 0;
            for (int i = 0; i < TimeWarm + timeFrames + 8 && parts[0].Count < timeFrames; i++)
            {
                HostFrame f = core.Step(World(pose, place, renderUt));
                renderer.SetTime(renderUt);
                renderer.Frame(Cam, f, true, true);
                // S0 P20 L4-2 the frames the lane gate marched with MarchQueue (after the warm frames)
                if (i >= TimeWarm)
                {
                    counted++;
                    if (renderer.LastMarchQueued) queued++;
                }
                yield return Frames(1);
                float tot;
                int frame;
                if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < TimeWarm) continue;
                int s1 = FieldHostRenderer.SegLightFill, s2 = FieldHostRenderer.SegDistance, s3 = FieldHostRenderer.SegMarch;
                int s4 = FieldHostRenderer.SegAccumulate, s5 = FieldHostRenderer.SegComposite;
                if (seg[s1] < 0f || seg[s2] < 0f || seg[s3] < 0f || seg[s4] < 0f || seg[s5] < 0f) continue;
                parts[0].Add(seg[s3]);
                parts[1].Add(seg[s1]);
                parts[2].Add(seg[s2]);
                parts[3].Add(seg[s4]);
                parts[4].Add(seg[s5]);
                parts[5].Add(seg[s1] + seg[s2] + seg[s3] + seg[s4] + seg[s5]);
                parts[6].Add(tot);
            }
            FieldHostRenderer.SegmentMark = null;
            string[] names = { "march", "light_fill", "distance", "accumulate", "composite", "field", "frame_total" };
            string line = id + " time (" + parts[0].Count + " frames, median ms):";
            for (int i = 0; i < names.Length; i++)
            {
                double m = Median(parts[i]);
                Sink.Info("fi.time." + id + "." + names[i] + "_ms", m);
                line += " " + names[i] + " " + Fs(m, "0.00");
            }
            Sink.Info("fi.time." + id + ".frames", parts[0].Count);
            // S0 P20 L4-2 the lane gate's state: the share of the frames marched lane-compacted and the newest measured active-lane share
            double qShare = counted > 0 ? (double)queued / counted : double.NaN;
            Sink.Info("fi.time." + id + ".queue_share", qShare);
            Sink.Info("fi.time." + id + ".lanes", renderer.LaneShare);
            line += " | lane gate: queue frames " + Fs(qShare, "0.00") + ", active lanes " + Fs(renderer.LaneShare, "0.000") + " ("
                    + (renderer.CanCompactLanes ? "MarchQueue in the bundle" : "no MarchQueue") + ")";
            TimeLines.Add(line);
            Debug.Log("WEATHERPLAYER field-i1 " + line);
        }

        private static double Median(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            var s = new List<double>(v);
            s.Sort();
            int n = s.Count;
            return (n & 1) == 1 ? s[n / 2] : 0.5 * (s[n / 2 - 1] + s[n / 2]);
        }

        // the views' work lines for the table (field-i1.txt)
        private readonly List<string> WorkLines = new List<string>();

        // APPLY HITCH THE APPLY FRAMES (-fiApplies N, default 0 = off; after the pictures and the timed views, before the cut): at the view
        // -fiApplyView (default low_above) N builds are applied in one frame (stage false: TakeApply + UpdateWeather, the path before the
        // staging) and then N staged (the game's ApplyFrame). The O3 weight steps by 2 BlendStep between two values after each apply, so a
        // build starts every MinRebuildRealS. Per frame its kind (base; stage; apply; after = the frame after the apply; relay = the next
        // LayFrames frames, the light volume's re-lay), its length (Time.unscaledDeltaTime of the next frame), the apply's main-thread ms
        // (FieldI1Feed / FieldHostRenderer timers) and, with the proxy, the GPU frame total and the light fill (the proxy hands back an
        // older frame: a GPU frame counts to the apply while it arrives within [first stage frame, apply + LayFrames + GpuLag]).
        // Rows fi.apply.<sync|staged>.*; a line per mode.
        private readonly List<string> ApplyLines = new List<string>();
        // [CLAUDE] frames the proxy's newest complete frame may lag behind the frame recorded
        private const int GpuLag = 4;

        private IEnumerator ApplyTiming(FieldI1Feed feed, GeneratorI1Host host, FieldHostRenderer renderer, FieldHostFrame core, PlaceFrame place, double sv,
            double renderUt, double weatherUt, int n, DensityFieldSlice field)
        {
            // CLEAN-1 (DUPLICATION-AUDIT 1.3, measured only): per apply the light volume's z range (FieldLightVolume.ShellRange, which
            // BindWeather sets before it asks the re-lay) and the vertical map's frame offsets per type (FrameLoM / FrameHiM) against the
            // previous apply's: does the volume's z range or frame change with every build?
            float pzb = renderer.LightZBase, pzt = renderer.LightZTop;
            float[] pFrame = FrameOffsets(field);
            int zChanged = 0, frameChanged = 0, measured = 0;
            double zMax = 0.0, frameMax = 0.0;
            string id = WeatherPass.Argument("-fiApplyView") ?? "low_above";
            MarchCamera pose = S0Views.Camera(id, core.Region.TopM, sv);
            bool gpu = WeatherGpuTimer.Available;
            if (gpu) FieldHostRenderer.SegmentMark = (cb, k) => WeatherGpuTimer.Mark(cb, TimeMarkerBase + k);
            var seg = new float[8];
            double du = 2.0 * FieldI1FeedCore.BlendStep * WeatherLattice.Reference.KeyframeSeconds;
            int lay = FieldHostRenderer.LayFrames;
            // odd: the weight away from the shown one (the first build starts at once); one step per apply
            int toggle = 1;
            foreach (bool staged in new[] { false, true })
            {
                string mode = staged ? "staged" : "sync";
                core.Reset();
                var baseMs = new List<double>();
                var seqMs = new List<double>();
                var stageMs = new List<double>();
                var applyMs = new List<double>();
                var afterMs = new List<double>();
                var relayMs = new List<double>();
                var cpuApply = new List<double>();
                var cpuTake = new List<double>();
                var cpuSet = new List<double>();
                var cpuUpload = new List<double>();
                var cpuStage = new List<double>();
                var gpuSeq = new List<double>();
                var gpuBase = new List<double>();
                var fillSeq = new List<double>();
                var fillBase = new List<double>();
                int applies = 0, oneFrame = 0, staging = 0, prevKind = -1, since = int.MaxValue;
                bool inSeq = false;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                // 32 warm frames at the pose first (the lay and the history), then until N applies and the relay after the last
                for (int i = 0; watch.Elapsed.TotalMinutes < 10.0; i++)
                {
                    if (prevKind >= 0)
                    {
                        double ms = Time.unscaledDeltaTime * 1000.0;
                        if (prevKind == 0) baseMs.Add(ms);
                        else
                        {
                            seqMs.Add(ms);
                            if (prevKind == 1) stageMs.Add(ms);
                            else if (prevKind == 2) applyMs.Add(ms);
                            else if (prevKind == 3) afterMs.Add(ms);
                            else relayMs.Add(ms);
                        }
                    }
                    if (applies >= n && since > lay + GpuLag) break;
                    int kind = -1;
                    if (i >= 32)
                    {
                        double wu = weatherUt + (toggle & 1) * du;
                        feed.Frame(host, wu, Time.realtimeSinceStartup, null);
                        FieldI1Feed.ApplyStep step = applies < n ? feed.ApplyFrame(renderer, staged) : FieldI1Feed.ApplyStep.None;
                        if (step == FieldI1Feed.ApplyStep.Staged)
                        {
                            kind = 1;
                            staging++;
                            inSeq = true;
                            cpuStage.Add(renderer.LastStageStepMs);
                        }
                        else if (step == FieldI1Feed.ApplyStep.Swapped || step == FieldI1Feed.ApplyStep.Updated)
                        {
                            kind = 2;
                            applies++;
                            toggle++;
                            since = 0;
                            inSeq = true;
                            if (step == FieldI1Feed.ApplyStep.Updated) oneFrame++;
                            // CLEAN-1 the z range and the frame offsets against the previous apply's
                            float zb = renderer.LightZBase, zt = renderer.LightZTop;
                            float[] offsets = FrameOffsets(field);
                            double dz = Math.Max(Math.Abs(zb - pzb), Math.Abs(zt - pzt)), df = 0.0;
                            for (int k = 0; k < offsets.Length && k < pFrame.Length; k++) df = Math.Max(df, Math.Abs(offsets[k] - pFrame[k]));
                            measured++;
                            if (dz > 0.0) zChanged++;
                            if (df > 0.0) frameChanged++;
                            zMax = Math.Max(zMax, dz);
                            frameMax = Math.Max(frameMax, df);
                            RelayLines.Add(mode + " apply " + applies + ": z " + Fs(zb, "0.000") + " .. " + Fs(zt, "0.000") + " m (change " + Fs(dz, "0.000")
                                           + " m), frame offsets [" + string.Join(", ", Array.ConvertAll(offsets, x => Fs(x, "0.000"))) + "] m (change " + Fs(df, "0.000") + " m)");
                            pzb = zb;
                            pzt = zt;
                            pFrame = offsets;
                            cpuApply.Add(feed.LastApplyMs);
                            cpuTake.Add(feed.LastTakeApplyMs);
                            if (step == FieldI1Feed.ApplyStep.Updated)
                            {
                                cpuSet.Add(renderer.LastSetPixelMs);
                                cpuUpload.Add(renderer.LastUploadMs);
                            }
                        }
                        else if (since != int.MaxValue)
                        {
                            since++;
                            kind = since == 1 ? 3 : since <= lay ? 4 : 0;
                            if (since > lay + GpuLag) inSeq = false;
                        }
                        else kind = 0;
                    }
                    HostFrame f = core.Step(World(pose, place, renderUt));
                    renderer.SetTime(renderUt);
                    renderer.Frame(Cam, f, true, true);
                    prevKind = kind;
                    yield return Frames(1);
                    float tot;
                    int fr;
                    if (gpu && WeatherGpuTimer.Read(seg, out tot, out fr) && i >= 32 + GpuLag)
                    {
                        float fill = seg[FieldHostRenderer.SegLightFill];
                        (inSeq ? gpuSeq : gpuBase).Add(tot);
                        if (fill >= 0f) (inSeq ? fillSeq : fillBase).Add(fill);
                    }
                }
                string p = "fi.apply." + mode + ".";
                int over = 0;
                foreach (double v in seqMs)
                    if (v > 1000.0 / 48.0) over++;
                Sink.Info(p + "applies", applies);
                Sink.Info(p + "one_frame_applies", oneFrame);
                Sink.Info(p + "stage_frames_per_apply", applies > 0 ? (double)staging / applies : double.NaN);
                Sink.Info(p + "base_frame_ms_median", Median(baseMs));
                Sink.Info(p + "base_frame_ms_max", MaxOf(baseMs));
                Sink.Info(p + "seq_frame_ms_max", MaxOf(seqMs));
                Sink.Info(p + "stage_frame_ms_max", MaxOf(stageMs));
                Sink.Info(p + "stage_frame_ms_median", Median(stageMs));
                Sink.Info(p + "apply_frame_ms_max", MaxOf(applyMs));
                Sink.Info(p + "after_frame_ms_max", MaxOf(afterMs));
                Sink.Info(p + "relay_frame_ms_max", MaxOf(relayMs));
                Sink.Info(p + "seq_frames_over_48", over);
                Sink.Info(p + "cpu_apply_ms_max", MaxOf(cpuApply));
                Sink.Info(p + "cpu_apply_ms_median", Median(cpuApply));
                Sink.Info(p + "cpu_takeapply_ms_max", MaxOf(cpuTake));
                Sink.Info(p + "cpu_setpixel_ms_max", MaxOf(cpuSet));
                Sink.Info(p + "cpu_upload_ms_max", MaxOf(cpuUpload));
                Sink.Info(p + "cpu_stage_step_ms_max", MaxOf(cpuStage));
                Sink.Info(p + "cpu_stage_step_ms_median", Median(cpuStage));
                Sink.Info(p + "gpu_total_ms_median_base", Median(gpuBase));
                Sink.Info(p + "gpu_total_ms_max_base", MaxOf(gpuBase));
                Sink.Info(p + "gpu_total_ms_max_seq", MaxOf(gpuSeq));
                Sink.Info(p + "light_fill_ms_median_base", Median(fillBase));
                Sink.Info(p + "light_fill_ms_max_seq", MaxOf(fillSeq));
                string line = id + " apply " + mode + ": " + applies + " applies (" + oneFrame + " in one frame, " + Fs(applies > 0 ? (double)staging / applies : double.NaN, "0.0")
                              + " staging frames each); frame ms: base median " + Fs(Median(baseMs), "0.00") + " max " + Fs(MaxOf(baseMs), "0.00")
                              + ", stage max " + Fs(MaxOf(stageMs), "0.00") + ", apply max " + Fs(MaxOf(applyMs), "0.00") + ", after max " + Fs(MaxOf(afterMs), "0.00")
                              + ", relay max " + Fs(MaxOf(relayMs), "0.00") + ", sequence max " + Fs(MaxOf(seqMs), "0.00") + " (" + over + " over 20.83)"
                              + "; main thread ms: apply max " + Fs(MaxOf(cpuApply), "0.00") + " (TakeApply " + Fs(MaxOf(cpuTake), "0.00") + ", SetPixelData "
                              + Fs(MaxOf(cpuSet), "0.00") + ", Apply " + Fs(MaxOf(cpuUpload), "0.00") + "), stage step max " + Fs(MaxOf(cpuStage), "0.00")
                              + " median " + Fs(Median(cpuStage), "0.00") + "; GPU total ms: base median " + Fs(Median(gpuBase), "0.00") + " max " + Fs(MaxOf(gpuBase), "0.00")
                              + ", apply window max " + Fs(MaxOf(gpuSeq), "0.00") + "; light fill ms: base median " + Fs(Median(fillBase), "0.00")
                              + ", apply window max " + Fs(MaxOf(fillSeq), "0.00");
                ApplyLines.Add(line);
                Debug.Log("WEATHERPLAYER field-i1 " + line);
            }
            FieldHostRenderer.SegmentMark = null;
            Sink.Info("fi.relay.applies_measured", measured);
            Sink.Info("fi.relay.z_range_changed", zChanged);
            Sink.Info("fi.relay.z_range_change_m_max", zMax);
            Sink.Info("fi.relay.frame_changed", frameChanged);
            Sink.Info("fi.relay.frame_change_m_max", frameMax);
            ApplyLines.Add("light re-lay per apply (CLEAN-1, measured): " + measured + " applies, z range changed in " + zChanged + " (max " + Fs(zMax, "0.000")
                           + " m), frame offsets changed in " + frameChanged + " (max " + Fs(frameMax, "0.000") + " m)");
            ApplyLines.AddRange(RelayLines);
        }

        // CLEAN-1 the re-lay measurement's lines (one per apply)
        private readonly List<string> RelayLines = new List<string>();

        // the vertical map's frame offsets per type (FrameLoM, FrameHiM of type 0, then type 1, ...; empty without a vertical map)
        private static float[] FrameOffsets(DensityFieldSlice field)
        {
            if (field.Vertical == null) return new float[0];
            var o = new float[2 * field.Types.Length];
            for (int t = 0; t < field.Types.Length; t++)
            {
                o[2 * t] = field.Vertical.FrameLoM(t);
                o[2 * t + 1] = field.Vertical.FrameHiM(t);
            }
            return o;
        }

        private static double MaxOf(List<double> v)
        {
            double m = double.NaN;
            foreach (double x in v) m = double.IsNaN(m) ? x : Math.Max(m, x);
            return m;
        }

        // The field's realised projected cover in a band on the CPU twin: columns at random chart points of the band (x over the chart, y
        // over the band's latitudes inside the chart), weighted by cos(lat); a column counts when c_vol > 0.5 at any height through both
        // types' real slabs (the vertical map's offsets and terrain transform), 10 m steps [CLAUDE].
        private static double RealisedCover(DensityFieldSlice f, int latLo, int columns, System.Random rng)
        {
            FieldVerticalMap vm = f.Vertical;
            double r = StubPlace.HomeRadiusM, lat0 = StubPlace.LatitudeDeg;
            double half = 0.5 * f.Map.Nx * f.Map.TexelM;
            double yLo = Math.Max(-half, (latLo - lat0) * Math.PI / 180.0 * r), yHi = Math.Min(half, (latLo + FieldI1Reader.BandDeg - lat0) * Math.PI / 180.0 * r);
            if (!(yHi > yLo)) return double.NaN;
            var s4 = new float[4];
            double hit = 0.0, wsum = 0.0;
            float clear;
            for (int c = 0; c < columns; c++)
            {
                float x = (float)((rng.NextDouble() * 2.0 - 1.0) * half), y = (float)(yLo + rng.NextDouble() * (yHi - yLo));
                double w = Math.Cos((lat0 + y / r * 180.0 / Math.PI) * Math.PI / 180.0);
                float zLo = float.MaxValue, zHi = float.MinValue;
                if (vm != null) vm.Sample(x, y, s4);
                foreach (FieldType t in f.Types)
                {
                    float lo = t.BaseM - 20f, hi = t.TopM + 20f;
                    if (vm != null)
                    {
                        lo = TerrainTransform.Forward(lo + s4[t.Index], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                        hi = TerrainTransform.Forward(hi + s4[t.Index], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                    }
                    zLo = Math.Min(zLo, lo);
                    zHi = Math.Max(zHi, hi);
                }
                bool covered = false;
                for (float z = zLo; z <= zHi && !covered; z += 10f)
                    covered = f.Sample(x, y, z, 2f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f;
                wsum += w;
                if (covered) hit += w;
            }
            return wsum > 0.0 ? hit / wsum : double.NaN;
        }

        // The game's world for a body-frame pose (P07HostScene.World: the body off the origin, turned and mirrored as KSP gives it).
        private HostPose World(MarchCamera cam, PlaceFrame place, double ut)
        {
            var b = new Double3(-123456.75, 34567.125, 712345.5);
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            Func<Double3, Double3> rot = v => S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            Double3 sun = (place.East * e + place.North * n + place.Up * u) * 1.5e11;
            double rad = place.RadiusM;
            return new HostPose
            {
                CameraWorld = b + rot(cam.Position),
                ForwardWorld = rot(cam.Forward),
                UpWorld = rot(cam.Up),
                RightWorld = Double3.Cross(rot(cam.Up), rot(cam.Forward)),
                SunWorld = b + rot(sun),
                Body = BodyFrame.FromSurfacePoints(b, b + rot(new Double3(rad, 0, 0)), b + rot(new Double3(0, rad, 0)), b + rot(new Double3(0, 0, rad))),
                FovYDeg = Cam.fieldOfView,
                Width = Cam.pixelWidth,
                Height = Cam.pixelHeight,
                DisplayHeight = Cam.pixelHeight,
                RenderUt = ut,
            };
        }

        private static float[] Read(RenderTexture rt)
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("readback failed: " + rt.name);
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        private double NotBackground(float[] px)
        {
            Color bg = Cam.backgroundColor;
            int n = 0, total = px.Length / 4;
            for (int i = 0; i < total; i++)
                if (Math.Abs(px[4 * i] - bg.r) > 1f / 255f || Math.Abs(px[4 * i + 1] - bg.g) > 1f / 255f || Math.Abs(px[4 * i + 2] - bg.b) > 1f / 255f) n++;
            return n / (double)total;
        }

        private void WritePng(float[] rgba, string file)
        {
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false, true);
            var px = new Color32[W * H];
            for (int i = 0; i < W * H; i++)
                px[i] = new Color32(B(rgba[i * 4]), B(rgba[i * 4 + 1]), B(rgba[i * 4 + 2]), 255);
            tex.SetPixels32(px);
            tex.Apply();
            Directory.CreateDirectory(Output);
            string path = Path.Combine(Output, file);
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
            Debug.Log("WEATHERPLAYER field-i1 picture (player, parity not proven; stand-in light): " + path);
        }

        private static byte B(float v)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }
    }
}
