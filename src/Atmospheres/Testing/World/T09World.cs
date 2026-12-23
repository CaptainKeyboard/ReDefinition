using System;
using System.Collections.Generic;
using ReDefinition.Core;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // Whether the flight scene is ready for placements (the world and the series probes ask it; a test replaces it, through SeriesProbe.FlightReadyState).
    internal static class T09Flight
    {
        internal static Func<bool> ReadyState = () => HighLogic.LoadedScene == GameScenes.FLIGHT && FlightGlobals.ready && FlightGlobals.fetch != null && FlightGlobals.ActiveVessel != null;
    }

    // The pose of the vessel and the flight camera at one moment. Heights are metres over sea level and over the terrain below the point (the ocean counts
    // as terrain at sea level); the aim is the camera's forward direction against the local north and up at the camera.
    internal struct T09Pose
    {
        internal double VesselAsl, VesselAgl, CameraAsl, CameraAgl, CameraToVesselM, AzimuthDeg, ElevationDeg;
        // How far the vessel is from the point the hold keeps it at (metres); 0 where no hold has an anchor yet.
        internal double DriftM;
    }

    // What the probes (G0Probe, S0Probe) ask of the running game: the vessel put at a place in the air and held there, and the flight camera.
    internal sealed class KspT09World
    {
        private ReconHost host;
        private bool holding;

        public double TerrainAltitude(double lat, double lon)
        {
            return GameGlobals.ActiveVessel.mainBody.TerrainAltitude(lat, lon, true);
        }

        // The vessel the last placement moved: the hold acts on it and on no other (a switch of the active vessel, an EVA or a staging
        // must not make the hold teleport another vessel).
        private Vessel placedVessel;

        // The active vessel is not the one that was placed.
        private bool PlacedVesselLost
        {
            // The null of the C# reference, not Unity's: a vessel the game destroyed after the placement compares equal to null in Unity and is still the vessel that was placed.
            get
            {
                if (ReferenceEquals(placedVessel, null)) return false;
                return placedVessel == null || GameGlobals.ActiveVessel != placedVessel || placedVessel.state == Vessel.State.DEAD;
            }
        }

        // The main mod's interface, through which the placement reports its cut (Frame.RequestHistoryReset).
        private ApiBridge resetBridge;

        // The vessel at rest in the air over the site, upright; the hold keeps its velocity at the body's rotation until StopHold.
        public void PlaceVessel(double lat, double lon, double altitude)
        {
            Vessel vessel = GameGlobals.ActiveVessel;
            placedVessel = vessel;
            CelestialBody body = vessel.mainBody;
            Vector3d up = body.GetSurfaceNVector(lat, lon);
            Vector3d place = body.GetWorldSurfacePosition(lat, lon, altitude);
            vessel.SetPosition(place);
            // The placement is a jump of the camera that keeps its target and parent, which the camera cuts do not see (CameraCuts): reported as a mod reports its cut, so the upscaler,
            // frame generation and the cloud history begin anew instead of carrying a history from another place across it.
            if (resetBridge == null) resetBridge = new ApiBridge();
            resetBridge.RequestHistoryReset("probe placement");
            vessel.SetRotation(Quaternion.FromToRotation(Vector3.up, (Vector3)up));
            FloatingOrigin.SetOffset(place);
            Krakensbane.ResetVelocityFrame(true);
            vessel.SetWorldVelocity(body.getRFrmVel(vessel.GetWorldPos3D()));
            CheatOptions.IgnoreMaxTemperature = true;
            CheatOptions.NoCrashDamage = true;
            FreezeParts(vessel);
            // The hold starts again for this view: it waits until the vessel's centre of mass really stands at the placed point, then anchors there (T09Hold).
            // No engine may push the vessel out of the pose: start 42's vessel climbed from 4.6 km to 23 km in 25 s.
            Hold.Begin(lat, lon, altitude);
            try
            {
                FlightInputHandler.state.mainThrottle = 0f;
                foreach (ModuleEngines engine in vessel.FindPartModulesImplementing<ModuleEngines>())
                {
                    if (engine.EngineIgnited) engine.Shutdown();
                }
            }
            catch (Exception) { /* a vessel without engines or an input handler that is not there yet: nothing to shut down */ }
        }

        // The parts of the placed vessel are held kinematic (no forces, no joint loads) for as long as the placement stands, as LandProbe.Hover holds its capsule. A loaded rocket put in
        // the air and held by repeated SetPosition lost 14 of 64 parts at once in K-T2 (Parsek: radial decoupler, fuel tanks and a landing leg 'JointBreak', 0.1 s after the
        // placement, the vessel unpacked for 40 s by then); a pad vessel placed while still packed was snapped 308 m down at its unpacking and shed 25 debris vessels (K-V1, K-S1,
        // K-S2). StopHold gives the parts back to the physics.
        private readonly List<Rigidbody> frozen = new List<Rigidbody>();
        private static int frozenParts;

        private void FreezeParts(Vessel vessel)
        {
            ThawParts();
            try
            {
                foreach (Part part in vessel.parts)
                {
                    foreach (Rigidbody rb in new[] { part.Rigidbody, part.servoRb })
                    {
                        if (rb == null || rb.isKinematic) continue;
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                        rb.isKinematic = true;
                        frozen.Add(rb);
                    }
                }
                frozenParts = frozen.Count;
                AtmospheresLog.Say("vessel hold: " + frozen.Count + " of " + vessel.parts.Count + " parts of " + vessel.vesselName + " held kinematic while the placement stands");
            }
            catch (Exception e)
            {
                AtmospheresLog.Say("vessel hold: the parts could not be held kinematic (" + e.GetType().Name + " " + e.Message + ")");
            }
        }

        private void ThawParts()
        {
            foreach (Rigidbody rb in frozen)
                if (rb != null) rb.isKinematic = false;
            frozen.Clear();
            frozenParts = 0;
        }

        public void StartHold()
        {
            if (holding) return;
            holding = true;
            host = ReconHost.Get();
            host.PerFrame.Add(HoldVessel);
            host.PerFixed.Add(HoldVesselStep);
        }

        public void StopHold()
        {
            if (host != null)
            {
                host.PerFrame.Remove(HoldVessel);
                host.PerFixed.Remove(HoldVesselStep);
            }
            holding = false;
            ThawParts();
            placedVessel = null;
        }

        // The hold (T09Hold) on the active vessel: reads its centre of mass, sets its position, keeps the ground's velocity.
        private sealed class KspHoldVessel : IHoldVessel
        {
            public void Read(out double lat, out double lon, out double alt)
            {
                Vessel v = GameGlobals.ActiveVessel;
                v.mainBody.GetLatLonAlt(v.GetWorldPos3D(), out lat, out lon, out alt);
            }

            public void Set(double lat, double lon, double alt)
            {
                Vessel v = GameGlobals.ActiveVessel;
                v.SetPosition(v.mainBody.GetWorldSurfacePosition(lat, lon, alt));
            }

            public double Distance(double lat1, double lon1, double alt1, double lat2, double lon2, double alt2)
            {
                CelestialBody body = GameGlobals.ActiveVessel.mainBody;
                return (body.GetWorldSurfacePosition(lat1, lon1, alt1) - body.GetWorldSurfacePosition(lat2, lon2, alt2)).magnitude;
            }

            public void KeepVelocity()
            {
                Vessel v = GameGlobals.ActiveVessel;
                try { FlightInputHandler.state.mainThrottle = 0f; } catch (Exception) { /* no input handler */ }
                // Kinematic parts take no velocity; they stand where they were put.
                if (frozenParts > 0) return;
                v.SetWorldVelocity(v.mainBody.getRFrmVel(v.GetWorldPos3D()));
                // No spin either: a part that turns takes the vessel's centre of mass and the camera's anchor with it.
                try
                {
                    foreach (Part p in v.parts)
                    {
                        Rigidbody rb = p.Rigidbody;
                        if (rb != null && !rb.isKinematic) rb.angularVelocity = Vector3.zero;
                    }
                }
                catch (Exception) { /* parts not built yet */ }
            }
        }

        private T09Hold hold;
        private T09Hold Hold { get { return hold ?? (hold = new T09Hold(new KspHoldVessel(), m => AtmospheresLog.Say(m))); } }

        // The vessel stands at the placed point and the hold is anchored there.
        public bool HoldReached { get { return Hold.Reached; } }

        // Every frame. Setting the velocity alone did not hold the vessel in start 42 (it left the pose within seconds: east at the body's rotation speed at 265 m, then
        // upward at up to 1.6 km/s at 4.6 km, shedding its stages on the way); the position is what the pictures and the timing depend on, so the hold owns it.
        private void HoldVessel()
        {
            if (!T09Flight.ReadyState()) return;
            Vessel v = GameGlobals.ActiveVessel;
            if (v == null || v.mainBody == null || PlacedVesselLost) return;
            Hold.Tick();
        }

        // Before every physics step: the command and the ground's velocity again (the game moved the vessel 3.5 m a step between two per-frame ticks in start 44).
        private void HoldVesselStep()
        {
            if (!T09Flight.ReadyState()) return;
            Vessel v = GameGlobals.ActiveVessel;
            if (v == null || v.mainBody == null || PlacedVesselLost) return;
            Hold.FixedTick();
        }

        // Where the vessel and the flight camera are now, all in one read.
        public T09Pose ReadPose()
        {
            Vessel v = GameGlobals.ActiveVessel;
            CelestialBody body = v.mainBody;
            Camera cam = FlightCamera.fetch.mainCamera;
            var pose = new T09Pose();
            double lat, lon, alt;
            Vector3d vesselPos = v.GetWorldPos3D();
            body.GetLatLonAlt(vesselPos, out lat, out lon, out alt);
            pose.VesselAsl = alt;
            pose.VesselAgl = alt - body.TerrainAltitude(lat, lon, true);
            Vector3d camPos = cam.transform.position;
            body.GetLatLonAlt(camPos, out lat, out lon, out alt);
            pose.CameraAsl = alt;
            pose.CameraAgl = alt - body.TerrainAltitude(lat, lon, true);
            pose.CameraToVesselM = (camPos - vesselPos).magnitude;
            CameraAim(out pose.AzimuthDeg, out pose.ElevationDeg);
            pose.DriftM = Hold.DriftM();
            return pose;
        }

        // The mode whose heading and pitch are relative to the local horizon (above the atmosphere AUTO resolves to ORBITAL, whose axes are the inertial frame's).
        public void UseFreeCamera()
        {
            FlightCamera.fetch.mode = FlightCamera.Modes.FREE;
        }

        // The sun's elevation over the vessel's horizon in degrees.
        public double SunElevationDeg()
        {
            Vessel v = GameGlobals.ActiveVessel;
            CelestialBody sun = GameGlobals.Sun;
            if (sun == null || v == null || v.mainBody == null) return 90.0;
            Vector3d toSun = (sun.position - v.GetWorldPos3D()).normalized;
            Vector3d up = (v.GetWorldPos3D() - v.mainBody.position).normalized;
            return Math.Asin(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(toSun, up)))) * 180.0 / Math.PI;
        }

        // The flight camera: compass heading and elevation of its view (0 north, 90 east).
        public void CameraAim(out double azimuthDeg, out double elevationDeg)
        {
            Camera cam = FlightCamera.fetch.mainCamera;
            CelestialBody body = FlightGlobals.currentMainBody;
            Vector3d forward = cam.transform.forward;
            Vector3d up = ((Vector3d)cam.transform.position - body.position).normalized;
            Vector3d axis = body.RotationAxis.normalized;
            Vector3d north = (axis - up * Vector3d.Dot(axis, up)).normalized;
            Vector3d east = Vector3d.Cross(up, north);
            azimuthDeg = Math.Atan2(Vector3d.Dot(forward, east), Vector3d.Dot(forward, north)) * 180.0 / Math.PI;
            elevationDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(forward, up)))) * 180.0 / Math.PI;
        }

        public float CameraHeading
        {
            get { return FlightCamera.fetch.camHdg; }
            set { FlightCamera.fetch.camHdg = value; }
        }

        public float CameraPitch
        {
            get { return FlightCamera.fetch.camPitch; }
            set { FlightCamera.fetch.camPitch = value; }
        }

        public void SetCameraDistance(double distance)
        {
            FlightCamera fc = FlightCamera.fetch;
            fc.maxDistance = Mathf.Max(fc.maxDistance, (float)distance + 100f);
            fc.minDistance = Mathf.Min(fc.minDistance, (float)distance);
            fc.SetDistanceImmediate((float)distance);
        }

        // The vertical field of view of the flight camera (degrees).
        public double CameraFovDeg { get { return FlightCamera.fetch.mainCamera.fieldOfView; } }

        // The pixel size of the flight camera; false where there is none.
        public bool CameraPixelSize(out int width, out int height)
        {
            Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            width = height = 0;
            if (cam == null) return false;
            width = cam.pixelWidth;
            height = cam.pixelHeight;
            return true;
        }
    }
}
