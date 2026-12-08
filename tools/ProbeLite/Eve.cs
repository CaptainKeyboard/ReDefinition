using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ProbeLite
{
    // EVE Redux 3.2.2 (the Volumetric Clouds build) by reflection only; ProbeLite references no EVE assembly. Members read from the installed
    // Atmosphere.dll / EVEManager.dll (reflection-only load, 2026-12-05):
    //   Atmosphere.CloudsManager : EVEManagerBase via GenericEVEManager<CloudsObject>; public instance Apply(), non-public instance Clean() (on
    //   EVEManagerBase and overridden), public static GetObjectList() on GenericEVEManager<T>, the manager object in the static field "instance"
    //   of GenericEVEManager<T>, the configs in its static field "configs" (UrlDir.UrlConfig[]).
    //   Atmosphere.RaymarchedCloudsQualityManager: static field temporalUpscaling of enum Atmosphere.TemporalUpscaling (x1 x2 x3 x4 x6 x8 x9
    //   x12 x16 x32); public instance Apply() rebuilds from the first object node (src/Settings/Behaviours/EveBehaviour.cs).
    //   Atmosphere.DeferredRaymarchedVolumetricCloudsRenderer: static ReinitAll().
    // The five managers whose Clean removes every cloud object (G0's C04 list, G0Probe.Census.cs): CloudsManager, ParticleFieldManager,
    // DropletsManager, LightningManager, WetSurfacesManager.
    internal static class EveLite
    {
        internal static readonly string[] Managers = { "CloudsManager", "ParticleFieldManager", "DropletsManager", "LightningManager", "WetSurfacesManager" };
        private static readonly string[] Assemblies = { "Atmosphere", "EVEManager" };
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static bool searched;
        private static readonly Dictionary<string, Type> types = new Dictionary<string, Type>();
        private static MethodInfo cloudsList;

        internal static bool Present
        {
            get
            {
                Find();
                return types.ContainsKey("CloudsManager");
            }
        }

        private static void Find()
        {
            if (searched) return;
            searched = true;
            var wanted = new HashSet<string>(Managers) { "RaymarchedCloudsQualityManager", "DeferredRaymarchedVolumetricCloudsRenderer" };
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (Array.IndexOf(Assemblies, a.GetName().Name) < 0) continue;
                Type[] all;
                try
                {
                    all = a.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    all = e.Types;
                }
                foreach (Type t in all)
                {
                    if (t != null && wanted.Contains(t.Name) && !types.ContainsKey(t.Name)) types[t.Name] = t;
                }
            }
            Lite.Say("EVE types found: " + string.Join(", ", new List<string>(types.Keys).ToArray()));
        }

        private static Type T(string name)
        {
            Find();
            Type t;
            return types.TryGetValue(name, out t) ? t : null;
        }

        private static MethodInfo Method(Type t, string name, bool wantStatic)
        {
            for (Type at = t; at != null; at = at.BaseType)
            {
                foreach (MethodInfo m in at.GetMethods(Declared))
                {
                    if (m.Name == name && m.IsStatic == wantStatic && m.GetParameters().Length == 0 && !m.ContainsGenericParameters) return m;
                }
            }
            return null;
        }

        private static FieldInfo StaticField(Type t, string name)
        {
            for (Type at = t; at != null; at = at.BaseType)
            {
                FieldInfo f = at.GetField(name, Declared);
                if (f != null && f.IsStatic) return f;
            }
            return null;
        }

        private static object Instance(Type t)
        {
            FieldInfo f = StaticField(t, "instance");
            return f != null ? f.GetValue(null) : null;
        }

        // The number of cloud objects (CloudsManager.GetObjectList), -1 where it cannot be read.
        internal static int CloudCount()
        {
            try
            {
                if (cloudsList == null)
                {
                    Type t = T("CloudsManager");
                    if (t == null) return -1;
                    cloudsList = Method(t, "GetObjectList", true);
                    if (cloudsList == null) return -1;
                }
                var list = cloudsList.Invoke(null, null) as ICollection;
                return list != null ? list.Count : -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        // Enabled behaviours of the deferred raymarched renderer (one per camera that draws TVC's volumes); -1 where the type is no behaviour.
        internal static int RendererCount()
        {
            try
            {
                Type t = T("DeferredRaymarchedVolumetricCloudsRenderer");
                if (t == null || !typeof(Behaviour).IsAssignableFrom(t)) return -1;
                int n = 0;
                foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(t))
                {
                    var b = o as Behaviour;
                    if (b != null && b.enabled) n++;
                }
                return n;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static string Call(string manager, string method)
        {
            Type t = T(manager);
            if (t == null) return manager + " absent";
            MethodInfo m = Method(t, method, false);
            if (m == null) return manager + " has no " + method;
            object target = Instance(t);
            if (target == null) return manager + " has no instance";
            try
            {
                m.Invoke(target, null);
                return manager + "." + method + " ok";
            }
            catch (TargetInvocationException e)
            {
                Exception inner = e.InnerException ?? e;
                return manager + "." + method + " threw " + inner.GetType().Name + ": " + inner.Message;
            }
        }

        internal static string CleanAll()
        {
            var sb = new StringBuilder();
            foreach (string m in Managers) sb.Append(Call(m, "Clean")).Append("; ");
            return sb.ToString().Trim();
        }

        // EVE's Apply in its load order, the clouds first (G0's experiment order).
        internal static string ApplyAll()
        {
            var sb = new StringBuilder();
            foreach (string m in Managers) sb.Append(Call(m, "Apply")).Append("; ");
            return sb.ToString().Trim();
        }

        // The quality manager's temporalUpscaling as EVE holds it now ("-" where it cannot be read).
        internal static string Temporal()
        {
            try
            {
                Type t = T("RaymarchedCloudsQualityManager");
                FieldInfo f = t != null ? StaticField(t, "temporalUpscaling") : null;
                object v = f != null ? f.GetValue(null) : null;
                return v != null ? v.ToString() : "-";
            }
            catch (Exception)
            {
                return "-";
            }
        }

        // temporalUpscaling as EVE's own window sets it: into the first object node of its first config, then the manager's Apply (the statics,
        // the renderers and every cloud layer anew). The file is not saved. Returns what happened and the value read back.
        internal static string SetTemporal(string value)
        {
            Type t = T("RaymarchedCloudsQualityManager");
            if (t == null) return "RaymarchedCloudsQualityManager absent";
            FieldInfo cf = StaticField(t, "configs");
            var configs = cf != null ? cf.GetValue(null) as UrlDir.UrlConfig[] : null;
            if (configs == null || configs.Length == 0 || configs[0].config == null || configs[0].config.nodes.Count == 0) return "no quality config node";
            configs[0].config.nodes[0].SetValue("temporalUpscaling", value, true);
            return Call("RaymarchedCloudsQualityManager", "Apply") + "; read back " + Temporal();
        }
    }

    // Reads a value along a member path from a type found by its full name in any loaded assembly (static first member, then instance members);
    // "unreadable: ..." where a step fails. Used to log what Scatterer and Parallax hold in the game.
    internal static class Members
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

        internal static Type Find(string fullName)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try
                {
                    t = a.GetType(fullName, false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (t != null) return t;
            }
            return null;
        }

        internal static object Get(Type t, object target, string name)
        {
            for (Type at = t; at != null; at = at.BaseType)
            {
                FieldInfo f = at.GetField(name, Any);
                if (f != null) return f.GetValue(f.IsStatic ? null : target);
                PropertyInfo p = at.GetProperty(name, Any);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(p.GetGetMethod(true).IsStatic ? null : target, null);
            }
            throw new MissingMemberException(t.FullName, name);
        }

        internal static string Read(string typeName, params string[] path)
        {
            try
            {
                Type t = Find(typeName);
                if (t == null) return "unreadable: no type " + typeName;
                object cur = null;
                Type ct = t;
                foreach (string m in path)
                {
                    cur = Get(ct, cur, m);
                    if (cur == null) return "unreadable: " + m + " is null";
                    ct = cur.GetType();
                }
                return Convert.ToString(cur, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception e)
            {
                Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                return "unreadable: " + inner.GetType().Name + " " + inner.Message;
            }
        }

        // What the game holds of the values the run wrote (BASELINE-1080-PLAN section 2), one log line. Paths from src/Migration/surface.txt
        // (Parallax) and G0's census (Scatterer.Instance.mainSettings).
        internal static string ModValues()
        {
            const string P = "Parallax.ConfigLoader";
            return "Scatterer m_fourierGridSize " + Read("Scatterer.Scatterer", "Instance", "mainSettings", "m_fourierGridSize")
                   + "; Parallax maxTessellation " + Read(P, "parallaxGlobalSettings", "terrainGlobalSettings", "maxTessellation")
                   + ", tessellationEdgeLength " + Read(P, "parallaxGlobalSettings", "terrainGlobalSettings", "tessellationEdgeLength")
                   + ", densityMultiplier " + Read(P, "parallaxGlobalSettings", "scatterGlobalSettings", "densityMultiplier")
                   + ", rangeMultiplier " + Read(P, "parallaxGlobalSettings", "scatterGlobalSettings", "rangeMultiplier")
                   + ", lightShadowsQuality " + Read(P, "parallaxGlobalSettings", "lightingGlobalSettings", "lightShadowsQuality")
                   + ", scaledRaymarchedShadowStepCount " + Read(P, "parallaxGlobalSettings", "scaledGlobalSettings", "scaledRaymarchedShadowStepCount")
                   + "; EVE temporalUpscaling " + EveLite.Temporal()
                   + "; KSP TEXTURE_QUALITY " + GameSettings.TEXTURE_QUALITY + ", TERRAIN_SHADER_QUALITY " + GameSettings.TERRAIN_SHADER_QUALITY;
        }
    }

    // Firefly 1.0.6 by reflection (members read from the installed Firefly.dll, 2026-12-05): the vessel module Firefly.AtmoFxModule with its float
    // field lastStrength (the re-entry effect's strength, 0 = no effect) and its own camera, a Camera named "AtmoFxCamera - <part> (<vessel>)".
    internal static class FireflyLite
    {
        private static FieldInfo strength;
        private static bool searched;

        internal static double Strength(Vessel v)
        {
            try
            {
                double max = 0.0;
                foreach (VesselModule m in v.vesselModules)
                {
                    if (m == null || m.GetType().FullName != "Firefly.AtmoFxModule") continue;
                    if (!searched)
                    {
                        searched = true;
                        strength = m.GetType().GetField("lastStrength", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    }
                    if (strength == null) return double.NaN;
                    max = Math.Max(max, Convert.ToDouble(strength.GetValue(m), System.Globalization.CultureInfo.InvariantCulture));
                }
                return max;
            }
            catch (Exception)
            {
                return double.NaN;
            }
        }

        // Enabled cameras whose name starts with "AtmoFxCamera" (Camera.allCameras lists the enabled ones).
        internal static int Cameras()
        {
            int n = 0;
            foreach (Camera c in Camera.allCameras)
                if (c != null && c.name.StartsWith("AtmoFxCamera", StringComparison.Ordinal)) n++;
            return n;
        }
    }

    // Mod windows that F2 (onHideUI) does not hide in a scene the fps scenario measures: Kerbal Engineer's tracking-station display stack (an IMGUI
    // window; KerbalEngineer.TrackingStation.DisplayStackTS, read from the installed KerbalEngineer.dll). Disabling the behaviour stops its OnGUI for
    // this scene only; nothing is saved.
    internal static class ModWindows
    {
        private static readonly string[] Types = { "KerbalEngineer.TrackingStation.DisplayStackTS" };

        internal static string Hide()
        {
            var done = new List<string>();
            foreach (string name in Types)
            {
                Type t = Members.Find(name);
                if (t == null || !typeof(Behaviour).IsAssignableFrom(t)) continue;
                foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(t))
                {
                    var b = o as Behaviour;
                    if (b == null || !b.enabled) continue;
                    b.enabled = false;
                    done.Add(t.Name);
                }
            }
            return done.Count > 0 ? "hidden: " + string.Join(", ", done.ToArray()) : "no mod window to hide";
        }
    }

    // TUFX 1.1.1 by reflection (members read from the installed TUFX.dll, 2026-12-05): TUFX.TexturesUnlimitedFXLoader.INSTANCE (static field),
    // CurrentProfileName (property), ChangeProfileForScene(string, TUFX.TUFXScene); TUFXScene MainMenu 0, SpaceCenter 1, Editor 2, Flight 3,
    // Map 4, Internal 5, TrackingStation 6. TVC's Readme: "select the profile ingame from TUFX menu" -> Blackrack_TUFX in every scene.
    internal static class TufxLite
    {
        internal const string Profile = "Blackrack_TUFX";
        internal static int Changes;

        private static object Loader(out Type t)
        {
            t = Members.Find("TUFX.TexturesUnlimitedFXLoader");
            if (t == null) return null;
            FieldInfo f = t.GetField("INSTANCE", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            return f != null ? f.GetValue(null) : null;
        }

        // The profile TUFX applies now ("-" where TUFX cannot be read).
        internal static string Current()
        {
            try
            {
                Type t;
                object loader = Loader(out t);
                if (loader == null) return "-";
                PropertyInfo p = t.GetProperty("CurrentProfileName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object v = p != null ? p.GetValue(loader, null) : null;
                return v != null ? v.ToString() : "none";
            }
            catch (Exception)
            {
                return "-";
            }
        }

        // The scene TUFX names the current view by: the map view in the flight is Map.
        internal static int SceneIndex()
        {
            switch (HighLogic.LoadedScene)
            {
                case GameScenes.SPACECENTER: return 1;
                case GameScenes.TRACKSTATION: return 6;
                case GameScenes.FLIGHT: return MapView.MapIsEnabled ? 4 : 3;
                default: return 0;
            }
        }

        // Blackrack_TUFX for the current scene where TUFX applies another; returns what was found and done.
        internal static string Ensure()
        {
            string now = Current();
            if (now == Profile || now == "-") return now;
            try
            {
                Type t;
                object loader = Loader(out t);
                MethodInfo m = t.GetMethod("ChangeProfileForScene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) return now + " (no ChangeProfileForScene)";
                Type sceneType = m.GetParameters()[1].ParameterType;
                m.Invoke(loader, new[] { (object)Profile, Enum.ToObject(sceneType, SceneIndex()) });
                Changes++;
                string after = Current();
                Lite.Warn("TUFX applied " + now + " in scene " + SceneIndex() + "; changed to " + Profile + ", now " + after);
                return after;
            }
            catch (Exception e)
            {
                Lite.Warn("TUFX profile could not be changed: " + e.GetType().Name + " " + e.Message);
                return now;
            }
        }
    }
}
