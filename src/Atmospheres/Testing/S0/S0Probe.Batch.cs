using System.Collections.Generic;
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
        private static void ApplyState(string state)
        {
            S0FieldHost.WideBound = state == "wide";
            S0FieldHost.CoarseLevel = state == "coarse" || state == "coarse_stubs";
            FieldHostRenderer.BudgetStubs = state == "stubs" || state == "coarse_stubs";
        }

        // the product's switches (GF-BUGS-1 item 4: the coarse level on)
        private static void RestoreDefaults()
        {
            S0FieldHost.WideBound = false;
            S0FieldHost.CoarseLevel = S0FieldHost.CoarseLevelDefault;
            FieldHostRenderer.BudgetStubs = false;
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
                FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, 0.0, sma, S0Follow.OrbitInclinationDeg, 0.0, 0.0, 0.0, ut);
                yield return ProbeWait.Seconds(5.0);
                Emit(p + "orbit_alt_km", alt / 1000.0);
                world.UseFreeCamera();
                world.SetCameraDistance(S0Views.CameraDistanceM);
                world.CameraPitch = (float)(30.0 * System.Math.PI / 180.0);
                yield return ProbeWait.Seconds(1.0);
                tw.Mode = TimeWarp.Modes.HIGH;
                foreach (double rate in S0Cells.WarpRates)
                {
                    string q = p + "x" + rate.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + ".";
                    Vessel v = GameGlobals.ActiveVessel;
                    int idx = System.Math.Min(RateIndex(tw.warpRates, (float)rate), v != null ? tw.GetMaxRateForAltitude(v.altitude, body) : 0);
                    TimeWarp.SetRate(idx, true, false);
                    foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate, 6.0)) yield return w;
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
                    Row(q + "field_input", S0FieldHost.FieldInput ?? "");
                    // GF-BUGS-1 item 1: the warp tier on the game path (states built since its start, the stride, the field on it)
                    Emit(q + "warp_tier.states", S0FieldHost.WarpTierStates);
                    Emit(q + "warp_tier.stride_s", S0FieldHost.WarpTierStrideS);
                    Emit(q + "warp_tier.field_reads", S0FieldHost.FieldReadsWarpTier ? 1.0 : 0.0);
                    // check F3: builds of the tier's states the field applied in this rate's window
                    Emit(q + "warp_tier.builds_shown", S0FieldHost.WarpTierBuildsShown - shown0);
                    Row(q + "warp_tier.status", S0FieldHost.WarpTierStatus ?? "");
                    foreach (ProbeWait w in Picture(p, "x" + rate.ToString("0", System.Globalization.CultureInfo.InvariantCulture))) yield return w;
                }
            }
            finally
            {
                if (TimeWarp.fetch != null)
                {
                    TimeWarp.SetRate(0, true, false);
                    TimeWarp.fetch.Mode = mode;
                }
            }
            yield return ProbeWait.Seconds(1.0);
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
            RenderTexture rt = S0FieldHost.AccumulatedColour;
            Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            CelestialBody body = GameGlobals.HomeBody;
            double mean = double.NaN, share = double.NaN;
            int pixels = 0;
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
                            float a = Mathf.HalfToFloat(data[(y * rt.width + x) * 4 + 3]);
                            if (!(a >= 0f)) a = 0f;
                            a = Mathf.Min(a, 1f);
                            sum += a;
                            if (a >= 0.5f) over++;
                            pixels++;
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
                    yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                    if (s.StartsWith("coarse", System.StringComparison.Ordinal))
                    {
                        // GF3: a full cube on the GPU (built with the generator's builds, uploaded over 12 frames)
                        foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.CoarseReady, S0Cells.CoarseWaitSeconds)) yield return w;
                        Emit(q + "coarse_ready", S0FieldHost.CoarseReady);
                        Emit(q + "rim_diff_mean", S0FieldHost.CoarseRimDifference);
                        Emit(q + "coarse_build_s", S0FieldHost.CoarseBuildSeconds);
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
                        foreach (ProbeWait w in PlanetCover(q)) yield return w;
                    }
                    foreach (ProbeWait w in Picture(p, s)) yield return w;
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
