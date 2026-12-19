using System.Collections.Generic;
using ReDefinition.Atmospheres.CloudRender;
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
    //   coarse  GF3: the coarse far level drawn over the whole shell (S0FieldHost.CoarseLevel, the product's draw); rows coarse_ready, rim_diff_mean
    //         (Done < 2/255), the cube's and the chart's build seconds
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
            S0FieldHost.CoarseLevel = state == "coarse" || state == "coarse_stubs" || state == "coarse_diag" || state == "coarse_fine"
                                      || state.StartsWith("coarse_t", System.StringComparison.Ordinal) || state == "coarse_sparse";
            FieldHostRenderer.BudgetStubs = state == "stubs" || state == "coarse_stubs";
            FieldHostRenderer.DiagnosticOutputs = state == "coarse_diag" || state == "coarse_fine";
            FieldHostFrame.FineSteps = state == "coarse_fine";
            // gf-pkg-5 item 4: coarse_sparse = the product (coarse level on) with the lever "fewer rays per frame" (cell 4)
            FieldHostFrame.SparseRays = state == "coarse_sparse";
        }

        // the product's switches (GF-BUGS-1 item 4: the coarse level on)
        private static void RestoreDefaults()
        {
            S0FieldHost.WideBound = false;
            S0FieldHost.CoarseLevel = S0FieldHost.CoarseLevelDefault;
            FieldHostRenderer.BudgetStubs = false;
            FieldHostRenderer.DiagnosticOutputs = false;
            FieldHostFrame.FineSteps = false;
            FieldHostFrame.SparseRays = false;
        }

        // D-OPT-1 THE TIME-WARP PASS: the pod on a circular orbit just above the body's own altitude limit of the highest rate (KSP's
        // timeWarpAltitudeLimits, x 1.1), the field drawing; per rails rate (S0Cells.WarpRates) a ramp wait and a WarpWindowSeconds window:
        // fps, frame tail (1 % low, p99), the generator's worker CPU per frame (its summed ms over the window / the frames), the field's
        // largest step at its updates (S0FieldHost.ApplyJumpMax: mean |cover change| of a same-chart apply) and the applies counted. Gate:
        // the 48 fps floor only (rows); the worker ms is recorded.
        private IEnumerable<ProbeWait> WarpPass(string p)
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
            // the product's path (GF-BUGS-1 item 4: the coarse level on by default; no extra build switch)
            S0FieldHost.CoarseBuild = false;
            RestoreDefaults();
            TimeWarp.Modes mode = tw.Mode;
            try
            {
                double limit = 0.0;
                float[] limits = body.timeWarpAltitudeLimits;
                int top = RateIndex(tw.warpRates, (float)S0Cells.WarpRates[S0Cells.WarpRates.Length - 1]);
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
                foreach (double rate in S0Cells.WarpRates)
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
                    S0FieldHost.ResetApplyJumps();
                    double w0 = S0FieldHost.GeneratorWorkerMsTotal;
                    int shown0 = S0FieldHost.WarpTierBuildsShown;
                    int f0 = Time.frameCount;
                    var list = new List<G0Window>();
                    sampler.BeginWindow();
                    double end = Time.realtimeSinceStartup + S0Cells.WarpWindowSeconds;
                    while (Time.realtimeSinceStartup < end) yield return ProbeWait.Frames(10);
                    list.Add(sampler.EndWindow());
                    int frames = System.Math.Max(1, Time.frameCount - f0);
                    BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                    Summary(q + "frame", frame);
                    Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                    FrameTail(q, list);
                    Segments(q, list);
                    Emit(q + "worker_ms_per_frame", (S0FieldHost.GeneratorWorkerMsTotal - w0) / frames);
                    Emit(q + "smooth.applies", S0FieldHost.ApplyJumpCount);
                    Emit(q + "smooth.apply_jump_max", S0FieldHost.ApplyJumpMax);
                    // GF-PKG-2 item 3: the W-state blend's rows (blended applies, their largest whole step, blends not started, swap waits)
                    Emit(q + "smooth.blended_applies", S0FieldHost.BlendedApplies);
                    Emit(q + "smooth.apply_total_max", S0FieldHost.ApplyJumpTotalMax);
                    Emit(q + "smooth.blend_refused", S0FieldHost.BlendRefused);
                    Emit(q + "smooth.blend_hold_frames", S0FieldHost.BlendHoldFrames);
                    Row(q + "field_input", S0FieldHost.FieldInput ?? "");
                    // GF-BUGS-1 item 1: the warp tier on the game path (states built since its start, the stride, the field on it)
                    Emit(q + "warp_tier.states", S0FieldHost.WarpTierStates);
                    Emit(q + "warp_tier.stride_s", S0FieldHost.WarpTierStrideS);
                    Emit(q + "warp_tier.field_reads", S0FieldHost.FieldReadsWarpTier ? 1.0 : 0.0);
                    // check F3: builds of the tier's states the field applied in this rate's window
                    Emit(q + "warp_tier.builds_shown", S0FieldHost.WarpTierBuildsShown - shown0);
                    Row(q + "warp_tier.status", S0FieldHost.WarpTierStatus ?? "");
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
                        // GF-PKG-2 check F8 (the W-state blend is a cross-fade of covers, D7 "never the average"; recorded deviation): one
                        // picture at mid-blend (weight .4-.6, waited for at most MidBlendWaitSeconds) to look for ghosting or a cloud-amount dip
                        double midEnd = Time.realtimeSinceStartup + S0Cells.MidBlendWaitSeconds;
                        while (Time.realtimeSinceStartup < midEnd && !(S0FieldHost.CoarseBlendWeight >= 0.4 && S0FieldHost.CoarseBlendWeight <= 0.6))
                        {
                            AimMapAtLitSide();
                            yield return ProbeWait.Frames(1);
                        }
                        Emit(q + "smooth.midblend_w", S0FieldHost.CoarseBlendWeight);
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
        // disc pixels with opacity >= 0.5; beside them the cube's planet rows (FieldCoarseCube.GlobalRows): the generator's I1 total cover,
        // the S0 column cover of what the field draws (Cu + deck), and the cube's Cu and deck means. NaN rows when nothing could be read.
        private const double PlanetDiscShare = 0.98;

        private IEnumerable<ProbeWait> PlanetCover(string q)
        {
            Emit(q + "planet.i1_total", S0FieldHost.CoarseGlobalI1Total);
            Emit(q + "planet.s0_cu_deck", S0FieldHost.CoarseGlobalS0);
            Emit(q + "planet.cube_cu", S0FieldHost.CoarseGlobalCu);
            Emit(q + "planet.cube_deck", S0FieldHost.CoarseGlobalDeck);
            // GF-PKG-4 item 1: the lift the shell-wide bound reaches above the flat top (the cause fix: it was 0, the flat top)
            Emit(q + "planet.wide_bound_lift_m", S0FieldHost.WideBoundLiftM);
            RenderTexture rt = S0FieldHost.AccumulatedColour;
            Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            CelestialBody body = GameGlobals.HomeBody;
            double mean = double.NaN, share = double.NaN;
            int pixels = 0;
            // GF-PKG-2 item 1: the drawable cover over the SAME disc pixels (the cube shown at the ray's point at the layers' middle height,
            // Cu and deck as a union 1 - (1 - Cu)(1 - deck)) and the loss split into four classes: inside / beyond the chart shown x a type's
            // top raised above the flat march shell's top by its base offset or not (class index: 2 beyond + 1 raised)
            var disc = new DiscSums();
            float[] vert = new float[4];
            double hard = 0.0, pairs = 0.0;
            // gf-pkg-6 (D-GF-6 (2)): the inner (nadir) ring of the disc, FieldHostFrame.DiscInnerShare of its radius: realised opacity on
            // the sampled pixels against their drawable cover (the bar's reference; the whole disc's slant rays see the field's sides)
            double innerRe = 0.0, innerDr = 0.0, innerN = 0.0;
            if (rt != null && cam != null && body != null)
            {
                Vector3 c = cam.WorldToScreenPoint(body.position);
                double dist = Vector3d.Distance(body.position, cam.transform.position);
                double ang = System.Math.Asin(System.Math.Min(1.0, body.Radius / dist));
                double rPx = System.Math.Tan(ang) / System.Math.Tan(0.5 * cam.fieldOfView * System.Math.PI / 180.0) * 0.5 * cam.pixelHeight * PlanetDiscShare;
                double sx = rt.width / (double)System.Math.Max(1, cam.pixelWidth), sy = rt.height / (double)System.Math.Max(1, cam.pixelHeight);
                UnityEngine.Rendering.AsyncGPUReadbackRequest req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt);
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
                            // every 2nd pixel per axis: the drawable cover at the ray's point at the layers' middle height
                            if ((x & 1) == 0 && (y & 1) == 0 && S0FieldHost.LastBodyValid)
                            {
                                Ray ray = cam.ScreenPointToRay(new Vector3((float)((x + 0.5) / sx), (float)((y + 0.5) / sy), 0f));
                                Vector3d o = new Vector3d(ray.origin.x, ray.origin.y, ray.origin.z) - body.position;
                                Vector3d d = new Vector3d(ray.direction.x, ray.direction.y, ray.direction.z).normalized;
                                double rr = body.Radius + S0FieldHost.LayerMidM, bq = Vector3d.Dot(o, d), cq = o.sqrMagnitude - rr * rr, disc2 = bq * bq - cq;
                                if (disc2 >= 0.0)
                                {
                                    double t = -bq - System.Math.Sqrt(disc2);
                                    Vector3d hit = o + d * t + body.position;
                                    Double3 dir = S0FieldHost.LastBody.Point(new Double3(hit.x, hit.y, hit.z)).Normalized;
                                    double cu, deck;
                                    bool inChart, raised;
                                    if (S0FieldHost.DiscPoint(dir, vert, out cu, out deck, out inChart, out raised))
                                    {
                                        double u = 1.0 - (1.0 - cu) * (1.0 - deck);
                                        disc.Add((inChart ? 0 : 2) + (raised ? 1 : 0), u, cu, deck, a);
                                        if (dx * dx + dy * dy <= FieldHostFrame.DiscInnerShare * FieldHostFrame.DiscInnerShare * rPx * rPx)
                                        {
                                            innerRe += a;
                                            innerDr += u;
                                            innerN++;
                                        }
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
                }
            }
            Emit(q + "planet.disc_pixels", pixels);
            Emit(q + "planet.realised_mean_opacity", mean);
            Emit(q + "planet.realised_share_a50", share);
            Emit(q + "planet.hard_edge_share", pairs > 0 ? hard / pairs : double.NaN);
            double drawable = disc.Drawable(-1), realisedSampled = disc.Realised(-1);
            Emit(q + "planet.drawable_disc", drawable);
            Emit(q + "planet.drawable_disc_cu", disc.Cu(-1));
            Emit(q + "planet.drawable_disc_deck", disc.Deck(-1));
            Emit(q + "planet.realised_disc_sampled", realisedSampled);
            Emit(q + "planet.realised_minus_drawable_abs", System.Math.Abs(realisedSampled - drawable));
            Emit(q + "planet.inner.pixels", innerN);
            Emit(q + "planet.inner.realised", innerN > 0 ? innerRe / innerN : double.NaN);
            Emit(q + "planet.inner.drawable", innerN > 0 ? innerDr / innerN : double.NaN);
            Emit(q + "planet.inner.realised_minus_drawable_abs", innerN > 0 ? System.Math.Abs(innerRe - innerDr) / innerN : double.NaN);
            string[] names = { "chart_flat", "chart_raised", "beyond_flat", "beyond_raised" };
            for (int c = 0; c < 4; c++)
            {
                Emit(q + "planet.class." + names[c] + ".share", disc.Share(c));
                Emit(q + "planet.class." + names[c] + ".drawable", disc.Drawable(c));
                Emit(q + "planet.class." + names[c] + ".realised", disc.Realised(c));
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
                    int n = FieldHostFrame.Cell;
                    double sa = 0.0, sc = 0.0, sq = 0.0, se = 0.0;
                    for (int j = 0; j < lat.height; j++)
                        for (int i = 0; i < lat.width; i++)
                        {
                            // the lattice texel's pixel: the middle of its Cell x Cell block (the slot of the last march is within +-1 px)
                            double dx = (n * i + 1 + 0.5) / sx - c.x, dy = (n * j + 1 + 0.5) / sy - c.y;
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
            S0FieldHost.CoarseBuild = false;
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
            double[] opacity = new double[3];
            string[] phases = { "flight", "map", "back" };
            int moves0 = 0, applies0 = 0;
            try
            {
                for (int k = 0; k < phases.Length; k++)
                {
                    string q = p + phases[k] + ".";
                    if (k == 1)
                    {
                        moves0 = S0FieldHost.ChartMoves;
                        applies0 = S0FieldHost.FieldI1Applies;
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
                    if (k == 1)
                    {
                        Emit(p + "handover.chart_moves", S0FieldHost.ChartMoves - moves0);
                        Emit(p + "handover.applies", S0FieldHost.FieldI1Applies - applies0);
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
            S0FieldHost.CoarseBuild = false;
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

        // the disc's sampled pixels per class (index -1: all): count, drawable union, Cu, deck, realised opacity
        private sealed class DiscSums
        {
            private readonly double[] n = new double[4], dr = new double[4], cu = new double[4], dk = new double[4], re = new double[4];

            internal void Add(int c, double drawable, double cuV, double deckV, double realised)
            {
                n[c]++;
                dr[c] += drawable;
                cu[c] += cuV;
                dk[c] += deckV;
                re[c] += realised;
            }

            private static double Of(double[] v, double[] cnt, int c)
            {
                double s = 0.0, k = 0.0;
                for (int i = 0; i < 4; i++)
                    if (c < 0 || c == i)
                    {
                        s += v[i];
                        k += cnt[i];
                    }
                return k > 0 ? s / k : double.NaN;
            }

            internal double Drawable(int c) { return Of(dr, n, c); }
            internal double Cu(int c) { return Of(cu, n, c); }
            internal double Deck(int c) { return Of(dk, n, c); }
            internal double Realised(int c) { return Of(re, n, c); }

            internal double Share(int c)
            {
                double all = n[0] + n[1] + n[2] + n[3];
                return all > 0 ? n[c] / all : double.NaN;
            }
        }

        private IEnumerable<ProbeWait> SwitchCompare(S0Cell cell, S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            // every state of a compare cell on the plain March kernel (the stubs' MarchStub is a plain march; no lane-compacted frames mix in)
            int lanes = FieldHostRenderer.LaneSetting;
            try
            {
                FieldHostRenderer.LaneSetting = (int)FieldHostRenderer.LaneMode.Off;
                // k20b keeps the coarse cube built with every build (S0FieldHost.CoarseBuild; the level itself only in its states)
                S0FieldHost.CoarseBuild = true;
                ApplyState("off");
                foreach (ProbeWait w in SwitchClouds(true)) yield return w;
                if (view != null)
                {
                    foreach (ProbeWait w in PlaceView(view)) yield return w;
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
                MarkDraws();
                yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
                foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
                Emit(p + "host_draws", scenes.Waited);
                foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
                Emit(p + "chart_settled", scenes.Waited);
                Row(p + "overcast_force", S0FieldHost.OvercastStatus ?? "");
                string[] states = cell.States ?? new[] { "off" };
                foreach (string s in states)
                {
                    string q = p + s + ".";
                    ApplyState(s);
                    S0FieldHost.ResetNanWanted = true;
                    yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                    if (s.StartsWith("coarse", System.StringComparison.Ordinal))
                    {
                        // GF3: a full cube on the GPU (built with the generator's builds, uploaded over 12 frames)
                        foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.CoarseReady, S0Cells.CoarseWaitSeconds)) yield return w;
                        Emit(q + "coarse_ready", S0FieldHost.CoarseReady);
                        Emit(q + "rim_diff_mean", S0FieldHost.CoarseRimDifference);
                        Emit(q + "coarse_build_s", S0FieldHost.CoarseBuildSeconds);
                        Emit(q + "coarse_lift_m", S0FieldHost.CoarseLiftM);
                        Emit(q + "build_s", S0FieldHost.FieldI1BuildSeconds);
                    }
                    var list = new List<G0Window>();
                    foreach (ProbeWait w in SegmentWindow(list, S0Cells.CompareFrames)) yield return w;
                    Segments(q, list);
                    BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                    Summary(q + "frame", frame);
                    Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                    FrameTail(q, list);
                    // GF-BUGS-1 item 3: the whole planet's realised cover against the generator's at V8
                    if (cell.Id.StartsWith("gf3.v8", System.StringComparison.Ordinal))
                    {
                        // gf-pkg-5 item 1: the march pixels zeroed for a NaN (colour or opacity) over the state's window (reset at its switch)
                        Emit(q + "nan_pixels_sum", S0FieldHost.MarchNanPixelsSum);
                        Emit(q + "nan_pixels_max", S0FieldHost.MarchNanPixelsMax);
                        Emit(q + "nan_frames", S0FieldHost.MarchNanFrames);
                        foreach (ProbeWait w in PlanetCover(q)) yield return w;
                    }
                    if (s != S0Cells.NoPictureState)
                    {
                        foreach (ProbeWait w in Picture(p, s)) yield return w;
                    }
                }
            }
            finally
            {
                RestoreDefaults();
                FieldHostRenderer.LaneSetting = lanes;
            }
        }
    }
}
