using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P08 (S0 probe, series, views, segments): the views as data, the A-B-A-B schedule, the start's hard end and sizing, the stub label
    // and RequireGenerator rule, the captures' cap and the segment reading. Each test names what it decides.
    [TestClass]
    public class P08ProbeTests
    {
        private const double ShellTopM = 344.7;
        private static readonly double Sv = ScaleSheet.VerticalScale(ScaleSheet.ProductVariant);

        // --- views as data ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void K1sV5IsTheNadirPoseOverTheStubPlaceAt100Km()
        {
            S0View v = S0Views.Resolve(S0Views.V5StubNadir, ShellTopM, Sv);
            Assert.AreEqual(StubPlace.LatitudeDeg, v.CameraLatitudeDeg, 1e-9, "camera over P03's place (lat)");
            Assert.AreEqual(StubPlace.LongitudeDeg, v.CameraLongitudeDeg, 1e-9, "camera over P03's place (lon)");
            Assert.AreEqual(S0MarchPoses.OrbitAltitudeM, v.CameraAltitudeM, 1e-6, "100 km");
            Assert.AreEqual(-90.0, v.LookPitchDeg, 1e-6, "straight down");
            Assert.AreEqual(0.0, v.LookHeadingDeg % 360.0, 1e-6, "north up (S0MarchPoses' up hint)");
            Assert.AreEqual(S0MarchPoses.OrbitAltitudeM - S0Views.CameraDistanceM, v.AltitudeM, 1e-3, "the pod 300 m below the camera");
            // KSP's flight camera stops at maxPitch 1.55 rad: the nadir is applied there and said so
            Assert.IsTrue(v.PitchClamped);
            Assert.AreEqual(1.55f, v.CamPitchRad, 1e-6f);
            Assert.AreEqual(S0Purpose.Record, v.Purpose, "the stub never serves a verdict");
        }

        [TestMethod]
        public void EveryViewReproducesItsFieldPoseExactly()
        {
            foreach (S0View v in S0Views.All(ShellTopM, Sv))
            {
                MarchCamera pose = v.Id == S0Views.V5StubNadir ? S0MarchPoses.Pose("orbit_nadir", ShellTopM)
                    : v.Id == "limb" ? S0MarchPoses.Pose("limb", ShellTopM) : FieldSlicePoses.Pose(v.Id, ShellTopM, Sv);
                Double3 cam = new PlaceFrame(v.CameraLatitudeDeg, v.CameraLongitudeDeg, StubPlace.HomeRadiusM).Point(v.CameraLatitudeDeg, v.CameraLongitudeDeg, v.CameraAltitudeM);
                Assert.AreEqual(0.0, (cam - pose.Position).Length, 1e-3, v.Id + ": camera point within 1 mm");
                Double3 look = S0Views.LookDirection(v);
                if (v.Id != S0Views.V5StubNadir)
                    Assert.AreEqual(1.0, Double3.Dot(look, pose.Forward.Normalized), 1e-12, v.Id + ": look direction");
                Double3 pod = new PlaceFrame(v.LatitudeDeg, v.LongitudeDeg, StubPlace.HomeRadiusM).Point(v.LatitudeDeg, v.LongitudeDeg, v.AltitudeM);
                Assert.AreEqual(0.0, (pod - (pose.Position + pose.Forward.Normalized * S0Views.CameraDistanceM)).Length, 1e-3, v.Id + ": the pod on the centre ray");
            }
        }

        [TestMethod]
        public void OnlyTheNadirIsClampedByTheFlightCamera()
        {
            foreach (S0View v in S0Views.All(ShellTopM, Sv))
                Assert.AreEqual(v.Id == S0Views.V5StubNadir, v.PitchClamped, v.Id + " pitch " + v.LookPitchDeg);
        }

        [TestMethod]
        public void EveryStubViewCarriesTheStubLabel()
        {
            var ids = new HashSet<string>();
            foreach (S0View v in S0Views.All(ShellTopM, Sv))
            {
                Assert.IsTrue(ids.Add(v.Id), "unique id " + v.Id);
                Assert.IsTrue(v.OverStub, v.Id);
                Assert.AreEqual(StubPlace.ViewDataLine, v.Label, v.Id);
                StringAssert.Contains(v.DataLine, "stub I1 (P03 painted, scaffolding only", v.Id);
                Assert.AreEqual(S0Purpose.Record, v.Purpose, v.Id);
            }
            Assert.ThrowsException<ArgumentException>(() => S0Views.Resolve("V1", ShellTopM, Sv));
        }

        // --- the host's state after a switch (P08-CHECK B1) -------------------------------------------------------------------------------

        [TestMethod]
        public void SwitchingTheHostOffClearsTheLastPassList()
        {
            Action<string> say = AtmospheresLog.SayLine;
            bool was = S0FieldHost.Enabled;
            System.Reflection.PropertyInfo passes = typeof(S0FieldHost).GetProperty("LastPasses",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            try
            {
                AtmospheresLog.SayLine = line => { };
                var host = new S0FieldHost();
                host.Init();
                string[] drawn = FieldHostPlan.Passes(true, true, true, true, true);
                Assert.IsTrue(FieldHostPlan.TouchesScreen(drawn), "a drawn frame's list touches the screen");
                passes.SetValue(null, drawn, null);
                S0FieldHost.Enabled = false;
                host.Tick(0.02f);
                Assert.AreEqual(0, S0FieldHost.LastPasses.Length, "off: no pass list of the last drawn frame stays");
                Assert.IsFalse(S0FieldHost.Running);
                Assert.IsFalse(S0FieldHost.BufferAttached);
            }
            finally
            {
                S0FieldHost.Enabled = was;
                passes.SetValue(null, new string[0], null);
                AtmospheresLog.SayLine = say;
            }
        }

        [TestMethod]
        public void TheHostDrawsOnlyWithAFrameDrawnAfterTheSwitch()
        {
            Assert.IsFalse(S0HostState.DrawsSince(true, true, 41, 41), "a pass list from before the switch does not count");
            Assert.IsTrue(S0HostState.DrawsSince(true, true, 42, 41), "a frame drawn after the switch");
            Assert.IsFalse(S0HostState.DrawsSince(false, true, 42, 41), "not running");
            Assert.IsFalse(S0HostState.DrawsSince(true, false, 42, 41), "the last frame drew nothing");
        }

        // --- the base (DECISIONS D-S0-BASE) -----------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheBaseIsNative1080WithoutUpscalerAndTheProductsSv35()
        {
            Assert.AreEqual(S0Cells.BaseSv, ScaleSheet.VerticalScale(ScaleSheet.ProductVariant), 1e-12, "the product runs the base s_v 3.5 (W-v)");
            Assert.AreEqual(3.5, S0Cells.BaseSv);
            Assert.AreEqual(1920, S0Cells.CostWidth);
            Assert.AreEqual(1080, S0Cells.CostHeight);
            Assert.AreEqual(2560, S0Cells.ContextWidth, "the whole-game context of the live switch");
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir, "repository root");
            var series = (Dictionary<string, object>)ReDefinition.Tests.Atmospheres.B09.MiniJson.Parse(File.ReadAllText(Path.Combine(dir, "tests", "series", "K-S0.json")));
            Assert.AreEqual(true, series["nativeCost"]);
            var pins = new Dictionary<string, Dictionary<string, object>>();
            foreach (object o in (List<object>)series["settings"])
            {
                var e = (Dictionary<string, object>)o;
                pins[(string)e["file"]] = (Dictionary<string, object>)e["set"];
            }
            Assert.AreEqual(false, pins["GameData/ReDefinition/Main/PluginData/settings.cfg"]["enabled"], "the main mod's upscaler off");
            Assert.AreEqual((double)S0Cells.CostWidth, (double)pins["settings.cfg"]["SCREEN_RESOLUTION_WIDTH"]);
            Assert.AreEqual((double)S0Cells.CostHeight, (double)pins["settings.cfg"]["SCREEN_RESOLUTION_HEIGHT"]);
            var start = (Dictionary<string, object>)((List<object>)series["starts"])[0];
            var args = ((List<object>)start["probeArgs"]).ConvertAll(a => (string)a);
            Assert.AreEqual("1920", args[args.IndexOf("-screen-width") + 1]);
            Assert.AreEqual("1080", args[args.IndexOf("-screen-height") + 1]);
        }

        // --- the A-B-A-B schedule --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheScheduleIsOnOffOnOffWithAOnAndBOff()
        {
            CollectionAssert.AreEqual(new[] { S0CloudState.On, S0CloudState.Off, S0CloudState.On, S0CloudState.Off }, S0Schedule.Abab);
            Assert.AreEqual("ABAB", S0Schedule.Letter(0) + S0Schedule.Letter(1) + S0Schedule.Letter(2) + S0Schedule.Letter(3));
        }

        [TestMethod]
        public void TheRestWindowIsHalvedToFitTheClockButNeverBelowTheFirst()
        {
            Assert.AreEqual(40.0, S0Schedule.RestWindow(40.0, 10.0, 1000.0), "time enough: the half-width's length");
            Assert.AreEqual(20.0, S0Schedule.RestWindow(40.0, 10.0, 3 * 21.5), "three 20 s windows with settles fit, 40 s do not");
            Assert.AreEqual(10.0, S0Schedule.RestWindow(40.0, 10.0, 5.0), "never below the first window");
            Assert.AreEqual(10.0, S0Schedule.RestWindow(10.0, 10.0, 1000.0));
        }

        // --- the hard end and the sizing -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheClockAdmitsACellOnlyBeforeTheHardEndWithTheTailFree()
        {
            var c = new S0Clock();
            Assert.IsFalse(c.CanStart(100.0, 1.0), "nothing before the main menu");
            c.MenuArrived(81.0);
            Assert.AreEqual(0.0, c.Scenario(81.0), 1e-12);
            Assert.IsTrue(c.CanStart(81.0, 60.0));
            double atEnd = 81.0 + S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds - 10.0;
            Assert.IsTrue(c.CanStart(atEnd, 10.0), "a cell that ends exactly at the tail");
            Assert.IsFalse(c.CanStart(atEnd, 10.5), "a cell that would eat into the tail");
            Assert.IsFalse(c.PastHardEnd(81.0 + 17 * 60.0));
            Assert.IsTrue(c.PastHardEnd(81.0 + 17 * 60.0 + 0.1), "17 min of scenario");
            Assert.AreEqual(17 * 60.0, S0Clock.ScenarioHardEndSeconds);
            Assert.IsTrue(S0Clock.MaxElapsedSeconds + S0Budget.LaunchToLogS + S0Budget.LogToFirstTickS + S0Budget.VerdictToEndS <= 20 * 60.0,
                "the probe's backstop ends the whole start within 20 min");
        }

        [TestMethod]
        public void TheK1ListFitsTheStartAtItsPlannedSizing()
        {
            List<S0Cell> cells = S0Cells.K1();
            double scenario = S0Cells.PlannedTotal(cells);
            Assert.IsTrue(scenario <= S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds, "scenario " + scenario + " s");
            Assert.IsTrue(S0Budget.WholeStartSeconds(scenario) <= S0Budget.WholeStartLimitS, "whole start " + S0Budget.Text(S0Budget.WholeStartSeconds(scenario)));
            Assert.AreEqual(128.3, S0Budget.PreMenuSeconds, 1e-9, "K-G0 full 12-04: 16.6 + 30.7 + 81.0 s");
        }

        [TestMethod]
        public void TheK1ListCarriesSection5sCellsAndOnlyRecords()
        {
            List<S0Cell> cells = S0Cells.K1();
            var kinds = new HashSet<S0CellKind>();
            var ids = new HashSet<string>();
            foreach (S0Cell c in cells)
            {
                Assert.IsTrue(ids.Add(c.Id), "unique " + c.Id);
                kinds.Add(c.Kind);
                Assert.AreEqual(S0Purpose.Record, c.Purpose, c.Id + ": K1 runs on the stub, records only");
                Assert.IsTrue(c.PlannedSeconds > 0.0 && !string.IsNullOrEmpty(c.PlanSource), c.Id);
                if (c.ViewId != null) S0Views.Resolve(c.ViewId, ShellTopM, Sv);
                // S0 P10: every K1 cell is built now (the M2 cell was the last planned one)
                Assert.IsTrue(c.Built, c.Id + " is built");
                CollectionAssert.Contains(new[] { "P08", "P09", "P10", "P11" }, c.Owner, c.Id);
            }
            foreach (S0CellKind k in new[] { S0CellKind.DummyCalibrate, S0CellKind.Scene, S0CellKind.HostBuild, S0CellKind.OnOff, S0CellKind.DummySpread,
                         S0CellKind.ResolutionSwitch, S0CellKind.PoseSegments, S0CellKind.HostOffCheck, S0CellKind.UnitKernels })
                Assert.IsTrue(kinds.Contains(k), "K1 has a " + k + " cell");
            foreach (string id in S0Views.PoseIds)
                if (id != S0Views.V5StubNadir) Assert.IsTrue(ids.Contains("pose." + id), "a segment cell at " + id);
            // the scene switches come before every cell in flight; the host's build before every cell that needs it
            Assert.IsTrue(ids.Contains("menu.m2_kernels") && ids.Contains("menu.raster") && ids.Contains("V5.t3") && ids.Contains("V5.t1b"));
            int flight = cells.FindIndex(c => c.Id == "scene.flight"), build = cells.FindIndex(c => c.Kind == S0CellKind.HostBuild);
            Assert.IsTrue(flight < build && build < cells.FindIndex(c => c.Kind == S0CellKind.OnOff));
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind, "the host off last");
        }

        // K20 FIXED-OVERCAST (D-INTEGRATION-1 (1)): the fair pass of every S0 pose, then field.overcast, then the same poses again with the
        // suffix (separate rows), the same per-pose sizing, the host off last; the planned bound fits the scenario's hard end.
        [TestMethod]
        public void K20RunsEveryPoseTwiceTheSecondPassAfterTheOvercastForce()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20");
            var ids = new HashSet<string>();
            foreach (S0Cell c in cells) Assert.IsTrue(ids.Add(c.Id), "unique " + c.Id);
            int wait = cells.FindIndex(c => c.Kind == S0CellKind.FieldI1Wait);
            int force = cells.FindIndex(c => c.Kind == S0CellKind.OvercastForce);
            Assert.AreEqual("field.overcast", cells[force].Id);
            Assert.AreEqual(S0Views.V5StubNadir, cells[force].ViewId);
            foreach (string id in S0Views.PoseIds)
            {
                int fair = cells.FindIndex(c => c.Id == "pose." + id);
                int over = cells.FindIndex(c => c.Id == "pose." + id + S0Cells.OvercastSuffix);
                Assert.IsTrue(wait < fair && fair < force && force < over, id + ": fair pass, force, overcast pass");
                Assert.AreEqual(S0CellKind.PoseSegments, cells[over].Kind);
                Assert.AreEqual(id, cells[over].ViewId, "the same pose");
                Assert.AreEqual(cells[fair].PlannedSeconds, cells[over].PlannedSeconds, 1e-12, "the same settle and window");
            }
            Assert.AreEqual(1, cells.FindAll(c => c.Kind == S0CellKind.OvercastForce).Count);
            Assert.AreEqual(2 * S0Views.PoseIds.Length, cells.FindAll(c => c.Kind == S0CellKind.PoseSegments).Count);
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind, "the host off last");
            Assert.IsTrue(S0Cells.PlannedTotal(cells) <= S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds,
                "planned " + S0Cells.PlannedTotal(cells) + " s within the hard end");
        }

        // The overcast force: NsSc, cover 1, active from UT 0 open-ended, centred on the field's place, its weight-1 core past the map's
        // farthest corner (the whole map forced at weight 1).
        [TestMethod]
        public void TheOvercastForceCoversTheWholeFieldMapAtWeightOne()
        {
            var map = ReDefinition.Atmospheres.DensityField.Stub.FieldWeatherMap.Build(64, 16000f);
            ReDefinition.Atmospheres.Regime.I11Force f = S0FieldHost.OvercastDeck(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, map);
            Assert.AreEqual(ReDefinition.Atmospheres.Regime.I11RegimeKind.NsSc, f.Kind);
            Assert.AreEqual(1.0, f.Cover);
            Assert.IsTrue(f.Active(0.0) && f.Active(1e9), "active from UT 0, open-ended");
            double corner = 0.0;
            foreach (double x in new[] { (double)map.OriginXM, map.OriginXM + (double)map.Nx * map.TexelM })
                foreach (double y in new[] { (double)map.OriginYM, map.OriginYM + (double)map.Ny * map.TexelM })
                    corner = Math.Max(corner, Math.Sqrt(x * x + y * y));
            Assert.IsTrue(corner > 400000.0, "the test map spans the game's 1 024 km");
            double r = corner / StubPlace.HomeRadiusM;
            double lat = StubPlace.LatitudeDeg * Math.PI / 180.0 + r;
            Assert.AreEqual(1.0, f.Weight(lat, StubPlace.LongitudeDeg * Math.PI / 180.0, StubPlace.HomeRadiusM), 1e-12, "weight 1 at the corner's distance");
            Assert.AreEqual(corner + S0FieldHost.OvercastMarginM, ReDefinition.Atmospheres.Regime.I11Force.EdgeShare * f.RadiusM, 1e-6);
        }

        // --- the stub label and RequireGenerator --------------------------------------------------------------------------------------------

        [TestMethod]
        public void ARecordRunsOnTheStubWithTheStubLabel()
        {
            S0Admit a = S0Admission.Admit(S0Purpose.Record, WeatherStateSource.PaintedStub);
            Assert.IsTrue(a.Runs);
            Assert.AreEqual(StubPlace.ViewDataLine, a.Label);
            Assert.IsNull(a.Refusal);
        }

        [TestMethod]
        public void EveryVerdictPathIsRefusedOnTheStubAndOnAnUnknownSource()
        {
            foreach (S0Purpose p in new[] { S0Purpose.Acceptance, S0Purpose.T0, S0Purpose.T1, S0Purpose.M2 })
            {
                S0Admit stub = S0Admission.Admit(p, WeatherStateSource.PaintedStub);
                Assert.IsFalse(stub.Runs, p + " on the stub");
                StringAssert.Contains(stub.Refusal, "PaintedStub", p.ToString());
                StringAssert.Contains(stub.Refusal, S0Admission.Use(p), p.ToString());
                Assert.AreEqual(StubPlace.ViewDataLine, stub.Label, "the refused cell still carries the stub label");
                Assert.IsFalse(S0Admission.Admit(p, WeatherStateSource.Unknown).Runs, p + " fail-closed on Unknown");
                S0Admit gen = S0Admission.Admit(p, WeatherStateSource.Generator);
                Assert.IsTrue(gen.Runs, p + " on the generator's weather");
                Assert.AreEqual(S0Admission.GeneratorLabel, gen.Label);
            }
        }

        // --- captures' cap -----------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheCapRemovesTheOldestFilesFirst()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p08cap-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var t = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
                string[] names = { "a.png", "b.png", "c.json" };
                for (int i = 0; i < names.Length; i++)
                {
                    string p = Path.Combine(dir, names[i]);
                    File.WriteAllBytes(p, new byte[100]);
                    File.SetLastWriteTimeUtc(p, t.AddMinutes(i));
                }
                Assert.AreEqual(0, S0Captures.Prune(dir, 300).Count, "at the cap nothing goes");
                List<string> gone = S0Captures.Prune(dir, 150);
                Assert.AreEqual(2, gone.Count);
                Assert.IsFalse(File.Exists(Path.Combine(dir, "a.png")) || File.Exists(Path.Combine(dir, "b.png")), "the two oldest");
                Assert.IsTrue(File.Exists(Path.Combine(dir, "c.json")));
                Assert.AreEqual(10L * 1024 * 1024 * 1024, S0Captures.CapBytes, "C rule 20: 10 GB");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        // --- segments ----------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void SegmentsAreTheTimesBetweenConsecutiveSegmentMarkers()
        {
            int b = G0Sampler.SegmentBaseId;
            // a frame: frame marker, segment 0, 1, (2 missing), 3, present
            int[] ids = { G0Sampler.FrameBeginId, b + 0, b + 1, b + 3, G0Sampler.PresentId };
            float[] ms = { 0.5f, 1.0f, 1.75f, 4.0f, 9.0f };
            double span;
            double[] seg = G0Sampler.SegmentsOf(ids, ms, ids.Length, out span);
            Assert.IsTrue(double.IsNaN(seg[0]), "no marker before segment 0");
            Assert.AreEqual(0.75, seg[1], 1e-6);
            Assert.IsTrue(double.IsNaN(seg[2]), "a missing marker leaves its segment NaN");
            Assert.AreEqual(2.25, seg[3], 1e-6, "from the marker before it that the frame has");
            Assert.AreEqual(3.0, span, 1e-6, "first to last segment marker");
            Assert.IsNull(G0Sampler.SegmentsOf(new[] { 1, 2 }, new[] { 0f, 1f }, 2, out span), "a frame without segment markers");
            Assert.IsTrue(double.IsNaN(span));
        }

        [TestMethod]
        public void EveryFieldPassHasANamedSegment()
        {
            Assert.AreEqual(6, FieldHostRenderer.SegmentNames.Length);
            foreach (string n in FieldHostRenderer.SegmentNames) StringAssert.StartsWith(n, "Atmospheres/Field/");
            Assert.AreEqual("Atmospheres/Field/March", FieldHostRenderer.SegmentNames[FieldHostRenderer.SegMarch]);
            Assert.AreEqual("Atmospheres/Field/Composite", FieldHostRenderer.SegmentNames[FieldHostRenderer.SegComposite]);
            Assert.IsTrue(FieldHostRenderer.SegmentNames.Length <= G0Sampler.SegmentSlots);
        }
    }
}
