using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // R31 "never both drawn" with EVE installed (a-items fix F1; S0-PLAN O8; CloudSourceKind.ReDefinition "EVE's weather layers on the body
    // are off"): while the S0 field host draws a body under the source ReDefinition in force (CloudGates.EveOwnLayersYield), EVE's own
    // clouds of that body are not drawn. EVE keeps one CelestialBodyCloudsHandler per body in CloudsManager.celestialBodyCloudsHandlers;
    // its Update loads a body's CloudsObjects (every layer: the raymarched volume, the 2D layer, particle fields, droplets, sound) when the
    // camera or the vessel is near and unloads them far away (UnloadBody: Remove + destroy + out of the object list), and calls
    // PostApplyConfigNodes (inter-cloud shadows, onApply) after each. This class does exactly that unload for the body and takes the
    // handler out of the list, so EVE's distance check does not load it again; when the field stops being the body's renderer the
    // handler goes back into the list and EVE's own Update loads the body as it loads any near body. EVE's config (the player's cfg
    // files, EVE's ConfigNodes) is not touched. A CloudsManager.Apply (EVE's window, a manager's re-apply) rebuilds every handler from the
    // config: the held one is then stale and dropped, and the next tick yields the new one. Atmosphere.dll 3.2.2.0, source tree release-5
    // CloudsManager.cs:20, 65-83, 90-94, 135-160, 231-254, 596-616 (AssumptionsEveYield).
    internal static class EveBodyYield
    {
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;

        private static bool looked, complete;
        private static string summary = "not looked for";
        private static PropertyInfo instanceProperty, handlerBodyProperty, objectBodyProperty;
        private static FieldInfo handlersField, isLoadedField;
        private static MethodInfo getList, unloadBody, postApply;

        // The handler taken out of EVE's list, and its body's name ("" none).
        private static object held;
        private static string heldBody = "";

        internal static string Summary
        {
            get
            {
                Look();
                return summary;
            }
        }

        // The body whose EVE clouds are yielded now ("" none).
        internal static string YieldedBody
        {
            get { return heldBody; }
        }

        internal static bool Available
        {
            get
            {
                Look();
                return complete;
            }
        }

        private static void Look()
        {
            if (looked) return;
            looked = true;
            try
            {
                Type manager = TypeLookup.Find("Atmosphere.CloudsManager");
                if (manager == null)
                {
                    summary = "EVE is not installed";
                    return;
                }
                var link = new ReflectLink();
                Type handler = link.Type("Atmosphere.CelestialBodyCloudsHandler");
                Type layer = link.Type("Atmosphere.CloudsObject");
                instanceProperty = link.Property(manager, "CloudsManager", "Instance", Static);
                getList = link.Method(manager, "CloudsManager", "GetObjectList", Static, null);
                handlersField = link.Field(manager, "CloudsManager", "celestialBodyCloudsHandlers", Instance);
                postApply = link.Method(manager, "CloudsManager", "PostApplyConfigNodes", Instance, Type.EmptyTypes);
                handlerBodyProperty = link.Property(handler, "CelestialBodyCloudsHandler", "CelestialBody", Instance);
                isLoadedField = link.Field(handler, "CelestialBodyCloudsHandler", "isLoaded", Instance, typeof(bool));
                unloadBody = link.Method(handler, "CelestialBodyCloudsHandler", "UnloadBody", Instance, null);
                objectBodyProperty = link.Property(layer, "CloudsObject", "Body", Instance);
                complete = link.Complete;
                if (complete && !AtmospheresAssumptions.Holds(AssumptionsEveYield.Id))
                {
                    ForeignAssumption a = AtmospheresAssumptions.Find(AssumptionsEveYield.Id);
                    complete = false;
                    summary = "not used (" + (a != null ? a.State + ": " + a.Problem : "assumption unknown") + ")";
                    return;
                }
                summary = complete ? "found (CloudsManager -> CelestialBodyCloudsHandler.UnloadBody)" : "not controllable (missing " + link.MissingText() + ")";
            }
            catch (Exception e)
            {
                complete = false;
                summary = "not controllable (" + CompatibilityLog.Reason(e) + ")";
            }
        }

        // One step: yields the body's EVE clouds (wanted, body the body's name) or gives them back (not wanted). Main thread.
        internal static void Step(bool wanted, string body)
        {
            if (!Available) return;
            try
            {
                object mgr = instanceProperty.GetValue(null, null);
                IList handlers = mgr != null ? handlersField.GetValue(mgr) as IList : null;
                if (handlers == null) return;
                if (held != null && handlers.Count > 0 && Find(handlers, heldBody) != null)
                {
                    // EVE re-applied (a fresh handler for the body is in the list): the held one is stale
                    held = null;
                    heldBody = "";
                }
                if (wanted && !string.IsNullOrEmpty(body))
                {
                    if (held != null && heldBody != body) GiveBack(handlers);
                    object h = Find(handlers, body);
                    if (h == null) return;
                    if ((bool)isLoadedField.GetValue(h))
                    {
                        unloadBody.Invoke(h, new object[] { getList.Invoke(null, null) });
                        postApply.Invoke(mgr, null);
                    }
                    handlers.Remove(h);
                    held = h;
                    heldBody = body;
                    AtmospheresLog.Say("EVE yield: EVE's clouds of " + body + " are not drawn while the field draws the body (R31)");
                }
                else if (held != null) GiveBack(handlers);
            }
            catch (Exception e)
            {
                complete = false;
                summary = "failed (" + CompatibilityLog.Reason(e) + ")";
                AtmospheresLog.Say("EVE yield: " + summary);
            }
        }

        private static void GiveBack(IList handlers)
        {
            handlers.Add(held);
            AtmospheresLog.Say("EVE yield: EVE's clouds of " + heldBody + " are EVE's again (EVE loads them when near)");
            held = null;
            heldBody = "";
        }

        private static object Find(IList handlers, string body)
        {
            foreach (object h in handlers)
            {
                var cb = handlerBodyProperty.GetValue(h, null) as CelestialBody;
                if (cb != null && cb.bodyName == body) return h;
            }
            return null;
        }

        // EVE's CloudsObjects of a body in EVE's live object list (0 without EVE): the probe's row.
        internal static int LoadedLayers(string body)
        {
            if (!Available) return 0;
            var list = getList.Invoke(null, null) as IList;
            if (list == null) return 0;
            int n = 0;
            foreach (object o in list)
            {
                var cb = objectBodyProperty.GetValue(o, null) as CelestialBody;
                if (cb != null && cb.bodyName == body) n++;
            }
            return n;
        }
    }

    // The tick of EveBodyYield: once a second the rule CloudGates.EveOwnLayersYield with the live state of the field host and the settings.
    [AtmospheresModule(61)]
    internal sealed class EveYieldModule : IAtmospheresModule
    {
        private const float IntervalS = 1f;
        private float next;

        public void Init()
        {
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Tick(float dt)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < next) return;
            next = now + IntervalS;
            if (!GameGlobals.Present && string.IsNullOrEmpty(EveBodyYield.YieldedBody)) return;
            string body = S0FieldHost.BoundBody;
            CelestialBody cb = null;
            if (!string.IsNullOrEmpty(body) && GameGlobals.Present)
                foreach (CelestialBody b in GameGlobals.Bodies)
                    if (b != null && b.bodyName == body) cb = b;
            BodyClimate c = cb != null ? Bodies.Get(cb) : null;
            GameScenes scene = GameGlobals.Scene;
            bool wanted = CloudGates.EveOwnLayersYield(S0FieldHost.Running, cb != null, scene == GameScenes.FLIGHT || scene == GameScenes.TRACKSTATION,
                                                       AtmospheresSettings.Number, c != null ? c.Clouds.Source : null, EveRenderCompat.Blocked);
            EveBodyYield.Step(wanted, body);
        }

        public void Shutdown()
        {
            EveBodyYield.Step(false, "");
        }
    }
}
