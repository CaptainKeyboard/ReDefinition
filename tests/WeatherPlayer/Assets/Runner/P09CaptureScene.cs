using System;
using System.Collections;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;

namespace ReDefinition.WeatherPlayer
{
    // S0 P09 A COMPOSITE-POINT CAPTURE MADE IN THE PLAYER (no KSP): the game host's renderer and frame core over the stub field at V5 (100 km
    // nadir over P03's place, S0Views), in the game's left-handed world numbers (P07HostScene.World), the camera at the game's native
    // 1920x1080 (D-S0-BASE) drawing nothing of its own (cullingMask 0, a clear colour: P09-CHECK N1; the scene depth is "no geometry", the
    // rays end at the body sphere). After the first lay and WarmFrames more frames (history and the light volume's
    // round robin in steady state) S0CaptureWriter (the game probe's own code) records H = 64 frames and writes the capture folder. The
    // game's UT advances by exactly 1/60 s per frame (deterministic), the field's phases follow it (no UT on the GPU).
    // -mode scene -scene p09-capture -atmoBundle <atmospheres.shaders> -tablesDir <folder> [-capture <folder>] (default <out>/capture-V5).
    // Rows: p09cap.recorded, p09cap.written, p09cap.frames (= 64), p09cap.mb, p09cap.depth_changed_px (= 0: a static scene).
    [WeatherScene("p09-capture")]
    public sealed class P09CaptureScene : WeatherSceneBase
    {
        internal const int WarmFrames = 300;
        private const double FrameUt = 1.0 / 60.0;

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle))
            {
                Sink.Flag("p09cap.bundle_given", false);
                yield break;
            }
            AtmosphereShaders.Reset(bundle);
            string error;
            FieldHostRenderer renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("p09cap.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER p09cap: " + error);
                yield break;
            }
            RenderTexture target = P09Player.Target(S0Cells.CostWidth, S0Cells.CostHeight, true);
            Cam.targetTexture = target;
            // P09-CHECK N1: the Unity camera draws nothing (as P07HostScene / P08DryScene): the field's pose is V5's (S0Views), and a fake world
            // drawn by the horizontal default camera would lay another camera's picture and depth under the nadir field. The scene colour is
            // the clear colour, the depth "no geometry"; the field's rays end at the body sphere (the composite's merged distance, N4).
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.2f, 0.3f, 0.45f, 1f);
            Cam.cullingMask = 0;
            FieldBuildInputs inputs = P09Player.HomeInputs();
            FieldBuild build = inputs.Build(WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables"));
            Sink.Info("p09cap.field_build_s", build.Seconds);
            Debug.Log("WEATHERPLAYER p09cap: tables " + build.TablesNote + "; definition hash " + build.DefinitionHash.ToString("x16") + "; " + StubPlace.ViewDataLine);
            PlaceFrame place = build.Place();
            renderer.Bind(build.Field, place, build.Noise, build.Ceiling);
            // Medium: the tier the game's replay binds on the A4500 (S0CaptureReplay takes the tier in force; the constants carry N_max)
            FieldHostFrame core = build.Core(FieldHostFrame.TierMedium);
            MarchCamera pose = S0Views.Camera(S0Views.V5StubNadir, core.Region.TopM, ScaleSheet.VerticalScale(ScaleSheet.ProductVariant));
            var writer = new S0CaptureWriter();
            double ut = 100.0;
            int laidAt = -1, i = 0;
            try
            {
                FieldHostRenderer.CompositePoint = writer.OnCompositePoint;
                for (; i < 2000 && (laidAt < 0 || i < laidAt + WarmFrames); i++)
                {
                    ut += FrameUt;
                    if (FieldHostPlan.TouchesScreen(Step(renderer, core, writer, pose, place, ut)) && laidAt < 0) laidAt = i;
                    yield return Frames(1);
                }
                Sink.Info("p09cap.first_draw_frame", laidAt);
                writer.Arm();
                for (int k = 0; k < 600 && !writer.Done; k++)
                {
                    ut += FrameUt;
                    Step(renderer, core, writer, pose, place, ut);
                    yield return Frames(1);
                }
                FieldHostRenderer.CompositePoint = null;
                yield return Frames(1);
                Sink.Flag("p09cap.recorded", writer.Recorded);
                Sink.Info("p09cap.frames", writer.FramesRecorded);
                if (!writer.Recorded)
                {
                    Debug.Log("WEATHERPLAYER p09cap: not recorded: " + writer.Failure);
                    yield break;
                }
                string folder = WeatherPass.Argument("-capture") ?? Path.Combine(Output, "capture-V5");
                var meta = new S0Capture
                {
                    Source = "weather player (p09-capture), Unity " + Application.unityVersion, Start = "player",
                    View = S0Views.V5StubNadir + " (S0Views, the player's left-handed world of P07HostScene)", Label = StubPlace.ViewDataLine,
                    Inputs = inputs, DefinitionHash = build.DefinitionHash, TablesNote = build.TablesNote ?? "",
                    Projection = P09Player.Floats(Cam.projectionMatrix), Hdr = Cam.allowHDR, ColourSpace = QualitySettings.activeColorSpace.ToString(),
                };
                float t0 = Time.realtimeSinceStartup;
                S0Capture c = writer.Write(folder, meta);
                Sink.Flag("p09cap.written", c != null);
                if (c == null)
                {
                    Debug.Log("WEATHERPLAYER p09cap: not written: " + writer.Failure);
                    yield break;
                }
                Sink.Info("p09cap.write_s", Time.realtimeSinceStartup - t0);
                long bytes = 0;
                foreach (string f in Directory.GetFiles(folder)) bytes += new FileInfo(f).Length;
                Sink.Info("p09cap.mb", bytes / (1024.0 * 1024.0));
                Sink.AtMost("p09cap.depth_changed_px", c.DepthChangedPixels, 0);
                Sink.Info("p09cap.constants_per_frame", c.Frames[0].Constants.Count);
                Sink.Flag("p09cap.history_live", c.State.HistoryLive);
                Debug.Log("WEATHERPLAYER p09cap: capture " + folder + " (" + c.Frames.Count + " frames, first index " + c.FirstIndex + ", " + (bytes >> 20) + " MB)");
            }
            finally
            {
                FieldHostRenderer.CompositePoint = null;
                writer.Dispose();
                renderer.Dispose();
                Cam.targetTexture = Target;
                target.Release();
                AtmosphereShaders.Reset();
            }
        }

        private string[] Step(FieldHostRenderer renderer, FieldHostFrame core, S0CaptureWriter writer, MarchCamera pose, PlaceFrame place, double ut)
        {
            HostPose hp = P09Player.World(pose, place, ut, Cam);
            HostFrame f = core.Step(hp);
            writer.OnPose(hp, f);
            renderer.SetTime(ut);
            return renderer.Frame(Cam, f, true, true);
        }
    }

    // What the P09 scenes share.
    internal static class P09Player
    {
        // The home body's facts as P07 / P08 use them in the player (S0FieldQueryCostScene: Kerbin's G0 numbers and P01's profile).
        internal static FieldBuildInputs HomeInputs()
        {
            return new FieldBuildInputs
            {
                RadiusM = S0FieldQueryCostScene.HomeRadiusM, SiderealDayS = S0FieldQueryCostScene.HomeSiderealDayS, Solid = true, Ocean = true,
                SurfaceKpa = S0FieldQueryCostScene.HomeSurfacePressureKpa, SurfaceK = (double[])S0FieldQueryCostScene.HomeSurfaceK.Clone(), RasterHash = 0UL,
            };
        }

        // The camera's target as the game's (HDR: ARGBHalf; G0-RESULTS C05), with a depth buffer.
        internal static RenderTexture Target(int width, int height, bool hdr)
        {
            var t = new RenderTexture(width, height, 24, hdr ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default) { name = "p09 camera target" };
            t.Create();
            return t;
        }

        internal static float[] Floats(Matrix4x4 m)
        {
            var v = new float[16];
            for (int i = 0; i < 16; i++) v[i] = m[i];
            return v;
        }

        // The game's world for a body-frame pose in Unity's left-handed numbers (P07HostScene.World, P08DryScene.World).
        internal static HostPose World(MarchCamera cam, PlaceFrame place, double t, Camera unity)
        {
            var b = new Double3(-123456.75, 34567.125, 712345.5);
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            Func<Double3, Double3> r = v => S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
            float e, n, u;
            FieldSlicePoses.SunLocal(90.0, out e, out n, out u);
            Double3 sun = (place.East * e + place.North * n + place.Up * u) * 1.5e11;
            double rad = place.RadiusM;
            return new HostPose
            {
                CameraWorld = b + r(cam.Position),
                ForwardWorld = r(cam.Forward),
                UpWorld = r(cam.Up),
                RightWorld = Double3.Cross(r(cam.Up), r(cam.Forward)),
                SunWorld = b + r(sun),
                Body = BodyFrame.FromSurfacePoints(b, b + r(new Double3(rad, 0, 0)), b + r(new Double3(0, rad, 0)), b + r(new Double3(0, 0, rad))),
                FovYDeg = unity.fieldOfView,
                Width = unity.pixelWidth,
                Height = unity.pixelHeight,
                DisplayHeight = unity.pixelHeight,
                RenderUt = t,
            };
        }
    }
}
