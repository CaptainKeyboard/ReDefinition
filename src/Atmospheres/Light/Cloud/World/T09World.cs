using System;
using System.IO;
using ReDefinition.Core;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // What the K-T2 probe asks of the running game: the scene, the vessel, the flight camera, the window, the clock and EVE. T09Probe reads the game
    // only through this interface so that tests/ReDefinition.Tests/Atmospheres/T09 can drive the whole scenario with a fake world (the engine
    // cannot run in a test). KspT09World is the one the game uses; each member is the call the probe made before the seam existed.
    internal interface IT09World
    {
        // Null while the game is in the flight scene; else the scene's name (the probe ends when it is left).
        string SceneNotFlight();
        bool FlightCameraPresent();
        // The active vessel is loaded, unpacked and has a main body.
        bool VesselUnpacked();

        bool BodyHasAtmosphere { get; }
        int BodyIndex { get; }
        double BodyRadius { get; }
        double VesselLatitude { get; }
        double VesselLongitude { get; }
        double TerrainAltitude(double lat, double lon);

        double VesselAltitude { get; }
        // Situation and packed state, for the placement lines.
        string VesselState { get; }
        // The vessel at rest in the air over the site, upright; the hold keeps its velocity at the body's rotation until StopHold.
        void PlaceVessel(double lat, double lon, double altitude);
        void StartHold();
        void StopHold();
        // -t09Skies: the active vessel's root where it stands before the first placement (on the pad), and putting the placed vessel back there with its parts still held
        // kinematic (StopHold lets them go some frames later). Without it a sky's end let the vessel go in the air and the next sky's time jump tore it apart (PRUEFPROTOKOLL 452).
        void RememberStartPose();
        bool ReturnToStartPose();
        // The sun's elevation over the vessel's horizon in degrees.
        double SunElevationDeg();
        // The cover of EVE's own volumetric layers (True Volumetric Clouds as shipped) over the site at the clock's time, 0 to 1; below 0 where EVE cannot be read.
        double EveCoverOver(double lat, double lon);

        // -t09DrawnCover (T09ProbeDrawn.cs): what the clouds draw over the fan of a view. The own pass's layers (name, the height over sea level at which the field is asked for
        // the layer's map); empty where the pass has no stack.
        System.Collections.Generic.IList<T09DrawnLayer> OwnDrawnLayers();
        // Own layer l's coverage at a place for a universal time the clock need not stand at: the generator's own layer lookup (LayerCoupling.Coverage at the layer's height,
        // the function the layer maps are made of), a low stratiform layer (the low stratiform rule) only where precipitation falls, at most the column's cover (the combination scales
        // the layers down to it). Without the meso pattern, the cells and the fog rule: a forecast to rank times by, not what is drawn. NaN where the field cannot answer.
        double ForecastLayerCover(int layer, double latDeg, double lonDeg, double ut);
        // Own layer l's coverage at a place as the pass holds it now (the CPU mirror of the maps it draws, every rule applied); NaN where there is no stack.
        double DrawnLayerCover(int layer, double latDeg, double lonDeg);
        // Whether the field's maps the pass fetches (the shared cover, the precipitation, each layer's map) were made for the clock's time; why names the first that was not.
        bool FieldMapsAtClock(out string why);
        // Whether the pass's maps stand: every layer on its own map and the shown maps at their goal (OwnCloudModule.ProbeMapsAtGoal).
        bool OwnMapsAtGoal(out string why);
        // Asks the pass for a map round that snaps the shown maps to their goal (OwnCloudModule.PokeMapFetch), and the rounds it finished (-1: no pass).
        void RequestMapSnap();
        int OwnMapRounds { get; }
        // EVE's volumetric layers of the body (the pack's sky, not the painter's layer), heights over sea level at the middle of the shell; empty where EVE cannot be read.
        System.Collections.Generic.IList<T09DrawnLayer> EveDrawnLayers();
        // EVE layer l's coverage at a place at the clock's time (the densest of a quarter, half and three quarters of its shell, as EveCoverOver reads it); NaN where it cannot.
        double EveLayerCover(int layer, double latDeg, double lonDeg);

        // Where the vessel and the flight camera are now, all in one read (the camera the pass draws into and the picture is read from): used at the
        // end of every dwell and around every capture, because the placement check alone says only where the vessel stood a few seconds earlier.
        T09Pose ReadPose();
        // How often the hold moved the vessel back since the last placement and the largest distance it had drifted (metres).
        int HoldCorrections { get; }
        double HoldWorstDriftM { get; }
        // The vessel stands at the placed point and the hold is anchored there; and the hold's state in words (for the log).
        bool HoldReached { get; }
        // The vessel has stood within the hold's tolerance for a stretch of frames in a row: a picture may be taken.
        bool HoldStable { get; }
        string HoldStatus { get; }
        // The flight camera's mode as the game names it (AUTO and the mode it resolves to), and forcing the mode whose heading and pitch are relative to the
        // local horizon (above the atmosphere AUTO resolves to ORBITAL, whose axes are the inertial frame's).
        string CameraModeText { get; }
        void UseFreeCamera();

        // The flight camera: compass heading and elevation of its view (0 north, 90 east).
        void CameraAim(out double azimuthDeg, out double elevationDeg);
        float CameraHeading { get; set; }
        float CameraPitch { get; set; }
        void SetCameraDistance(double distance);
        // The pixel size of the flight camera; false where there is none.
        bool CameraPixelSize(out int width, out int height);

        int ScreenWidth { get; }
        int ScreenHeight { get; }
        int VSyncCount { get; set; }
        int TargetFrameRate { get; set; }
        int FrameCount { get; }
        // The last frame's real duration in milliseconds (Time.unscaledDeltaTime).
        double LastFrameMs { get; }
        // False once the graphics device is gone (a driver reset, DXGI_ERROR_DEVICE_REMOVED): a readback of a 4x4 render texture fails. Every frame after that draws
        // nothing, so its timings and pictures are void.
        bool GpuDeviceAlive();
        double UniversalTime { get; set; }
        // The pinned capture (-t09Pin, T09ProbePin.cs): holds the universal time at ut before every physics step and every frame's end, until a call with NaN lets it run again.
        void PinClock(double ut);
        // The game time one physics step covers (the fixed step times the warp): the most a pinned clock may move within a frame.
        double PhysicsStepS { get; }
        // The host the end-of-frame reads of the pinned capture run on (the probe's ReconHost); null where the world has none (the tests).
        MonoBehaviour EndOfFrameHost { get; }

        // TVC (EVE's layers).
        bool ScattererLoaded { get; }
        bool EveAvailable { get; }
        int VolumetricLayerCount { get; }
        // EVE's renderer is the effective cloud source and a layer is bound to the maps.
        bool EveLayerBound { get; }
        string EveStatusText { get; }
        bool EveRendererReady { get; }
        int EveLayersBound { get; }
        int EveFailureLines { get; }

        // Whether a moon or planet lights the clouds from the camera's place.
        bool MoonProviderAnswers();

        // The pictures (T09Pictures.cs). Null where the folder can take them; else the reason it cannot (not writable, nearly full).
        string PicturesFolderProblem();
        // Starts the read of the flight camera's picture at the end of this frame; false where no read can start.
        bool CaptureBegin();
        // The same, and the read keeps the raw values (T09Image.Raw) whatever KeepRaw says: the noise read of K-T2 (T09ProbeNoise.cs).
        bool CaptureBeginRaw();
        bool CaptureBusy { get; }
        // The picture read (linear colours, row 0 at the bottom), or null where the read failed. Taken once.
        T09Image CaptureTake();
        // Switches the aid view of the own pass on (the layer shader's optical-depth picture over the scene); false where the pass has none.
        bool AidOn();
        void AidOff();
        // K-T2d: the vertical field of view of the flight camera (degrees), the raw copy of the next read (T09Image.Raw: the values as the target held them),
        // and the log lines about the light and the target (key, text).
        double CameraFovDeg { get; }
        // Which layers the pass draws (bit i = layer i; 0 = all): a mask that names no layer gives the baseline frame with the pass still running.
        void SetLayerMask(int mask);
        // K-T2d: the pass's layers at a place (CPU map, GPU map, the layer's numbers, the model's closed share at the view's slant for each shift); null where there is no stack.
        T09LayerReport ReadLayers(double latDeg, double lonDeg, double slant, float[] shifts);
        // E40 look starts: the stack's layers, tables, the pass's noise parameters and the CPU maps at the vessel and anywhere (for the oracle's expectation and the map profile along
        // the view); null where there is no stack.
        T09LookInput ReadLookInput();
        bool KeepRaw { get; set; }
        System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> EnvironmentLines();
        // Writes the picture as a PNG named name, scaled down by the whole factor; returns the size of the file, throws where it cannot write.
        long SavePicture(string name, T09Image image, int factor);
    }

    // A layer the drawn-cover estimate crosses (T09DrawnCover): its name, the height over sea level of its middle, and of its bottom and top (a camera between them sits in
    // the layer; equal: not known, the layer is a shell at its middle).
    internal sealed class T09DrawnLayer
    {
        internal string Name = "";
        internal double MidM, BottomM, TopM;
    }

    // The pose of the vessel and the flight camera at one moment. Heights are metres over sea level and over the terrain below the point (the ocean counts
    // as terrain at sea level); the aim is the camera's forward direction against the local north and up at the camera.
    internal struct T09Pose
    {
        internal double VesselAsl, VesselAgl, CameraAsl, CameraAgl, CameraToVesselM, AzimuthDeg, ElevationDeg;
        // How far the vessel is from the point the hold keeps it at (metres); 0 where no hold has an anchor yet.
        internal double DriftM;
    }

    // A picture the probe read from the flight camera.
    internal sealed class T09Image
    {
        internal int Width, Height;
        internal Color[] Pixels;
        // The values as the camera target held them (no gamma step), where the read asked for them (IT09World.KeepRaw); else null.
        internal Color[] Raw;
    }

    // K-T2d start 50: one layer of the pass's stack at the site, for the per-layer diagnosis. The CPU values are the stack's maps (the mirror every CPU reader sees), the GPU values the
    // bytes the module holds for the pass (the slewed copy that is uploaded, and the target it moves toward); NaN where they cannot be read.
    internal sealed class T09LayerInfo
    {
        internal int Index;
        internal string Name = "", Group = "", TypeName = "";
        internal float Coverage, Softness, NoiseAmount, SigmaPerM, ThicknessM, MapShiftDeg;
        internal float CpuCover = float.NaN, CpuType = float.NaN;
        internal float GpuCover = float.NaN, GpuType = float.NaN, GpuGoalCover = float.NaN, GpuGoalType = float.NaN;
        // The GPU bytes read where the pass's own sample lands (the map frame applied to the camera's position from the planet's centre, as the shader's MapUv does).
        internal float ShaderCover = float.NaN, ShaderType = float.NaN;
        internal double EquivalentThicknessM;
        // CloudCoverModel.LayerClosed at the CPU map value for each requested coverage shift.
        internal double[] ModelClosed = new double[0];
    }

    internal sealed class T09LayerReport
    {
        internal string StackKey = "";
        internal bool Cold;
        // Where the pass's sample of the camera's sub-point lands in the maps (degrees; NaN where it was not computed) against where the CPU readers look (the vessel's place).
        internal double ShaderLatDeg = double.NaN, ShaderLonDeg = double.NaN, CpuLatDeg = double.NaN, CpuLonDeg = double.NaN;
        internal readonly System.Collections.Generic.List<T09LayerInfo> Layers = new System.Collections.Generic.List<T09LayerInfo>();
    }

    // The game's own world: the calls T09Probe made directly before the seam.
    internal sealed class KspT09World : IT09World
    {
        private ReconHost host;
        private bool holding;

        public string SceneNotFlight()
        {
            return HighLogic.LoadedScene == GameScenes.FLIGHT ? null : HighLogic.LoadedScene.ToString();
        }

        public bool FlightCameraPresent()
        {
            return FlightCamera.fetch != null;
        }

        public bool VesselUnpacked()
        {
            Vessel v = GameGlobals.ActiveVessel;
            return v.loaded && !v.packed && v.mainBody != null;
        }

        public bool BodyHasAtmosphere { get { return GameGlobals.ActiveVessel.mainBody.atmosphere; } }
        public int BodyIndex { get { return GameGlobals.ActiveVessel.mainBody.flightGlobalsIndex; } }
        public double BodyRadius { get { return GameGlobals.ActiveVessel.mainBody.Radius; } }
        public double VesselLatitude { get { return GameGlobals.ActiveVessel.latitude; } }
        public double VesselLongitude { get { return GameGlobals.ActiveVessel.longitude; } }

        public double TerrainAltitude(double lat, double lon)
        {
            return GameGlobals.ActiveVessel.mainBody.TerrainAltitude(lat, lon, true);
        }

        public double VesselAltitude { get { return GameGlobals.ActiveVessel.altitude; } }

        public string VesselState
        {
            get
            {
                Vessel v = GameGlobals.ActiveVessel;
                return "situation " + v.situation + ", packed " + v.packed;
            }
        }

        // The vessel the last placement moved: the hold and the restore act on it and on no other (a switch of the active vessel, an EVA or a staging with the viewer open
        // must not make the hold teleport another vessel).
        internal Vessel PlacedVessel { get; private set; }

        // The active vessel is not the one that was placed.
        internal bool PlacedVesselLost
        {
            // The null of the C# reference, not Unity's: a vessel the game destroyed after the placement compares equal to null in Unity and is still the vessel that was placed.
            get
            {
                if (ReferenceEquals(PlacedVessel, null)) return false;
                return PlacedVessel == null || GameGlobals.ActiveVessel != PlacedVessel || PlacedVessel.state == Vessel.State.DEAD;
            }
        }

        // The root of the vessel as Vessel.SetPosition and SetRotation set it (vesselTransform), as a place on its body and a rotation relative to the body's frame: what the restore
        // puts back exactly. (The hold and PlaceVessel speak of the centre of mass, which lies about 10 m from the root of a rocket: restoring the centre-of-mass altitude through
        // the root put the vessel 10.6 m low and it broke at the close, K-V1 'wide' of 2026-11-15.)
        internal struct RootPose
        {
            internal bool Valid;
            internal double Latitude, Longitude, Altitude;
            internal Quaternion Relative;
        }

        internal static RootPose ReadRoot(Vessel vessel)
        {
            var pose = new RootPose();
            try
            {
                if (vessel == null || vessel.vesselTransform == null || vessel.mainBody == null) return pose;
                vessel.mainBody.GetLatLonAlt(vessel.vesselTransform.position, out pose.Latitude, out pose.Longitude, out pose.Altitude);
                pose.Relative = Quaternion.Inverse(vessel.mainBody.bodyTransform.rotation) * vessel.vesselTransform.rotation;
                pose.Valid = true;
            }
            catch (Exception)
            {
                pose.Valid = false;
            }
            return pose;
        }

        // Puts the placed vessel's root back where ReadRoot found it, at rest, with its parts still held kinematic: the caller lets them go (StopHold) a few frames later. The hold is
        // off meanwhile: it drives the centre of mass to a point, and the root is what is put back.
        internal bool RestoreVessel(RootPose pose)
        {
            Vessel vessel = PlacedVessel;
            RemoveHoldCallbacks();
            if (vessel == null || vessel.state == Vessel.State.DEAD || !pose.Valid) return false;
            CelestialBody body = vessel.mainBody;
            Vector3d place = body.GetWorldSurfacePosition(pose.Latitude, pose.Longitude, pose.Altitude);
            vessel.SetRotation(body.bodyTransform.rotation * pose.Relative);
            vessel.SetPosition(place);
            FloatingOrigin.SetOffset(place);
            Krakensbane.ResetVelocityFrame(true);
            vessel.SetWorldVelocity(body.getRFrmVel(vessel.GetWorldPos3D()));
            return true;
        }

        private RootPose startPose;
        private Vessel startPoseVessel;

        public void RememberStartPose()
        {
            startPoseVessel = GameGlobals.ActiveVessel;
            startPose = ReadRoot(startPoseVessel);
            AtmospheresLog.Say("vessel start pose: " + (startPose.Valid ? "read (" + startPoseVessel.vesselName + ", " + startPoseVessel.parts.Count + " parts, altitude "
                + startPose.Altitude.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m)" : "not readable"));
        }

        public bool ReturnToStartPose()
        {
            bool ok = startPoseVessel != null && ReferenceEquals(PlacedVessel, startPoseVessel) && startPose.Valid && RestoreVessel(startPose);
            AtmospheresLog.Say("vessel start pose: " + (ok ? "put back (" + startPoseVessel.parts.Count + " parts)" : "could not be put back"));
            return ok;
        }

        private void RemoveHoldCallbacks()
        {
            if (host != null)
            {
                host.PerFrame.Remove(HoldVessel);
                host.PerFixed.Remove(HoldVesselStep);
            }
            holding = false;
        }

        // The main mod's interface, through which the placement reports its cut (Frame.RequestHistoryReset).
        private ApiBridge resetBridge;

        public void PlaceVessel(double lat, double lon, double altitude)
        {
            Vessel vessel = GameGlobals.ActiveVessel;
            PlacedVessel = vessel;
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
        private readonly System.Collections.Generic.List<Rigidbody> frozen = new System.Collections.Generic.List<Rigidbody>();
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
            RemoveHoldCallbacks();
            ThawParts();
            PlacedVessel = null;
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

        public int HoldCorrections { get { return Hold.Corrections; } }
        public double HoldWorstDriftM { get { return Hold.WorstDriftM; } }
        public bool HoldReached { get { return Hold.Reached; } }
        public bool HoldStable { get { return Hold.Stable; } }
        public string HoldStatus { get { return Hold.Status; } }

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

        public string CameraModeText
        {
            get
            {
                FlightCamera fc = FlightCamera.fetch;
                Vessel v = GameGlobals.ActiveVessel;
                return fc.mode == FlightCamera.Modes.AUTO && v != null ? "AUTO (" + FlightCamera.GetAutoModeForVessel(v) + ")" : fc.mode.ToString();
            }
        }

        public void UseFreeCamera()
        {
            FlightCamera.fetch.mode = FlightCamera.Modes.FREE;
        }

        public double SunElevationDeg()
        {
            Vessel v = GameGlobals.ActiveVessel;
            CelestialBody sun = GameGlobals.Sun;
            if (sun == null || v == null || v.mainBody == null) return 90.0;
            Vector3d toSun = (sun.position - v.GetWorldPos3D()).normalized;
            Vector3d up = (v.GetWorldPos3D() - v.mainBody.position).normalized;
            return Math.Asin(Math.Max(-1.0, Math.Min(1.0, Vector3d.Dot(toSun, up)))) * 180.0 / Math.PI;
        }

        // EVE's coverage read over the site and on a ring of EveCoverRingM around it, in each volumetric layer at a quarter, half and three quarters of its shell
        // (EVE's own CPU sample at the layer's rotation of this frame, which holds the type's height curve): per place the densest of the heights, per layer the
        // mean of the places, of the layers the most covered.
        private const double EveCoverRingM = 10000.0;
        private const int EveCoverRingPoints = 8;

        public double EveCoverOver(double lat, double lon)
        {
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null || !EveLayerAccess.Available) return -1.0;
            System.Collections.Generic.List<EveLayer> layers;
            try
            {
                layers = EveLayerAccess.Scan(body.bodyName, null, 0, null);
            }
            catch (Exception e)
            {
                AtmospheresLog.Failed("t09-eve-cover-scan", "scanning EVE's layers for the cover over the site failed", e);
                return -1.0;
            }
            if (layers == null || layers.Count == 0) return -1.0;
            double ringDeg = EveCoverRingM / (Math.PI * body.Radius / 180.0);
            double cosLat = Math.Max(0.05, Math.Cos(lat * Math.PI / 180.0));
            double best = 0.0;
            foreach (EveLayer layer in layers)
            {
                // The layer our own configs add for the painter (Clouds-<body>.cfg, ReDefinition-Atmospheres-<body>) is not the pack's sky.
                if (layer.Name != null && layer.Name.StartsWith("ReDefinition-Atmospheres-", StringComparison.Ordinal)) continue;
                double sum = 0.0;
                for (int i = 0; i <= EveCoverRingPoints; i++)
                {
                    double a = i * 2.0 * Math.PI / EveCoverRingPoints;
                    double pLat = i == EveCoverRingPoints ? lat : lat + ringDeg * Math.Cos(a);
                    double pLon = i == EveCoverRingPoints ? lon : lon + ringDeg * Math.Sin(a) / cosLat;
                    double densest = 0.0;
                    for (int h = 1; h <= 3; h++)
                    {
                        double altitude = layer.InnerRadiusM + (layer.OuterRadiusM - layer.InnerRadiusM) * h * 0.25 - body.Radius;
                        float type;
                        try
                        {
                            densest = Math.Max(densest, Mathf.Clamp01(EveLayerAccess.SampleCoverage(layer, body.GetWorldSurfacePosition(pLat, pLon, altitude), out type)));
                        }
                        catch (Exception e)
                        {
                            AtmospheresLog.Failed("t09-eve-cover", "reading EVE's coverage over the site failed", e);
                            return -1.0;
                        }
                    }
                    sum += densest;
                }
                best = Math.Max(best, sum / (EveCoverRingPoints + 1));
            }
            return best;
        }

        // --- -t09DrawnCover ----------------------------------------------------------------------------------------------------------

        private static LayerStackSource OwnStack()
        {
            OwnCloudModule m = OwnCloudModule.Current;
            LayerStackSource stack = m == null ? null : m.Stack as LayerStackSource;
            return stack == null || stack.LayerCount == 0 ? null : stack;
        }

        public System.Collections.Generic.IList<T09DrawnLayer> OwnDrawnLayers()
        {
            var list = new System.Collections.Generic.List<T09DrawnLayer>();
            LayerStackSource stack = OwnStack();
            if (stack == null) return list;
            for (int l = 0; l < stack.LayerCount; l++)
            {
                CloudLayerDef def = stack.LayerAt(l);
                float inner, outer;
                def.TightAltitudes(out inner, out outer);
                list.Add(new T09DrawnLayer { Name = def.Name, MidM = CloudBridgeStack.MidHeightM(def), BottomM = inner, TopM = outer });
            }
            return list;
        }

        public double ForecastLayerCover(int layer, double latDeg, double lonDeg, double ut)
        {
            LayerStackSource stack = OwnStack();
            GeneratorField gf = GeneratorModule.Current;
            CelestialBody body = FlightGlobals.currentMainBody;
            if (stack == null || gf == null || body == null || layer < 0 || layer >= stack.LayerCount) return double.NaN;
            GeneratorState s = gf.StateOf(body.flightGlobalsIndex);
            if (s == null || s.Broken) return double.NaN;
            CloudLayerDef def = stack.LayerAt(layer);
            double cover = AtmoSim.Core.LayerCoupling.Coverage(s.Generator, latDeg * Math.PI / 180.0, lonDeg * Math.PI / 180.0, ut, CloudBridgeStack.MidHeightM(def), LayerWindOptions.Layers());
            WeatherSample column;
            if (!WeatherHub.Sample(body.flightGlobalsIndex, latDeg, lonDeg, 0.0, ut, out column)) return double.NaN;
            if (CloudLookTuning.LowStratiformRuleOf(def.Name, def.LowStratiform) != null && column.Level01 <= 0f) return 0.0;
            return Math.Min(cover, column.CloudCover01);
        }

        public double DrawnLayerCover(int layer, double latDeg, double lonDeg)
        {
            LayerStackSource stack = OwnStack();
            if (stack == null || layer < 0 || layer >= stack.LayerCount) return double.NaN;
            float c, t;
            stack.SampleMaps(layer, latDeg, lonDeg, out c, out t);
            return c;
        }

        // A map made for a time this far from the clock's is another weather (the candidate times are an hour or more apart; the clock runs on while the probe waits).
        private const double FreshMapS = 600.0;
        private readonly WeatherMap freshProbe = new WeatherMap();

        public bool FieldMapsAtClock(out string why)
        {
            why = null;
            GeneratorField gf = GeneratorModule.Current;
            CelestialBody body = FlightGlobals.currentMainBody;
            LayerStackSource stack = OwnStack();
            if (gf == null || body == null || stack == null) { why = gf == null ? "no generator field" : "the own pass has no stack"; return false; }
            double ut = Planetarium.GetUniversalTime();
            int b = body.flightGlobalsIndex;
            // The same requests the pass makes (the times are the clock's, so they only confirm what the pass asked for).
            // (12-01: the times named, the gate's first starts after 1a + 1b failed here without them)
            if (!gf.GetMap(b, WeatherMapKind.Coverage, ut, freshProbe) || Math.Abs(freshProbe.Ut - ut) > FreshMapS)
            {
                why = "the shared cover map is not made for the clock's time yet (map ut " + freshProbe.Ut.ToString("0") + ", clock ut " + ut.ToString("0") + ")";
                return false;
            }
            if (!gf.GetMap(b, WeatherMapKind.Precipitation, ut, freshProbe) || Math.Abs(freshProbe.Ut - ut) > FreshMapS) { why = "the precipitation map is not made for the clock's time yet"; return false; }
            for (int l = 0; l < stack.LayerCount; l++)
            {
                CloudLayerDef def = stack.LayerAt(l);
                if (!gf.GetLayerCoverage(b, ut, CloudBridgeStack.MidHeightM(def), freshProbe) || Math.Abs(freshProbe.Ut - ut) > FreshMapS)
                {
                    why = "layer " + def.Name + "'s map is not made for the clock's time yet";
                    return false;
                }
            }
            return true;
        }

        public bool OwnMapsAtGoal(out string why)
        {
            OwnCloudModule m = OwnCloudModule.Current;
            if (m == null) { why = "no own cloud module"; return false; }
            // The sky the rule keys ask for and its heights count too: a variant that changes a rule is measured on its own sky.
            return m.ProbeMapsAtGoal(out why) && m.MapSkySettled(out why);
        }

        public void RequestMapSnap()
        {
            OwnCloudModule m = OwnCloudModule.Current;
            if (m != null) m.PokeMapFetch();
        }

        public int OwnMapRounds
        {
            get
            {
                OwnCloudModule m = OwnCloudModule.Current;
                return m != null ? m.MapRounds : -1;
            }
        }

        private System.Collections.Generic.List<EveLayer> eveLayers = new System.Collections.Generic.List<EveLayer>();

        public System.Collections.Generic.IList<T09DrawnLayer> EveDrawnLayers()
        {
            var list = new System.Collections.Generic.List<T09DrawnLayer>();
            eveLayers = new System.Collections.Generic.List<EveLayer>();
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null || !EveLayerAccess.Available) return list;
            System.Collections.Generic.List<EveLayer> scanned;
            try { scanned = EveLayerAccess.Scan(body.bodyName, null, 0, null); }
            catch (Exception e)
            {
                AtmospheresLog.Failed("t09-eve-drawn-scan", "scanning EVE's layers for the drawn cover failed", e);
                return list;
            }
            if (scanned == null) return list;
            foreach (EveLayer layer in scanned)
            {
                if (layer.Name != null && layer.Name.StartsWith("ReDefinition-Atmospheres-", StringComparison.Ordinal)) continue;
                eveLayers.Add(layer);
                list.Add(new T09DrawnLayer { Name = layer.Name ?? "", MidM = 0.5 * (layer.InnerRadiusM + layer.OuterRadiusM) - body.Radius, BottomM = layer.InnerRadiusM - body.Radius, TopM = layer.OuterRadiusM - body.Radius });
            }
            return list;
        }

        public double EveLayerCover(int layer, double latDeg, double lonDeg)
        {
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null || layer < 0 || layer >= eveLayers.Count) return double.NaN;
            EveLayer h = eveLayers[layer];
            double densest = 0.0;
            for (int k = 1; k <= 3; k++)
            {
                double altitude = h.InnerRadiusM + (h.OuterRadiusM - h.InnerRadiusM) * k * 0.25 - body.Radius;
                float type;
                try
                {
                    densest = Math.Max(densest, Mathf.Clamp01(EveLayerAccess.SampleCoverage(h, body.GetWorldSurfacePosition(latDeg, lonDeg, altitude), out type)));
                }
                catch (Exception e)
                {
                    AtmospheresLog.Failed("t09-eve-drawn", "reading EVE's coverage for the drawn cover failed", e);
                    return double.NaN;
                }
            }
            return densest;
        }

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

        public bool CameraPixelSize(out int width, out int height)
        {
            Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            width = height = 0;
            if (cam == null) return false;
            width = cam.pixelWidth;
            height = cam.pixelHeight;
            return true;
        }

        public int ScreenWidth { get { return Screen.width; } }
        public int ScreenHeight { get { return Screen.height; } }

        public int VSyncCount
        {
            get { return QualitySettings.vSyncCount; }
            set { QualitySettings.vSyncCount = value; }
        }

        public int TargetFrameRate
        {
            get { return Application.targetFrameRate; }
            set { Application.targetFrameRate = value; }
        }

        public int FrameCount { get { return Time.frameCount; } }

        public double LastFrameMs { get { return Time.unscaledDeltaTime * 1000.0; } }

        // A readback of a 4x4 render texture the GPU has just filled: after DXGI_ERROR_DEVICE_REMOVED it ends with an error (Parallax's scatter readbacks failed so in every K-T2 start
        // with a reset), while RenderTexture.Create still reports success (perfQpic2560dlssq, 2026-11-17: the reset at 05:20:09 and Create true for every view after it).
        public bool GpuDeviceAlive()
        {
            var rt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
            RenderTexture before = RenderTexture.active;
            try
            {
                if (!rt.Create()) return false;
                Graphics.Blit(Texture2D.whiteTexture, rt);
                // Blit leaves the target active; the texture is released below, and Unity warns on releasing the active one.
                RenderTexture.active = before;
                UnityEngine.Rendering.AsyncGPUReadbackRequest req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt);
                req.WaitForCompletion();
                return req.done && !req.hasError;
            }
            finally
            {
                rt.Release();
                UnityEngine.Object.Destroy(rt);
            }
        }

        public double UniversalTime
        {
            get { return Planetarium.GetUniversalTime(); }
            set { Planetarium.SetUniversalTime(value); }
        }

        // The pinned clock: set before every physics step (the hold's hook, ReconHost.PerFixed), at the start of every Update before any other script (PinClockEarly, the
        // earliest script execution order, after the frame's physics steps), and in every LateUpdate (ReconHost.PerFrame). The modules' ticks and the render then read the
        // pinned time; the bodies' positions are those of the last physics step, which the probe measures (T09.pin.sun_spread_deg, T09.pin.centre_spread_m).
        private double pinnedUt = double.NaN;
        private GameObject pinEarly;

        public void PinClock(double ut)
        {
            ReconHost h = ReconHost.Get();
            h.PerFixed.Remove(PinClockStep);
            h.PerFrame.Remove(PinClockStep);
            pinnedUt = ut;
            PinClockEarly.Ut = ut;
            if (double.IsNaN(ut))
            {
                if (pinEarly != null) UnityEngine.Object.Destroy(pinEarly);
                pinEarly = null;
                return;
            }
            Planetarium.SetUniversalTime(ut);
            h.PerFixed.Add(PinClockStep);
            h.PerFrame.Add(PinClockStep);
            if (pinEarly == null)
            {
                pinEarly = new GameObject("ReDefinition pinned clock");
                UnityEngine.Object.DontDestroyOnLoad(pinEarly);
                pinEarly.AddComponent<PinClockEarly>();
            }
        }

        public double PhysicsStepS { get { return Time.fixedDeltaTime * TimeWarp.CurrentRate; } }

        private void PinClockStep()
        {
            if (!double.IsNaN(pinnedUt)) Planetarium.SetUniversalTime(pinnedUt);
        }

        public MonoBehaviour EndOfFrameHost { get { return ReconHost.Get(); } }

        public bool ScattererLoaded { get { return EveRenderCompat.ScattererLoaded; } }
        public bool EveAvailable { get { return EveLayerAccess.Available; } }
        public int VolumetricLayerCount { get { return EveLayerAccess.VolumetricLayerCount(); } }

        public bool EveLayerBound
        {
            get
            {
                EveCloudModule painter = EveCloudModule.Current;
                return EveRenderCompat.EffectiveSource(CloudSourceKind.Eve) == CloudSourceKind.Eve && painter != null && painter.FirstBoundLayer() != null;
            }
        }

        public string EveStatusText { get { return EveRenderCompat.Status + ": " + EveRenderCompat.Reason; } }
        public bool EveRendererReady { get { return EveRenderCompat.Status == EveRenderStatus.Ready; } }
        public int EveLayersBound { get { return EveCloudStats.LayersBound; } }
        public int EveFailureLines { get { return EveRenderCompat.FailureLines; } }

        public bool MoonProviderAnswers()
        {
            Vector3 towards;
            Color colour;
            Vector3d eye = FlightCamera.fetch.mainCamera.transform.position;
            return CloudBridgeLights.Moon != null && CloudBridgeLights.Moon(GameGlobals.ActiveVessel.mainBody, eye, out towards, out colour);
        }

        private const long LeastFreeBytes = 300L * 1024 * 1024;

        public string PicturesFolderProblem()
        {
            try
            {
                string folder = SeriesPictures.Folder;
                Directory.CreateDirectory(folder);
                string probe = Path.Combine(folder, "t09-write-test.tmp");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace;
                if (free < LeastFreeBytes) return "only " + (free / (1024 * 1024)) + " MB are free on the drive of " + folder;
                return null;
            }
            catch (Exception e)
            {
                return SeriesPictures.Folder + " cannot be written (" + e.GetType().Name + " " + e.Message + ")";
            }
        }

        public bool CaptureBegin()
        {
            ReconHost host = ReconHost.Get();
            if (host.Reading) return false;
            host.KeepRaw = KeepRaw;
            host.Read();
            return true;
        }

        public bool CaptureBeginRaw()
        {
            ReconHost host = ReconHost.Get();
            if (host.Reading) return false;
            host.KeepRaw = true;
            host.Read();
            return true;
        }

        public bool CaptureBusy { get { return ReconHost.Get().Reading; } }

        public T09Image CaptureTake()
        {
            ReconFrame f = ReconHost.Get().Frame;
            return f == null ? null : new T09Image { Width = f.Width, Height = f.Height, Pixels = f.Pixels, Raw = f.Raw };
        }

        public bool KeepRaw { get; set; }

        public void SetLayerMask(int mask)
        {
            OwnCloudModule m = OwnCloudModule.Current;
            if (m != null) m.Frame.LayerMask = mask;
        }

        public T09LayerReport ReadLayers(double latDeg, double lonDeg, double slant, float[] shifts)
        {
            OwnCloudModule m = OwnCloudModule.Current;
            LayerStackSource stack = m == null ? null : m.Stack as LayerStackSource;
            if (stack == null) return null;
            var report = new T09LayerReport { StackKey = m.StackKeyNow, Cold = m.GroupsCold };
            LayerMapStore gpu = m.GpuMaps;
            report.CpuLatDeg = latDeg;
            report.CpuLonDeg = lonDeg;
            try
            {
                // The shader's MapUv: the map frame (rows towards longitude 0, 90 east, north) applied to the position from the planet's centre; lon = atan2(y, x), lat = asin(z).
                CelestialBody body = GameGlobals.ActiveVessel.mainBody;
                Vector3 pc = (Vector3)(FlightCamera.fetch.mainCamera.transform.position - body.position);
                Vector3 n = OwnCloudModule.MapFrame(body).MultiplyVector(pc).normalized;
                report.ShaderLatDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, n.z))) * 180.0 / Math.PI;
                report.ShaderLonDeg = Math.Atan2(n.y, n.x) * 180.0 / Math.PI;
            }
            catch (Exception) { /* the sample stays NaN; the rows name it */ }
            for (int l = 0; l < stack.LayerCount; l++)
            {
                CloudLayerDef def = stack.LayerAt(l);
                var info = new T09LayerInfo
                {
                    Index = l, Name = def.Name, Group = def.Group, Coverage = def.Coverage, Softness = def.EdgeSoftness, NoiseAmount = def.NoiseAmount,
                    SigmaPerM = def.SigmaPerM, ThicknessM = def.ThicknessM, MapShiftDeg = def.MapShiftDeg
                };
                stack.SampleMaps(l, latDeg, lonDeg, out info.CpuCover, out info.CpuType);
                int nearest = (int)Math.Round(Math.Max(0f, Math.Min(1f, info.CpuType)) * (def.Types.Count - 1));
                info.TypeName = def.Types[Math.Max(0, Math.Min(def.Types.Count - 1, nearest))].Name;
                float c, t;
                double lon = lonDeg - def.MapShiftDeg;
                if (gpu != null && gpu.SampleBytes(l, latDeg, lon, false, out c, out t)) { info.GpuCover = c; info.GpuType = t; }
                if (gpu != null && gpu.SampleBytes(l, latDeg, lon, true, out c, out t)) { info.GpuGoalCover = c; info.GpuGoalType = t; }
                if (gpu != null && !double.IsNaN(report.ShaderLatDeg) && gpu.SampleBytes(l, report.ShaderLatDeg, report.ShaderLonDeg - def.MapShiftDeg, false, out c, out t)) { info.ShaderCover = c; info.ShaderType = t; }
                LayerTypeTable table = stack.TableAt(l);
                info.EquivalentThicknessM = CloudCoverModel.EquivalentThicknessM(def, table, info.CpuType);
                info.ModelClosed = new double[shifts.Length];
                for (int s = 0; s < shifts.Length; s++)
                    info.ModelClosed[s] = CloudCoverModel.LayerClosed(def, table, info.CpuCover, info.CpuType, CloudCoverShift.Apply(def.Coverage, def.Group, shifts[s], 0f), slant);
                report.Layers.Add(info);
            }
            return report;
        }

        public T09LookInput ReadLookInput()
        {
            OwnCloudModule m = OwnCloudModule.Current;
            LayerStackSource stack = m == null ? null : m.Stack as LayerStackSource;
            if (stack == null || stack.LayerCount == 0) return null;
            CelestialBody body = GameGlobals.ActiveVessel.mainBody;
            int n = stack.LayerCount;
            var input = new T09LookInput
            {
                Layers = new CloudLayerDef[n], Tables = new LayerTypeTable[n], Noise = new NoiseLayerParams[n], Cover = new double[n], Type = new double[n], BodyRadiusM = body.Radius
            };
            LayerNoise noise = m.Renderer != null ? m.Renderer.Noise : null;
            if (noise != null)
            {
                input.Seed = noise.Switches.Seed;
                input.SizeLevel = noise.Switches.SizeLevel;
            }
            double lat = GameGlobals.ActiveVessel.latitude, lon = GameGlobals.ActiveVessel.longitude;
            input.RootM = new float[n];
            input.TopM = new float[n];
            input.VariationM = new float[n];
            for (int l = 0; l < n; l++)
            {
                CloudLayerDef def = stack.LayerAt(l);
                input.Layers[l] = def;
                LocalHeights hs = stack.SampleHeights(l, lat, lon);
                input.RootM[l] = hs.RootM;
                input.TopM[l] = hs.TopM;
                input.VariationM[l] = hs.VariationM;
                input.Tables[l] = stack.TableAt(l);
                input.Noise[l] = noise != null ? noise.LayerParams(l, def.EffectiveNoiseScaleM, body.Radius) : NoiseLayerParams.Default(def.EffectiveNoiseScaleM);
                float c, t;
                stack.SampleMaps(l, lat, lon, out c, out t);
                input.Cover[l] = c;
                input.Type[l] = t;
            }
            input.CoverAt = (l, la, lo) =>
            {
                float c, t;
                stack.SampleMaps(l, la, lo, out c, out t);
                return c;
            };
            return input;
        }

        public double CameraFovDeg { get { return FlightCamera.fetch.mainCamera.fieldOfView; } }

        public System.Collections.Generic.IList<System.Collections.Generic.KeyValuePair<string, string>> EnvironmentLines()
        {
            return T09Environment.Read();
        }

        internal const string TuneAidMode = "layers.aidMode";

        // The layer shader's aid picture 1 (optical depth as a heat map over the scene); the module fills the frame's other fields every frame but not this one.
        public bool AidOn()
        {
            OwnCloudModule m = OwnCloudModule.Current;
            if (m == null || m.Renderer == null || !m.Renderer.Ready || m.Stats.Mode == "off") return false;
            // layers.aidMode (PRUEFPROTOKOLL 498): 1 the optical depth's heat map (the default), 3 the pass's opacity 1 - T as an opaque grey (the probe's aidalpha)
            m.Frame.AidMode = (int)Tuning.Get(TuneAidMode, 1f);
            return true;
        }

        public void AidOff()
        {
            OwnCloudModule m = OwnCloudModule.Current;
            if (m != null) m.Frame.AidMode = 0;
        }

        public long SavePicture(string name, T09Image image, int factor)
        {
            return SeriesPictures.SaveImage(name, image.Pixels, image.Width, image.Height, factor);
        }
    }

    // The pinned clock's first hook of a frame (KspT09World.PinClock): its Update runs before every other script's (the lowest execution order Unity takes), after the
    // frame's physics steps, so the Update of every module sees the pinned time. NaN: nothing set.
    [DefaultExecutionOrder(-32000)]
    internal sealed class PinClockEarly : MonoBehaviour
    {
        internal static double Ut = double.NaN;

        private void Update()
        {
            if (!double.IsNaN(Ut)) Planetarium.SetUniversalTime(Ut);
        }
    }
}
