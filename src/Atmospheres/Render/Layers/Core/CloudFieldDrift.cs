using System;

namespace ReDefinition.Atmospheres
{
    // THE CLOUDS TRAVEL WITH THE WIND (WOLKEN-KONZEPT F3, 2026-11-28): each layer's drift in m east and north, the wind of the layer's height at the camera
    // integrated over time (OwnCloudModule.Run, the same wind and time step as the noise's drift and the motion vectors). The field is read at the place
    // minus the drift: on the CPU in CloudField.Cloud, in the shaders' FieldCloud with the per-slot offset (FieldOffset, uploaded by CloudFieldGpu).
    // Until then the field was fixed to the ground: its clouds stood still and only grew or shrank with the map's share. No Unity type here (the tests).
    internal static class CloudFieldDrift
    {
        internal const int MaxLayers = 4;
        private static readonly double[] driftEastM = new double[MaxLayers], driftNorthM = new double[MaxLayers];

        // THE LIFE CLOCK (WOLKEN-KONZEPT F4): the seconds the clouds have lived (the game's time times CloudMotion.Scale, advanced with the drift and reset with it,
        // so the probe's pinned pictures show the same clouds); CloudField.LifePhase turns it into the living field's phase.
        internal static double LifeSeconds { get; private set; }

        internal static void AdvanceLife(double dt)
        {
            if (dt > 0.0) LifeSeconds += dt;
        }

        // Advances a layer's drift by its wind (m/s east and north) over dt seconds. Kept in double: the offset the GPU gets is wrapped to one tile
        // (FieldOffset), so a drift of 1e9 m keeps 1e-7 m of precision.
        internal static void Advance(int layer, double windEastMs, double windNorthMs, double dt)
        {
            if (layer < 0 || layer >= MaxLayers || !(dt > 0.0)) return;
            driftEastM[layer] += windEastMs * dt;
            driftNorthM[layer] += windNorthMs * dt;
        }

        // A layer's drift in m east and north (0 for a layer without one), for the CPU twins (CloudField.Cloud).
        internal static void Of(int layer, out double eastM, out double northM)
        {
            bool ok = layer >= 0 && layer < MaxLayers;
            eastM = ok ? driftEastM[layer] : 0.0;
            northM = ok ? driftNorthM[layer] : 0.0;
        }

        // Back to zero (a new body or stack: the drift starts again; the field has no place of its own to keep).
        internal static void Reset()
        {
            for (int l = 0; l < MaxLayers; l++) driftEastM[l] = driftNorthM[l] = 0.0;
            LifeSeconds = 0.0;
        }

        // The field's offset of a drift in a form slot's texture coordinate, wrapped to one tile (the shader's FieldCloud subtracts it): the drift rotated
        // and stretched as FieldCloud treats a place (the street direction, the slot's stretch along it) and scaled by the slot's lookup scale.
        internal static void FieldOffset(double eastM, double northM, float[] form, double windCos, double windSin, out double x, out double y)
        {
            double along = (eastM * windCos + northM * windSin) / form[3], across = -eastM * windSin + northM * windCos;
            double s = form[2] / CloudField.TileM;
            double px = (along * windCos - across * windSin) * s, py = (along * windSin + across * windCos) * s;
            x = px - Math.Floor(px);
            y = py - Math.Floor(py);
        }
    }
}
