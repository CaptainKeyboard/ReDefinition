namespace ReDefinition.Atmospheres.WeatherState
{
    // THE PACKED WEATHER STATE the regime pass writes beside the I1 record (I1Regime.cginc RegPack): one uint4 per texel and keyframe, for the
    // full classes (RegimeI1Gpu) and the warp tier (WarpTierGpu). Whoever reads the weather's buffers takes the stride from here.
    internal static class PackedWeatherState
    {
        internal const int Bytes = 16;
    }
}
