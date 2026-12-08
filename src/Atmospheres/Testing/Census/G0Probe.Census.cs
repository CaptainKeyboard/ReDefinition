using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // Census items 1 to 6, 8, 9 and 12: what the scene's cameras, lights, command buffers, receivers and render settings are, read in
    // each scene; Scatterer's and EVE's installed members by reflection (read only).
    internal sealed partial class G0Probe
    {
        // The order in which a forward-rendering camera runs its events [VERIFY against Unity 2019.4's documentation of CameraEvent: the
        // relative order of the depth, opaque, skybox, transparent and image-effect events is documented; the halo/lens-flare pair is
        // placed after the transparent queue here]. The deferred-only events stand where the deferred path has them.
        internal static readonly CameraEvent[] ForwardOrder =
        {
            CameraEvent.BeforeDepthTexture, CameraEvent.AfterDepthTexture, CameraEvent.BeforeDepthNormalsTexture, CameraEvent.AfterDepthNormalsTexture,
            CameraEvent.BeforeGBuffer, CameraEvent.AfterGBuffer, CameraEvent.BeforeReflections, CameraEvent.AfterReflections, CameraEvent.BeforeLighting,
            CameraEvent.AfterLighting, CameraEvent.BeforeFinalPass, CameraEvent.AfterFinalPass, CameraEvent.BeforeForwardOpaque, CameraEvent.AfterForwardOpaque,
            CameraEvent.BeforeImageEffectsOpaque, CameraEvent.AfterImageEffectsOpaque, CameraEvent.BeforeSkybox, CameraEvent.AfterSkybox,
            CameraEvent.BeforeForwardAlpha, CameraEvent.AfterForwardAlpha, CameraEvent.BeforeHaloAndLensFlares, CameraEvent.AfterHaloAndLensFlares,
            CameraEvent.BeforeImageEffects, CameraEvent.AfterImageEffects, CameraEvent.AfterEverything
        };

        // Our intended composite point (P4-v4: a buffer at BeforeForwardAlpha of the scene camera, appended after the buffers already there).
        internal const CameraEvent CompositeEvent = CameraEvent.BeforeForwardAlpha;

        internal static int Rank(CameraEvent e)
        {
            return Array.IndexOf(ForwardOrder, e);
        }

        // EVE Redux's assemblies (the installed Plugins folder) and the members the plans call (P8-v3 F13-A).
        private static readonly string[] EveAssemblyNames =
            { "Atmosphere", "EVEManager", "Utils", "CelestialShadows", "CityLights", "PartFX", "PQSManager", "ShaderLoader", "Terrain", "TextureConfig", "_BuildManager" };
        private static readonly string[] EveManagers =
            { "CloudsManager", "ParticleFieldManager", "DropletsManager", "LightningManager", "WetSurfacesManager" };
        private static readonly string[] EveOtherTypes =
            { "GenericEVEManager", "CloudPainterManager", "AtmosphereManager", "RaymarchedCloudsQualityManager", "CloudsObject", "CloudsRaymarchedVolume" };
        private static readonly string[] EveKeyMembers =
            { "Clean", "Apply", "GetObjectList", "LoadOrder", "onApply", "ObjectList", "Instance", "Setup", "wetSurfacesRenderingManager" };

        // --- item 1: cameras, lights, flares per scene ---------------------------------------------------------------------------------

        private static List<Camera> SceneCameras()
        {
            var list = new List<Camera>();
            foreach (Camera c in Resources.FindObjectsOfTypeAll<Camera>())
            {
                if (c != null && c.gameObject.scene.IsValid()) list.Add(c);
            }
            list.Sort((a, b) => a.depth.CompareTo(b.depth));
            return list;
        }

        private static List<Light> SceneLights()
        {
            var list = new List<Light>();
            foreach (Light l in Resources.FindObjectsOfTypeAll<Light>())
            {
                if (l != null && l.gameObject.scene.IsValid()) list.Add(l);
            }
            return list;
        }

        private static bool Draws(Camera c)
        {
            return c.enabled && c.gameObject.activeInHierarchy;
        }

        private static string TargetText(Camera c)
        {
            RenderTexture t = c.targetTexture;
            return t != null ? t.width + "x" + t.height + " " + t.format + (t.sRGB ? " sRGB" : "") : "screen";
        }

        // A component as text: its type, its assembly, whether it is off, and the image messages it has (which make it a pass of the camera).
        private static string ComponentText(Component comp)
        {
            if (comp == null) return "missing";
            Type t = comp.GetType();
            var sb = new StringBuilder(t.FullName).Append(" [").Append(t.Assembly.GetName().Name).Append(']');
            var b = comp as Behaviour;
            if (b != null && !b.enabled) sb.Append(" off");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (string message in new[] { "OnPreCull", "OnPreRender", "OnPostRender", "OnRenderImage", "OnRenderObject" })
            {
                if (t.GetMethod(message, any) != null) sb.Append(' ').Append(message);
            }
            return sb.ToString();
        }

        private void Cameras(string where)
        {
            var json = new ReconJson().BeginObject().Text("where", where).Text("scene", HighLogic.LoadedScene.ToString()).Flag("mapView", MapViewOpen());
            json.BeginArray("cameras");
            var order = new StringBuilder();
            int count = 0, drawing = 0;
            bool camera01 = false;
            var flareCameras = new StringBuilder();
            foreach (Camera c in SceneCameras())
            {
                count++;
                if (c.name == "Camera 01") camera01 = true;
                bool draws = Draws(c);
                if (draws)
                {
                    drawing++;
                    order.Append(c.name).Append("[d").Append(Num(c.depth)).Append(' ').Append(TargetText(c)).Append("] ");
                }
                json.BeginObject().Text("name", c.name).Number("depth", c.depth).Flag("draws", draws).Text("cameraType", c.cameraType.ToString())
                    .Text("cullingMask", c.cullingMask.ToString("x8")).Text("target", TargetText(c)).Text("renderingPath", c.actualRenderingPath.ToString())
                    .Text("clearFlags", c.clearFlags.ToString()).Text("depthTextureMode", c.depthTextureMode.ToString()).Number("near", c.nearClipPlane)
                    .Number("far", c.farClipPlane).Number("fovDeg", c.fieldOfView).Flag("hdr", c.allowHDR).Flag("msaa", c.allowMSAA).Flag("orthographic", c.orthographic)
                    .Number("pixelWidth", c.pixelWidth).Number("pixelHeight", c.pixelHeight);
                json.BeginArray("buffers");
                foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
                {
                    CommandBuffer[] buffers = c.GetCommandBuffers(e);
                    for (int i = 0; i < buffers.Length; i++)
                    {
                        json.BeginObject().Text("event", e.ToString()).Number("rank", Rank(e)).Number("index", i).Text("name", buffers[i].name)
                            .Number("bytes", buffers[i].sizeInBytes).EndObject();
                    }
                }
                json.EndArray().BeginArray("components");
                foreach (Component comp in c.GetComponents<Component>())
                {
                    json.Text(null, ComponentText(comp));
                    var flare = comp as FlareLayer;
                    if (flare != null && flare.enabled && draws) flareCameras.Append(c.name).Append(' ');
                }
                json.EndArray().EndObject();
            }
            json.EndArray().BeginArray("lights");
            foreach (Light l in SceneLights())
            {
                json.BeginObject().Text("name", l.name).Text("type", l.type.ToString()).Flag("enabled", l.enabled && l.gameObject.activeInHierarchy)
                    .Text("shadows", l.shadows.ToString()).Text("cullingMask", l.cullingMask.ToString("x8")).Number("intensity", l.intensity);
                json.BeginArray("buffers");
                foreach (LightEvent e in Enum.GetValues(typeof(LightEvent)))
                {
                    CommandBuffer[] buffers = l.GetCommandBuffers(e);
                    for (int i = 0; i < buffers.Length; i++)
                    {
                        json.BeginObject().Text("event", e.ToString()).Number("index", i).Text("name", buffers[i].name).EndObject();
                    }
                }
                json.EndArray().EndObject();
            }
            // The stock flares (P4-v4 WP0: which camera draws the sun's flare): every LensFlare and the cameras whose mask sees its layer.
            json.EndArray().BeginArray("flares");
            var flares = new StringBuilder();
            foreach (LensFlare f in Resources.FindObjectsOfTypeAll<LensFlare>())
            {
                if (f == null || !f.gameObject.scene.IsValid()) continue;
                var seen = new StringBuilder();
                foreach (Camera c in SceneCameras())
                {
                    if (Draws(c) && (c.cullingMask & (1 << f.gameObject.layer)) != 0 && c.GetComponent<FlareLayer>() != null) seen.Append(c.name).Append(' ');
                }
                json.BeginObject().Text("object", f.gameObject.name).Number("layer", f.gameObject.layer).Flag("enabled", f.enabled && f.gameObject.activeInHierarchy)
                    .Text("seenBy", seen.ToString().Trim()).EndObject();
                flares.Append(f.gameObject.name).Append(" (layer ").Append(f.gameObject.layer).Append(", seen by ").Append(seen.ToString().Trim()).Append(") ");
            }
            json.EndArray().EndObject();
            Save(json, "cameras-" + where + ".json");
            Emit("G0.C01." + where + ".cameras", count);
            Emit("G0.C01." + where + ".cameras_drawing", drawing);
            EmitText("G0.C01." + where + ".order", order.ToString().Trim());
            EmitText("G0.C01." + where + ".flare_layer_cameras", flareCameras.ToString().Trim());
            EmitText("G0.C01." + where + ".lens_flares", flares.ToString().Trim());
            Emit("G0.C02." + where + ".camera01_present", camera01);
            Say("cameras (" + where + "): " + order);
        }

        // --- items 2 and 5: taps on the scene camera ---------------------------------------------------------------------------------

        private sealed class Tap
        {
            internal Camera Camera;
            internal CameraEvent Event;
            internal string Source;
            internal CommandBuffer Buffer;
            internal RenderTexture Target;
            internal double Executed, Mean, Min, Max, Peak;
        }

        private readonly List<Tap> taps = new List<Tap>();
        private const int TapWidth = 128, TapHeight = 72;

        private Tap AddTap(Camera camera, CameraEvent e, string source, RenderTargetIdentifier from, RenderTextureFormat format)
        {
            var tap = new Tap { Camera = camera, Event = e, Source = source };
            tap.Target = new RenderTexture(TapWidth, TapHeight, 0, format) { name = "ReDefinition G0 tap" };
            tap.Target.Create();
            RenderTexture active = RenderTexture.active;
            RenderTexture.active = tap.Target;
            GL.Clear(false, true, new Color(-1f, -1f, -1f, -1f));
            RenderTexture.active = active;
            tap.Buffer = new CommandBuffer { name = "ReDefinition G0 tap " + e + " " + source };
            tap.Buffer.Blit(from, tap.Target);
            camera.AddCommandBuffer(e, tap.Buffer);
            taps.Add(tap);
            return tap;
        }

        // Reads a tap: whether it was written, the mean, min and max of the first channel, and the largest of the colour channels.
        private static void ReadTap(Tap tap, TextureFormat readFormat)
        {
            RenderTexture active = RenderTexture.active;
            RenderTexture.active = tap.Target;
            var read = new Texture2D(TapWidth, TapHeight, readFormat, false);
            Color[] pixels;
            try
            {
                read.ReadPixels(new Rect(0, 0, TapWidth, TapHeight), 0, 0, false);
                pixels = read.GetPixels();
            }
            finally
            {
                RenderTexture.active = active;
                UnityEngine.Object.Destroy(read);
            }
            int written = 0;
            double sum = 0, min = double.MaxValue, max = double.MinValue, peak = 0;
            foreach (Color c in pixels)
            {
                if (c.r < -0.5f) continue;
                written++;
                sum += c.r;
                min = Math.Min(min, c.r);
                max = Math.Max(max, c.r);
                peak = Math.Max(peak, Math.Max(c.r, Math.Max(c.g, c.b)));
            }
            tap.Executed = written > 0 ? 1 : 0;
            tap.Mean = written > 0 ? sum / written : double.NaN;
            tap.Min = written > 0 ? min : double.NaN;
            tap.Max = written > 0 ? max : double.NaN;
            tap.Peak = written > 0 ? peak : double.NaN;
        }

        private void RemoveTaps()
        {
            foreach (Tap tap in taps)
            {
                try
                {
                    if (tap.Camera != null) tap.Camera.RemoveCommandBuffer(tap.Event, tap.Buffer);
                    tap.Buffer.Release();
                    tap.Target.Release();
                    // Release frees the GPU memory only; the native object goes with Destroy (fix round 3, memory audit).
                    UnityEngine.Object.Destroy(tap.Target);
                }
                catch (Exception)
                {
                    // The camera went with its scene.
                }
            }
            taps.Clear();
        }

        // The scene camera our composite would hang on: the flight camera's, else the main camera.
        private static Camera CompositeCamera()
        {
            if (HighLogic.LoadedScene == GameScenes.FLIGHT && FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null) return FlightCamera.fetch.mainCamera;
            return Camera.main;
        }

        // Item 2 (P4-v4 3.4, the DS gate): per scene camera and event, whether the global depth texture and the camera's own depth buffer
        // hold a depth that varies over the frame. The depth's encoding is the recon's question (RECON.md P6), not repeated here.
        private IEnumerable<ProbeWait> DepthTaps()
        {
            var cameras = new List<Camera>();
            foreach (Camera c in SceneCameras())
            {
                if (Draws(c) && (c.name == "Camera 00" || c.name == "Camera 01" || c == CompositeCamera()) && !cameras.Contains(c)) cameras.Add(c);
            }
            CameraEvent[] events = { CameraEvent.AfterDepthTexture, CameraEvent.AfterForwardOpaque, CameraEvent.BeforeForwardAlpha, CameraEvent.AfterForwardAlpha,
                                     CameraEvent.BeforeImageEffects };
            foreach (Camera c in cameras)
            {
                EmitText("G0.C02." + Key(c.name) + ".depth_texture_mode", c.depthTextureMode.ToString());
                foreach (CameraEvent e in events)
                {
                    AddTap(c, e, "global", new RenderTargetIdentifier("_CameraDepthTexture"), RenderTextureFormat.RFloat);
                    AddTap(c, e, "builtin", new RenderTargetIdentifier(BuiltinRenderTextureType.Depth), RenderTextureFormat.RFloat);
                }
            }
            yield return ProbeWait.Frames(20);
            var json = new ReconJson().BeginObject().BeginArray("taps");
            var firstVarying = new Dictionary<string, string>();
            foreach (Tap tap in taps)
            {
                ReadTap(tap, TextureFormat.RFloat);
                bool varying = tap.Executed > 0 && tap.Max - tap.Min > 1e-4;
                json.BeginObject().Text("camera", tap.Camera.name).Text("event", tap.Event.ToString()).Text("source", tap.Source).Number("executed", tap.Executed)
                    .Number("mean", tap.Mean).Number("min", tap.Min).Number("max", tap.Max).Flag("varying", varying).EndObject();
                EmitText("G0.C02." + Key(tap.Camera.name) + "." + tap.Event + "." + tap.Source, "executed " + tap.Executed + ", varying " + (varying ? 1 : 0)
                         + ", mean " + Num(tap.Mean) + ", min " + Num(tap.Min) + ", max " + Num(tap.Max));
                string key = tap.Camera.name + "|" + tap.Source;
                if (varying && !firstVarying.ContainsKey(key)) firstVarying[key] = tap.Event.ToString();
            }
            json.EndArray().EndObject();
            Save(json, "depth-taps.json");
            foreach (Camera c in cameras)
            {
                foreach (string source in new[] { "global", "builtin" })
                {
                    string first;
                    EmitText("G0.C02." + Key(c.name) + ".first_varying_" + source, firstVarying.TryGetValue(c.name + "|" + source, out first) ? first : "none");
                }
            }
            Emit("G0.C02.supports_depth_format", SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.Depth));
            // RenderTextureSubElement is in UnityEngine.CoreModule of this player (checked against KSP's Managed folder when this probe was
            // built); whether a depth sub-element binds on D3D11 at run time is not tested here [VERIFY].
            EmitText("G0.C02.render_texture_sub_element", "type present: " + typeof(RenderTextureSubElement).FullName);
            Emit("G0.C02.uses_reversed_z", SystemInfo.usesReversedZBuffer);
            RemoveTaps();
        }

        // Item 5: the colour at the composite point copied into a float target: values above 1 prove a float (HDR) target there; values at
        // or below 1 say nothing either way.
        private IEnumerable<ProbeWait> TargetTaps()
        {
            Camera c = CompositeCamera();
            if (c == null)
            {
                EmitText("G0.C05.taps.error", "no scene camera");
                yield break;
            }
            CameraEvent[] events = { CameraEvent.BeforeForwardAlpha, CameraEvent.AfterForwardAlpha, CameraEvent.BeforeImageEffects, CameraEvent.AfterEverything };
            foreach (CameraEvent e in events) AddTap(c, e, "colour", new RenderTargetIdentifier(BuiltinRenderTextureType.CurrentActive), RenderTextureFormat.ARGBFloat);
            yield return ProbeWait.Frames(20);
            bool hdr = false;
            var json = new ReconJson().BeginObject().Text("camera", c.name).BeginArray("taps");
            foreach (Tap tap in taps)
            {
                ReadTap(tap, TextureFormat.RGBAFloat);
                if (tap.Peak > 1.001) hdr = true;
                json.BeginObject().Text("event", tap.Event.ToString()).Number("executed", tap.Executed).Number("meanRed", tap.Mean).Number("peak", tap.Peak).EndObject();
                Emit("G0.C05.tap." + tap.Event + ".peak", tap.Peak);
                Emit("G0.C05.tap." + tap.Event + ".mean_red", tap.Mean);
            }
            json.EndArray().EndObject();
            Save(json, "colour-taps.json");
            Emit("G0.C05.float_target_proven_at_composite", hdr);
            RemoveTaps();
        }

        private void ColourSpace(string where)
        {
            Camera c = CompositeCamera();
            EmitText("G0.C05." + where + ".color_space", QualitySettings.activeColorSpace + " (desired " + QualitySettings.desiredColorSpace + ")");
            if (c == null)
            {
                EmitText("G0.C05." + where + ".camera", "none");
                return;
            }
            EmitText("G0.C05." + where + ".camera", c.name + ", allowHDR " + c.allowHDR + ", allowMSAA " + c.allowMSAA + ", target " + TargetText(c) + ", path "
                     + c.actualRenderingPath);
            Emit("G0.C05." + where + ".camera_allow_hdr", c.allowHDR);
            Emit("G0.C05." + where + ".supports_default_hdr", SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.DefaultHDR));
        }

        // --- item 3: Scatterer --------------------------------------------------------------------------------------------------------

        // Scatterer 0.908's members the plans name (C15): read in the installed assembly, never written.
        private void ScattererMembers()
        {
            List<Assembly> asm = Assemblies("Scatterer");
            Emit("G0.C03.scatterer_loaded", asm.Count > 0);
            if (asm.Count == 0) return;
            Assembly a = asm[0];
            EmitText("G0.C03.scatterer_version", a.GetName().Version + ", file " + FileHash(a));
            var json = new ReconJson().BeginObject().Text("assembly", a.GetName().Name + " " + a.GetName().Version).BeginArray("checked");
            // The named members, each where the plans put it.
            string[,] wanted =
            {
                { "Scatterer.Scatterer", "EveReflectionHandler" }, { "Scatterer.EVEReflectionHandler", "EVEOceanShadowsMethodDelegate" },
                { "Scatterer.OceanCommandBuffer", "width" }, { "Scatterer.Scatterer", "Instance" }, { "Scatterer.Scatterer", "mainSettings" },
                { "Scatterer.SkyNode", "prolandManager" }, { "Scatterer.ProlandManager", "parentCelestialBody" }
            };
            for (int i = 0; i < wanted.GetLength(0); i++)
            {
                string typeName = wanted[i, 0], member = wanted[i, 1];
                List<Type> types = G0Reflect.FindTypes(asm, typeName);
                string text = types.Count == 0 ? "type absent" : Rows(G0Reflect.Members(types[0], member));
                json.BeginObject().Text("type", typeName).Text("member", member).Text("found", text).EndObject();
                EmitText("G0.C03.member." + Key(ShortOf(typeName)) + "." + member, text);
            }
            // A member whose type is not known from the plans: searched in every type of the assembly.
            foreach (string member in new[] { "UnloadEffectsForBody" })
            {
                var found = new List<G0MemberRow>();
                foreach (Type t in G0Reflect.TypesOf(a)) found.AddRange(G0Reflect.AllDeclared(t).FindAll(r => r.Member == member));
                string text = found.Count == 0 ? "absent" : Rows(found);
                json.BeginObject().Text("type", "*").Text("member", member).Text("found", text).EndObject();
                EmitText("G0.C03.member.any." + member, text);
            }
            json.EndArray().BeginObject("declared");
            foreach (string typeName in new[] { "Scatterer.EVEReflectionHandler", "Scatterer.OceanCommandBuffer", "Scatterer.Scatterer" })
            {
                List<Type> types = G0Reflect.FindTypes(asm, typeName);
                json.BeginArray(typeName);
                if (types.Count > 0)
                {
                    foreach (G0MemberRow r in G0Reflect.AllDeclared(types[0])) json.Text(null, r.ToString());
                }
                json.EndArray();
            }
            json.EndObject().EndObject();
            Save(json, "scatterer-members.json");
        }

        private static string ShortOf(string fullName)
        {
            int dot = fullName.LastIndexOf('.');
            return dot < 0 ? fullName : fullName.Substring(dot + 1);
        }

        private static string Rows(List<G0MemberRow> rows)
        {
            if (rows.Count == 0) return "absent";
            var sb = new StringBuilder();
            foreach (G0MemberRow r in rows)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(r);
            }
            return sb.ToString();
        }

        // The SHA-256 of an assembly's file where it has one (the head of the hash, enough to tell builds apart).
        private static string FileHash(Assembly a)
        {
            try
            {
                string path = a.Location;
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return "no file location";
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(System.IO.File.ReadAllBytes(path));
                    var sb = new StringBuilder();
                    for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
                    return System.IO.Path.GetFileName(path) + " sha256 " + sb + "...";
                }
            }
            catch (Exception e)
            {
                return "unreadable (" + e.GetType().Name + ")";
            }
        }

        // Item 3 in the flight: which passes come after our composite point (BeforeForwardAlpha of the scene camera, appended last): the
        // command buffers of later events on that camera, its image effects (OnRenderImage components), every buffer of a camera drawn after
        // it, and the renderers of Scatterer and EVE in the transparent queue that camera sees. Scatterer's buffers are told by name and by
        // owner assembly where a component is theirs [VERIFY: Scatterer's buffer names are read, not known from its source].
        private void ScattererOrder()
        {
            Camera composite = CompositeCamera();
            if (composite == null)
            {
                EmitText("G0.C03.order.error", "no scene camera");
                return;
            }
            EmitText("G0.C03.composite_camera", composite.name + " at " + CompositeEvent + " (depth " + Num(composite.depth) + ")");
            int compositeRank = Rank(CompositeEvent);
            var json = new ReconJson().BeginObject().Text("compositeCamera", composite.name).Text("compositeEvent", CompositeEvent.ToString());
            var before = new List<string>();
            var after = new List<string>();
            var imageEffects = new List<string>();
            var laterCameras = new List<string>();
            foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
            {
                CommandBuffer[] buffers = composite.GetCommandBuffers(e);
                int rank = Rank(e);
                for (int i = 0; i < buffers.Length; i++)
                {
                    string text = e + "#" + i + " " + buffers[i].name;
                    if (rank > compositeRank) after.Add(text);
                    else before.Add(text);
                }
            }
            foreach (Component comp in composite.GetComponents<Component>())
            {
                if (comp == null) continue;
                var b = comp as Behaviour;
                if (b != null && !b.enabled) continue;
                if (comp.GetType().GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null)
                    imageEffects.Add(ComponentText(comp));
            }
            foreach (Camera c in SceneCameras())
            {
                if (c == composite || !Draws(c) || c.depth <= composite.depth) continue;
                int n = 0;
                var names = new StringBuilder();
                foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
                {
                    foreach (CommandBuffer cb in c.GetCommandBuffers(e))
                    {
                        n++;
                        names.Append(e).Append(':').Append(cb.name).Append("; ");
                    }
                }
                foreach (Component comp in c.GetComponents<Component>())
                {
                    if (comp != null && comp.GetType().Assembly.GetName().Name == "Scatterer") names.Append("component ").Append(ComponentText(comp)).Append("; ");
                }
                laterCameras.Add(c.name + " (depth " + Num(c.depth) + ", " + n + " buffers): " + names);
            }
            // The renderers of the foreign atmosphere and clouds with their queues, and whether the composite camera sees them.
            var renderersAfter = new List<string>();
            var renderersBefore = new List<string>();
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled) continue;
                Material m = r.sharedMaterial;
                if (m == null || m.shader == null) continue;
                string shader = m.shader.name;
                bool scatterer = shader.IndexOf("Scatterer", StringComparison.OrdinalIgnoreCase) >= 0 || shader.IndexOf("Proland", StringComparison.OrdinalIgnoreCase) >= 0;
                bool eve = shader.StartsWith("EVE/", StringComparison.Ordinal);
                if (!scatterer && !eve) continue;
                bool seen = (composite.cullingMask & (1 << r.gameObject.layer)) != 0;
                string text = (scatterer ? "Scatterer " : "EVE ") + r.gameObject.name + " shader " + shader + " queue " + m.renderQueue + " layer " + r.gameObject.layer
                              + (seen ? "" : " (not seen by the composite camera)");
                if (seen && m.renderQueue > 2500) renderersAfter.Add(text);
                else renderersBefore.Add(text);
            }
            WriteList(json, "buffersBeforeOrAtComposite", before);
            WriteList(json, "buffersAfterComposite", after);
            WriteList(json, "imageEffects", imageEffects);
            WriteList(json, "laterCameras", laterCameras);
            WriteList(json, "foreignRenderersAfter", renderersAfter);
            WriteList(json, "foreignRenderersOther", renderersBefore);
            json.EndObject();
            Save(json, "order-flight.json");
            Emit("G0.C03.after.buffers_on_composite_camera", after.Count);
            EmitText("G0.C03.after.buffers_list", string.Join(" | ", after.ToArray()));
            Emit("G0.C03.after.image_effects", imageEffects.Count);
            EmitText("G0.C03.after.image_effects_list", string.Join(" | ", imageEffects.ToArray()));
            Emit("G0.C03.after.later_cameras", laterCameras.Count);
            Emit("G0.C03.after.foreign_transparent_renderers", renderersAfter.Count);
            EmitText("G0.C03.after.foreign_transparent_list", string.Join(" | ", renderersAfter.Count > 12 ? renderersAfter.GetRange(0, 12).ToArray() : renderersAfter.ToArray()));
            Emit("G0.C03.at_or_before.buffers_on_composite_camera", before.Count);
        }

        private static void WriteList(ReconJson json, string name, List<string> items)
        {
            json.BeginArray(name);
            foreach (string s in items) json.Text(null, s);
            json.EndArray();
        }

        // --- item 8: the masks of frame generation and raytracing -----------------------------------------------------------------------

        // Where the main mod's mask buffers hang (camera or light, event, index) against the composite point. A light's AfterScreenspaceMask
        // runs inside the camera's shadow collection, before its opaque pass [VERIFY: Unity's forward path]. The series pins frame
        // generation off (C rule 22, no FG for timing), so its mask buffer is expected absent in this start; its place in the code is
        // VesselShadowLayer (light, AfterScreenspaceMask).
        private void MaskOrder()
        {
            string[] names =
            {
                "ReDefinition.VesselShadowMask", "ReDefinition raytracing sun mask on", "ReDefinition raytracing sun mask off", "ReDefinition raytracing shadow fade",
                "ReDefinition raytracing", "ReDefinition.HudLessCapture", "ReDefinition.UpscalerDispatch", "ReDefinition.RepairMotionVectors", "ReDefinition.MarkMotionVectors"
            };
            var found = new Dictionary<string, List<string>>();
            foreach (string n in names) found[n] = new List<string>();
            Camera composite = CompositeCamera();
            int compositeRank = Rank(CompositeEvent);
            foreach (Camera c in SceneCameras())
            {
                foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
                {
                    CommandBuffer[] buffers = c.GetCommandBuffers(e);
                    for (int i = 0; i < buffers.Length; i++)
                    {
                        List<string> list;
                        if (!found.TryGetValue(buffers[i].name, out list)) continue;
                        string relation = c != composite ? "other camera (depth " + Num(c.depth) + ")" : Rank(e) > compositeRank ? "after the composite" : "before or at the composite";
                        list.Add("camera " + c.name + " " + e + "#" + i + " (" + relation + ")");
                    }
                }
            }
            foreach (Light l in SceneLights())
            {
                foreach (LightEvent e in Enum.GetValues(typeof(LightEvent)))
                {
                    CommandBuffer[] buffers = l.GetCommandBuffers(e);
                    for (int i = 0; i < buffers.Length; i++)
                    {
                        List<string> list;
                        if (found.TryGetValue(buffers[i].name, out list)) list.Add("light " + l.name + " " + e + "#" + i + " (inside the camera's shadow pass, before its opaque pass)");
                    }
                }
            }
            foreach (string n in names)
            {
                Emit("G0.C08." + Key(n) + ".present", found[n].Count > 0);
                EmitText("G0.C08." + Key(n) + ".where", found[n].Count > 0 ? string.Join(" | ", found[n].ToArray()) : "absent");
            }
        }

        // --- item 6: ambient and receivers --------------------------------------------------------------------------------------------

        // The render settings' ambient and the shaders of each receiver class. Which ambient term a compiled shader reads (spherical
        // harmonics or the trilight colours) is not visible at run time: the shader names, passes and keywords are recorded for the
        // shader-code check [VERIFY: needs the shaders' compiled code; not answerable by this probe].
        private void Ambient(string where)
        {
            string p = "G0.C06." + where + ".";
            EmitText(p + "ambient_mode", RenderSettings.ambientMode.ToString());
            Emit(p + "ambient_intensity", RenderSettings.ambientIntensity);
            EmitText(p + "ambient_colours", "light " + RenderSettings.ambientLight + ", sky " + RenderSettings.ambientSkyColor + ", equator " + RenderSettings.ambientEquatorColor
                     + ", ground " + RenderSettings.ambientGroundColor);
            EmitText(p + "reflection", RenderSettings.defaultReflectionMode + ", intensity " + Num(RenderSettings.reflectionIntensity));
            var json = new ReconJson().BeginObject().Text("where", where).Text("ambientMode", RenderSettings.ambientMode.ToString())
                .Number("ambientIntensity", RenderSettings.ambientIntensity);
            SphericalHarmonicsL2 sh = RenderSettings.ambientProbe;
            var coefficients = new List<float>(27);
            for (int ch = 0; ch < 3; ch++)
            {
                for (int k = 0; k < 9; k++) coefficients.Add(sh[ch, k]);
            }
            json.Numbers("ambientProbeSh", coefficients, 5);
            Emit(p + "ambient_probe_dc_red", sh[0, 0]);

            var classes = new Dictionary<string, Dictionary<string, int>>();
            var samples = new Dictionary<string, Material>();
            foreach (string c in new[] { "terrain", "part", "ocean", "building" }) classes[c] = new Dictionary<string, int>();
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled) continue;
                Material m = r.sharedMaterial;
                if (m == null || m.shader == null) continue;
                string kind = r.GetComponent<PQ>() != null ? "terrain"
                              : r.GetComponentInParent<Part>() != null ? "part"
                              : m.shader.name.IndexOf("Ocean", StringComparison.OrdinalIgnoreCase) >= 0 || r.gameObject.name.IndexOf("Ocean", StringComparison.OrdinalIgnoreCase) >= 0 ? "ocean"
                              : r.gameObject.layer == 15 ? "building" : null;
                if (kind == null) continue;
                Dictionary<string, int> shaders = classes[kind];
                int n;
                shaders.TryGetValue(m.shader.name, out n);
                shaders[m.shader.name] = n + 1;
                if (!samples.ContainsKey(m.shader.name)) samples[m.shader.name] = m;
            }
            json.BeginObject("receivers");
            foreach (KeyValuePair<string, Dictionary<string, int>> c in classes)
            {
                json.BeginArray(c.Key);
                var text = new StringBuilder();
                foreach (KeyValuePair<string, int> s in c.Value)
                {
                    Material m = samples[s.Key];
                    json.BeginObject().Text("shader", s.Key).Number("renderers", s.Value).Number("queue", m.renderQueue).Number("passes", m.passCount)
                        .Text("passNames", PassNames(m)).Text("keywords", string.Join(" ", m.shaderKeywords)).EndObject();
                    if (text.Length < 600) text.Append(s.Key).Append(" x").Append(s.Value).Append(" [").Append(PassNames(m)).Append("]; ");
                }
                json.EndArray();
                Emit(p + c.Key + ".shader_count", c.Value.Count);
                EmitText(p + c.Key + ".shaders", text.ToString().Trim());
            }
            json.EndObject().EndObject();
            Save(json, "ambient-" + where + ".json");
            EmitText(p + "sh_or_trilight", "not readable at run time [VERIFY: the receivers' compiled shader code]; RenderSettings.ambientMode " + RenderSettings.ambientMode);
        }

        private static string PassNames(Material m)
        {
            var sb = new StringBuilder();
            try
            {
                for (int i = 0; i < m.passCount; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(m.GetPassName(i));
                }
            }
            catch (Exception)
            {
                sb.Append("unreadable");
            }
            return sb.ToString();
        }

        // --- item 4: EVE -----------------------------------------------------------------------------------------------------------------

        private List<Assembly> eveAssemblies;

        private List<Assembly> EveAssemblies()
        {
            if (eveAssemblies == null) eveAssemblies = Assemblies(EveAssemblyNames);
            return eveAssemblies;
        }

        private Type EveType(string name)
        {
            List<Type> types = G0Reflect.FindTypes(EveAssemblies(), name);
            return types.Count > 0 ? types[0] : null;
        }

        private void EveMembers()
        {
            List<Assembly> asm = EveAssemblies();
            Emit("G0.C04.eve_loaded", asm.Count > 0);
            var json = new ReconJson().BeginObject().BeginArray("assemblies");
            foreach (Assembly a in asm)
            {
                json.Text(null, a.GetName().Name + " " + a.GetName().Version + ", " + FileHash(a));
                EmitText("G0.C04.assembly." + Key(a.GetName().Name), a.GetName().Version.ToString());
            }
            json.EndArray().BeginArray("types");
            var all = new List<string>(EveManagers);
            all.AddRange(EveOtherTypes);
            foreach (string name in all)
            {
                Type t = EveType(name);
                json.BeginObject().Text("name", name).Text("found", t == null ? "absent" : G0Reflect.TypeName(t) + " in " + t.Assembly.GetName().Name).Text("bases", t == null ? "" : G0Reflect.BaseChain(t));
                Emit("G0.C04.type." + name + ".present", t != null);
                if (t != null)
                {
                    json.BeginObject("key");
                    foreach (string member in EveKeyMembers)
                    {
                        string text = Rows(G0Reflect.Members(t, member));
                        json.Text(member, text);
                        if (Array.IndexOf(EveManagers, name) >= 0 || name == "GenericEVEManager") EmitText("G0.C04.member." + name + "." + member, text);
                    }
                    json.EndObject().BeginArray("declared");
                    foreach (G0MemberRow r in G0Reflect.AllDeclared(t)) json.Text(null, r.ToString());
                    json.EndArray();
                }
                json.EndObject();
            }
            json.EndArray().EndObject();
            Save(json, "eve-members.json");
        }

        // The object count of each manager (its static GetObjectList), or -1 where it cannot be read.
        private Dictionary<string, int> EveCounts()
        {
            var counts = new Dictionary<string, int>();
            foreach (string name in EveManagers)
            {
                int n = -1;
                try
                {
                    Type t = EveType(name);
                    if (t != null) n = ReconDyn.List(ReconDyn.CallStatic(t, "GetObjectList")).Count;
                }
                catch (Exception)
                {
                    n = -1;
                }
                counts[name] = n;
            }
            return counts;
        }

        private string EveCountText()
        {
            if (!evePresent) return "none (EVE absent)";
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, int> kv in EveCounts()) sb.Append(kv.Key.Replace("Manager", "")).Append(' ').Append(kv.Value).Append(' ');
            return sb.ToString().Trim();
        }

        // EVE's components on the cameras and lights (type from one of EVE's assemblies), as "camera: Type (on|off)".
        private List<string> EveComponents()
        {
            var list = new List<string>();
            var names = new HashSet<string>(EveAssemblyNames);
            foreach (Camera c in SceneCameras())
            {
                foreach (Component comp in c.GetComponents<Component>())
                {
                    if (comp == null || !names.Contains(comp.GetType().Assembly.GetName().Name)) continue;
                    var b = comp as Behaviour;
                    list.Add("camera " + c.name + ": " + comp.GetType().Name + (b != null && !b.enabled ? " off" : " on"));
                }
            }
            foreach (Light l in SceneLights())
            {
                foreach (Component comp in l.GetComponents<Component>())
                {
                    if (comp == null || !names.Contains(comp.GetType().Assembly.GetName().Name)) continue;
                    var b = comp as Behaviour;
                    list.Add("light " + l.name + ": " + comp.GetType().Name + (b != null && !b.enabled ? " off" : " on"));
                }
            }
            return list;
        }

        // Command buffers that look like EVE's (by name) on the cameras and lights [VERIFY: EVE's buffer names are read, not known].
        private List<string> EveLikeBuffers()
        {
            var list = new List<string>();
            string[] hints = { "EVE", "Cloud", "Raymarch", "Droplet", "Wet", "Lightning", "Particle" };
            foreach (Camera c in SceneCameras())
            {
                foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
                {
                    foreach (CommandBuffer cb in c.GetCommandBuffers(e))
                    {
                        if (cb.name.StartsWith("ReDefinition", StringComparison.Ordinal)) continue;
                        foreach (string h in hints)
                        {
                            if (cb.name.IndexOf(h, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            list.Add("camera " + c.name + " " + e + ": " + cb.name);
                            break;
                        }
                    }
                }
            }
            return list;
        }

        private void EveState(string where)
        {
            if (!evePresent)
            {
                EmitText("G0.C04." + where + ".state", "EVE absent");
                return;
            }
            foreach (KeyValuePair<string, int> kv in EveCounts()) Emit("G0.C04." + where + "." + kv.Key + ".objects", kv.Value);
            List<string> comps = EveComponents();
            List<string> buffers = EveLikeBuffers();
            Emit("G0.C04." + where + ".eve_components", comps.Count);
            EmitText("G0.C04." + where + ".eve_components_list", string.Join(" | ", comps.ToArray()));
            Emit("G0.C04." + where + ".eve_like_buffers", buffers.Count);
            EmitText("G0.C04." + where + ".eve_like_buffers_list", string.Join(" | ", buffers.ToArray()));
        }

        // --- the base's EVE state (fix round 2) ---------------------------------------------------------------------------------------
        //
        // The base is the product's: no cloud of any kind draws. cloudSource None and ownClouds 0 stop our own passes and the own shell, but
        // EVE's own layers keep drawing ("no clouds from us", CloudModeModel), and the first full start (12-04) logged an EVE exception in
        // every frame of every window: the layer ReDefinition-Atmospheres-Kerbin of our Clouds-Kerbin.cfg fails in EVE's BakeCurvesTexture
        // at load (cloud types without a coverageCurve; EvaluateCoverageValue throws), and the half-built volume throws in CloudsPQS.Update
        // from then on, whatever cloudSource says (the first exception came before the probe set any switch). No setting of the product
        // removes EVE's clouds today; the future source arbitration (P8-v3 F13-A) removes them with EVE's own Clean. The base does the same:
        // Clean on the five managers before each view, and a per-frame guard during the view that cleans again where EVE re-creates objects
        // (scene loads, lazy per-body loads). In the full start's Clean step the exceptions stopped the frame after Clean and came back with
        // Apply. The guard's own main-thread time is measured and written per view.

        private bool eveGuardOn;
        private Action eveGuard;
        private int eveGuardCleans, eveGuardFrames;
        private long eveGuardTicks;
        private MethodInfo cloudsObjectList;

        private int CloudsObjectCount()
        {
            if (cloudsObjectList == null)
            {
                Type t = EveType("CloudsManager");
                for (Type at = t; at != null && cloudsObjectList == null; at = at.BaseType)
                {
                    foreach (MethodInfo m in at.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (m.Name == "GetObjectList" && m.GetParameters().Length == 0 && !m.ContainsGenericParameters)
                        {
                            cloudsObjectList = m;
                            break;
                        }
                    }
                }
                if (cloudsObjectList == null) return -1;
            }
            var list = cloudsObjectList.Invoke(null, null) as System.Collections.ICollection;
            return list != null ? list.Count : -1;
        }

        // Clean on the five managers; the text says how each call went.
        private string EveBaseClean()
        {
            if (!evePresent) return "EVE absent";
            var sb = new StringBuilder();
            foreach (string name in EveManagers)
            {
                Type t = EveType(name);
                sb.Append(name).Append(": ").Append(t == null ? "type absent" : CallOnManager(t, "Clean")).Append("; ");
            }
            return sb.ToString().Trim();
        }

        private void StartEveGuard()
        {
            if (!evePresent || eveGuardOn) return;
            eveGuardCleans = eveGuardFrames = 0;
            eveGuardTicks = 0;
            eveGuard = () =>
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                eveGuardFrames++;
                int n;
                try
                {
                    n = CloudsObjectCount();
                }
                catch (Exception)
                {
                    n = -1;
                }
                if (n > 0)
                {
                    EveBaseClean();
                    eveGuardCleans++;
                }
                eveGuardTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            };
            host.PerFrame.Add(eveGuard);
            eveGuardOn = true;
        }

        private void StopEveGuard()
        {
            if (!eveGuardOn) return;
            host.PerFrame.Remove(eveGuard);
            eveGuardOn = false;
        }

        // The guard's mean main-thread milliseconds per frame since it started.
        private double EveGuardMsPerFrame
        {
            get { return eveGuardFrames > 0 ? eveGuardTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / eveGuardFrames : double.NaN; }
        }

        // The name of the base state, one row (fix round 2).
        internal const string BaseStateName = "cloudSource None, ownClouds 0 (own passes and own shell off); EVE's five managers cleaned (Clean) before each view and kept clean by a per-frame guard; the weather generator and the painter gate run as G0.base.switches.* says; no cloud of any kind drawn";

        // Item 4's experiment, the last step of the start: EVE's Clean on the five managers, then what still exists and draws (object
        // lists, components, buffers), then EVE's Apply to put its objects back. Clean is looked for through the base types; a static Clean is
        // called on the manager type, an instance Clean on the manager's Instance where it has one [VERIFY: static or instance is read here,
        // not assumed].
        private IEnumerable<ProbeWait> EveClean()
        {
            if (!evePresent)
            {
                EmitText("G0.C04.clean.state", "EVE absent");
                yield break;
            }
            // The base cleaned EVE: its objects are put back first, so that the experiment has something to clean.
            StopEveGuard();
            if (CloudsObjectCount() == 0)
            {
                foreach (string name in EveManagers)
                {
                    Type t = EveType(name);
                    if (t != null) CallOnManager(t, "Apply");
                }
                yield return ProbeWait.Frames(60);
                Emit("G0.C04.clean.reapplied_first", true);
            }
            Dictionary<string, int> before = EveCounts();
            int componentsBefore = EveComponents().Count, buffersBefore = EveLikeBuffers().Count;
            var json = new ReconJson().BeginObject().BeginArray("clean");
            foreach (string name in EveManagers)
            {
                Type t = EveType(name);
                string result = t == null ? "type absent" : CallOnManager(t, "Clean");
                json.BeginObject().Text("manager", name).Number("objectsBefore", before[name]).Text("clean", result).EndObject();
                EmitText("G0.C04.clean." + name + ".call", result);
            }
            json.EndArray();
            yield return ProbeWait.Frames(10);
            Dictionary<string, int> after = EveCounts();
            List<string> comps = EveComponents();
            List<string> buffers = EveLikeBuffers();
            foreach (string name in EveManagers) Emit("G0.C04.clean." + name + ".objects_after", after[name]);
            Emit("G0.C04.clean.components_before", componentsBefore);
            Emit("G0.C04.clean.components_after", comps.Count);
            EmitText("G0.C04.clean.components_after_list", string.Join(" | ", comps.ToArray()));
            Emit("G0.C04.clean.buffers_before", buffersBefore);
            Emit("G0.C04.clean.buffers_after", buffers.Count);
            EmitText("G0.C04.clean.buffers_after_list", string.Join(" | ", buffers.ToArray()));
            // EVE renderers still enabled after Clean (shader EVE/...).
            var renderers = new List<string>();
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled || r.sharedMaterial == null || r.sharedMaterial.shader == null) continue;
                if (r.sharedMaterial.shader.name.StartsWith("EVE/", StringComparison.Ordinal)) renderers.Add(r.gameObject.name + " " + r.sharedMaterial.shader.name);
            }
            Emit("G0.C04.clean.eve_renderers_after", renderers.Count);
            EmitText("G0.C04.clean.eve_renderers_after_list", string.Join(" | ", renderers.Count > 15 ? renderers.GetRange(0, 15).ToArray() : renderers.ToArray()));
            WriteList(json, "componentsAfter", comps);
            WriteList(json, "buffersAfter", buffers);
            WriteList(json, "renderersAfter", renderers);
            // EVE's Apply in its load order back (clouds first as P8-v3 names it for the remap).
            json.BeginArray("apply");
            foreach (string name in EveManagers)
            {
                Type t = EveType(name);
                string result = t == null ? "type absent" : CallOnManager(t, "Apply");
                json.BeginObject().Text("manager", name).Text("apply", result).EndObject();
                EmitText("G0.C04.apply." + name + ".call", result);
            }
            json.EndArray();
            yield return ProbeWait.Frames(30);
            Dictionary<string, int> restored = EveCounts();
            foreach (string name in EveManagers) Emit("G0.C04.apply." + name + ".objects_after", restored[name]);
            json.EndObject();
            Save(json, "eve-clean.json");
        }

        // Calls a parameterless method of an EVE manager: static on the type, or on its Instance; the text says which and how it went.
        private static string CallOnManager(Type t, string method)
        {
            const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            MethodInfo m = null;
            for (Type at = t; at != null && m == null; at = at.BaseType)
            {
                foreach (MethodInfo candidate in at.GetMethods(declared))
                {
                    if (candidate.Name == method && candidate.GetParameters().Length == 0 && !candidate.ContainsGenericParameters)
                    {
                        m = candidate;
                        break;
                    }
                }
            }
            if (m == null) return "no parameterless " + method;
            object target = null;
            if (!m.IsStatic)
            {
                target = ReconDyn.GetStatic(t, "Instance");
                if (target == null) return "instance method " + G0Reflect.TypeName(m.DeclaringType) + "." + method + " and no Instance to call it on";
            }
            try
            {
                m.Invoke(target, null);
                return "called " + (m.IsStatic ? "static " : "instance ") + G0Reflect.TypeName(m.DeclaringType) + "." + method;
            }
            catch (TargetInvocationException e)
            {
                Exception inner = e.InnerException ?? e;
                return "threw " + inner.GetType().Name + ": " + inner.Message;
            }
        }

        // --- item 9: the render thread ------------------------------------------------------------------------------------------------

        private void RenderThread()
        {
            Emit("G0.C09.graphics_multithreaded", SystemInfo.graphicsMultiThreaded);
            EmitText("G0.C09.rendering_threading_mode", SystemInfo.renderingThreadingMode.ToString());
            EmitText("G0.C09.graphics_device_type", SystemInfo.graphicsDeviceType.ToString());
            string[] recorders = { "PlayerLoop", "Gfx.WaitForPresentOnGfxThread", "Gfx.WaitForPresent", "Gfx.WaitForRenderThread", "Gfx.PresentFrame", "Camera.Render" };
            var valid = new StringBuilder();
            foreach (string name in recorders)
            {
                bool ok = false;
                try
                {
                    UnityEngine.Profiling.Recorder r = UnityEngine.Profiling.Recorder.Get(name);
                    ok = r != null && r.isValid;
                }
                catch (Exception)
                {
                    ok = false;
                }
                Emit("G0.C09.recorder." + Key(name) + ".valid", ok);
                if (ok) valid.Append(name).Append(' ');
            }
            EmitText("G0.C09.recorders_valid", valid.ToString().Trim());
            var args = new StringBuilder();
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (a.StartsWith("-force-gfx", StringComparison.OrdinalIgnoreCase) || a.StartsWith("-gfx-jobs", StringComparison.OrdinalIgnoreCase)
                    || a.StartsWith("-force-d3d", StringComparison.OrdinalIgnoreCase)) args.Append(a).Append(' ');
            }
            EmitText("G0.C09.graphics_switches", args.Length > 0 ? args.ToString().Trim() : "none");
        }

        // --- item 12: ETW and PresentMon rights ---------------------------------------------------------------------------------------

        // Whether this process runs elevated and the user is in the Performance Log Users group (S-1-5-32-559), which ETW tracing of
        // other processes' presents needs [VERIFY: PresentMon 2.x's documented requirement is administrator or Performance Log Users];
        // and whether a PresentMon executable is on the machine. Read with whoami /groups (a child process, its output parsed).
        private void EtwRights()
        {
            string groups = "";
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo("whoami", "/groups /fo csv /nh")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(info))
                {
                    groups = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                }
            }
            catch (Exception e)
            {
                EmitText("G0.C12.whoami_error", e.GetType().Name + ": " + e.Message);
            }
            bool perfLogUsers = groups.IndexOf("S-1-5-32-559", StringComparison.OrdinalIgnoreCase) >= 0;
            bool admins = groups.IndexOf("S-1-5-32-544", StringComparison.OrdinalIgnoreCase) >= 0;
            bool high = groups.IndexOf("S-1-16-12288", StringComparison.OrdinalIgnoreCase) >= 0 || groups.IndexOf("S-1-16-16384", StringComparison.OrdinalIgnoreCase) >= 0;
            Emit("G0.C12.whoami_read", groups.Length > 0);
            Emit("G0.C12.performance_log_users", perfLogUsers);
            Emit("G0.C12.administrators_group", admins);
            Emit("G0.C12.process_elevated", high);
            var found = new List<string>();
            var places = new List<string>();
            foreach (string env in new[] { "ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA" })
            {
                string root = Environment.GetEnvironmentVariable(env);
                if (string.IsNullOrEmpty(root)) continue;
                places.Add(System.IO.Path.Combine(root, "Intel\\PresentMon"));
                places.Add(System.IO.Path.Combine(root, "PresentMon"));
            }
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            places.AddRange(path.Split(';'));
            foreach (string place in places)
            {
                try
                {
                    if (string.IsNullOrEmpty(place) || !System.IO.Directory.Exists(place)) continue;
                    foreach (string file in System.IO.Directory.GetFiles(place, "PresentMon*.exe", System.IO.SearchOption.AllDirectories)) found.Add(file);
                }
                catch (Exception)
                {
                    // An unreadable folder.
                }
                if (found.Count > 5) break;
            }
            Emit("G0.C12.presentmon_found", found.Count > 0);
            EmitText("G0.C12.presentmon_files", string.Join(" | ", found.ToArray()));
        }
    }
}
