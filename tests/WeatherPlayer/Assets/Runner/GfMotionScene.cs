using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using M = ReDefinition.Atmospheres.DensityField.Host.ReconMotionMetrics;

namespace ReDefinition.WeatherPlayer
{
    // SAV-1 ITEM 0 (d) THE MOTION TOOL "gf-motion" (SAVINGS-DESIGN rev 2 5 item 0 (d) and 6; re-check R3; DECISIONS D-GF-66 (b) / (g)): the
    // deleted -fiMotion mode of FieldI1Scene (a4fd0cf4^: MotionCell / MotionPose / MotionCompare) restored on the GAME HOST's renderer and
    // frame core (FieldHostRenderer, FieldHostFrame; GfV8cScene's setup), deterministic. The field reads a CPU-built weather chain uploaded
    // bit for bit (FieldChainRead.FromFunction): a deck of cover DeckCover and a Cu field of 60 km cells (0 .. CuMax). Per pose (-gmPoses,
    // default flight_20km = the heavy poses' geometry 20 km / pitch -28, and low_above), per motion (-gmMotions: pan20, pan90 = a yaw about
    // the local vertical at 20 / 90 deg/s; fly300 = 300 m/s along the horizontal forward), MotionFrames frames at MotionFps after the lay and
    // FrameSettle still frames, render UT advancing at 60 fps; the accumulation (premultiplied colour + a) is read at the motion's middle and
    // last frame (samples k 0, 1) and compared with:
    //   R    the REFERENCE: the same pose and UT rendered still with cell 1 (FieldHostFrame.FullRays) for LayFrames + RefFrames frames, built
    //        for the sampled frames only (re-check R3), shared by every variant
    //   own  the variant's own converged still (LayFrames + FrameSettle frames; cells 3 and 4: the D-GF-8 definition, for comparison with
    //        the .93-.95 / .76-.88 of the deleted scene)
    // Variants (-gmCells, default 3,4; -gmSplit, default clamp_off,point,motion_off on cell -gmSplitCell 4): the cause split's switches
    // FieldHostRenderer.ReconClampOff / ReconPointHistory / ReconMotionWeightOff. Metrics (ReconMotionMetrics): ghost energy (trailing 16 px
    // behind R's edges along each edge's screen motion, / 16 C(e)), edge width (10-90 %, median, A against R), warped residual (A(N-1) at
    // the previous-frame position of A(N)'s cloud point at its d_c, / the local opacity range; median, p95; the wind's shift over 1/60 s is
    // left out: < 0.2 m), sharpness / error against R and against the own still. OCCLUDER ROW (-gmOccluder 1, default): the first pose under
    // pan90, cells 3 and 4, with a near opaque box (OccluderM ahead, OccluderSizeM wide, centred on the screen) in Unity's depth: the ghost
    // over the box's pixels within 16 px of its edge (no cloud trail over the nearer object) and its validity rows; A1 R1: a thin rod
    // (~1.9 px, thinner than the lattice step) beside it, rows thin_alpha / thin_alpha_ref / thin_bg_ref (cloud on the rod's pixels: the
    // depth-blind fallback painted the cloud behind it there). A1 R2 CUT ROW (-gmCut 1, default): the product settled at the first pose, one
    // frame at the second pose (or the first turned by CutYawDeg) after FieldHostFrame.CutReset and as a control without it: rows
    // gm.cut.{reset, history_valid, err_ref, alpha_diff_control}, gm.cut_control.{history_valid, err_ref}.
    // Rows gm.<pose>.<motion>.<variant>.k<k>.{ghost, width_a, width_r, width_excess, warp_median, warp_p95, warp_px, sharp_ref, err_ref,
    // sharp_own, err_own, mask_share, edges} and their means over k gm.<pose>.<motion>.<variant>.*; occluder gm.occ.<variant>.k<k>.*. Table
    // gf-motion.txt, pictures gf-motion-*.png. KSP is not involved; timing is not measured here (the game's sav0 start does that).
    // -mode scene -scene gf-motion -atmoBundle <atmospheres.shaders> [-tablesDir <folder>] [-gmPoses a,b] [-gmMotions a,b] [-gmCells 3,4]
    // [-gmSplit clamp_off,point,motion_off|none] [-gmSplitCell 4] [-gmFrames 120] [-gmRefFrames 64] [-gmOccluder 0|1] [-gmCut 0|1] [-gmEdgeEvery 2]
    [WeatherScene("gf-motion")]
    public sealed class GfMotionScene : WeatherSceneBase
    {
        private const int W = 1920, H = 1080;
        private const double FovDeg = 60.0, MotionFps = 60.0, PanSlowDegS = 20.0, PanFastDegS = 90.0, FlyMs = 300.0, RenderUt = 100.0;
        private const int FrameSettle = 96;
        // [CLAUDE] the CPU weather: deck cover 0.85 (SAVINGS-DESIGN 5 item 0 (d)), Cu cells of ~60 km up to 0.65
        private const float DeckCover = 0.85f, CuMax = 0.65f;
        // [CLAUDE] the occluder: a box 16 m wide, 50 m ahead (a vessel near the camera: ~178 px half-width at 1080 rows, 60 deg)
        private const float OccluderM = 50f, OccluderSizeM = 16f;
        private const int OccluderLayer = 30;
        // A1 R1 [CLAUDE] the THIN occluder beside the box: a vertical rod 0.1 m wide, 20 m tall, 20 m left of the axis, 50 m ahead (~1.9 px
        // wide, thinner than the lattice step of cells 3 and 4: an antenna / strut), in the same occluder pass
        private const float ThinXM = -20f, ThinWidthM = 0.1f, ThinHeightM = 20f;
        // A1 R2: the cut row's camera jump [CLAUDE]: the second pose of -gmPoses (a vessel switch to another view), else the first turned
        // by this yaw about the local vertical
        private const double CutYawDeg = 120.0;

        private FieldHostRenderer renderer;
        private FieldHostFrame core;
        private HostFrame lastFrame;
        private PlaceFrame place;
        private int motionFrames, refFrames, edgeEvery;
        private readonly List<string> table = new List<string>();
        // D-GF-71: the occluder row counts only where the reference shows no cloud over the box (mean opacity below this)
        private const double OccluderValidAlpha = 0.05;
        private bool occluderValid;

        private static string Fs(double v, string f = "0.0000")
        {
            return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture);
        }

        private static double ArgD(string name, double dflt)
        {
            double v;
            string s = WeatherPass.Argument(name);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static string[] ArgList(string name, string dflt)
        {
            string s = WeatherPass.Argument(name) ?? dflt;
            return s == "none" || s.Length == 0 ? new string[0] : s.Split(',');
        }

        // the Cu field: smooth cells of ~60 km on a 600 km body (unit L0-frame direction x, y, z)
        private static float CuAt(double x, double y, double z)
        {
            double v = Math.Sin(60.0 * x + 1.3) * Math.Sin(57.0 * y + 0.4) * Math.Sin(61.0 * z + 2.1);
            return (float)Math.Max(0.0, Math.Min(CuMax, 0.2 + 0.6 * v));
        }

        private sealed class Variant
        {
            internal string Name;
            internal int Cell;
            internal bool ClampOff, Point, MotionOff, Own, VarianceClip;
        }

        private sealed class Sample
        {
            internal MarchCamera Pose, PrevPose;
            internal double Ut;
            internal float[] Ref, RefDist;
            internal int Frame;
        }

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            Sink.Flag("gm.bundle_given", !string.IsNullOrEmpty(bundle) && File.Exists(bundle));
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle)) yield break;
            AtmosphereShaders.Reset(bundle);
            string error;
            renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("gm.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER gf-motion: " + error);
                yield break;
            }
            motionFrames = (int)Math.Max(8, ArgD("-gmFrames", 120));
            refFrames = (int)Math.Max(16, ArgD("-gmRefFrames", 64));
            edgeEvery = (int)Math.Max(1, ArgD("-gmEdgeEvery", 2));
            var target = new RenderTexture(W, H, 24, RenderTextureFormat.DefaultHDR) { name = "gf-motion target" };
            target.Create();
            Cam.targetTexture = target;
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.2f, 0.3f, 0.45f, 1f);
            Cam.cullingMask = 0;
            Cam.fieldOfView = (float)FovDeg;
            // D-GF-71 (SAV1-METRIC-CHECK F7): a finite far plane (1e7 / 0.5 rounded P22 to -1 in float: far = inf, no depth ended a ray, the
            // occluder rows void); the march's reach does not depend on Unity's far
            Cam.farClipPlane = 1e6f;

            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, ScaleSheet.ProductVariant);
            var surface = new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK);
            StubI1 stub = StubI1.Paint(sheet, surface.ColumnAt(StubPlace.LatitudeDeg));
            string tables = WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables");
            string note;
            float[] ceiling;
            DensityFieldSlice field = FieldTables.BuildProduct(stub, WeatherDefinitionPart.Compute(sheet, surface, 0UL), tables, out ceiling, out note);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            renderer.Bind(field, place, noise, ceiling);
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            core = new FieldHostFrame(place, FieldHostFrame.RegionOf(field, place, 0f), FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium), lv);
            float b0 = field.Types[0].BaseM, b1 = field.Types[1].BaseM;
            FieldChainRead weather = FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
            {
                c[0] = CuAt(x, y, z);
                c[1] = DeckCover;
                h[0] = c[0] * b0;
                h[1] = c[1] * b1;
            });
            weather.SetFrame(place, b0, b1);
            Texture2DArray[] chainTex = FieldChainBinding.Upload(weather);
            renderer.SetChain(chainTex[0], chainTex[1], weather.N);
            renderer.SetTerrainChain(null, null, 0f, 0f);
            field.Vertical = null;
            field.SetWeather(weather);
            double sv = sheet.Sv;
            table.Add("gf-motion: tables " + note + "; deck " + DeckCover + ", Cu cells <= " + CuMax + ", " + W + "x" + H + ", " + motionFrames + " frames at "
                      + MotionFps + " fps, reference cell 1 x " + refFrames + " frames, N_max " + core.Settings.NMax);

            var variants = new List<Variant>();
            foreach (string c in ArgList("-gmCells", "3,4"))
            {
                int cell = int.Parse(c, CultureInfo.InvariantCulture);
                variants.Add(new Variant { Name = "c" + cell, Cell = cell, Own = true });
            }
            int splitCell = (int)ArgD("-gmSplitCell", FieldHostFrame.SparseCell);
            foreach (string s in ArgList("-gmSplit", "clamp_off,point,motion_off"))
                variants.Add(new Variant { Name = "c" + splitCell + "_" + s, Cell = splitCell, ClampOff = s == "clamp_off", Point = s == "point", MotionOff = s == "motion_off",
                    VarianceClip = s == "v1b", Own = s == "v1b" });
            string[] poses = ArgList("-gmPoses", "flight_20km,low_above");
            string[] motions = ArgList("-gmMotions", "pan20,pan90,fly300");
            foreach (string id in poses)
            {
                MarchCamera basePose = S0Views.Camera(id, core.Region.TopM, sv);
                basePose = new MarchCamera(basePose.Position, basePose.Forward, basePose.Up, FovDeg, W, H);
                foreach (string motion in motions)
                    yield return MotionCase(id, motion, basePose, variants, false);
            }
            if (ArgD("-gmOccluder", 1) > 0.5 && poses.Length > 0)
            {
                MarchCamera basePose = S0Views.Camera(poses[0], core.Region.TopM, sv);
                basePose = new MarchCamera(basePose.Position, basePose.Forward, basePose.Up, FovDeg, W, H);
                yield return MotionCase(poses[0], "pan90", basePose, variants.FindAll(v => v.Own), true);
            }
            if (ArgD("-gmCut", 1) > 0.5 && poses.Length > 0)
            {
                MarchCamera a = S0Views.Camera(poses[0], core.Region.TopM, sv);
                a = new MarchCamera(a.Position, a.Forward, a.Up, FovDeg, W, H);
                MarchCamera b;
                if (poses.Length > 1)
                {
                    b = S0Views.Camera(poses[1], core.Region.TopM, sv);
                    b = new MarchCamera(b.Position, b.Forward, b.Up, FovDeg, W, H);
                }
                else
                {
                    Double3 up = a.Position.Normalized;
                    double yaw = CutYawDeg * Math.PI / 180.0;
                    b = new MarchCamera(a.Position, S0MarchPoses.Rotate(a.Forward, up, yaw), S0MarchPoses.Rotate(a.Up, up, yaw), FovDeg, W, H);
                }
                yield return CutCase(a, b);
            }
            ResetSwitches();
            field.SetWeather(null);
            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "gf-motion.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            renderer.Dispose();
            foreach (Texture2DArray t in chainTex) UnityEngine.Object.Destroy(t);
            Cam.targetTexture = null;
            target.Release();
            AtmosphereShaders.Reset();
            Sink.Flag("gm.completed", true);
        }

        // the product's switches (D-GF-80: cell 4 + V1b; SAV1-CHECK fix 2: a later scene in the same player process renders the product)
        private static void ResetSwitches()
        {
            FieldHostFrame.FullRays = false;
            FieldHostFrame.SparseRays = FieldHostFrame.SparseRaysDefault;
            FieldHostRenderer.ReconClampOff = false;
            FieldHostRenderer.ReconPointHistory = false;
            FieldHostRenderer.ReconMotionWeightOff = false;
            FieldHostRenderer.ReconVarianceClip = FieldHostRenderer.ReconVarianceClipDefault;
        }

        // the cell switches of a variant (cell 1: the reference)
        private static void SetCell(int cell)
        {
            FieldHostFrame.FullRays = cell == FieldHostFrame.FullCell;
            FieldHostFrame.SparseRays = cell == FieldHostFrame.SparseCell;
        }

        // one pose and motion: the references at the sampled frames, then every variant's motion, its metrics and rows
        private IEnumerator MotionCase(string id, string motion, MarchCamera basePose, List<Variant> variants, bool occluder)
        {
            GameObject box = null;
            bool[] mask = null;
            GameObject rod = null;
            bool[] thinMask = null;
            if (occluder)
            {
                box = GameObject.CreatePrimitive(PrimitiveType.Cube);
                box.name = "gf-motion occluder";
                box.layer = OccluderLayer;
                box.transform.SetParent(Cam.transform, false);
                box.transform.localPosition = new Vector3(0f, 0f, OccluderM);
                box.transform.localRotation = Quaternion.identity;
                box.transform.localScale = Vector3.one * OccluderSizeM;
                rod = GameObject.CreatePrimitive(PrimitiveType.Cube);
                rod.name = "gf-motion thin occluder";
                rod.layer = OccluderLayer;
                rod.transform.SetParent(Cam.transform, false);
                rod.transform.localPosition = new Vector3(ThinXM, 0f, OccluderM);
                rod.transform.localRotation = Quaternion.identity;
                rod.transform.localScale = new Vector3(ThinWidthM, ThinHeightM, ThinWidthM);
                Cam.cullingMask = 1 << OccluderLayer;
                mask = OccluderMask();
                thinMask = ThinMask();
            }
            string tag = occluder ? "gm.occ." : "gm." + id + "." + motion + ".";
            var samples = new List<Sample>();
            foreach (int m in new[] { motionFrames / 2, motionFrames - 1 })
                samples.Add(new Sample { Frame = m, Pose = MotionPose(basePose, motion, m), PrevPose = MotionPose(basePose, motion, m - 1), Ut = RenderUt + m / MotionFps });
            // R: cell 1, still, for the sampled frames only (re-check R3)
            ResetSwitches();
            SetCell(FieldHostFrame.FullCell);
            // the reference keeps the plain box clamp (as in the D-GF-69 / D-GF-71 runs)
            FieldHostRenderer.ReconVarianceClip = false;
            foreach (Sample s in samples)
            {
                core.Reset();
                for (int i = 0; i < FieldHostRenderer.LayFrames + refFrames; i++) yield return Draw(s.Pose, s.Ut);
                s.Ref = Read(renderer.AccumulatedColour);
                s.RefDist = Read(renderer.AccumulatedDistance);
                WritePng(Read(Cam.targetTexture), "gf-motion-" + Tag(occluder, id, motion) + "-ref-k" + samples.IndexOf(s) + ".png");
            }
            if (occluder) OccluderValidity(samples[0].Ref, mask);
            foreach (Variant v in variants)
            {
                ResetSwitches();
                SetCell(v.Cell);
                FieldHostRenderer.ReconClampOff = v.ClampOff;
                FieldHostRenderer.ReconPointHistory = v.Point;
                FieldHostRenderer.ReconMotionWeightOff = v.MotionOff;
                FieldHostRenderer.ReconVarianceClip = v.VarianceClip;
                // the motion: the lay and FrameSettle frames at the start pose, then the moving frames (render UT at 60 fps)
                core.Reset();
                int settle = FieldHostRenderer.LayFrames + FrameSettle;
                var moving = new Dictionary<int, float[]>();
                var movingPrev = new Dictionary<int, float[]>();
                var movingDist = new Dictionary<int, float[]>();
                for (int i = 0; i < settle + motionFrames; i++)
                {
                    int m = Math.Max(0, i - settle);
                    double ut = RenderUt + m / MotionFps;
                    yield return Draw(MotionPose(basePose, motion, m), ut);
                    if (i < settle) continue;
                    foreach (Sample s in samples)
                    {
                        if (m == s.Frame - 1) movingPrev[s.Frame] = Read(renderer.AccumulatedColour);
                        if (m != s.Frame) continue;
                        moving[s.Frame] = Read(renderer.AccumulatedColour);
                        movingDist[s.Frame] = Read(renderer.AccumulatedDistance);
                        WritePng(Read(Cam.targetTexture), "gf-motion-" + Tag(occluder, id, motion) + "-" + v.Name + "-f" + m + ".png");
                    }
                }
                // the own still at each sampled pose (cells 3 / 4: the D-GF-8 definition)
                var own = new Dictionary<int, float[]>();
                if (v.Own)
                    foreach (Sample s in samples)
                    {
                        core.Reset();
                        for (int i = 0; i < settle; i++) yield return Draw(s.Pose, s.Ut);
                        own[s.Frame] = Read(renderer.AccumulatedColour);
                    }
                var sum = new Dictionary<string, double>();
                var count = new Dictionary<string, int>();
                for (int k = 0; k < samples.Count; k++)
                {
                    Sample s = samples[k];
                    float[] a = moving[s.Frame];
                    string p = tag + v.Name + ".k" + k + ".";
                    var rows = new Dictionary<string, double>();
                    List<M.Edge> edges = M.Edges(s.Ref, W, H);
                    rows["edges"] = edges.Count;
                    Sample sc = s;
                    M.PixelVector motionAt = (int x, int y, out double vx, out double vy) => ScreenMotion(sc, x, y, out vx, out vy);
                    float[] still;
                    own.TryGetValue(s.Frame, out still);
                    // D-GF-71: ghost_own (the bar row: the own still's pixel-matched difference from R taken out), ghost_raw (rev 2 as
                    // written), ghost_lead (the band ahead; a record)
                    double ghostOwn, ghostLead;
                    rows["ghost_raw"] = M.Ghost(a, s.Ref, still, W, H, edges, motionAt, out ghostOwn, out ghostLead);
                    rows["ghost_own"] = ghostOwn;
                    rows["ghost_lead"] = ghostLead;
                    // D-GF-71: widths over the edges valid in both pictures (paired), with the valid counts
                    double wa, wr;
                    int pairs, va, vr;
                    M.PairedWidthMedians(a, s.Ref, W, H, edges, edgeEvery, out wa, out wr, out pairs, out va, out vr);
                    rows["width_a"] = wa;
                    rows["width_r"] = wr;
                    rows["width_excess"] = wa - wr;
                    rows["width_pairs"] = pairs;
                    rows["width_valid_a"] = va;
                    rows["width_valid_r"] = vr;
                    float[] dist = movingDist[s.Frame];
                    M.PixelVector source = (int x, int y, out double sx, out double sy) => PreviousPixel(sc, dist, x, y, out sx, out sy);
                    double med, p95;
                    int px;
                    float[] prev;
                    if (movingPrev.TryGetValue(s.Frame, out prev))
                    {
                        M.WarpedResidual(a, prev, W, H, source, out med, out p95, out px);
                        rows["warp_median"] = med;
                        rows["warp_p95"] = p95;
                        rows["warp_px"] = px;
                    }
                    double err, sharp, share;
                    M.SharpnessError(a, s.Ref, W, H, out err, out sharp, out share);
                    rows["sharp_ref"] = sharp;
                    rows["err_ref"] = err;
                    rows["mask_share"] = share;
                    if (still != null)
                    {
                        M.SharpnessError(a, still, W, H, out err, out sharp, out share);
                        rows["sharp_own"] = sharp;
                        rows["err_own"] = err;
                        // the variant's own still's width on R's edges, paired with A (motion widening = width_a_own - width_own)
                        double wao, wo;
                        int po, vao, vo;
                        M.PairedWidthMedians(a, still, W, H, edges, edgeEvery, out wao, out wo, out po, out vao, out vo);
                        rows["width_own"] = wo;
                        rows["width_motion"] = wao - wo;
                        rows["width_own_pairs"] = po;
                    }
                    // D-GF-71: the occluder ghost only where the box ends the reference's rays (occluder_valid), else NaN
                    if (occluder)
                    {
                        rows["occluder_valid"] = occluderValid ? 1.0 : 0.0;
                        rows["occluder_ghost"] = occluderValid ? M.OccluderGhost(a, s.Ref, W, H, mask) : double.NaN;
                        // A1 R1: the thin rod's pixels: the accumulation's mean opacity on them (the fix: ~ the reference's, ~0; the
                        // depth-blind fallback: ~ the cloud beside the rod) and the reference's cloud 3-6 px beside it (the row's validity)
                        rows["thin_alpha"] = MeanAlpha(a, thinMask, 0);
                        rows["thin_alpha_ref"] = MeanAlpha(s.Ref, thinMask, 0);
                        rows["thin_bg_ref"] = MeanAlpha(s.Ref, thinMask, 3);
                    }
                    var line = new System.Text.StringBuilder(p.TrimEnd('.') + ":");
                    foreach (KeyValuePair<string, double> kv in rows)
                    {
                        Sink.Info(p + kv.Key, kv.Value);
                        line.Append(' ').Append(kv.Key).Append(' ').Append(Fs(kv.Value));
                        if (double.IsNaN(kv.Value)) continue;
                        double t;
                        sum[kv.Key] = (sum.TryGetValue(kv.Key, out t) ? t : 0.0) + kv.Value;
                        int n;
                        count[kv.Key] = (count.TryGetValue(kv.Key, out n) ? n : 0) + 1;
                    }
                    table.Add(line.ToString());
                    Debug.Log("WEATHERPLAYER gf-motion " + line);
                }
                foreach (KeyValuePair<string, double> kv in sum) Sink.Info(tag + v.Name + "." + kv.Key, kv.Value / count[kv.Key]);
            }
            ResetSwitches();
            if (box != null)
            {
                UnityEngine.Object.Destroy(box);
                if (rod != null) UnityEngine.Object.Destroy(rod);
                Cam.cullingMask = 0;
            }
        }

        // A1 R2 THE CUT ROW (the product: cell 4 + V1b): the motion's settle frames at pose a, then ONE frame at pose b after
        // FieldHostFrame.CutReset with a reason (the game host's call with SharedFrame's reset) and, as the control, the same without it.
        // Rows gm.cut.{reset, history_valid, err_ref, alpha_diff_control} and gm.cut_control.{history_valid, err_ref}: the cut frame has no
        // history (history_valid 0), its accumulation is the fresh lattice estimate; the control keeps the old view's reprojected history.
        // err_ref against the cell-1 still at b. Pictures gf-motion-cut-{ref, cut, control}.png.
        private IEnumerator CutCase(MarchCamera a, MarchCamera b)
        {
            ResetSwitches();
            SetCell(FieldHostFrame.FullCell);
            FieldHostRenderer.ReconVarianceClip = false;
            core.Reset();
            for (int i = 0; i < FieldHostRenderer.LayFrames + refFrames; i++) yield return Draw(b, RenderUt);
            float[] r = Read(renderer.AccumulatedColour);
            WritePng(Read(Cam.targetTexture), "gf-motion-cut-ref.png");
            var pictures = new Dictionary<bool, float[]>();
            foreach (bool cut in new[] { true, false })
            {
                ResetSwitches();
                core.Reset();
                for (int i = 0; i < FieldHostRenderer.LayFrames + FrameSettle; i++) yield return Draw(a, RenderUt);
                bool reset = cut && core.CutReset("gf-motion cut", false);
                yield return Draw(b, RenderUt);
                float[] acc = Read(renderer.AccumulatedColour);
                pictures[cut] = acc;
                WritePng(Read(Cam.targetTexture), "gf-motion-cut-" + (cut ? "cut" : "control") + ".png");
                string p = cut ? "gm.cut." : "gm.cut_control.";
                double err, sharp, share;
                M.SharpnessError(acc, r, W, H, out err, out sharp, out share);
                if (cut) Sink.Info(p + "reset", reset ? 1.0 : 0.0);
                Sink.Info(p + "history_valid", lastFrame.HistoryValid ? 1.0 : 0.0);
                Sink.Info(p + "err_ref", err);
                table.Add(p.TrimEnd('.') + ": " + (cut ? "reset " + (reset ? 1 : 0) + " " : "") + "history_valid " + (lastFrame.HistoryValid ? 1 : 0)
                          + " err_ref " + Fs(err));
            }
            double diff = 0.0;
            for (int i = 0; i < W * H; i++) diff += Math.Abs(pictures[true][4 * i + 3] - pictures[false][4 * i + 3]);
            Sink.Info("gm.cut.alpha_diff_control", diff / (W * H));
            table.Add("gm.cut: alpha_diff_control " + Fs(diff / (W * H)));
            ResetSwitches();
        }

        // the mean opacity over the mask's pixels (ring 0), or over the pixels ring .. 2 ring px left / right of them outside it
        private static double MeanAlpha(float[] a, bool[] mask, int ring)
        {
            if (a == null || mask == null) return double.NaN;
            double s = 0.0;
            int n = 0;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    bool take;
                    if (ring == 0) take = mask[i];
                    else
                    {
                        take = false;
                        if (!mask[i])
                            for (int k = ring; k <= 2 * ring && !take; k++)
                                take = (x - k >= 0 && mask[i - k]) || (x + k < W && mask[i + k]);
                    }
                    if (!take) continue;
                    s += a[4 * i + 3];
                    n++;
                }
            return n > 0 ? s / n : double.NaN;
        }

        // the thin rod's pixels (pixel centres within its projected width and height; the rod's depth 0.1 m is negligible at 50 m)
        private bool[] ThinMask()
        {
            double f = 0.5 * H / Math.Tan(0.5 * FovDeg * Math.PI / 180.0);
            double cx = 0.5 * W + f * ThinXM / OccluderM, halfW = f * 0.5 * ThinWidthM / OccluderM, halfH = f * 0.5 * ThinHeightM / OccluderM;
            var mask = new bool[W * H];
            int count = 0;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    bool m = Math.Abs(x + 0.5 - cx) <= halfW && Math.Abs(y + 0.5 - 0.5 * H) <= halfH;
                    mask[y * W + x] = m;
                    if (m) count++;
                }
            Sink.Info("gm.occ.thin_half_px", halfW);
            Sink.Info("gm.occ.thin_pixels", count);
            return mask;
        }

        private static string Tag(bool occluder, string id, string motion)
        {
            return (occluder ? "occ-" : "") + id + "-" + motion;
        }

        private IEnumerator Draw(MarchCamera pose, double ut)
        {
            HostFrame f = core.Step(World(pose, place, ut));
            lastFrame = f;
            renderer.SetTime(ut);
            renderer.Frame(Cam, f, true, true);
            yield return Frames(1);
        }

        // the motion's pose at motion frame m (FieldI1Scene.MotionPose of a4fd0cf4^): turned about the local vertical (pan20 / pan90) or moved
        // along the horizontal forward (fly300)
        private static MarchCamera MotionPose(MarchCamera b, string motion, int m)
        {
            Double3 up = b.Position.Normalized;
            if (motion.StartsWith("pan", StringComparison.Ordinal))
            {
                double rate = motion == "pan90" ? PanFastDegS : PanSlowDegS;
                double a = rate / MotionFps * m * Math.PI / 180.0;
                return new MarchCamera(b.Position, S0MarchPoses.Rotate(b.Forward, up, a), S0MarchPoses.Rotate(b.Up, up, a), FovDeg, W, H);
            }
            Double3 h = b.Forward - up * Double3.Dot(b.Forward, up);
            if (!(h.Length > 1e-6)) h = b.Up - up * Double3.Dot(b.Up, up);
            Double3 pos = b.Position + h.Normalized * (FlyMs / MotionFps * m);
            return new MarchCamera(pos, b.Forward, b.Up, FovDeg, W, H);
        }

        // the previous-frame pixel (centres at integers) of pixel (x, y)'s point at distance d (m; >= 1e29: the direction alone, clear sky)
        private static bool Reproject(MarchCamera cur, MarchCamera prev, double d, int x, int y, out double sx, out double sy)
        {
            Double3 dir = cur.Ray(x + 0.5, y + 0.5);
            Double3 rel = d < 1e29 && d > 0.0 ? cur.Position + dir * d - prev.Position : dir;
            double px, py;
            bool front = prev.Project(rel, out px, out py);
            sx = px - 0.5;
            sy = py - 0.5;
            return front;
        }

        // an edge's screen motion (px / frame) from the reference's distance
        private static bool ScreenMotion(Sample s, int x, int y, out double vx, out double vy)
        {
            double sx, sy;
            bool ok = Reproject(s.Pose, s.PrevPose, s.RefDist[4 * (y * W + x)], x, y, out sx, out sy);
            vx = x - sx;
            vy = y - sy;
            return ok;
        }

        // the warp's source: the moving frame's own d_c
        private static bool PreviousPixel(Sample s, float[] dist, int x, int y, out double sx, out double sy)
        {
            return Reproject(s.Pose, s.PrevPose, dist[4 * (y * W + x)], x, y, out sx, out sy);
        }

        // the occluder's pixels: its near face, centred on the screen (symmetric in both axes, so independent of the depth texture's row order)
        private bool[] OccluderMask()
        {
            double f = 0.5 * H / Math.Tan(0.5 * FovDeg * Math.PI / 180.0);
            double half = f * 0.5 * OccluderSizeM / (OccluderM - 0.5 * OccluderSizeM);
            var mask = new bool[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    mask[y * W + x] = Math.Abs(x + 0.5 - 0.5 * W) <= half && Math.Abs(y + 0.5 - 0.5 * H) <= half;
            Sink.Info("gm.occ.half_px", half);
            return mask;
        }

        // the occluder's validity: the reference has no cloud inside the box and cloud around it
        private void OccluderValidity(float[] r, bool[] mask)
        {
            double inside = 0.0, ring = 0.0;
            int ni = 0, nr = 0;
            for (int y = 16; y < H - 16; y++)
                for (int x = 16; x < W - 16; x++)
                {
                    int i = y * W + x;
                    if (mask[i])
                    {
                        inside += r[4 * i + 3];
                        ni++;
                    }
                    else if (mask[i - 16] || mask[i + 16] || mask[i - 16 * W] || mask[i + 16 * W])
                    {
                        ring += r[4 * i + 3];
                        nr++;
                    }
                }
            Sink.Info("gm.occ.ref_alpha_inside", ni > 0 ? inside / ni : double.NaN);
            occluderValid = ni > 0 && inside / ni < OccluderValidAlpha;
            Sink.Info("gm.occ.valid", occluderValid ? 1.0 : 0.0);
            Sink.Info("gm.occ.ref_alpha_ring", nr > 0 ? ring / nr : double.NaN);
            table.Add("occluder: reference opacity inside " + Fs(ni > 0 ? inside / ni : double.NaN) + " (expected ~0), in the 16 px ring " + Fs(nr > 0 ? ring / nr : double.NaN));
        }

        // The game's world for a body-frame pose (GfV8cScene.World).
        private HostPose World(MarchCamera cam, PlaceFrame pl, double ut)
        {
            var b = new Double3(-123456.75, 34567.125, 712345.5);
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            Func<Double3, Double3> rot = v => S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            Double3 sun = (pl.East * e + pl.North * n + pl.Up * u) * 1.5e11;
            double rad = pl.RadiusM;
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
            if (rt == null) return null;
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            if (req.hasError) return null;
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        private void WritePng(float[] rgba, string file)
        {
            if (rgba == null) return;
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            var px = new Color32[W * H];
            for (int i = 0; i < W * H; i++)
                px[i] = new Color32((byte)(255f * Mathf.Clamp01(rgba[4 * i])), (byte)(255f * Mathf.Clamp01(rgba[4 * i + 1])), (byte)(255f * Mathf.Clamp01(rgba[4 * i + 2])), 255);
            tex.SetPixels32(px);
            tex.Apply();
            Directory.CreateDirectory(Output);
            File.WriteAllBytes(Path.Combine(Output, file), tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }
    }
}
