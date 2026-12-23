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
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 P08 THE PLAYER DRY RUN OF THE K1 CELL LIST (S0-PLAN P08 done: "player dry run of the K1 cell list with measured time per cell; K1 total
    // incl. load <= 20 min"). The scene walks S0Cells.K1() (the probe's own list, linked) with the game host's renderer and frame core over the
    // stub, as S0Probe does in the game, and measures the seconds of every cell that the player can run:
    //   host.build         the product field from the tables cache (-tablesDir; a warm cache hits) + bind + the first lay until it draws
    //   V5.onoff           A-B-A-B (A on, B off), first window 10 s, the rest at the length the first window's frame-time half-width asks for
    //                      (G0Stats.WindowForBoth with the player's frame time standing in for G and M), S0Schedule.RestWindow, a picture per
    //                      state (readback + PNG); the field segments by WeatherGpuTimer (Atmospheres/Field/<pass> at marker ids 101 + k)
    //   menu.calibrate,    a 2 ms-class blit dummy: calibration rounds (1 s + 2 s each) and A-B-A-B of 10 s windows
    //   V5.dummy_spread
    //   V5.resolution      Screen.SetResolution from the 1920x1080 base to the 2560x1440 context and back (the player's window; D-S0-BASE),
    //                      one segment window between (the player's camera renders into its fixed 1280x720 target: times, not cost)
    //   pose.<id>          the S0 pose, settle, one window of 1 000 frames, a picture
    //   host.off_check     off, five frames
    //   menu.m2_kernels    S0 P10: the M2 unit kernels (G0UnitCost from the bundle, P10UnitsScene.Measure), rows p08dry.m2.*
    // Game-only parts the player cannot run (the scene switches, the held pod's placement, the game's load and quit) and the game-only cells
    // of P09 / P11 carry their sources' seconds (S0Cells, S0Budget: K-G0 full of 2026-12-04). The total: S0Budget.WholeStartSeconds of the
    // scenario (measured + game-only + planned) <= 20 min, and the scenario <= 17 min.
    // Rows: p08dry.cell.<id>.s (measured or carried), .source; p08dry.k1_scenario_min, p08dry.k1_whole_start_min (bars 17, 20).
    // -mode scene -scene p08-dry -atmoBundle <atmospheres.shaders> -tablesDir <folder>. KSP is not involved.
    [WeatherScene("p08-dry")]
    public sealed class P08DryScene : WeatherSceneBase
    {
        private const int MarkerBase = 101;
        private FieldHostRenderer renderer;
        private FieldHostFrame core;
        private PlaceFrame place;
        private double topM;
        private double ut = 100.0;
        private CommandBuffer dummy;
        private RenderTexture dummyA, dummyB;
        private bool dummyOn;
        private readonly List<double> frameTimes = new List<double>();
        private readonly List<double> frameMs = new List<double>();
        private readonly List<float[]> segments = new List<float[]>();
        private bool recording;

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            if (string.IsNullOrEmpty(bundle) || !File.Exists(bundle))
            {
                Sink.Flag("p08dry.bundle_given", false);
                yield break;
            }
            AtmosphereShaders.Reset(bundle);
            string error;
            renderer = FieldHostRenderer.Create(out error);
            Sink.Flag("p08dry.renderer_created", renderer != null);
            if (renderer == null)
            {
                Debug.Log("WEATHERPLAYER p08dry: " + error);
                yield break;
            }
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.2f, 0.3f, 0.45f, 1f);
            Cam.cullingMask = 0;
            Sink.Flag("p08dry.timers_available", WeatherGpuTimer.Start());
            FieldHostRenderer.SegmentMark = (cb, k) => WeatherGpuTimer.Mark(cb, MarkerBase + k);

            double sv = ScaleSheet.VerticalScale(ScaleSheet.ProductVariant);
            List<S0Cell> cells = S0Cells.K1();
            double scenario = 0.0;
            foreach (S0Cell cell in cells)
            {
                double t0 = Time.realtimeSinceStartup;
                string source = "measured in the player";
                double carried = 0.0;
                switch (cell.Kind)
                {
                    case S0CellKind.DummyCalibrate:
                        yield return Calibrate();
                        break;
                    case S0CellKind.Scene:
                        source = "game only: " + cell.PlanSource;
                        carried = cell.PlannedSeconds;
                        break;
                    case S0CellKind.HostBuild:
                        yield return Build();
                        carried = S0Cells.PlaceSeconds;
                        source = "measured + the game's placement " + S0Cells.PlaceSeconds.ToString("0", CultureInfo.InvariantCulture) + " s (K-G0)";
                        break;
                    case S0CellKind.OnOff:
                        yield return OnOff(cell, sv);
                        carried = S0Cells.PlaceSeconds;
                        source = "measured + the game's placement";
                        break;
                    case S0CellKind.DummySpread:
                        yield return DummySpread(cell, sv);
                        carried = S0Cells.PlaceSeconds;
                        source = "measured + the game's placement";
                        break;
                    case S0CellKind.ResolutionSwitch:
                        yield return Resolution(cell, sv);
                        carried = S0Cells.PlaceSeconds;
                        source = "measured + the game's placement";
                        break;
                    case S0CellKind.PoseSegments:
                        yield return PoseCell(cell, sv);
                        carried = S0Cells.PlaceSeconds;
                        source = "measured + the game's placement";
                        break;
                    case S0CellKind.HostOffCheck:
                        yield return Drive(null, false, 5);
                        break;
                    case S0CellKind.TerrainRaster:
                    case S0CellKind.TerrainFingerprint:
                        source = "game only (the PQS; S0 P11): " + cell.PlanSource;
                        carried = cell.PlannedSeconds;
                        break;
                    case S0CellKind.UnitKernels:
                        yield return Units();
                        break;
                    default:
                        // S0CellKind.Planned (none left in K1 since P10) and the game-only cells of P09 (V5.t3 capture, V5.t1b replay on the flight camera; their player
                        // counterparts are p09-capture / p09-replay): their planned seconds are carried
                        source = (cell.Kind == S0CellKind.Planned ? "planned (" + cell.Owner + " not built): " : "game only (" + cell.Owner + "), planned seconds: ")
                                 + cell.PlanSource;
                        carried = cell.PlannedSeconds;
                        break;
                }
                double measured = Time.realtimeSinceStartup - t0;
                double seconds = measured + carried;
                scenario += seconds;
                Sink.Info("p08dry.cell." + cell.Id + ".s", seconds);
                Sink.Info("p08dry.cell." + cell.Id + ".measured_s", measured);
                Debug.Log("WEATHERPLAYER p08dry: cell " + cell.Id + " " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s (" + source + "; planned "
                          + cell.PlannedSeconds.ToString("0", CultureInfo.InvariantCulture) + " s)");
            }
            scenario += S0Clock.TailReserveSeconds;
            Sink.AtMost("p08dry.k1_scenario_min", scenario / 60.0, S0Clock.ScenarioHardEndSeconds / 60.0);
            double whole = S0Budget.WholeStartSeconds(scenario - S0Clock.TailReserveSeconds);
            Sink.Info("p08dry.k1_pre_menu_s", S0Budget.PreMenuSeconds);
            Sink.AtMost("p08dry.k1_whole_start_min", whole / 60.0, S0Budget.WholeStartLimitS / 60.0);
            Debug.Log("WEATHERPLAYER p08dry: K1 scenario " + S0Budget.Text(scenario) + ", whole start " + S0Budget.Text(whole) + " (before the menu "
                      + S0Budget.PreMenuSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s, K-G0 full 12-04)");
            FieldHostRenderer.SegmentMark = null;
            renderer.Dispose();
            ReleaseDummy();
            AtmosphereShaders.Reset();
        }

        // host.build: the field as the game host builds it (the home profile of P01 for the game's thermal table, as p07-host), bind, the lay.
        private IEnumerator Build()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, ScaleSheet.ProductVariant);
            var surface = new SurfaceTemperatureProfile(S0FieldQueryCostScene.HomeSurfaceK);
            StubI1 stub = StubI1.Paint(sheet, surface.ColumnAt(StubPlace.LatitudeDeg));
            string tables = WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables");
            string note;
            float[] ceiling;
            // S0 P11: the home body's raster hash from the game's terrain cache (-terrainDir, e.g. the runner's terrain store), as the game
            // host builds its definition hash (D10, D-TABLES-1); 0 with a note when no home raster is there
            string terrainNote;
            ulong rasterHash = TerrainRasterCache.HomeRasterHash(WeatherPass.Argument("-terrainDir"), out terrainNote);
            Debug.Log("WEATHERPLAYER p08dry: terrain " + terrainNote);
            Sink.Info("p08dry.terrain_raster_read", rasterHash != 0UL ? 1.0 : 0.0);
            DensityFieldSlice field = FieldTables.BuildProduct(stub, WeatherDefinitionPart.Compute(sheet, surface, rasterHash), tables, out ceiling, out note);
            Sink.Info("p08dry.field_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER p08dry: tables " + note + "; " + S0Admission.Admit(S0Purpose.Record, stub.Source).Label);
            Sink.Flag("p08dry.stub_verdict_refused", !S0Admission.Admit(S0Purpose.M2, stub.Source).Runs);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            renderer.Bind(field, place, noise, ceiling);
            core = new FieldHostFrame(place, FieldHostFrame.RegionOf(field, place, stub.HEffM), FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier), CoverUnion.DecorrelationLengthM(sheet));
            topM = core.Region.TopM;
            MarchCamera pose = S0Views.Camera(S0Views.V5StubNadir, topM, ScaleSheet.VerticalScale(ScaleSheet.ProductVariant));
            int frames = 0;
            while (frames < 600)
            {
                string[] passes = Step(pose, true);
                frames++;
                yield return Frames(1);
                if (FieldHostPlan.TouchesScreen(passes)) break;
            }
            Sink.Info("p08dry.first_draw_frames", frames);
        }

        // One frame of the host at a pose; on false records nothing (the camera untouched).
        private string[] Step(MarchCamera pose, bool on)
        {
            if (dummyOn && dummy != null) Graphics.ExecuteCommandBuffer(dummy);
            if (!on || pose == null || core == null)
            {
                if (core != null) core.Reset();
                return renderer.Frame(Cam, null, false, true);
            }
            ut += Time.unscaledDeltaTime;
            HostFrame f = core.Step(World(pose, ut));
            renderer.SetTime(ut);
            return renderer.Frame(Cam, f, true, true);
        }

        // That many frames at a pose; the frame times and the segments go to the window lists while recording.
        private IEnumerator Drive(MarchCamera pose, bool on, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                Step(pose, on);
                yield return Frames(1);
                Sample();
            }
        }

        private IEnumerator DriveSeconds(MarchCamera pose, bool on, double seconds)
        {
            double end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end)
            {
                Step(pose, on);
                yield return Frames(1);
                Sample();
            }
        }

        private void Sample()
        {
            if (!recording) return;
            frameTimes.Add(Time.realtimeSinceStartup);
            frameMs.Add(Time.unscaledDeltaTime * 1000.0);
            var seg = new float[8];
            float total;
            int frame;
            if (WeatherGpuTimer.Read(seg, out total, out frame)) segments.Add(seg);
        }

        private void Begin()
        {
            frameTimes.Clear();
            frameMs.Clear();
            segments.Clear();
            recording = true;
        }

        // The window's frame-time summary (batch means of 10 batches, G0Stats).
        private BatchSummary End(double t0, double seconds)
        {
            recording = false;
            return G0Stats.Summarise(G0Stats.BatchMeans(frameTimes, frameMs, t0, Math.Max(1e-6, seconds)));
        }

        private IEnumerator OnOff(S0Cell cell, double sv)
        {
            MarchCamera pose = S0Views.Camera(cell.ViewId, topM, sv);
            yield return DriveSeconds(pose, true, S0Cells.ViewSettleSeconds);
            double first = S0Cells.FirstWindowSeconds, rest = first;
            string p = "p08dry." + cell.Id + ".";
            for (int i = 0; i < S0Schedule.Abab.Length; i++)
            {
                bool on = S0Schedule.Abab[i] == S0CloudState.On;
                // after off the game host re-binds; the player keeps its renderer bound: the switch is a frame without passes
                if (on)
                {
                    int waited = 0;
                    while (waited < 600 && !FieldHostPlan.TouchesScreen(Step(pose, true)))
                    {
                        waited++;
                        yield return Frames(1);
                    }
                }
                yield return DriveSeconds(pose, on, S0Cells.SwitchSettleSeconds);
                double w = i == 0 ? first : rest;
                double t0 = Time.realtimeSinceStartup;
                Begin();
                yield return DriveSeconds(pose, on, w);
                BatchSummary s = End(t0, w);
                Sink.Info(p + "w" + i + "." + S0Schedule.Letter(i) + ".frame_ms", s.Mean);
                if (on) Segments(p + "w" + i + ".");
                if (i < 2) yield return Picture(cell.Id + (on ? "-on" : "-off"));
                if (i == 0)
                {
                    double chosen = G0Stats.WindowForBoth(s.HalfWidth, G0Stats.GpuHalfWidthLimitMs, s.HalfWidth, G0Stats.MainHalfWidthLimitMs, first, S0Cells.WindowLengths);
                    rest = S0Schedule.RestWindow(chosen, first, 600.0);
                    Sink.Info(p + "first_window_hw_ms", s.HalfWidth);
                    Sink.Info(p + "window_s", rest);
                }
            }
        }

        private void Segments(string p)
        {
            for (int k = 1; k < FieldHostRenderer.SegmentNames.Length; k++)
            {
                double sum = 0.0;
                int n = 0;
                foreach (float[] seg in segments)
                {
                    if (seg[k] >= 0f)
                    {
                        sum += seg[k];
                        n++;
                    }
                }
                Sink.Info(p + "seg." + FieldHostRenderer.SegmentNames[k].Substring("Atmospheres/Field/".Length).ToLowerInvariant() + "_ms", n > 0 ? sum / n : double.NaN);
            }
        }

        private IEnumerator Picture(string name)
        {
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(Target, 0, TextureFormat.RGBA32);
            req.WaitForCompletion();
            if (!req.hasError)
            {
                NativeArray<byte> data = req.GetData<byte>();
                var tex = new Texture2D(Target.width, Target.height, TextureFormat.RGBA32, false);
                tex.LoadRawTextureData(data);
                tex.Apply();
                Directory.CreateDirectory(Output);
                File.WriteAllBytes(Path.Combine(Output, "p08dry-" + name + ".png"), tex.EncodeToPNG());
                UnityEngine.Object.Destroy(tex);
            }
            yield return Frames(1);
        }

        // menu.m2_kernels (S0 P10): the game's unit-kernel host from the same bundle, every pixel count at the game cell's frames and cap
        // (G0UnitTable), the rows of p10-units under p08dry.m2.; its seconds replace the cell's planned 150 s in the dry run.
        private IEnumerator Units()
        {
            string error;
            G0UnitCost units = G0UnitCost.Create(out error);
            Sink.Flag("p08dry.m2.compute_loaded", units != null);
            if (units == null)
            {
                Debug.Log("WEATHERPLAYER p08dry: m2 " + error);
                yield break;
            }
            Sink.Info("p08dry.m2.setup_s", units.SetupSeconds);
            int frame = 0;
            foreach (G0UnitResolution res in G0UnitTable.Resolutions)
            {
                var run = new P10UnitsScene.UnitRun();
                yield return P10UnitsScene.Measure(units, res, frame, G0UnitTable.FramesPerResolution, G0UnitTable.CapSeconds(res), false, -1, run);
                frame = run.NextFrame;
                P10UnitsScene.Report(Sink, "p08dry.m2.", res, run, units.Active, null);
            }
            units.Dispose();
        }

        private IEnumerator Calibrate()
        {
            BuildDummy(8);
            for (int round = 0; round < 3; round++)
            {
                dummyOn = true;
                yield return Drive(null, false, 1);
                yield return DriveSeconds(null, false, 3.0);
                dummyOn = false;
            }
        }

        private IEnumerator DummySpread(S0Cell cell, double sv)
        {
            MarchCamera pose = S0Views.Camera(cell.ViewId, topM, sv);
            yield return DriveSeconds(pose, false, S0Cells.ViewSettleSeconds);
            double sumOn = 0.0, sumOff = 0.0;
            for (int i = 0; i < 4; i++)
            {
                dummyOn = i % 2 == 1;
                yield return DriveSeconds(pose, false, S0Cells.SwitchSettleSeconds);
                double t0 = Time.realtimeSinceStartup;
                Begin();
                yield return DriveSeconds(pose, false, S0Cells.FirstWindowSeconds);
                BatchSummary s = End(t0, S0Cells.FirstWindowSeconds);
                if (dummyOn) sumOn += s.Mean;
                else sumOff += s.Mean;
            }
            dummyOn = false;
            Sink.Info("p08dry." + cell.Id + ".dummy_frame_on_minus_off_ms", (sumOn - sumOff) / 2.0);
        }

        private IEnumerator Resolution(S0Cell cell, double sv)
        {
            MarchCamera pose = S0Views.Camera(cell.ViewId, topM, sv);
            int w0 = Screen.width, h0 = Screen.height;
            double t0 = Time.realtimeSinceStartup;
            int cw = S0Cells.ContextWidth, ch = S0Cells.ContextHeight;
            Screen.SetResolution(cw, ch, false);
            int waited = 0;
            while (waited < 600 && !(Screen.width == cw && Screen.height == ch))
            {
                Step(pose, true);
                waited++;
                yield return Frames(1);
            }
            Sink.Info("p08dry." + cell.Id + ".switch_s", Time.realtimeSinceStartup - t0);
            yield return DriveSeconds(pose, true, 3.0);
            Begin();
            yield return Drive(pose, true, S0Cells.SegmentFrames);
            recording = false;
            Segments("p08dry." + cell.Id + ".");
            Screen.SetResolution(w0, h0, false);
            waited = 0;
            while (waited < 600 && !(Screen.width == w0 && Screen.height == h0))
            {
                Step(pose, true);
                waited++;
                yield return Frames(1);
            }
            yield return DriveSeconds(pose, true, 3.0);
            Sink.Flag("p08dry." + cell.Id + ".back", Screen.width == w0 && Screen.height == h0);
        }

        private IEnumerator PoseCell(S0Cell cell, double sv)
        {
            MarchCamera pose = S0Views.Camera(cell.ViewId, topM, sv);
            yield return DriveSeconds(pose, true, S0Cells.ViewSettleSeconds);
            Begin();
            yield return Drive(pose, true, S0Cells.SegmentFrames);
            recording = false;
            Segments("p08dry." + cell.Id + ".");
            yield return Picture(cell.Id);
        }

        // The dummy: ping-pong blits of a float target of the camera's size (G0Sampler.BuildDummy's form).
        private void BuildDummy(int blits)
        {
            ReleaseDummy();
            dummyA = new RenderTexture(Target.width, Target.height, 0, RenderTextureFormat.ARGBFloat);
            dummyB = new RenderTexture(Target.width, Target.height, 0, RenderTextureFormat.ARGBFloat);
            dummy = new CommandBuffer { name = "p08dry dummy" };
            for (int i = 0; i < blits; i++) dummy.Blit(i % 2 == 0 ? dummyA : dummyB, i % 2 == 0 ? dummyB : dummyA);
        }

        private void ReleaseDummy()
        {
            if (dummy != null) dummy.Release();
            if (dummyA != null) dummyA.Release();
            if (dummyB != null) dummyB.Release();
            dummy = null;
            dummyA = dummyB = null;
        }

        // The game's world for a body-frame pose in Unity's left-handed numbers (P07HostScene.World).
        private HostPose World(MarchCamera cam, double t)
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
                FovYDeg = Cam.fieldOfView,
                Width = Cam.pixelWidth,
                Height = Cam.pixelHeight,
                DisplayHeight = Cam.pixelHeight,
                RenderUt = t,
            };
        }
    }
}
