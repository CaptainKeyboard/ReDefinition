using System;
using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // GF1 FOLLOW, THE K20 CELLS (DECISIONS D-GF-1; global-feed DESIGN.md 4 GF1 Done as amended by DESIGN-CHECK F5-F7, F10):
    //   gf1.<place>[_overcast]  the pod at a test place (S0Follow.Places: StubPlace, the equator 90 E of the pad, 70 N, 89.5 N; 20 km, looking
    //                           28 deg down to the east), the wait until the field's chart is anchored there on the generator's I1 (the jump
    //                           resets the anchor), rows: the anchor's lat / lon and its distance from the place, the camera's chart offset
    //                           from the rect's centre, the chart's moves, THE POSITION ROW of F5 (GPF-1: the chain's newer front at the
    //                           vessel's texel against its CPU twin, and the texel by lat / lon against the body frame's), then a
    //                           short segment window (fps, field ms, frame tail) and one picture. The _overcast cells run under the one
    //                           overcast force (F6).
    //   gf1.orbit               the pod on a real circular orbit at S0Follow.OrbitAltitudeM (FlightGlobals.SetShipOrbit, through StubPlace's
    //                           longitude at the ascending node), a timed leg at physics warp S0Follow.LegWarp (moves by kind, move-frame
    //                           ms, 1 % low, apply hitches), pictures just before and just after a move, and the warp row (rails warp
    //                           S0Follow.WarpRate: frames with the nadir outside the map's rect, moves made).
    internal sealed partial class S0Probe
    {
        private const double ChartSettleTimeoutS = 15.0;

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
            foreach (ProbeWait w in PositionRows(p)) yield return w;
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
            Row(p + "overcast_force", WeatherHost.OvercastStatus ?? "");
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
        }

        // F5 THE POSITION ROW, GPF-1 (D-GF-28; DESIGN-GPU-FIELD rev 3 12 Done "parity rows"): the weather chain's newer front (the GPU bake)
        // at the vessel's level-0 texel against its CPU twin (FieldChainBake.Texel: the advected blend of the same two packed keyframes, read
        // back once, at the same blend), the texel picked by the vessel's latitude / longitude as KSP reports them; and the texel the body
        // frame gives the vessel's world position (BodyFrame -> the L0 frame, the field's own mapping) within one texel of it. ok: both
        // covers within PositionTolerance and the texels agree. Not measured (valid 0) when the front's keyframes left the source's slots.
        internal const double PositionTolerance = 2.0 / 255.0 + 0.02;

        // [CLAUDE] a swap during the readback (a front every ~31 s at 1x) spoils one try: up to PositionTries (k20 59fcaa5f: eq90e).
        // D-GF-33: at grid L0 512 the 1x window is 15.3 s and the readback 4x larger; the first cell after the overcast force (its rebakes)
        // spoiled all three tries (k20 20261220-101040 stub_overcast; the other 7 cells within 5e-4): 6 tries, a second apart
        // k20 20261220-181937 (eq90e): all 6 tries spoiled - the newer front's keyframe slots were rewritten for longer than 6 s. The tries
        // now span one whole 1x front window (15.3 s at grid L0 512) so a new front with held keyframes comes within them; the bar unchanged
        private const int PositionTries = 16;
        private const double PositionRetrySeconds = 1.0;
        // [CLAUDE] the readback's limit (unchanged) and the CPU twin's on its worker (it took 1.36 s as one main-thread frame, k20 062207)
        private const double PositionReadbackLimitS = 5.0;
        private const double PositionTwinLimitS = 5.0;
        private bool positionDone;

        private IEnumerable<ProbeWait> PositionRows(string p)
        {
            int tries = 0;
            for (int k = 0; k < PositionTries; k++)
            {
                positionDone = false;
                tries = k + 1;
                foreach (ProbeWait w in PositionTry(p, k, k == PositionTries - 1)) yield return w;
                if (positionDone) break;
                yield return ProbeWait.Seconds(PositionRetrySeconds);
            }
            Emit(p + "position.tries", tries);
        }

        // STUB-OVERCAST-ROW (k20 20261221-062207: 16 tries failed under one merged state): the front's inputs are taken as a snapshot in the
        // frame the gate holds, so a later swap or slot rewrite cannot spoil the read: one command buffer, executed in that frame, copies the
        // newer front's level-0 cover texel at the vessel into a probe-owned 1 x 1 target and requests the readbacks of the two packed
        // keyframes and of that copy (a readback in a command buffer copies the resource at its place in the GPU's order; Unity 2019.4 has
        // no buffer-to-buffer copy, so the readback's own staging copy is the keyframes' snapshot). No CPU wait: the readbacks complete
        // asynchronously and the probe polls them once a frame. Each try writes one KSP.log line with every condition (PositionLine); the
        // CPU twin (FieldChainBake.Fields + Texel) runs on a worker task and is polled once a frame.
        private RenderTexture positionCoverCopy;

        private sealed class PositionSnapshot
        {
            internal uint[] A, B;
            internal ushort Cu, Deck;
            internal bool DoneA, DoneB, DoneCover, ErrA, ErrB, ErrCover;
            internal bool Done { get { return DoneA && DoneB && DoneCover; } }
            internal bool Error { get { return ErrA || ErrB || ErrCover; } }
        }

        // the gate's named conditions (null: the gate holds)
        private static string PositionGate(DensityField.Chain.FieldChainGpu g, Vessel v, CameraPose.BodyFrame frame)
        {
            if (g == null) return "no_chain";
            if (!g.Ready) return "not_ready";
            if (v == null) return "no_vessel";
            if (frame == null) return "no_body_frame";
            if (!S0FieldHost.ChainNewerSourceHolds) return "source_lost";
            return null;
        }

        private static string PositionGateText(string gate)
        {
            switch (gate)
            {
                case "no_chain": return "no chain shown";
                case "not_ready": return "the chain has no front yet";
                case "no_vessel": return "no active vessel";
                case "no_body_frame": return "no body frame";
                case "source_lost": return "the newer front's keyframes left their source slots";
                default: return gate;
            }
        }

        private IEnumerable<ProbeWait> PositionTry(string p, int k, bool last)
        {
            positionDone = true;
            string cellId = p.Substring("S0.cell.".Length).TrimEnd('.');
            DensityField.Chain.FieldChainGpu g = S0FieldHost.ShownChain;
            Vessel v = GameGlobals.ActiveVessel;
            CameraPose.BodyFrame frame = S0FieldHost.LastBody;
            int swaps0 = g != null ? g.Swaps : -1;
            string gate = PositionGate(g, v, frame);
            if (gate != null)
            {
                // a front whose keyframes left their slots is retried as well (the next front holds its own)
                PositionLine(k, cellId, "gate_failed", gate, 0, null, swaps0, swaps0, null, null, default(Vector4), null, null);
                if (!last)
                {
                    positionDone = false;
                    yield break;
                }
                Emit(p + "position.valid", false);
                Row(p + "position.state", "not measured: gate " + gate + " (" + PositionGateText(gate) + ")");
                yield break;
            }
            ComputeBuffer a = g.NewerBufferA, b = g.NewerBufferB;
            Vector4 blend = g.NewerBlend;
            int srcN = g.NewerSourceN, n = g.N;
            // the texel by KSP's latitude / longitude in the gate's frame (the L0 frame: x lat 0 / lon 0, y the north pole, z lat 0 / lon 90 E)
            double vLat = v.latitude, vLon = v.longitude;
            double lat = vLat * Math.PI / 180.0, lon = vLon * Math.PI / 180.0;
            int face, i, j;
            Texel(n, Math.Cos(lat) * Math.Cos(lon), Math.Sin(lat), Math.Cos(lat) * Math.Sin(lon), out face, out i, out j);
            // the texel by the body frame of the vessel's world position (the field's mapping: body (X, Y, Z) -> L0 (X, Z, Y))
            Vector3d wp = v.GetWorldPos3D();
            CloudRender.Double3 bd = frame.Point(new CloudRender.Double3(wp.x, wp.y, wp.z)).Normalized;
            int face2, i2, j2;
            Texel(n, bd.X, bd.Z, bd.Y, out face2, out i2, out j2);
            int offset = face2 == face ? Math.Max(Math.Abs(i2 - i), Math.Abs(j2 - j)) : int.MaxValue;

            // the snapshot, in this frame
            if (positionCoverCopy == null || !positionCoverCopy.IsCreated())
            {
                ReleasePositionCopies();
                positionCoverCopy = new RenderTexture(1, 1, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "S0 position cover texel copy", filterMode = FilterMode.Point, useMipMap = false, autoGenerateMips = false,
                };
                positionCoverCopy.Create();
            }
            var snap = new PositionSnapshot();
            var cb = new UnityEngine.Rendering.CommandBuffer { name = "S0 position snapshot" };
            cb.CopyTexture(g.NewerCover, face, 0, i, j, 1, 1, positionCoverCopy, 0, 0, 0, 0);
            cb.RequestAsyncReadback(a, r =>
            {
                snap.ErrA = r.hasError;
                if (!r.hasError) snap.A = r.GetData<uint>().ToArray();
                snap.DoneA = true;
            });
            cb.RequestAsyncReadback(b, r =>
            {
                snap.ErrB = r.hasError;
                if (!r.hasError) snap.B = r.GetData<uint>().ToArray();
                snap.DoneB = true;
            });
            cb.RequestAsyncReadback(positionCoverCopy, 0, TextureFormat.RGBAHalf, r =>
            {
                snap.ErrCover = r.hasError;
                if (!r.hasError)
                {
                    Unity.Collections.NativeArray<ushort> t = r.GetData<ushort>();
                    snap.Cu = t[0];
                    snap.Deck = t[1];
                }
                snap.DoneCover = true;
            });
            Graphics.ExecuteCommandBuffer(cb);
            cb.Release();

            int frames = 0;
            double until = Time.realtimeSinceStartup + PositionReadbackLimitS;
            while (!snap.Done && Time.realtimeSinceStartup < until)
            {
                yield return ProbeWait.Frames(1);
                frames++;
            }
            string fail = !snap.Done ? "readback_timeout" : snap.Error ? "readback_error" : null;
            if (fail != null)
            {
                PositionLine(k, cellId, fail, "ok", frames, snap, swaps0, g.Swaps, g, a, blend, b, null);
                if (!last)
                {
                    positionDone = false;
                    yield break;
                }
                Emit(p + "position.valid", false);
                Row(p + "position.state", "not measured: " + fail + " (" + PositionSnapText(snap) + ")");
                yield break;
            }

            // the CPU twin on a worker (the snapshot's keyframes, the gate's blend and texel: they belong together by construction)
            uint[] pa = snap.A, pb = snap.B;
            float bx = blend.x, by = blend.y, bz = blend.z, bw = blend.w;
            int tf = face, ti = i, tj = j;
            double t0 = Time.realtimeSinceStartup;
            System.Threading.Tasks.Task<double[]> twin = System.Threading.Tasks.Task.Run(() =>
            {
                var fa = new DensityField.Chain.FieldChainBake.Fields(pa, srcN);
                var fb = new DensityField.Chain.FieldChainBake.Fields(pb, srcN);
                var c = new double[4];
                var h = new double[4];
                DensityField.Chain.FieldChainBake.Texel(fa, fb, bx, by, bz, bw, n, tf, ti, tj, c, h);
                return c;
            });
            double twinUntil = t0 + PositionTwinLimitS;
            while (!twin.IsCompleted && Time.realtimeSinceStartup < twinUntil) yield return ProbeWait.Frames(1);
            double twinMs = (Time.realtimeSinceStartup - t0) * 1000.0;
            if (!twin.IsCompleted || twin.IsFaulted || twin.IsCanceled)
            {
                // the twin's failure is not a race: no retry
                string why = !twin.IsCompleted ? "twin_timeout" : "twin_error";
                string detail = !twin.IsCompleted
                    ? "the CPU twin did not finish within " + N(PositionTwinLimitS, "0") + " s"
                    : "the CPU twin threw " + (twin.Exception != null ? twin.Exception.GetBaseException().GetType().Name + ": " + twin.Exception.GetBaseException().Message : "(cancelled)");
                PositionLine(k, cellId, why, "ok", frames, snap, swaps0, g.Swaps, g, a, blend, b, why + " " + N(twinMs, "0") + " ms");
                Emit(p + "position.valid", false);
                Row(p + "position.state", "not measured: " + why + " (" + detail + ")");
                yield break;
            }
            double[] cover = twin.Result;
            PositionLine(k, cellId, "ok", "ok", frames, snap, swaps0, g.Swaps, g, a, blend, b, "ok " + N(twinMs, "0") + " ms");
            double gpuCu = FieldQuery.HalfPrecision.FromBits(snap.Cu), gpuDeck = FieldQuery.HalfPrecision.FromBits(snap.Deck);
            double d = Math.Max(Math.Abs(gpuCu - cover[0]), Math.Abs(gpuDeck - cover[1]));
            Emit(p + "position.valid", true);
            Emit(p + "position.vessel_lat_deg", vLat);
            Emit(p + "position.vessel_lon_deg", vLon);
            Emit(p + "position.chain_cu", gpuCu);
            Emit(p + "position.twin_cu", cover[0]);
            Emit(p + "position.chain_deck", gpuDeck);
            Emit(p + "position.twin_deck", cover[1]);
            Emit(p + "position.diff_max", d);
            Emit(p + "position.texel_offset", offset == int.MaxValue ? double.NaN : offset);
            Emit(p + "position.ok", d <= PositionTolerance && offset <= 1);
        }

        private static string PositionSnapText(PositionSnapshot s)
        {
            return "a " + ReadbackText(s.DoneA, s.ErrA) + ", b " + ReadbackText(s.DoneB, s.ErrB) + ", cover " + ReadbackText(s.DoneCover, s.ErrCover);
        }

        private static string ReadbackText(bool done, bool err)
        {
            return !done ? "pending" : err ? "err" : "ok";
        }

        private static string Bit(bool b)
        {
            return b ? "1" : "0";
        }

        // ONE KSP.log line per try (not a result row): its result, the gate's condition, the readback's frames and each request, the swaps
        // before -> after, the source flag after, the front unchanged after (diagnostic only: the snapshot no longer depends on it), the pot's
        // guard, the twin
        private void PositionLine(int k, string cellId, string result, string gate, int frames, PositionSnapshot snap, int swaps0, int swaps1,
            DensityField.Chain.FieldChainGpu g, ComputeBuffer a, Vector4 blend, ComputeBuffer b, string twin)
        {
            bool guard = WeatherHost.Pot != null && WeatherHost.Pot.Guard;
            Say("position try " + (k + 1).ToString(CultureInfo.InvariantCulture) + "/" + PositionTries.ToString(CultureInfo.InvariantCulture) + " " + cellId
                + ": result " + result + "; gate " + gate + ", frames " + frames.ToString(CultureInfo.InvariantCulture)
                + ", readback " + (snap != null ? PositionSnapText(snap) : "-")
                + ", swaps " + swaps0.ToString(CultureInfo.InvariantCulture) + "->" + swaps1.ToString(CultureInfo.InvariantCulture)
                + ", holds_after " + Bit(S0FieldHost.ChainNewerSourceHolds)
                + ", bufA_same " + (g != null && a != null ? Bit(ReferenceEquals(g.NewerBufferA, a)) : "-")
                + ", bufB_same " + (g != null && b != null ? Bit(ReferenceEquals(g.NewerBufferB, b)) : "-")
                + ", blend_same " + (g != null && a != null ? Bit(g.NewerBlend == blend) : "-")
                + ", guard " + Bit(guard)
                + ", twin " + (twin ?? "-"));
        }

        // the probe-owned copy target freed (EndScenario)
        private void ReleasePositionCopies()
        {
            if (positionCoverCopy == null) return;
            positionCoverCopy.Release();
            UnityEngine.Object.Destroy(positionCoverCopy);
            positionCoverCopy = null;
        }

        // the level-0 texel (face, column, row; gutter included) of an L0-frame direction on a chain of n interior texels
        private static void Texel(int n, double x, double y, double z, out int face, out int i, out int j)
        {
            float u, v;
            DensityField.Chain.FieldChainRead.DirUvw(n, (float)x, (float)y, (float)z, out u, out v, out face);
            int s = DensityField.Chain.FieldChainBake.Size(n);
            i = Math.Max(0, Math.Min(s - 1, (int)Math.Floor(u * s)));
            j = Math.Max(0, Math.Min(s - 1, (int)Math.Floor(v * s)));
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
            Row(p + "weather", WeatherHost.OvercastApplied ? "under the overcast force (" + WeatherHost.OvercastStatus + ")" : "natural");
            Emit(p + "overcast_applied", WeatherHost.OvercastApplied);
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
                // GF-PKG-3 item 2: the orbit set's frames are the probe's own work
                // check F4: the mark cleared also when the coroutine is left early
                try
                {
                    // GF-PKG-4 item 2: the mark with its lead before the orbit set (the orbit keeps its epoch ut)
                    foreach (ProbeWait w in BeginProbeWork()) yield return w;
                    FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, 0.0, sma, S0Follow.OrbitInclinationDeg, lan, 0.0, 0.0, ut);
                    yield return ProbeWait.Seconds(5.0);
                }
                finally
                {
                    MarkProbeWork(false);
                }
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
                // GF-PKG-4 code check F5: the warp sets are the probe's own work (lead mark, cleared once the rate is reached)
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                TimeWarp.SetRate(legIdx, true, false);
                foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate, 4.0)) yield return w;
                MarkProbeWork(false);
                Emit(p + "leg.warp", TimeWarp.CurrentRate);
                // the orbit set is a jump: the chart re-anchored on the track (a reset) if the old one ran across it
                Emit(p + "realigns_total", S0FieldHost.ChartRealigns);
                Row(p + "chart_at_leg_start", S0FieldHost.ChartKind + " anchor lat " + N(S0FieldHost.ChartAnchorLatDeg, "0.000") + " lon " + N(S0FieldHost.ChartAnchorLonDeg, "0.000"));
                S0FieldHost.ResetChartRows();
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
                Emit(p + "leg.move_frames", S0FieldHost.MoveFramesMeasured);
                Emit(p + "leg.move_frame_ms_max", S0FieldHost.MoveFrameMsMax);
                Emit(p + "leg.move_after_frame_ms_max", S0FieldHost.MoveAfterFrameMsMax);
                MoveParts(p + "leg.");
                Emit(p + "leg.frames_nadir_outside", S0FieldHost.FramesNadirOutside);
                Emit(p + "leg.frames_counted", S0FieldHost.FramesNadirCounted);
                Row(p + "leg.field_input", S0FieldHost.FieldInput ?? "");
                Emit(p + "leg.start_radius_km", start.magnitude / 1000.0);

                // ---- pictures just before and just after a move (outside the timed window), that move at 1x. The moves under the leg's 4x
                // physics warp stay measured above (leg.move_frame_ms_max against the leg's frame_p99_ordinary_ms: 4x holds ordinary frames up
                // to ~34 ms); a move applied at 4x outside a window met the 1 000 / 48 ms bar (k20 run 12-18: apply 46, 22.6 ms)
                double edge = (FieldChart.ScrollHalfTexels - 4.0) * 1000.0, approach = (FieldChart.ScrollHalfTexels - 12.0) * 1000.0;
                foreach (ProbeWait w in scenes.WaitFor(() => Math.Max(Math.Abs(S0FieldHost.CameraChartDx), Math.Abs(S0FieldHost.CameraChartDy)) > approach,
                             S0Follow.ApproachSeconds)) yield return w;
                TimeWarp.SetRate(0, true, false);
                S0FieldHost.ResetChartRows();
                foreach (ProbeWait w in scenes.WaitFor(() => Math.Max(Math.Abs(S0FieldHost.CameraChartDx), Math.Abs(S0FieldHost.CameraChartDy)) > edge,
                             S0Follow.EdgeSeconds)) yield return w;
                bool near = scenes.Waited;
                Emit(p + "move.before_found", near);
                if (near)
                {
                    int moves0 = S0FieldHost.ChartMoves + S0FieldHost.ChartResets;
                    foreach (ProbeWait w in Picture(p + "move.", "before")) yield return w;
                    foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartMoves + S0FieldHost.ChartResets > moves0,
                                 S0Follow.MoveWaitSeconds)) yield return w;
                    Emit(p + "move.after_found", scenes.Waited);
                    if (scenes.Waited)
                    {
                        foreach (ProbeWait w in Picture(p + "move.", "after")) yield return w;
                        Emit(p + "move.frame_ms_1x", S0FieldHost.MoveFrameMsMax);
                        Emit(p + "move.after_frame_ms_1x", S0FieldHost.MoveAfterFrameMsMax);
                        MoveParts(p + "move.");
                    }
                }

                // ---- the warp row (rails warp; D-GF-1 F10): frames whose nadir is outside the map's rect, moves made
                TimeWarp.SetRate(0, true, false);
                yield return ProbeWait.Seconds(1.0);
                tw.Mode = TimeWarp.Modes.HIGH;
                int warpIdx = Math.Min(RateIndex(tw.warpRates, S0Follow.WarpRate), tw.GetMaxRateForAltitude(v.altitude, body));
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                TimeWarp.SetRate(warpIdx, true, false);
                foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate, 4.0)) yield return w;
                MarkProbeWork(false);
                Emit(p + "warp.rate", TimeWarp.CurrentRate);
                S0FieldHost.ResetChartRows();
                yield return ProbeWait.Seconds(S0Follow.WarpSeconds);
                Emit(p + "warp.frames_counted", S0FieldHost.FramesNadirCounted);
                Emit(p + "warp.frames_nadir_outside", S0FieldHost.FramesNadirOutside);
                Emit(p + "warp.share_outside", S0FieldHost.FramesNadirCounted > 0 ? S0FieldHost.FramesNadirOutside / (double)S0FieldHost.FramesNadirCounted : double.NaN);
                Emit(p + "warp.moves", S0FieldHost.ChartMoves);
                Emit(p + "warp.shifts", S0FieldHost.ChartShifts);
                Emit(p + "warp.resets", S0FieldHost.ChartResets);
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

        // GF1 (CODE-CHECK fix 2) THE RE-ANCHOR IN GAME: a track-aligned orbit leg does not re-anchor, so one cross-track re-anchor is made
        // here. The pod held at StubPlace (the chart anchored at rest: P = north, cross-track = north), then with the follow held
        // (S0FieldHost.FollowHold) placed ReanchorShare x R + ReanchorExtraM north at the same view: the "before" picture shows the old
        // chart; the hold released, the re-anchor (beta, the move frame's ms) and the "after" picture at the same pose; their difference
        // picture and mean |difference| (R1: the residual d (1 / cos(beta) - 1) along x, ~3 % of the distance from the anchor).
        private IEnumerable<ProbeWait> FollowReanchor(string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            S0Follow.Place place = S0Follow.ById("stub");
            double radius = GameGlobals.HomeBody != null ? GameGlobals.HomeBody.Radius : StubPlace.HomeRadiusM;
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            try
            {
                foreach (ProbeWait w in scenes.Place("gf1_reanchor_a", place.LatitudeDeg, place.LongitudeDeg, S0Follow.ViewAltitudeM, false,
                             S0Views.CameraDistanceM, -S0Follow.ViewPitchDeg, S0Follow.ViewHeadingDeg)) yield return w;
                foreach (ProbeWait w in scenes.WaitFor(() => Anchored(place, radius), S0Follow.AnchorWaitSeconds)) yield return w;
                Emit(p + "anchored", scenes.Waited);
                S0FieldHost.FollowHold = true;
                double dy = FieldChart.ReanchorShare * radius + S0Follow.ReanchorExtraM;
                double lat2 = place.LatitudeDeg + dy / radius * 180.0 / Math.PI;
                foreach (ProbeWait w in scenes.Place("gf1_reanchor_b", lat2, place.LongitudeDeg, S0Follow.ViewAltitudeM, false,
                             S0Views.CameraDistanceM, -S0Follow.ViewPitchDeg, S0Follow.ViewHeadingDeg)) yield return w;
                Emit(p + "camera_chart_dy_km", S0FieldHost.CameraChartDy / 1000.0);
                MarkDraws();
                yield return ProbeWait.Seconds(2.0);
                foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
                int re0 = S0FieldHost.ChartReanchors;
                foreach (ProbeWait w in Picture(p, "before")) yield return w;
                S0FieldHost.ResetChartRows();
                S0FieldHost.FollowHold = false;
                foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartReanchors > 0 && S0FieldHost.ChartSettled, 15.0)) yield return w;
                bool moved = scenes.Waited;
                Emit(p + "reanchored", moved);
                // GF2 (D-GF-2 revised) THE CROSS-FADE: the "mid" picture at about half the fade (its part done at the picture), the "after"
                // picture once the fade has ended; the picture frames are left out of the fade's frame ms (their screenshot cost)
                // GF2-BATCH-CODE-CHECK fix 3: THE FADE UNDER CAMERA MOTION: during the fade the camera backs away from the pod
                // (S0Follow.FadeMoveDistanceM, linear in the fade's progress: a translation the reprojection must follow at the old
                // picture's own distance); the mid picture at about half the fade; afterwards the camera returns for the "after" picture
                bool mid = false;
                if (moved)
                {
                    double d0 = S0Views.CameraDistanceM, d1 = S0Follow.FadeMoveDistanceM, movedM = 0.0;
                    double end = Time.realtimeSinceStartup + FieldHostRenderer.FadeSeconds + 2.0;
                    while (S0FieldHost.FadeActive && Time.realtimeSinceStartup < end)
                    {
                        movedM = (d1 - d0) * S0FieldHost.FadeProgress;
                        world.SetCameraDistance(d0 + movedM);
                        if (!mid && S0FieldHost.FadeProgress >= 0.5)
                        {
                            mid = true;
                            S0FieldHost.FadeMeasurePause = true;
                            try
                            {
                                Emit(p + "fade.mid_progress", S0FieldHost.FadeProgress);
                                foreach (ProbeWait w in Picture(p, "mid")) yield return w;
                            }
                            finally
                            {
                                S0FieldHost.FadeMeasurePause = false;
                            }
                        }
                        else yield return ProbeWait.Frames(1);
                    }
                    Emit(p + "fade.mid_found", mid);
                    Emit(p + "fade.ended", !S0FieldHost.FadeActive);
                    Emit(p + "fade.camera_moved_m", movedM);
                    world.SetCameraDistance(d0);
                    yield return ProbeWait.Seconds(1.0);
                }
                yield return ProbeWait.Frames(3);
                Emit(p + "reanchors", S0FieldHost.ChartReanchors);
                Emit(p + "shift_y_km", S0FieldHost.ChartLastShiftY / 1000.0);
                Emit(p + "beta", S0FieldHost.ChartLastShiftY / radius);
                Emit(p + "move_frame_ms", S0FieldHost.MoveFrameMsMax);
                Emit(p + "move_after_frame_ms", S0FieldHost.MoveAfterFrameMsMax);
                Emit(p + "camera_chart_dy_after_km", S0FieldHost.CameraChartDy / 1000.0);
                Emit(p + "fade.started", S0FieldHost.FadesStarted);
                Emit(p + "fade.seconds", FieldHostRenderer.FadeSeconds);
                Emit(p + "fade.frames", S0FieldHost.FadeFramesMeasured);
                Emit(p + "fade.frames_skipped", S0FieldHost.FadeFramesSkipped);
                Emit(p + "fade.frame_ms_max", S0FieldHost.FadeFrameMsMax);
                Emit(p + "fade.frame_ms_mean", S0FieldHost.FadeFrameMsMean);
                if (!moved) yield break;
                foreach (ProbeWait w in Picture(p, "after")) yield return w;
                foreach (ProbeWait w in DiffPicture(p, "before", "after")) yield return w;
            }
            finally
            {
                S0FieldHost.FollowHold = false;
                S0FieldHost.FadeMeasurePause = false;
            }
        }

        // GF2 SUN PER PLACE, V6 TERMINATOR (global-feed DESIGN 4 GF2 Done): the pod placed beyond the terminator, looking toward the sun, so
        // the frame holds lit and unlit cloud: at S0Follow.TerminatorNearAltitudeM (sun S0Follow.TerminatorNearSunDeg below the nadir's
        // horizon, looking ViewPitchDeg down) or at S0Follow.TerminatorFarAltitudeM (TerminatorFarSunDeg, TerminatorFarPitchDeg down). The
        // place is found from the game's sun at the cell's start: along the subsolar point's local east by 90 deg + the wanted depth. Rows:
        // the sun elevation at the camera's nadir and at the map rect's 4 corners (S0FieldHost.SunRows), the twin's largest difference to
        // the body frame, the anchor, a short segment window and one picture.
        private IEnumerable<ProbeWait> FollowTerminator(S0Cell cell, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            // D-LIGHT-SRC-1: the star that lights the home body, as the host takes it (GameGlobals.StarOf)
            CelestialBody body = GameGlobals.HomeBody, sun = GameGlobals.StarOf(body);
            if (body == null || sun == null)
            {
                Row(p + "state", "not run: no home body or no star lighting it");
                yield break;
            }
            Row(p + "star", sun.bodyName + " (host: " + S0FieldHost.StarName + ")");
            bool far = cell.Id.StartsWith("gf2.v6_300km", StringComparison.Ordinal);
            double alt = far ? S0Follow.TerminatorFarAltitudeM : S0Follow.TerminatorNearAltitudeM;
            double depth = far ? S0Follow.TerminatorFarSunDeg : S0Follow.TerminatorNearSunDeg;
            double pitch = far ? S0Follow.TerminatorFarPitchDeg : -S0Follow.ViewPitchDeg;
            double ssLat = body.GetLatitude(sun.position), ssLon = body.GetLongitude(sun.position);
            double lat, lon, heading;
            S0Follow.TerminatorPlace(ssLat, ssLon, 90.0 + depth, out lat, out lon, out heading);
            var place = new S0Follow.Place { Id = far ? "v6_300km" : "v6_20km", LatitudeDeg = lat, LongitudeDeg = lon };
            Row(p + "place", place.Id + ": lat " + N(lat, "0.000000") + " lon " + N(lon, "0.000000") + ", subsolar lat " + N(ssLat, "0.000") + " lon "
                             + N(ssLon, "0.000") + ", pod " + N(alt, "0") + " m, look heading " + N(heading, "0.0") + " (toward the sun) pitch " + N(pitch, "0")
                             + " deg down; weather: " + (WeatherHost.OvercastApplied ? "under the overcast force" : "natural"));
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in scenes.Place("gf2_" + place.Id, lat, lon, alt, false, S0Views.CameraDistanceM, pitch, heading)) yield return w;
            double radius = body.Radius;
            foreach (ProbeWait w in scenes.WaitFor(() => Anchored(place, radius), S0Follow.AnchorWaitSeconds)) yield return w;
            Emit(p + "anchored", scenes.Waited);
            ChartRows(p, place, radius);
            MarkDraws();
            yield return ProbeWait.Seconds(1.0);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "host_draws", scenes.Waited);
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
            Emit(p + "chart_settled", scenes.Waited);
            Emit(p + "sun_elev_camera_deg", S0FieldHost.SunElevationCameraDeg);
            for (int i = 0; i < 4; i++) Emit(p + "sun_elev_corner" + i.ToString(CultureInfo.InvariantCulture) + "_deg", S0FieldHost.SunElevationCornerDeg[i]);
            Emit(p + "sun_twin_err_deg_max", S0FieldHost.SunTwinErrorDegMax);
            Emit(p + "overcast_applied", WeatherHost.OvercastApplied);
            var list = new List<G0Window>();
            foreach (ProbeWait w in SegmentWindow(list, S0Follow.PlaceFrames)) yield return w;
            Segments(p, list);
            BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
            Summary(p + "frame", frame);
            Emit(p + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
            FrameTail(p, list);
            Emit(p + "draw_count", S0FieldHost.DrawCount - drawMark);
            Row(p + "field_input", S0FieldHost.FieldInput ?? "");
            foreach (ProbeWait w in Picture(p, "terminator")) yield return w;
        }

        // The difference of two pictures of the cell (|a - b| x 4 per channel) as <cell>-diff.png, and the mean |difference| over the pixels
        // (mean of r, g, b in [0, 1]) as <p>diff_mean; the pictures are read back from their files once ScreenCapture wrote them.
        private IEnumerable<ProbeWait> DiffPicture(string p, string a, string b)
        {
            string stem = start + "-" + p.Substring("S0.cell.".Length).TrimEnd('.');
            string pa = System.IO.Path.Combine(Folder(), stem + "-" + a + ".png"), pb = System.IO.Path.Combine(Folder(), stem + "-" + b + ".png");
            foreach (ProbeWait w in scenes.WaitFor(() => System.IO.File.Exists(pa) && System.IO.File.Exists(pb), 5.0)) yield return w;
            yield return ProbeWait.Frames(5);
            if (!scenes.Waited)
            {
                Row(p + "diff_state", "not made: the pictures were not written");
                yield break;
            }
            var ta = new Texture2D(2, 2);
            var tb = new Texture2D(2, 2);
            try
            {
                if (!ta.LoadImage(System.IO.File.ReadAllBytes(pa)) || !tb.LoadImage(System.IO.File.ReadAllBytes(pb)) || ta.width != tb.width || ta.height != tb.height)
                {
                    Row(p + "diff_state", "not made: the pictures did not load or differ in size");
                    yield break;
                }
                Color32[] ca = ta.GetPixels32(), cb = tb.GetPixels32();
                var cd = new Color32[ca.Length];
                double sum = 0.0;
                for (int i = 0; i < ca.Length; i++)
                {
                    int dr = Math.Abs(ca[i].r - cb[i].r), dg = Math.Abs(ca[i].g - cb[i].g), db = Math.Abs(ca[i].b - cb[i].b);
                    sum += (dr + dg + db) / (3.0 * 255.0);
                    cd[i] = new Color32((byte)Math.Min(255, 4 * dr), (byte)Math.Min(255, 4 * dg), (byte)Math.Min(255, 4 * db), 255);
                }
                var td = new Texture2D(ta.width, ta.height, TextureFormat.RGBA32, false);
                td.SetPixels32(cd);
                td.Apply(false);
                string name = stem + "-diff.png";
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(Folder(), name), td.EncodeToPNG());
                UnityEngine.Object.Destroy(td);
                cellPictures.Add(name);
                Row(p + "picture.diff", name);
                Emit(p + "diff_mean", ca.Length > 0 ? sum / ca.Length : double.NaN);
            }
            finally
            {
                UnityEngine.Object.Destroy(ta);
                UnityEngine.Object.Destroy(tb);
            }
        }

        // GF-BUGS-1 item 2: the move frames' main-thread parts since the last ResetChartRows (S0FieldHost.Move*MsMax)
        private void MoveParts(string q)
        {
            Emit(q + "move_part.follow_ms", S0FieldHost.MoveFollowMsMax);
            Emit(q + "move_part.log_ms", S0FieldHost.MoveLogMsMax);
            Emit(q + "move_part.precull_ms", S0FieldHost.MovePreCullMsMax);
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
