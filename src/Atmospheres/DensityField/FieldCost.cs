namespace ReDefinition.Atmospheres.DensityField
{
    // FS18 STRUCTURAL COST LEVERS of the field march (S0-PLAN FS18; owner 12-08: "Schau was wir bereits hatten und was dir im neuen System
    // helfen kann"): techniques of the old layer march (LayerRenderer.LightCutoff, the fast path's 12 m clear floor) carried into the field
    // march. ONE place for the product values; the CPU twin (FieldRayMarch, DensityFieldSlice.BillowDisp) and the host (the weather
    // player's FieldScene: _FsLightReuse.yz, _FsCost, MarchSettings.TMin / ClearFloorM, the reconstruction's cell) read them. Static and
    // settable for measurements (the explore tests and the player's cost knobs set them and call Reset afterwards).
    internal static class FieldCost
    {
        // (1) WEIGHT-BASED LIGHT REUSE (old LayerRenderer.LightCutoff 0.10, PRUEFPROTOKOLL 401 / 402): a cloudy sample whose weight in the
        // pixel, w = T_before x the step's opacity (StepAllocator.Opacity; GPU MarchStepOpacity), is below LightCutW reuses the ray's last
        // J instead of a new light evaluation (only when a J exists on the ray). LightCutAccum: the weights of the samples served by one J
        // are summed and the J is renewed once the sum would reach LightCutW (each J serves at most LightCutW of the pixel beyond its own
        // sample). 0 = off (FS17: reuse by distance only). GPU _FsLightReuse.y (cutoff), .z (1 = summed).
        // FS18 CPU (fs18-cpu): summed 0.10 J x0.42-0.45 at display mean |d| <= 0.004 (p99 <= 0.024 near views); the old per-sample rule at
        // 0.10 flattened the shaded underside (mean |d| 0.0135 at ground_up), not taken
        internal const float ProductLightCutW = 0.10f;
        internal const bool ProductLightCutAccum = true;
        // (2) the march's early termination (P4-v4 R13 0.003): the ray ends below this transmittance (alpha 1 - T stays as marched).
        internal const float ProductTMin = 0.01f;
        // (3) BILLOW OCTAVE CUT: BillowLodCut lowers the lod at which an octave's read fades to its level mean (product fade
        // saturate(levels - 2 - cut - lod); FS17: 0); BillowTCut: below this ray transmittance the octaves from BillowTCutFirst on (0 = the
        // turret and all octaves, 1 = octaves 1-3) are their level mean (0 = off). Light taps and the light fill never cut by T.
        // GPU _FsCost.x, .y, .z.
        internal const float ProductBillowLodCut = 1f;
        internal const float ProductBillowTCut = 0.1f;
        internal const int ProductBillowTCutFirst = 1;
        // (4) the clear-air floor of a step after a clear sample (FS2: 6 m; the old fast path 12 m).
        internal const float ProductClearFloorM = 9f;
        // (5) LAST RESORT, knob only: the reconstruction's interleave cell (3 = 1 of 9 rays per frame, 4 = 1 of 16).
        internal const int ProductReconCell = 3;

        // FS17's values (all levers off): the measurement base
        internal const float Fs17TMin = 0.003f, Fs17ClearFloorM = 6f;

        internal static float LightCutW = ProductLightCutW;
        internal static bool LightCutAccum = ProductLightCutAccum;
        internal static float TMin = ProductTMin;
        internal static float BillowLodCut = ProductBillowLodCut;
        internal static float BillowTCut = ProductBillowTCut;
        internal static int BillowTCutFirst = ProductBillowTCutFirst;
        internal static float ClearFloorM = ProductClearFloorM;
        internal static int ReconCell = ProductReconCell;

        // The product values.
        internal static void Reset()
        {
            LightCutW = ProductLightCutW;
            LightCutAccum = ProductLightCutAccum;
            TMin = ProductTMin;
            BillowLodCut = ProductBillowLodCut;
            BillowTCut = ProductBillowTCut;
            BillowTCutFirst = ProductBillowTCutFirst;
            ClearFloorM = ProductClearFloorM;
            ReconCell = ProductReconCell;
        }

        // FS17's state: every lever off.
        internal static void Fs17()
        {
            LightCutW = 0f;
            LightCutAccum = false;
            TMin = Fs17TMin;
            BillowLodCut = 0f;
            BillowTCut = 0f;
            BillowTCutFirst = 1;
            ClearFloorM = Fs17ClearFloorM;
            ReconCell = 3;
        }

        // The light reuse rule (twin of CloudFieldLight.cginc FieldLightPrepare's weight test): true = reuse the ray's last J. wAcc: the summed
        // weight of the samples the last J served (LightCutAccum).
        internal static bool ReuseByWeight(bool haveJ, float w, float wAcc)
        {
            if (!(LightCutW > 0f) || !haveJ) return false;
            return LightCutAccum ? wAcc + w < LightCutW : w < LightCutW;
        }
    }
}
