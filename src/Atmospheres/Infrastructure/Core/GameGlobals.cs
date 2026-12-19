using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // The statics of FlightGlobals that need the FlightGlobals object (ActiveVessel, Bodies, VesselsLoaded, GetHomeBody) throw a
    // NullReferenceException while it does not exist: in the main menu, while a scene loads and for a frame after a scene is left. A
    // module tick reads them through this class and gets null instead. Present is the seam: the unit tests replace it to play the
    // absent game.
    internal static class GameGlobals
    {
        private static readonly Func<bool> GameDefault = () => FlightGlobals.fetch != null;
        private static Func<bool> present = GameDefault;

        // Whether the FlightGlobals object exists.
        internal static bool Present
        {
            get { return present(); }
        }

        // Replaces the presence test (tests only); null restores the game's.
        internal static void SetPresence(Func<bool> test)
        {
            present = test ?? GameDefault;
        }

        // The active vessel, or null when there is no FlightGlobals or no active vessel.
        internal static Vessel ActiveVessel
        {
            get { return Present ? FlightGlobals.ActiveVessel : null; }
        }

        // The bodies, or null when there is no FlightGlobals.
        internal static List<CelestialBody> Bodies
        {
            get { return Present ? FlightGlobals.Bodies : null; }
        }

        // The loaded vessels, or null when there is no FlightGlobals.
        internal static List<Vessel> VesselsLoaded
        {
            get { return Present ? FlightGlobals.VesselsLoaded : null; }
        }

        // The home body, or null when there is no FlightGlobals.
        internal static CelestialBody HomeBody
        {
            get { return Present && FlightGlobals.Bodies != null ? FlightGlobals.GetHomeBody() : null; }
        }

        // GF5: the body whose sphere of influence holds the active vessel (FlightGlobals.currentMainBody), or null when there is no
        // FlightGlobals
        internal static CelestialBody MainBody
        {
            get { return Present ? FlightGlobals.currentMainBody : null; }
        }

        // GF2 (DECISIONS D-LIGHT-SRC-1: light sources from the game, never constants): the star that lights a body: the first body with
        // isStar up its chain of reference bodies (a moon -> its planet -> the planet's star; a star added or swapped by another mod is
        // found the same way), else the chain's root (a system without a flagged star); null without a body. One star per body (the
        // light-format note P30/P31 designs N light sources).
        internal static CelestialBody StarOf(CelestialBody body)
        {
            CelestialBody b = body;
            for (int i = 0; i < 16 && b != null; i++)
            {
                if (b.isStar) return b;
                if (b.referenceBody == null || b.referenceBody == b) return b == body ? null : b;
                b = b.referenceBody;
            }
            return null;
        }

        // GF4 (global-feed DESIGN 2.4 "Map view / TS (G2): same march from the map/planetarium camera, pose in body metres (scaled x
        // ScaleFactor)"): the map view's camera (the planetarium camera that draws scaled space) while the map view is on, else null.
        // GF-PKG-3 item 4: also in the tracking station (the same planetarium camera draws the scene there)
        internal static UnityEngine.Camera MapCamera
        {
            get { return Present && (InTrackingStation || MapView.MapIsEnabled) && PlanetariumCamera.fetch != null ? PlanetariumCamera.Camera : null; }
        }

        // GF-PKG-3 item 4: the loaded scene, and whether it is the tracking station
        internal static GameScenes Scene
        {
            get { return HighLogic.LoadedScene; }
        }

        internal static bool InTrackingStation
        {
            get { return HighLogic.LoadedScene == GameScenes.TRACKSTATION; }
        }

        // A scaled-space position in the game's world (local) frame (ScaledSpace.ScaledToLocalSpace: x ScaleFactor about the scene origin).
        internal static Vector3d ScaledToWorld(Vector3d scaled)
        {
            return ScaledSpace.ScaledToLocalSpace(scaled);
        }

        // The scaled space's metres per unit (ScaledSpace.ScaleFactor).
        internal static double ScaledFactor
        {
            get { return ScaledSpace.ScaleFactor; }
        }

        // The time warp's current rate (1 without a TimeWarp object).
        internal static float WarpRate
        {
            get { return TimeWarp.fetch != null ? TimeWarp.CurrentRate : 1f; }
        }

        // The sun (body 0), or null.
        internal static CelestialBody Sun
        {
            get
            {
                List<CelestialBody> bodies = Bodies;
                return bodies != null && bodies.Count > 0 ? bodies[0] : null;
            }
        }
    }
}
