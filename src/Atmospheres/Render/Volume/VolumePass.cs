using System;
using ReDefinition.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // The volume pass in the game: storm cores, shelf and anvil, towering cells and layer slabs raymarched from the weather field's local
    // 3D window (WeatherHub.Field.FillWindow), and the precipitation praecipitatio under the cores (PraecipitatioPass). No EVE layer is read: the pass
    // draws the clouds of a body whose cloudSource is Ours, the praecipitatio is drawn whatever the source is while the level gate is open.
    //
    // Per frame (Tick, main thread, no allocation): rebuild the window every tier.RebuildFrames frames from the field, spread over
    // tier.SpreadFrames frames (VolumeWindowResampler, with the sub-grid rule), upload it when a rebuild is done, write the frame's
    // numbers and record the march (half or full size, tier steps) and its depth-aware composite into a command buffer on the flight
    // camera. Rendering statement: analytic motion vectors from the window's advection (VolumeRenderer.AppendAnalytic, called by the
    // host's composite), depth tested against the camera depth texture, no reactive mask, drawn into the HUD-less copy (slow content),
    // exposure is the scene's, queue after EVE's composite. [VERIFY] the camera event: P6 of the reconnaissance has not measured where
    // the depth texture is readable in the game; BeforeForwardAlpha is the first choice, a depth copy at an earlier event the fallback.
    [AtmospheresModule(60)]
    internal sealed class VolumePass : IAtmospheresModule
    {
        internal const string ShaderName = "ReDefinition/AtmospheresVolume";
        // Re-anchors the window when the camera has moved this far from its centre, m (a rebuild happens at least every tier.RebuildFrames).
        private const float ReanchorM = 8000f;
        private const double FallbackPlanetRadiusM = 600000.0;
        // A window the worker made is used within this many frames of the ask (a fill takes one or two frames).
        private const int MaxWindowAgeFrames = 120;

        private static VolumePass instance;

        private readonly VolumeFrame frame = new VolumeFrame();
        // The window the resampler builds from (or last built from) and the spare one a finished worker fill is taken into; the field's worker
        // owns a third (WindowJob). The three change places by reference, so none is written while it is read.
        private WeatherWindow coarse = new WeatherWindow();
        private WeatherWindow spare = new WeatherWindow();
        // What the worker fill in the air was asked for; it is used only where the body and the radius still fit when it comes back.
        private int askedBody = -1, askedFrame;
        private double askedLat, askedLon, askedUt, askedRadiusKm;
        private readonly PraecipitatioPass praecipitatio = new PraecipitatioPass();
        private PraecipitatioGate gate;
        private VolumeRenderer renderer;
        private VolumeWindowResampler resampler;
        private VolumeTier tier;
        private int builtTier = -1;
        private Camera camera;
        private CelestialBody body;
        private bool broken, praecipitatioBroken;
        private int framesSinceBegin = int.MaxValue;
        private double anchorLat, anchorLon, snapshotUt;
        private Vector3 anchorEastAxis = Vector3.right, anchorNorthAxis = Vector3.forward, anchorUp = Vector3.up;
        private Vector3 anchorCentre;

        // The window the pass last built from: the CPU-side density sampled by D32 (light in medium) and the tests.
        internal static VolumePass Instance { get { return instance; } }

        // The share of the volume's cloud water at a world position, 0 to 1 (the window's normalised cloud water times the layer coverage
        // there), evaluated on the CPU from the same voxels the shader reads. Zero where the pass is off or the position is outside the
        // window. An approximation of the drawn density, for the light-in-medium package.
        internal static float DensityAt(Vector3 worldPos)
        {
            VolumePass p = instance;
            if (p == null || p.resampler == null || !p.resampler.HasData) return 0f;
            Vector3 rel = worldPos - p.anchorCentre;
            float east = Vector3.Dot(rel, p.anchorEastAxis), north = Vector3.Dot(rel, p.anchorNorthAxis), up = Vector3.Dot(rel, p.anchorUp);
            float h = VolumeMath.CurvedHeight(up, east * east + north * north, p.frame.Curvature);
            float water = p.resampler.SampleCloudWater(east, north, h);
            float coverage = p.resampler.SampleCoverage(east, north);
            return water > 0f ? water : coverage * p.frame.LayerSlabWater * 0.25f * (h > 0f && h < p.frame.HeightM ? 1f : 0f);
        }

        public void Init()
        {
            instance = this;
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
            body = newBody;
            framesSinceBegin = int.MaxValue;
            if (renderer != null) renderer.Detach();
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
            if (renderer != null) renderer.Dispose();
            renderer = null;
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
                AtmospheresLog.Failed("volume-pass", "the volume pass failed and is switched off for this session", e);
                Teardown();
            }
        }

        private void Run()
        {
            bool inFlight = HighLogic.LoadedSceneIsFlight && FlightCamera.fetch != null && FlightGlobals.currentMainBody != null;
            if (!AtmospheresSettings.VolumePass || !AtmospheresSettings.Enabled || !inFlight)
            {
                Hide();
                return;
            }
            Camera cam = FlightCamera.fetch.mainCamera;
            CelestialBody planet = FlightGlobals.currentMainBody;
            if (cam == null || !planet.atmosphere)
            {
                Hide();
                return;
            }
            if (!ReferenceEquals(cam, camera)) Hide();
            camera = cam;
            body = planet;

            int tierIndex = (int)WeatherHooks.Caps.Tier;
            if (!EnsureBuilt(tierIndex, cam))
            {
                Hide();
                return;
            }
            WeatherView view = WeatherHooks.View;
            VolumeLook look = VolumeLook.Read(Tuning.Get);
            bool slab = EveRenderCompat.EffectiveSource(AtmospheresSettings.CloudSource) == CloudSourceKind.ReDefinition && view.Active;

            AnchorMath(cam);
            double ut = Planetarium.GetUniversalTime();
            if (slab)
            {
                // a-items item 1 (S0-PLAN O8): the storm slab is an old renderer of ReDefinition; it yields to the S0 field host while that
                // is on (its density stays up to date for the readers of DensityAt, as under the layer pass)
                bool draws = OwnCloudPlan.SlabDraws(slab, OwnCloudModule.Drawing) && CloudGates.OldOwnRenderersMayDraw(DensityField.Host.S0FieldHost.Enabled);
                long cpuPart = ModuleCpuTiming.Begin();
                Rebuild(cam, planet, ut, look, draws);
                ModuleCpuTiming.End("volumePass.rebuild", cpuPart);
                SetFrame(cam, planet, ut, look, view);
                if (draws)
                {
                    renderer.Upload(resampler);
                    renderer.Attach(cam, CameraEvent.BeforeForwardAlpha);
                    cam.depthTextureMode |= DepthTextureMode.Depth;
                    renderer.Prepare(cam, frame, look, null, null, null, false);
                }
                else
                {
                    // The layer pass draws these clouds: the slab stays off the camera; its density stays current for DensityAt.
                    renderer.Detach();
                    renderer.Commands.Clear();
                }
            }
            else
            {
                renderer.Detach();
                renderer.Commands.Clear();
            }
            long cpuFall = ModuleCpuTiming.Begin();
            RunPraecipitatio(cam, planet, view);
            ModuleCpuTiming.End("volumePass.praecipitatio", cpuFall);
        }

        private void Hide()
        {
            if (renderer != null)
            {
                renderer.Detach();
                renderer.Commands.Clear();
            }
            praecipitatio.HideAll();
        }

        // Makes the renderer, the resampler and the praecipitatio for the tier; made again when the tier changes.
        private bool EnsureBuilt(int tierIndex, Camera cam)
        {
            if (builtTier == tierIndex && renderer != null) return renderer.Ready;
            Teardown();
            tier = VolumeMath.ForTier(tierIndex);
            string error;
            Shader shader = AtmosphereShaders.Get(ShaderName, out error);
            if (shader == null)
            {
                AtmospheresLog.WarnOnce("volume pass: " + error + "; the volume clouds are not drawn");
                broken = true;
                return false;
            }
            var r = new VolumeRenderer();
            if (!r.Init(shader, tier.WindowXz, tier.WindowY, null))
            {
                AtmospheresLog.WarnOnce("volume pass: " + r.Problem + "; the volume clouds are not drawn");
                broken = true;
                return false;
            }
            renderer = r;
            resampler = new VolumeWindowResampler(tier.WindowXz, tier.WindowY);
            resampler.FillLayerSlabMapUniform(0f, 0f);
            builtTier = tierIndex;
            string praecipitatioError;
            Shader praecipitatioShader = AtmosphereShaders.Get(StormShaders.VolumeShaderName, out praecipitatioError);
            if (!praecipitatio.Init(praecipitatioShader, null, StormShaders.LayerOf(cam)))
            {
                praecipitatioBroken = true;
                AtmospheresLog.WarnOnce("volume pass: the praecipitatio is not drawn: " + (praecipitatioError ?? praecipitatio.Problem));
            }
            AtmospheresLog.Say("volume pass: ready, tier " + tierIndex + ", window " + tier.WindowXz + "x" + tier.WindowY + "x" + tier.WindowXz
                               + " over " + (2f * tier.HalfWidthM / 1000f).ToString("0") + " km, " + tier.Steps + " steps");
            return true;
        }

        // The window's axes at the anchor: east, north and up, from finite differences of the body's surface positions (no handedness
        // assumption), and the centre at sea level under the anchor.
        private void AnchorMath(Camera cam)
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
        // drawn: the slab is on the camera. While the layer pass draws the clouds the window serves only the readers of DensityAt (the lamps' medium, the light probe), and is
        // made again every UndrawnRebuilds times as seldom (it cost 8.4 ms a second on the main thread in a dense sky, PRUEFPROTOKOLL 407; the weather it holds changes over minutes).
        private const int UndrawnRebuilds = 4;

        private void Rebuild(Camera cam, CelestialBody planet, double ut, VolumeLook look, bool drawn)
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
                    if (framesSinceBegin >= tier.RebuildFrames * (drawn ? 1 : UndrawnRebuilds) || moved || !resampler.HasData) Begin(cam, planet, ut, look);
                }
            }
            if (resampler.Building) resampler.Step((tier.WindowXz + tier.SpreadFrames - 1) / tier.SpreadFrames);
        }

        private void Begin(Camera cam, CelestialBody planet, double ut, VolumeLook look)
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
        private bool TakeWindow(CelestialBody planet, VolumeLook look)
        {
            var jobs = WeatherHub.Field as IWindowJobField;
            if (jobs == null) return false;
            WindowJobState taken = jobs.TakeWindow(ref spare);
            if (taken != WindowJobState.Ready) return false;
            double radiusKm = tier.HalfWidthM / 1000.0 * 1.25;
            if (askedBody != planet.flightGlobalsIndex || Math.Abs(askedRadiusKm - radiusKm) > 1e-6) return false;
            // One that waited while the pass did not run (a camera mode without slab clouds) is not the weather of now.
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
        private void StartResampling(IWeatherField field, double lat, double lon, double ut, VolumeLook look)
        {
            anchorLat = lat;
            anchorLon = lon;
            AnchorMath(camera);
            snapshotUt = ut;
            ulong seed = unchecked((ulong)field.DefinitionId);
            float smoothing = resampler.HasData ? 0.5f : 1f;
            if (resampler.Begin(coarse, ut, seed, tier.HalfWidthM, HeightOf(coarse), 0f, 0f, 0f, smoothing, look)) framesSinceBegin = 0;
        }

        private static float HeightOf(WeatherWindow w)
        {
            return Math.Max(4000f, (w.Nz + 0.5f) * Math.Max(w.SpacingVerticalM, 1f) + w.OriginAltM);
        }

        private void SetFrame(Camera cam, CelestialBody planet, double ut, VolumeLook look, WeatherView view)
        {
            VolumeFrame f = frame;
            f.Centre = anchorCentre;
            f.Up = anchorUp;
            f.East = anchorEastAxis;
            f.North = anchorNorthAxis;
            f.Curvature = PraecipitatioMath.Curvature(planet.Radius > 1.0 ? planet.Radius : FallbackPlanetRadiusM);
            f.HalfWidthM = tier.HalfWidthM;
            f.HeightM = HeightOf(coarse);
            float windE = view.WindWorld.x, windN = view.WindWorld.y;
            float age = (float)(ut - snapshotUt);
            f.Drift = new Vector2(windE * age, windN * age);
            f.WindOffset = new Vector2(PraecipitatioMath.Wrap(windE * ut, look.ErosionTileM * 16.0), PraecipitatioMath.Wrap(windN * ut, look.ErosionTileM * 16.0));
            f.AdvectVelocity = anchorEastAxis * windE + anchorNorthAxis * windN;
            CelestialBody sunBody = GameGlobals.Sun;
            Vector3 sunPosition = sunBody != null ? (Vector3)sunBody.position : anchorCentre + anchorUp * 1e9f;
            Vector3 toSun = sunPosition - anchorCentre;
            f.TowardsSun = toSun.sqrMagnitude > 1f ? toSun.normalized : anchorUp;
            Light sun = Sun.Instance != null ? Sun.Instance.sunLight : null;
            Color sunColour = sun != null ? sun.color * Mathf.Min(sun.intensity, 1.5f) : Color.white;
            f.SunColour = sunColour;
            f.AmbientColour = RenderSettings.ambientLight;
            f.Steps = tier.Steps;
            f.Resolution = VolumeMath.SnapResolution(AtmospheresSettings.VolumeResolution);
            f.FrameNumber = Time.frameCount;
            f.JitterIndex = JitterIndex();
            f.JitterPixels = Vector2.zero;
            f.SunTaps = tier.SunTaps;
            f.Curl = tier.Curl;
            f.Powder = true;
            f.LayerSlab = true;
            f.KeyedDither = true;
        }

        // The upscaler's jitter index, from the host's global when it exists (the main mod writes _ReDefinition_Jitter as x, y offsets and
        // z, w frame data); 0 where it does not. [VERIFY] the layout of the global in the game.
        private static int JitterIndex()
        {
            return Time.frameCount & 63;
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
                              frame.Curvature, planet.Radius);
                placed++;
            }
            praecipitatio.HideFrom(placed);
            Vector3 sunDirection = frame.TowardsSun;
            double windYaw = Math.Atan2(view.WindWorld.y, view.WindWorld.x) * 180.0 / Math.PI;
            praecipitatio.Light(sunDirection, new Color(frame.SunColour.r, frame.SunColour.g, frame.SunColour.b, 1f) * 0.9f,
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
