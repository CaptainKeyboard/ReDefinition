namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE SURFACE MODEL OF A BODY (D-MOD-1 G5, design in MOD-REPORT; P2-v4 C9 "Gas giants without surface: a missing I10 is valid for F2,
    // F3, F8"; P1-v3 2.4 "Gas giants: no terrain (absent is valid)"). From the facts only (no body name): a solid surface with an ocean,
    // a solid surface without one, or no surface. Only the D10 gate reads it so far (TerrainGate); the moisture source, h_eff and the
    // water default follow it with F10 (design).
    internal enum SurfaceModel
    {
        OceanAndLand = 0,
        LandOnly = 1,
        None = 2,
    }

    internal static class SurfaceModels
    {
        internal static SurfaceModel For(bool hasSolidSurface, bool hasOcean)
        {
            if (!hasSolidSurface) return SurfaceModel.None;
            return hasOcean ? SurfaceModel.OceanAndLand : SurfaceModel.LandOnly;
        }
    }

    // THE D10 GATE'S DECISION (P1-v3 2.4 "terrain input for every body with weather is available deterministically before the first
    // evaluation of that body"; D10: no weather of a body before its raster exists). A body WITHOUT a surface has no raster and never will:
    // "absent is valid" (P2 C9), so the gate lets it pass with no raster instead of waiting forever (audit K13). Engine-free; the host
    // (S0FieldHost) asks it every frame of its terrain phase.
    internal enum TerrainGateState
    {
        // the raster is not there yet: wait
        Wait = 0,
        // the raster is there: go with it
        GoWithRaster = 1,
        // the body has no surface: go without a raster (valid)
        GoWithoutSurface = 2,
        // the raster build failed: no weather
        Fail = 3,
    }

    internal static class TerrainGate
    {
        internal static TerrainGateState Decide(SurfaceModel surface, bool rasterReady, bool rasterFailed)
        {
            if (surface == SurfaceModel.None) return TerrainGateState.GoWithoutSurface;
            if (rasterReady) return TerrainGateState.GoWithRaster;
            return rasterFailed ? TerrainGateState.Fail : TerrainGateState.Wait;
        }
    }
}
