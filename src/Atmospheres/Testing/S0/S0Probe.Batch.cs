using System.Collections.Generic;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // D-BATCH-1 THE SWITCH-COMPARE CELLS of the k20b start (S0Cells.K20b): one placed pose, then per probe-switch state (S0Cell.States,
    // "off" first) the switch set, a settle, one segment window of S0Cells.CompareFrames frames (fps, field segments, frame tail) and a
    // picture; rows <p><state>.*. The states:
    //   off   every batch switch off (the chart alone, as before GF3; GF-BUGS-1 item 4: the coarse level is the product's default now,
    //         so "off" is the comparison state)
    //   wide  R3: the march bound widened to the whole shell (S0FieldHost.WideBound)
    //   coarse  GF3: the far level drawn over the whole shell (S0FieldHost.FarLevel, the product's draw; GPF-1: the weather chain, the
    //         coarse cube is gone); row chain_bound (the chain front the far level draws)
    //   stubs  the budget gate (D-INTEG-1 (1)): MarchStub with the planned per-step work's stubs (FieldHostRenderer.BudgetStubs); the
    //         bg.* cells run both states on the plain March kernel
    // A cell without a view places the pod itself (S0Cell.PlaceLat ...: GF3's V8 at 5 000 km and the 300 km rim pose).
    // Every switch is back at the product's default at the cell's end (RestoreDefaults).
    internal sealed partial class S0Probe
    {
        // GF-PKG-3 item 1 (diagnosis of V8's far cover loss): coarse_diag = the coarse level with the march's diagnostic outputs (the disc
        // rows read the march's own lattice samples before the reconstruction and its stats); coarse_fine = the same with the fine step rule
        // (FieldHostFrame.FineSteps)
        // gf-pkg-5 item 1 (the time test of V8's realised cover): coarse_t<k> = the product's coarse state again, k states later (the same
        // switches as "coarse"; its own rows and picture)
        private static void ApplyState(string state)
        {
            S0FieldHost.WideBound = state == "wide";
            S0FieldHost.FarLevel = state == "coarse" || state == "coarse_stubs" || state == "coarse_diag" || state == "coarse_fine"
                                      || state.StartsWith("coarse_t", System.StringComparison.Ordinal) || state == S0Cells.Cell3State;
            FieldHostRenderer.BudgetStubs = state == "stubs" || state == "coarse_stubs";
            FieldHostRenderer.DiagnosticOutputs = state == "coarse_diag" || state == "coarse_fine";
            FieldHostFrame.FineSteps = state == "coarse_fine";
            // D-GF-80: every state runs the product's cell 4 + V1b except coarse_cell3 (the compare switch: cell 3, the 3 x 3 box clamp)
            bool cell3 = state == S0Cells.Cell3State;
            FieldHostFrame.SparseRays = !cell3 && FieldHostFrame.SparseRaysDefault;
            FieldHostRenderer.ReconVarianceClip = !cell3 && FieldHostRenderer.ReconVarianceClipDefault;
        }

        // the product's switches (GF-BUGS-1 item 4: the coarse level on)
        private static void RestoreDefaults()
        {
            S0FieldHost.WideBound = false;
            S0FieldHost.FarLevel = S0FieldHost.FarLevelDefault;
            FieldHostRenderer.BudgetStubs = false;
            FieldHostRenderer.DiagnosticOutputs = false;
            FieldHostFrame.FineSteps = false;
            FieldHostFrame.SparseRays = FieldHostFrame.SparseRaysDefault;
            FieldHostRenderer.ReconVarianceClip = FieldHostRenderer.ReconVarianceClipDefault;
            SetPotIdle(false);
        }

        // D-OPT-1 THE TIME-WARP PASS: the pod on a circular orbit just above the body's own altitude limit of the highest rate (KSP's
        // timeWarpAltitudeLimits, x 1.1), the field drawing; per rails rate of the cell (S0Cell.Rates: k20m every class, k20b S0Cells.GateWarpRates) a ramp wait and a WarpWindowSeconds window:
        // fps, frame tail (1 % low, p99), the generator's worker CPU per frame (its summed ms over the window / the frames) and the chain's
        // bakes in the window (GPF-1; before, the CPU applies' largest step). Gate: the fps floor only (rows); the worker ms is recorded.
        private IEnumerable<ProbeWait> WarpPass(double[] rates, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            CelestialBody body = GameGlobals.HomeBody;
            TimeWarp tw = TimeWarp.fetch;
            if (body == null || tw == null || FlightGlobals.fetch == null || GameGlobals.ActiveVessel == null)
            {
                Row(p + "state", "not run: no home body, vessel or TimeWarp");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            // the product's path (GF-BUGS-1 item 4: the far level on by default)
            RestoreDefaults();
            TimeWarp.Modes mode = tw.Mode;
            try
            {
                double limit = 0.0;
                float[] limits = body.timeWarpAltitudeLimits;
                int top = RateIndex(tw.warpRates, (float)rates[rates.Length - 1]);
                if (limits != null && top < limits.Length) limit = limits[top];
                double alt = System.Math.Max(limit * 1.1, body.atmosphereDepth * 1.5);
                world.StopHold();
                double ut = Planetarium.GetUniversalTime(), sma = body.Radius + alt;
                // GF-PKG-3 item 2: the orbit set's frames are the probe's own work
                // check F4: the mark cleared also when the coroutine is left early
                try
                {
                    // GF-PKG-4 item 2: the mark with its lead before the orbit set
                    foreach (ProbeWait w in BeginProbeWork()) yield return w;
                    FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, 0.0, sma, S0Follow.OrbitInclinationDeg, 0.0, 0.0, 0.0, ut);
                    yield return ProbeWait.Seconds(5.0);
                }
                finally
                {
                    MarkProbeWork(false);
                }
                Emit(p + "orbit_alt_km", alt / 1000.0);
                world.UseFreeCamera();
                world.SetCameraDistance(S0Views.CameraDistanceM);
                world.CameraPitch = (float)(30.0 * System.Math.PI / 180.0);
                // check F2: the pass's own camera heading, put back after every rate's lit-side pictures (like-for-like fps windows)
                float heading0 = world.CameraHeading;
                yield return ProbeWait.Seconds(1.0);
                tw.Mode = TimeWarp.Modes.HIGH;
                foreach (double rate in rates)
                {
                    string q = p + "x" + rate.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + ".";
                    Vessel v = GameGlobals.ActiveVessel;
                    int idx = System.Math.Min(RateIndex(tw.warpRates, (float)rate), v != null ? tw.GetMaxRateForAltitude(v.altitude, body) : 0);
                    // GF-PKG-4 code check F5: the rate set is the probe's own work (lead mark, cleared once the rate is reached)
                    foreach (ProbeWait w in BeginProbeWork()) yield return w;
                    TimeWarp.SetRate(idx, true, false);
                    foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate, 6.0)) yield return w;
                    MarkProbeWork(false);
                    Emit(q + "rate", TimeWarp.CurrentRate);
                    double w0 = S0FieldHost.GeneratorWorkerMsTotal;
                    int bakes0 = S0FieldHost.ChainBakes;
                    // D-GF-28: the clock's rows over this rate's window
                    FieldChainClock clock = S0FieldHost.ChainClock;
                    int swaps0 = clock != null ? clock.Swaps : 0, jumps0 = clock != null ? clock.Jumps : 0, lost0 = S0FieldHost.ChainSourceLost;
                    if (clock != null) clock.ResetRows();
                    double lagMax = 0.0;
                    int f0 = Time.frameCount;
                    var list = new List<G0Window>();
                    sampler.BeginWindow();
                    double end = Time.realtimeSinceStartup + S0Cells.WarpWindowSeconds;
                    while (Time.realtimeSinceStartup < end)
                    {
                        yield return ProbeWait.Frames(1);
                        if (!double.IsNaN(S0FieldHost.ChainShownLagS)) lagMax = System.Math.Max(lagMax, S0FieldHost.ChainShownLagS);
                    }
                    list.Add(sampler.EndWindow());
                    int frames = System.Math.Max(1, Time.frameCount - f0);
                    BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                    Summary(q + "frame", frame);
                    Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                    FrameTail(q, list);
                    Segments(q, list);
                    Emit(q + "worker_ms_per_frame", (S0FieldHost.GeneratorWorkerMsTotal - w0) / frames);
                    // GPF-1 (D-GF-28): the smoothness rows of the CPU applies and the W-state blend (smooth.applies, apply_jump_max,
                    // blended_applies, apply_total_max, blend_refused, blend_hold_frames) are gone with the feed and the coarse cube. The
                    // chain's rows instead: bakes and swaps in this rate's window (the shown weather moved on), jumps (a swap shown as it landed:
                    // a step; 0 in a steady rate), the largest weight step in one frame (the mix spread over >= 1 / that frames), the shown
                    // UT's largest lag behind the weather UT (s game), the bake's expected time (s game), bakes dropped for a rewritten source
                    Emit(q + "smooth.chain_bakes", S0FieldHost.ChainBakes - bakes0);
                    Emit(q + "smooth.chain_swaps", clock != null ? clock.Swaps - swaps0 : double.NaN);
                    Emit(q + "smooth.chain_jumps", clock != null ? clock.Jumps - jumps0 : double.NaN);
                    Emit(q + "smooth.max_step_w", clock != null ? clock.MaxStepW : double.NaN);
                    // D-GF-31: the shortest cross-fade in frames (the span between two mixed fronts over the game seconds of a mean frame);
                    // max_step_w follows the frame's own length (a hitch frame moves the weather by its time) and is a record
                    // (GPF-1-CODE-CHECK F6: at the clock's catch-up speed, the shortest a span can be crossed)
                    double gamePerFrame = FieldChainClock.CatchUp * TimeWarp.CurrentRate * frame.Mean / 1000.0;
                    Emit(q + "smooth.min_window_frames", clock != null && !double.IsInfinity(clock.MinSpanS) && gamePerFrame > 0.0
                        ? clock.MinSpanS / gamePerFrame : double.NaN);
                    // the last bake's window (s game): max(MinWindowS, bake time x Margin, the pace span of 40 frames of motion; GF-BUGS-4)
                    Emit(q + "smooth.window_s", clock != null ? clock.WindowS : double.NaN);
                    Emit(q + "smooth.shown_lag_s_max", lagMax);
                    Emit(q + "smooth.bake_game_s", S0FieldHost.ChainBakeGameS);
                    Emit(q + "smooth.source_lost", S0FieldHost.ChainSourceLost - lost0);
                    Row(q + "field_input", S0FieldHost.FieldInput ?? "");
                    // GF-BUGS-1 item 1: the warp tier on the game path (states built since its start, the stride, the chain on it)
                    Emit(q + "warp_tier.states", S0FieldHost.WarpTierStates);
                    Emit(q + "warp_tier.stride_s", S0FieldHost.WarpTierStrideS);
                    Emit(q + "warp_tier.field_reads", S0FieldHost.ChainReadsWarpTier ? 1.0 : 0.0);
                    Row(q + "warp_tier.status", S0FieldHost.WarpTierStatus ?? "");
                    // GPF-1 Done VRAM row with the tier bound (from 1 000x, class W)
                    VramRows(q);
                    // GF-PKG-3 item 3 (k20b 20261219-035147: every x<rate> and _midblend picture showed only sky): the pictures from the
                    // body's lit side, after a settle for the reconstruction; the fps window above keeps the pass's own camera.
                    // GF-PKG-4 item 3 (k20b 20261219-062040: x100000 picture_sun_elevation_deg 8.2, bar 30): the flight camera's aim was an
                    // offset about the pod, laid in the camera's frame of reference of the LAST LateUpdate (FlightCamera.SetCamCoordsFromPosition:
                    // Inverse(frameOfReference); FREE mode's frame is the surface north at the pod, FlightGlobals.GetFoR(SRF_NORTH)), and the
                    // pivot is the pod; at 100 000x the pod runs a large share of its orbit per frame (period / 100 000 is a few frames), so
                    // both had moved by the render. The pictures now come from the MAP VIEW: the planetarium camera targeted on the body itself
                    // (no pod in the aim), on the star's side at LitSideRadii body radii (AimMapAtLitSide every frame: the star's direction
                    // turns ~4 deg/s at 100 000x on Kerbin's year), the same field drawn by the map path (GF4; row picture_map_frame)
                    PlanetariumCamera pc0 = PlanetariumCamera.fetch;
                    MapObject target0 = pc0 != null ? pc0.target : null;
                    string label = "x" + rate.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                    // the settle counts from here (the entry's frames run inside it; S0Cells.WarpPassSeconds)
                    double settleEnd = Time.realtimeSinceStartup + S0Cells.WarpAimSettleSeconds;
                    try
                    {
                        // the map view's entry is the probe's own work (GF-PKG-4 item 2: the mark with its lead)
                        foreach (ProbeWait w in BeginProbeWork()) yield return w;
                        MapView.EnterMapView();
                        yield return ProbeWait.Frames(2);
                        if (PlanetariumCamera.fetch != null)
                        {
                            PlanetariumCamera.fetch.SetTarget(body);
                            yield return ProbeWait.Frames(2);
                            PlanetariumCamera.fetch.SetDistance((float)(S0Cells.LitSideRadii * body.Radius / GameGlobals.ScaledFactor));
                        }
                        MarkProbeWork(false);
                        while (Time.realtimeSinceStartup < settleEnd)
                        {
                            AimMapAtLitSide();
                            yield return ProbeWait.Frames(1);
                        }
                        AimMapAtLitSide();
                        // gf-pkg-6 item 2: the old read (the tick's sub-camera point; wrong at 100 000x, S0FieldHost.PictureCentreRow) as
                        // information beside the row of what the picture shows
                        Emit(q + "sub_camera_sun_tick_deg", MapSunElevationDeg());
                        Emit(q + "picture_map_frame", S0FieldHost.MapFrame ? 1.0 : 0.0);
                        foreach (ProbeWait w in Picture(p, label, AimMapAtLitSide)) yield return w;
                        PictureSunRows(q);
                        // GPF-1 Done "warp mid-blend pictures (one pattern)" (D-GF-28: the shown pair mixes two fronts, a cross-fade of
                        // covers as the W-state blend was): one picture at mid-mix (weight .4-.6, waited for at most MidBlendWaitSeconds) to
                        // look for ghosting or a cloud-amount dip
                        double midEnd = Time.realtimeSinceStartup + S0Cells.MidBlendWaitSeconds;
                        while (Time.realtimeSinceStartup < midEnd && !(S0FieldHost.ChainShownW >= 0.4 && S0FieldHost.ChainShownW <= 0.6))
                        {
                            AimMapAtLitSide();
                            yield return ProbeWait.Frames(1);
                        }
                        Emit(q + "smooth.midblend_w", S0FieldHost.ChainShownW);
                        foreach (ProbeWait w in Picture(p, label + "_midblend", AimMapAtLitSide)) yield return w;
                        // the map view's exit: the probe's own work as well
                        foreach (ProbeWait w in BeginProbeWork()) yield return w;
                        if (PlanetariumCamera.fetch != null && target0 != null) PlanetariumCamera.fetch.SetTarget(target0);
                        MapView.ExitMapView();
                        yield return ProbeWait.Frames(2);
                    }
                    finally
                    {
                        // a coroutine left early: the map view closed and its target back
                        if (MapView.MapIsEnabled)
                        {
                            if (PlanetariumCamera.fetch != null && target0 != null) PlanetariumCamera.fetch.SetTarget(target0);
                            MapView.ExitMapView();
                        }
                        MarkProbeWork(false);
                    }
                    world.SetCameraDistance(S0Views.CameraDistanceM);
                    world.CameraPitch = (float)(30.0 * System.Math.PI / 180.0);
                    world.CameraHeading = heading0;
                }
                // GF-PKG-4 item 2 (k20 20261219-032136 #37: the warp exit's unpack, 104 ms): the warp's end is the probe's own work, marked
                // with its lead before the rate drops
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                TimeWarp.SetRate(0, true, false);
                yield return ProbeWait.Seconds(1.0);
            }
            finally
            {
                if (TimeWarp.fetch != null)
                {
                    TimeWarp.SetRate(0, true, false);
                    TimeWarp.fetch.Mode = mode;
                }
                MarkProbeWork(false);
            }
        }


        // GF-BUGS-1 item 3 THE PLANET'S REALISED COVER (k20b 20261219-005257 V8: a few cloud patches on a planet whose generator cover is
        // ~0.64): the last drawn frame's accumulated cloud opacity (FieldHostRenderer.AccumulatedColour .a) read back over the home body's
        // disc (its centre and angular radius on Camera 00, shrunk to 0.98 of the radius off the limb): the mean opacity and the share of
        // disc pixels with opacity >= 0.5. NaN rows when nothing could be read. GPF-1 (D-GF-28): THE DRAWABLE REFERENCE from the weather
        // chain: level 0 of the shown cover read back once (FieldChainRead.CoverAt, the field's level-0 read) at every 2nd pixel's ray point
        // at the layers' middle height, Cu and deck as a union 1 - (1 - Cu)(1 - deck); the coarse cube's loss classes inside / beyond the
        // chart are retired with the cube (the chain has no chart edge).
        private const double PlanetDiscShare = 0.98;

        private IEnumerable<ProbeWait> PlanetCover(string q, Camera mapCam = null, bool twinCell = false)
        {
            // GF-PKG-4 item 1: the lift the shell-wide bound reaches above the flat top (the cause fix: it was 0, the flat top)
            Emit(q + "planet.wide_bound_lift_m", S0FieldHost.WideBoundLiftM);
            RenderTexture rt = S0FieldHost.AccumulatedColour;
            // D-GF-43: the map phase reads with the map's own camera (the renderer is attached to it); its rays are built in scaled space
            // and their origin taken back to world metres below, as the host's pose does (GameGlobals.ScaledToWorld)
            Camera cam = mapCam != null ? mapCam : FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            CelestialBody body = GameGlobals.HomeBody;
            double mean = double.NaN, share = double.NaN;
            int pixels = 0;
            double hard = 0.0, pairs = 0.0;
            // gf-pkg-6 (D-GF-6 (2)): the inner (nadir) ring of the disc, FieldHostFrame.DiscInnerShare of its radius: its realised opacity
            double innerRe = 0.0, innerN = 0.0;
            // D-GF-28: the drawable cover on the sampled pixels (all / inner ring) and their realised opacity
            double drSum = 0.0, reSum = 0.0, drN = 0.0, innerDr = 0.0, innerRe2 = 0.0, innerN2 = 0.0;
            double innerCu = 0.0, innerDeck = 0.0, innerSum = 0.0, innerTotal = 0.0;
            // D-GF-88: the field's own opacity on the inner ring (TwinRun): the V8 cells (twinCell; the nadir ring's rays are short, ~5
            // queries each) in the states that draw the weather chain over the whole shell
            bool twinWanted = twinCell && S0FieldHost.FarLevel;
            TwinReads twinReads = null;
            string twinState = twinWanted ? "not run: no accumulation, camera or body" : "not run: the state does not draw the far level";
            double twin = double.NaN;
            ushort[] chain0 = null;
            int chainN = S0FieldHost.ShownChainN;
            RenderTexture chainTex = S0FieldHost.ShownChainCover;
            DensityField.Host.BodyFrame frame = S0FieldHost.LastBody;
            if (chainTex != null && frame != null)
            {
                int s = ReDefinition.Atmospheres.DensityField.Chain.FieldChainBake.Size(chainN);
                UnityEngine.Rendering.AsyncGPUReadbackRequest cr = UnityEngine.Rendering.AsyncGPUReadback.Request(chainTex, 0, 0, s, 0, s, 0, 6,
                    TextureFormat.RGBAHalf);
                double untilC = Time.realtimeSinceStartup + 5.0;
                while (!cr.done && Time.realtimeSinceStartup < untilC) yield return ProbeWait.Frames(1);
                if (cr.done && !cr.hasError)
                {
                    int per = s * s * 4;
                    chain0 = new ushort[6 * per];
                    for (int f = 0; f < 6; f++) Unity.Collections.NativeArray<ushort>.Copy(cr.GetData<ushort>(f), 0, chain0, f * per, per);
                }
            }
            if (rt != null && cam != null && body != null)
            {
                // the body in the camera's own space (scaled space for the map camera)
                Vector3d bodyCam = mapCam != null ? ScaledSpace.LocalToScaledSpace(body.position) : body.position;
                double radiusCam = mapCam != null ? body.Radius / GameGlobals.ScaledFactor : body.Radius;
                Vector3 c = cam.WorldToScreenPoint(bodyCam);
                double dist = Vector3d.Distance(bodyCam, cam.transform.position);
                double ang = System.Math.Asin(System.Math.Min(1.0, radiusCam / dist));
                double rPx = System.Math.Tan(ang) / System.Math.Tan(0.5 * cam.fieldOfView * System.Math.PI / 180.0) * 0.5 * cam.pixelHeight * PlanetDiscShare;
                double sx = rt.width / (double)System.Math.Max(1, cam.pixelWidth), sy = rt.height / (double)System.Math.Max(1, cam.pixelHeight);
                UnityEngine.Rendering.AsyncGPUReadbackRequest req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt);
                // D-GF-88: the twin's inputs as the renderer bound them for the frame whose accumulation is read: snapshot and a GPU copy of
                // the shown chain in this frame; their readbacks only after the accumulation's is in (k20v8 20261221-140419: a failed twin
                // readback in the same frame took the accumulation's with it)
                if (twinWanted) twinReads = TwinSnapshot(out twinState);
                double until = Time.realtimeSinceStartup + 5.0;
                while (!req.done && Time.realtimeSinceStartup < until) yield return ProbeWait.Frames(1);
                if (req.done && !req.hasError && c.z > 0f)
                {
                    Unity.Collections.NativeArray<ushort> data = req.GetData<ushort>();
                    double sum = 0.0;
                    int over = 0;
                    for (int y = 0; y < rt.height; y++)
                    {
                        double dy = (y + 0.5) / sy - c.y;
                        for (int x = 0; x < rt.width; x++)
                        {
                            double dx = (x + 0.5) / sx - c.x;
                            if (dx * dx + dy * dy > rPx * rPx) continue;
                            float a = Alpha(data, rt.width, x, y);
                            sum += a;
                            if (a >= 0.5f) over++;
                            pixels++;
                            // hard edges: right and upper neighbour pairs with an opacity step > 0.5 among the pairs with any cloud
                            if (x + 1 < rt.width && y + 1 < rt.height)
                            {
                                float ar = Alpha(data, rt.width, x + 1, y), au = Alpha(data, rt.width, x, y + 1);
                                if (Mathf.Max(a, ar) > 0.05f)
                                {
                                    pairs++;
                                    if (Mathf.Abs(a - ar) > 0.5f) hard++;
                                }
                                if (Mathf.Max(a, au) > 0.05f)
                                {
                                    pairs++;
                                    if (Mathf.Abs(a - au) > 0.5f) hard++;
                                }
                            }
                            bool inner = dx * dx + dy * dy <= FieldHostFrame.DiscInnerShare * FieldHostFrame.DiscInnerShare * rPx * rPx;
                            if (inner)
                            {
                                innerRe += a;
                                innerN++;
                            }
                            // D-GF-28: every 2nd pixel per axis: the drawable cover at the ray's point at the layers' middle height
                            if (chain0 != null && (x & 1) == 0 && (y & 1) == 0)
                            {
                                Ray ray = cam.ScreenPointToRay(new Vector3((float)((x + 0.5) / sx), (float)((y + 0.5) / sy), 0f));
                                Vector3d rayOrigin = new Vector3d(ray.origin.x, ray.origin.y, ray.origin.z);
                                if (mapCam != null) rayOrigin = GameGlobals.ScaledToWorld(ray.origin);
                                Vector3d o = rayOrigin - body.position;
                                Vector3d d = new Vector3d(ray.direction.x, ray.direction.y, ray.direction.z).normalized;
                                double rr = body.Radius + S0FieldHost.LayerMidM, bq = Vector3d.Dot(o, d), cq = o.sqrMagnitude - rr * rr, disc2 = bq * bq - cq;
                                if (disc2 >= 0.0)
                                {
                                    Vector3d hit = o + d * (-bq - System.Math.Sqrt(disc2)) + body.position;
                                    Double3 bd = frame.Point(new Double3(hit.x, hit.y, hit.z)).Normalized;
                                    float cu, deck, total;
                                    // the L0 frame: x lat 0 / lon 0, y the north pole, z lat 0 / lon 90 E = body (X, Z, Y)
                                    ReDefinition.Atmospheres.DensityField.Chain.FieldChainRead.CoverAt(chain0, chainN, bd.X, bd.Z, bd.Y, out cu, out deck,
                                        out total);
                                    double u = 1.0 - (1.0 - cu) * (1.0 - deck);
                                    drSum += u;
                                    reSum += a;
                                    drN++;
                                    if (inner)
                                    {
                                        innerDr += u;
                                        innerRe2 += a;
                                        innerN2++;
                                        // D-GF-31 V8 diagnosis: the two covers, their disjoint sum and the generator's total cover
                                        innerCu += cu;
                                        innerDeck += deck;
                                        innerSum += System.Math.Min(1.0, cu + deck);
                                        innerTotal += total;
                                    }
                                }
                            }
                        }
                    }
                    if (pixels > 0)
                    {
                        mean = sum / pixels;
                        share = over / (double)pixels;
                    }
                    // D-GF-88: the twin's ring (the probe's ring: centre c, DiscInnerShare of rPx, in the probe camera's pixels)
                    if (twinReads != null)
                    {
                        twinReads.Cx = c.x;
                        twinReads.Cy = c.y;
                        twinReads.RPx = FieldHostFrame.DiscInnerShare * rPx;
                        twinReads.Cam = cam;
                    }
                }
                else if (twinReads != null)
                {
                    twinState = "not run: the accumulation's readback failed or the body is behind the camera";
                    ReleaseTwinCopies(twinReads);
                }
            }
            // D-GF-88: the twin after the accumulation's rows are in hand; its own readbacks (from the copies), its errors only in twin_state
            if (twinReads != null && twinReads.Cam != null)
            {
                try
                {
                    twinReads.RequestReads();
                    double untilT = Time.realtimeSinceStartup + 5.0;
                    while (!twinReads.Done && Time.realtimeSinceStartup < untilT) yield return ProbeWait.Frames(1);
                    twinReads.ReadMs = (Time.realtimeSinceStartup - twinReads.T0) * 1000.0;
                    string why = TwinPrepare(twinReads);
                    if (why == null)
                    {
                        // the terrain chain (CPU, from P11's rasters as the host built it) and the lift pass on a worker
                        System.Threading.Tasks.Task<string> lift = TwinLiftTask(twinReads);
                        double untilL = Time.realtimeSinceStartup + TwinLiftLimitS;
                        while (lift != null && !lift.IsCompleted && Time.realtimeSinceStartup < untilL) yield return ProbeWait.Frames(1);
                        if (lift != null && !lift.IsCompleted) why = "not run: the twin's terrain / lift build did not finish within " + TwinLiftLimitS + " s";
                        else if (lift != null && lift.IsFaulted) why = "not run: the twin's terrain / lift build threw " + lift.Exception.GetBaseException().Message;
                        else if (lift != null && lift.Result != null) why = lift.Result;
                    }
                    twinState = why ?? TwinMarch(twinReads, out twin);
                }
                finally
                {
                    ReleaseTwinCopies(twinReads);
                }
                // V8-TWIN-CHECK F1: the readbacks' and the march's garbage collected here, after the state's timed window, not in a later one
                long g0 = System.Diagnostics.Stopwatch.GetTimestamp();
                System.GC.Collect();
                twinReads.GcMs = (System.Diagnostics.Stopwatch.GetTimestamp() - g0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            Emit(q + "planet.disc_pixels", pixels);
            Emit(q + "planet.realised_mean_opacity", mean);
            Emit(q + "planet.realised_share_a50", share);
            Emit(q + "planet.hard_edge_share", pairs > 0 ? hard / pairs : double.NaN);
            Emit(q + "planet.inner.pixels", innerN);
            Emit(q + "planet.inner.realised", innerN > 0 ? innerRe / innerN : double.NaN);
            // D-GF-28: the drawable reference (the chain's shown cover) on the sampled pixels; the V8 bar is the inner ring's
            double drawable = drN > 0 ? drSum / drN : double.NaN, realisedSampled = drN > 0 ? reSum / drN : double.NaN;
            Emit(q + "planet.drawable_disc", drawable);
            Emit(q + "planet.realised_disc_sampled", realisedSampled);
            Emit(q + "planet.realised_minus_drawable_abs", System.Math.Abs(realisedSampled - drawable));
            Emit(q + "planet.inner.drawable", innerN2 > 0 ? innerDr / innerN2 : double.NaN);
            Emit(q + "planet.inner.realised_minus_drawable_abs", innerN2 > 0 ? System.Math.Abs(innerRe2 - innerDr) / innerN2 : double.NaN);
            // D-GF-31 V8 diagnosis (records): the inner ring's Cu and deck covers, their disjoint sum min(1, cu + deck) (the union bound when
            // the two types lie side by side) and the generator's total cover (chain channel z)
            Emit(q + "planet.inner.cu", innerN2 > 0 ? innerCu / innerN2 : double.NaN);
            Emit(q + "planet.inner.deck", innerN2 > 0 ? innerDeck / innerN2 : double.NaN);
            Emit(q + "planet.inner.disjoint_sum", innerN2 > 0 ? innerSum / innerN2 : double.NaN);
            Emit(q + "planet.inner.total_cover", innerN2 > 0 ? innerTotal / innerN2 : double.NaN);
            // D-GF-88: the field's own opacity on the inner ring (the CPU twin of the drawn frame) - the V8 bar's reference; drawable (the
            // opaque random-overlap union of the covers) stays a record beside it
            double innerRealised = innerN > 0 ? innerRe / innerN : double.NaN, innerDrawable = innerN2 > 0 ? innerDr / innerN2 : double.NaN;
            if (twinCell)
            {
                Row(q + "planet.inner.twin_state", twinState);
                Emit(q + "planet.inner.twin", twin);
                Emit(q + "planet.inner.realised_minus_twin_abs", System.Math.Abs(innerRealised - twin));
                Emit(q + "planet.inner.twin_minus_drawable", twin - innerDrawable);
            }
            if (twinReads != null)
            {
                Emit(q + "planet.inner.twin_rays", TwinRays);
                Emit(q + "planet.inner.twin_queries_per_ray", twinReads.Counts.Samples / (double)TwinRays);
                Emit(q + "planet.inner.twin_cap_hits", twinReads.Counts.CapHits);
                Emit(q + "planet.inner.twin_terrain", twinReads.In.Terrain != null ? 1.0 : 0.0);
                Emit(q + "planet.inner.twin_frame_lag", twinReads.RequestFrame - twinReads.In.FrameCount);
                Emit(q + "planet.inner.twin_read_ms", twinReads.ReadMs);
                Emit(q + "planet.inner.twin_build_ms", twinReads.BuildMs);
                Emit(q + "planet.inner.twin_lift_ms", twinReads.LiftMs);
                Emit(q + "planet.inner.twin_lift_max_m", twinReads.LiftMaxM);
                Emit(q + "planet.inner.twin_drawn_lift_max_m", twinReads.In.LiftMaxM);
                Emit(q + "planet.inner.twin_march_ms", twinReads.MarchMs);
                Emit(q + "planet.inner.twin_gc_ms", twinReads.GcMs);
            }
            // GF-PKG-3 item 1 (diagnosis; states with the march's diagnostic outputs): the march's own lattice samples over the same disc
            // BEFORE the reconstruction (their mean opacity against realised_mean_opacity splits the loss into march and reconstruction),
            // and the march stats of those rays: the share that hit N_max (the remainder integrated in the cap's samples), the mean field
            // queries per ray, the mean entries
            if (FieldHostRenderer.DiagnosticOutputs && rt != null && cam != null && body != null)
            {
                foreach (ProbeWait w in LatticeRows(q, cam, body, rt)) yield return w;
            }
        }

        // D-GF-88 THE IN-GAME TWIN OF THE FIELD'S OPACITY ON THE INNER RING (weather player gf-v8c, v8c-ab da4e9e54: the GPU lattice equals the
        // CPU twin FieldRayMarch.Pixel within .001, the reconstruction loses <= .004, while drawable 1 - (1 - cu)(1 - deck) assumes opaque
        // layers with random overlap and stands up to .04 above the field's own opacity at Cu .321 + deck .060). The inputs are the ones the
        // renderer bound for the drawn frame (S0FieldHost.LastDrawn). The weather chain's shown cover / height (RGBAHalf) are copied on the GPU
        // in that frame (Graphics.CopyTexture into probe-owned targets) and read back from the copies only after the accumulation's readback
        // is in, straight into a reused CPU chain (FieldChainRead.Blank). With the terrain on: the terrain chain rebuilt on the CPU from P11's
        // rasters exactly as the host built and uploaded it (FieldTerrainChain.FromRasters; bit for bit by construction) and the lift max
        // chain by the lift pass's CPU twin on the twin's own chain at the drawn H_b (BakeLift; a bound for that chain), both on a worker,
        // and an identity vertical map at the drawn H_b (the GPU's _FsTerrainInfo; terrain off: no vertical map, as the shader's vertOn
        // false). k20v8 20261221-140419: the RG16F textures (terrain, lift) cannot be read back on this platform ("'R16G16_SFloat' doesn't
        // support ReadPixels usage"), so the twin reads none. The frame's camera, constants and place; the CPU field (tables) at the drawn
        // frame's advection UT (DrawnInputs.RenderUt). TwinRays rays as gf-v8c (FieldRayMarch.RingOpacity, seed TwinSeed) over the probe's
        // own inner ring, on the main thread AFTER the state's timed window (the field's weather, vertical map and advection UT are swapped
        // for the march and put back in the same call, so no frame sees them), then a GC.Collect there; its ms are rows. Every twin failure
        // lands in twin_state only.
        internal const int TwinRays = 1500, TwinSeed = 23;
        internal const double TwinLiftLimitS = 10.0;

        private sealed class TwinReads
        {
            internal readonly S0FieldHost.DrawnInputs In = new S0FieldHost.DrawnInputs();
            // the probe-owned GPU copies of the shown cover / height (the drawn frame's) and their readbacks
            internal RenderTexture CoverCopy, HeightCopy;
            internal UnityEngine.Rendering.AsyncGPUReadbackRequest[] Cover, Height;
            internal readonly FieldRayMarch.Counts Counts = new FieldRayMarch.Counts();
            internal double T0, ReadMs = double.NaN, BuildMs = double.NaN, LiftMs = double.NaN, MarchMs = double.NaN, GcMs = double.NaN;
            internal double LiftMaxM = double.NaN;
            internal int RequestFrame;
            // the ring in the probe camera's pixels (set once the accumulation is read)
            internal double Cx, Cy, RPx;
            internal Camera Cam;
            // the worker's terrain chain (with the twin chain's lift) and the raster it was built from
            internal FieldTerrainChain TerrainChain;
            internal object TerrainRaster;

            internal void RequestReads()
            {
                int side = FieldChainBake.Size(In.ChainN);
                T0 = Time.realtimeSinceStartup;
                Cover = RequestLevels(CoverCopy, side, TextureFormat.RGBAHalf);
                Height = RequestLevels(HeightCopy, side, TextureFormat.RGBAHalf);
            }

            internal bool Done { get { return AllDone(Cover) && AllDone(Height); } }
            internal bool Error { get { return AnyError(Cover) || AnyError(Height); } }

            private static bool AllDone(UnityEngine.Rendering.AsyncGPUReadbackRequest[] r)
            {
                if (r == null) return true;
                for (int i = 0; i < r.Length; i++)
                    if (!r[i].done) return false;
                return true;
            }

            private static bool AnyError(UnityEngine.Rendering.AsyncGPUReadbackRequest[] r)
            {
                if (r == null) return false;
                for (int i = 0; i < r.Length; i++)
                    if (r[i].done && r[i].hasError) return true;
                return false;
            }
        }

        // the drawn frame's inputs copied and the shown cover / height copied on the GPU in this frame; null with the reason when a part is
        // missing or the copy fails
        private static TwinReads TwinSnapshot(out string state)
        {
            S0FieldHost.DrawnInputs d = S0FieldHost.LastDrawn;
            if (d.Frame == null || d.Place == null || d.Field == null || d.Field.Types.Length < 2)
            {
                state = "not run: no drawn frame";
                return null;
            }
            if (d.Cover == null || d.Height == null || d.ChainN <= 0)
            {
                state = "not run: the renderer drew without the weather chain";
                return null;
            }
            var t = new TwinReads { T0 = Time.realtimeSinceStartup, RequestFrame = Time.frameCount };
            t.In.Frame = d.Frame;
            t.In.Place = d.Place;
            t.In.Field = d.Field;
            t.In.Cover = d.Cover;
            t.In.Height = d.Height;
            t.In.ChainN = d.ChainN;
            t.In.Terrain = d.Terrain;
            t.In.Lift = d.Terrain != null ? d.Lift : null;
            t.In.LiftMaxM = d.LiftMaxM;
            t.In.BlendDepthM = d.BlendDepthM;
            t.In.RenderUt = d.RenderUt;
            t.In.FrameCount = d.FrameCount;
            int side = FieldChainBake.Size(d.ChainN);
            try
            {
                t.CoverCopy = ChainCopy(d.Cover, side, "cover");
                t.HeightCopy = ChainCopy(d.Height, side, "height");
            }
            catch (System.Exception e)
            {
                ReleaseTwinCopies(t);
                state = "not run: the GPU copy of the shown chain failed: " + e.GetType().Name + ": " + e.Message;
                return null;
            }
            state = "copied";
            return t;
        }

        // a probe-owned copy of a shown chain texture (RGBAHalf, 6 slices, every level; the chain's own layout, FieldChainGpu.NewTexture)
        private static RenderTexture ChainCopy(Texture src, int side, string name)
        {
            var desc = new RenderTextureDescriptor(side, side, RenderTextureFormat.ARGBHalf, 0)
            {
                dimension = UnityEngine.Rendering.TextureDimension.Tex2DArray, volumeDepth = 6, useMipMap = true, autoGenerateMips = false,
                mipCount = FieldChainBake.Levels, sRGB = false,
            };
            var rt = new RenderTexture(desc) { name = "S0 twin chain " + name + " copy" };
            rt.Create();
            try
            {
                Graphics.CopyTexture(src, rt);
            }
            catch
            {
                rt.Release();
                Object.Destroy(rt);
                throw;
            }
            return rt;
        }

        private static void ReleaseTwinCopies(TwinReads t)
        {
            foreach (RenderTexture rt in new[] { t.CoverCopy, t.HeightCopy })
            {
                if (rt == null) continue;
                rt.Release();
                Object.Destroy(rt);
            }
            t.CoverCopy = t.HeightCopy = null;
        }

        private static UnityEngine.Rendering.AsyncGPUReadbackRequest[] RequestLevels(Texture tex, int side, TextureFormat format)
        {
            var r = new UnityEngine.Rendering.AsyncGPUReadbackRequest[FieldChainBake.Levels];
            for (int l = 0; l < r.Length; l++)
            {
                int s = side >> l;
                r[l] = UnityEngine.Rendering.AsyncGPUReadback.Request(tex, l, 0, s, 0, s, 0, 6, format);
            }
            return r;
        }

        // V8-TWIN-CHECK F1: the twin's CPU chains and identity map, kept from twin to twin (filled in place from the readbacks: no ~130 MB of
        // garbage per twin landing in later timed windows); released with the probe
        private FieldChainRead twinChain;
        private FieldTerrainChain twinTerrain;
        private object twinTerrainRaster;
        private DensityField.Terrain.FieldVerticalMap twinIdentity;
        private object twinIdentityMap;
        private float twinIdentityGroundM = float.NaN, twinIdentityHbM = float.NaN;

        // the levels' readbacks copied straight into dst ([((slice * s + y) * s + x) * ch + c], 6 slices per level)
        private static void CopyLevels(UnityEngine.Rendering.AsyncGPUReadbackRequest[] r, ushort[][] dst, int side, int ch)
        {
            for (int l = 0; l < r.Length; l++)
            {
                int s = side >> l, per = s * s * ch;
                for (int f = 0; f < 6; f++) Unity.Collections.NativeArray<ushort>.Copy(r[l].GetData<ushort>(f), 0, dst[l], f * per, per);
            }
        }

        // the twin chain filled from the copies' readbacks and framed (main thread); null, or the state text of a failure
        private string TwinPrepare(TwinReads t)
        {
            if (!t.Done) return "not run: the twin's readbacks did not complete within 5 s";
            if (t.Error) return "not run: a twin readback failed";
            S0FieldHost.DrawnInputs d = t.In;
            DensityField.DensityFieldSlice f = d.Field;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int side = FieldChainBake.Size(d.ChainN);
            if (twinChain == null || twinChain.N != d.ChainN) twinChain = FieldChainRead.Blank(d.ChainN);
            CopyLevels(t.Cover, twinChain.Cover, side, 4);
            CopyLevels(t.Height, twinChain.Height, side, 4);
            twinChain.SetFrame(d.Place, f.Types[0].BaseM, f.Types[1].BaseM);
            twinChain.Ground = null;
            t.BuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return null;
        }

        // with the terrain on: the terrain chain from P11's rasters as the host built it (FieldTerrainChain.FromRasters at the chain's N; kept
        // per raster) and the lift pass's CPU twin on the twin chain at the drawn H_b, on a worker (it touches only the probe's own chains);
        // null without terrain. The task's result: null, or the state text of a failure
        private System.Threading.Tasks.Task<string> TwinLiftTask(TwinReads t)
        {
            S0FieldHost.DrawnInputs d = t.In;
            if (d.Terrain == null) return null;
            TerrainRasterModule.BodyRaster listed = TerrainRasterModule.StateOf(GameGlobals.HomeBody);
            BodyParameters.TerrainRaster raster = listed != null ? listed.Raster : null;
            if (raster == null || raster.Heights == null || raster.HEff == null)
                return System.Threading.Tasks.Task.Run(() => "not run: the terrain was drawn but the home raster is gone");
            int n = d.ChainN;
            FieldTerrainChain kept = twinTerrain != null && twinTerrain.N == n && ReferenceEquals(twinTerrainRaster, raster) ? twinTerrain : null;
            float[] h = raster.Heights, he = raster.HEff;
            bool ocean = raster.Ocean;
            FieldTerrainChain.LiftParams p = FieldTerrainChain.Params(d.Field.Types, d.BlendDepthM, d.BlendDepthM);
            FieldChainRead w = twinChain;
            t.TerrainRaster = raster;
            return System.Threading.Tasks.Task.Run(() =>
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                FieldTerrainChain g = kept ?? FieldTerrainChain.FromRasters(n, h, he, ocean);
                g.BakeLift(w, p);
                t.TerrainChain = g;
                t.LiftMaxM = g.LiftMaxM;
                t.LiftMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                return (string)null;
            });
        }

        // the twin over the probe's ring (scaled to the drawn camera's pixels); the state text
        private string TwinMarch(TwinReads t, out double twin)
        {
            twin = double.NaN;
            S0FieldHost.DrawnInputs d = t.In;
            DensityField.DensityFieldSlice f = d.Field;
            FieldChainRead w = twinChain;
            DensityField.Terrain.FieldVerticalMap vm = null;
            if (d.Terrain != null)
            {
                if (t.TerrainChain == null) return "not run: no terrain chain for a frame drawn with terrain";
                twinTerrain = t.TerrainChain;
                twinTerrainRaster = t.TerrainRaster;
                w.Ground = t.TerrainChain;
                if (twinIdentity == null || !ReferenceEquals(twinIdentityMap, f.Map) || twinIdentityGroundM != f.GroundM || twinIdentityHbM != d.BlendDepthM)
                {
                    twinIdentity = DensityField.Terrain.FieldVerticalMap.Identity(f.Map, f.GroundM, d.BlendDepthM);
                    twinIdentityMap = f.Map;
                    twinIdentityGroundM = f.GroundM;
                    twinIdentityHbM = d.BlendDepthM;
                }
                vm = twinIdentity;
            }
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            Camera cam = t.Cam;
            double cx = t.Cx, cy = t.Cy, rPx = t.RPx;
            MarchCamera mc = d.Frame.Camera;
            double kx = mc.Width / (double)System.Math.Max(1, cam.pixelWidth), ky = mc.Height / (double)System.Math.Max(1, cam.pixelHeight);
            DensityField.Terrain.FieldVerticalMap vm0 = f.Vertical;
            FieldChainRead w0 = f.Weather;
            double ut0 = f.AdvectionUt;
            try
            {
                // V8-TWIN-CHECK F2: the drawn frame's advection UT (the live field holds the latest frame's)
                if (!double.IsNaN(d.RenderUt)) f.SetAdvectionUt(d.RenderUt);
                // the identity map (or none) first, so SetWeather hands the twin chain to it and never to the live vertical map
                f.Vertical = vm;
                f.SetWeather(w);
                twin = FieldRayMarch.RingOpacity(f, mc, d.Place, d.Frame.Constants, cx * kx, cy * ky, rPx * ky, TwinRays, TwinSeed, t.Counts);
            }
            finally
            {
                f.Vertical = null;
                f.SetWeather(w0);
                f.Vertical = vm0;
                f.SetAdvectionUt(ut0);
            }
            t.MarchMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return "ok (" + (d.Terrain != null ? "terrain on, H_b " + d.BlendDepthM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m" : "terrain off")
                   + ", frame lag " + (t.RequestFrame - d.FrameCount).ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

        private IEnumerable<ProbeWait> LatticeRows(string q, Camera cam, CelestialBody body, RenderTexture acc)
        {
            RenderTexture lat = S0FieldHost.MarchColourLattice, st = S0FieldHost.MarchStatsLattice;
            double mean = double.NaN, cap = double.NaN, queries = double.NaN, entries = double.NaN;
            int texels = 0;
            if (lat != null && st != null)
            {
                UnityEngine.Rendering.AsyncGPUReadbackRequest rc = UnityEngine.Rendering.AsyncGPUReadback.Request(lat);
                UnityEngine.Rendering.AsyncGPUReadbackRequest rs = UnityEngine.Rendering.AsyncGPUReadback.Request(st);
                double until = Time.realtimeSinceStartup + 5.0;
                while ((!rc.done || !rs.done) && Time.realtimeSinceStartup < until) yield return ProbeWait.Frames(1);
                Vector3 c = cam.WorldToScreenPoint(body.position);
                if (rc.done && rs.done && !rc.hasError && !rs.hasError && c.z > 0f)
                {
                    double dist = Vector3d.Distance(body.position, cam.transform.position);
                    double ang = System.Math.Asin(System.Math.Min(1.0, body.Radius / dist));
                    double rPx = System.Math.Tan(ang) / System.Math.Tan(0.5 * cam.fieldOfView * System.Math.PI / 180.0) * 0.5 * cam.pixelHeight * PlanetDiscShare;
                    double sx = acc.width / (double)System.Math.Max(1, cam.pixelWidth), sy = acc.height / (double)System.Math.Max(1, cam.pixelHeight);
                    Unity.Collections.NativeArray<ushort> colour = rc.GetData<ushort>();
                    Unity.Collections.NativeArray<float> stats = rs.GetData<float>();
                    // D-GF-80: the lattice of the cell the targets were drawn with (the product's cell 4, or a compare state's)
                    int n = FieldHostFrame.ActiveCell;
                    double sa = 0.0, sc = 0.0, sq = 0.0, se = 0.0;
                    for (int j = 0; j < lat.height; j++)
                        for (int i = 0; i < lat.width; i++)
                        {
                            // the lattice texel's pixel: the middle of its n x n block (the slot of the last march is within +-n / 2 px: +-2
                            // at the product's cell 4)
                            double dx = (n * i + n / 2 + 0.5) / sx - c.x, dy = (n * j + n / 2 + 0.5) / sy - c.y;
                            if (dx * dx + dy * dy > rPx * rPx) continue;
                            sa += Alpha(colour, lat.width, i, j);
                            int k = (j * st.width + i) * 4;
                            sq += stats[k + 1];
                            sc += stats[k + 2] > 0.5f ? 1.0 : 0.0;
                            se += stats[k + 3];
                            texels++;
                        }
                    if (texels > 0)
                    {
                        mean = sa / texels;
                        cap = sc / texels;
                        queries = sq / texels;
                        entries = se / texels;
                    }
                }
            }
            Emit(q + "planet.march_disc_texels", texels);
            Emit(q + "planet.march_disc_mean_opacity", mean);
            Emit(q + "planet.march_cap_share", cap);
            Emit(q + "planet.march_queries_mean", queries);
            Emit(q + "planet.march_entries_mean", entries);
        }

        // GF4 THE MAP VIEW CELL (global-feed DESIGN 4 GF4: "the same field drawn from the map camera ... zoom map -> 300 km without change
        // at the hand-over"): the pod at the cell's place (300 km), the product's switches; three phases, each a switch settle, one segment
        // window of CompareFrames frames (fps, field segments), the screen's mean cloud opacity (the accumulation's alpha over every pixel)
        // and a picture: "flight" (the flight camera), "map" (the map view entered: the same renderer on the map camera; row map_frame 1 =
        // the last drawn frame was the map camera's), "back" (the map view left at the same pose). The hand-over rows: chart moves and
        // applies over the map phase and |opacity back - opacity flight| (the same pose, the same field).
        private IEnumerable<ProbeWait> MapViewCell(S0Cell cell, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            RestoreDefaults();
            S0FieldHost.MapViewOn = true;
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            Row(p + "place", "lat " + cell.PlaceLat.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + " lon "
                             + cell.PlaceLon.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + ", pod "
                             + cell.PlaceAltM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m");
            foreach (ProbeWait w in scenes.Place(cell.Id.Replace('.', '_'), cell.PlaceLat, cell.PlaceLon, cell.PlaceAltM, false, S0Views.CameraDistanceM,
                         cell.PlacePitchDeg, cell.PlaceHeadingDeg)) yield return w;
            MarkDraws();
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
            // D-GF-40 (k20m): after a warp pass, wait until the field reads the generator again (the catch-up after the weather jump)
            if (cell.CatchUpWaitS > 0.0)
            {
                double c0 = Time.realtimeSinceStartup;
                // check F1: wait on the SHOWN front's source (the swap), not the bake's
                foreach (ProbeWait w in scenes.WaitFor(() => !S0FieldHost.ChainReadsWarpTier && !S0FieldHost.ChainShowsWarpTier, cell.CatchUpWaitS))
                    yield return w;
                Emit(p + "catch_up_s", Time.realtimeSinceStartup - c0);
                Emit(p + "caught_up", S0FieldHost.ChainReadsWarpTier || S0FieldHost.ChainShowsWarpTier ? 0.0 : 1.0);
                MarkDraws();
                yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            }
            // D-GF-36 map-view bug (k20b 115728: screen opacity .004 flight / .011 map after the warp pass): which side is empty - the
            // generator (source, status, keyframes, the shown weather's lag behind the weather UT, the warp tier still read) or the drawing
            // (PlanetCover's drawable cover from the shown chain under the pixels against the realised opacity, in the flight phases)
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Row(p + "generator_status", S0FieldHost.GeneratorStatus ?? "");
            Emit(p + "generator_keyframes_ready", S0FieldHost.GeneratorKeyframesReady);
            Emit(p + "shown_lag_s", S0FieldHost.ChainShownLagS);
            Emit(p + "warp_tier.field_reads", S0FieldHost.ChainReadsWarpTier ? 1.0 : 0.0);
            Emit(p + "warp_tier.shown", S0FieldHost.ChainShowsWarpTier ? 1.0 : 0.0);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Emit(p + "chain_bound", S0FieldHost.ChainBound ? 1.0 : 0.0);
            // D-GF-40: the source upgrades from the warp tier back to the generator since the start
            Emit(p + "chain_tier_upgrades", S0FieldHost.ChainTierUpgrades);
            double[] opacity = new double[3];
            string[] phases = { "flight", "map", "back" };
            int moves0 = 0;
            try
            {
                for (int k = 0; k < phases.Length; k++)
                {
                    string q = p + phases[k] + ".";
                    if (k == 1)
                    {
                        moves0 = S0FieldHost.ChartMoves;
                        // GF-PKG-4 code check F5: map entry and exit are the probe's own work (lead mark, cleared after the switch time)
                        foreach (ProbeWait w in BeginProbeWork()) yield return w;
                        MapView.EnterMapView();
                        // GF-PKG-3 item 3 (k20b 20261219-035147: the map picture showed the night side, screen opacity .0024): the map camera
                        // on the star's side of its target, looking at it (AimMapAtLitSide), once the map view has its camera and again after
                        yield return ProbeWait.Frames(2);
                        AimMapAtLitSide();
                        yield return ProbeWait.Frames(2);
                        AimMapAtLitSide();
                    }
                    else if (k == 2)
                    {
                        foreach (ProbeWait w in BeginProbeWork()) yield return w;
                        MapView.ExitMapView();
                    }
                    yield return ProbeWait.Seconds(S0Cells.MapViewSwitchSeconds);
                    if (k >= 1) MarkProbeWork(false);
                    if (k == 1) Emit(q + "sub_camera_sun_tick_deg", MapSunElevationDeg());
                    Emit(q + "map_frame", S0FieldHost.MapFrame ? 1.0 : 0.0);
                    var list = new List<G0Window>();
                    foreach (ProbeWait w in SegmentWindow(list, S0Cells.CompareFrames)) yield return w;
                    Segments(q, list);
                    BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                    Summary(q + "frame", frame);
                    Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                    FrameTail(q, list);
                    var holder = new double[1];
                    foreach (ProbeWait w in ScreenOpacity(holder)) yield return w;
                    opacity[k] = holder[0];
                    Emit(q + "screen_opacity", opacity[k]);
                    // the data side under the camera of the phase (D-GF-43: the map phase with the map's camera): the drawable cover of the
                    // shown chain under the disc's pixels against the field's realised opacity there
                    foreach (ProbeWait w in PlanetCover(q, k == 1 ? GameGlobals.MapCamera : null)) yield return w;
                    if (k == 1)
                    {
                        Emit(p + "handover.chart_moves", S0FieldHost.ChartMoves - moves0);
                        // GPF-1: no applies (no swap path); constant 0
                        Emit(p + "handover.applies", 0);
                    }
                    foreach (ProbeWait w in Picture(p, phases[k])) yield return w;
                    if (k == 1) PictureSunRows(q);
                }
                Emit(p + "handover.opacity_change", System.Math.Abs(opacity[2] - opacity[0]));
            }
            finally
            {
                if (MapView.MapIsEnabled) MapView.ExitMapView();
                RestoreDefaults();
            }
        }

        // GF-PKG-3 item 4 THE TRACKING STATION CELL (global-feed DESIGN 2.4 / 4 GF4 "V9"): the tracking station loaded from the flight (the
        // probe's own work for the apply records), the planetarium camera on the home body at TrackingStationRadii body radii and on its star's
        // side (AimMapAtLitSide); the host draws there with the map view's path (S0FieldHost: no vessel, the chart at the camera's nadir).
        // Rows: in_tracking_station, ts_frame (the last drawn frame was the tracking station's), host_draws, fps and the field's segments over
        // CompareFrames frames, the frame tail, the screen's mean cloud opacity, the star's elevation under the camera, and a picture. The
        // start ends here (the off check reads rows only).
        private IEnumerable<ProbeWait> TrackingStationCell(string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            RestoreDefaults();
            world.StopHold();
            try
            {
                // GF-PKG-4 item 2: the mark with its lead before the scene change
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                foreach (ProbeWait w in scenes.ToScene(GameScenes.TRACKSTATION)) yield return w;
            }
            finally
            {
                MarkProbeWork(false);
            }
            Emit(p + "in_tracking_station", GameGlobals.InTrackingStation);
            CelestialBody home = GameGlobals.HomeBody;
            if (!GameGlobals.InTrackingStation || PlanetariumCamera.fetch == null || home == null)
            {
                Row(p + "state", "not run: " + (!GameGlobals.InTrackingStation ? "the tracking station did not load" : PlanetariumCamera.fetch == null
                    ? "no planetarium camera" : "no home body (FlightGlobals absent in the tracking station)"));
                yield break;
            }
            PlanetariumCamera.fetch.SetTarget(home);
            yield return ProbeWait.Frames(2);
            PlanetariumCamera.fetch.SetDistance((float)(S0Cells.TrackingStationRadii * home.Radius / GameGlobals.ScaledFactor));
            yield return ProbeWait.Frames(2);
            AimMapAtLitSide();
            MarkDraws();
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            AimMapAtLitSide();
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "host_draws", scenes.Waited);
            Row(p + "host_status", S0FieldHost.Status ?? "");
            Emit(p + "ts_frame", S0FieldHost.TrackingStationFrame ? 1.0 : 0.0);
            var list = new List<G0Window>();
            foreach (ProbeWait w in SegmentWindow(list, S0Cells.CompareFrames)) yield return w;
            Segments(p, list);
            BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
            Summary(p + "frame", frame);
            Emit(p + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
            FrameTail(p, list);
            var holder = new double[1];
            foreach (ProbeWait w in ScreenOpacity(holder)) yield return w;
            Emit(p + "screen_opacity", holder[0]);
            Emit(p + "sub_camera_sun_tick_deg", MapSunElevationDeg());
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            foreach (ProbeWait w in Picture(p, "ts")) yield return w;
            PictureSunRows(p);
        }

        // gf-pkg-6 item 2 WHAT THE PICTURE SHOWS: the star's elevation at the body point under the centre pixel of the frame the last capture
        // was taken in (S0FieldHost.PictureCentreRow, from that frame's PreCull pose; NaN when the host did not draw that frame) and whether
        // the centre ray hit the body (0: the limb's closest point)
        private void PictureSunRows(string q)
        {
            double hit;
            Emit(q + "picture_sun_elevation_deg", S0FieldHost.PictureCentreSunDeg(lastCaptureFrame, out hit));
            Emit(q + "picture_centre_on_body", hit);
        }

        // GF-PKG-3 item 3 THE MAP VIEW FROM THE LIT SIDE: the planetarium camera put at its present distance from its pivot (the target) on
        // the line toward the home body's star (scaled space is not rotated against the world, so the world direction serves), looking at
        // the target (PlanetariumCamera.SetCamCoordsFromPosition): the body's lit face is in view wherever the target stands
        private static void AimMapAtLitSide()
        {
            PlanetariumCamera pc = PlanetariumCamera.fetch;
            CelestialBody home = GameGlobals.HomeBody;
            CelestialBody star = GameGlobals.StarOf(home);
            if (pc == null || home == null || star == null || pc.GetPivot() == null) return;
            Vector3d toStar = (star.position - home.position).normalized;
            Vector3 pivot = pc.GetPivot().position;
            float d = Mathf.Max(pc.Distance, 1f);
            pc.SetCamCoordsFromPosition(pivot + new Vector3((float)toStar.x, (float)toStar.y, (float)toStar.z) * d);
        }

        // the star's elevation at the home body's point under the map camera (deg; the map picture's lit-side check)
        private static double MapSunElevationDeg()
        {
            Camera cam = GameGlobals.MapCamera;
            CelestialBody home = GameGlobals.HomeBody;
            CelestialBody star = GameGlobals.StarOf(home);
            if (cam == null || home == null || star == null) return double.NaN;
            Vector3d world = GameGlobals.ScaledToWorld(cam.transform.position);
            Vector3d up = (world - home.position).normalized;
            Vector3d toStar = (star.position - home.position).normalized;
            return System.Math.Asin(System.Math.Max(-1.0, System.Math.Min(1.0, Vector3d.Dot(up, toStar)))) * 180.0 / System.Math.PI;
        }

        // the last drawn frame's mean cloud opacity over the whole accumulation (NaN when it could not be read)
        private IEnumerable<ProbeWait> ScreenOpacity(double[] into)
        {
            into[0] = double.NaN;
            RenderTexture rt = S0FieldHost.AccumulatedColour;
            if (rt == null) yield break;
            UnityEngine.Rendering.AsyncGPUReadbackRequest req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt);
            double until = Time.realtimeSinceStartup + 5.0;
            while (!req.done && Time.realtimeSinceStartup < until) yield return ProbeWait.Frames(1);
            if (!req.done || req.hasError) yield break;
            Unity.Collections.NativeArray<ushort> data = req.GetData<ushort>();
            double sum = 0.0;
            for (int y = 0; y < rt.height; y++)
                for (int x = 0; x < rt.width; x++) sum += Alpha(data, rt.width, x, y);
            into[0] = sum / System.Math.Max(1, rt.width * rt.height);
        }

        private static float Alpha(Unity.Collections.NativeArray<ushort> data, int width, int x, int y)
        {
            float a = Mathf.HalfToFloat(data[(y * width + x) * 4 + 3]);
            if (!(a >= 0f)) a = 0f;
            return Mathf.Min(a, 1f);
        }

        // SAV-1 item 0 (a): the non-field frame ms per pose key (state host_off: our clouds off at the pose), for the unassigned rows
        private readonly Dictionary<string, double> nonFieldMs = new Dictionary<string, double>();
        private readonly Dictionary<string, double> nonFieldGpuMs = new Dictionary<string, double>();

        // SAV-1 item 0 (a): the pot-idle probe switch on the host's pot (BackgroundGpuPot.Idle)
        private static void SetPotIdle(bool on)
        {
            ReDefinition.Atmospheres.TimeBase.BackgroundGpuPot pot = S0FieldHost.Pot;
            if (pot != null) pot.Idle = on;
        }

        private IEnumerable<ProbeWait> SwitchCompare(S0Cell cell, S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            string[] states = cell.States ?? new[] { "off" };
            // SAV-1 item 0 (a): a cell of the non-field state alone keeps our clouds off from its start (no draw to wait for)
            bool hostOff = states.Length == 1 && states[0] == S0Cells.HostOffState;
            int frames = cell.WindowFrames > 0 ? cell.WindowFrames : S0Cells.CompareFrames;
            // SAV-1: per state (frame ms, march ms) for the kill rule
            var kill = new Dictionary<string, double[]>();
            // every state of a compare cell on the plain March kernel (the stubs' MarchStub is a plain march; no lane-compacted frames mix in);
            // SAV-1's cells keep the product's lane setting (KeepLanes: the k20 poses' kernel choice)
            int lanes = FieldHostRenderer.LaneSetting;
            try
            {
                if (!cell.KeepLanes) FieldHostRenderer.LaneSetting = (int)FieldHostRenderer.LaneMode.Off;
                ApplyState("off");
                foreach (ProbeWait w in SwitchClouds(!hostOff)) yield return w;
                if (view != null)
                {
                    foreach (ProbeWait w in PlaceView(view)) yield return w;
                }
                else if (cell.FollowPlaceId != null)
                {
                    // SAV-1: a GF1 test place with the place cells' view (S0Probe.FollowPlace), waited for its anchor while the field draws
                    S0Follow.Place place = S0Follow.ById(cell.FollowPlaceId);
                    Row(p + "place", place.Id + ": lat " + place.LatitudeDeg.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + " lon "
                                     + place.LongitudeDeg.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + ", pod "
                                     + S0Follow.ViewAltitudeM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m, look heading "
                                     + S0Follow.ViewHeadingDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " pitch "
                                     + S0Follow.ViewPitchDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " deg");
                    foreach (ProbeWait w in scenes.Place("sav_" + place.Id, place.LatitudeDeg, place.LongitudeDeg, S0Follow.ViewAltitudeM, false,
                                 S0Views.CameraDistanceM, -S0Follow.ViewPitchDeg, S0Follow.ViewHeadingDeg)) yield return w;
                    if (!hostOff)
                    {
                        double t0 = Elapsed;
                        double radius = GameGlobals.HomeBody != null ? GameGlobals.HomeBody.Radius : Sites.StubPlace.HomeRadiusM;
                        foreach (ProbeWait w in scenes.WaitFor(() => Anchored(place, radius), S0Follow.AnchorWaitSeconds)) yield return w;
                        Emit(p + "anchored", scenes.Waited);
                        Emit(p + "anchor_wait_s", Elapsed - t0);
                    }
                }
                else
                {
                    Row(p + "place", "lat " + cell.PlaceLat.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + " lon "
                                     + cell.PlaceLon.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + ", pod "
                                     + cell.PlaceAltM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m, pitch "
                                     + cell.PlacePitchDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " deg down, heading "
                                     + cell.PlaceHeadingDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
                    foreach (ProbeWait w in scenes.Place(cell.Id.Replace('.', '_'), cell.PlaceLat, cell.PlaceLon, cell.PlaceAltM, false, S0Views.CameraDistanceM,
                                 cell.PlacePitchDeg, cell.PlaceHeadingDeg)) yield return w;
                }
                if (hostOff)
                {
                    yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
                }
                else
                {
                    MarkDraws();
                    yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
                    foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
                    Emit(p + "host_draws", scenes.Waited);
                    foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
                    Emit(p + "chart_settled", scenes.Waited);
                }
                Row(p + "overcast_force", S0FieldHost.OvercastStatus ?? "");
                foreach (string s in states)
                {
                    string q = p + s + ".";
                    bool idle;
                    string batch = S0Cells.BaseState(s, out idle);
                    if (!hostOff) ApplyState(batch);
                    // SAV-1 item 0 (a): the pot idle for this state's window (only the chain's reserve runs)
                    SetPotIdle(idle);
                    S0FieldHost.ResetNanWanted = true;
                    yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                    if (batch.StartsWith("coarse", System.StringComparison.Ordinal))
                    {
                        // GPF-1: the far level is the weather chain (a baked front); the cube's rows (coarse_ready, rim_diff_mean,
                        // coarse_build_s, coarse_lift_m, build_s) are gone with the cube and the feed; the lift max chain's largest lift instead
                        foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChainBound, S0Cells.CoarseWaitSeconds)) yield return w;
                        Emit(q + "chain_bound", S0FieldHost.ChainBound ? 1 : 0);
                        Emit(q + "lift_max_m", S0FieldHost.LiftMaxM);
                    }
                    var list = new List<G0Window>();
                    foreach (ProbeWait w in SegmentWindow(list, frames)) yield return w;
                    Segments(q, list);
                    BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                    Summary(q + "frame", frame);
                    Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                    double potSpent = FrameTail(q, list);
                    Emit(q + "pot_idle", idle ? 1 : 0);
                    if (cell.PoseKey != null)
                    {
                        double march = SavSplitRows(q, cell.PoseKey, s, list, frame.Mean, potSpent);
                        kill[s] = new[] { frame.Mean, march };
                        if (cell.WorkRows)
                        {
                            lastWork = null;
                            foreach (ProbeWait w in WorkRows(q)) yield return w;
                            BandRows(q, lastWork, march);
                        }
                    }
                    // GF-BUGS-1 item 3: the whole planet's realised cover against the generator's at V8
                    if (cell.Id.StartsWith("gf3.v8", System.StringComparison.Ordinal))
                    {
                        // gf-pkg-5 item 1: the march pixels zeroed for a NaN (colour or opacity) over the state's window (reset at its switch)
                        Emit(q + "nan_pixels_sum", S0FieldHost.MarchNanPixelsSum);
                        Emit(q + "nan_pixels_max", S0FieldHost.MarchNanPixelsMax);
                        Emit(q + "nan_frames", S0FieldHost.MarchNanFrames);
                        foreach (ProbeWait w in PlanetCover(q, null, true)) yield return w;
                    }
                    if (s != S0Cells.NoPictureState)
                    {
                        foreach (ProbeWait w in Picture(p, s)) yield return w;
                    }
                }
                if (cell.PoseKey != null && !hostOff) KillRows(p, kill);
            }
            finally
            {
                RestoreDefaults();
                FieldHostRenderer.LaneSetting = lanes;
            }
        }

        // SAV-1 item 0 (a) THE SEGMENT SPLIT of a state's window: the field's segments' sum, the gaps inside the span from the first marker to
        // the last (seg.total - sum), h = 20 - frame - 0.05 (and with the pot's estimated spend taken off: rev 4 p95_base's way), and with the
        // pose's non-field frame (state host_off, earlier in the start) the UNASSIGNED ms = frame - non-field - seg.total (outside the field's
        // span) and frame - non-field - sum. A host_off state records the non-field frame. Returns the march's mean ms (NaN when host off).
        private double SavSplitRows(string q, string key, string state, List<G0Window> list, double frameMs, double potSpentMs)
        {
            // D-GF-68 (sav0 20261221-071553: unassigned_ms -0.44 .. -0.59): the host-off frame (7.1-7.8 ms, ~130 fps) is a wall-clock frame
            // not bound by the GPU, so it overstates the non-field GPU work; the GPU-only split compares the proxy's frame GPU span (on and off)
            // with the field's segments, beside the main thread's ms of both
            double gpuSpan = Pool(list, w => w.GpuBatches(g => g.SpanMs)).Mean, mainMs = Pool(list, w => w.FrameBatches(f => f.MainMs)).Mean;
            Emit(q + "gpu_span_ms", gpuSpan);
            Emit(q + "main_ms", mainMs);
            if (state == S0Cells.HostOffState)
            {
                nonFieldMs[key] = frameMs;
                nonFieldGpuMs[key] = gpuSpan;
                Emit(q + "nonfield_frame_ms", frameMs);
                Emit(q + "nonfield_gpu_span_ms", gpuSpan);
                return double.NaN;
            }
            double sum = 0.0, march = double.NaN;
            for (int k = 1; k < FieldHostRenderer.SegmentNames.Length; k++)
            {
                int kk = k;
                double m = Pool(list, w => w.SegmentBatches(kk)).Mean;
                if (!double.IsNaN(m)) sum += m;
                if (k == FieldHostRenderer.SegMarch) march = m;
            }
            double span = Pool(list, w => w.SegmentSpanBatches()).Mean;
            Emit(q + "seg.sum_ms", sum);
            Emit(q + "seg.gaps_ms", span - sum);
            Emit(q + "h_ms", S0Cells.HeadroomMs(frameMs));
            Emit(q + "h_without_pot_ms", S0Cells.HeadroomMs(frameMs - (double.IsNaN(potSpentMs) ? 0.0 : potSpentMs)));
            double nonField;
            bool known = nonFieldMs.TryGetValue(key, out nonField);
            Emit(q + "nonfield_frame_ms", known ? nonField : double.NaN);
            Emit(q + "unassigned_ms", known ? frameMs - nonField - span : double.NaN);
            Emit(q + "unassigned_vs_sum_ms", known ? frameMs - nonField - sum : double.NaN);
            // D-GF-68: the GPU-only unassigned ms (frame GPU span on - non-field GPU span - the field's segments)
            double nonFieldGpu;
            bool knownGpu = nonFieldGpuMs.TryGetValue(key, out nonFieldGpu);
            Emit(q + "nonfield_gpu_span_ms", knownGpu ? nonFieldGpu : double.NaN);
            Emit(q + "unassigned_gpu_ms", knownGpu ? gpuSpan - nonFieldGpu - sum : double.NaN);
            Emit(q + "gpu_span_minus_frame_ms", gpuSpan - frameMs);
            return march;
        }

        // SAV-1 item 0 (b) THE BAND SHARE's ms: per d_c band the march ms by its loop-iteration share (FieldWorkRows.BandMarchMs), and the
        // far bound beyond D = 100 km without and with the clear rays (P41-B / P40-D's upper bound; D-GF-66 (d) builds P41-B only on >= 0.5 ms
        // SAVED, a share of this bound)
        private void BandRows(string q, FieldWorkRows rows, double marchMs)
        {
            for (int b = 0; b < FieldWorkRows.BandNames.Length; b++)
                Emit(q + "band." + FieldWorkRows.BandNames[b] + ".march_ms_est", rows != null ? rows.BandMarchMs(b, marchMs) : double.NaN);
            Emit(q + "band.far_ms_est", rows != null ? rows.FarMarchMs(marchMs, false) : double.NaN);
            Emit(q + "band.far_with_clear_ms_est", rows != null ? rows.FarMarchMs(marchMs, true) : double.NaN);
        }

        // SAV-1 THE NET SAVING (D-GF-66 (b) / (f), D-GF-80): the product (cell 4 + V1b, its motion fix included in the measurement) against
        // the cell 3 compare switch, both with the pot idle: the march and frame saving, h of both, the kill bar KillBudgetMs + FixMs - h3 on
        // the march saving (a record now), and the merge bar's headroom h_product >= KillBudgetMs (2.67 ms) with the pot idle
        private void KillRows(string p, Dictionary<string, double[]> kill)
        {
            double[] c3, c4;
            if (!kill.TryGetValue(S0Cells.Cell3State + S0Cells.IdleSuffix, out c3) || !kill.TryGetValue("coarse" + S0Cells.IdleSuffix, out c4)) return;
            double h3 = S0Cells.HeadroomMs(c3[0]), h4 = S0Cells.HeadroomMs(c4[0]), saving = c3[1] - c4[1], bar = S0Cells.KillBarMs(h3);
            Emit(p + "kill.march_saving_ms", saving);
            Emit(p + "kill.frame_saving_ms", c3[0] - c4[0]);
            Emit(p + "kill.h3_ms", h3);
            Emit(p + "kill.h_product_ms", h4);
            Emit(p + "kill.bar_ms", bar);
            Emit(p + "kill.march_pass", saving >= bar ? 1 : 0);
            Emit(p + "kill.budget_pass", h4 >= S0Cells.KillBudgetMs ? 1 : 0);
        }
    }
}
