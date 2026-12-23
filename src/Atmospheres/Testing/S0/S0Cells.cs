using System;
using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Atmospheres
{
    // What a cell of an S0 start does.
    internal enum S0CellKind
    {
        // the 2 ms GPU dummy calibrated in the main menu (G0Probe.CalibrateDummy's method)
        DummyCalibrate,
        // a scene switch (Space Center through the probe save, then the flight with the held pod)
        Scene,
        // the S0 field host switched on at the view until it draws (thermal table, field from the tables cache, bind, first lay)
        HostBuild,
        // our clouds on / off live, A-B-A-B (P9-v4 2.1), with the field's segments and a picture in each state
        OnOff,
        // the 2 ms dummy's on-minus-off once per start with our clouds off (S0-PLAN 3 "the 2 ms dummy marginal once", cross-start spread)
        DummySpread,
        // the live resolution switch from the native 1920x1080 base to the 2560x1440 whole-game context and back (S0-PLAN O1: "a live switch,
        // if it works, is used only in K1"; D-S0-BASE: the context is recorded, not the cloud bar)
        ResolutionSwitch,
        // a placed pose with our clouds on: one segment window and a picture (a record over the stub; T8's measured side per S0 pose)
        PoseSegments,
        // the host off at the end: nothing of S0 left on the camera
        HostOffCheck,
        // S0 P09: the composite-point capture at the view (S0CaptureWriter, I11-S subset; T3's game side, compared in the player)
        Capture,
        // S0 P09: T1b's game side: the capture's frame replayed on the flight camera with the live host off, its segments over >= 1 000 frames
        T1bReplay,
        // S0 P11: the terrain rasters in the main menu (frame time without / with them, Stopwatch, fingerprint, cache)
        TerrainRaster,
        // S0 P11: every body's fingerprint again in the flight, bit for bit against the main menu's
        TerrainFingerprint,
        // S0 P10: the M2 unit-cost kernels in the main menu (G0UnitCost, 4 pixel counts, >= 1 000 frames each, the empty kernel subtracted)
        UnitKernels,
        // S0 P15: I12's line fit in the flight under physics warp 1x, 4x (S0Probe.Time.cs)
        TimePhysics,
        // S0 P15: I12's line fit in the tracking station under rails warp 1x, 1 000x, 100 000x, the ramp's cuts, the class change on the way
        // down and the forced UT jump at the end (S0Probe.Time.cs)
        TimeRails,
        // S0 P17 (P17-CHECK C2): the field's vertical map on / off live, A-B-A-B at a view (A the map drawn, B the flat field), with the
        // field's segments and a picture in each state (S0Probe.VerticalOnOff; FieldHostRenderer.VerticalMapOn)
        VerticalOnOff,
        // S0 P20: the host drawing, waits until the field's weather input is the generator's I1 (S0FieldHost.FieldInput, WeatherSource
        // Generator) or the wait ends; rows of the input, the generator and the reader's 10-degree bands (S0Probe.FieldI1Wait)
        FieldI1Wait,
        // K20 FIXED-OVERCAST (D-INTEGRATION-1 (1)): the host's overcast force on (WeatherHost.ForceOvercast: the generator's I11-Force, NsSc
        // over the field), waits until the field reads the forced I1 or the wait ends; rows of the force and the field's input, a picture
        // (S0Probe.OvercastForce)
        OvercastForce,
        // GF1 FOLLOW (DECISIONS D-GF-1): the pod at a test place (S0Follow.Places), the wait until the field's chart is anchored there on the
        // generator's I1, the position row (map at the vessel vs the O3 blend at its KSP lat / lon), a short segment window and a picture
        // (S0Probe.Follow.cs)
        FollowPlace,
        // GF1 FOLLOW: the pod on a real ~80 km circular orbit (FlightGlobals.SetShipOrbit), a timed leg with the chart's moves (counts,
        // move-frame ms, 1 % low, apply hitches), before / after pictures around a move, and a rails-warp row (frames with the nadir
        // outside the map's rect)
        FollowOrbit,
        // GF1 (CODE-CHECK fix 2): one cross-track re-anchor in game: the pod held at StubPlace, then moved ReanchorShare x R + 5 km north
        // with the follow held (the "before" picture in the old chart), the hold released (the re-anchor, its beta and move-frame ms), the
        // "after" picture at the same pose and their difference picture (R1)
        FollowReanchor,
        // GF2 SUN PER PLACE: a V6 terminator pose (20 or 300 km, looking toward the sun beyond the terminator): the sun elevation at the
        // camera and the map rect's 4 corners, a short segment window and a picture (S0Probe.FollowTerminator)
        FollowTerminator,
        // D-BATCH-1 (R3, GF3, budget gate): one placed pose, a segment window per probe-switch state (S0Cell.States: "off" first) and a
        // picture per state, all in one cell (S0Probe.SwitchCompare)
        SwitchCompare,
        // D-OPT-1: the time-warp pass (rails 1 000x, 10 000x, 100 000x over the home body, the field drawing; S0Probe.WarpPass)
        WarpPass,
        // GF4 THE MAP VIEW (global-feed DESIGN 4 GF4): the pod placed at 300 km, a window and a picture in flight, the map view entered (the
        // same field from the map camera: window, picture), left again (window, picture), with the hand-over's chart moves and the screen's
        // cloud opacity before / after (S0Probe.MapViewCell)
        MapView,
        // GF-PKG-3 item 4 (GF4 rest, DESIGN 2.4 TS): the tracking station loaded from the flight, the planetarium camera on the home body
        // from its lit side; a window (fps, field segments), the screen's cloud opacity and a picture (S0Probe.TrackingStationCell)
        TrackingStation,
        // GF5 IN GAME (GF-PKG-4 code check F7; global-feed DESIGN 4 GF5 Done): the pod set on an orbit of another atmospheric body
        // (SetShipOrbit), the wait for the host's rebind and its first draw there (first-visit tables included), a window, the screen's cloud
        // opacity and a picture; the pod set back over the home body and the wait for the rebind home; bound_body, body_rebinds and the
        // field's GPU resources at home, there and home again (S0Probe.BodyRebindCell)
        BodyRebind,
        // AUDIT 2026-12-21 H2 / H4 (bugs-a2): the pot's rows of the body's first load (no guard frame inside it), then KSP's own revert
        // (FlightDriver.RevertToLaunch on a post-init snapshot the probe takes) at a heavy view: the game-state reset seen by the host, the
        // cold catch-up at the initial build's B_init, its seconds, frames and guard frames (S0Probe.GameResetCell)
        GameReset,
        // LOAD PATH (D-GF-105, S0Probe.LoadPath.cs): the host switched on in the main menu (pre-warm; LoadMenu), the main menu's own load into
        // the Space Center and the pre-warm there (LoadKsc), the first flight frames against the first cloud frame (LoadFlight), the coarse
        // stand-in and the fades after a cold restart (LoadStandIn), KSP's quicksave / quickload path with the cross-fade (LoadQuickload)
        LoadMenu,
        LoadKsc,
        LoadFlight,
        LoadStandIn,
        LoadQuickload,
        // THE START AFTER THE OLD CLOUDS WENT (k20n; S0Probe.Modules.cs): the settings file and window, the storm effects, the cloud source EVE
        ModuleSettings,
        ModuleEffects,
        ModuleEve,
        // a cell another package builds; its plan estimate stands in the start's sizing (none left in K1 since P10)
        Planned,
    }

    // GF1 FOLLOW (DECISIONS D-GF-1; DESIGN.md 4 GF1 Done (1)): the test places of the k20 start's follow cells, and the overcast force's
    // places (one force over all of them, solved once: D-GF-1 F6).
    internal static class S0Follow
    {
        internal struct Place
        {
            internal string Id;
            internal double LatitudeDeg, LongitudeDeg;
        }

        // StubPlace; the equator 90 deg east of the launch pad; 70 N and 89.5 N on the pad's meridian
        internal static Place[] Places
        {
            get
            {
                return new[]
                {
                    new Place { Id = "stub", LatitudeDeg = Sites.StubPlace.LatitudeDeg, LongitudeDeg = Sites.StubPlace.LongitudeDeg },
                    new Place { Id = "eq90e", LatitudeDeg = 0.0, LongitudeDeg = Sites.StubPlace.PadLongitudeDeg + 90.0 },
                    new Place { Id = "n70", LatitudeDeg = 70.0, LongitudeDeg = Sites.StubPlace.PadLongitudeDeg },
                    new Place { Id = "n89_5", LatitudeDeg = 89.5, LongitudeDeg = Sites.StubPlace.PadLongitudeDeg },
                };
            }
        }

        // the overcast force's places (lat, lon pairs; StubPlace first: the force's centre, as k20's overcast poses had it)
        internal static double[] ForcePlaces()
        {
            Place[] p = Places;
            var a = new double[2 * p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                a[2 * i] = p[i].LatitudeDeg;
                a[2 * i + 1] = p[i].LongitudeDeg;
            }
            return a;
        }

        internal static Place ById(string id)
        {
            foreach (Place p in Places)
                if (p.Id == id) return p;
            throw new ArgumentException("unknown GF1 place " + id);
        }

        // [CLAUDE] the place cells' view: flight_20km's camera geometry (20 km, looking 28 deg down) moved to the place, heading east
        internal const double ViewAltitudeM = 20000.0, ViewPitchDeg = -28.0, ViewHeadingDeg = 90.0;
        // [CLAUDE] the place cells' segment window (frames; the 8 standard poses keep SegmentFrames) and the wait for the anchor
        internal const int PlaceFrames = 300;
        internal const double AnchorWaitSeconds = 40.0;
        // [CLAUDE] the orbit leg (D-GF-1 F7 asks ~300 s at 1x, ~650 km; that does not fit the k20 hard end with the standard cells, see
        // S0Cells.K20): altitude, inclination, the timed window at KSP's physics warp LegWarp (natural motion, Krakensbane on; ~8 km/s of
        // ground track, ~480 km, ~3-4 moves of 128 km), the before / after picture part, the rails-warp row's rate (x) and window
        internal const double OrbitAltitudeM = 80000.0, OrbitInclinationDeg = 30.0, LegSeconds = 60.0;
        // the picture part's bounded waits: the approach to 12 km before the window's edge at the leg's warp (128 km at ~8 km/s), the last
        // 8 km at 1x, the move's build and apply
        internal const double ApproachSeconds = 16.0, EdgeSeconds = 6.0, MoveWaitSeconds = 8.0;
        internal const float LegWarp = 4f, WarpRate = 50f;
        internal const double WarpSeconds = 8.0;
        // the re-anchor cell: past ReanchorShare x R by this much (beta 0.258 on Kerbin)
        internal const double ReanchorExtraM = 5000.0;
        // [CLAUDE] the re-anchor cell's camera motion during the fade (GF2-BATCH-CODE-CHECK fix 3): from S0Views.CameraDistanceM back to
        // this distance from the pod (2.7 km of translation over the 1.5 s fade, ~1.8 km/s)
        internal const double FadeMoveDistanceM = 3000.0;

        // [CLAUDE] GF2's V6 terminator poses (global-feed DESIGN 4 GF2 Done "V6 terminator at 20 and 300 km"): the sun this far below the
        // nadir's horizon (deg) so that the terminator crosses the frame looking toward the sun: at 20 km, 28 deg down, the frame's centre
        // ray meets the layer ~38 km ahead (+3.6 deg of sun on Kerbin: -0.4 there), its lower edge ~13 km (-2.8), the horizon ~155 km
        // (+10.8); at 300 km, 60 deg down, the centre ray meets the ground 18.6 deg of arc ahead (+1.6 there), the lower edge near the nadir
        // (-17), the visible horizon 48 deg of arc away (+31, lit). On another body the same angles give another split (the rows say where the sun stands).
        // GF2 fix (planet shadow, FieldSunVisible): a cloud top at h stays lit until the sun is dip(h) below its horizontal (Kerbin, 2.5 km:
        // 5.2 deg), so the CLOUD terminator lies that much further into the night: the depths add it (20 km: 3.6 + 5.2 ~ 9 deg; 300 km:
        // 18.6 + 5.2 ~ 24 deg), keeping lit and unlit cloud on either side of the frame's centre.
        internal const double TerminatorNearAltitudeM = 20000.0, TerminatorNearSunDeg = 9.0;
        internal const double TerminatorFarAltitudeM = 300000.0, TerminatorFarSunDeg = 24.0, TerminatorFarPitchDeg = 60.0;

        // The place at angular distance `distanceDeg` from the subsolar point (lat, lon deg) along the subsolar point's local east (its
        // great circle), and the heading there toward the sun (deg clockwise from north). Body frame as PlaceFrame's (z the north pole).
        internal static void TerminatorPlace(double subLatDeg, double subLonDeg, double distanceDeg, out double latDeg, out double lonDeg, out double headingDeg)
        {
            var ss = new CloudRender.PlaceFrame(subLatDeg, subLonDeg, 1.0);
            double d = distanceDeg * Math.PI / 180.0;
            CloudRender.Double3 p = ss.Up * Math.Cos(d) + ss.East * Math.Sin(d);
            CloudRender.PlaceFrame.LatLonOf(p, out latDeg, out lonDeg);
            // the tangent at p toward the subsolar point (the great circle back)
            CloudRender.Double3 toward = ss.Up * Math.Sin(d) - ss.East * Math.Cos(d);
            var here = new CloudRender.PlaceFrame(latDeg, lonDeg, 1.0);
            headingDeg = Math.Atan2(CloudRender.Double3.Dot(toward, here.East), CloudRender.Double3.Dot(toward, here.North)) * 180.0 / Math.PI;
            if (headingDeg < 0.0) headingDeg += 360.0;
        }

        // The cell list's cell-prefix filter (-s0Cells a,b,...: only the cells whose id starts with one of the prefixes, the scene, host and
        // field cells always kept; null or empty: every cell).
        internal const string CellsSwitch = "-s0Cells";

        internal static List<S0Cell> Filter(List<S0Cell> cells, string prefixes)
        {
            if (string.IsNullOrEmpty(prefixes)) return cells;
            string[] keep = prefixes.Split(',');
            var list = new List<S0Cell>();
            foreach (S0Cell c in cells)
            {
                bool always = c.Kind == S0CellKind.Scene || c.Kind == S0CellKind.HostBuild || c.Kind == S0CellKind.HostOffCheck
                              || c.Kind == S0CellKind.FieldI1Wait || c.Kind == S0CellKind.OvercastForce || c.Kind == S0CellKind.DummyCalibrate;
                bool named = false;
                foreach (string k in keep)
                    if (k.Trim().Length > 0 && c.Id.StartsWith(k.Trim(), StringComparison.Ordinal)) named = true;
                if (always || named) list.Add(c);
            }
            return list;
        }
    }

    // One cell of a start (P9-v4 WP5 "runner in ONE start ... sidecar per cell"): what it is, at which view, who builds it, what it is for,
    // and its planned seconds (the sizing before the dry run measures it).
    internal sealed class S0Cell
    {
        internal string Id;
        internal S0CellKind Kind;
        internal string ViewId;
        internal string Owner;
        internal S0Purpose Purpose;
        internal double PlannedSeconds;
        internal string PlanSource;
        // SwitchCompare: the probe-switch states measured in turn ("off", "wide", ...), and a placement of its own when ViewId is null (pod
        // latitude / longitude, altitude m, camera pitch deg down, heading deg)
        internal string[] States;
        // WarpPass: the rails rates of this pass (S0Cells.WarpRates or GateWarpRates)
        internal double[] Rates;
        // MapView after a warp pass (k20m): the longest wait for the field to read the generator again (the catch-up after the weather jump)
        internal double CatchUpWaitS;
        internal double PlaceLat = double.NaN, PlaceLon, PlaceAltM, PlacePitchDeg, PlaceHeadingDeg;
        // MapView after a warp pass: the place under the sun of that moment instead of PlaceLat / PlaceLon (a warp ends at any hour)
        internal bool PlaceInDaylight;
        // SAV-1 item 0 (S0Cells.Sav0): a compare cell at a GF1 test place (S0Follow.Places id: the place cells' 20 km view, waited for its
        // anchor as S0Probe.FollowPlace); its window's frames (0: CompareFrames); the product's lane setting kept (else the plain March
        // kernel); the march's work rows with the band split per state; the key its non-field ms are kept under (S0Cells.HostOffState)
        internal string FollowPlaceId;
        internal int WindowFrames;
        internal bool KeepLanes, WorkRows;
        internal string PoseKey;

        internal bool Built
        {
            get { return Kind != S0CellKind.Planned; }
        }
    }

    // THE K1 CELL LIST (S0-PLAN section 5, K1 "THIN PATH + UNITS": V5 over the stub on/off + picture (labelled stub); T3 on the stub; T1b;
    // T8 per S0 pose; M2 kernels x4 resolutions (menu); raster build + cache write + rows; live resolution switch check; dummy spread).
    // P08 builds the probe's cells, P09 the capture and T1b cells (V5.t3, V5.t1b; S0Probe.Capture.cs), P11 the raster cells (menu.raster:
    // "first start builds it, ~1 min in the menu"; flight.fingerprint), P10 the M2 unit kernels (menu.m2_kernels; S0Probe.Units.cs). The
    // M2 cell runs synthetic kernels without any field or weather, so the stub rule does not touch it (Purpose Record). Sizing per S0-PLAN
    // 5 SIZING (picture-only cell 0.3-0.5 min, segment-only cell 0.5-1 min). Every cell's view is P03's stub: Purpose Record (never
    // acceptance, T0, T1, M2).
    internal static class S0Cells
    {
        // THE BASE (DECISIONS D-S0-BASE, 2026-12-10): cloud cost at NATIVE 1920x1080 without upscaler (FEATURE-PLAN 409-412); 2560x1440 is the
        // whole-game frame context, recorded by the live switch cell; the product's s_v 3.5 (W-v, FS13) is the base (3.0 only K2d's comparison).
        internal const int CostWidth = 1920, CostHeight = 1080;
        internal const int ContextWidth = 2560, ContextHeight = 1440;
        internal const double BaseSv = 3.5;

        // Timing constants of a cell (G0Probe.Base's, the method T1 checked in K-G0).
        internal const double ViewSettleSeconds = 4.0, SwitchSettleSeconds = 1.5, FirstWindowSeconds = 10.0;
        internal static readonly double[] WindowLengths = { 10.0, 20.0, 40.0 };
        // The held pod's placement per view (K-G0 full 12-04 12:41: G0.steps.place.* 4.1-5.0 s).
        internal const double PlaceSeconds = 5.0;
        // A picture: the end-of-frame read of the screen and its PNG (own estimate; the dry run measures it).
        internal const double PictureSeconds = 3.0;
        // A segment window over at least SegmentFrames frames (P9-v4 2.1 "GPU segments over >= 1 000 frames").
        internal const int SegmentFrames = 1000;

        internal static List<S0Cell> K1()
        {
            var list = new List<S0Cell>
            {
                Cell("menu.calibrate", S0CellKind.DummyCalibrate, null, "P08", 10.0, "K-G0 full 12-04: G0.steps.Base.calibrate.s 6.0"),
                Cell("menu.m2_kernels", S0CellKind.UnitKernels, null, "P10", 150.0,
                    "bound: 4 pixel counts x (30 warm frames + >= 1 000 frames, capped at the pixel share of 120 s, at least 15 s: 49.3 / 39.0 / 21.9 / 15.0 s) + texture set-up; all kernels run in every frame (G0UnitTable); "
                    + "measured: S0.cell.menu.m2_kernels.s (K1), p10-units / p08-dry in the player"),
                Cell("menu.raster", S0CellKind.TerrainRaster, null, "P11", 60.0,
                    "S0-PLAN 5: terrain raster, first start ~1 min in the menu (WP2-REST 4: 5 s base window + all bodies 34-50 s at 4 ms slices); a cached start ~6 s"),
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("flight.fingerprint", S0CellKind.TerrainFingerprint, null, "P11", 2.0,
                    "1 024 PQS calls per body at 4-11 us (WP2-REST 4) + a frame per body"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
                Cell("V5.onoff", S0CellKind.OnOff, S0Views.V5StubNadir, "P08", OnOffSeconds(FirstWindowSeconds) + 2.0 * PictureSeconds,
                    "A-B-A-B at 10 s windows (G0 method) + a picture per state"),
                Cell("V5.dummy_spread", S0CellKind.DummySpread, S0Views.V5StubNadir, "P08", OnOffSeconds(FirstWindowSeconds),
                    "A-B-A-B of the dummy at 10 s windows, our clouds off"),
                Cell("V5.resolution", S0CellKind.ResolutionSwitch, S0Views.V5StubNadir, "P08", 30.0,
                    "two live switches + one segment window at the 2560x1440 context (own estimate)"),
                Cell("V5.t3", S0CellKind.Capture, S0Views.V5StubNadir, "P09", 30.0,
                    "S0-PLAN 5 SIZING: picture-only cell 0.3-0.5 min (place 5 s + settle 4 s + 64 frames + readback and 191 MiB written, player p09cap 12-10)"),
                Cell("V5.t1b", S0CellKind.T1bReplay, S0Views.V5StubNadir, "P09", 60.0,
                    "S0-PLAN 5 SIZING: segment-only cell 0.5-1 min (place + settle + capture load and bind + 64 frames + 1 000 frames at >= 48 fps)"),
            };
            foreach (string id in S0Views.PoseIds)
            {
                if (id == S0Views.V5StubNadir) continue;
                list.Add(Cell("pose." + id, S0CellKind.PoseSegments, id, "P08", PlaceSeconds + ViewSettleSeconds + SegmentSecondsAt(48.0) + PictureSeconds,
                    "place + settle + 1 000 frames at >= 48 fps + a picture"));
            }
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"));
            return list;
        }

        // The cell list of a start: "k5" (S0-PLAN 5 K5 WARP) or K1's.
        internal static List<S0Cell> ForStart(string start)
        {
            if (start == "k17") return K17();
            // a-items fix F1: k20e = k20's list with EVE and its cloud pack kept; its start passes -s0Cells (the near poses where EVE's
            // layers would show beside the field)
            if (start == "k20" || start == "k20e") return K20();
            // D-GF-88: k20v8 = k20b's list; its start passes -s0Cells gf3.v8_5000km (the V8 cells, natural and overcast, with the scene,
            // host and weather cells Filter always keeps): the one-cell start of the V8 rows (D-GF-92)
            // A3: k20w = k20b's list; its start passes -s0Cells warp.pass (the warp pass with the scene, host and weather cells): the
            // one-cell start of the warp tier's staged start, the class-change frame rows and the chain mix's GPU time (H1 / H5)
            if (start == "k20b" || start == "k20v8" || start == "k20w") return K20b();
            if (start == "k20c") return K20c();
            if (start == "k20t") return K20t();
            if (start == "k20m") return K20m();
            if (start == "sav0") return Sav0();
            if (start == "k20r") return K20r();
            if (start == "k20l") return K20l();
            if (start == "k20lb") return K20lb();
            if (start == "k20n") return K20n();
            return start == "k5" ? K5() : K1();
        }

        // LOAD PATH THE LOAD START (D-GF-105; LOAD-PATH-DESIGN 6): no scene.spacecenter cell - lp.ksc loads the probe save the way the main
        // menu does (onGameStatePostLoad: a GameLoaded cut, as a player's load) after lp.menu switched the host on in the main menu; then the
        // flight entry against the pre-warmed field, the stand-in and fades after a cold restart, and KSP's quicksave / quickload path.
        // host.build stays (it returns at once when the host already draws) so the later cells have their hostDrawing
        internal static List<S0Cell> K20l()
        {
            return new List<S0Cell>
            {
                Cell("lp.menu", S0CellKind.LoadMenu, null, "load-path", LoadMenuSeconds + 2.0,
                    "the host on in the main menu, the rasters released, " + LoadMenuSeconds + " s of menu (a player's typical stay; the CPU field takes 40-46 s)"),
                Cell("lp.ksc", S0CellKind.LoadKsc, null, "load-path", 11.0 + 10.0 + LoadKscWaitSeconds,
                    "the main menu's load into the Space Center (K-G0 ~11 s) + the noon search + the pre-warm until the first chain front (<= "
                    + LoadKscWaitSeconds + " s: the rest of the CPU field 40-46 s, bind, generator ~10 s at the KSC's B)"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("lp.flight", S0CellKind.LoadFlight, null, "load-path", 2.0, "the flight entry's rows (no wait)"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + (the host draws already: returns at once; else as k20)"),
                // check F1: the clear flight_20km's own frame tail (k20 132021: p50 15.8, p95 20.1-20.6 ms in the proxy's blocks), with the
                // per-frame segment / main / physics / GPU p50-p99 rows (S0Probe.PerFrameRows) that say which pass carries it
                Cell("pose.flight_20km", S0CellKind.PoseSegments, "flight_20km", "load-path", PlaceSeconds + ViewSettleSeconds + SegmentSecondsAt(48.0) + PictureSeconds,
                    "place + settle + 1 000 frames at >= 48 fps + a picture"),
                Cell("lp.standin", S0CellKind.LoadStandIn, "flight_3km", "load-path", LoadStandInSeconds,
                    "place + settle + the cold restart + the stand-in front and the generator front (<= " + LoadEventWaitSeconds + " s each) + 2 pictures"),
                Cell("lp.quickload", S0CellKind.LoadQuickload, "flight_3km", "load-path", LoadQuickloadSeconds,
                    "place + settle + quicksave + " + LoadQuickRunSeconds + " s + KSP's quickload path (flight load ~11 s, bound 60 s) + the reset (<= "
                    + ResetSeenWaitSeconds + " s) + place + the cross-fade (<= " + LoadEventWaitSeconds + " s) + a picture"),
                Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"),
            };
        }

        // THE START AFTER THE OLD CLOUDS WENT (branch old-out): everything the merge must show in ONE start, EVE kept in the game. The load as a
        // player does it (k20l), the settings file and window, the poses with the fps floor, the quickload and the revert (one reset each),
        // the rebind to another body and home, the storm effects, the cloud source EVE with the weather running under it, the warp into class W
        // and back with the map view after it, the tracking station, and at the end the clouds off alone (host.off_check).
        // The warp moves the clock to any hour (k20n 20261223-205029: night for all that followed), so what is judged by eye stands before it,
        // and the map view after it takes the place under the sun.
        // The cells' plans are bounds; they do not all fit together (the rebind's is a first visit). The seconds they took (K20nMeasured) do:
        // the order puts the long bound where it always fits
        internal static List<S0Cell> K20n()
        {
            var list = new List<S0Cell>
            {
                Cell("lp.menu", S0CellKind.LoadMenu, null, "load-path", LoadMenuSeconds + 2.0, "as k20l"),
                Cell("lp.ksc", S0CellKind.LoadKsc, null, "load-path", 11.0 + 10.0 + LoadKscWaitSeconds, "as k20l"),
                Cell("mod.settings", S0CellKind.ModuleSettings, null, "old-out", 14.0, "the window's 45 frames, a picture (own estimate)"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("lp.flight", S0CellKind.LoadFlight, null, "load-path", 2.0, "the flight entry's rows (no wait)"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0, "place + (the host draws already)"),
                Cell("gf5.rebind", S0CellKind.BodyRebind, null, "GF5", RebindSeconds, "as k20c"),
            };
            foreach (string id in new[] { S0Views.V5StubNadir, "flight_20km", "low_above", "ground_up" })
                list.Add(Cell("pose." + id, S0CellKind.PoseSegments, id, "P20", PlaceSeconds + ViewSettleSeconds + SegmentSecondsAt(48.0) + PictureSeconds,
                    "place + settle + 1 000 frames at >= 48 fps + a picture"));
            list.Add(Cell("lp.quickload", S0CellKind.LoadQuickload, "flight_3km", "load-path", LoadQuickloadSeconds, "as k20l"));
            list.Add(Cell("a2.reset", S0CellKind.GameReset, "low_above", "bugs-a2", ResetSeconds, "as k20r"));
            list.Add(Cell("mod.effects", S0CellKind.ModuleEffects, "flight_3km", "old-out", 130.0,
                "place + the generator's field (<= 60 s) + the level (<= 30 s) + 25 s of storm + a picture (own estimate, a bound)"));
            S0Cell eve = Cell("mod.eve", S0CellKind.ModuleEve, null, "old-out", 110.0,
                "place + EVE's layers taken (<= 45 s) + 6 s + a picture + the field again (<= 30 s) + settle + a picture (own estimate, a bound)");
            Placed(eve, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            list.Add(eve);
            list.Add(Warp(GateWarpRates, "class W at 1 000x and 100 000x, as k20b"));
            S0Cell map = Cell("gf4.map_300km", S0CellKind.MapView, null, "GF4", MapViewSeconds + CatchUpWaitSeconds, "as k20m after its warp pass");
            map.CatchUpWaitS = CatchUpWaitSeconds;
            Placed(map, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            map.PlaceInDaylight = true;
            list.Add(map);
            list.Add(Cell("gf4.ts", S0CellKind.TrackingStation, null, "GF4", TrackingStationSeconds, "as k20b, last in flight"));
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 8.0, "the clouds off alone (3 s), then the weather too"));
            return list;
        }

        // What the cells of k20n took in the game (S0.cell.<id>.s of 20261223-205029, rounded up; lp.ksc 43 s, the most of the k20l starts
        // of 12-21 / 12-22 but one: 94 s once, on the branch menu-draw, 29 s here). The rebind with a first visit (432 s) and what was added since: each way the unpacking (5 s), the first front (8 s) and a picture
        internal static readonly Dictionary<string, double> K20nMeasured = new Dictionary<string, double>
        {
            { "lp.menu", 21.0 }, { "lp.ksc", 43.0 }, { "mod.settings", 2.0 }, { "scene.flight", 11.0 }, { "lp.flight", 1.0 }, { "host.build", 7.0 },
            { "gf5.rebind", 432.0 + 2.0 * (5.0 + 8.0 + PictureSeconds) }, { "pose.", 28.0 }, { "lp.quickload", 32.0 }, { "a2.reset", 36.0 },
            { "mod.effects", 32.0 }, { "mod.eve", 60.0 }, { "warp.pass", 46.0 }, { "gf4.map_300km", 25.0 }, { "gf4.ts", 14.0 }, { "host.off_check", 6.0 },
        };

        // LOAD PATH THE KSC BASELINE START (k20l 220647 follow-up): the same main menu stay and the same load into the Space Center as k20l,
        // the field host OFF (no pre-warm), the Space Center's frames over LoadKscBaselineSeconds with the same slow-frame split (GC, host,
        // other, cores): only the difference to k20l's lp.ksc is the pre-warm's
        internal static List<S0Cell> K20lb()
        {
            return new List<S0Cell>
            {
                Cell("lp.menu", S0CellKind.LoadMenu, null, "load-path", LoadMenuSeconds + 2.0, "the main menu stay, the host off (baseline)"),
                Cell("lp.ksc", S0CellKind.LoadKsc, null, "load-path", 11.0 + 10.0 + LoadKscBaselineSeconds,
                    "the main menu's load into the Space Center + the noon search + " + LoadKscBaselineSeconds + " s of frames (k20l 215558 / 220647 pre-warm ~25 s)"),
                Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"),
            };
        }

        // [CLAUDE] the baseline's Space Center window: the pre-warm's measured length (k20l 215558 prewarm_s 25.2) and a second
        internal const double LoadKscBaselineSeconds = 26.0;

        // whether a start is the KSC baseline (the host stays off)
        internal static bool LoadBaseline(string start) { return start == "k20lb"; }

        // [CLAUDE] the load start's waits: the menu stay (s), the KSC pre-warm's bound (s; CPU field 46 s + generator at a light view ~10 s, x2),
        // each event's bound for a front (s; rev 4 C.3 E1 cold at a heavy B ~13 s, game x4.5 measured in LOAD-SCENARIOS), the 1x run between
        // the quicksave and the quickload (s; the UT goes back by it: the same keyframe bracket, the warm F9)
        internal const double LoadMenuSeconds = 20.0, LoadKscWaitSeconds = 120.0, LoadEventWaitSeconds = 75.0, LoadQuickRunSeconds = 10.0;
        internal static readonly double LoadStandInSeconds = PlaceSeconds + ViewSettleSeconds + 2.0 * LoadEventWaitSeconds + 2.0 * PictureSeconds;
        internal static readonly double LoadQuickloadSeconds = PlaceSeconds + ViewSettleSeconds + LoadQuickRunSeconds + 60.0 + ResetSeenWaitSeconds + PlaceSeconds
                                                               + LoadEventWaitSeconds + PictureSeconds;

        // THE FILL START (GPF-1 item 1, D-GF-33): a build at another grid-L0 size has no terrain rasters and no field tables of its
        // definition hash yet; one short start builds the rasters in the menu (the runner keeps them in the store terrain-<N>), calibrates
        // the tables in host.build (cold, <= HostBuildTimeoutS; kept in the tables store) and measures the generator's cold bracket
        // (field.i1_wait). The k20 / k20b starts after it run warm.
        // THE MAP-VIEW BUG START (D-GF-36 second named bug, owner 12-20 "Aus der Entfernung müsste man definitiv Wolken sehen können"):
        // k20b 112429 showed clouds at the stub place from 300 km BEFORE the warp pass (gf3.rim_300km) and almost none at the same pose
        // AFTER it (gf4.map_300km screen opacity .006 in flight and map). One targeted start: the rim cell and the map cell (flight / map /
        // back, screen opacity, pictures) before the warp pass, the warp pass, the map cell again - which step loses the clouds, and
        // whether the map camera differs from the flight camera at all.
        internal static List<S0Cell> K20m()
        {
            var list = new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0, "place + warm tables + bind + first lay"),
                Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds, "the generator's cold bracket"),
            };
            S0Cell rim = Compare("gf3.rim_300km", null, "GF3", new[] { "coarse" });
            Placed(rim, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            list.Add(rim);
            S0Cell pre = Cell("gf4.map_300km_pre", S0CellKind.MapView, null, "GF4", MapViewSeconds, "the map cell before the warp pass");
            Placed(pre, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            list.Add(pre);
            list.Add(Warp(WarpRates, "every rate class: R1 50x, R2 100x, W 1000x / 10000x / 100000x"));
            // D-GF-40: after the pass the cell waits (<= CatchUpWaitSeconds) until the field reads the generator again and records the time
            S0Cell post = Cell("gf4.map_300km", S0CellKind.MapView, null, "GF4", MapViewSeconds + CatchUpWaitSeconds,
                "the map cell after the warp pass, after the generator's catch-up");
            post.CatchUpWaitS = CatchUpWaitSeconds;
            Placed(post, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            list.Add(post);
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"));
            return list;
        }

        // [CLAUDE] D-GF-40: the bound of k20m's wait for the generator after the warp pass (a cold bracket after the ~1e6 s weather jump; the
        // start's own cold bracket took 15-21 s, k20b 162246 read 4 keyframes ~20 s after the pass)
        internal const double CatchUpWaitSeconds = 90.0;

        // the host's cold build bound (S0Probe.HostBuildTimeoutS: ~255 s calibration + bakes with margin)
        internal const double ColdHostBuildSeconds = 420.0;

        internal static List<S0Cell> K20t()
        {
            return new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + ColdHostBuildSeconds,
                    "place + the cold tables calibration (~255 s, P07-REPORT 4) + bind + first lay"),
                Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds,
                    "the generator's cold bracket at grid L0 512"),
                Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"),
            };
        }

        // THE P17 CELL LIST (P17-CHECK C2 / section 4: "map on vs off ... in ONE start"): the scenes and the host as in K1, then per gated
        // view the vertical map on / off A-B-A-B (segments, frame, a picture per state), the host off at the end. Land and coast views are
        // the K start's own additions (S0Views has none yet). Purpose Record.
        internal static List<S0Cell> K17()
        {
            var list = new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
            };
            foreach (string id in S0Views.PoseIds)
                list.Add(Cell(id + ".vertical_onoff", S0CellKind.VerticalOnOff, id, "P17", PlaceSeconds + OnOffSeconds(FirstWindowSeconds) + 2.0 * PictureSeconds + 4.0,
                    "place + A-B-A-B at 10 s windows + a picture per state + a re-lay per switch (own estimate)"));
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"));
            return list;
        }

        // THE P20 CELL LIST (D-P20-3 item (1): "then a K start with pictures near and far"; owner 12-13 "in-game result first"): the scenes
        // and the host as in K1, the wait for the generator's I1 to reach the field, then every S0 view (S0Views.PoseIds: V5 nadir,
        // orbit_slant and limb far; flight_20km, flight_3km, low_above, ground_up, near_side near) with one segment window and a picture
        // each, then the same poses again under the forced overcast deck (below), the host off at the end. Purpose Record: the views are
        // the S0 poses over StubPlace; their weather is the generator's natural I1, then its I1 under the test force (no acceptance cell).
        // GF1: 180 -> 60 s (the k20 start's time, S0Cells.K20's note)
        internal const double FieldI1WaitSeconds = 60.0;

        // K20 FIXED-OVERCAST (DECISIONS D-INTEGRATION-1 (1)): the second pass of the same poses in the same start, the place under a full
        // overcast deck (field.overcast: the generator's I11-Force NsSc over the field); its pose cells are "pose.<id>" + OvercastSuffix, so
        // both passes are separate rows (S0.cell.pose.<id>.fps and S0.cell.pose.<id>_overcast.fps), the same settle and window.
        internal const string OvercastSuffix = "_overcast";

        internal static List<S0Cell> K20()
        {
            var list = new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
                Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds,
                    "the generator's cold bracket (3 keyframes at one dispatch per frame) + 2 readbacks of 24 frames + one build (own estimate, a bound)"),
            };
            AddPoses(list, "");
            AddFollowPlaces(list, "");
            // GF1 (k20 run 12-18): the orbit leg on the NATURAL weather, before the overcast force (it ran last, under the force)
            list.Add(Cell("gf1.reanchor", S0CellKind.FollowReanchor, null, "GF1", FollowReanchorSeconds,
                "two placements (~9 s each) + settle 2 s + the move's build and apply (~4 s) + GF2's fade (" + FieldHostRenderer.FadeSeconds
                + " s) with the before / mid / after pictures + the difference picture (k20 12-18 22:36 without the fade: 15.9 s)"));
            list.Add(Cell("gf1.orbit", S0CellKind.FollowOrbit, null, "GF1", FollowOrbitSeconds,
                "the bound: orbit set + 6 s + warp ramp <= 4 s + the timed leg " + S0Follow.LegSeconds + " s at " + S0Follow.LegWarp + "x + approach <= "
                + S0Follow.ApproachSeconds + " s + edge at 1x <= " + S0Follow.EdgeSeconds + " s + move <= " + S0Follow.MoveWaitSeconds
                + " s + two pictures + the warp row (ramps <= 5 s + " + S0Follow.WarpSeconds + " s) + 2 s"));
            list.Add(Cell("field.overcast", S0CellKind.OvercastForce, S0Views.V5StubNadir, "P20", FieldI1WaitSeconds,
                "the force's solve on a pool thread + the generator's cold bracket again (its plan reset) + readbacks + one build (as field.i1_wait, a bound)"));
            AddPoses(list, OvercastSuffix);
            AddFollowPlaces(list, OvercastSuffix);
            // GF2: the V6 terminator poses under the overcast force (cloud on both sides of the terminator at any place: the force covers
            // the planet, k20 12-18: radius 3 525 km)
            foreach (string id in new[] { "gf2.v6_20km", "gf2.v6_300km" })
                list.Add(Cell(id, S0CellKind.FollowTerminator, null, "GF2", FollowTerminatorSeconds,
                    "place + hold (<= 9 s) + the anchor build and its staged apply + " + S0Follow.PlaceFrames + " frames + a picture (as the GF1 place cells, measured 9.2-10.6 s)"));
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"));
            return list;
        }

        // GF1 THE K20 TIME (S0Clock: scenario hard end 17 min less the 15 s tail = 1 005 s; cells start only when their planned seconds fit,
        // and the planned total must fit: P08ProbeTests). The k20 start of 2026-12-18 19:15 ran its 22 cells in about 500 s of scenario
        // (field.i1_wait 21.3 s and field.overcast 27.2 s of 180 s planned each, poses 19-26 s of 32.8). GF1 adds 8 place cells (place ~6 s,
        // the anchor build and its staged apply, PlaceFrames frames, a picture; planned FollowPlaceSeconds) and the orbit leg
        // (FollowOrbitSeconds). To fit, the two weather waits' bound FieldI1WaitSeconds goes from 180 to 60 s (their wait 45 s: 2.1x and
        // 1.7x the measured; the run of 12-18 21:34 waited 10.8 and 17.4 s). CODE-CHECK fix 6 (>= 30 s margin): the place cells measured
        // 9.2-10.6 s in that run (300 frames, anchor wait 0 s), planned 12 s; the orbit cell at its bound (120 s; measured 98 s); the
        // re-anchor cell 34 s. Planned total 968 s, 37 s before the 1 005 s. The orbit leg runs after the fair places, on the natural weather.
        // -s0Cells (S0Follow.CellsSwitch) runs a subset.
        // GF2: two V6 terminator cells (FollowTerminatorSeconds each, as a place cell) and the re-anchor's fade with a mid picture. To keep
        // >= 30 s of margin: the re-anchor cell at 26 s (measured 15.9 s in the k20 run of 12-18 22:36 without the fade; the fade adds
        // FadeSeconds + a picture, ~3 s) and field.i1_wait's own bound FieldI1FirstWaitSeconds 45 s (its wait 30 s; the cell measured
        // 20.9 / 20.9 / 21.0 s in the three k20 runs of 12-18 21:34 / 22:19 / 22:36, of which ~9 s the wait); field.overcast keeps 60 s
        // (its 45 s wait row). Planned total 969.3 s, 35.7 s before the 1 005 s.
        internal const double FollowPlaceSeconds = 12.0, FollowOrbitSeconds = 120.0, FollowReanchorSeconds = 26.0, FollowTerminatorSeconds = 12.0;
        // GPF-1 item 1 (D-GF-33): 45 -> 50 s (wait 35 s): at grid L0 512 a cold keyframe's trace takes ~4x the dispatches of 256's; measured
        // at 512 (warm tables): the cell 25.4 / 31.0 / 29.4 s, its wait 15.2 / 21.0 / 19.5 s (k20 104739, k20b 112429 / 115728; D-GF-39)
        internal const double FieldI1FirstWaitSeconds = 50.0;

        // THE SECOND K20 START (D-BATCH-1: R3, GF3 and the budget gate measured in one start beside k20, which keeps its cells and its
        // margin): the scenes, the host and the generator's I1 as in k20, then per weather pass (natural, then under the overcast force) the
        // switch-compare cells, the host off at the end. Each compare cell: place + settle + per state a switch settle, CompareFrames frames
        // (bounded at 48 fps) and a picture.
        // 200 frames (>= 4.2 s at 48 fps): the 6 R3/GF3 cells, 4 GF3 pose cells and 16 budget-gate cells and the warp pass fit k20b's hard
        // end with >= 30 s of margin
        internal const int CompareFrames = 200;

        // D-OPT-1 the time-warp pass: KSP's rails rates and the window per rate (s, real time). GPF-1 Done (D-GF-33): + 50x (class R1) and
        // 100x (R2, D-GF-37), the full classes' generator at grid L0 512 under warp. D-GF-39: every class in k20m (WarpRates); k20b keeps
        // two W rates (GateWarpRates: the R3 -> W boundary side and KSP's top rate) to fit its hard end with >= 30 s
        internal static readonly double[] WarpRates = { 50.0, 100.0, 1000.0, 10000.0, 100000.0 };
        internal static readonly double[] GateWarpRates = { 1000.0, 100000.0 };
        internal const double WarpWindowSeconds = 10.0;
        // GF-PKG-2 check F8 / D-GF-28: per rate a wait for a mid-mix frame of the chain's shown pair and its picture
        internal const double MidBlendWaitSeconds = 3.0;
        // [CLAUDE] GF-PKG-3 item 3: the warp pictures from the lit side: the camera LitSideRadii body radii from the body's centre toward
        // its star (3: 1 200 km above the subsolar point on Kerbin, the disc ~40 deg wide), and a settle there for the reconstruction's
        // history (about 36 frames to converge after the camera's jump). GF-PKG-4 item 3: from the map view (S0Probe.WarpPass): the entry's
        // frames (the probe's lead, the camera's target and distance: 6 frames) run inside the settle, the exit's 4 frames are
        // WarpMapSwitchSeconds per rate (at >= 50 fps)
        internal const double LitSideRadii = 3.0, WarpAimSettleSeconds = 1.5, WarpMapSwitchSeconds = 0.1;
        internal static double WarpPassSeconds(int rates)
        {
            return 5.0 + 1.0 + rates * (6.0 + WarpWindowSeconds + 1.0 + WarpAimSettleSeconds + MidBlendWaitSeconds + PictureSeconds + WarpMapSwitchSeconds) + 1.0;
        }

        private static S0Cell Warp(double[] rates, string why)
        {
            S0Cell c = Cell("warp.pass", S0CellKind.WarpPass, null, "D-OPT-1", WarpPassSeconds(rates.Length),
                "orbit set + 5 s + 1 s + per rate (" + rates.Length + ") a ramp <= 6 s, a " + WarpWindowSeconds + " s window and a picture + 1 s; " + why);
            c.Rates = rates;
            return c;
        }

        // [CLAUDE] GF3's poses (DESIGN 4 GF3 Done): V8, the whole planet from 5 000 km (nadir over StubPlace; the camera's pitch 89 deg, KSP's
        // free camera clamps at the vertical), and the chart's rim from 300 km (over StubPlace, 30 deg down to the east: the rect's east edge,
        // 512 km from the anchored nadir, lies about there)
        internal const double V8AltitudeM = 5000000.0, V8PitchDeg = 89.0, RimAltitudeM = 300000.0, RimPitchDeg = 30.0, RimHeadingDeg = 90.0;

        // a state with the far level waits up to CoarseWaitSeconds for a baked chain front (GPF-1; before, a full coarse cube on the GPU);
        // the plan counts 1 s per cell
        internal const double CoarseWaitSeconds = 15.0, CoarsePlanSeconds = 1.0;

        // [CLAUDE] GF4's map cell: the map view's switch settle (the scaled camera takes over, the renderer re-attaches and its history
        // starts anew) and the cell's plan
        internal const double MapViewSwitchSeconds = 2.0;
        internal static readonly double MapViewSeconds = PlaceSeconds + ViewSettleSeconds + 3 * (MapViewSwitchSeconds + CompareFrames / 48.0 + PictureSeconds + 1.0);

        // GF-PKG-3 item 1: the diagnosis state that draws the product's pixels (coarse_diag: only extra writes) takes no picture
        internal const string NoPictureState = "coarse_diag";

        internal static double CompareSeconds(string[] states, int frames = CompareFrames, double perStateExtra = 0.0)
        {
            double s = PlaceSeconds + ViewSettleSeconds + states.Length * (SwitchSettleSeconds + frames / 48.0 + PictureSeconds + perStateExtra);
            if (Array.IndexOf(states, NoPictureState) >= 0) s -= PictureSeconds;
            return Array.Exists(states, x => x.StartsWith("coarse", StringComparison.Ordinal)) ? s + CoarsePlanSeconds : s;
        }

        // ---------------------------------------------------------------------------------------------------------------------------------
        // SAV-1 ITEM 0 THE MEASURING START "sav0" (SAVINGS-DESIGN rev 2 5 item 0 (a) / (b), SAVINGS-DESIGN-CHECK REV 2 R1 / R3, DECISIONS
        // D-GF-66 (b) / (d) / (f) / (g)): the scenes, the host and, before the weather, the NON-FIELD frame at each kill-rule pose (our clouds
        // off: state HostOffState), then the generator's I1, the overcast force and per heavy pose one compare cell with the product's lane
        // setting and SavWindowFrames frames per state:
        //   coarse              the product (D-GF-80: cell 4 + V1b; the background pot live, its spend the pot.* rows)
        //   coarse_idle         the product with the pot idle (BackgroundGpuPot.Idle: only the chain's reserve, priority 1)
        //   coarse_cell3_idle   the cell 3 compare switch (box clamp) with the pot idle: the net saving against it (kill.*)
        // per state the segment split (seg.*), the unassigned ms (frame - non-field - the field's segments), h = 20 - frame - 0.05, the work
        // rows with the d_c band split and the band's march ms; per cell the kill rule (KillBarMs). Poses: SavPoses (R1: low_above_overcast
        // joins n89_5 / n70 / flight_20km).
        internal const string IdleSuffix = "_idle", HostOffState = "host_off";
        internal const int SavWindowFrames = 600;
        // [CLAUDE] the work readback and its rows after each state's window (WorkRows waits <= 10 s; measured ~2-4 frames)
        internal const double WorkRowsPlanSeconds = 1.0;
        // a GF1 place cell's anchor wait in the plan (S0Follow.AnchorWaitSeconds is its bound; measured 0-9 s in the k20 place cells)
        internal const double AnchorPlanSeconds = 10.0;
        internal const string Cell3State = "coarse_cell3";
        internal static readonly string[] SavStates = { "coarse", "coarse" + IdleSuffix, Cell3State + IdleSuffix };

        // the kill-rule poses: key, the GF1 place (null: an S0 view of that id)
        internal static readonly string[][] SavPoses =
        {
            new[] { "n89_5", "n89_5" }, new[] { "n70", "n70" }, new[] { "flight_20km", null }, new[] { "low_above", null },
        };

        // D-GF-66 (b) / (f), SAVINGS-DESIGN rev 2 5 "BUDGET": after SAV-1 every heavy pose keeps h >= reserve 0.47 + orbit A/B 0.7 + free
        // 1.5 ms with the pot idle; the motion fix may cost up to FixMs. The kill rule before V1: cell 4's march saving must reach
        // KillBudgetMs + FixMs - h (h of cell 3, pot idle: 2.77 ms at n89_5's h 0.10, 2.87 - h at any pose; R1 low_above the same bar)
        internal const double ReserveMs = 0.47, OrbitAbMs = 0.7, FreeMs = 1.5, KillBudgetMs = ReserveMs + OrbitAbMs + FreeMs, FixMs = 0.2;
        internal const double FrameTargetMs = 20.0, MarginMs = 0.05;

        internal static double HeadroomMs(double frameMs)
        {
            return FrameTargetMs - frameMs - MarginMs;
        }

        internal static double KillBarMs(double h3Ms)
        {
            return KillBudgetMs + FixMs - h3Ms;
        }

        // a state's batch part and whether it runs with the pot idle ("coarse_cell3_idle" -> "coarse_cell3", true)
        internal static string BaseState(string state, out bool idle)
        {
            idle = state.EndsWith(IdleSuffix, StringComparison.Ordinal);
            return idle ? state.Substring(0, state.Length - IdleSuffix.Length) : state;
        }

        internal static List<S0Cell> Sav0()
        {
            var list = new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
            };
            // the non-field frame first (the host off: no generator, no force needed; the weather cells below switch it on again)
            foreach (string[] pose in SavPoses) list.Add(SavCell("sav.nonfield." + pose[0], pose, new[] { HostOffState }, false));
            list.Add(Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds,
                "the generator's cold bracket after the host was off (as k20)"));
            list.Add(Cell("field.overcast", S0CellKind.OvercastForce, S0Views.V5StubNadir, "P20", FieldI1WaitSeconds,
                "the force's solve + the generator's cold bracket again + readbacks + one build (as k20)"));
            foreach (string[] pose in SavPoses) list.Add(SavCell("sav." + pose[0] + OvercastSuffix, pose, SavStates, true));
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"));
            return list;
        }

        private static S0Cell SavCell(string id, string[] pose, string[] states, bool work)
        {
            bool place = pose[1] != null;
            double seconds = CompareSeconds(states, SavWindowFrames, work ? WorkRowsPlanSeconds : 0.0) + (place ? AnchorPlanSeconds : 0.0);
            S0Cell c = Cell(id, S0CellKind.SwitchCompare, place ? null : pose[0], "SAV-1", seconds,
                "place" + (place ? " + the anchor wait" : "") + " + settle + per state (" + string.Join(", ", states) + ") a switch settle, " + SavWindowFrames
                + " frames at >= 48 fps" + (work ? ", the work rows" : "") + " and a picture");
            c.States = states;
            c.FollowPlaceId = pose[1];
            c.WindowFrames = SavWindowFrames;
            c.KeepLanes = true;
            c.WorkRows = work;
            c.PoseKey = pose[0];
            return c;
        }

        // R3: the far views whose rays the region's sphere cuts today (DESIGN 5 R3: limb, orbit_slant, V5)
        internal static readonly string[] WideViews = { "limb", "orbit_slant", S0Views.V5StubNadir };

        internal static List<S0Cell> K20b()
        {
            var list = new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
                Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds,
                    "the generator's cold bracket + readbacks + one build (as k20)"),
            };
            AddCompare(list, "");
            // D-OPT-1: the time-warp pass on the natural weather
            list.Add(Warp(GateWarpRates, "the W class at the boundary side and at KSP's top rate (all classes: k20m)"));
            // GF4: the map view at 300 km on the natural weather (one cell; the map camera draws the same field as flight)
            S0Cell map = Cell("gf4.map_300km", S0CellKind.MapView, null, "GF4", MapViewSeconds,
                "place + settle + 3 phases (flight, map, flight again) of a " + MapViewSwitchSeconds + " s switch settle, " + CompareFrames
                + " frames at >= 48 fps, a picture and the screen opacity read (<= 1 s)");
            Placed(map, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            list.Add(map);
            list.Add(Cell("field.overcast", S0CellKind.OvercastForce, S0Views.V5StubNadir, "P20", FieldI1WaitSeconds,
                "the force's solve + the generator's cold bracket again + readbacks + one build (as k20)"));
            AddCompare(list, OvercastSuffix);
            // GF-PKG-3 item 4: the tracking station last (no way back to the flight is needed; the off check reads rows only)
            list.Add(Cell("gf4.ts", S0CellKind.TrackingStation, null, "GF4", TrackingStationSeconds,
                "the tracking station's load (K-G0: about 10 s + 8 s standing) + the camera's aim and a " + ViewSettleSeconds + " s settle + "
                + CompareFrames + " frames at >= 48 fps + the screen opacity read (<= 1 s) + a picture"));
            list.Add(Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"));
            return list;
        }

        // THE THIRD K20 START (gf-pkg-5 item 3, GF-PKG-4 code check F7: k20b is full at about 975 of 1 005 s): GF5 in game. The scenes, the
        // host and the generator's I1 at home as in k20, then gf5.rebind (home -> another atmospheric body -> home), the host off at the end.
        internal static List<S0Cell> K20c()
        {
            // gf-pkg-5 item 1 THE TIME TEST of V8's realised cover (k20b 20261219-083238: the same product march with the same cube, chart and
            // lift realised .169 / .275 / .332 in the states coarse / coarse_stubs / coarse_diag 3 s apart, rising with the time since the
            // placement, in the overcast pass too: .269 / .345 / .497): the product's coarse state five times in a row (off first, the
            // compare cell's rule), each with the disc rows and a picture
            S0Cell v8 = Compare("gf3.v8_5000km_time", null, "GF3", new[] { "off", "coarse", "coarse_t1", "coarse_t2", "coarse_t3", "coarse_t4" });
            Placed(v8, V8AltitudeM, V8PitchDeg, 0.0);
            return new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
                Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds,
                    "the generator's cold bracket + readbacks + one build (as k20)"),
                v8,
                // gf-pkg-5 item 4 THE LEVER "FEWER RAYS PER FRAME" in the two heaviest views (k20b 20261219-083238: bg.flight_20km_overcast march
                // 10.79 ms, 52.2 fps; bg.low_above_overcast 10.18 ms, 54.1 fps): under the overcast force, the product (coarse) against the
                // product with cell 4 (D-GF-80: since then the product is cell 4 + V1b, the pair runs coarse_cell3 / coarse), segments, fps
                // and a picture each
                Cell("field.overcast", S0CellKind.OvercastForce, S0Views.V5StubNadir, "P20", FieldI1WaitSeconds,
                    "the force's solve + the generator's cold bracket again + readbacks + one build (as k20)"),
                // D-GF-80: the product is cell 4 + V1b; the pair is the cell 3 compare switch (coarse_cell3) against it
                Compare("sparse.flight_20km" + OvercastSuffix, "flight_20km", "GF-PKG-5", new[] { "coarse_cell3", "coarse" }),
                Compare("sparse.low_above" + OvercastSuffix, "low_above", "GF-PKG-5", new[] { "coarse_cell3", "coarse" }),
                Cell("gf5.rebind", S0CellKind.BodyRebind, null, "GF5", RebindSeconds,
                    "home rows + orbit set + the rebind's wait (<= " + RebindWaitSeconds + " s: first-visit tables about 255 s, the build, the generator's I1) + "
                    + "a settle, " + CompareFrames + " frames, the screen opacity and a picture + the orbit set home and its wait (<= " + ReturnWaitSeconds + " s)"),
                Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"),
            };
        }

        // AUDIT 2026-12-21 H2 / H4 THE RESET START (bugs-a2): the scenes, the host (its first load: the guard must stay off in it), the
        // generator's I1, then a2.reset at low_above (a heavy view, B well below B_init, so the initial build's budget shows in the rows):
        // the first load's pot rows, a post-init snapshot, ResetRunSeconds of ordinary B, KSP's revert, the wait for the host's reset and
        // for the first chain bake after it (the cold catch-up, bound ResetCatchUpWaitSeconds), the pot's rows over the initial window and
        // the catch-up, a picture; the host off at the end
        internal static List<S0Cell> K20r()
        {
            return new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("host.build", S0CellKind.HostBuild, S0Views.V5StubNadir, "P08", PlaceSeconds + 40.0,
                    "place + thermal table + field from the warm tables cache (player p07host4 12-09: 22.9 s) + bind + first lay"),
                Cell("field.i1_wait", S0CellKind.FieldI1Wait, S0Views.V5StubNadir, "P20", FieldI1FirstWaitSeconds,
                    "the generator's cold bracket + readbacks + one build (as k20)"),
                Cell("a2.reset", S0CellKind.GameReset, "low_above", "bugs-a2", ResetSeconds,
                    "place + settle + " + ResetRunSeconds + " s of ordinary B + the revert's flight load (K-G0: ~11 s, bound 60 s) + the reset (<= "
                    + ResetSeenWaitSeconds + " s) + place + the catch-up (<= " + ResetCatchUpWaitSeconds + " s) + settle + a picture"),
                Cell("host.off_check", S0CellKind.HostOffCheck, null, "P08", 5.0, "own estimate"),
            };
        }

        // [CLAUDE] the reset cell: ordinary B before the revert (s), the waits for the host's reset and for the first bake after it (rev 4
        // C.3: E1 cold at B_init ~3.1 s in the lowest pose; at ordinary B up to 50.7 s - the bound shows the ordinary case too)
        internal const double ResetRunSeconds = 10.0, ResetSeenWaitSeconds = 30.0, ResetCatchUpWaitSeconds = 75.0;
        internal static readonly double ResetSeconds = PlaceSeconds + ViewSettleSeconds + ResetRunSeconds + 60.0 + ResetSeenWaitSeconds + PlaceSeconds
                                                        + ResetCatchUpWaitSeconds + ViewSettleSeconds + PictureSeconds;

        // [CLAUDE] GF5's cell: the waits for the other body's first draw (the first visit calibrates its field tables, about 255 s; then the
        // terrain, the build and the generator's cold bracket) and for the home body's again (tables warm), the orbit's altitude over the other
        // body in its atmosphere depths (the disc's near part in view from the free camera, 30 deg down) and the bodies tried in order (the
        // first atmospheric one that is not the home body if none of them exists)
        internal const double RebindWaitSeconds = 360.0, ReturnWaitSeconds = 150.0, RebindAltitudeAtmospheres = 3.0;
        internal static readonly string[] RebindBodies = { "Laythe", "Duna", "Eve" };
        // the longest wait for KSP to unpack the pod after an orbit was set (measured 2 to 5 s after the first 5), and for a bound body's first weather
        // front (measured 7 s after the bind on Kerbin)
        internal const double RebindUnpackSeconds = 15.0, RebindWeatherSeconds = 15.0;
        internal static readonly double RebindSeconds = 5.0 + 5.0 + RebindWaitSeconds + ViewSettleSeconds + CompareFrames / 48.0 + 1.0 + PictureSeconds
                                                         + 5.0 + ReturnWaitSeconds + ViewSettleSeconds + 2.0
                                                         + 2.0 * (RebindUnpackSeconds + RebindWeatherSeconds + PictureSeconds);

        // [CLAUDE] GF-PKG-3 item 4: the tracking station cell's plan, and the planetarium camera's distance from the home body's centre in
        // body radii (the whole disc in view, about 33 deg wide)
        internal const double TrackingStationLoadSeconds = 18.0, TrackingStationRadii = 3.5;
        internal static readonly double TrackingStationSeconds = TrackingStationLoadSeconds + ViewSettleSeconds + CompareFrames / 48.0 + 1.0 + PictureSeconds;

        private static void AddCompare(List<S0Cell> list, string suffix)
        {
            // R3 + GF3: today's draw, the shell-wide bound alone, the coarse far level (over the whole shell), and the budget gate at that
            // worst geometry (GF2-BATCH-CODE-CHECK fix 1, DESIGN-CHECK F11): the coarse level with the stubs
            // GF-PKG-3 item 4 (the start's plan with the tracking station cell): R3's "wide" (the shell-wide bound alone, the pre-GF3 cost
            // probe) only in the natural weather's pass; the overcast pass keeps today's draw, the coarse level and the budget gate
            string[] states = suffix.Length == 0 ? new[] { "off", "wide", "coarse", "coarse_stubs" } : new[] { "off", "coarse", "coarse_stubs" };
            foreach (string id in WideViews)
                list.Add(Compare("r3." + id + suffix, id, "R3/GF3/BUDGET", states));
            // GF-PKG-3 item 1 (diagnosis, the natural weather's V8 only): the march's own lattice samples and stats (coarse_diag) and the
            // fine step rule (coarse_fine) beside the product's draw
            S0Cell v8 = Compare("gf3.v8_5000km" + suffix, null, "GF3/BUDGET", suffix.Length == 0
                ? new[] { "off", "coarse", "coarse_stubs", "coarse_diag", "coarse_fine" }
                : new[] { "off", "coarse", "coarse_stubs" });
            Placed(v8, V8AltitudeM, V8PitchDeg, 0.0);
            list.Add(v8);
            S0Cell rim = Compare("gf3.rim_300km" + suffix, null, "GF3", new[] { "off", "coarse" });
            Placed(rim, RimAltitudeM, RimPitchDeg, RimHeadingDeg);
            list.Add(rim);
            // the budget gate (D-INTEG-1 (1)) at the other S0 poses (the far ones are in the r3 cells' coarse_stubs state): with and without
            // the stubs of the planned per-step work
            string[] stubs = { "off", "stubs" };
            foreach (string id in S0Views.PoseIds)
                if (Array.IndexOf(WideViews, id) < 0) list.Add(Compare("bg." + id + suffix, id, "BUDGET", stubs));
        }

        private static S0Cell Compare(string id, string view, string owner, string[] states)
        {
            S0Cell c = Cell(id, S0CellKind.SwitchCompare, view, owner, CompareSeconds(states),
                "place + settle + per state (" + string.Join(", ", states) + ") a switch settle, " + CompareFrames + " frames at >= 48 fps and a picture");
            c.States = states;
            return c;
        }

        private static void Placed(S0Cell c, double altM, double pitchDeg, double headingDeg)
        {
            c.PlaceLat = Sites.StubPlace.LatitudeDeg;
            c.PlaceLon = Sites.StubPlace.LongitudeDeg;
            c.PlaceAltM = altM;
            c.PlacePitchDeg = pitchDeg;
            c.PlaceHeadingDeg = headingDeg;
        }

        private static void AddFollowPlaces(List<S0Cell> list, string suffix)
        {
            foreach (S0Follow.Place pl in S0Follow.Places)
                list.Add(Cell("gf1." + pl.Id + suffix, S0CellKind.FollowPlace, null, "GF1", FollowPlaceSeconds,
                    "place + hold (<= 9 s) + the anchor build and its staged apply + " + S0Follow.PlaceFrames + " frames + a picture (own estimate)"));
        }

        private static void AddPoses(List<S0Cell> list, string suffix)
        {
            foreach (string id in S0Views.PoseIds)
                list.Add(Cell("pose." + id + suffix, S0CellKind.PoseSegments, id, "P20", PlaceSeconds + ViewSettleSeconds + SegmentSecondsAt(48.0) + PictureSeconds,
                    "place + settle + 1 000 frames at >= 48 fps + a picture"));
        }

        // THE K5 CELL LIST, P15's PART (S0-PLAN 5 K5 "I12 line fit"; P15 done "K5 rows: line-fit residual <= 2 % per 1 s window at 1x, 4x,
        // 1 000x, 100 000x"): the Space Center and the flight with the held pod (P08's scene cells), physics warp in the flight, rails warp
        // in the tracking station (last: G0R 2b memory growth, S0-PLAN 3). In k5 the scene.flight cell also counts the cuts of the flight
        // entry (S0Probe.CountedFlight). P16 and P21 add their K5 cells (the A6 / A9 subsets, the warp
        // levers) before the tracking station cell; the start's dummy spread (S0-PLAN 3) comes with them. No field and no weather: Purpose
        // Record. Sizing: per rate a wait until KSP's rate is its target (<= 3 s), 1 s settle and a 5 s window.
        internal static List<S0Cell> K5()
        {
            return new List<S0Cell>
            {
                Cell("scene.spacecenter", S0CellKind.Scene, null, "P08", 11.0, "K-G0 full 12-04: G0.steps.scene.spacecenter.s 10.9"),
                Cell("scene.flight", S0CellKind.Scene, null, "P08", 12.0, "K-G0 full 12-04: G0.steps.scene.flight.s 11.2"),
                Cell("time.physics", S0CellKind.TimePhysics, null, "P15", 35.0,
                    "2 rates x (<= 3 s rate wait + 1 s settle + 5 s window) + back to 1x 3 s + KSP's Lerp ramp 1x -> 4x -> 1x (2 x <= 4 s + 0.5 s) (own estimate)"),
                Cell("time.rails", S0CellKind.TimeRails, null, "P15", 75.0,
                    "tracking station load (K-G0: about 10 s + 8 s standing) + 3 rates x (<= 3 s + 1 s + 5 s) + back to 1x 3 s + KSP's Lerp ramp "
                    + "1x -> 1 000x -> 100 000x -> 1x (3 x <= 4 s + 0.5 s) + UT put back 1 s"),
            };
        }

        private static S0Cell Cell(string id, S0CellKind kind, string view, string owner, double seconds, string source)
        {
            return new S0Cell { Id = id, Kind = kind, ViewId = view, Owner = owner, Purpose = S0Purpose.Record, PlannedSeconds = seconds, PlanSource = source };
        }

        // An A-B-A-B cell: the view's settle and four windows, each after its switch settle.
        internal static double OnOffSeconds(double windowSeconds)
        {
            return ViewSettleSeconds + 4.0 * (windowSeconds + SwitchSettleSeconds);
        }

        // A segment window of SegmentFrames frames at a frame rate.
        internal static double SegmentSecondsAt(double fps)
        {
            return SegmentFrames / Math.Max(1.0, fps);
        }

        internal static double PlannedTotal(IList<S0Cell> cells)
        {
            double s = 0.0;
            foreach (S0Cell c in cells) s += c.PlannedSeconds;
            return s;
        }
    }

    // WHETHER THE HOST DRAWS AFTER A SWITCH (P08-CHECK B1): running, the last frame's passes touch the screen, AND a frame was drawn after
    // the switch (S0FieldHost.DrawCount advanced past the count taken at the switch). A pass list left from before the switch never counts.
    internal static class S0HostState
    {
        internal static bool DrawsSince(bool running, bool lastTouchesScreen, long drawCount, long countAtSwitch)
        {
            return running && lastTouchesScreen && drawCount > countAtSwitch;
        }
    }

    // Our clouds' state in an A-B-A-B window (S0-PLAN 3: "B = cloudSource None": A our clouds ON, B OFF).
    internal enum S0CloudState
    {
        On,
        Off,
    }

    // THE A-B-A-B SCHEDULE (P9-v4 2.1 "CLOUD COST = ON MINUS OFF IN THE SAME START (D1a), A-B-A-B with the live source switch"): four windows
    // A, B, A, B; the first window runs at FirstWindowSeconds, the other three at the length the first window's half-widths ask for
    // (G0Stats.WindowForBoth: GPU 0.22 ms, main 0.3 ms; 10 / 20 / 40 s), shortened (never below the first) when the start's hard end would
    // not hold three more.
    internal static class S0Schedule
    {
        internal static readonly S0CloudState[] Abab = { S0CloudState.On, S0CloudState.Off, S0CloudState.On, S0CloudState.Off };

        internal static string Letter(int window)
        {
            return window % 2 == 0 ? "A" : "B";
        }

        // The window length after the first window: the chosen length halved until three windows with their settles fit before the latest
        // end the clock allows (the first window's length at least).
        internal static double RestWindow(double chosen, double first, double secondsLeft)
        {
            double w = chosen;
            while (w > first && 3.0 * (w + S0Cells.SwitchSettleSeconds) > secondsLeft) w /= 2.0;
            return Math.Max(first, w);
        }
    }

    // THE START'S CLOCK (S0-PLAN 3: "WHOLE START <= 20 min including game load ..., scenario hard end <= 17 min"). The scenario counts from
    // the main menu's arrival. A cell starts only if its planned seconds and the tail fit before the hard end; else it is left out with a
    // row ("left out: the start ran out of time") and the start goes on to the tail.
    internal sealed class S0Clock
    {
        internal const double ScenarioHardEndSeconds = 17.0 * 60.0;
        // The end of the scenario: the host off, the clean-up, the verdict.
        internal const double TailReserveSeconds = 15.0;
        // The probe's own backstop from the registry's first tick (SeriesProbe.MaxSeconds): the main menu came 81 s after the first tick in
        // K-G0 full 12-04, so 17 min of scenario end at about 18.4 min; 19 min ends a start whose menu never came or that hangs.
        internal const double MaxElapsedSeconds = 19.0 * 60.0;

        private double menuAt = double.NaN;

        internal bool Started
        {
            get { return !double.IsNaN(menuAt); }
        }

        // The main menu arrived at this elapsed second.
        internal void MenuArrived(double elapsed)
        {
            menuAt = elapsed;
        }

        internal double Scenario(double elapsed)
        {
            return Started ? elapsed - menuAt : 0.0;
        }

        // Seconds left before the hard end, the tail kept free.
        internal double SecondsLeft(double elapsed)
        {
            return ScenarioHardEndSeconds - TailReserveSeconds - Scenario(elapsed);
        }

        // Whether a cell of that many planned seconds may start now.
        internal bool CanStart(double elapsed, double plannedSeconds)
        {
            return Started && plannedSeconds <= SecondsLeft(elapsed);
        }

        // Whether the scenario has passed its hard end (the tail itself may run past it by TailReserveSeconds).
        internal bool PastHardEnd(double elapsed)
        {
            return Started && Scenario(elapsed) > ScenarioHardEndSeconds;
        }
    }

    // THE WHOLE START'S LENGTH from the cells' seconds (S0-PLAN P08 done "K1 total incl. load <= 20 min"): the game's parts that no player
    // can measure come from the K-G0 full start of 2026-12-04 12:41 (runner json K-G0-20261204-124116, KSP.log of that start):
    //   runner launch to KSP.log's first line 16.6 s (775.7 s whole start minus the log's 12:41:35.5 to 12:54:14.6),
    //   KSP.log's first line to the probe's first tick 30.7 s (12:42:06.2), the probe's first tick to the main menu 81.0 s
    //   (G0.scene.mainmenu.reached_after_s), the verdict line to the game's end 4.4 s plus SeriesProbe's quit delay 3 s.
    internal static class S0Budget
    {
        internal const double LaunchToLogS = 16.6, LogToFirstTickS = 30.7, FirstTickToMenuS = 81.0, VerdictToEndS = 4.4 + SeriesProbeQuitDelayS;
        internal const double SeriesProbeQuitDelayS = 3.0;
        internal const double WholeStartLimitS = 20.0 * 60.0;

        internal static double PreMenuSeconds
        {
            get { return LaunchToLogS + LogToFirstTickS + FirstTickToMenuS; }
        }

        // The whole start: before the menu, the scenario's cells, the tail, after the verdict.
        internal static double WholeStartSeconds(double scenarioSeconds)
        {
            return PreMenuSeconds + scenarioSeconds + S0Clock.TailReserveSeconds + VerdictToEndS;
        }

        internal static string Text(double seconds)
        {
            return (seconds / 60.0).ToString("0.00", CultureInfo.InvariantCulture) + " min";
        }
    }
}
