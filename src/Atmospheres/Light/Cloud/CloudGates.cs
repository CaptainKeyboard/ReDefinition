using System;

namespace ReDefinition.Atmospheres
{
    // The switches that decide whether the weather field exists and whether a cloud renderer draws, as functions of the settings (a delegate from a
    // key to its number: AtmospheresSettings.Number in the game, a fixture in a test). The modules call these functions, so a test that evaluates them
    // with the effective settings of a series start (the K-T2 gate audit) evaluates the real gate, not a copy. The rest of each gate (the scene, the
    // body's status, the field itself) is in the module and named in tests/ReDefinition.Tests/Atmospheres/T09/GateAuditTests.cs.
    internal static class CloudGates
    {
        private static bool On(Func<string, double> v, string key)
        {
            return v(key) != 0.0;
        }

        // GeneratorModule.Tick: the generator's field is put into WeatherHub.Field only while this is true. weatherEffects is off by default.
        internal static bool GeneratorInstalled(Func<string, double> v)
        {
            return On(v, AtmospheresSettings.Keys.Enabled) && On(v, AtmospheresSettings.Keys.WeatherEffects) && On(v, AtmospheresSettings.Keys.GenEnabled);
        }

        // EveCloudModule.Tick: the painter that feeds EVE's layers (TVC) works only while this is true.
        internal static bool EvePainterOn(Func<string, double> v)
        {
            return On(v, AtmospheresSettings.Keys.Enabled) && On(v, AtmospheresSettings.Keys.WeatherEffects);
        }

        // The settings half of OwnCloudModule's gate (OwnCloudPlan.Wanted): the mod is on and the own clouds are on with the source in force Ours.
        // eveBlocked is EveRenderCompat.Blocked (EVE cannot render: Eve and Both fall back to Ours).
        internal static bool OwnPassSwitches(Func<string, double> v, bool eveBlocked)
        {
            CloudSourceKind source = CloudModeModel.Effective((CloudSourceKind)(int)v(AtmospheresSettings.Keys.CloudSource), eveBlocked);
            return On(v, AtmospheresSettings.Keys.Enabled) && OwnCloudOptions.Active(v, source);
        }

        // R31 "never both drawn" and S0-PLAN O8 (a-items item 1, REQUIREMENTS-TRACE A1 / B3 / P0): the S0 field host (S0FieldHost, ON by
        // default) IS the product's renderer of the cloud source ReDefinition: it may draw over a body while the mod is on, the own clouds are
        // on (ownClouds) and the source in force for the body is ReDefinition (bodySource: the body's own cloudSource, null where it has none,
        // else the setting; eveBlocked: EveRenderCompat.Blocked, under which Eve and Both fall back to ReDefinition, CloudModeModel.Effective).
        // Eve and Both leave the clouds to EVE's layers, None draws no clouds of ours. layerPassDrawing (OwnCloudModule.Drawing, the runtime
        // check) closes it in the one frame in which the old layer pass still draws after the test DLL switched the host on.
        internal static bool S0FieldMayDraw(Func<string, double> v, CloudSourceKind? bodySource, bool eveBlocked, bool layerPassDrawing)
        {
            return S0FieldGateWhy(v, bodySource, eveBlocked, layerPassDrawing).Length == 0;
        }

        // Why S0FieldMayDraw is closed ("" when open), for the host's log line and the probe's rows.
        internal static string S0FieldGateWhy(Func<string, double> v, CloudSourceKind? bodySource, bool eveBlocked, bool layerPassDrawing)
        {
            if (!On(v, AtmospheresSettings.Keys.Enabled)) return "the mod is off";
            if (layerPassDrawing) return "the own layer pass draws";
            CloudSourceKind configured = bodySource ?? (CloudSourceKind)(int)v(AtmospheresSettings.Keys.CloudSource);
            CloudSourceKind source = CloudModeModel.Effective(configured, eveBlocked);
            if (source != CloudSourceKind.ReDefinition)
                return (bodySource.HasValue ? "the body's cloudSource " : "cloudSource ") + configured + " selects " + (source == CloudSourceKind.None ? "no clouds of ours" : "EVE's layers");
            if (!On(v, AtmospheresSettings.Keys.OwnClouds)) return "ownClouds is off";
            return "";
        }

        // S0-PLAN O8 (a-items item 1): the OLD renderers of the source ReDefinition (the own layer pass, the storm slab VolumePass, the own 2D
        // shell) are no cloud source of the product. They draw only while the S0 field host is off (fieldHostOn: S0FieldHost.Enabled), and
        // only the test DLL switches it off (S0HostSwitch: the probes of the old series start with it off). Their removal is D-GF-101 (1).
        internal static bool OldOwnRenderersMayDraw(bool fieldHostOn)
        {
            return !fieldHostOn;
        }

        // THE FIELD'S DRAW CONDITION for a camera frame (S0FieldHost.PreCull; GF-PKG-3 item 4, check F6): the host is on, the body the
        // camera is at is the home body (in the tracking station always the home body), the view's own switch is on (TrackingStationOn in
        // the tracking station, MapViewOn in the map view), the renderer gate is open (S0FieldMayDraw for the home body) and the home
        // body has a star. a-items R1: EVE's own clouds of the home body yield on exactly this result of the same frame
        // (EveBodyYield.HandOver): from the Mun or Minmus, or with the map view switch off, the field does not draw and EVE keeps them.
        internal static bool FieldDrawsHome(bool hostOn, bool activeIsHome, bool trackingStation, bool mapView, bool trackingStationOn, bool mapViewOn,
            bool gateOpen, bool starFound)
        {
            return hostOn && activeIsHome && FieldViewOn(trackingStation, mapView, trackingStationOn, mapViewOn) && gateOpen && starFound;
        }

        // The view's own switch of the field: the tracking station's, the map view's, or on in the flight view.
        internal static bool FieldViewOn(bool trackingStation, bool mapView, bool trackingStationOn, bool mapViewOn)
        {
            return trackingStation ? trackingStationOn : mapView ? mapViewOn : true;
        }

        // The source in force for the settings.
        internal static CloudSourceKind EffectiveSource(Func<string, double> v, bool eveBlocked)
        {
            return CloudModeModel.Effective((CloudSourceKind)(int)v(AtmospheresSettings.Keys.CloudSource), eveBlocked);
        }

        // One line with the switches of the gates, for the log and the preflight.
        internal static string Describe(Func<string, double> v)
        {
            return "enabled " + v(AtmospheresSettings.Keys.Enabled).ToString("0") + ", weatherEffects " + v(AtmospheresSettings.Keys.WeatherEffects).ToString("0")
                   + ", genEnabled " + v(AtmospheresSettings.Keys.GenEnabled).ToString("0") + ", cloudSource " + (CloudSourceKind)(int)v(AtmospheresSettings.Keys.CloudSource)
                   + ", ownClouds " + v(AtmospheresSettings.Keys.OwnClouds).ToString("0");
        }
    }
}
