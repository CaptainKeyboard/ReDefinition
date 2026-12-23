using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Core;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // S0 P07 (P4-v4 WP1 frame core): the game host's frame math against the weather player's harness. FieldScene builds its constants
    // directly in the body frame (FieldScene.View: MarchConstants.Build(Camera(name), DisplayH 1080, S0MarchPoses.Place, Region(stub),
    // Fs3Settings(), CoverUnion.DecorrelationLengthM(sheet), slice)); the host gets the same pose as the GAME gives it: in a world frame
    // with the body somewhere else (KSP's floating origin) and turned (the body's rotation). The host's constants must be the harness's:
    // positions to the two-float split, directions and the shell constants c = |o|^2 - r^2 (double, then float) to float rounding.
    [TestClass]
    public class P07HostFrameTests
    {
        private const int W = 1920, H = 1080, DisplayH = 1080;   // FieldScene's targets
        private const float Lv = 667f;                          // any overlap length: it passes through unchanged

        // KSP's world in UNITY'S LEFT-HANDED NUMBERS (P07 review B1): world = B + M x (body frame), M = a rotation about a skew axis after a
        // mirror (det -1), so numerically the longitude-90 point lies at -Cross(north, lon0) as with KSP's east-positive longitudes, and the
        // camera's right is Unity's transform.right = Cross(up, forward) computed on the world numbers (not M applied to MarchCamera.Right).
        // B like a floating origin 700 km away.
        private static readonly Double3 B = new Double3(-123456.75, 34567.125, 712345.5);

        private static Double3 R(Double3 v)
        {
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            return S0MarchPoses.Rotate(new Double3(v.X, v.Y, -v.Z), axis, 1.234);
        }

        // A RIGHT-handed world (a proper rotation): not the game's; with Unity's right rule its camera disagrees with the body frame.
        private static Double3 Proper(Double3 v)
        {
            Double3 axis = new Double3(0.3, -0.8, 0.52).Normalized;
            return S0MarchPoses.Rotate(v, axis, 1.234);
        }

        private static HostPose WorldPose(MarchCamera cam, double radius, Double3 sunBody, double ut)
        {
            return new HostPose
            {
                CameraWorld = B + R(cam.Position),
                ForwardWorld = R(cam.Forward),
                UpWorld = R(cam.Up),
                RightWorld = Double3.Cross(R(cam.Up), R(cam.Forward)),
                SunWorld = B + R(sunBody),
                Body = BodyFrame.FromSurfacePoints(B, B + R(new Double3(radius, 0, 0)), B + R(new Double3(0, radius, 0)), B + R(new Double3(0, 0, radius))),
                FovYDeg = S0MarchPoses.FovYDeg,
                Width = W,
                Height = H,
                DisplayHeight = DisplayH,
                RenderUt = ut,
            };
        }

        // FieldScene's camera for a harness pose: the pose's position and axes at the field scene's size.
        private static MarchCamera HarnessCamera(string name, double top)
        {
            MarchCamera c = FieldSlicePoses.Pose(name, top);
            return new MarchCamera(c.Position, c.Forward, c.Up, S0MarchPoses.FovYDeg, W, H);
        }

        // A region like FieldScene.Region's (the stub types' range about the place; the exact numbers do not matter for the frame math,
        // the same region goes to both sides).
        private static OccupiedRegion Region(PlaceFrame p)
        {
            return new OccupiedRegion(500.0, 1250.0, p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 875.0), 724077.0, 0.0);
        }

        private static float Ulp(float v)
        {
            float a = Math.Abs(v);
            int bits = BitConverter.ToInt32(BitConverter.GetBytes(a), 0);
            return BitConverter.ToSingle(BitConverter.GetBytes(bits + 1), 0) - a;
        }

        private static void Near(float[] expected, float[] actual, float abs, string what)
        {
            for (int i = 0; i < 4; i++)
                Assert.IsTrue(Math.Abs(expected[i] - actual[i]) <= abs + 2f * Ulp(expected[i]),
                    what + "[" + i + "]: harness " + expected[i].ToString("R") + ", host " + actual[i].ToString("R"));
        }

        [TestMethod]
        public void TheHostsConstantsAreTheHarnessConstantsForEveryFieldPose()
        {
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            MarchSettings settings = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier);
            string[] names = { "ground_up", "flight_3km", "flight_20km", "orbit_nadir", "orbit_slant", "limb", "low_above", "near_side", "ground_up_deck" };
            foreach (string name in names)
            {
                MarchCamera cam = HarnessCamera(name, region.TopM);
                MarchConstants expected = MarchConstants.Build(cam, DisplayH, place, region, settings, Lv, 0);
                var host = new FieldHostFrame(place, region, settings, Lv);
                HostFrame f = host.Step(WorldPose(cam, place.RadiusM, place.Up * 1.5e11, 0.0));
                MarchConstants k = f.Constants;
                // the position: o = hi + lo within 1 mm of the harness's (the world round trip in double)
                for (int i = 0; i < 3; i++)
                {
                    double o = (double)expected.CamHi[i] + expected.CamLo[i], oh = (double)k.CamHi[i] + k.CamLo[i];
                    Assert.AreEqual(o, oh, 1e-3, name + " camera position " + i);
                }
                Near(expected.CamFwd, k.CamFwd, 1e-6f, name + " forward");
                Near(expected.CamRight, k.CamRight, 1e-6f, name + " right");
                Near(expected.CamUp, k.CamUp, 1e-6f, name + " up");
                Near(expected.Target, k.Target, 0f, name + " target");
                // the shell constants: c from |o|^2 in double; 1e-13 of |o|^2 (0.04 m^2 at orbit) bounds the world round trip's share
                // (position error ~1e-10 m x 2 |o|), far below c_R's 0.25 m^2 float step at the ground
                double oo = 0;
                for (int i = 0; i < 3; i++) oo += Math.Pow((double)expected.CamHi[i] + expected.CamLo[i], 2);
                Near(expected.ShellC, k.ShellC, (float)(1e-13 * oo), name + " shell c");
                Near(expected.ShellR, k.ShellR, 0f, name + " shell r");
                Assert.AreEqual(expected.ShellTopM, k.ShellTopM, 1e-6, name + " shell top");
                Assert.AreEqual(expected.ShellBottomM, k.ShellBottomM, 1e-6, name + " shell bottom");
                Near(expected.PlaceE, k.PlaceE, 1e-3f, name + " place E (w = o . E)");
                Near(expected.PlaceA, k.PlaceA, 1e-3f, name + " place A");
                Near(expected.PlaceP, k.PlaceP, 1e-3f, name + " place P");
                Near(expected.PlaceLat, k.PlaceLat, 0f, name + " place lat");
                Near(expected.Bounds, k.Bounds, 1e-3f, name + " bounds");
                Near(expected.Footprint, k.Footprint, 0f, name + " footprint");
                Near(expected.Step, k.Step, 0f, name + " step");
                Near(expected.Limits, k.Limits, 0f, name + " limits");
                Near(expected.Overlap, k.Overlap, 0f, name + " overlap");
                Near(expected.Floor2, k.Floor2, 0f, name + " floor2");
                Assert.AreEqual(1.0, f.RightAgreement, 1e-9, name + ": Unity's transform.right is MarchCamera's right (no mirror)");
                BodyFrame bf = WorldPose(cam, place.RadiusM, place.Up, 0.0).Body;
                Assert.AreEqual(-1.0, bf.WorldHandedness, "the test world is left-handed as Unity's");
                Assert.AreEqual(1.0, bf.Orthogonality, 1e-12, "the game's lon-90 point is the frame's Y");
            }
        }

        [TestMethod]
        public void APointToTheGameCamerasRightIsOnTheRightOfThePicture()
        {
            // in Unity's numbers: a point 100 m ahead and 30 m along transform.right (= Cross(up, forward)) must land at px > W / 2 (and a point
            // 30 m along transform.up at py > H / 2): the picture is not mirrored against the game's terrain
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            foreach (string name in new[] { "orbit_nadir", "low_above", "ground_up", "orbit_slant" })
            {
                MarchCamera cam = HarnessCamera(name, region.TopM);
                HostPose p = WorldPose(cam, place.RadiusM, place.Up * 1.5e11, 0.0);
                HostFrame f = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv).Step(p);
                Double3 world = p.CameraWorld + p.ForwardWorld * 100.0 + p.RightWorld * 30.0 + p.UpWorld * 30.0;
                double px, py;
                Assert.IsTrue(f.Camera.Project(p.Body.Point(world) - f.Camera.Position, out px, out py), name + ": in front");
                Assert.IsTrue(px > W / 2.0, name + ": the game's right is the picture's right (px " + px.ToString("0") + ")");
                Assert.IsTrue(py > H / 2.0, name + ": the game's up is the picture's up (py " + py.ToString("0") + ")");
            }
        }

        [TestMethod]
        public void TheGeographyComesFromTheGamesOwnPoints()
        {
            // the stub place's east at the place, in Unity's numbers, is east in the body frame (the wind and the sun's east part follow it)
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            HostPose p = WorldPose(HarnessCamera("orbit_nadir", region.TopM), place.RadiusM, place.East * 1.5e11, 0.0);
            Double3 eastWorld = R(place.East);
            Assert.AreEqual(1.0, Double3.Dot(p.Body.Direction(eastWorld), place.East), 1e-12, "east stays east");
            HostFrame f = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv).Step(p);
            Assert.AreEqual(1f, f.SunEast, 1e-6f, "a sun due east arrives due east");
        }

        [TestMethod]
        public void ARightHandedWorldIsCaughtAndNotDrawn()
        {
            // a world that is not Unity's (proper map) but whose camera right follows Unity's rule: the frame core reports a disagreement of
            // -1, below S0FieldHost.MinRightAgreement (the host then draws nothing and warns once)
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            MarchCamera cam = HarnessCamera("low_above", region.TopM);
            double r = place.RadiusM;
            var p = new HostPose
            {
                CameraWorld = B + Proper(cam.Position), ForwardWorld = Proper(cam.Forward), UpWorld = Proper(cam.Up),
                RightWorld = Double3.Cross(Proper(cam.Up), Proper(cam.Forward)), SunWorld = B + Proper(place.Up * 1.5e11),
                Body = BodyFrame.FromSurfacePoints(B, B + Proper(new Double3(r, 0, 0)), B + Proper(new Double3(0, r, 0)), B + Proper(new Double3(0, 0, r))),
                FovYDeg = S0MarchPoses.FovYDeg, Width = W, Height = H, DisplayHeight = DisplayH,
            };
            HostFrame f = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv).Step(p);
            Assert.AreEqual(-1.0, f.RightAgreement, 1e-9);
            Assert.IsTrue(f.RightAgreement < S0FieldHost.MinRightAgreement);
            Assert.AreEqual(1.0, p.Body.WorldHandedness);
        }

        [TestMethod]
        public void ThePictureRowReadsTheSunUnderTheCentrePixelOfTheCapturedFrame()
        {
            // gf-pkg-6 item 2: a map camera at 3 radii on the star's side looking at the body: 90 deg under the centre pixel; the same pose
            // with the star behind the body: -90; a camera looking past the body: the limb's closest point (hit 0); a frame not drawn: NaN
            double r = 600000.0;
            var dir = new Double3(0.3, -0.8, 0.52).Normalized;
            Func<Double3, Double3, Double3, HostPose> pose = (cam, fwd, sun) => new HostPose
            {
                CameraWorld = B + cam, ForwardWorld = fwd, UpWorld = new Double3(0, 0, 1), RightWorld = Double3.Cross(new Double3(0, 0, 1), fwd), SunWorld = B + sun,
                Body = BodyFrame.FromSurfacePoints(B, B + new Double3(r, 0, 0), B + new Double3(0, r, 0), B + new Double3(0, 0, r)),
            };
            double hit;
            S0FieldHost.PictureCentreRow(pose(dir * (3.0 * r), dir * -1.0, dir * 1.5e11), r, 1001);
            S0FieldHost.PictureCentreRow(pose(dir * (3.0 * r), dir * -1.0, dir * -1.5e11), r, 1002);
            Double3 side = Double3.Cross(dir, new Double3(0, 0, 1)).Normalized;
            S0FieldHost.PictureCentreRow(pose(dir * (3.0 * r), side, dir * 1.5e11), r, 1003);
            Assert.AreEqual(90.0, S0FieldHost.PictureCentreSunDeg(1001, out hit), 1e-6, "lit side");
            Assert.AreEqual(1.0, hit);
            Assert.AreEqual(-90.0, S0FieldHost.PictureCentreSunDeg(1002, out hit), 1e-6, "night side");
            Assert.AreEqual(90.0, S0FieldHost.PictureCentreSunDeg(1003, out hit), 1e-6, "past the body: the closest point lies under the camera");
            Assert.AreEqual(0.0, hit);
            Assert.IsTrue(double.IsNaN(S0FieldHost.PictureCentreSunDeg(1004, out hit)), "a frame not drawn");
            Assert.IsTrue(double.IsNaN(S0FieldHost.PictureCentreSunDeg(1001 + S0FieldHost.PictureFrames, out hit)), "an older frame's slot");
        }

        // FieldLightVolume.ShellRange of a stub-like field: the volume's z range (the schedule only lays windows; values as the field's)
        private const float Zb = 400f, Zt = 1300f;

        [TestMethod]
        public void TheLightVolumeIsNeverBlankAfterTheFirstLayWhileTheCameraMoves()
        {
            // review B2: in orbit at 2.2 km/s and 48 fps the lay centre crosses a quarter of cascade 0's window every ~14 frames. Only the
            // first lay (LayFrames frames) is undrawn; every re-lay fills the OTHER volume while the complete one is drawn, and swaps when
            // complete.
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            MarchCamera cam = HarnessCamera("flight_3km", region.TopM);
            var s = new LightLaySchedule();
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            int undrawn = 0, swaps = 0;
            for (int i = 0; i < 400; i++)
            {
                MarchCamera ci = cam.At(cam.Position + place.East * (2200.0 / 48.0 * i));
                s.Next(ci, place, Zb, Zt, e, n, u);
                if (!s.Laid) undrawn++;
                else Assert.IsTrue(s.DrawVolume == 0 || s.DrawVolume == 1, "a drawn volume");
                // (on the swap frame the last chunk was recorded before the march, which then reads the volume it completed)
                if (s.Laid && s.FillIsLay && !s.Swapped)
                    Assert.AreNotEqual(s.DrawVolume, s.FillVolume, "frame " + i + ": a re-lay never fills the drawn volume");
                if (s.Swapped) swaps++;
            }
            // the first lay's last chunk is recorded before that frame's march: LayFrames - 1 undrawn frames
            Assert.AreEqual(FieldHostRenderer.LayFrames - 1, undrawn, "only the first lay is undrawn");
            // expected from the motion: the lay centre (above the layer: about the camera's own motion) moves 2200 / 48 m per frame; a
            // re-lay starts when it has left the DRAWN lay's centre by a quarter of cascade 0's window, the drawn centre being the one laid
            // at the last start (it is drawn from its swap on, LayFrames - 1 frames later; the period is set by the starts)
            double step = 2200.0 / 48.0, quarter = LightLaySchedule.MoveShare * FieldLightVolume.GridN * FieldLightVolume.VoxelOf(0);
            int period = Math.Max((int)Math.Ceiling(quarter / step), FieldHostRenderer.LayFrames);
            int expected = (400 - 1) / period + 1;
            Assert.IsTrue(Math.Abs(s.Relays - expected) <= 1, "re-lays " + s.Relays + ", expected " + expected + " (one every " + period + " frames)");
            Assert.AreEqual(s.Relays - (s.Relaying ? 1 : 0), swaps, "every finished re-lay swaps");
        }

        [TestMethod]
        public void AStillCameraLaysOnceInEveryView()
        {
            // P07-CHECK note 1: a still camera (views from above the layer included, whose lay centre lies km ahead of the camera) lays
            // once; afterwards only the round-robin fill runs
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            foreach (string name in new[] { "flight_3km", "low_above", "flight_20km", "deck_edge_above", "orbit_slant", "limb", "ground_up", "orbit_nadir" })
            {
                MarchCamera cam = HarnessCamera(name, region.TopM);
                var s = new LightLaySchedule();
                int roundRobin = 0;
                for (int i = 0; i < 200; i++)
                {
                    s.Next(cam, place, Zb, Zt, e, n, u);
                    if (!s.FillIsLay) roundRobin++;
                }
                Assert.AreEqual(1, s.Relays, name + ": one lay");
                Assert.AreEqual(200 - FieldHostRenderer.LayFrames, roundRobin, name + ": the round-robin fill runs every frame after the lay");
            }
        }

        [TestMethod]
        public void TheSunAloneNeverBlanksTheCloudsAtAnyWarpRate()
        {
            // review B2: at 1x the sun moves 1e-5 rad per frame (no re-lay: the round-robin fill follows _FsSun); under warp it turns by
            // up to 20 deg per frame: re-lays run back to back, but every frame after the first lay is drawn, and a running re-lay is
            // never restarted (it finishes in LayFrames frames).
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            MarchCamera cam = HarnessCamera("low_above", region.TopM);
            foreach (double degPerFrame in new[] { 0.0006, 0.5, 5.0, 20.0 })
            {
                var s = new LightLaySchedule();
                int undrawn = 0, layRun = 0, longestRun = 0;
                for (int i = 0; i < 300; i++)
                {
                    double el = 30.0 * Math.PI / 180.0, az = degPerFrame * i * Math.PI / 180.0;
                    s.Next(cam, place, Zb, Zt, (float)(Math.Sin(az) * Math.Cos(el)), (float)(Math.Cos(az) * Math.Cos(el)), (float)Math.Sin(el));
                    if (!s.Laid) undrawn++;
                    layRun = s.FillIsLay ? layRun + 1 : 0;
                    longestRun = Math.Max(longestRun, layRun);
                    if (s.Swapped) layRun = 0;
                }
                Assert.AreEqual(FieldHostRenderer.LayFrames - 1, undrawn, degPerFrame + " deg/frame: only the first lay is undrawn");
                if (degPerFrame < 0.01) Assert.AreEqual(1, s.Relays, "1x: the sun alone does not re-lay");
                Assert.AreEqual(FieldHostRenderer.LayFrames, longestRun, degPerFrame + " deg/frame: every lay runs LayFrames frames, none restarted");
            }
        }

        [TestMethod]
        public void TheDepthPlanesComeFromTheProjection()
        {
            // KSP's flight camera (memory 2026-11-27): properties 0.21 m / 750 km, the float32 projection stands for ~880 km. The planes
            // from the float P22 / P23 reproduce the projection's own decode a / (d + b) (SceneEyeDepth's terms), whatever far plane the
            // float terms stand for.
            const float n = 0.21f, fProp = 750000f;
            float p22 = -(fProp + n) / (fProp - n), p23 = -2f * fProp * n / (fProp - n);
            float near, far;
            DepthPlanes.FromProjection(p22, p23, out near, out far);
            double a = -0.5 * p23, b = 0.5 * (-1.0 - p22);
            foreach (double z in new[] { 1.0, 1000.0, 50000.0, 370000.0 })
            {
                double d = a / z - b;   // the reversed depth the projection writes for eye depth z
                double decoded = (double)far * near / (d * (far - near) + near);
                Assert.AreEqual(z, decoded, z * 2e-3, "eye depth " + z + " through the planes");
            }
        }

        [TestMethod]
        public void TheProductSettingsAreFieldScenesFs3Settings()
        {
            // FieldScene.Fs3Settings: MinStepM 1.5, ClearFloorM FieldCost.ClearFloorM, CapSamples 8, NMax 256, Requeries 1, TMin FieldCost.TMin;
            // the rest MarchSettings' defaults
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), d = new MarchSettings();
            Assert.AreEqual(1.5f, s.MinStepM);
            Assert.AreEqual(FieldCost.ClearFloorM, s.ClearFloorM);
            Assert.AreEqual(8f, s.CapSamples);
            Assert.AreEqual(256f, s.NMax);
            Assert.AreEqual(1f, s.Requeries);
            Assert.AreEqual(FieldCost.TMin, s.TMin);
            Assert.AreEqual(d.AlphaMax, s.AlphaMax);
            Assert.AreEqual(d.CStep, s.CStep);
            Assert.AreEqual(d.KLod, s.KLod);
            Assert.AreEqual(d.VerticalCells, s.VerticalCells);
            Assert.AreEqual(d.FootprintBlend, s.FootprintBlend);
        }

        [TestMethod]
        public void NMaxIsTheOnlyTierKnobAndLowAndMediumAre192()
        {
            // D-FPS-2 (owner 2026-12-14): L4-6 N_max 192 at Medium; Auto read as Medium (TierRows.For); Low 192 too (Claude (D-FPS-4), not
            // an owner decision: a lower tier is never slower than Medium); High and above keep FS3's 256 (P4-v4 names no value); C13: every other march
            // setting is the same in every tier
            Assert.AreEqual(192f, FieldHostFrame.NMaxForTier((int)QualityTier.Medium));
            Assert.AreEqual(192f, FieldHostFrame.NMaxForTier((int)QualityTier.Auto));
            Assert.AreEqual(192f, FieldHostFrame.NMaxForTier((int)QualityTier.Low));
            foreach (QualityTier t in new[] { QualityTier.High, QualityTier.Ultra, QualityTier.Max })
                Assert.AreEqual(256f, FieldHostFrame.NMaxForTier((int)t), t.ToString());
            // no tier below another marches more samples than it (Low <= Medium <= High <= Ultra <= Max)
            QualityTier[] order = { QualityTier.Low, QualityTier.Medium, QualityTier.High, QualityTier.Ultra, QualityTier.Max };
            for (int i = 1; i < order.Length; i++)
                Assert.IsTrue(FieldHostFrame.NMaxForTier((int)order[i - 1]) <= FieldHostFrame.NMaxForTier((int)order[i]), order[i - 1] + " vs " + order[i]);
            Assert.AreEqual((int)QualityTier.High, FieldHostFrame.ReferenceTier);
            Assert.AreEqual((int)QualityTier.Medium, FieldHostFrame.TierMedium);
            MarchSettings r = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier);
            foreach (QualityTier t in new[] { QualityTier.Auto, QualityTier.Low, QualityTier.Medium, QualityTier.High, QualityTier.Ultra, QualityTier.Max })
            {
                MarchSettings s = FieldHostFrame.ProductSettings((int)t);
                Assert.AreEqual(FieldHostFrame.NMaxForTier((int)t), s.NMax, t.ToString());
                Assert.AreEqual(r.MinStepM, s.MinStepM);
                Assert.AreEqual(r.ClearFloorM, s.ClearFloorM);
                Assert.AreEqual(r.CapSamples, s.CapSamples);
                Assert.AreEqual(r.Requeries, s.Requeries);
                Assert.AreEqual(r.TMin, s.TMin);
                Assert.AreEqual(r.AlphaMax, s.AlphaMax);
                Assert.AreEqual(r.CStep, s.CStep);
                Assert.AreEqual(r.KLod, s.KLod);
            }
        }

        [TestMethod]
        public void SliceSlotJitterAndHistoryFollowFieldScenesReconCell()
        {
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            var host = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            MarchCamera cam = HarnessCamera("orbit_nadir", region.TopM);
            // D-GF-80 (OWNER: cell 4 + V1b the product default everywhere): the product's frames run FieldScene's cell 4 with its 4 x 4 Bayer
            // slot order (FieldScene.SlotOrder4); FieldScene's cell 3 order stays the compare switch's (TheCellThreeCompareSwitchKeepsFieldScenesOrder)
            int[] slotOrder = { 0, 10, 2, 8, 5, 15, 7, 13, 1, 11, 3, 9, 4, 14, 6, 12 };
            Assert.IsTrue(FieldHostFrame.SparseRays, "the product default");
            MarchCamera previous = null;
            for (int i = 0; i < 40; i++)
            {
                MarchCamera ci = cam.At(cam.Position + place.East * (2200.0 / 60.0 * i));
                HostFrame f = host.Step(WorldPose(ci, place.RadiusM, place.Up * 1.5e11, 100.0 + i / 60.0));
                Assert.AreEqual(i % SpatioTemporalBlueNoise.DefaultSlices, f.Slice, "slice " + i);
                Assert.AreEqual(f.Slice, (int)f.Constants.Limits[3], "the STBN slice in _MarchLimits.w");
                Assert.AreEqual(slotOrder[i % 16], f.Slot, "slot " + i);
                Assert.AreEqual(4, f.Cell);
                Assert.AreEqual(FieldHostFrame.Halton(f.Slice + 1, 2) - 0.5f, f.JitterX);
                Assert.AreEqual(FieldHostFrame.Halton(f.Slice + 1, 3) - 0.5f, f.JitterY);
                Assert.AreEqual(i > 0, f.HistoryValid, "history from the second frame on");
                if (previous != null)
                {
                    // FieldScene.Upload(ki, ci, kPrev, ci.Position - prev.Position)
                    Assert.AreEqual(2200.0 / 60.0, f.Delta.Length, 1e-6, "o - o_prev");
                    Assert.AreEqual(1.0 / 60.0, f.DtUt, 1e-9, "game seconds since the previous frame");
                }
                previous = ci;
            }
            Assert.AreEqual(0.5f, FieldHostFrame.Halton(1, 2));
            Assert.AreEqual(1f / 3f, FieldHostFrame.Halton(1, 3), 1e-7f);
            host.Reset();
            Assert.IsFalse(host.Step(WorldPose(cam, place.RadiusM, place.Up, 0.0)).HistoryValid, "a reset starts a fresh history");
        }

        // A1 R2 (audit 2026-12-21 renderer #2): a camera cut (the shared frame's reset reason) and a flight <-> map camera switch reset the
        // cloud history before the frame's Step: that frame has no history (the renderer's _FsTemporal.y 0), the next one has it again;
        // without a cut nothing resets
        [TestMethod]
        public void ACameraCutOrAMapViewSwitchStartsAFreshCloudHistory()
        {
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            var host = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            MarchCamera cam = HarnessCamera("orbit_nadir", region.TopM);
            Func<int, HostPose> pose = i => WorldPose(cam.At(cam.Position + place.East * (10.0 * i)), place.RadiusM, place.Up * 1.5e11, 100.0 + i / 60.0);
            Assert.IsFalse(host.CutReset(null, false), "the first frame: no cut");
            Assert.IsFalse(host.Step(pose(0)).HistoryValid);
            for (int i = 1; i < 4; i++)
            {
                Assert.IsFalse(host.CutReset(null, false), "no reason, same camera: no reset " + i);
                Assert.IsTrue(host.Step(pose(i)).HistoryValid, "history kept " + i);
            }
            Assert.IsTrue(host.CutReset("camera target now 'Kerbal X'", false), "a reason resets");
            HostFrame cut = host.Step(pose(4));
            Assert.IsFalse(cut.HistoryValid, "the cut frame has no history");
            Assert.AreEqual(0.0, cut.Delta.Length, "no reprojection offset from the old view");
            Assert.AreEqual(0.0, cut.DtUt, "no wind shift from the old view");
            Assert.IsFalse(host.CutReset(null, false));
            Assert.IsTrue(host.Step(pose(5)).HistoryValid, "the frame after the cut has history again");
            Assert.IsTrue(host.CutReset(null, true), "the map view on: another camera");
            Assert.IsFalse(host.Step(pose(6)).HistoryValid);
            Assert.IsFalse(host.CutReset(null, true), "the map view stays on");
            Assert.IsTrue(host.Step(pose(7)).HistoryValid);
            Assert.IsTrue(host.CutReset(null, false), "the map view off: the flight camera again");
            Assert.IsFalse(host.Step(pose(8)).HistoryValid);
        }

        private static string Source(params string[] parts)
        {
            string[] all = new string[parts.Length + 1];
            all[0] = RepoRoot.Root("src", "ReDefinition.csproj");
            Array.Copy(parts, 0, all, 1, parts.Length);
            string text = System.IO.File.ReadAllText(System.IO.Path.Combine(all));
            text = System.Text.RegularExpressions.Regex.Replace(text, @"/\*.*?\*/", " ", System.Text.RegularExpressions.RegexOptions.Singleline);
            return System.Text.RegularExpressions.Regex.Replace(text, @"//[^\n]*", " ");
        }

        // A1 R2: the game host feeds the shared frame's reset into the frame core before Step (PreCull; the game is not run by the tests)
        [TestMethod]
        public void TheGameHostResetsTheHistoryAtTheSharedFramesCut()
        {
            string host = Source("src", "Atmospheres", "DensityField", "HostGame", "S0FieldHost.cs");
            int read = host.IndexOf("cutBridge.HistoryResetReason", StringComparison.Ordinal);
            int reset = host.IndexOf("frameCore.CutReset(cutReason, mapMode)", StringComparison.Ordinal);
            int step = host.IndexOf("frameCore.Step(pose)", StringComparison.Ordinal);
            Assert.IsTrue(read > 0, "the host reads Frame.HistoryResetReason through the bridge");
            Assert.IsTrue(reset > read && step > reset, "CutReset runs before Step in PreCull");
        }

        // A1 R1 (audit 2026-12-21 renderer #1, TEST-GAP #20): the product Accumulate's fallback for an unmarched pixel with no lattice sample
        // at its depth never reads a sample at another depth (the composite is ZTest Always: far cloud over thin foreground). Text pins on the
        // kernel (comments stripped): the old depth-blind read is gone; the fallback is the counted 3 x 3 sample nearest to px, else
        // transparent; with no counted sample at all (cnt 0) the pixel's own history texel unless its cloud lies behind the scene.
        [TestMethod]
        public void TheAccumulateFallbackNeverTakesASampleAtAnotherDepth()
        {
            string cs = Source("unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "ReDefinitionAtmospheresFieldMarch.compute");
            int k = cs.IndexOf("void Accumulate(", StringComparison.Ordinal);
            Assert.IsTrue(k > 0);
            string acc = cs.Substring(k, cs.IndexOf("void LightFill(", k, StringComparison.Ordinal) - k);
            string flat = System.Text.RegularExpressions.Regex.Replace(acc, @"\s+", " ");
            StringAssert.DoesNotMatch(flat, new System.Text.RegularExpressions.Regex(@"FsStore\(mc\)"), "no read of the nearest lattice texel without a depth test");
            // the nearest counted sample is taken inside the depth-tested box loop, after its depth test
            int test = flat.IndexOf("if (abs(qd - sceneD) > FS_DEPTH_TOLERANCE * max(sceneD, 1e-3)) continue; float4 v = _MarchColour[FsStore(q)]; lo = min(lo, v);", StringComparison.Ordinal);
            int nearest = flat.IndexOf("if (e2 < qnD2) { qnD2 = e2; qn = q; }", StringComparison.Ordinal);
            Assert.IsTrue(test > 0 && nearest > test, "qn is a counted (depth-matched) sample");
            StringAssert.Contains(flat, "else fresh = cnt > 0.0 ? _MarchColour[FsStore(qn)] : 0.0;");
            StringAssert.Contains(flat, "else dcNow = cnt > 0.0 ? _MarchStats[FsStore(qn)].x : MARCH_FAR;");
            // cnt 0: the own history texel, point read, refused where its cloud lies behind this frame's scene
            int none = flat.IndexOf("else if (_FsTemporal.y > 0.5) {", StringComparison.Ordinal);
            Assert.IsTrue(none > 0, "the cnt 0 branch");
            string branch = flat.Substring(none);
            StringAssert.Contains(branch, "bool behind = dH < 0.5 * MARCH_FAR && sceneD < dH;");
            StringAssert.Contains(branch, "if (!behind) { outv = _FsHistory.Load(int3(t, 0)); dcOut = dH; }");
            Assert.AreEqual(-1, branch.IndexOf("FsHistory(", StringComparison.Ordinal), "no filtered history read in the fallback");
        }

        // gf-pkg-5 item 4: the lever's 4 x 4 slot order visits every slot once per 16 frames and each 2 x 2 quarter once per 4.
        // D-GF-80 (OWNER): cell 4 is the product default (was cell 3 until the SAV-1 measurements); cell 3 is the compare switch, whose
        // 9-slot order TheCellThreeCompareSwitchKeepsFieldScenesOrder pins. (Moved here from S0Series.BatchTests, TEST-AUDIT R6.)
        [TestMethod]
        public void TheSparseCellVisitsEverySlot()
        {
            var seen = new System.Collections.Generic.HashSet<int>();
            for (int i = 0; i < 16; i++) Assert.IsTrue(seen.Add(FieldHostFrame.SlotOf(i, FieldHostFrame.SparseCell)), "slot repeated at " + i);
            for (int g = 0; g < 4; g++)
            {
                var quarters = new System.Collections.Generic.HashSet<int>();
                for (int i = 4 * g; i < 4 * g + 4; i++)
                {
                    int s = FieldHostFrame.SlotOf(i, FieldHostFrame.SparseCell);
                    quarters.Add((s % 4) / 2 + 2 * ((s / 4) / 2));
                }
                Assert.AreEqual(4, quarters.Count, "frames " + 4 * g + ".." + (4 * g + 3));
            }
            Assert.IsTrue(FieldHostFrame.SparseRaysDefault);
            Assert.AreEqual(FieldHostFrame.SparseCell, FieldHostFrame.ActiveCell, "default: the product's cell 4");
        }

        // D-GF-80: cell 3 (the pre-D-GF-80 product) stays a compare switch (SparseRays off) with FieldScene's 3 x 3 slot order
        [TestMethod]
        public void TheCellThreeCompareSwitchKeepsFieldScenesOrder()
        {
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Region(place);
            var host = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            MarchCamera cam = HarnessCamera("orbit_nadir", region.TopM);
            int[] slotOrder = { 0, 4, 8, 1, 5, 6, 2, 3, 7 };
            try
            {
                FieldHostFrame.SparseRays = false;
                for (int i = 0; i < 20; i++)
                {
                    HostFrame f = host.Step(WorldPose(cam, place.RadiusM, place.Up * 1.5e11, 100.0 + i / 60.0));
                    Assert.AreEqual(slotOrder[i % 9], f.Slot, "slot " + i);
                    Assert.AreEqual(3, f.Cell);
                }
            }
            finally
            {
                FieldHostFrame.SparseRays = FieldHostFrame.SparseRaysDefault;
            }
        }

        [TestMethod]
        public void TheSunArrivesInThePlacesFrame()
        {
            // the harness's sun (FieldSlicePoses.SunLocal: 60 deg elevation, azimuth 135 deg) put into the world 1.5e11 m away along it
            PlaceFrame place = S0MarchPoses.Place;
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            Double3 dir = place.East * e + place.North * n + place.Up * u;
            OccupiedRegion region = Region(place);
            var host = new FieldHostFrame(place, region, FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), Lv);
            HostFrame f = host.Step(WorldPose(HarnessCamera("low_above", region.TopM), place.RadiusM, dir * 1.5e11, 0.0));
            Assert.AreEqual(e, f.SunEast, 1e-6f);
            Assert.AreEqual(n, f.SunNorth, 1e-6f);
            Assert.AreEqual(u, f.SunUp, 1e-6f);
        }

        [TestMethod]
        public void TheRegionIsFieldScenesRegionOfTheStubField()
        {
            // FieldScene.Region: bottom / top over the two types, centre at mid height over the stub place, radius sqrt(2) / 2 x the map's
            // width, the stub's ground
            DensityFieldSlice f = P07FieldTablesTests.Uncalibrated;
            PlaceFrame p = S0MarchPoses.Place;
            OccupiedRegion r = FieldHostFrame.RegionOf(f, p, 0f);
            double bottom = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            Assert.AreEqual(bottom, r.BottomM);
            Assert.AreEqual(top, r.TopM);
            Assert.AreEqual(Math.Sqrt(2.0) * 0.5 * f.Map.Nx * f.Map.TexelM, r.RadiusM);
            Double3 c = p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.5 * (bottom + top));
            Assert.AreEqual(0.0, (r.Centre - c).Length, 0.0);
        }

        [TestMethod]
        public void OffRecordsNothingAndOnRecordsTheProductPasses()
        {
            // OFF: no pass, nothing attached (the renderer detaches on an empty plan): the game's frame, difference 0
            foreach (bool bound in new[] { false, true })
                foreach (bool laid in new[] { false, true })
                    foreach (bool home in new[] { false, true })
                    {
                        string[] off = FieldHostPlan.Passes(false, bound, laid, home, true);
                        Assert.AreEqual(0, off.Length, "off records nothing");
                        Assert.IsFalse(FieldHostPlan.TouchesScreen(off));
                    }
            Assert.AreEqual(0, FieldHostPlan.Passes(true, false, false, true, true).Length, "on, the field not bound yet: nothing");
            Assert.AreEqual(0, FieldHostPlan.Passes(true, true, true, false, true).Length, "on, another body: nothing");
            Assert.AreEqual(0, FieldHostPlan.Passes(true, true, true, true, false).Length, "on, no flight camera: nothing");
            string[] lay = FieldHostPlan.Passes(true, true, false, true, true);
            CollectionAssert.AreEqual(new[] { FieldHostPlan.LightLay }, lay, "the light volume's lay first");
            Assert.IsFalse(FieldHostPlan.TouchesScreen(lay), "the lay draws nothing on the screen");
            string[] on = FieldHostPlan.Passes(true, true, true, true, true);
            // FieldScene.Record's order (recon_9): merged distance, light fill, march, accumulate, depth write, composite
            CollectionAssert.AreEqual(new[] { "merged_distance", "light_fill", "march", "accumulate", "depth_write", "composite" }, on);
            Assert.IsTrue(FieldHostPlan.TouchesScreen(on), "on draws");
            Assert.AreEqual(8, FieldHostRenderer.LayFrames, "the lay takes GridNz / SlicesPerFrame frames");
        }
    }
}
