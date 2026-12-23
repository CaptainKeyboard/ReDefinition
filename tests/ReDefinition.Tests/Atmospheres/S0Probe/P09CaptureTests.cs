using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using BodyFrame = ReDefinition.Atmospheres.CameraPose.BodyFrame;

namespace ReDefinition.Tests.Atmospheres.S0Probe
{
    // S0 P09 (player capture, T1b, T3): the capture format (round trip bit for bit), the loader's engine-free parts (the frame core and the
    // light volumes' lay schedule resumed where the game's stood; the constants' comparison; the field's inputs giving the game's
    // definition hash) and the T3 comparator / T1b verdict (0 on identical inputs, an injected 1e-3 change flagged, each criterion alone).
    // The GPU parts (the copies at the composite point, the readbacks, the restore) are checked by the player's p09-capture / p09-replay.
    [TestClass]
    public class P09CaptureTests
    {
        private const int W = 1920, H = 1080;
        private const float Lv = 667f, Zb = 400f, Zt = 1300f;

        private static readonly Double3 B = new Double3(-123456.75, 34567.125, 712345.5);

        // The game's left-handed world (P07HostFrameTests.R): a mirror and a turn about a skew axis, the body 700 km off the origin.
        private static Double3 R(Double3 v)
        {
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            return S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
        }

        private static HostPose WorldPose(MarchCamera cam, double radius, double ut)
        {
            return new HostPose
            {
                CameraWorld = B + R(cam.Position),
                ForwardWorld = R(cam.Forward),
                UpWorld = R(cam.Up),
                RightWorld = Double3.Cross(R(cam.Up), R(cam.Forward)),
                SunWorld = B + R(new Double3(0.3, 0.2, 0.93) * 1.5e11),
                Body = BodyFrame.FromSurfacePoints(B, B + R(new Double3(radius, 0, 0)), B + R(new Double3(0, radius, 0)), B + R(new Double3(0, 0, radius))),
                FovYDeg = S0MarchPoses.FovYDeg,
                Width = W,
                Height = H,
                DisplayHeight = H,
                RenderUt = ut,
            };
        }

        private static OccupiedRegion Region(PlaceFrame p)
        {
            return new OccupiedRegion(500.0, 1250.0, p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 875.0), 724077.0, 0.0);
        }

        // A moving camera: the orbit_slant pose sliding east 2.2 km/s at 48 fps (re-lays happen).
        private static MarchCamera Moving(int i, double top)
        {
            MarchCamera c = FieldSlicePoses.Pose("orbit_slant", top);
            var m = new MarchCamera(c.Position, c.Forward, c.Up, S0MarchPoses.FovYDeg, W, H);
            return m.At(m.Position + S0MarchPoses.Place.East * (2200.0 / 48.0 * i));
        }

        private static int Bits(float v)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(v), 0);
        }

        private static void SameBits(float[] a, float[] b, string what)
        {
            Assert.AreEqual(a.Length, b.Length, what + " length");
            for (int i = 0; i < a.Length; i++) Assert.AreEqual(Bits(a[i]), Bits(b[i]), what + "[" + i + "] " + a[i] + " / " + b[i]);
        }

        private static void SameConstants(MarchConstants a, MarchConstants b, string what)
        {
            SameBits(a.CamHi, b.CamHi, what + " CamHi");
            SameBits(a.CamLo, b.CamLo, what + " CamLo");
            SameBits(a.CamFwd, b.CamFwd, what + " CamFwd");
            SameBits(a.CamRight, b.CamRight, what + " CamRight");
            SameBits(a.CamUp, b.CamUp, what + " CamUp");
            SameBits(a.ShellC, b.ShellC, what + " ShellC");
            SameBits(a.Footprint, b.Footprint, what + " Footprint");
            SameBits(a.Step, b.Step, what + " Step");
            SameBits(a.Light, b.Light, what + " Light");
        }

        private static string Temp()
        {
            string d = Path.Combine(Path.GetTempPath(), "p09-capture-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        // --- the capture format ------------------------------------------------------------------------------------------------------------

        private static S0Capture Sample(string folder)
        {
            PlaceFrame place = S0MarchPoses.Place;
            var c = new S0Capture
            {
                Source = "test", Start = "k1", View = "V5 test", Label = StubPlace.ViewDataLine,
                Inputs = new FieldBuildInputs
                {
                    RadiusM = 600000.0, SiderealDayS = 21549.425183089825, SurfaceKpa = 101.324996948242, Solid = true, Ocean = true,
                    SurfaceK = new[] { 240.1, 260.123456789012345, 299.99999999999994, 265.5, 241.0 }, RasterHash = 0x0123456789abcdefUL,
                },
                DefinitionHash = 0xfedcba9876543210UL, TablesNote = "hit", Width = 8, Height = 4, Hdr = true, ColourSpace = "Gamma", FirstIndex = 12345,
                Previous = WorldPose(Moving(0, 1250.0), place.RadiusM, 100.0), DepthChangedPixels = 3,
            };
            for (int i = 0; i < 16; i++) c.Projection[i] = (float)Math.Sin(i + 0.3) * 1e-3f * (i + 1);
            c.State = new FieldHostRenderer.State
            {
                PingPong = true, HistoryLive = true,
                Lay = new LightLaySchedule.State
                {
                    HasDraw = true, HasFill = true, ZBaseM = Zb, ZTopM = Zt, DrawCx = 1234.5f, DrawCy = -98765.4f, DrawCamX = 3.25f, DrawCamY = -1e-7f,
                    DrawSunE = 0.1f, DrawSunN = -0.2f, DrawSunU = 0.97f, FillCx = 2.5f, FillCy = 3.5f, FillCamX = 4.5f, FillCamY = 5.5f, FillSunE = 0.11f,
                    FillSunN = -0.21f, FillSunU = 0.96f, DrawIdx = 1, FillIdx = 0, LayNext = 12, FillFrame = 77, Relays = 3,
                },
            };
            for (int i = 0; i < c.State.Lay.DrawOrigins.Length; i++)
            {
                c.State.Lay.DrawOrigins[i] = i * 1.5f - 7f;
                c.State.Lay.FillOrigins[i] = -i * 2.25f;
            }
            for (int k = 0; k < 3; k++)
            {
                var f = new S0CaptureFrame
                {
                    Pose = WorldPose(Moving(k + 1, 1250.0), place.RadiusM, 100.0 + (k + 1) / 48.0), Index = 12345 + k, HistoryValid = k > 0,
                    DtUt = 1.0 / 48.0 + k * 1e-17, UnityFrame = 900 + k,
                };
                f.Constants["_MarchCamHi"] = new[] { 1.0f / 3.0f, -0f, float.Epsilon, 3.4e38f };
                f.Constants["_FsAdv"] = new[] { 1e-30f, -2.5f, float.NaN, 7f, 8f, 9f, 10f, 11f };
                f.Constants["comp._PrevDelta"] = new[] { 0.1f, 0.2f, 0.3f, 0.016f + k };
                c.Frames.Add(f);
            }
            var colour = new float[8 * 4 * 4];
            for (int i = 0; i < colour.Length; i++) colour[i] = (float)Math.Cos(i * 0.37) * 3.1f;
            var depth = new float[8 * 4];
            for (int i = 0; i < depth.Length; i++) depth[i] = i % 3 == 0 ? 0f : 1f / (i + 7f);
            c.WriteImage(folder, S0Capture.SceneColour, 8, 4, 4, colour);
            c.WriteImage(folder, S0Capture.SceneDepth, 8, 4, 1, depth);
            var raw = new byte[8 * 4 * 8];
            for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 31 + 7);
            c.WriteRaw(folder, S0Capture.HistoryColour, "R16G16B16A16_SFloat", 8, 4, 1, raw);
            c.WriteRaw(folder, S0Capture.Volume0, "R16G16B16A16_SFloat", 2, 2, 3, new byte[2 * 2 * 3 * 8]);
            return c;
        }

        [TestMethod]
        public void TheCaptureRecordRoundTripsBitForBit()
        {
            string folder = Temp();
            try
            {
                S0Capture a = Sample(folder);
                a.Save(folder);
                S0Capture b = S0Capture.Load(folder);
                Assert.AreEqual(a.Source, b.Source);
                Assert.AreEqual(a.Start, b.Start);
                Assert.AreEqual(a.View, b.View);
                Assert.AreEqual(a.Label, b.Label);
                Assert.AreEqual(a.Inputs.RadiusM, b.Inputs.RadiusM);
                Assert.AreEqual(a.Inputs.SiderealDayS, b.Inputs.SiderealDayS);
                Assert.AreEqual(a.Inputs.SurfaceKpa, b.Inputs.SurfaceKpa);
                Assert.AreEqual(a.Inputs.Solid, b.Inputs.Solid);
                Assert.AreEqual(a.Inputs.Ocean, b.Inputs.Ocean);
                CollectionAssert.AreEqual(a.Inputs.SurfaceK, b.Inputs.SurfaceK, "the surface profile, every double exact");
                Assert.AreEqual(a.Inputs.RasterHash, b.Inputs.RasterHash);
                Assert.AreEqual(a.DefinitionHash, b.DefinitionHash);
                Assert.AreEqual(a.TablesNote, b.TablesNote);
                Assert.AreEqual(a.Width, b.Width);
                Assert.AreEqual(a.Height, b.Height);
                SameBits(a.Projection, b.Projection, "projection");
                Assert.AreEqual(a.Hdr, b.Hdr);
                Assert.AreEqual(a.ColourSpace, b.ColourSpace);
                Assert.AreEqual(a.FirstIndex, b.FirstIndex);
                Assert.IsTrue(b.Previous.HasValue);
                CollectionAssert.AreEqual(S0Capture.PoseNumbers(a.Previous.Value), S0Capture.PoseNumbers(b.Previous.Value), "the previous pose");
                Assert.AreEqual(a.State.PingPong, b.State.PingPong);
                Assert.AreEqual(a.State.HistoryLive, b.State.HistoryLive);
                SameBits(S0Capture.LayNumbers(a.State.Lay), S0Capture.LayNumbers(b.State.Lay), "the lay state");
                SameBits(a.State.Lay.DrawOrigins, b.State.Lay.DrawOrigins, "draw origins");
                SameBits(a.State.Lay.FillOrigins, b.State.Lay.FillOrigins, "fill origins");
                Assert.AreEqual(a.DepthChangedPixels, b.DepthChangedPixels);
                Assert.AreEqual(a.Frames.Count, b.Frames.Count);
                for (int k = 0; k < a.Frames.Count; k++)
                {
                    S0CaptureFrame fa = a.Frames[k], fb = b.Frames[k];
                    CollectionAssert.AreEqual(S0Capture.PoseNumbers(fa.Pose), S0Capture.PoseNumbers(fb.Pose), "pose " + k);
                    Assert.AreEqual(fa.Index, fb.Index);
                    Assert.AreEqual(fa.HistoryValid, fb.HistoryValid);
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(fa.DtUt), BitConverter.DoubleToInt64Bits(fb.DtUt), "dt " + k);
                    Assert.AreEqual(fa.UnityFrame, fb.UnityFrame);
                    CollectionAssert.AreEqual(new List<string>(fa.Constants.Keys), new List<string>(fb.Constants.Keys));
                    foreach (KeyValuePair<string, float[]> kv in fa.Constants) SameBits(kv.Value, fb.Constants[kv.Key], "frame " + k + " " + kv.Key);
                }
                int ch;
                SameBits(a.ReadImage(folder, S0Capture.SceneColour, out ch), b.ReadImage(folder, S0Capture.SceneColour, out ch), "scene colour");
                Assert.AreEqual(4, ch);
                float[] d = b.ReadImage(folder, S0Capture.SceneDepth, out ch);
                Assert.AreEqual(1, ch);
                Assert.AreEqual(1f / 8f, d[1]);
                CollectionAssert.AreEqual(a.ReadRaw(folder, S0Capture.HistoryColour), b.ReadRaw(folder, S0Capture.HistoryColour));
                S0CaptureBlob v = b.Blob(S0Capture.Volume0);
                Assert.AreEqual("R16G16B16A16_SFloat", v.Format);
                Assert.AreEqual(3, v.Depth);
                Assert.IsNull(b.Blob(S0Capture.OutColour));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [TestMethod]
        public void ARecordOfAnotherKindOrWithAMissingKeyIsRefused()
        {
            string folder = Temp();
            try
            {
                File.WriteAllText(Path.Combine(folder, S0Capture.RecordFile), "something else\n");
                Assert.ThrowsException<InvalidDataException>(() => S0Capture.Load(folder));
                S0Capture a = Sample(folder);
                a.Save(folder);
                string path = Path.Combine(folder, S0Capture.RecordFile);
                var lines = new List<string>(File.ReadAllLines(path));
                lines.RemoveAll(l => l.StartsWith("camera.projection\t", StringComparison.Ordinal));
                File.WriteAllLines(path, lines);
                Assert.ThrowsException<InvalidDataException>(() => S0Capture.Load(folder), "a missing key is never filled in");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [TestMethod]
        public void TheNpyReaderReadsTheShapeAndTheChannels()
        {
            string folder = Temp();
            try
            {
                string p3 = Path.Combine(folder, "c.npy"), p2 = Path.Combine(folder, "d.npy");
                var v = new float[3 * 5 * 4];
                for (int i = 0; i < v.Length; i++) v[i] = i * 0.5f - 3f;
                PinFiles.WriteFloat32(p3, 3, 5, 4, v);
                PinFiles.WriteFloat32(p2, 5, 3, 1, new float[15]);
                int h, w, c;
                SameBits(v, S0Capture.ReadNpy(p3, out h, out w, out c), "values");
                Assert.AreEqual(3, h);
                Assert.AreEqual(5, w);
                Assert.AreEqual(4, c);
                S0Capture.ReadNpy(p2, out h, out w, out c);
                Assert.AreEqual(5, h);
                Assert.AreEqual(3, w);
                Assert.AreEqual(1, c);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [TestMethod]
        public void APoseRoundTripRebuildsTheBodyFrameAndTheCameraBitForBit()
        {
            PlaceFrame place = S0MarchPoses.Place;
            HostPose p = WorldPose(Moving(17, 1250.0), place.RadiusM, 123.456);
            HostPose q = S0Capture.PoseOf(S0Capture.PoseNumbers(p));
            foreach (Func<BodyFrame, Double3> axis in new Func<BodyFrame, Double3>[] { f => f.X, f => f.Y, f => f.Z, f => f.Origin })
            {
                Double3 a = axis(p.Body), b = axis(q.Body);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a.X), BitConverter.DoubleToInt64Bits(b.X));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a.Y), BitConverter.DoubleToInt64Bits(b.Y));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a.Z), BitConverter.DoubleToInt64Bits(b.Z));
            }
            var host = new FieldHostFrame(place, Region(place), FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            var again = new FieldHostFrame(place, Region(place), FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            SameConstants(host.Step(p).Constants, again.Step(q).Constants, "the pose's constants");
        }

        // --- the loader: the frame core and the lay schedule resumed as the game's stood -----------------------------------------------------

        [TestMethod]
        public void TheFrameCoreResumesWhereTheGamesStood()
        {
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            var game = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            var poses = new List<HostPose>();
            for (int i = 0; i < 40; i++) poses.Add(WorldPose(Moving(i, region.TopM), place.RadiusM, 100.0 + i / 48.0));
            HostFrame last = null;
            for (int i = 0; i < 30; i++) last = game.Step(poses[i]);
            var replay = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            replay.Resume(last.Index + 1, poses[29]);
            for (int i = 30; i < 40; i++)
            {
                HostFrame g = game.Step(poses[i]), r = replay.Step(poses[i]);
                Assert.AreEqual(g.Index, r.Index, "index " + i);
                Assert.AreEqual(g.Slice, r.Slice);
                Assert.AreEqual(g.Slot, r.Slot);
                Assert.AreEqual(Bits(g.JitterX), Bits(r.JitterX));
                Assert.AreEqual(g.HistoryValid, r.HistoryValid);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(g.DtUt), BitConverter.DoubleToInt64Bits(r.DtUt), "dt " + i);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(g.Delta.X), BitConverter.DoubleToInt64Bits(r.Delta.X), "delta " + i);
                SameConstants(g.Constants, r.Constants, "frame " + i);
                SameConstants(g.Previous, r.Previous, "previous of frame " + i);
            }
            // without the pose before (the game's core had been reset): the first frame has no history, the index is the game's
            var fresh = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            fresh.Resume(77, null);
            HostFrame first = fresh.Step(poses[0]);
            Assert.AreEqual(77, first.Index);
            Assert.IsFalse(first.HistoryValid);
            Assert.AreEqual(0.0, first.DtUt);
        }

        // K1 (12-10) V5.t1b: the game sets the pose tap in the frame it arms the writer, so the first drawing frame was the first pose the
        // writer saw: a frame with history was recorded without the pose before it, and the replay's frame 0 ran without history (core
        // "history False/True, dt 0/0.02", its constants differing). The writer now starts one frame later in that case.
        [TestMethod]
        public void TheCaptureStartsOnlyWhereThePoseBeforeIsKnown()
        {
            Assert.IsTrue(S0CaptureWriter.CanStartAt(false, 5, false, -1), "no history: nothing needed before");
            Assert.IsFalse(S0CaptureWriter.CanStartAt(true, 5, false, -1), "history without a pose before");
            Assert.IsFalse(S0CaptureWriter.CanStartAt(true, 5, true, 3), "a pose before that is not the previous step");
            Assert.IsTrue(S0CaptureWriter.CanStartAt(true, 5, true, 4));
            Assert.IsTrue(S0CaptureWriter.ConsistentStart(false, false));
            Assert.IsFalse(S0CaptureWriter.ConsistentStart(true, false), "the K1 record: history in frame 0, no core.previous_pose");
            Assert.IsTrue(S0CaptureWriter.ConsistentStart(true, true));

            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            var game = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            var poses = new List<HostPose>();
            for (int i = 0; i < 12; i++) poses.Add(WorldPose(Moving(i, region.TopM), place.RadiusM, 100.0 + i * 0.02));
            for (int i = 0; i < 5; i++) game.Step(poses[i]);
            // the tap set now (as S0Probe.CaptureCell): the first pose the writer sees belongs to a frame with history
            // (Arm / Dispose touch Unity objects and are left out here; the pose bookkeeping is engine-free)
            var writer = new S0CaptureWriter();
            HostFrame f5 = game.Step(poses[5]);
            writer.OnPose(poses[5], f5);
            Assert.IsTrue(f5.HistoryValid);
            Assert.IsFalse(writer.CurrentFrameCanStart, "K1's frame 0: no pose before it seen");
            HostFrame f6 = game.Step(poses[6]);
            writer.OnPose(poses[6], f6);
            Assert.IsTrue(writer.CurrentFrameCanStart);
            HostPose? previous = writer.CurrentPrevious;
            Assert.IsTrue(previous.HasValue);
            // the replay resumed from what the writer records gives the game's frame core values for the first frame and after
            var replay = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            replay.Resume(f6.Index, previous);
            HostFrame r6 = replay.Step(poses[6]);
            Assert.AreEqual(f6.Index, r6.Index);
            Assert.AreEqual(f6.HistoryValid, r6.HistoryValid);
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(f6.DtUt), BitConverter.DoubleToInt64Bits(r6.DtUt), "dt of the first frame");
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(f6.Delta.X), BitConverter.DoubleToInt64Bits(r6.Delta.X), "delta of the first frame");
            SameConstants(f6.Previous, r6.Previous, "previous constants of the first frame");
            // what the record held before the fix (no previous pose) reproduces K1's mismatch
            var broken = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            broken.Resume(f5.Index, null);
            HostFrame b5 = broken.Step(poses[5]);
            Assert.IsFalse(b5.HistoryValid);
            Assert.AreEqual(0.0, b5.DtUt);
            Assert.AreNotEqual(f5.HistoryValid, b5.HistoryValid);
            // a core reset between (no history): the frame may start without a pose before
            game.Reset();
            HostFrame f7 = game.Step(poses[7]);
            writer.OnPose(poses[7], f7);
            Assert.IsFalse(f7.HistoryValid);
            Assert.IsTrue(writer.CurrentFrameCanStart);
            Assert.IsFalse(writer.CurrentPrevious.HasValue);
        }

        // K1 (12-10): a Blit of BuiltinRenderTextureType.Depth at BeforeForwardAlpha logged "built-in render texture type 3 not found
        // ... (Blit source)" and wrote the camera's colour as the capture's depth. The capture copies the depth through the frame's own
        // _Depth00 binding instead: composite pass PassDepthCopy loads _Depth00 raw, and the writer names no Depth identifier itself.
        [TestMethod]
        public void TheCapturedDepthIsTheBoundDepth00()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            string shader = File.ReadAllText(Path.Combine(dir, "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "ReDefinitionAtmospheresComposite.shader"));
            int sub = shader.IndexOf("SubShader", StringComparison.Ordinal);
            string[] passes = System.Text.RegularExpressions.Regex.Split(shader.Substring(sub), @"\n\s*Pass\s*\n");
            Assert.AreEqual(FieldHostRenderer.PassDepthSize + 2, passes.Length, "pass " + FieldHostRenderer.PassDepthSize + " is the last of the composite");
            Assert.AreEqual(FieldHostRenderer.PassDepthCopy + 1, FieldHostRenderer.PassDepthSize);
            StringAssert.Contains(passes[FieldHostRenderer.PassDepthSize + 1], "_CameraDepthTexture.GetDimensions(w, h);");
            string copy = passes[FieldHostRenderer.PassDepthCopy + 1];
            StringAssert.Contains(copy, "return RawDepth00(Pixel(i.pos));");
            StringAssert.Contains(passes[1], "float d0 = RawDepth00(px);", "pass 0 loads the depth the same way");
            string writer = File.ReadAllText(Path.Combine(dir, "src", "Atmospheres", "Testing", "S0", "S0CaptureWriter.cs"));
            Assert.IsFalse(writer.Contains("Blit(BuiltinRenderTextureType.Depth"), "the writer blits no Depth identifier");
            StringAssert.Contains(writer, "RecordDepthCopy(cmd, firstDepth)");
            StringAssert.Contains(writer, "RecordDepthCopy(cmd, sceneDepth)");
        }

        // K1 (12-10), P07 N6: the live host bound BuiltinRenderTextureType.Depth by SetGlobalTexture ("not found" every frame in KSP).
        // It now reads Unity's global _CameraDepthTexture by name in the composite, as the layer pass's depth copy does in game
        // (ReDefinitionAtmospheresLayerDepth.shader, PRUEFPROTOKOLL 374 / 375), with the given _Depth00 only for a replay / the player.
        [TestMethod]
        public void TheHostReadsCamera00sDepthTheWayTheLayerPassDoesInGame()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            string shaders = Path.Combine(dir, "unity", "Assets", "ReDefinitionAtmospheres", "Shaders");
            string composite = File.ReadAllText(Path.Combine(shaders, "ReDefinitionAtmospheresComposite.shader"));
            string layerDepth = File.ReadAllText(Path.Combine(shaders, "ReDefinitionAtmospheresLayerDepth.shader"));
            StringAssert.Contains(layerDepth, "_CameraDepthTexture", "the proven in-game reader names the global");
            StringAssert.Contains(composite, "Texture2D<float> _CameraDepthTexture;");
            StringAssert.Contains(composite, "return _Depth00Live > 0.5 ? _CameraDepthTexture.Load(int3(px, 0)) : _Depth00.Load(int3(px, 0));");
            StringAssert.Contains(composite, "if (!(_Depth00Range.w > 0.0) || z0 <= _Depth00Range.w) t = min(t, z0 / cosF);", "the layer pass's greatest depth");
            string renderer = File.ReadAllText(Path.Combine(dir, "src", "Atmospheres", "DensityField", "Host", "FieldHostRenderer.cs"));
            Assert.IsFalse(renderer.Contains("SetGlobalTexture(\"_Depth00\", BuiltinRenderTextureType.Depth)"), "no binding of the Depth identifier");
            StringAssert.Contains(renderer, "cam.depthTextureMode |= DepthTextureMode.Depth;", "the camera is asked for its depth texture");
            int frame = renderer.IndexOf("internal string[] Frame(Camera cam", StringComparison.Ordinal);
            Assert.IsTrue(frame > 0 && renderer.IndexOf("cam.depthTextureMode |= DepthTextureMode.Depth;", frame, StringComparison.Ordinal) > frame,
                "N3: asked every frame, as the layer pass does");
            StringAssert.Contains(renderer, "new Vector4(near, far, 0f, SceneDepthMaxM)");
            string host = File.ReadAllText(Path.Combine(dir, "src", "Atmospheres", "DensityField", "HostGame", "S0FieldHost.cs"));
            StringAssert.Contains(host, "renderer.SceneDepthMaxM = DepthMaxM(home);");
            StringAssert.Contains(host, "AerialPerspectivePlan.SceneDepthMaxM(GroundActive(b), unload)");
        }

        // The self-check's analysis on K1's picture (a constant 16 x 16 block as the only depth) and on a real one (ground everywhere, the
        // pod in the centre); the replay takes the game frame's greatest depth from its constants.
        [TestMethod]
        public void TheDepthSelfCheckTellsK1sDepthFromARealOne()
        {
            const int w = 64, h = 48;
            var raw = new float[w * h];
            var merged = new float[w * h];
            for (int i = 0; i < merged.Length; i++) merged[i] = 150000f;
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
            {
                raw[y * w + x] = 0.33f;
                merged[y * w + x] = 0.64f;
            }
            S0DepthResult k1 = S0DepthCheck.Analyse(raw, merged, w, h);
            Assert.IsTrue(k1.CornerArtifact, "K1's corner block");
            Assert.AreEqual(256.0 / (w * h), k1.Share, 1e-12);
            Assert.IsTrue(k1.CentreMinM > S0DepthCheck.CentreMaxM, "no pod in K1's depth");
            Assert.IsFalse(S0DepthCheck.GroundOk(true, k1.Share));
            Assert.IsTrue(k1.FarMedianM >= S0DepthCheck.FarMedianMinM, "K1's far rays end at the sphere");

            // K1-FIXES-CHECK N1: the camera's colour read as depth (K1 defect 2) passes share, corner and the centre's upper bound, but
            // not the centre's lower bound nor the far median
            var colour = new float[w * h];
            var colourMerged = new float[w * h];
            for (int i = 0; i < colour.Length; i++)
            {
                colour[i] = 0.035f + 0.65f * ((i * 7919) % 1000) / 1000f;
                colourMerged[i] = 0.21f / colour[i];
            }
            S0DepthResult c = S0DepthCheck.Analyse(colour, colourMerged, w, h);
            Assert.AreEqual(1.0, c.Share);
            Assert.IsFalse(c.CornerArtifact);
            Assert.IsTrue(c.CentreMinM <= S0DepthCheck.CentreMaxM, "the old upper bound alone passes it");
            Assert.IsTrue(c.CentreMinM < S0DepthCheck.CentreMinM, "the lower bound catches it");
            Assert.IsTrue(c.FarMedianM < S0DepthCheck.FarMedianMinM, "the far median catches it");
            Assert.IsTrue(c.DistinctValues > 0);

            var real = new float[w * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                real[y * w + x] = 2e-6f * (1f + 0.001f * x + 0.1f * y);
                merged[y * w + x] = 100000f - 10f * y;
            }
            merged[(h / 2) * w + w / 2] = 300f;
            S0DepthResult ok = S0DepthCheck.Analyse(real, merged, w, h);
            Assert.IsFalse(ok.CornerArtifact);
            Assert.AreEqual(1.0, ok.Share);
            Assert.AreEqual(300.0, ok.CentreMinM);
            Assert.IsTrue(ok.CentreMinM <= S0DepthCheck.CentreMaxM);
            Assert.IsTrue(S0DepthCheck.GroundOk(true, ok.Share));
            Assert.IsTrue(S0DepthCheck.GroundOk(false, 0.0), "without the ground only the pod holds a depth");
            Assert.IsTrue(ok.CentreMinM >= S0DepthCheck.CentreMinM);
            Assert.IsTrue(ok.FarMedianM >= S0DepthCheck.FarMedianMinM);
            Assert.AreEqual(w * h, ok.DistinctValues, "every pixel's depth differs in the ramp");
            Assert.IsFalse(S0DepthCheck.DistinctOk(true, 999));
            Assert.IsTrue(S0DepthCheck.DistinctOk(true, S0DepthCheck.DistinctMin));
            Assert.IsTrue(S0DepthCheck.DistinctOk(false, 0));
            Assert.IsTrue(S0DepthCheck.SizeEqual(1920f, 1080f, 1920, 1080));
            Assert.IsFalse(S0DepthCheck.SizeEqual(1707f, 960f, 1920, 1080));
            Assert.IsFalse(S0DepthCheck.SizeEqual(float.NaN, float.NaN, 1920, 1080), "not read: no pass");
            // a constant block with depth elsewhere too is no artifact
            var both = (float[])raw.Clone();
            both[40 * w + 40] = 0.5f;
            Assert.IsFalse(S0DepthCheck.CornerArtifact(both, w, h, 257));

            var f = new S0CaptureFrame();
            Assert.AreEqual(0f, S0CaptureReplay.CapturedDepthMaxM(f), "a capture before the cap");
            f.Constants["comp._Depth00Range"] = new[] { 0.21f, 880804f, 0f, 45000f };
            Assert.AreEqual(45000f, S0CaptureReplay.CapturedDepthMaxM(f));
        }

        [TestMethod]
        public void TheLayScheduleRestoresToTheSamePlansInEveryState()
        {
            // snapshots taken while laying the first time, while drawing with the round robin, and in the middle of a re-lay; a schedule
            // restored from each plans the same fills and draws as the original for the next 200 frames (moving camera: more re-lays)
            PlaceFrame place = S0MarchPoses.Place;
            float e = 0.3f, n = 0.2f, u = (float)Math.Sqrt(1.0 - 0.13);
            foreach (int at in new[] { 3, FieldHostRenderer.LayFrames + 5, 60, 61, 62, 150 })
            {
                var a = new LightLaySchedule();
                for (int i = 0; i < at; i++) a.Next(Moving(i, 1250.0), place, Zb, Zt, e, n, u);
                LightLaySchedule.State s = a.Snapshot();
                // through the record's numbers (the text round trip itself is TheCaptureRecordRoundTripsBitForBit)
                LightLaySchedule.State viaRecord = S0Capture.LayOf(S0Capture.LayNumbers(s));
                Array.Copy(s.DrawOrigins, viaRecord.DrawOrigins, s.DrawOrigins.Length);
                Array.Copy(s.FillOrigins, viaRecord.FillOrigins, s.FillOrigins.Length);
                var b = new LightLaySchedule();
                b.Restore(viaRecord);
                Assert.AreEqual(a.Laid, b.Laid, "laid at " + at);
                Assert.AreEqual(a.Relaying, b.Relaying, "relaying at " + at);
                for (int i = at; i < at + 200; i++)
                {
                    MarchCamera cam = Moving(i, 1250.0);
                    a.Next(cam, place, Zb, Zt, e, n, u);
                    b.Next(cam, place, Zb, Zt, e, n, u);
                    string w = "snapshot at " + at + ", frame " + i;
                    Assert.AreEqual(a.FillVolume, b.FillVolume, w);
                    Assert.AreEqual(a.FillFirstSlice, b.FillFirstSlice, w);
                    Assert.AreEqual(a.DrawVolume, b.DrawVolume, w);
                    Assert.AreEqual(a.FillIsLay, b.FillIsLay, w);
                    Assert.AreEqual(a.Swapped, b.Swapped, w);
                    Assert.AreEqual(a.Relays, b.Relays, w);
                    Assert.AreEqual(Bits(a.FillCamX), Bits(b.FillCamX), w);
                    Assert.AreEqual(Bits(a.DrawCamY), Bits(b.DrawCamY), w);
                    SameBits(a.FillOrigins, b.FillOrigins, w + " fill origins");
                    SameBits(a.DrawOrigins, b.DrawOrigins, w + " draw origins");
                }
            }
        }

        [TestMethod]
        public void TheConstantsComparisonNamesTheFirstDifference()
        {
            var want = new SortedDictionary<string, float[]>(StringComparer.Ordinal)
            {
                { "_MarchCamHi", new[] { 1f, 2f, 3f, 4f } },
                { "comp._PrevDelta", new[] { 0.1f, 0.2f, 0.3f, 0.016f } },
            };
            Func<SortedDictionary<string, float[]>> copy = () =>
            {
                var c = new SortedDictionary<string, float[]>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, float[]> kv in want) c[kv.Key] = (float[])kv.Value.Clone();
                return c;
            };
            Assert.IsNull(S0CaptureReplay.CompareConstants(want, copy()), "identical");
            SortedDictionary<string, float[]> wall = copy();
            wall["comp._PrevDelta"][3] = 0.0333f;
            Assert.IsNull(S0CaptureReplay.CompareConstants(want, wall), "the motion-vector pass's wall-clock dt is not compared");
            SortedDictionary<string, float[]> moved = copy();
            moved["comp._PrevDelta"][0] = BitConverter.ToSingle(BitConverter.GetBytes(Bits(0.1f) + 1), 0);
            StringAssert.Contains(S0CaptureReplay.CompareConstants(want, moved), "comp._PrevDelta[0]", "one ulp is a difference");
            SortedDictionary<string, float[]> sign = copy();
            sign["_MarchCamHi"][0] = 1f;
            want["_MarchCamHi"][1] = 0f;
            sign["_MarchCamHi"][1] = -0f;
            StringAssert.Contains(S0CaptureReplay.CompareConstants(want, sign), "_MarchCamHi[1]", "-0 is not +0 (bits)");
            want["_MarchCamHi"][1] = 2f;
            SortedDictionary<string, float[]> missing = copy();
            missing.Remove("_MarchCamHi");
            StringAssert.Contains(S0CaptureReplay.CompareConstants(want, missing), "_MarchCamHi not uploaded");
            SortedDictionary<string, float[]> extra = copy();
            extra["_FsSun"] = new float[4];
            StringAssert.Contains(S0CaptureReplay.CompareConstants(want, extra), "_FsSun uploaded but not in the capture");
        }

        [TestMethod]
        public void TheFieldInputsInTheRecordGiveTheGamesDefinitionHash()
        {
            // the player rebuilds the field from the record's numbers; the definition hash of the round-tripped inputs is the original's
            // (the replay refuses a capture whose hash it does not reproduce)
            string folder = Temp();
            try
            {
                S0Capture a = Sample(folder);
                a.Inputs.SurfaceK = new double[37];
                for (int i = 0; i < 37; i++) a.Inputs.SurfaceK[i] = 250.0 + 40.0 * Math.Cos((i * 5.0 - 90.0) * Math.PI / 180.0) + i * 1e-13;
                a.DefinitionHash = a.Inputs.DefinitionHash();
                a.Save(folder);
                S0Capture b = S0Capture.Load(folder);
                Assert.AreEqual(a.DefinitionHash, b.Inputs.DefinitionHash());
                b.Inputs.SurfaceK[3] = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(b.Inputs.SurfaceK[3]) + 1);
                Assert.AreNotEqual(a.DefinitionHash, b.Inputs.DefinitionHash(), "one bit of the profile changes the hash");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // --- T3 and T1b ------------------------------------------------------------------------------------------------------------------

        private static float[] Image(int w, int h, int channels, float floor)
        {
            var v = new float[w * h * channels];
            for (int i = 0; i < v.Length; i++) v[i] = floor + (float)(0.5 + 0.4 * Math.Sin(i * 0.0137) * Math.Cos(i * 0.00071));
            return v;
        }

        [TestMethod]
        public void T3GivesZeroOnIdenticalInputs()
        {
            float[] a = Image(200, 120, 4, 0.05f);
            S0T3Result r = S0T3.Compare(a, (float[])a.Clone(), 200, 120, 4, 4);
            Assert.AreEqual(0.0, r.P999);
            Assert.AreEqual(0.0, r.Mean);
            Assert.AreEqual(0.0, r.MaxTile);
            Assert.AreEqual(0.0, r.MaxAbs);
            Assert.AreEqual(0, r.NonFinite);
            Assert.IsTrue(r.NoFailure);
            Assert.IsFalse(r.Complete, "FLIP not computed: no complete verdict");
            Assert.IsFalse(r.Passed, "P09-CHECK N2: never a T3 pass without FLIP");
            Assert.IsTrue(S0T3.Compare(a, (float[])a.Clone(), 200, 120, 4, 4, 0.0).Passed, "with FLIP 0 (identical images) it passes");
            // zero against zero (a clear cloud buffer) is no difference
            Assert.IsTrue(S0T3.Compare(new float[400], new float[400], 10, 10, 4, 4, 0.0).Passed);
        }

        [TestMethod]
        public void T3FlagsAnInjected1e3Change()
        {
            // the done criterion's change: every value x (1 + 1e-3); the per-pixel relative difference is 1e-3 / (1 + 1e-3) everywhere, so
            // the mean (bar 1e-4) flags it; the 99.9th percentile (bar 1e-3, "greater than") and the tiles (0.5 %) do not
            float[] a = Image(200, 120, 4, 0.05f);
            S0T3Result r = S0T3.Compare(a, S0T3.Inject(a, S0T3.Injected), 200, 120, 4, 3);
            Assert.IsFalse(r.NoFailure, r.Line());
            Assert.AreEqual(1e-3 / (1 + 1e-3), r.Mean, 2e-7);
            Assert.IsTrue(r.P999 <= S0T3.P999Bar);
            Assert.IsTrue(r.MaxTile < S0T3.TileBar);
            Assert.AreEqual(1, r.Failures.Count, r.Line());
            StringAssert.Contains(r.Failures[0], "mean relative");
            // 1e-3 absolute on a cleared (zero) cloud buffer: relative 1 there
            var zero = new float[400];
            var plus = new float[400];
            for (int i = 0; i < plus.Length; i++) plus[i] = 1e-3f;
            Assert.IsFalse(S0T3.Compare(zero, plus, 10, 10, 4, 4).NoFailure);
        }

        [TestMethod]
        public void EachT3CriterionFlagsAlone()
        {
            const int w = 200, h = 120;
            float[] a = Image(w, h, 4, 0.05f);
            // (1) 0.2 % of the pixels 10 % off: the 99.9th percentile; the mean 2e-4 also exceeds 1e-4 (the percentile is what this asserts)
            float[] p = (float[])a.Clone();
            for (int i = 0; i < w * h; i += 500) p[4 * i] *= 1.1f;
            S0T3Result rp = S0T3.Compare(a, p, w, h, 4, 4);
            Assert.IsTrue(rp.P999 > S0T3.P999Bar, rp.Line());
            Assert.IsTrue(rp.Failures.Exists(f => f.StartsWith("p99.9", StringComparison.Ordinal)), rp.Line());
            // (3) one 40 x 40 tile 1 % brighter: the tile (the mean over the image stays 6.7e-4 / ... and the percentile flags too: the tile is
            // 6.7 % of the pixels); a 0.6 % tile on a 400 x 400 image fails the tile bar alone
            float[] big = Image(400, 400, 4, 0.05f);
            float[] t = (float[])big.Clone();
            for (int y = 40; y < 80; y++)
            for (int x = 80; x < 120; x++)
                for (int c = 0; c < 3; c++) t[4 * (y * 400 + x) + c] *= 1.006f;
            S0T3Result rt = S0T3.Compare(big, t, 400, 400, 4, 3);
            Assert.IsTrue(rt.MaxTile > S0T3.TileBar, rt.Line());
            Assert.IsTrue(rt.Failures.Exists(f => f.StartsWith("a 40 x 40 tile", StringComparison.Ordinal)), rt.Line());
            // the partial tiles at the edges count: a change only in the last 10 columns of a 410-wide image
            float[] e410 = Image(410, 40, 4, 0.05f), e2 = (float[])e410.Clone();
            for (int y = 0; y < 40; y++)
            for (int x = 400; x < 410; x++) e2[4 * (y * 410 + x)] *= 1.02f;
            Assert.IsTrue(S0T3.Compare(e410, e2, 410, 40, 4, 1).MaxTile > S0T3.TileBar, "the right edge's partial tile");
            // non-finite: a NaN in the test image fails
            float[] nan = (float[])a.Clone();
            nan[17] = float.NaN;
            S0T3Result rn = S0T3.Compare(a, nan, w, h, 4, 4);
            Assert.AreEqual(1, rn.NonFinite);
            Assert.IsFalse(rn.NoFailure);
            // the same NaN in both is no difference
            Assert.AreEqual(0, S0T3.Compare(nan, (float[])nan.Clone(), w, h, 4, 4).NonFinite);
            // (4) FLIP when given: above 0.01 fails, below passes, and the verdict is complete
            S0T3Result rf = S0T3.Compare(a, a, w, h, 4, 4, 0.02);
            Assert.IsTrue(rf.Complete);
            Assert.IsFalse(rf.Passed);
            Assert.IsTrue(S0T3.Compare(a, a, w, h, 4, 4, 0.005).Passed);
            // only the compared channels count: alpha differs, colour does not
            float[] alpha = (float[])a.Clone();
            for (int i = 3; i < alpha.Length; i += 4) alpha[i] *= 2f;
            Assert.IsTrue(S0T3.Compare(a, alpha, w, h, 4, 3, 0.0).Passed);
            Assert.IsFalse(S0T3.Compare(a, alpha, w, h, 4, 4, 0.0).Passed);
        }

        [TestMethod]
        public void T1bPassesWithinTenPercentAndGivesTheFactor()
        {
            double d, f;
            Assert.IsTrue(S0T1b.Passes(4.0, 4.39, out d, out f));
            Assert.AreEqual(0.0975, d, 1e-12);
            Assert.AreEqual(4.0 / 4.39, f, 1e-12);
            Assert.IsTrue(S0T1b.Passes(4.0, 3.61, out d, out f));
            Assert.IsFalse(S0T1b.Passes(4.0, 4.41, out d, out f));
            Assert.IsFalse(S0T1b.Passes(4.0, 3.59, out d, out f));
            Assert.IsFalse(S0T1b.Passes(0.0, 1.0, out d, out f));
            Assert.IsFalse(S0T1b.Passes(4.0, double.NaN, out d, out f));
        }

        [TestMethod]
        public void TheHIsTheLightVolumesFullRefreshCycle()
        {
            // P9-v4 3.6 "after H = 64 frames"; the capture carries the volumes, so the replay is exact from its first frame; H equals the
            // round robin's full cycle (every slice of every cascade refreshed once inside the window)
            Assert.AreEqual(64, S0Capture.H);
            Assert.AreEqual(FieldLightVolume.FullRefreshFrames, S0Capture.H);
        }
    }
}
