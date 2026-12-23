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
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 P07 THE BUNDLE AND THE HOST IN THE PLAYER (S0-PLAN P07 done: "the thin-path shaders load from the bundle in a player build that
    // uses the game's loader path"). The scene loads atmospheres.shaders through the game's own loader (AtmosphereShaders, linked from
    // src, "-atmoBundle <file>": the bundle tools/build_atmospheres_bundle.ps1 -Output wrote), builds the product field with its tables
    // (FieldTables, cache in <out>/field-tables or "-tablesDir <folder>"), binds it with the game host's renderer (FieldHostRenderer) and
    // drives it with the game host's frame core (FieldHostFrame) at the orbit_nadir pose over the stub ("stub"), in a world frame turned
    // and shifted as the game's is. The scene's own camera draws nothing (cleared, culling mask 0), so its depth is "no geometry".
    // Checks (bars written before any run):
    //   p07.bundle_compute_loaded, p07.bundle_composite_loaded   the bundle's shaders through the loader
    //   p07.off_px_diff = 0          frames with the host never attached vs frames with the host created, bound and OFF
    //   p07.on_px_diff >= 1000       the host ON draws (pixels that differ from the off frame by more than 1/255)
    //   p07.after_off_px_diff = 0    switched OFF again: the frame is the never-attached frame again
    // -mode scene -scene p07-host. KSP is not involved; the in-game proof is K1's.
    [WeatherScene("p07-host")]
    public sealed class P07HostScene : WeatherSceneBase
    {
        private const int OnFrames = FieldHostRenderer.LayFrames + 40;
        // the on frames move the camera east at 2.2 km/s (a re-lay every ~14 frames at 48 fps): no on frame after the first lay may draw
        // nothing (review B2); the scene counts the drawn frames and the re-lays

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            Sink.Flag("p07.bundle_given", !string.IsNullOrEmpty(bundle) && File.Exists(bundle));
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle)) yield break;
            AtmosphereShaders.Reset(bundle);
            string error;
            ComputeShader c = AtmosphereShaders.GetCompute(FieldHostRenderer.ComputeName, out error);
            Sink.Flag("p07.bundle_compute_loaded", c != null);
            if (c == null) Debug.Log("WEATHERPLAYER p07: " + error);
            Shader s = AtmosphereShaders.Get(FieldHostRenderer.CompositeName, out error);
            Sink.Flag("p07.bundle_composite_loaded", s != null);
            if (s == null) Debug.Log("WEATHERPLAYER p07: " + error);
            FieldHostRenderer renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("p07.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER p07: " + error);
                yield break;
            }

            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.2f, 0.3f, 0.45f, 1f);
            Cam.cullingMask = 0;
            yield return Frames(3);
            float[] never = Read(Target);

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
            Sink.Info("p07.field_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER p07: tables " + note + "; weather input " + StubI1.Label + ", " + StubPlace.ViewDataLine);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            renderer.Bind(field, place, noise, ceiling);
            var core = new FieldHostFrame(place, FieldHostFrame.RegionOf(field, place, stub.HEffM), FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier),
                CoverUnion.DecorrelationLengthM(sheet));

            // OFF with everything built and bound
            for (int i = 0; i < 3; i++)
            {
                renderer.Frame(Cam, null, false, true);
                yield return Frames(1);
            }
            Sink.AtMost("p07.off_px_diff", Diff(never, Read(Target)), 0);

            // ON: the lay, then the drawn frames
            MarchCamera pose = FieldSlicePoses.Pose("orbit_nadir", core.Region.TopM);
            int drawn = 0;
            int undrawnAfterLay = 0;
            double minAgree = 1.0;
            bool laidOnce = false;
            for (int i = 0; i < OnFrames; i++)
            {
                MarchCamera ci = pose.At(pose.Position + place.East * (2200.0 / 48.0 * i));
                HostFrame f = core.Step(World(ci, place, 100.0 + i / 48.0));
                minAgree = Math.Min(minAgree, f.RightAgreement);
                renderer.SetTime(100.0 + i / 48.0);
                string[] passes = renderer.Frame(Cam, f, true, true);
                bool d = FieldHostPlan.TouchesScreen(passes);
                if (d) drawn++;
                if (laidOnce && !d) undrawnAfterLay++;
                laidOnce |= d;
                yield return Frames(1);
            }
            Sink.Info("p07.frames_drawn", drawn);
            Sink.Info("p07.relays", renderer.Relays);
            Sink.AtLeast("p07.right_agreement_min", minAgree, 0.99);
            Sink.AtMost("p07.undrawn_frames_after_first_lay", undrawnAfterLay, 0);
            float[] on = Read(Target);
            Sink.AtLeast("p07.on_px_diff", Diff(never, on), 1000);
            Sink.Info("p07.on_alpha_frame_cover", Cover(never, on));

            // OFF again
            for (int i = 0; i < 3; i++)
            {
                renderer.Frame(Cam, null, false, true);
                yield return Frames(1);
            }
            Sink.AtMost("p07.after_off_px_diff", Diff(never, Read(Target)), 0);
            Sink.Flag("p07.detached", !renderer.Attached);
            renderer.Dispose();
            AtmosphereShaders.Reset();
        }

        // The game's world for a body-frame pose, in UNITY'S LEFT-HANDED numbers as KSP gives it (P07 review B1): the body 700 km off the
        // origin, turned and mirrored (an improper map: the longitude-90 point at -Cross(north, lon0)), the camera's right as Unity's
        // transform.right = Cross(up, forward).
        private HostPose World(MarchCamera cam, PlaceFrame place, double ut)
        {
            var b = new Double3(-123456.75, 34567.125, 712345.5);
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            Func<Double3, Double3> r = v => S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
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

        // Pixels whose colour differs by more than 1/255 in any channel.
        private static int Diff(float[] a, float[] b)
        {
            int n = 0;
            for (int i = 0; i < a.Length / 4; i++)
                for (int k = 0; k < 3; k++)
                    if (Math.Abs(a[4 * i + k] - b[4 * i + k]) > 1f / 255f || float.IsNaN(b[4 * i + k]))
                    {
                        n++;
                        break;
                    }
            return n;
        }

        private static double Cover(float[] a, float[] b)
        {
            return Diff(a, b) / (double)(a.Length / 4);
        }
    }
}
