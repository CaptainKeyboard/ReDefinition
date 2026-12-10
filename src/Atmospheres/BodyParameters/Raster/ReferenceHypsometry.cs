using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE DYNAMICS REFERENCE'S LAND HYPSOMETRY Q_dynref(q) for P1's h_eff (P1-v3 2.4: "for land q = Q_body^-1-CDF(h) from the raster,
    // h_eff = Q_dynref(q) / s_v"; RECHECK N5 "ETOPO 2022 for Earth"). Engine-free.
    // EARTH: NOAA NCEI ETOPO 2022 v1, 60 arc-second, Ice Surface (ERDDAP ETOPO_2022_v1_60s), every 5th cell in latitude and longitude
    // (5 arc-min point sample, 2160 x 4320), land = z > 0 m (EGM2008 geoid), INCLUDING the Antarctic and Greenland ice surfaces, cos(latitude)
    // area weights; Q(q) = the first height whose cumulative weight fraction reaches q. Computed for S0 P11 by
    // .local/work/s0/scripts/p11_hypso.py (output p11_hypso-output.txt) with the sample and rule of .local/work/p1/WP3A-SOURCES.md section 1,
    // whose Q50 / Q90 / Q99 / Q99.9 (418 / 2119 / 4638 / 5455 m) it reproduces exactly. Q(1) is the sample's maximum (7 526 m; the 5' sample
    // misses the summits). POPULATION: "all land incl. ice" is a builder's choice for S0 (the planners left ice in / out open, WP3A-SOURCES 7;
    // G-SV 3.1: the choice moves s_v* by < 1 % and leaves W unchanged); it is versioned (TableVersion) and enters the raster's content hash.
    // MARS (Duna): open (WP3A-CHECK F1: which Duna/Mars population pair is right); no table, h_eff is not derived for a Mars-reference body.
    internal static class ReferenceHypsometry
    {
        // Bumped when a table or the population changes.
        internal const int TableVersion = 1;
        internal const string EarthPopulation = "ETOPO 2022 v1 60s Ice Surface, 5' sample, land z > 0 incl. ice sheets, cos(lat) weights";

        // q of the knots: 0, 0.01, ..., 0.99, 0.995, 0.999, 1.
        private static readonly double[] EarthQ = Knots();

        // Q(q) in m above the geoid at the knots (p11_hypso-output.txt).
        private static readonly double[] EarthM =
        {
            0, 4, 8, 15, 22, 29, 36, 43, 49, 55, 62, 69, 76, 83, 90, 97, 104, 111, 118, 125, 133, 140, 147, 154, 162, 170, 178, 187, 195, 204,
            214, 223, 233, 242, 252, 262, 272, 281, 290, 300, 310, 320, 330, 340, 350, 361, 373, 384, 395, 406, 418, 430, 443, 456, 470, 485,
            500, 517, 534, 553, 572, 592, 614, 637, 661, 687, 715, 745, 776, 809, 845, 881, 918, 954, 991, 1030, 1068, 1105, 1143, 1185, 1230,
            1281, 1337, 1398, 1467, 1545, 1635, 1735, 1851, 1979, 2119, 2275, 2443, 2616, 2805, 3012, 3222, 3508, 3845, 4638, 4992, 5455, 7526,
        };

        private static double[] Knots()
        {
            var q = new double[103];
            for (int i = 0; i < 100; i++) q[i] = i / 100.0;
            q[100] = 0.995;
            q[101] = 0.999;
            q[102] = 1.0;
            return q;
        }

        // Whether a table exists for the reference (Earth only, see above).
        internal static bool Has(DynamicsReference reference)
        {
            return reference == DynamicsReference.Earth;
        }

        // Q_dynref(q) in m, linear between the knots; q clamped to [0, 1].
        internal static double Quantile(DynamicsReference reference, double q)
        {
            if (!Has(reference))
                throw new ArgumentException("no land hypsometry for the dynamics reference " + reference + " (Mars: WP3A-CHECK F1 open)", "reference");
            if (double.IsNaN(q))
                throw new ArgumentException("q is NaN", "q");
            if (q <= 0.0) return EarthM[0];
            if (q >= 1.0) return EarthM[EarthM.Length - 1];
            int hi = 1;
            while (EarthQ[hi] < q) hi++;
            int lo = hi - 1;
            double t = (q - EarthQ[lo]) / (EarthQ[hi] - EarthQ[lo]);
            return EarthM[lo] + t * (EarthM[hi] - EarthM[lo]);
        }
    }
}
