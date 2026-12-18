using System;
using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // GF1 FOLLOW, THE K20 CELLS (DECISIONS D-GF-1; global-feed DESIGN.md 4 GF1 Done as amended by DESIGN-CHECK F5-F7, F10):
    //   gf1.<place>[_overcast]  the pod at a test place (S0Follow.Places: StubPlace, the equator 90 E of the pad, 70 N, 89.5 N; 20 km, looking
    //                           28 deg down to the east), the wait until the field's chart is anchored there on the generator's I1 (the jump
    //                           resets the anchor), rows: the anchor's lat / lon and its distance from the place, the camera's chart offset
    //                           from the rect's centre, the chart's moves, THE POSITION ROW (F5: the map at the vessel's chart point against
    //                           the O3 blend at the vessel's KSP lat / lon, |diff| <= PositionTolerance), then a short segment window (fps,
    //                           field ms, frame tail) and one picture. The _overcast cells run under the one overcast force (F6).
    //   gf1.orbit               the pod on a real circular orbit at S0Follow.OrbitAltitudeM (FlightGlobals.SetShipOrbit, through StubPlace's
    //                           longitude at the ascending node), a timed leg at physics warp S0Follow.LegWarp (moves by kind, move-frame
    //                           ms, 1 % low, apply hitches), pictures just before and just after a move, and the warp row (rails warp
    //                           S0Follow.WarpRate: frames with the nadir outside the map's rect, moves made).
    internal sealed partial class S0Probe
    {
        private const double ChartSettleTimeoutS = 15.0;
        // [CLAUDE] F5's bar: 2/255 (the map's bytes) + the bilinear map between texel centres against the blend at the point (L0 bilinear
        // tolerance; the I1 fields vary over 3.7 km L0 texels)
        internal const double PositionTolerance = 2.0 / 255.0 + 0.02;

        private IEnumerable<ProbeWait> FollowPlace(S0Cell cell, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            string id = cell.Id.Substring("gf1.".Length);
            bool overcast = id.EndsWith(S0Cells.OvercastSuffix, StringComparison.Ordinal);
            if (overcast) id = id.Substring(0, id.Length - S0Cells.OvercastSuffix.Length);
            S0Follow.Place place = S0Follow.ById(id);
            Row(p + "place", place.Id + ": lat " + N(place.LatitudeDeg, "0.000000") + " lon " + N(place.LongitudeDeg, "0.000000") + ", pod "
                             + N(S0Follow.ViewAltitudeM, "0") + " m, look heading " + N(S0Follow.ViewHeadingDeg, "0") + " pitch " + N(S0Follow.ViewPitchDeg, "0")
                             + " deg; " + (overcast ? "under the overcast force" : "natural weather"));
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in scenes.Place("gf1_" + place.Id, place.LatitudeDeg, place.LongitudeDeg, S0Follow.ViewAltitudeM, false, S0Views.CameraDistanceM,
                         -S0Follow.ViewPitchDeg, S0Follow.ViewHeadingDeg)) yield return w;
            double t0 = Elapsed;
            double radius = GameGlobals.HomeBody != null ? GameGlobals.HomeBody.Radius : StubPlace.HomeRadiusM;
            foreach (ProbeWait w in scenes.WaitFor(() => Anchored(place, radius), S0Follow.AnchorWaitSeconds)) yield return w;
            Emit(p + "anchored", scenes.Waited);
            Emit(p + "anchor_wait_s", Elapsed - t0);
            ChartRows(p, place, radius);
            PositionRows(p);
            MarkDraws();
            yield return ProbeWait.Seconds(1.0);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "host_draws", scenes.Waited);
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
            Emit(p + "chart_settled", scenes.Waited);
            var list = new List<G0Window>();
            foreach (ProbeWait w in SegmentWindow(list, S0Follow.PlaceFrames)) yield return w;
            Segments(p, list);
            BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
            Summary(p + "frame", frame);
            Emit(p + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
            FrameTail(p, list);
            Emit(p + "draw_count", S0FieldHost.DrawCount - drawMark);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            Row(p + "weather_source", S0FieldHost.WeatherSource.ToString());
            Row(p + "overcast_force", S0FieldHost.OvercastStatus ?? "");
            foreach (ProbeWait w in Picture(p, overcast ? "overcast" : "fair")) yield return w;
        }

        // the chart anchored at the place: the generator's I1 drawn in an anchor chart within 200 km of the place, the camera inside the
        // central window, no move pending
        private static bool Anchored(S0Follow.Place place, double radius)
        {
            if (S0FieldHost.ChartKind != "anchor" || S0FieldHost.WeatherSource != WeatherStateSource.Generator || !S0FieldHost.ChartSettled) return false;
            double win = FieldChart.ScrollHalfTexels * 1000.0;
            if (!(Math.Abs(S0FieldHost.CameraChartDx) <= win && Math.Abs(S0FieldHost.CameraChartDy) <= win)) return false;
            return StubPlace.DistanceBetweenM(place.LatitudeDeg, place.LongitudeDeg, S0FieldHost.ChartAnchorLatDeg, S0FieldHost.ChartAnchorLonDeg, radius) < 200000.0;
        }

        private void ChartRows(string p, S0Follow.Place place, double radius)
        {
            Row(p + "chart", S0FieldHost.ChartKind ?? "");
            Emit(p + "anchor_lat_deg", S0FieldHost.ChartAnchorLatDeg);
            Emit(p + "anchor_lon_deg", S0FieldHost.ChartAnchorLonDeg);
            Emit(p + "anchor_from_place_km", StubPlace.DistanceBetweenM(place.LatitudeDeg, place.LongitudeDeg, S0FieldHost.ChartAnchorLatDeg,
                S0FieldHost.ChartAnchorLonDeg, radius) / 1000.0);
            Emit(p + "camera_chart_dx_km", S0FieldHost.CameraChartDx / 1000.0);
            Emit(p + "camera_chart_dy_km", S0FieldHost.CameraChartDy / 1000.0);
            Emit(p + "chart_shifts", S0FieldHost.ChartShifts);
            Emit(p + "chart_scrolls", S0FieldHost.ChartScrolls);
            Emit(p + "chart_reanchors", S0FieldHost.ChartReanchors);
            Emit(p + "chart_resets", S0FieldHost.ChartResets);
            Emit(p + "chart_move_builds", S0FieldHost.ChartMoveBuilds);
            Emit(p + "build_s", S0FieldHost.FieldI1BuildSeconds);
        }

        // F5: the map at the vessel's chart point against the O3 blend at the vessel's KSP lat / lon
        private void PositionRows(string p)
        {
            Func<S0FieldHost.PositionRow> probe = S0FieldHost.PositionProbe;
            S0FieldHost.PositionRow r = probe != null ? probe() : new S0FieldHost.PositionRow();
            Emit(p + "position.valid", r.Valid);
            if (!r.Valid)
            {
                Row(p + "position.state", "not measured: no generator bracket shown, or no vessel");
                return;
            }
            Emit(p + "position.vessel_lat_deg", r.LatDeg);
            Emit(p + "position.vessel_lon_deg", r.LonDeg);
            Emit(p + "position.chart_x_km", r.ChartX / 1000.0);
            Emit(p + "position.chart_y_km", r.ChartY / 1000.0);
            Emit(p + "position.map_cu", r.MapCu);
            Emit(p + "position.i1_cu", r.I1Cu);
            Emit(p + "position.map_deck", r.MapSc);
            Emit(p + "position.i1_deck", r.I1Sc);
            double d = Math.Max(Math.Abs(r.MapCu - r.I1Cu), Math.Abs(r.MapSc - r.I1Sc));
            Emit(p + "position.diff_max", d);
            Emit(p + "position.ok", d <= PositionTolerance);
        }

        // One window of at least `frames` frames (at most SegmentWindowMaxS seconds).
        private IEnumerable<ProbeWait> SegmentWindow(List<G0Window> into, int frames)
        {
            sampler.BeginWindow();
            double end = Time.realtimeSinceStartup + SegmentWindowMaxS;
            int n = 0;
            while (Time.realtimeSinceStartup < end && n < frames)
            {
                yield return ProbeWait.Frames(10);
                n += 10;
            }
            into.Add(sampler.EndWindow());
        }

        private IEnumerable<ProbeWait> FollowOrbit(string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            CelestialBody body = GameGlobals.HomeBody;
            Vessel v = FlightGlobals.ActiveVessel;
            TimeWarp tw = TimeWarp.fetch;
            if (body == null || v == null || tw == null || FlightGlobals.fetch == null)
            {
                Row(p + "state", "not run: no home body, vessel or TimeWarp");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            // the leg's weather (k20 runs it before field.overcast: natural)
            Row(p + "weather", S0FieldHost.OvercastApplied ? "under the overcast force (" + S0FieldHost.OvercastStatus + ")" : "natural");
            Emit(p + "overcast_applied", S0FieldHost.OvercastApplied);
            TimeWarp.Modes mode = tw.Mode;
            try
            {
                // ---- the orbit: circular at OrbitAltitudeM, inclined, its ascending node now at StubPlace's longitude (the LAN corrected
                // three times through the game's own Orbit and lat / lon)
                world.StopHold();
                double ut = Planetarium.GetUniversalTime(), sma = body.Radius + S0Follow.OrbitAltitudeM, lan = 0.0;
                for (int i = 0; i < 4; i++)
                {
                    var o = new Orbit(S0Follow.OrbitInclinationDeg, 0.0, sma, lan, 0.0, 0.0, ut, body);
                    double la, lo, al;
                    body.GetLatLonAlt(o.getPositionAtUT(ut), out la, out lo, out al);
                    lan += Wrap(StubPlace.LongitudeDeg - lo);
                }
                FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, 0.0, sma, S0Follow.OrbitInclinationDeg, lan, 0.0, 0.0, ut);
                yield return ProbeWait.Seconds(5.0);
                v = FlightGlobals.ActiveVessel;
                Row(p + "orbit", "circular " + N(S0Follow.OrbitAltitudeM / 1000.0, "0") + " km, inclination " + N(S0Follow.OrbitInclinationDeg, "0") + " deg, LAN "
                                 + N(lan, "0.000") + " deg (ascending node at StubPlace's longitude at the set UT)");
                Row(p + "situation", v != null ? v.situation.ToString() : "no vessel");
                if (v == null) yield break;
                Emit(p + "start_lat_deg", v.latitude);
                Emit(p + "start_lon_deg", v.longitude);
                Emit(p + "start_alt_km", v.altitude / 1000.0);
                Emit(p + "orbit_speed_ms", v.obt_speed);
                Emit(p + "surface_speed_ms", v.srf_velocity.magnitude);
                world.UseFreeCamera();
                world.SetCameraDistance(S0Views.CameraDistanceM);
                world.CameraPitch = (float)(30.0 * Math.PI / 180.0);
                yield return ProbeWait.Seconds(1.0);

                // ---- the timed leg at physics warp (natural motion, Krakensbane on)
                tw.Mode = TimeWarp.Modes.LOW;
                int legIdx = RateIndex(tw.physicsWarpRates, S0Follow.LegWarp);
                TimeWarp.SetRate(legIdx, true, false);
                foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate, 4.0)) yield return w;
                Emit(p + "leg.warp", TimeWarp.CurrentRate);
                S0FieldHost.ResetChartRows();
                int builds0 = S0FieldHost.ChartMoveBuilds;
                Vector3d start = v.GetWorldPos3D() - body.position;
                double startLat = v.latitude, startLon = v.longitude;
                var list = new List<G0Window>();
                sampler.BeginWindow();
                double end = Time.realtimeSinceStartup + S0Follow.LegSeconds;
                while (Time.realtimeSinceStartup < end) yield return ProbeWait.Frames(10);
                list.Add(sampler.EndWindow());
                Segments(p + "leg.", list);
                BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                Summary(p + "leg.frame", frame);
                Emit(p + "leg.fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                FrameTail(p + "leg.", list);
                Emit(p + "leg.track_km", StubPlace.DistanceBetweenM(startLat, startLon, v.latitude, v.longitude, body.Radius) / 1000.0);
                Emit(p + "leg.moves", S0FieldHost.ChartMoves);
                Emit(p + "leg.shifts", S0FieldHost.ChartShifts);
                Emit(p + "leg.scrolls", S0FieldHost.ChartScrolls);
                Emit(p + "leg.reanchors", S0FieldHost.ChartReanchors);
                Emit(p + "leg.resets", S0FieldHost.ChartResets);
                Emit(p + "leg.move_builds", S0FieldHost.ChartMoveBuilds - builds0);
                Emit(p + "leg.move_frames", S0FieldHost.MoveFramesMeasured);
                Emit(p + "leg.move_frame_ms_max", S0FieldHost.MoveFrameMsMax);
                Emit(p + "leg.move_after_frame_ms_max", S0FieldHost.MoveAfterFrameMsMax);
                Emit(p + "leg.frames_nadir_outside", S0FieldHost.FramesNadirOutside);
                Emit(p + "leg.frames_counted", S0FieldHost.FramesNadirCounted);
                Emit(p + "leg.build_s", S0FieldHost.FieldI1BuildSeconds);
                Row(p + "leg.field_input", S0FieldHost.FieldInput ?? "");
                Emit(p + "leg.start_radius_km", start.magnitude / 1000.0);

                // ---- pictures just before and just after a move (outside the timed window), the move itself at 1x: the leg's 4x physics
                // warp holds frames up to its p99 34 ms, so a move applied under it lands over the 1 000 / 48 ms bar outside a window (k20 run
                // 12-18: apply 46, 22.6 ms, the picture part's re-anchor at 4x)
                double edge = (FieldChart.ScrollHalfTexels - 4.0) * 1000.0, approach = (FieldChart.ScrollHalfTexels - 12.0) * 1000.0;
                foreach (ProbeWait w in scenes.WaitFor(() => Math.Max(Math.Abs(S0FieldHost.CameraChartDx), Math.Abs(S0FieldHost.CameraChartDy)) > approach,
                             S0Follow.PicturePartSeconds)) yield return w;
                TimeWarp.SetRate(0, true, false);
                foreach (ProbeWait w in scenes.WaitFor(() => Math.Max(Math.Abs(S0FieldHost.CameraChartDx), Math.Abs(S0FieldHost.CameraChartDy)) > edge,
                             S0Follow.PicturePartSeconds)) yield return w;
                bool near = scenes.Waited;
                Emit(p + "move.before_found", near);
                if (near)
                {
                    int moves0 = S0FieldHost.ChartMoves + S0FieldHost.ChartResets;
                    foreach (ProbeWait w in Picture(p + "move.", "before")) yield return w;
                    foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartMoves + S0FieldHost.ChartResets > moves0,
                                 S0Follow.PicturePartSeconds)) yield return w;
                    Emit(p + "move.after_found", scenes.Waited);
                    if (scenes.Waited)
                    {
                        foreach (ProbeWait w in Picture(p + "move.", "after")) yield return w;
                    }
                }

                // ---- the warp row (rails warp; D-GF-1 F10): frames whose nadir is outside the map's rect, moves made
                TimeWarp.SetRate(0, true, false);
                yield return ProbeWait.Seconds(1.0);
                tw.Mode = TimeWarp.Modes.HIGH;
                int warpIdx = Math.Min(RateIndex(tw.warpRates, S0Follow.WarpRate), tw.GetMaxRateForAltitude(v.altitude, body));
                TimeWarp.SetRate(warpIdx, true, false);
                foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate, 4.0)) yield return w;
                Emit(p + "warp.rate", TimeWarp.CurrentRate);
                S0FieldHost.ResetChartRows();
                int wb0 = S0FieldHost.ChartMoveBuilds;
                yield return ProbeWait.Seconds(S0Follow.WarpSeconds);
                Emit(p + "warp.frames_counted", S0FieldHost.FramesNadirCounted);
                Emit(p + "warp.frames_nadir_outside", S0FieldHost.FramesNadirOutside);
                Emit(p + "warp.share_outside", S0FieldHost.FramesNadirCounted > 0 ? S0FieldHost.FramesNadirOutside / (double)S0FieldHost.FramesNadirCounted : double.NaN);
                Emit(p + "warp.moves", S0FieldHost.ChartMoves);
                Emit(p + "warp.shifts", S0FieldHost.ChartShifts);
                Emit(p + "warp.resets", S0FieldHost.ChartResets);
                Emit(p + "warp.move_builds", S0FieldHost.ChartMoveBuilds - wb0);
                Emit(p + "warp.move_frame_ms_max", S0FieldHost.MoveFrameMsMax);
                Row(p + "warp.field_input", S0FieldHost.FieldInput ?? "");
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

        // the index of the rate in KSP's table nearest to `rate` from below (0 = 1x)
        private static int RateIndex(float[] rates, float rate)
        {
            int best = 0;
            if (rates == null) return 0;
            for (int i = 0; i < rates.Length; i++)
                if (rates[i] <= rate + 1e-3f) best = i;
            return best;
        }

        private static string N(double v, string f)
        {
            return v.ToString(f, CultureInfo.InvariantCulture);
        }
    }
}
