using System;

namespace ReDefinition.Atmospheres.WeatherState
{
    // THE WIND PROFILE W(z) (P2-v4 4.2 R18 "Wind at four heights with one profile function W(z) (log layer, Ekman turning, thermal-wind
    // linear; twins)"; P2-v4 6 I1 "wind u, v at four heights (8 x Half), heights in the header"; S0-PLAN P17). Engine-free. HLSL twin:
    // I1Shared.cginc WindAt (the float function below has the shader's operations in the shader's order).
    // The plan names the three parts, not their formulas nor the four heights; the choices here are P17's (named in P17-REPORT):
    // - the four levels' heights are heights ABOVE THE TEXEL'S EFFECTIVE GROUND h_eff, reference-equivalent 10 m (the surface wind's standard
    //   height), 1 000 m (boundary-layer top), 3 000 m and 9 000 m (mid troposphere and jet), body metres = reference / s_v (H-geo) ->
    //   I1Layout.WindHeightsRefM;
    // - LOG LAYER below level 0: u(z) = u_0 ln(z / z0) / ln(z_0 / z0) for z > z0, 0 at and below z0 (z0 the roughness length, / s_v as every
    //   height, so the profile's shape in reference units is the reference's);
    // - EKMAN TURNING between levels 0 and 1: the wind VECTOR interpolated linearly in ln z, so the speed keeps the log shape and the direction
    //   turns from the surface wind's to the boundary-layer top's (both given by the generator);
    // - THERMAL WIND above level 1: the vector linear in z between the levels (constant shear per segment); above level 3 the level-3 wind
    //   (no extrapolation).
    // Roughness (own values, typical lengths, not read at a source here): sea 2e-4 m, land 0.1 m (reference metres).
    internal static class WindProfile
    {
        internal const int Levels = 4;
        internal const double SeaRoughnessRefM = 2e-4, LandRoughnessRefM = 0.1;

        // ---------------------------------------------------------------- double reference

        // z: height above the texel's h_eff (m, body); zl: the four level heights (m, body, increasing); u, v: the four winds (m/s, east /
        // north); z0: roughness length (m, body, > 0, below zl[0]).
        internal static void AtRef(double z, double[] zl, double[] u, double[] v, double z0, out double ue, out double vn)
        {
            if (!(z > z0))
            {
                ue = vn = 0.0;
                return;
            }
            if (z < zl[0])
            {
                double f = Math.Log(z / z0) / Math.Log(zl[0] / z0);
                ue = u[0] * f;
                vn = v[0] * f;
                return;
            }
            if (z < zl[1])
            {
                double t = Math.Log(z / zl[0]) / Math.Log(zl[1] / zl[0]);
                ue = u[0] + (u[1] - u[0]) * t;
                vn = v[0] + (v[1] - v[0]) * t;
                return;
            }
            for (int k = 1; k < Levels - 1; k++)
            {
                if (z < zl[k + 1])
                {
                    double t = (z - zl[k]) / (zl[k + 1] - zl[k]);
                    ue = u[k] + (u[k + 1] - u[k]) * t;
                    vn = v[k] + (v[k + 1] - v[k]) * t;
                    return;
                }
            }
            ue = u[Levels - 1];
            vn = v[Levels - 1];
        }

        // ---------------------------------------------------------------- float twin (HLSL I1Shared.cginc WindAt)

        internal static void At(float z, float[] zl, float[] u, float[] v, float z0, out float ue, out float vn)
        {
            ue = 0f;
            vn = 0f;
            if (!(z > z0)) return;
            if (z < zl[0])
            {
                float f = (float)Math.Log(z / z0) / (float)Math.Log(zl[0] / z0);
                ue = u[0] * f;
                vn = v[0] * f;
                return;
            }
            if (z < zl[1])
            {
                float t = (float)Math.Log(z / zl[0]) / (float)Math.Log(zl[1] / zl[0]);
                ue = u[0] + (u[1] - u[0]) * t;
                vn = v[0] + (v[1] - v[0]) * t;
                return;
            }
            for (int k = 1; k < Levels - 1; k++)
            {
                if (z < zl[k + 1])
                {
                    float t = (z - zl[k]) / (zl[k + 1] - zl[k]);
                    ue = u[k] + (u[k + 1] - u[k]) * t;
                    vn = v[k] + (v[k + 1] - v[k]) * t;
                    return;
                }
            }
            ue = u[Levels - 1];
            vn = v[Levels - 1];
        }
    }
}
