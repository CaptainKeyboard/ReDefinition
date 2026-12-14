using System;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE CLIMATOLOGICAL HUMIDITY TABLES OF THE COVER PACKAGE (S0 P21C; D-REAL-1 (1)): the RDF start value at the trajectory origin and the
    // boundary layer's surface relative humidity, as REFERENCE TABLES keyed by the reference quantities (|latitude| band, pressure of the
    // reference column, surface type). A body reads them through SkeletonBody.Climate (body-parameter access; D-MOD-1 will key them per body,
    // no body name appears here). Every value [SRC]:
    //   NCEP/NCAR Reanalysis 1 long-term monthly means 1991-2020 (Kalnay et al. 1996, BAMS 77; NOAA PSL files
    //   ncep.reanalysis.derived/pressure/rhum.mon.ltm.1991-2020.nc, variable rhum, levels 1000-300 hPa; surface/rhum.sig995.mon.ltm.1991-2020.nc;
    //   mask ncep.reanalysis/surface/land.nc, land > 0.5), computed for P21C (script scratch rhclim.py, P21C-REPORT): MAM+SON mean (the
    //   equinox form of P2 R17), cos-latitude area weights, 10-degree |lat| bands, hemispheres symmetrised (mean of N and S), ocean and land
    //   separately. Pressure levels raw (below-ground points are the reanalysis' own extrapolation). Limitation named by the source: NCEP-1
    //   humidity is a class-B variable, "the model also has a very strong influence on the analysis value" (Kalnay et al. 1996).
    //   Cross-checks: ocean surface RH "mean of 0.8 and a standard deviation of 0.07" (Wood and Bretherton 2006, J. Climate 19, p. 6428);
    //   "75%-80% over most oceans ... 70%-80% over most land areas except for deserts and high terrain, where RH is 30%-60%" (Dai 2006,
    //   J. Climate 19, abstract p. 3589); subtropical 500 hPa zonal-mean RH 26 % (Galewsky et al. 2005 p. 3362, P14 T1-20): the table gives
    //   29.1 % at 20-30 deg (all surfaces).
    // HLSL twin: RdfTraceCommon.cginc RdfStartRh / RdfSurfaceRh (static const tables; P21C's define test compares every entry).
    internal sealed class ClimateTable
    {
        internal const int Bands = 9, Levels = 8;
        // the pressure levels (hPa) of the start-value table, surface first
        internal static readonly double[] LevelHpa = { 1000.0, 925.0, 850.0, 700.0, 600.0, 500.0, 400.0, 300.0 };

        // start-value RH (%) [level, band] over ocean and land (MAM+SON, NCEP-1 rhum)
        internal static readonly double[] StartOceanPct =
        {
            81.464, 81.125, 80.938, 81.641, 85.123, 87.181, 85.758, 77.926, 70.736,
            76.371, 74.987, 74.276, 76.397, 82.033, 86.291, 79.747, 67.223, 59.658,
            68.982, 59.848, 52.948, 54.645, 62.552, 72.793, 72.269, 65.846, 62.483,
            50.147, 38.911, 33.407, 41.787, 54.674, 64.177, 64.053, 60.204, 56.025,
            42.634, 33.012, 30.371, 39.968, 52.345, 59.893, 59.064, 54.658, 48.836,
            38.704, 29.699, 30.394, 41.084, 51.740, 56.041, 53.587, 49.361, 42.142,
            31.765, 28.492, 33.300, 42.058, 47.919, 46.931, 41.383, 34.515, 26.078,
            44.975, 42.310, 46.030, 49.604, 46.664, 36.427, 26.393, 17.923, 11.104,
        };

        internal static readonly double[] StartLandPct =
        {
            83.297, 57.838, 48.539, 57.327, 73.032, 85.034, 76.154, 64.256, 55.950,
            74.741, 53.255, 45.435, 54.525, 69.984, 81.514, 71.336, 59.589, 51.294,
            69.523, 51.452, 44.028, 50.612, 63.011, 72.467, 64.730, 56.751, 46.394,
            63.417, 52.427, 41.562, 41.355, 51.043, 62.140, 54.788, 49.426, 39.932,
            54.439, 43.140, 35.474, 37.563, 48.511, 58.561, 51.911, 43.870, 36.637,
            47.151, 28.973, 26.214, 33.404, 45.686, 53.972, 48.520, 40.790, 33.841,
            38.575, 23.958, 23.492, 32.016, 43.260, 47.258, 40.787, 31.480, 25.098,
            46.552, 31.419, 30.125, 36.029, 40.200, 37.186, 25.173, 16.234, 9.956,
        };

        // near-surface RH (%) per band, sigma 0.995 (~40 m; NCEP-1 has no 2 m RH: its 2 m q is the lowest layer's), MAM+SON
        internal static readonly double[] SurfaceOceanPct = { 80.910, 80.294, 79.815, 80.847, 84.626, 87.074, 86.139, 79.961, 74.268 };
        internal static readonly double[] SurfaceLandPct = { 83.622, 57.888, 48.661, 57.616, 73.181, 85.252, 76.328, 64.570, 56.018 };

        // the reference tables (Earth); D-MOD-1 keys them per body
        internal static readonly ClimateTable Reference = new ClimateTable();

        // ---- lookups: linear in |lat| between band centres (5, 15, ..., 85 deg; clamped at the ends) and linear in pressure between levels
        // (clamped above 300 hPa and below 1000 hPa); water share 0..1 blends land and ocean linearly

        internal static void BandWeights(double latRad, out int b0, out int b1, out double t)
        {
            double x = Math.Abs(latRad) * 180.0 / Math.PI / 10.0 - 0.5;
            if (x <= 0.0)
            {
                b0 = b1 = 0;
                t = 0.0;
                return;
            }
            if (x >= Bands - 1)
            {
                b0 = b1 = Bands - 1;
                t = 0.0;
                return;
            }
            b0 = (int)Math.Floor(x);
            b1 = b0 + 1;
            t = x - b0;
        }

        internal static void LevelWeights(double pHpa, out int l0, out int l1, out double t)
        {
            if (pHpa >= LevelHpa[0])
            {
                l0 = l1 = 0;
                t = 0.0;
                return;
            }
            for (int l = 1; l < Levels; l++)
            {
                if (pHpa >= LevelHpa[l])
                {
                    l0 = l - 1;
                    l1 = l;
                    t = (LevelHpa[l0] - pHpa) / (LevelHpa[l0] - LevelHpa[l1]);
                    return;
                }
            }
            l0 = l1 = Levels - 1;
            t = 0.0;
        }

        private static double Blend(double[] ocean, double[] land, int i, double water)
        {
            double w = water < 0.0 ? 0.0 : (water > 1.0 ? 1.0 : water);
            return land[i] + (ocean[i] - land[i]) * w;
        }

        // the climatological RH (0..1) at the reference pressure pHpa over a surface of water share `water`
        internal double StartRh(double latRad, double pHpa, double water)
        {
            int b0, b1, l0, l1;
            double tb, tl;
            BandWeights(latRad, out b0, out b1, out tb);
            LevelWeights(pHpa, out l0, out l1, out tl);
            double v00 = Blend(StartOceanPct, StartLandPct, l0 * Bands + b0, water), v01 = Blend(StartOceanPct, StartLandPct, l0 * Bands + b1, water);
            double v10 = Blend(StartOceanPct, StartLandPct, l1 * Bands + b0, water), v11 = Blend(StartOceanPct, StartLandPct, l1 * Bands + b1, water);
            double a = v00 + (v01 - v00) * tb, c = v10 + (v11 - v10) * tb;
            return 0.01 * (a + (c - a) * tl);
        }

        // the near-surface RH (0..1)
        internal double SurfaceRh(double latRad, double water)
        {
            int b0, b1;
            double tb;
            BandWeights(latRad, out b0, out b1, out tb);
            double v0 = Blend(SurfaceOceanPct, SurfaceLandPct, b0, water), v1 = Blend(SurfaceOceanPct, SurfaceLandPct, b1, water);
            return 0.01 * (v0 + (v1 - v0) * tb);
        }

        // ---- float twins (the HLSL's operations: float tables, the same weights in float)

        internal static float StartRhF(float latRad, float pHpa, float water)
        {
            int b0, b1, l0, l1;
            float tb, tl;
            BandWeightsF(latRad, out b0, out b1, out tb);
            LevelWeightsF(pHpa, out l0, out l1, out tl);
            float w = Fm.Clamp(water, 0f, 1f);
            Func<int, float> v = i => (float)StartLandPct[i] + ((float)StartOceanPct[i] - (float)StartLandPct[i]) * w;
            float v00 = v(l0 * Bands + b0), v01 = v(l0 * Bands + b1), v10 = v(l1 * Bands + b0), v11 = v(l1 * Bands + b1);
            float a = v00 + (v01 - v00) * tb, c = v10 + (v11 - v10) * tb;
            return 0.01f * (a + (c - a) * tl);
        }

        internal static float SurfaceRhF(float latRad, float water)
        {
            int b0, b1;
            float tb;
            BandWeightsF(latRad, out b0, out b1, out tb);
            float w = Fm.Clamp(water, 0f, 1f);
            float v0 = (float)SurfaceLandPct[b0] + ((float)SurfaceOceanPct[b0] - (float)SurfaceLandPct[b0]) * w;
            float v1 = (float)SurfaceLandPct[b1] + ((float)SurfaceOceanPct[b1] - (float)SurfaceLandPct[b1]) * w;
            return 0.01f * (v0 + (v1 - v0) * tb);
        }

        internal static void BandWeightsF(float latRad, out int b0, out int b1, out float t)
        {
            float x = Math.Abs(latRad) * (180f / Fm.Pi) / 10f - 0.5f;
            if (x <= 0f)
            {
                b0 = b1 = 0;
                t = 0f;
                return;
            }
            if (x >= Bands - 1)
            {
                b0 = b1 = Bands - 1;
                t = 0f;
                return;
            }
            b0 = (int)Math.Floor(x);
            b1 = b0 + 1;
            t = x - b0;
        }

        internal static void LevelWeightsF(float pHpa, out int l0, out int l1, out float t)
        {
            if (pHpa >= (float)LevelHpa[0])
            {
                l0 = l1 = 0;
                t = 0f;
                return;
            }
            for (int l = 1; l < Levels; l++)
            {
                if (pHpa >= (float)LevelHpa[l])
                {
                    l0 = l - 1;
                    l1 = l;
                    t = ((float)LevelHpa[l0] - pHpa) / ((float)LevelHpa[l0] - (float)LevelHpa[l1]);
                    return;
                }
            }
            l0 = l1 = Levels - 1;
            t = 0f;
        }
    }
}
