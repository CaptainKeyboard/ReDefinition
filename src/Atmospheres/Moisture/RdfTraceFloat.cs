using System;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE FLOAT PHYSICS OF THE RDF TRAJECTORY: RdfReference's start value, boundary-layer budget and entrainment in C# float, the twins of
    // RdfTraceCommon.cginc that the gridded production RDF (ReDefinitionAtmospheresRdfGrid.compute, float twin RdfGridTraceFloat) uses.
    // D-GF-38 (12-20): the analytic per-texel GPU trajectory and its float trace were removed; only these shared functions stay.
    internal static class RdfTraceFloat
    {
        // the saturation mixing ratio in the body's column (D-MOD-1 G2; RdfTraceCommon.cginc RdfQs), on the one mixed-phase reference
        internal static float Qs(BodyParameters.BodyWeather w, float lat, float zE) { return RdfReference.SaturationQF(w, lat, zE); }

        // the body column's pressure (hPa) at zE (HLSL RdfPressure)
        internal static float Pressure(BodyParameters.BodyWeather w, float lat, float zE) { return Fm.Exp(w.Column.LnPressureF(lat, zE)); }

        // THE START VALUE'S RH (RdfReference.ClimateRh in float; HLSL RdfClimateRh): wBody the level's skeleton w (body m/s)
        internal static float StartRh(BodyParameters.BodyWeather bw, float lat, float zE, float water, float wBody, float sv, float st)
        {
            return Fm.Clamp(ClimateTable.StartRhF(lat, Pressure(bw, lat, zE), water) + (float)RdfReference.RhClimW * Fm.Tanh(wBody * sv / st / (float)RdfReference.RhClimW0E),
                (float)RdfReference.RhClimMin, (float)RdfReference.RhClimMax);
        }

        // THE BOUNDARY LAYER'S TABLE TARGET q (RdfReference.SurfaceQ in float; HLSL RdfSurfaceQ)
        internal static float SurfaceQ(BodyParameters.BodyWeather bw, float lat, float hE, float water)
        {
            return ClimateTable.SurfaceRhF(lat, water) * Qs(bw, lat, Math.Max(hE, 0f));
        }

        // the level-0 parcel's height over a ground at hE: BlArrivalShare x z_i (RdfReference.ArrivalHeightE m = 0; HLSL RdfArrivalZ)
        internal static float ArrivalZ0(float hE, float zi)
        {
            return Math.Min(Math.Max(hE, 0f) + (float)RdfReference.BlArrivalShare * zi, (float)RdfReference.TropopauseE);
        }

        // THE BL BUDGET'S RATE AND TARGET (RdfReference.BlSource in float; HLSL RdfBlSource)
        internal static void BlSource(BodyParameters.BodyWeather bw, float lat, float hE, float water, float zi, float uE, out float k, out float qStar)
        {
            float w = Fm.Clamp(water, 0f, 1f);
            float zTop = Math.Max(hE, 0f) + zi;
            float pTop = Pressure(bw, lat, zTop);
            float qFt = ClimateTable.StartRhF(lat, pTop, w) * Qs(bw, lat, zTop);
            float ce = (float)RdfReference.BulkCe * uE;
            float qs0 = Qs(bw, lat, 0f);
            float zUp = zTop + (float)RdfReference.StratDzE;
            float e = Entrainment(bw, ce, qs0, ClimateTable.SurfaceRhF(lat, 1f), zi, bw.Column.TemperatureKF(lat, zTop), pTop,
                bw.Column.TemperatureKF(lat, zUp), Pressure(bw, lat, zUp));
            float kO = (ce + e) / zi;
            float fO = (ce * (float)RdfReference.SeaQsFactor * qs0 + e * qFt) / zi;
            float kL = 1f / (float)RdfReference.EvapTauE;
            float fL = kL * SurfaceQ(bw, lat, hE, 0f);
            k = w * kO + (1f - w) * kL;
            qStar = k > 0f ? (w * fO + (1f - w) * fL) / k : 0f;
        }

        // THE FLUX-SCALED ENTRAINMENT VELOCITY (RdfReference.Entrainment in float; HLSL RdfEntrainment)
        internal static float Entrainment(BodyParameters.BodyWeather bw, float ce, float qs0, float rhOcean, float zi, float t1, float p1, float t2,
            float p2)
        {
            float g = (float)bw.Composition.G;
            float n2 = g / (float)RdfReference.StratDzE * (t2 / t1 * Fm.Pow(p1 / p2, (float)bw.Composition.Kappa) - 1f);
            n2 = Math.Max(n2, (float)RdfReference.N2MinE);
            float dq = Math.Max(((float)RdfReference.SeaQsFactor - rhOcean) * qs0, 0f);
            float b0 = g * (1f / (float)bw.Condensable.Epsilon - 1f) * ce * dq;
            return (1f + 2f * (float)RdfReference.EntrainmentA) * b0 / (n2 * zi);
        }
    }
}
