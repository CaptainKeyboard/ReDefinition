using System.Globalization;
using UnityEngine;

namespace ProbeLite
{
    // The fps scenario's vessel: one Mk1 command pod (mk1pod.v2) with a Mk16 canopy, made as KSP makes a vessel and added to the game in memory,
    // in the air over the pad, as G0 did (src/Atmospheres/Testing/Recon/AtmoRecon.Flight.cs AddVessel, G0Probe.ToFlight). Every other vessel
    // leaves the game in memory first: the save's "Kerbal X" stood on the pad under G0's held pod and exploded (G0 fix round 3). The save files
    // are put back by the runner's snapshot. Our later field measurement uses the same pod (BASELINE-1080-PLAN.md section 2).
    internal static class Pod
    {
        internal const string Name = "ProbeLite pod";

        // Returns the index of the pod in the game's vessels.
        internal static int Add(Game game, CelestialBody body, double latitude, double longitude, double altitude, out int removed)
        {
            removed = game.flightState.protoVessels.Count;
            game.flightState.protoVessels.Clear();
            double ut = Planetarium.GetUniversalTime();
            game.flightState.universalTime = ut;
            uint podId = ShipConstruction.GetUniqueFlightID(game.flightState);
            uint canopyId = ShipConstruction.GetUniqueFlightID(game.flightState);
            if (canopyId == podId) canopyId = podId + 1;
            // The canopy on the pod's top node: the stack attachment is saved as the other part's index (pod "attN = top, 1", canopy
            // "attN = bottom, 0"); its place is the pod's top node plus its own bottom node at its scale of 0.1 (AtmoRecon's numbers).
            ConfigNode pod = ProtoVessel.CreatePartNode("mk1pod.v2", podId);
            ConfigNode canopy = ProtoVessel.CreatePartNode("parachuteSingle", canopyId);
            pod.SetValue("parent", "0", true);
            pod.SetValue("position", "0,0,0", true);
            pod.RemoveValues("attN");
            pod.AddValue("attN", "top, 1");
            pod.AddValue("attN", "bottom, -1");
            canopy.SetValue("parent", "0", true);
            canopy.SetValue("position", "0,0.6544405,0", true);
            canopy.SetValue("rotation", "0,0,0,1", true);
            canopy.RemoveValues("attN");
            canopy.AddValue("attN", "bottom, 0");
            // In the air: an orbit from the position over the ground at rest with the ground.
            var orbit = new Orbit(0.0, 0.0, body.Radius + 100000.0, 0.0, 0.0, 0.0, ut, body);
            Vector3d surface = body.GetWorldSurfacePosition(latitude, longitude, altitude) - body.position;
            orbit.UpdateFromStateVectors(surface.xzy, Vector3d.Cross(body.angularVelocity, surface).xzy, body, ut);
            ConfigNode node = ProtoVessel.CreateVesselNode(Name, VesselType.Ship, orbit, 0, new[] { pod, canopy });
            node.SetValue("sit", Vessel.Situations.FLYING.ToString());
            node.SetValue("landed", "False");
            node.SetValue("splashed", "False");
            node.SetValue("skipGroundPositioning", "True");
            node.SetValue("lat", latitude.ToString(CultureInfo.InvariantCulture));
            node.SetValue("lon", longitude.ToString(CultureInfo.InvariantCulture));
            node.SetValue("alt", altitude.ToString(CultureInfo.InvariantCulture));
            Quaternion upright = Quaternion.FromToRotation(Vector3.up, (Vector3)body.GetRelSurfaceNVector(latitude, longitude));
            node.SetValue("rot", KSPUtil.WriteQuaternion(upright));
            game.flightState.protoVessels.Add(new ProtoVessel(node, game));
            return game.flightState.protoVessels.Count - 1;
        }
    }
}
