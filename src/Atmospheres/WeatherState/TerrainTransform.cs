using System;

namespace ReDefinition.Atmospheres.WeatherState
{
    // THE SHARED TERRAIN TRANSFORM (P2-v4 4.T "Shared terrain transform (CPU and HLSL twin, F2's; F3 and every reader use it)"; C28; S0-PLAN
    // P17 "terrain transform on P11's cached raster"). Engine-free (the player links it). HLSL twin: I1Shared.cginc TtForward / TtInverse /
    // TtRock (the float functions below are written with the shader's operations in the shader's order).
    //   z_real = z_eff + (h_real - h_eff) b(z_eff - h_eff),   b(d) = max(0, 1 - d / H_b),   H_b = BL depth + 1 km Earth-eq / s_v.
    // z_eff: a height in the effective column (body metres above sea level; I1's bases and tops are in it); h_eff: P1's effective ground
    // (TerrainRaster.HEff); h_real: the real ground (TerrainRaster.Heights, the sea surface 0 on sea texels, see FieldVerticalMap). Low
    // clouds and fog (d < H_b) follow the real ground with the share b; from d = H_b on heights keep their value above sea level.
    // P2-v4: "inside rock F3 sets density 0: peaks stand through decks": TtRock = z_real below the real ground.
    // FOLD (named, P17-REPORT): with Delta = h_real - h_eff >= H_b the forward map decreases inside the band (slope 1 - Delta / H_b <= 0); every
    // point it folds lies inside rock (z_real <= h_real), so the inverse on air (z_real >= h_real) is unique: the identity above h_eff + H_b,
    // the band's linear piece below it (only reached when Delta < H_b).
    internal static class TerrainTransform
    {
        // P2-v4 4.T: H_b = BL depth + 1 km Earth-eq / s_v.
        internal const double BlendExtraRefM = 1000.0;

        // A blend depth below this is treated as this (m; a divisor guard, own value).
        internal const float MinBlendDepthM = 1f;

        internal static double BlendDepthM(double boundaryLayerDepthM, double sv)
        {
            return boundaryLayerDepthM + BlendExtraRefM / sv;
        }

        // ---------------------------------------------------------------- double reference

        internal static double ForwardRef(double zEff, double hEff, double hReal, double hb)
        {
            hb = Math.Max(hb, MinBlendDepthM);
            return zEff + (hReal - hEff) * Math.Max(0.0, 1.0 - (zEff - hEff) / hb);
        }

        // The effective height of a real height in air (z_real >= h_real); inside rock the value is the band's linear piece (no meaning).
        internal static double InverseRef(double zReal, double hEff, double hReal, double hb)
        {
            hb = Math.Max(hb, MinBlendDepthM);
            double zb = hEff + hb;
            if (zReal >= zb) return zReal;
            double s = 1.0 - (hReal - hEff) / hb;
            if (!(s > 0.0)) return zReal;   // only rock is left below z_b
            return hEff + (zReal - hReal) / s;
        }

        // ---------------------------------------------------------------- float twin (HLSL I1Shared.cginc)

        // delta = h_real - h_eff (the map stores it: TtForward(z, h, dlt, hb))
        internal static float Forward(float zEff, float hEff, float delta, float hb)
        {
            float h = Math.Max(hb, MinBlendDepthM);
            return zEff + delta * Math.Max(0f, 1f - (zEff - hEff) / h);
        }

        internal static float Inverse(float zReal, float hEff, float delta, float hb)
        {
            // a texel without unresolved relief (every sea texel): the identity, exact
            if (delta == 0f) return zReal;
            float h = Math.Max(hb, MinBlendDepthM);
            float zb = hEff + h;
            if (zReal >= zb) return zReal;
            float s = 1f - delta / h;
            if (!(s > 0f)) return zReal;
            return hEff + (zReal - (hEff + delta)) / s;
        }

        // Inside rock: below the real ground h_eff + delta.
        internal static bool Rock(float zReal, float hEff, float delta)
        {
            return zReal < hEff + delta;
        }

        // THE REAL INTERVAL OF AN EFFECTIVE SLAB OVER A CELL (the clear distance's bound; twin I1Shared.cginc TtSlabBound). The slab
        // [lo + delta_t, hi + delta_t] of the effective column, delta_t a per-texel shift in [d0, d1] (a type's base offset), over a cell whose
        // texels hold h_eff in [h0, h1] and Delta in [D0, D1], with one H_b: every real height of the slab anywhere in the cell lies in [rLo,
        // rHi]. z_real = z_e + Delta b, z_e in [lo + d0, hi + d1]; b is non-increasing in z_e and non-decreasing in h_eff, so b in [bLo, bHi];
        // Delta b takes its extremes at the corners. No monotonicity of the map is needed (the fold above is inside).
        internal static void SlabBound(float lo, float hi, float d0, float d1, float h0, float h1, float dl0, float dl1, float hb,
            out float rLo, out float rHi)
        {
            float h = Math.Max(hb, MinBlendDepthM);
            float eLo = lo + d0, eHi = hi + d1;
            float bHi = Math.Max(0f, 1f - (eLo - h1) / h);
            float bLo = Math.Max(0f, 1f - (eHi - h0) / h);
            float a = dl0 * bLo, b = dl0 * bHi, c = dl1 * bLo, d = dl1 * bHi;
            rLo = eLo + Math.Min(Math.Min(a, b), Math.Min(c, d));
            rHi = eHi + Math.Max(Math.Max(a, b), Math.Max(c, d));
        }
    }
}
