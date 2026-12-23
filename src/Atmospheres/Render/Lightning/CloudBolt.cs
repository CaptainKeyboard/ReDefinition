using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // A lightning flash as a point light inside the clouds, as the lightning module hands it to a cloud renderer (LightningModule.FillBolts):
    // position in the world, the range in m at which the light has fallen to half, colour times intensity.
    internal struct CloudBolt
    {
        // The most flashes at once.
        internal const int Max = 4;

        public Vector3 Position;
        public float RangeM;
        public Color Colour;
    }
}
