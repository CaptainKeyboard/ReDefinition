using System;
using System.Collections;
using System.Reflection;
using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // R31 "never both drawn" with EVE installed (a-items fix F1; S0-PLAN O8; CloudSourceKind.ReDefinition "EVE's weather layers on the body
    // are off"): while the S0 field host draws the home body (its draw condition CloudGates.FieldDrawsHome, evaluated per camera frame in
    // S0FieldHost.PreCull, which calls HandOver with that result before it records the march: no frame with both), EVE's own clouds of
    // that body are not drawn; in a frame the field does not draw it (from the Mun or Minmus, the map view switch off, the main menu, the
    // Space Center) they are EVE's. EVE keeps one CelestialBodyCloudsHandler per body in CloudsManager.celestialBodyCloudsHandlers;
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

        // The frame of the field's last draw of the held body, and when the held handler is next checked against an EVE re-apply.
        private static int lastDrawFrame = int.MinValue / 2;
        private static float nextStaleCheck;
        internal const float StaleCheckIntervalS = 1f;

        // THE HAND-OVER (a-items R1 / R2): the field's draw result of this camera frame for the home body (S0FieldHost.PreCull,
        // CloudGates.FieldDrawsHome), called before the field records its march. Drawn: EVE's clouds of the body are unloaded in this
        // frame (the field's first draw has no EVE beside it). Not drawn: they go back to EVE at once. Main thread, never throws.
        internal static void HandOver(bool fieldDraws, string body)
        {
            if (fieldDraws) lastDrawFrame = UnityEngine.Time.frameCount;
            if (!fieldDraws && held == null) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (fieldDraws && held != null && heldBody == body && now < nextStaleCheck) return;
            nextStaleCheck = now + StaleCheckIntervalS;
            Step(fieldDraws, body);
        }

        // The module's check for frames without a hand-over call (the host switched off and unhooked, a scene switch): the field drew the
        // held body in neither of the last two frames -> back to EVE.
        internal static void GiveBackIfNotDrawn()
        {
            if (held != null && UnityEngine.Time.frameCount - lastDrawFrame > 2) Step(false, "");
        }

        // One step: yields the body's EVE clouds (wanted, body the body's name) or gives them back (not wanted). Main thread. A throw at
        // any point gives a handler already taken back (finally) and stops the yield for the session (EVE's clouds stay EVE's).
        private static void Step(bool wanted, string body)
        {
            if (!Available) return;
            IList handlers = null;
            bool ok = false;
            try
            {
                object mgr = instanceProperty.GetValue(null, null);
                handlers = mgr != null ? handlersField.GetValue(mgr) as IList : null;
                if (handlers == null)
                {
                    ok = true;
                    return;
                }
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
                    if (h != null)
                    {
                        // out of the list first and held, so that a throw in the unload still gives it back (finally)
                        handlers.Remove(h);
                        held = h;
                        heldBody = body;
                        if ((bool)isLoadedField.GetValue(h))
                        {
                            unloadBody.Invoke(h, new object[] { getList.Invoke(null, null) });
                            postApply.Invoke(mgr, null);
                        }
                        AtmospheresLog.Say("EVE yield: EVE's clouds of " + body + " are not drawn while the field draws the body (R31)");
                    }
                }
                else if (held != null) GiveBack(handlers);
                ok = true;
            }
            catch (Exception e)
            {
                summary = "failed (" + CompatibilityLog.Reason(e) + ")";
                AtmospheresLog.Say("EVE yield: " + summary);
            }
            finally
            {
                if (!ok)
                {
                    complete = false;
                    try
                    {
                        if (held != null && handlers != null && !handlers.Contains(held)) handlers.Add(held);
                    }
                    catch (Exception)
                    {
                        // nothing more can be done: EVE's list is not reachable
                    }
                    held = null;
                    heldBody = "";
                }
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

    // The give-back of EveBodyYield for frames without the host's hand-over (the host off and unhooked, a scene without its camera).
    [AtmospheresModule(61)]
    internal sealed class EveYieldModule : IAtmospheresModule
    {
        public void Init()
        {
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Tick(float dt)
        {
            EveBodyYield.GiveBackIfNotDrawn();
        }

        public void Shutdown()
        {
            EveBodyYield.HandOver(false, "");
        }
    }
}
