using System;
using ReDefinition.Core;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // The rain shafts in the game: the storm cores of the weather field's local 3D window (WeatherHub.Field.FillWindow) and the precipitation
    // praecipitatio under them (PraecipitatioPass), whatever the cloud source is while the level gate is open. The window is made where the cloud
    // source in force is ReDefinition and the weather is active; it is also what the lamps' light in fog reads as cloud (DensityAt, LampMedium).
    // Setting volumePass ("Rain Shafts") switches both, the shafts and the window.
    //
    // Per frame (Tick, main thread, no allocation): the window is made again every tier.RebuildFrames frames from the field, spread over
    // tier.SpreadFrames frames (VolumeWindowResampler, with the sub-grid rule VolumeSubGrid), and the pool of shafts is put on the nearest cores.
    [AtmospheresModule(60)]
    internal sealed class RainShafts : IAtmospheresModule
    {
        // Re-anchors the window when the camera has moved this far from its centre, m (it is made again at least every tier.RebuildFrames).
        private const float ReanchorM = 8000f;
        private const double FallbackPlanetRadiusM = 600000.0;
        // A window the worker made is used within this many frames of the ask (a fill takes one or two frames).
        private const int MaxWindowAgeFrames = 120;

        private static RainShafts instance;

        // The window the resampler builds from (or last built from) and the spare one a finished worker fill is taken into; the field's worker
        // owns a third (WindowJob). The three change places by reference, so none is written while it is read.
        private WeatherWindow coarse = new WeatherWindow();
        private WeatherWindow spare = new WeatherWindow();
        // What the worker fill in the air was asked for; it is used only where the body and the radius still fit when it comes back.
        private int askedBody = -1, askedFrame;
        private double askedLat, askedLon, askedUt, askedRadiusKm;
        private readonly PraecipitatioPass praecipitatio = new PraecipitatioPass();
        private PraecipitatioGate gate;
        private VolumeWindowResampler resampler;
        private RainShaftTier tier;
        private int builtTier = -1;
        private Camera camera;
        private CelestialBody body;
        private bool broken, praecipitatioBroken;
        private int framesSinceBegin = int.MaxValue;
        private double anchorLat, anchorLon;
        private Vector3 anchorEastAxis = Vector3.right, anchorNorthAxis = Vector3.forward, anchorUp = Vector3.up;
        private Vector3 anchorCentre;
        // The planet's curvature and the light of the last frame in which the window was kept up to date.
        private float curvature;
        private Vector3 towardsSun = Vector3.up;
        private Color sunColour = Color.white;

        // The shafts drawn now (a readout of the probes).
        internal static int ShaftsShown { get { return instance != null ? instance.praecipitatio.Shown : 0; } }

        // The share of the storm window's cloud water at a world position, 0 to 1 (normalised over 0 to the look's CloudWaterRef). Zero where the
        // module is off or the position is outside the window.
        internal static float DensityAt(Vector3 worldPos)
        {
            RainShafts p = instance;
            if (p == null || p.resampler == null || !p.resampler.HasData) return 0f;
            Vector3 rel = worldPos - p.anchorCentre;
            float east = Vector3.Dot(rel, p.anchorEastAxis), north = Vector3.Dot(rel, p.anchorNorthAxis), up = Vector3.Dot(rel, p.anchorUp);
            return p.resampler.SampleCloudWater(east, north, PraecipitatioMath.CurvedHeight(up, east * east + north * north, p.curvature));
        }

        public void Init()
        {
            instance = this;
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
            body = newBody;
            framesSinceBegin = int.MaxValue;
            praecipitatio.HideAll();
        }

        public void Shutdown()
        {
            Teardown();
            if (ReferenceEquals(instance, this)) instance = null;
        }

        private void Teardown()
        {
            praecipitatio.Dispose();
            resampler = null;
            builtTier = -1;
        }

        public void Tick(float dt)
        {
            if (broken) return;
            try
            {
                Run();
            }
            catch (Exception e)
            {
                broken = true;
                AtmospheresLog.Failed("rain-shafts", "the rain shafts failed and are switched off for this session", e);
                Teardown();
            }
        }

        private void Run()
        {
            bool inFlight = HighLogic.LoadedSceneIsFlight && FlightCamera.fetch != null && FlightGlobals.currentMainBody != null;
            if (!AtmospheresSettings.VolumePass || !AtmospheresSettings.Enabled || !inFlight)
            {
                praecipitatio.HideAll();
                return;
            }
            Camera cam = FlightCamera.fetch.mainCamera;
            CelestialBody planet = FlightGlobals.currentMainBody;
            if (cam == null || !planet.atmosphere)
            {
                praecipitatio.HideAll();
                return;
            }
            if (!ReferenceEquals(cam, camera)) praecipitatio.HideAll();
            camera = cam;
            body = planet;

            int tierIndex = (int)WeatherHooks.Caps.Tier;
            if (builtTier != tierIndex) Build(tierIndex, cam);
            WeatherView view = WeatherHooks.View;
            AnchorMath();
            if (EveRenderCompat.EffectiveSource(AtmospheresSettings.CloudSource) == CloudSourceKind.ReDefinition && view.Active)
            {
                long cpuPart = ModuleCpuTiming.Begin();
                Rebuild(cam, planet, Planetarium.GetUniversalTime(), StormCoreLook.Read(Tuning.Get));
                ModuleCpuTiming.End("rainShafts.window", cpuPart);
                ReadLight(planet);
            }
            long cpuFall = ModuleCpuTiming.Begin();
            RunPraecipitatio(cam, planet, view);
            ModuleCpuTiming.End("rainShafts.praecipitatio", cpuFall);
        }

        // Makes the resampler and the praecipitatio for the tier; made again when the tier changes.
        private void Build(int tierIndex, Camera cam)
        {
            Teardown();
            tier = RainShaftTier.For(tierIndex);
            resampler = new VolumeWindowResampler(tier.WindowXz, tier.WindowY);
            builtTier = tierIndex;
            string error;
            Shader shader = AtmosphereShaders.Get(StormShaders.VolumeShaderName, out error);
            if (!praecipitatio.Init(shader, null, StormShaders.LayerOf(cam)))
            {
                praecipitatioBroken = true;
                AtmospheresLog.WarnOnce("rain shafts: the praecipitatio is not drawn: " + (error ?? praecipitatio.Problem));
            }
            AtmospheresLog.Say("rain shafts: ready, tier " + tierIndex + ", window " + tier.WindowXz + "x" + tier.WindowY + "x" + tier.WindowXz
                               + " over " + (2f * tier.HalfWidthM / 1000f).ToString("0") + " km");
        }

        // The window's axes at the anchor: east, north and up, from finite differences of the body's surface positions (no handedness
        // assumption), and the centre at sea level under the anchor.
        private void AnchorMath()
        {
            if (body == null) return;
            const double eps = 0.02;
            Vector3d centre = body.GetWorldSurfacePosition(anchorLat, anchorLon, 0.0);
            Vector3d east = body.GetWorldSurfacePosition(anchorLat, anchorLon + eps, 0.0) - centre;
            Vector3d north = body.GetWorldSurfacePosition(anchorLat + eps, anchorLon, 0.0) - centre;
            Vector3d up = body.GetSurfaceNVector(anchorLat, anchorLon);
            anchorCentre = (Vector3)centre;
            anchorUp = (Vector3)up;
            Vector3 e = (Vector3)east;
            e -= anchorUp * Vector3.Dot(e, anchorUp);
            anchorEastAxis = e.sqrMagnitude > 1e-6f ? e.normalized : Vector3.right;
            Vector3 n = (Vector3)north;
            n -= anchorUp * Vector3.Dot(n, anchorUp);
            anchorNorthAxis = n.sqrMagnitude > 1e-6f ? n.normalized : Vector3.forward;
        }

        // Starts a rebuild when it is time, and gives the running one its share of the frame.
        private void Rebuild(Camera cam, CelestialBody planet, double ut, StormCoreLook look)
        {
            framesSinceBegin++;
            if (!resampler.Building)
            {
                // A window the worker finished is taken first; the rebuild it starts is this frame's.
                if (!TakeWindow(planet, look))
                {
                    Vector3 relative = cam.transform.position - anchorCentre;
                    float east = Vector3.Dot(relative, anchorEastAxis), north = Vector3.Dot(relative, anchorNorthAxis);
                    bool moved = east * east + north * north > ReanchorM * ReanchorM;
                    if (framesSinceBegin >= tier.RebuildFrames || moved || !resampler.HasData) Begin(cam, planet, ut, look);
                }
            }
            if (resampler.Building) resampler.Step((tier.WindowXz + tier.SpreadFrames - 1) / tier.SpreadFrames);
        }

        private void Begin(Camera cam, CelestialBody planet, double ut, StormCoreLook look)
        {
            Vector3d position = cam.transform.position;
            double lat = planet.GetLatitude(position), lon = planet.GetLongitude(position);
            IWeatherField field = WeatherHub.Field;
            double radiusKm = tier.HalfWidthM / 1000.0 * 1.25;
            var jobs = field as IWindowJobField;
            if (jobs != null)
            {
                // A field with a worker fills the window there (the layered window costs about 20 ms in the game); the frame only asks.
                if (jobs.WindowState != WindowJobState.Idle) return;
                if (jobs.BeginWindow(planet.flightGlobalsIndex, lat, lon, radiusKm, ut))
                {
                    askedFrame = Time.frameCount;
                    askedBody = planet.flightGlobalsIndex;
                    askedLat = lat;
                    askedLon = lon;
                    askedUt = ut;
                    askedRadiusKm = radiusKm;
                }
                return;
            }
            if (!field.FillWindow(planet.flightGlobalsIndex, lat, lon, radiusKm, ut, coarse)) return;
            StartResampling(field, lat, lon, ut, look);
        }

        // Takes the window the worker finished. True when a rebuild started from it. A window for another body or another radius (the body
        // or the tier changed while it was made) is dropped.
        private bool TakeWindow(CelestialBody planet, StormCoreLook look)
        {
            var jobs = WeatherHub.Field as IWindowJobField;
            if (jobs == null) return false;
            WindowJobState taken = jobs.TakeWindow(ref spare);
            if (taken != WindowJobState.Ready) return false;
            double radiusKm = tier.HalfWidthM / 1000.0 * 1.25;
            if (askedBody != planet.flightGlobalsIndex || Math.Abs(askedRadiusKm - radiusKm) > 1e-6) return false;
            // One that waited while the module did not run is not the weather of now.
            if (Time.frameCount - askedFrame > MaxWindowAgeFrames) return false;
            // spare holds the finished window; the resampler is idle, so the window it built from is free for the worker.
            WeatherWindow finished = spare;
            if (finished.Nx < 1 || finished.CloudWater.Length < finished.Count) return false;
            spare = coarse;
            coarse = finished;
            StartResampling(WeatherHub.Field, askedLat, askedLon, askedUt, look);
            return resampler.Building;
        }

        // The window moves to the place it was made for: the new anchor, and the cut-out is centred on it.
        private void StartResampling(IWeatherField field, double lat, double lon, double ut, StormCoreLook look)
        {
            anchorLat = lat;
            anchorLon = lon;
            AnchorMath();
            ulong seed = unchecked((ulong)field.DefinitionId);
            float smoothing = resampler.HasData ? 0.5f : 1f;
            if (resampler.Begin(coarse, ut, seed, tier.HalfWidthM, HeightOf(coarse), smoothing, look)) framesSinceBegin = 0;
        }

        private static float HeightOf(WeatherWindow w)
        {
            return Math.Max(4000f, (w.Nz + 0.5f) * Math.Max(w.SpacingVerticalM, 1f) + w.OriginAltM);
        }

        private void ReadLight(CelestialBody planet)
        {
            curvature = PraecipitatioMath.Curvature(planet.Radius > 1.0 ? planet.Radius : FallbackPlanetRadiusM);
            CelestialBody sunBody = GameGlobals.Sun;
            Vector3 sunPosition = sunBody != null ? (Vector3)sunBody.position : anchorCentre + anchorUp * 1e9f;
            Vector3 toSun = sunPosition - anchorCentre;
            towardsSun = toSun.sqrMagnitude > 1f ? toSun.normalized : anchorUp;
            Light sun = Sun.Instance != null ? Sun.Instance.sunLight : null;
            sunColour = sun != null ? sun.color * Mathf.Min(sun.intensity, 1.5f) : Color.white;
        }

        private void RunPraecipitatio(Camera cam, CelestialBody planet, WeatherView view)
        {
            if (praecipitatioBroken || !praecipitatio.Ready) return;
            float level = view.Active ? view.Level : 0f;
            bool open = gate.Update(level);
            float share = open ? PrecipitationLook.PraecipitatioShare(level) : 0f;
            praecipitatio.SetShare(share, open);
            if (share <= 0f || resampler == null || !resampler.HasData)
            {
                praecipitatio.HideAll();
                return;
            }
            praecipitatio.CameraDepth(cam);
            Vector3 camPos = cam.transform.position;
            // The nearest cores, in order of distance; the pool is small, so a selection by repeated scan allocates nothing.
            int placed = 0;
            float usedMin = -1f;
            for (int slot = 0; slot < PraecipitatioPass.PoolSize; slot++)
            {
                int best = -1;
                float bestDistance = float.MaxValue;
                for (int c = 0; c < resampler.CoreCount; c++)
                {
                    float east, north, radius, baseAlt, depth, updraft;
                    resampler.GetCore(c, out east, out north, out radius, out baseAlt, out depth, out updraft);
                    Vector3 centre = anchorCentre + anchorEastAxis * east + anchorNorthAxis * north;
                    float d = Vector3.Distance(camPos, centre) - radius;
                    if (d > PraecipitatioPass.RangeM || d <= usedMin || d >= bestDistance) continue;
                    best = c;
                    bestDistance = d;
                }
                if (best < 0) break;
                usedMin = bestDistance;
                float ce, cn, cr, cb, cd, cu;
                resampler.GetCore(best, out ce, out cn, out cr, out cb, out cd, out cu);
                double lat = anchorLat + cn / planet.Radius * 180.0 / Math.PI;
                double lon = anchorLon + ce / (planet.Radius * Math.Max(0.05, Math.Cos(anchorLat * Math.PI / 180.0))) * 180.0 / Math.PI;
                double ground = TerrainHeight(planet, lat, lon);
                Vector3 position = (Vector3)planet.GetWorldSurfacePosition(lat, lon, ground);
                Vector3 up = (Vector3)planet.GetSurfaceNVector(lat, lon);
                praecipitatio.Place(slot, position, up, anchorEastAxis, (float)Math.Max(cb - ground, 50.0), cr * PraecipitatioPass.RadiusShare,
                              curvature, planet.Radius);
                placed++;
            }
            praecipitatio.HideFrom(placed);
            double windYaw = Math.Atan2(view.WindWorld.y, view.WindWorld.x) * 180.0 / Math.PI;
            praecipitatio.Light(towardsSun, new Color(sunColour.r, sunColour.g, sunColour.b, 1f) * 0.9f,
                          new Color(0.72f, 0.76f, 0.82f, 1f) * Mathf.Clamp01(RenderSettings.ambientLight.grayscale * 3f), Time.time, (float)windYaw,
                          (float)(PraecipitatioPass.RangeM + 20000.0), StormShaders.LayerOf(cam));
        }

        private static double TerrainHeight(CelestialBody planet, double lat, double lon)
        {
            double h = planet.TerrainAltitude(lat, lon, false);
            return double.IsNaN(h) || double.IsInfinity(h) ? 0.0 : h;
        }
    }
}
