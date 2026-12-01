namespace AtmoSim.Core
{
    // THE COVER BUDGET (WOLKEN-KONZEPT item 1a, konzepte/1a.md with review2-1a and INTEGRATION A3): the ONE cover law of the generator, the map sky
    // and every twin. A level's cloud fraction follows from its relative humidity; the humidity of the free troposphere stays below the level's
    // critical humidity by construction, so a level clouds over only where ascent lifts it (rh = r + c A). The column cover is the union of the
    // levels' inside sets {G_k < Phi^-1(f_k)} for exchangeable Gaussian patterns of correlation rho: the same quantity the drawn layers make, so the
    // generator's cover and the drawn union are one number (R-I15). Pure functions of their arguments; the Phi table is built once, deterministic.
    public static class CoverBudget
    {
        public const int Low = 0, Mid = 1, High = 2;

        // The moisture index below which the ascent's humidity gain shrinks in proportion (PRUEFPROTOKOLL 525)
        public const double DryAirM = 0.5;

        // The law's numbers per level (TUNING starting values of 1a section 3; BodyParams may override them per body).
        public struct Coefficients
        {
            public double R0Low, R0Mid, R0High;       // free-tropospheric relative humidity at full moisture and no descent; below RHc
            public double ASatLow, ASatMid, ASatHigh; // the ascent that saturates a level from r0
            public double RhcLow, RhcMid, RhcHigh;    // the critical humidity: the level's fraction is 0 at or below it, 1 at saturation

            public static Coefficients Default
            {
                get
                {
                    return new Coefficients
                    {
                        R0Low = 0.70, R0Mid = 0.55, R0High = 0.45,
                        // (coarse calibration 11-30: the middle level saturates at 0.45 of ascent, was 0.6: the systems' middle decks close and rain as the climate tests ask)
                        ASatLow = 0.40, ASatMid = 0.45, ASatHigh = 0.80,
                        // (coarse calibration 11-30: 0.80 / 0.70 / 0.65 left the column at 0.17; still above r0, so no ascent still means no cloud)
                        RhcLow = 0.72, RhcMid = 0.60, RhcHigh = 0.50,
                    };
                }
            }

            public double R0(int level) { return level == Low ? R0Low : (level == Mid ? R0Mid : R0High); }
            public double ASat(int level) { return level == Low ? ASatLow : (level == Mid ? ASatMid : ASatHigh); }
            public double Rhc(int level) { return level == Low ? RhcLow : (level == Mid ? RhcMid : RhcHigh); }
        }

        // The relative humidity of a level: the free troposphere's r0 min(1, M) (1 - D), raised by the ascent as cooling (+ c A, c = (1 - r0) / ASat),
        // capped at saturation. moisture: the generator's MoistureIndex (it exceeds 1 in the moist belt, so it is capped); descent01 in 0..1.
        // liftMoisture: the water the lifted air holds (the generator's lift moisture, the land floor's carried sea water included); negative: the moisture itself
        public static double Humidity(in Coefficients k, int level, double moisture, double descent01, double ascent, double liftMoisture = -1.0)
        {
            double lm = liftMoisture < 0.0 ? moisture : liftMoisture;
            double r0 = k.R0(level);
            double r = r0 * DMath.Clamp(moisture, 0.0, 1.0) * (1.0 - DMath.Clamp(descent01, 0.0, 1.0));
            double c = (1.0 - r0) / k.ASat(level);
            // (12-01, PRUEFPROTOKOLL 525: the ascent's cooling raises the humidity only as far as the air holds water: full from a moisture index of DryAirM up, less
            // below it in proportion: additive alone, it made a half covered low deck out of desert air (M 0.15 under a descent of 0.79) wherever a template lifted,
            // and there the fraction answered the ascent fourfold, 0.08 in 10 s of UT where a dry slot's edge passed; min(1, M) itself took C_total to 0.31, land 0.14)
            return DMath.Min(1.0, r + c * DMath.Max(0.0, ascent) * DMath.Clamp(lm / DryAirM, 0.0, 1.0));
        }

        // The level's cloud fraction: 0 at or below the critical humidity, 1 at saturation, a smoothstep between (finite slope at saturation, so the
        // rims of a closed deck are not one texel wide).
        public static double Fraction(in Coefficients k, int level, double humidity)
        {
            return DMath.SmoothStep(k.Rhc(level), 1.0, humidity);
        }

        public static double LevelFraction(in Coefficients k, int level, double moisture, double descent01, double ascent, double liftMoisture = -1.0)
        {
            return Fraction(k, level, Humidity(k, level, moisture, descent01, ascent, liftMoisture));
        }

        // THE TEXEL'S MEAN FRACTION (the suite's slew test, 11-30): the budget answers the ascent steeply (a 0.2 band of humidity is 0.27 of ascent), so a smooth
        // ascent edge becomes a cloud edge narrower than a map texel, which the maps' point samples step across as it moves. The map holds the texel's mean instead:
        // the fraction averaged over the ascent's spread inside the texel (spread: the ascent's standard deviation there; a uniform distribution of that deviation,
        // five-point Gauss-Legendre). spread 0 gives LevelFraction.
        private static readonly double[] GlX = { -0.9061798459386640, -0.5384693101056831, 0.0, 0.5384693101056831, 0.9061798459386640 };
        private static readonly double[] GlW = { 0.2369268850561891, 0.4786286704993665, 0.5688888888888889, 0.4786286704993665, 0.2369268850561891 };

        // The level's humidity as the texel's mean over the same spread (B-1: the maps hold texel means; the humidity maps stepped by 0.11 in 10 s where a band's
        // edge passed, 11-30).
        public static double HumidityMean(in Coefficients k, int level, double moisture, double descent01, double ascent, double spread, double liftMoisture = -1.0)
        {
            if (!(spread > 1e-6)) return Humidity(k, level, moisture, descent01, ascent, liftMoisture);
            double h = 1.7320508075688772 * spread, sum = 0.0;
            for (int i = 0; i < 5; i++) sum += GlW[i] * Humidity(k, level, moisture, descent01, DMath.Max(0.0, ascent + h * GlX[i]), liftMoisture);
            return 0.5 * sum;
        }

        public static double LevelFractionMean(in Coefficients k, int level, double moisture, double descent01, double ascent, double spread, double liftMoisture = -1.0)
        {
            if (!(spread > 1e-6)) return LevelFraction(k, level, moisture, descent01, ascent, liftMoisture);
            double h = 1.7320508075688772 * spread, sum = 0.0;
            for (int i = 0; i < 5; i++) sum += GlW[i] * LevelFraction(k, level, moisture, descent01, DMath.Max(0.0, ascent + h * GlX[i]), liftMoisture);
            return 0.5 * sum;
        }

        // ---- the column: the union of the levels' inside sets ----

        // Standard normal CDF, Abramowitz and Stegun 26.2.17 (|error| < 7.5e-8), with the deterministic exponential.
        public static double PhiExact(double x)
        {
            double ax = DMath.Abs(x);
            if (ax > 12.0) return x > 0.0 ? 1.0 : 0.0;
            double t = 1.0 / (1.0 + 0.2316419 * ax);
            double poly = t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
            double q = 0.398942280401432678 * DMath.Exp(-0.5 * ax * ax) * poly;
            return x >= 0.0 ? 1.0 - q : q;
        }

        // Inverse standard normal CDF: Abramowitz and Stegun 26.2.23 (|error| < 4.5e-4; coefficients read at the source by review-2) refined by two
        // Newton steps on PhiExact, so the result is good to about 1e-7. p is clamped to [0.002, 0.998] (INTEGRATION A3, 1a).
        public static double Probit(double p)
        {
            p = DMath.Clamp(p, 0.002, 0.998);
            double q = p < 0.5 ? p : 1.0 - p;
            double t = DMath.Sqrt(-2.0 * DMath.Log(q));
            double x = t - (2.515517 + t * (0.802853 + t * 0.010328)) / (1.0 + t * (1.432788 + t * (0.189269 + t * 0.001308)));
            if (p < 0.5) x = -x;
            for (int i = 0; i < 2; i++)
            {
                double pdf = 0.398942280401432678 * DMath.Exp(-0.5 * x * x);
                x -= (PhiExact(x) - p) / pdf;
            }
            return x;
        }

        // Phi from a table (the union evaluates it a few million times a map round). Linear between 4096 nodes over [-8, 8]: |error| < 2e-6.
        private const int PhiNodes = 4096;
        private const double PhiLo = -8.0, PhiHi = 8.0;
        private static readonly double[] PhiTable = BuildPhiTable();

        private static double[] BuildPhiTable()
        {
            var t = new double[PhiNodes + 1];
            for (int i = 0; i <= PhiNodes; i++) t[i] = PhiExact(PhiLo + (PhiHi - PhiLo) * i / PhiNodes);
            return t;
        }

        public static double Phi(double x)
        {
            if (x <= PhiLo) return 0.0;
            if (x >= PhiHi) return 1.0;
            double u = (x - PhiLo) * (PhiNodes / (PhiHi - PhiLo));
            int i = (int)u;
            double w = u - i;
            return PhiTable[i] + (PhiTable[i + 1] - PhiTable[i]) * w;
        }

        // Probit from a table over [0.002, 0.998] (the clamped range), linear between 8192 nodes: |error| < 2e-4 in z at the clamp, far less inside;
        // the union multiplies it by phi, so its effect on the cover is below 1e-5. The union calls it once per live level and texel.
        private const int ProbitNodes = 8192;
        private const double ProbitLo = 0.002, ProbitHi = 0.998;
        private static readonly double[] ProbitTable = BuildProbitTable();

        private static double[] BuildProbitTable()
        {
            var t = new double[ProbitNodes + 1];
            for (int i = 0; i <= ProbitNodes; i++) t[i] = Probit(ProbitLo + (ProbitHi - ProbitLo) * i / ProbitNodes);
            return t;
        }

        public static double ProbitFast(double p)
        {
            if (p <= ProbitLo) return ProbitTable[0];
            if (p >= ProbitHi) return ProbitTable[ProbitNodes];
            double u = (p - ProbitLo) * (ProbitNodes / (ProbitHi - ProbitLo));
            int i = (int)u;
            double w = u - i;
            return ProbitTable[i] + (ProbitTable[i + 1] - ProbitTable[i]) * w;
        }

        // The common factor's nodes: x_i = Phi^-1((i + 0.5) / N), equal weights 1/N (the midpoint rule in probability space; deterministic).
        public const int UnionNodes = 24;
        private static readonly double[] CommonNodes = BuildCommonNodes();

        private static double[] BuildCommonNodes()
        {
            var x = new double[UnionNodes];
            for (int i = 0; i < UnionNodes; i++) x[i] = ProbitUnclamped((i + 0.5) / UnionNodes);
            return x;
        }

        // Probit without the [0.002, 0.998] clamp, for the quadrature nodes only.
        private static double ProbitUnclamped(double p)
        {
            double q = p < 0.5 ? p : 1.0 - p;
            double t = DMath.Sqrt(-2.0 * DMath.Log(q));
            double x = t - (2.515517 + t * (0.802853 + t * 0.010328)) / (1.0 + t * (1.432788 + t * (0.189269 + t * 0.001308)));
            if (p < 0.5) x = -x;
            for (int i = 0; i < 3; i++)
            {
                double pdf = 0.398942280401432678 * DMath.Exp(-0.5 * x * x);
                x -= (PhiExact(x) - p) / pdf;
            }
            return x;
        }

        // The union cover of n levels with fractions f[0..n-1] whose inside sets are {G_k < Phi^-1(f_k)}, the G_k exchangeable standard normals of
        // pairwise correlation rho (0 <= rho < 1): C = 1 - E_x[ prod_k (1 - Phi((t_k - sqrt(rho) x) / sqrt(1 - rho))) ]. A level at 0 adds nothing,
        // a level at 1 closes the column. rho = 0 is the random overlap 1 - prod(1 - f); rho -> 1 the maximum overlap max(f).
        public static double Union(double[] f, int n, double rho)
        {
            double maxF = 0.0, open = 1.0;
            int live = 0;
            for (int k = 0; k < n; k++)
            {
                double fk = f[k];
                if (fk >= 1.0) return 1.0;
                if (fk <= 0.0) continue;
                live++;
                if (fk > maxF) maxF = fk;
                open *= 1.0 - fk;
            }
            if (live == 0) return 0.0;
            if (live == 1) return maxF;
            rho = DMath.Clamp(rho, 0.0, 0.999);
            if (rho <= 0.0) return 1.0 - open;
            double a = DMath.Sqrt(rho), b = 1.0 / DMath.Sqrt(1.0 - rho);
            // the thresholds once per call (at most 8 levels; more are folded by the random rule, which the column never needs)
            double t0 = 0, t1 = 0, t2 = 0, t3 = 0, t4 = 0, t5 = 0, t6 = 0, t7 = 0;
            int m = 0;
            for (int k = 0; k < n && m < 8; k++)
            {
                double fk = f[k];
                if (fk <= 0.0) continue;
                double t = ProbitFast(fk);
                switch (m++) { case 0: t0 = t; break; case 1: t1 = t; break; case 2: t2 = t; break; case 3: t3 = t; break;
                               case 4: t4 = t; break; case 5: t5 = t; break; case 6: t6 = t; break; default: t7 = t; break; }
            }
            double sum = 0.0;
            for (int i = 0; i < UnionNodes; i++)
            {
                double ax = a * CommonNodes[i];
                double prod = 1.0 - Phi((t0 - ax) * b);
                prod *= 1.0 - Phi((t1 - ax) * b);
                if (m > 2) prod *= 1.0 - Phi((t2 - ax) * b);
                if (m > 3) prod *= 1.0 - Phi((t3 - ax) * b);
                if (m > 4) prod *= 1.0 - Phi((t4 - ax) * b);
                if (m > 5) prod *= 1.0 - Phi((t5 - ax) * b);
                if (m > 6) prod *= 1.0 - Phi((t6 - ax) * b);
                if (m > 7) prod *= 1.0 - Phi((t7 - ax) * b);
                sum += prod;
            }
            double c = 1.0 - sum / UnionNodes;
            // the union is never below the largest level nor above the random overlap
            return DMath.Clamp(c, maxF, 1.0 - open);
        }
    }
}
