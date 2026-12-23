using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // GF5 IN GAME (gf-pkg-5 item 3; GF-PKG-4 code check F7: "GF5 stays OPEN until a non-home picture and a VRAM home -> SOI -> home row
    // exist"; global-feed DESIGN 4 GF5 Done). The k20c start's cell gf5.rebind:
    //   home   the host drawing over the home body: bound_body, body_rebinds, the field's GPU resources (S0FieldHost.FieldGpuObjects /
    //          FieldGpuBytes, counted from the renderer's textures, targets and buffer), Unity's texture memory (Texture.currentTextureMemory;
    //          the driver's counter reads 0 in KSP's release player, G0Memory) and the host status;
    //   other  the pod set on an orbit of the first of S0Cells.RebindBodies the game has (else the first atmospheric body that is not the
    //          home body), then held over that body's subsolar point at RebindAltitudeAtmospheres atmosphere depths, the camera 30 deg
    //          down; the wait until the host is bound there and draws (S0Cells.RebindWaitSeconds: the first visit calibrates the body's
    //          tables), a settle, a window (fps, field segments), the screen's cloud opacity, the same rows and a picture. A body whose
    //          weather the generator refuses stays off (BodyOff, D-GF-6 (5)): the rows and the picture say so;
    //   back   the pod set on an orbit of the home body and held over the subsolar point at the rim pose's altitude, the wait for the rebind home
    //          and its draw (S0Cells.ReturnWaitSeconds), the same rows, the screen opacity and a picture;
    //   leak   back minus home of the GPU objects, the GPU bytes and the texture memory (the release path is the switch-off path: 0, 0, ~0).
    // Every orbit set and placement is the probe's own work (the apply records' mark with its lead).
    internal sealed partial class S0Probe
    {
        private IEnumerable<ProbeWait> BodyRebindCell(string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            CelestialBody home = GameGlobals.HomeBody;
            CelestialBody other = RebindTarget(home);
            if (home == null || other == null || GameGlobals.ActiveVessel == null || FlightGlobals.fetch == null)
            {
                Row(p + "state", "not run: " + (home == null ? "no home body" : other == null ? "no other atmospheric body" : "no vessel"));
                yield break;
            }
            // the start's overcast force (item 4's cells) off: the other body and the home body again run their natural weather
            WeatherHost.ForceOvercast = false;
            RestoreDefaults();
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            Row(p + "other_body", other.bodyName);
            BodyRows(p + "home.");
            int objects0 = S0FieldHost.FieldGpuObjects;
            long bytes0 = S0FieldHost.FieldGpuBytes;
            double tex0 = TextureMemoryMb();
            int rebinds0 = S0FieldHost.BodyRebinds;

            // home -> the other body
            double alt = System.Math.Max(other.atmosphereDepth * S0Cells.RebindAltitudeAtmospheres, 0.1 * other.Radius);
            foreach (ProbeWait w in OrbitAndHold(p + "other.", other, alt)) yield return w;
            MarkDraws();
            double t0 = Time.realtimeSinceStartup;
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.BoundBody == other.bodyName && (HostDraws() || S0FieldHost.BodyRebinds > rebinds0 && BodyOffNow()),
                         S0Cells.RebindWaitSeconds)) yield return w;
            Emit(p + "other.rebind_wait_s", Time.realtimeSinceStartup - t0);
            Emit(p + "other.rebound", S0FieldHost.BoundBody == other.bodyName ? 1.0 : 0.0);
            MarkDraws();
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "other.host_draws", scenes.Waited);
            // k20c 20261219-104501: Laythe was refused by the generator (D-MOD-1 snapshot ring, until G6) and stayed off as designed
            // (D-GF-6 (5)); the gate is "draws or a designed BodyOff", the reason stays in other.host_status. Since G6 (GPF-1) Laythe's keyframe
            // fits the ring (498 slots), so the next k20c should show it drawing (D-GF-39)
            bool bodyOff = BodyOffNow();
            Emit(p + "other.body_off", bodyOff ? 1.0 : 0.0);
            Emit(p + "other.draws_or_off", scenes.Waited || bodyOff ? 1.0 : 0.0);
            foreach (ProbeWait w in RebindWindow(p, "other")) yield return w;
            BodyRows(p + "other.");
            if (!bodyOff) foreach (ProbeWait w in WeatherPicture(p, "other")) yield return w;

            // the other body -> home
            int rebinds1 = S0FieldHost.BodyRebinds;
            foreach (ProbeWait w in OrbitAndHold(p + "back.", home, S0Cells.RimAltitudeM)) yield return w;
            MarkDraws();
            t0 = Time.realtimeSinceStartup;
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.BoundBody == home.bodyName && S0FieldHost.BodyRebinds > rebinds1 && HostDraws(),
                         S0Cells.ReturnWaitSeconds)) yield return w;
            Emit(p + "back.rebind_wait_s", Time.realtimeSinceStartup - t0);
            // code check F2: rebound only with a real rebind home (the name alone reads 1 without one)
            Emit(p + "back.rebound", S0FieldHost.BoundBody == home.bodyName && S0FieldHost.BodyRebinds > rebinds1 ? 1.0 : 0.0);
            MarkDraws();
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "back.host_draws", scenes.Waited);
            var holder = new double[1];
            foreach (ProbeWait w in ScreenOpacity(holder)) yield return w;
            Emit(p + "back.screen_opacity", holder[0]);
            BodyRows(p + "back.");
            foreach (ProbeWait w in Picture(p, "back")) yield return w;
            foreach (ProbeWait w in WeatherPicture(p, "back")) yield return w;

            // the leak rows (home -> other -> home)
            Emit(p + "leak.gpu_objects_diff", S0FieldHost.FieldGpuObjects - objects0);
            Emit(p + "leak.gpu_bytes_diff", S0FieldHost.FieldGpuBytes - bytes0);
            Emit(p + "leak.texture_memory_mb_diff", TextureMemoryMb() - tex0);
            Emit(p + "body_rebinds_in_cell", S0FieldHost.BodyRebinds - rebinds0);
            RestoreDefaults();
        }

        // The body's weather on the screen (k20n 20261223-205029: the picture "back" was taken 4 s after the bind, 3 s before the first keyframe,
        // without a cloud): the wait for the first front with its fade ended, and a second picture
        private IEnumerable<ProbeWait> WeatherPicture(string p, string state)
        {
            double t0 = Time.realtimeSinceStartup;
            foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChainBound && !S0FieldHost.ChainFading, S0Cells.RebindWeatherSeconds)) yield return w;
            Emit(p + state + ".weather_shown", scenes.Waited);
            Emit(p + state + ".weather_shown_s", Time.realtimeSinceStartup - t0);
            foreach (ProbeWait w in Picture(p, state + "_weather")) yield return w;
        }

        // the first of S0Cells.RebindBodies the game has with an atmosphere, else the first atmospheric body that is not the home body
        private static CelestialBody RebindTarget(CelestialBody home)
        {
            List<CelestialBody> bodies = GameGlobals.Bodies;
            if (bodies == null || home == null) return null;
            foreach (string name in S0Cells.RebindBodies)
                foreach (CelestialBody b in bodies)
                    if (b != null && b != home && b.atmosphere && b.bodyName == name) return b;
            foreach (CelestialBody b in bodies)
                if (b != null && b != home && b.atmosphere && b.orbit != null) return b;
            return null;
        }

        // the pod on a circular orbit of body at alt (SetShipOrbit: the SOI changes at once), then held over the body's subsolar point at
        // alt with the camera 30 deg down (the field draws the lit face); both the probe's own work
        private IEnumerable<ProbeWait> OrbitAndHold(string q, CelestialBody body, double alt)
        {
            world.StopHold();
            try
            {
                foreach (ProbeWait w in BeginProbeWork()) yield return w;
                FlightGlobals.fetch.SetShipOrbit(body.flightGlobalsIndex, 0.0, body.Radius + alt, 0.0, 0.0, 0.0, 0.0, Planetarium.GetUniversalTime());
                yield return ProbeWait.Seconds(5.0);
                // KSP unpacks the pod 7 to 10 s after the orbit is set; before that a placement finds no flight, and the pod went round to the night
                // side while the field was built (k20n 20261223-205029: S0.place...rebind_other.error)
                foreach (ProbeWait w in scenes.WaitFor(scenes.FlightReady, S0Cells.RebindUnpackSeconds)) yield return w;
            }
            finally
            {
                MarkProbeWork(false);
            }
            Vessel v = GameGlobals.ActiveVessel;
            Row(q + "main_body", v != null && v.mainBody != null ? v.mainBody.bodyName : "");
            double lat, lon;
            Subsolar(body, out lat, out lon);
            Row(q + "place", "lat " + lat.ToString("0.000", CultureInfo.InvariantCulture) + " lon " + lon.ToString("0.000", CultureInfo.InvariantCulture)
                             + ", pod " + alt.ToString("0", CultureInfo.InvariantCulture) + " m over " + body.bodyName);
            foreach (ProbeWait w in scenes.Place(q.Replace('.', '_').TrimEnd('_'), lat, lon, alt, false, S0Views.CameraDistanceM, 30.0, 0.0)) yield return w;
        }

        // the point of the body its star stands over now (0, 0 without a star)
        private static void Subsolar(CelestialBody body, out double lat, out double lon)
        {
            CelestialBody star = GameGlobals.StarOf(body);
            lat = star != null ? body.GetLatitude(star.position) : 0.0;
            lon = star != null ? body.GetLongitude(star.position) : 0.0;
        }

        // a window (fps, field segments, frame tail), the screen's cloud opacity and a picture
        private IEnumerable<ProbeWait> RebindWindow(string p, string state)
        {
            string q = p + state + ".";
            var list = new List<G0Window>();
            foreach (ProbeWait w in SegmentWindow(list, S0Cells.CompareFrames)) yield return w;
            Segments(q, list);
            BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
            Summary(q + "frame", frame);
            Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
            FrameTail(q, list);
            var holder = new double[1];
            foreach (ProbeWait w in ScreenOpacity(holder)) yield return w;
            Emit(q + "screen_opacity", holder[0]);
            foreach (ProbeWait w in Picture(p, state)) yield return w;
        }

        private void BodyRows(string q)
        {
            Row(q + "bound_body", S0FieldHost.BoundBody ?? "");
            Emit(q + "body_rebinds", S0FieldHost.BodyRebinds);
            Row(q + "host_status", S0FieldHost.Status ?? "");
            Row(q + "field_input", S0FieldHost.FieldInput ?? "");
            Emit(q + "gpu_objects", S0FieldHost.FieldGpuObjects);
            Emit(q + "gpu_bytes", S0FieldHost.FieldGpuBytes);
            Emit(q + "gpu_mb", S0FieldHost.FieldGpuBytes / 1048576.0);
            // split check rev 2 R3: the session cache held over another body (outside gpu_bytes) and the staging pool
            SessionCacheRows(q);
            Emit(q + "texture_memory_mb", TextureMemoryMb());
        }

        // Unity's texture memory of the process now (every texture, not only the field's: the context row of the leak check)
        private static double TextureMemoryMb()
        {
            return Texture.currentTextureMemory / 1048576.0;
        }

        // the host ended without drawing on the bound body: GF5's BodyOff (S0FieldHost: "on, no weather on <body>: ...") or a failed build
        private static bool BodyOffNow()
        {
            string s = S0FieldHost.Status ?? "";
            return s.IndexOf("no weather on", System.StringComparison.Ordinal) >= 0 || s.IndexOf("fail", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
