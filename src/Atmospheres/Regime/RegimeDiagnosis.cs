using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using R = ReDefinition.Atmospheres.Regime.RegimeReference;

namespace ReDefinition.Atmospheres.Regime
{
    // WHAT THE DIAGNOSIS OF ONE TEXEL READS (all at the keyframe UT): the place, the surface (P11 raster), the RDF arrival humidity per level
    // (P19), the skeleton's fields (P18), the body's scale factors and the pattern velocity. Deformation / DeformationAxis: the caller's (0
    // without). (P21C: the texel's RH spread input is gone; the closure is the measured box-scale relation of Wood and Field 2000.)
    internal struct RegimeInput
    {
        internal double LatRad, LonRad, Water, HEffBodyM;
        internal double RhLow, RhMid, RhHigh;
        internal SkeletonSample Skeleton;
        // s_v, s_t; w = w_E WFactor and U = U_E SpeedFactor (SkeletonBody)
        internal double Sv, St, WFactor, SpeedFactor;
        internal double UpEast, UpNorth;
        internal double Deformation, DeformationAxis;
        // the overlap rule's decorrelation length (body m; CoverUnion.DecorrelationLengthM)
        internal double LvBodyM;
        // the I11 forces' decoupled share (I11Force.Apply): D = D (1 - weight) + value (0, 0 without a force)
        internal double ForcedDecoupled, ForcedDecoupledWeight;
        // the I11 forces' deep-convective state (I11Force.ForcedDeep): deep = deep_n (1 - weight) + value
        internal double ForcedDeep, ForcedDeepWeight;
        internal I11Force.Blend ForceBlend;
        // the body's climatological tables (SkeletonBody.Climate; null: the reference tables)
        internal ClimateTable Climate;
        // the body's I6 generator record (D-MOD-1: column G2, condensable and air G3; SkeletonBody.RequiredWeather)
        internal BodyWeather Weather;
        // the steered deep cells at the texel (CellSteering.Gather of the keyframe's alive list; zeros without cells)
        internal CellSteer Cells;
        // the east-basin sea-surface temperature anomaly (K, SkeletonBody.DsstAt; 0 without): enters the column's anomaly term only
        internal double Dsst;
    }

    // THE RAIN BREAKDOWN of one texel (the raining area's inputs, P20a R2 F3): the in-cloud rate per genus (Cb: the ORGANISED share's, the
    // only Cb share that rains besides the steered cells), the raining Cb share (organised) and the steered cells' raining area at
    // CellSteering.RainThresholdMmH.
    internal sealed class RainParts
    {
        internal readonly double[] InCloudRate = new double[I1Layout.Genera];
        internal double CbShare, CellArea;
    }

    // THE REGIME DIAGNOSIS (S0-PLAN P20 Out "10 genera amount / base / top / tau_E, precipitation with rain / snow fraction, fog"; P2-v4 4.0
    // point 3 "genus amounts, base, top and optical depth per genus, precipitation, fog, regime scalars, total projected cover by the shared
    // overlap rule"). DOUBLE REFERENCE, engine-free and pure: one texel's I1 record from RegimeInput, no state (a few small scratch arrays
    // per call: the reference is not the per-frame path; the GPU pass is). The HLSL twin (the GPU keyframe's diagnosis pass) is P20b's. Constants: RegimeReference (origin per line).
    // D-FIELD-1: the output is the weather state (amounts, heights, tau, rates); nothing here places or draws a cloud.
    //
    // CHAIN per texel:
    //  1. the column: the body's reference column (GeneratorColumn, A3 anchored at the game's surface temperature, D-MOD-1 G2) plus the skeleton's thermal anomaly near the surface and a
    //     warm-front nose aloft; pressure barometric. From it: T surface, the wet-bulb freezing level, EIS (Wood and Bretherton 2006 Eq. 4) with
    //     the free troposphere at 700 hPa under the weak temperature gradient, CAPE-equivalent (moist static energy, one layer).
    //  2. level fractions f_low / f_mid / f_high = Wood and Field 2000's box closure of q_t / q_s (mixed-phase q_s) (P21C); the low level's
    //     ratio at the BL top from the RDF's well-mixed q lifted along the mixed-layer profile, diluted toward the free troposphere by the
    //     decoupling degree of Wood and Bretherton 2004; the decoupled share D from the bulk latent heat flux (Bretherton and Wyant 1997).
    //  3. genera: high -> Cs (sheet share by w_high) / Cc / Ci (+ anvil cirrus from Cb); mid -> Ns (deep saturated ascent) / As (sheet) / Ac;
    //     low -> Cb (free convection by CAPE and mid moisture; organised by the skeleton's MCS / squall / TC ascent); the low closure's rest
    //     -> Cu (decoupled share D) / St / Sc (coupled share, St by EIS).
    //  4. heights (EWH11 bases for the low genera), tau_E (HRW01 means), total cover by the shared overlap rule (OverlapRule).
    //  5. precipitation (P22 round 2, D-P22-R2-1/-2): Ns (its whole share rains; R21's condensation with the ascent closed on Earth) +
    //     organised Cb (Schumacher and Houze 2003's convective rate) + the steered deep cells (cores and stratiform rings; free Cb does not
    //     rain) + Cu (Snodgrass et al. 2009's share of the evaporation, over water) + Sc / St drizzle; type by Bourgouin's area method on
    //     the column; convective fraction.
    //  6. fog (advection, frontal, radiation), regime scalars.
    internal static class RegimeDiagnosis
    {
        internal const int Ci = 0, Cc = 1, Cs = 2, Ac = 3, As = 4, Ns = 5, Sc = 6, St = 7, Cu = 8, Cb = 9;

        // ---------------------------------------------------------------- column

        // w: the body's I6 generator record (D-MOD-1): its column (G2), its condensable and air (G3)

        // the column's temperature (K) at reference height zE (m above sea level)
        internal static double ColumnT(BodyWeather w, double latRad, double zE, double tAnomK, double warmFront)
        {
            double t = w.Column.TemperatureK(latRad, zE);
            double fade = 1.0 - Smooth(0.0, R.AnomTopE, zE);
            double nose = R.WarmNoseK * warmFront;
            double u = (zE - R.WarmNoseZE) / R.WarmNoseWE;
            return t + tAnomK * fade + nose * Math.Exp(-u * u) - 0.5 * nose * (1.0 - Smooth(0.0, R.WarmNoseZE, zE));
        }

        internal static double PressureHpa(BodyWeather w, double latRad, double zE) { return w.Column.PressureHpa(latRad, zE); }

        // THE COLUMN RELATIVE HUMIDITY r = W / W* (Bretherton et al. 2004, p. 1519: the water vapour path over its saturation value) from the
        // three level RHs at their heights z0 < z1 < z2 (reference m above sea level) over the ground hE: layer k reaches from the surface,
        // the midpoints between the levels and the tropopause; W*_k = q_s,ref(T(z_k), p(z_k)) (p_lower - p_upper) [CLAUDE: three layers at
        // the level heights; g cancels]. Twin: I1Regime.cginc RegColumnRh.
        internal static double ColumnRh(BodyWeather w, double latRad, double tAnomK, double warmFront, double hE, double z0, double z1, double z2,
            double rh0, double rh1, double rh2)
        {
            double top = RdfReference.TropopauseE;
            double b1 = Math.Min(0.5 * (z0 + z1), top), b2 = Math.Min(0.5 * (z1 + z2), top);
            double p0 = PressureHpa(w, latRad, hE), p1 = PressureHpa(w, latRad, b1), p2 = PressureHpa(w, latRad, b2), p3 = PressureHpa(w, latRad, top);
            double s0 = QsRef(w, ColumnT(w, latRad, z0, tAnomK, warmFront), PressureHpa(w, latRad, z0)) * Math.Max(0.0, p0 - p1);
            double s1 = QsRef(w, ColumnT(w, latRad, z1, tAnomK, warmFront), PressureHpa(w, latRad, z1)) * Math.Max(0.0, p1 - p2);
            double s2 = QsRef(w, ColumnT(w, latRad, z2, tAnomK, warmFront), PressureHpa(w, latRad, z2)) * Math.Max(0.0, p2 - p3);
            double sum = s0 + s1 + s2;
            return sum > 0.0 ? (Clamp01(rh0) * s0 + Clamp01(rh1) * s1 + Clamp01(rh2) * s2) / sum : 0.0;
        }

        // the deep-convection moisture factor M(r) = min(1, P_d(r) / P_full) (RegimeReference.DeepRhSlope / DeepRhOnset / DeepRainFullMmDay;
        // Bretherton et al. 2004 eq. 1 p. 1519 and p. 1521)
        internal static double DeepMoisture(double r)
        {
            return Math.Min(1.0, Math.Exp(R.DeepRhSlope * (r - R.DeepRhOnset)) / R.DeepRainFullMmDay);
        }

        // saturation mixing ratio (kg/kg) at T (K) and p (hPa): the body's condensable (water: Bolton 1980 eq. 10, RdfReference's form)
        internal static double Qs(BodyWeather w, double tK, double pHpa)
        {
            Condensable k = w.Condensable;
            double tc = tK - k.T0K;
            double es = k.MagnusAHpa * Math.Exp(k.MagnusB * tc / (tc + k.MagnusCK));
            return k.Epsilon * es / Math.Max(pHpa - (1.0 - k.Epsilon) * es, 1e-3);
        }

        // the height (m above sea level) of a pressure level in the body's column (GeneratorColumn: ln p linear per height row)
        internal static double HeightOfPressure(BodyWeather w, double latRad, double pHpa)
        {
            return w.Column.HeightOfPressure(latRad, pHpa);
        }

        // THE MOIST-ADIABATIC POTENTIAL-TEMPERATURE GRADIENT (K/m) of Wood and Bretherton 2006 Eq. 5 (p. 6428), the Gamma_m of their EIS:
        // g / cp [1 - (1 + L q_s / (R_a T)) / (1 + L^2 q_s / (cp R_v T^2))]. NOT the temperature lapse rate (P20a R2, P20A-CHECK D1: the
        // round-1 code passed the moist-adiabatic temperature lapse rate, roughly g / cp minus this, and gave mid- and high-latitude EIS of
        // the wrong sign).
        internal static double MoistThetaGradient(BodyWeather w, double tK, double pHpa)
        {
            CompositionTable a = w.Composition;
            Condensable k = a.Condensable;
            double lv = k.LatentHeatJKg;
            double q = Qs(w, tK, pHpa);
            return a.G / a.Cp * (1.0 - (1.0 + lv * q / (a.Rd * tK)) / (1.0 + lv * lv * q / (a.Cp * k.GasConstantJKgK * tK * tK)));
        }

        // dewpoint (K) from T and RH (the condensable's Magnus form inverted)
        internal static double Dewpoint(BodyWeather w, double tK, double rh)
        {
            Condensable k = w.Condensable;
            double tc = tK - k.T0K;
            double es = k.MagnusAHpa * Math.Exp(k.MagnusB * tc / (tc + k.MagnusCK));
            double e = Math.Max(rh, 1e-3) * es;
            double l = Math.Log(e / k.MagnusAHpa);
            return k.MagnusCK * l / (k.MagnusB - l) + k.T0K;
        }

        // EIS (K), Wood and Bretherton 2006 Eq. 4: LTS - Gamma_m^850 (z700 - LCL), LTS = theta700 - theta0; T700 of the free troposphere
        // under the weak temperature gradient (RegimeReference.Wtg*)
        internal static double Eis(BodyWeather w, double latRad, double z0E, double t0K, double rhLow, double tAnomK, double warmFront)
        {
            GeneratorColumn c = w.Column;
            double kappa = w.Composition.Kappa;
            double z700 = HeightOfPressure(w, latRad, 700.0);
            double tLocal = ColumnT(w, latRad, z700, tAnomK, warmFront);
            double tEq = c.TemperatureK(0.0, z700);
            double alat = Math.Abs(latRad) * 180.0 / Math.PI;
            double wtg = 1.0 - Smooth(R.WtgLoDeg, R.WtgHiDeg, alat);
            double t700 = tLocal + (tEq - c.TemperatureK(latRad, z700)) * wtg;
            double p0 = PressureHpa(w, latRad, z0E);
            double th0 = t0K * Math.Pow(1000.0 / p0, kappa), th700 = t700 * Math.Pow(1000.0 / 700.0, kappa);
            double lcl = z0E + R.LclPerK * Math.Max(0.0, t0K - Dewpoint(w, t0K, rhLow));
            double g850 = MoistThetaGradient(w, 0.5 * (t0K + t700), 850.0);
            return th0 > 0.0 ? th700 - th0 - g850 * Math.Max(0.0, z700 - lcl) : 0.0;
        }

        // the surface parcel's buoyancy index (K, moist static energy excess over the saturated environment at the mid level, divided by cp
        // and the moist factor) and the CAPE-equivalent (J/kg, >= 0)
        internal static void Convective(BodyWeather w, double latRad, double z0E, double t0K, double rhLow, double tAnomK, double warmFront,
            out double indexK, out double cape)
        {
            DeepInput di;
            Convective(w, latRad, z0E, t0K, rhLow, tAnomK, warmFront, out indexK, out cape, out di);
        }

        // ... and the trigger's input (P21D): the moist-static-energy excess and the factors that turn an excess into the CAPE-equivalent
        internal static void Convective(BodyWeather w, double latRad, double z0E, double t0K, double rhLow, double tAnomK, double warmFront,
            out double indexK, out double cape, out DeepInput di)
        {
            CompositionTable a = w.Composition;
            double lv = a.Condensable.LatentHeatJKg;
            // The comparison spans the same depth as the CAPE integral, including over high terrain.
            double zm = z0E + R.CapeDepthE;
            double p0 = PressureHpa(w, latRad, z0E), pm = PressureHpa(w, latRad, zm);
            double tm = ColumnT(w, latRad, zm, tAnomK, warmFront);
            double hb = a.Cp * t0K + a.G * z0E + lv * Clamp01(rhLow) * Qs(w, t0K, p0);
            double qm = Qs(w, tm, pm);
            double hm = a.Cp * tm + a.G * zm + lv * qm;
            double moist = 1.0 + lv * lv * qm * a.Condensable.Epsilon / (a.Cp * a.Rd * tm * tm);
            di = new DeepInput { ExcessJ = hb - hm, CpMoist = a.Cp * moist, TmK = tm, G = a.G };
            indexK = (hb - hm) / (a.Cp * moist);
            cape = di.Cape(hb - hm);
        }

        // THE TRIGGER'S INPUT: the surface parcel's moist-static-energy excess over the saturated mid level (J/kg) and the factors of the
        // CAPE-equivalent (Convective: cape = g (excess / (c_p m)) / T_m x CapeDepthE for a positive excess)
        internal struct DeepInput
        {
            internal double ExcessJ, CpMoist, TmK, G;

            // the CAPE-equivalent (J/kg) of an excess, Convective's operations in Convective's order
            internal double Cape(double excessJ)
            {
                double indexK = excessJ / CpMoist;
                return indexK > 0.0 ? G * indexK / TmK * R.CapeDepthE : 0.0;
            }

            // dCAPE / d(excess) above 0
            internal double CapePerJ { get { return G / (CpMoist * TmK) * R.CapeDepthE; } }
        }

        // ---------------------------------------------------------------- the trigger over the unresolved spread (P21D)

        // THE NORMAL TAIL Q(x) = 1 - Phi(x) for x >= 0: Hart et al. 1968 (Computer Approximations) algorithm 5666 as given by West 2005
        // ("Better approximations to cumulative normal functions", Wilmott; NOT read here [CLAUDE until read]: VERIFIED in P21DTriggerTests
        // against quadrature to 1e-12). exp(-x^2 / 2) times a rational function: RELATIVE accuracy in the tail, which the partial moments
        // below need (P21D build: A&S 7.1.26's absolute error 1.5e-7, multiplied by (m / c)^3 in the closed form, erred by 1.3e-4). The HLSL
        // twin RegNormTail is the same function.
        internal static double NormTail(double xAbs)
        {
            if (xAbs > 37.0) return 0.0;
            double e = Math.Exp(-0.5 * xAbs * xAbs);
            if (xAbs < 7.07106781186547)
            {
                double n = 3.52624965998911e-02 * xAbs + 0.700383064443688;
                n = n * xAbs + 6.37396220353165;
                n = n * xAbs + 33.912866078383;
                n = n * xAbs + 112.079291497871;
                n = n * xAbs + 221.213596169931;
                n = n * xAbs + 220.206867912376;
                double d = 8.83883476483184e-02 * xAbs + 1.75566716318264;
                d = d * xAbs + 16.064177579207;
                d = d * xAbs + 86.7807322029461;
                d = d * xAbs + 296.564248779674;
                d = d * xAbs + 637.333633378831;
                d = d * xAbs + 793.826512519948;
                d = d * xAbs + 440.413735824752;
                return e * n / d;
            }
            double b = xAbs + 0.65;
            b = xAbs + 4.0 / b;
            b = xAbs + 3.0 / b;
            b = xAbs + 2.0 / b;
            b = xAbs + 1.0 / b;
            return e / b / 2.506628274631;
        }

        // the standard normal CDF Phi(x)
        internal static double NormCdf(double x) { return x > 0.0 ? 1.0 - NormTail(x) : NormTail(-x); }

        // Phi(b) - Phi(a), a <= b, from the tails on the far side (no cancellation of two values near 1)
        internal static double NormBetween(double a, double b)
        {
            if (a >= 0.0) return NormTail(a) - NormTail(b);
            if (b <= 0.0) return NormTail(-b) - NormTail(-a);
            return 1.0 - NormTail(-a) - NormTail(b);
        }

        internal static double NormPdf(double x) { return 0.3989422804014327 * Math.Exp(-0.5 * x * x); }

        // E[smoothstep(0, c, Y)], Y ~ N(m, s^2), in closed form: the Gaussian partial moments on [0, c] (alpha = -m / s, beta = (c - m) / s,
        // Z = Phi(beta) - Phi(alpha)):
        //   M2 = (m^2 + s^2) Z + s [m phi(alpha) - (c + m) phi(beta)]
        //   M3 = (m^3 + 3 m s^2) Z + s [(m^2 + 2 s^2) phi(alpha) - (c^2 + c m + m^2 + 2 s^2) phi(beta)]
        //   E = 3 M2 / c^2 - 2 M3 / c^3 + (1 - Phi(beta))
        // Guards: s < 1e-6 c -> the law at m; Y beyond 8 sd below 0 -> 0 (alpha > 8); beyond 8 sd above c -> 1 (beta < -8). (The design text
        // P21D-DESIGN.md 3.2 had the two guards swapped; corrected here.)
        internal static double ExpectedSmooth(double m, double s, double c)
        {
            if (!(s >= 1e-6 * c)) return Smooth(0.0, c, m);
            double al = -m / s, be = (c - m) / s;
            if (al > 8.0) return 0.0;
            if (be < -8.0) return 1.0;
            double pa = NormPdf(al), pb = NormPdf(be), z = NormBetween(al, be);
            double m2 = (m * m + s * s) * z + s * (m * pa - (c + m) * pb);
            double m3 = (m * m * m + 3.0 * m * s * s) * z + s * ((m * m + 2.0 * s * s) * pa - (c * c + c * m + m * m + 2.0 * s * s) * pb);
            return Clamp01(3.0 * m2 / (c * c) - 2.0 * m3 / (c * c * c) + (be >= 0.0 ? NormTail(be) : 1.0 - NormTail(-be)));
        }

        // P21D-2 bodies use the probability of positive excess times a conditional rate from DeepClimate.
        // The unbound P21D reference uses D = E[smoothstep(0, CapeDeepJ, CAPE(Delta h')) M(r')] over (Delta h', r') = (excess + o_h +
        // e_h, r + o_r + e_r), (e_h, e_r) a bivariate Gaussian with sds (Sh, Sr) and correlation Rho (ClimateTable.Spread). Conditioned on the
        // r variable z, Delta h' is Gaussian with mean mu(z) = excess + o_h + Rho Sh z and sd s_c = Sh sqrt(1 - Rho^2); the CAPE-equivalent is
        // linear in it above 0, so E[smoothstep | z] = ES(k mu(z), k s_c, CapeDeepJ) in closed form. The z integral of phi(z) ES(z) M(r + o_r +
        // Sr z): composite 5-point Gauss-Legendre on [-TrigZMax, TrigZMax] in three pieces split at 0 and at M's cap (RegimeReference),
        // divided by the rule's own Gaussian mass (a constant integrates exactly).
        // conditional: the drive given that the parcel is triggered, D / P(Delta h' > 0) on the same nodes (the Cb top, fix F5; 0 when
        // nothing triggers). With every spread 0 the drive is the unspread law at excess + o_h and r + o_r (an explicit branch: with zero
        // offsets too it is P21C's law bit for bit, P21DTriggerTests).
        internal static double DeepDrive(DeepInput di, double r, ClimateTable.TriggerSpread s, out double conditional)
        {
            // P21D-2: MAM and SON column humidity and condensate transport set
            // the conditional rate. Current positive excess gates occurrence.
            if (s.HasClimateRate)
            {
                double mean = di.ExcessJ + s.Oh;
                double probability = s.Sh > 0 ? NormCdf(mean / s.Sh) : mean > 0 ? 1 : 0;
                conditional = probability > 0 ? s.ClimateRate : 0;
                return probability * conditional;
            }
            if (!(s.Sh > 0.0) && !(s.Sr > 0.0))
            {
                double x = di.ExcessJ + s.Oh;
                double d0 = Smooth(0.0, R.CapeDeepJ, di.Cape(x)) * DeepMoisture(Clamp01(r + s.Or));
                conditional = x > 0.0 ? d0 : 0.0;
                return d0;
            }
            double k = di.CapePerJ;
            double rho = Math.Max(-R.TrigRhoMax, Math.Min(R.TrigRhoMax, s.Rho));
            double sc = s.Sh * Math.Sqrt(1.0 - rho * rho);
            double rc = R.DeepRhOnset + Math.Log(R.DeepRainFullMmDay) / R.DeepRhSlope - r - s.Or;
            double zc = s.Sr > 0.0 ? Math.Max(-R.TrigZMax, Math.Min(R.TrigZMax, rc / s.Sr)) : (rc >= 0.0 ? R.TrigZMax : -R.TrigZMax);
            double b1 = Math.Min(0.0, zc), b2 = Math.Max(0.0, zc);
            double sum = 0.0, trig = 0.0, mass = 0.0;
            for (int seg = 0; seg < 3; seg++)
            {
                double lo = seg == 0 ? -R.TrigZMax : (seg == 1 ? b1 : b2), hi = seg == 0 ? b1 : (seg == 1 ? b2 : R.TrigZMax);
                double h = 0.5 * (hi - lo), mid = 0.5 * (hi + lo);
                if (!(h > 0.0)) continue;
                for (int i = 0; i < 5; i++)
                {
                    double z = mid + h * R.GlX[i];
                    double wz = h * R.GlW[i] * NormPdf(z);
                    double mu = di.ExcessJ + s.Oh + rho * s.Sh * z;
                    mass += wz;
                    sum += wz * ExpectedSmooth(k * mu, k * sc, R.CapeDeepJ) * DeepMoisture(Clamp01(r + s.Or + s.Sr * z));
                    trig += wz * (sc > 0.0 ? NormCdf(mu / sc) : (mu > 0.0 ? 1.0 : 0.0));
                }
            }
            double d = sum / mass, p = trig / mass;
            conditional = p > 0.0 ? Clamp01(d / p) : 0.0;
            return d;
        }

        // P21D-2 climate rates lie in [0,1], so the marginal probability alone bounds the drive.
        // Retain the more conservative bound shared with the reference. There ES <= P(Delta h' > 0 | z) and
        // M <= 1 node by node, so D <= the rule's quadrature of P(Delta h' > 0), which exceeds the exact marginal Phi(mu / Sh) by at most the
        // measured factor 1.27 (RegimeReference.TrigBoundFactor 2); Phi is monotone in the excess. The unspread case: 1 where the excess can
        // be > 0.
        internal static double DeepDriveBound(double excessMaxJ, ClimateTable.TriggerSpread s)
        {
            double mu = excessMaxJ + s.Oh;
            if (!(s.Sh > 0.0)) return mu > 0.0 ? 1.0 : 0.0;
            return R.TrigBoundFactor * NormCdf(mu / s.Sh);
        }

        // the wet-bulb temperature (K) at T, p, RH (isobaric: cp (T - Tw) = Lv (q_s(Tw) - q); bisection, 30 steps)
        internal static double WetBulb(BodyWeather w, double tK, double pHpa, double rh)
        {
            double cp = w.Composition.Cp, lv = w.Condensable.LatentHeatJKg;
            double q = Clamp01(rh) * Qs(w, tK, pHpa);
            double lo = tK - 40.0, hi = tK;
            for (int i = 0; i < 30; i++)
            {
                double m = 0.5 * (lo + hi);
                double f = cp * (tK - m) - lv * (Qs(w, m, pHpa) - q);
                if (f > 0.0) hi = m;
                else lo = m;
            }
            return 0.5 * (lo + hi);
        }

        // the RH of the column at zE: low level up to its height, linear to mid and high, high above
        internal static double ColumnRh(double zE, double z0E, double rhL, double rhM, double rhH)
        {
            double zl = z0E + RdfReference.LevelRefM(0), zm = Math.Max(RdfReference.LevelRefM(1), zl + 1.0), zh = Math.Max(RdfReference.LevelRefM(2), zm + 1.0);
            if (zE <= zl) return rhL;
            if (zE <= zm) return rhL + (rhM - rhL) * (zE - zl) / (zm - zl);
            if (zE <= zh) return rhM + (rhH - rhM) * (zE - zm) / (zh - zm);
            return rhH;
        }

        // the wet-bulb freezing level (reference m above sea level): the lowest height from the ground where Tw <= 0 C (steps of
        // ProfileDzE, linear between); the ground when it is frozen; the tropopause at most
        internal static double WetBulbFreezingLevel(BodyWeather w, double latRad, double z0E, double rhL, double rhM, double rhH, double tAnomK,
            double warmFront)
        {
            double zPrev = z0E, fPrev = 0.0;
            for (double z = z0E; z <= RdfReference.TropopauseE; z += R.ProfileDzE)
            {
                double tw = WetBulb(w, ColumnT(w, latRad, z, tAnomK, warmFront), PressureHpa(w, latRad, z), ColumnRh(z, z0E, rhL, rhM, rhH)) - 273.15;
                if (tw <= 0.0)
                {
                    if (z == z0E) return z0E;
                    return zPrev + (z - zPrev) * fPrev / Math.Max(fPrev - tw, 1e-9);
                }
                zPrev = z;
                fPrev = tw;
            }
            return RdfReference.TropopauseE;
        }

        // BOURGOUIN'S AREA METHOD on the column (RegimeReference.Bg*): the rain, snow and ice-pellet / freezing-rain fractions (sum 1)
        internal static void PrecipType(BodyWeather w, double latRad, double z0E, double tAnomK, double warmFront, out double rain, out double snow,
            out double sleet)
        {
            // signed areas of the layers from the ground up: segment 0 touches the ground, 1 above it, 2 above that (the first three sign
            // segments carry every case of the paper)
            double a0 = 0.0, a1 = 0.0, a2 = 0.0;
            int seg = 0, sign0 = 0, sign = 0;
            double z = z0E;
            double kappa = w.Composition.Kappa, cp = w.Composition.Cp;
            double tB = ColumnT(w, latRad, z, tAnomK, warmFront), pB = PressureHpa(w, latRad, z);
            double thB = tB * Math.Pow(1000.0 / pB, kappa);
            while (z < R.ProfileTopE && seg < 3)
            {
                double zt = z + R.ProfileDzE;
                double tT = ColumnT(w, latRad, zt, tAnomK, warmFront), pT = PressureHpa(w, latRad, zt);
                double thT = tT * Math.Pow(1000.0 / pT, kappa);
                double tm = 0.5 * (tB + tT) - 273.15;
                int s = tm > 0.0 ? 1 : -1;
                if (sign == 0)
                {
                    sign = s;
                    sign0 = s;
                }
                else if (s != sign)
                {
                    seg++;
                    sign = s;
                    if (seg >= 3) break;
                }
                double a = cp * Math.Abs(tm) * Math.Log(thT / thB);
                if (seg == 0) a0 += a;
                else if (seg == 1) a1 += a;
                else a2 += a;
                z = zt;
                tB = tT;
                thB = thT;
            }
            rain = snow = sleet = 0.0;
            if (sign0 < 0)
            {
                // surface negative area a0 under a warm layer aloft a1 (0 without): Eq. 4 splits freezing rain (below 46 + 0.66 PA) from ice
                // pellets (above 66 + 0.66 PA); the I1 byte "sleet-freezing" holds both, so the split only matters for the snow limit
                if (a1 < R.BgAloftMinPa || a0 > R.BgSnowNa) snow = 1.0;
                else sleet = 1.0;
                return;
            }
            // surface positive area a0
            if (seg >= 2 && a2 >= R.BgAloftMinPa)
            {
                // a warm layer aloft (a2) over a refreezing layer (a1) over the warm surface layer: freezing rain aloft melts to rain; ice
                // pellets aloft melt by Eq. 5 on the surface area
                double ip = Ramp(R.BgFzraA + R.BgSlope * a2, R.BgIpA + R.BgSlope * a2, a1);
                double melt = Ramp(R.BgSnowPa, R.BgRainPa, a0);
                rain = (1.0 - ip) + ip * melt;
                sleet = ip * (1.0 - melt);
                return;
            }
            double r = Ramp(R.BgSnowPa, R.BgRainPa, a0);
            rain = r;
            snow = 1.0 - r;
        }

        // ---------------------------------------------------------------- the closure (P21C)

        // THE CLOSURE: cloud fraction of a box with total-water ratio r = q_t / q_s,ref (Wood and Field 2000 Eq. 3 form), the slope A the
        // measured scale value, the threshold b the calibrated one of the height class and band (ClimateTable.CoverB, D-P21C-4)
        internal static double Fraction(double r, double b)
        {
            return 0.5 * (1.0 + Math.Tanh(R.ClosureA * (r - b)));
        }

        // q_s,ref (kg/kg) at T, p: THE ONE MIXED-PHASE SATURATION REFERENCE of the RDF and the closure (Condensable.SaturationRefHpa,
        // P21C-A2 F2)
        internal static double QsRef(BodyWeather w, double tK, double pHpa) { return w.Condensable.MixingRatioRef(tK, pHpa, 1e-3); }

        // ---------------------------------------------------------------- the boundary layer (P21C)

        // THE LCL (reference m above sea level) of surface air at (z0E, t0K) with q: the height where q_s along the dry adiabat
        // (g / cp) from the surface equals q (bisection, 32 steps, over [z0E, z0E + LclSpanE])
        internal static double Lcl(BodyWeather w, double latRad, double z0E, double t0K, double q)
        {
            double lo = 0.0, hi = R.LclSpanE;
            double gcp = w.Composition.G / w.Composition.Cp;
            if (QsRef(w, t0K, PressureHpa(w, latRad, z0E)) <= q) return z0E;
            for (int i = 0; i < 32; i++)
            {
                double m = 0.5 * (lo + hi);
                double qs = QsRef(w, t0K - gcp * m, PressureHpa(w, latRad, z0E + m));
                if (qs > q) lo = m;
                else hi = m;
            }
            return z0E + 0.5 * (lo + hi);
        }

        // THE BOUNDARY-LAYER COLUMN (P21C-A2 F1; P21C-APPROACH2-CHECK F1): z_i from the radio-occultation climatology (ClimateTable.ZiE);
        // q well mixed (q_BL) from the ground up to the LCL (Wood 2012, MWR 140, p. 2383 "near-constant conserved variables ... below
        // cloud"); from the LCL to z_i q falls linearly to q_BL + alpha_q (q_FT - q_BL) at z_i [the value at z_i: Wood and Bretherton 2004,
        // J. Climate 17, Eq. 5, alpha_q blended by the decoupled share D as RegimeReference; the LINEAR shape between: CLAUDE]; q_FT above
        // z_i. T: the column's (the box mean; fix 3 below).
        // WHERE q_BL AND q_FT COME FROM: the RDF level-0 parcel arrives inside the layer (RdfReference.ArrivalHeightE, half of z_i) and IS
        // the BL air mass: q_BL = its q; q_FT = the mid level's RH at z_i (the free troposphere above the inversion read from the mid level's
        // RH, CLAUDE as before). (P21C-A2 fix 1: the former blend toward the surface q where z_i fell below a fixed 1 km arrival made a zonal
        // edge near 60 N.)
        internal struct BlColumn
        {
            internal BodyWeather W;
            internal double LatRad, HE, T0K, TAnomK, WarmFront, ZiE, Z0E, ZLclE, QBl, QFt, AlphaQ, Decoupled;
            // the bulk latent heat flux (W/m2) of the coupling criterion; E = Lhf / L_v is the regime's own evaporation (the Cu rain law)
            internal double Lhf;

            // q_t (kg/kg) at zE (reference m above sea level)
            internal double Q(double zE)
            {
                if (zE >= ZiE) return QFt;
                double zc = Math.Min(ZLclE, ZiE);
                if (zE <= zc || !(ZiE > zc)) return QBl;
                return QBl + AlphaQ * (QFt - QBl) * (zE - zc) / (ZiE - zc);
            }

            // THE BOX-MEAN T (P21C-A2 fix 3): the column's temperature at every height. The mixed-layer parcel profile (dry adiabat to the
            // LCL, moist adiabat above: Wood 2012 p. 2383) describes a SATURATED cloud-topped layer; using it for the box mean made r jump
            // to ~1 as soon as the LCL fell below the evaluation height, i.e. a threshold in the cover's response to the RH (the forced Ns+Sc
            // regime's edge step rose from 0.073 to 0.130, P20bForceTests; the same construction gave r(LCL) ~ 1 everywhere in F4).
            // W&F's closure is on the box-mean q_t / q_s(T_box); the box-mean T is the column's.
            internal double T(double zE) { return ColumnT(W, LatRad, zE, TAnomK, WarmFront); }

            // r = q_t / q_s,ref at zE
            internal double Ratio(double zE) { return Q(zE) / QsRef(W, T(zE), PressureHpa(W, LatRad, zE)); }

            // the surface air's RH (on the one saturation reference)
            internal double SurfaceRh { get { return Clamp01(QBl / QsRef(W, T0K, PressureHpa(W, LatRad, HE))); } }
        }

        // rhLow / rhMid the RDF arrivals (q / q_s,ref in the body's column), hE the ground, t0K the surface air, windE the surface wind
        // (reference m/s), the coupling by the bulk latent heat flux (see RegimeReference "THE BOUNDARY LAYER")
        internal static BlColumn Bl(BodyWeather w, ClimateTable climate, double latRad, double hE, double water, double t0K, double tAnomK, double warmFront,
            double rhLow, double rhMid, double windE, double forcedD, double forcedDWeight)
        {
            var c = new BlColumn { W = w, LatRad = latRad, HE = hE, T0K = t0K, TAnomK = tAnomK, WarmFront = warmFront };
            double ziDepth = climate.ZiE(latRad, water);
            c.ZiE = hE + ziDepth;
            c.Z0E = RdfReference.ArrivalHeightE(0, hE, ziDepth);
            c.QBl = Clamp01(rhLow) * RdfReference.SaturationQ(w, latRad, c.Z0E);
            c.QFt = Clamp01(rhMid) * QsRef(w, ColumnT(w, latRad, c.ZiE, tAnomK, warmFront), PressureHpa(w, latRad, c.ZiE));
            c.ZLclE = Lcl(w, latRad, hE, t0K, c.QBl);
            double p0 = PressureHpa(w, latRad, hE);
            double lhf = p0 * 100.0 / (w.Composition.Rd * t0K) * w.Condensable.LatentHeatJKg * R.BulkCe * windE
                         * Math.Max(0.0, R.SeaQsFactor * QsRef(w, t0K, p0) - c.QBl);
            c.Lhf = lhf;
            c.Decoupled = Smooth(R.LhfCoupledW, R.LhfDecoupledW, lhf) * (1.0 - forcedDWeight) + forcedD;
            c.AlphaQ = R.AlphaQCoupled + (R.AlphaQDecoupled - R.AlphaQCoupled) * c.Decoupled;
            return c;
        }

        // ---------------------------------------------------------------- the diagnosis

        // THE RAINING AREA of a texel (P20a R2, P20A-CHECK F3; Trenberth and Zhang 2018's rain area is a fraction of AREA at or above the
        // threshold): the union of the shares of the genera whose IN-CLOUD rate reaches the threshold. Within a level the shares are
        // disjoint (added), across the stratiform level, Cu and Cb independent (random): 1 - (1 - Cb)(1 - Cu)(1 - (Ns + Sc + St)), each term
        // only where its in-cloud rate >= threshold. NOT the texel mean rate (round 1 counted a texel with 3 % Cb at 10 mm/h as wholly
        // raining). P22 round 2: the Cb term is the raining (organised) Cb share cbShare, and the steered cells' raining area (cores and
        // stratiform rings at CellSteering.RainThresholdMmH; independent of the genera, random) joins the union.
        internal static double RainArea(float[] amount, double[] inCloudRate, double thresholdMmH, double cbShare, double cellArea)
        {
            double strat = 0.0;
            foreach (int g in new[] { Ns, Sc, St })
                if (inCloudRate[g] >= thresholdMmH) strat += amount[g];
            double cb = inCloudRate[Cb] >= thresholdMmH ? cbShare : 0.0, cu = inCloudRate[Cu] >= thresholdMmH ? amount[Cu] : 0.0;
            return 1.0 - (1.0 - Clamp01(cb)) * (1.0 - Clamp01(cu)) * (1.0 - Clamp01(strat)) * (1.0 - Clamp01(cellArea));
        }

        // ... with every Cb share raining at inCloudRate[Cb] and no cells
        internal static double RainArea(float[] amount, double[] inCloudRate, double thresholdMmH)
        {
            return RainArea(amount, inCloudRate, thresholdMmH, amount[Cb], 0.0);
        }

        // ... of a diagnosed texel (the cells' area is counted at CellSteering.RainThresholdMmH)
        internal static double RainArea(float[] amount, RainParts p, double thresholdMmH)
        {
            return RainArea(amount, p.InCloudRate, thresholdMmH, p.CbShare, p.CellArea);
        }

        internal static void Diagnose(ref RegimeInput x, I1Record o, RainParts rain = null)
        {
            SkeletonSample s = x.Skeleton;
            double lat = x.LatRad, water = Clamp01(x.Water);
            double hE = Math.Max(0.0, x.HEffBodyM * x.Sv);
            double wf = x.WFactor > 0.0 ? x.WFactor : 1.0;
            double wL = s.W[0] / wf, wM = s.W[1] / wf, wH = s.W[2] / wf;
            // the column's anomaly term: the skeleton's air-mass anomaly plus the east-basin sea-surface anomaly (GEN-1 item 3, R8 a: through
            // the term ColumnT fades to 0 at AnomTopE, so T700 stays and EIS rises by ~-dSST); fog and the cold-air-outbreak index keep the
            // air-mass anomaly alone (airAnom)
            double airAnom = s.TAnomK, tAnom = airAnom + x.Dsst, warmFront = Clamp01(s.WarmFront);
            BodyWeather c = x.Weather;
            // THE STEERED CELLS UNDER A FORCED REGIME (D-P22-R2-4; as D-P21C-8: forced I11 regimes carry no free deep convection): the
            // cells' contribution times (1 - the forced deep weight); at weight 1 no cell steers (top included)
            CellSteer cells = x.Cells;
            double cellW = 1.0 - x.ForcedDeepWeight;
            cells.Core *= cellW;
            cells.ConvMmH *= cellW;
            cells.StratMmH *= cellW;
            cells.RainArea *= cellW;
            if (!(cellW > 0.0)) cells.TopM = 0.0;
            if (c == null || c.Column == null) throw new ArgumentException("the regime input has no body record with a column (BodyWeather)", "x");

            // ---- 1. the column; the boundary layer (P21C-A2 F1); the surface air's RH from it feeds EIS, the convective index, the drizzle
            // wetness, the freezing level's low part and fog (the level-0 RDF value is the BL air mass' q, not an RH of a height)
            double t0 = ColumnT(c, lat, hE, tAnom, warmFront);
            // the bulk surface flux's wind speed (D-GF-127 F1, D-GF-134): sqrt(|V|^2 + R), V the resolved 10 m wind (basic flow plus the systems'
            // own), R the sourced 10 m mean square the model does not resolve (Skeleton.Sample, ClimateWindRows.FluxSpeed)
            double wind0E = s.FluxSpeedE;
            BlColumn bl = Bl(c, x.Climate ?? ClimateTable.Reference, lat, hE, water, t0, tAnom, warmFront, x.RhLow, x.RhMid, wind0E, x.ForcedDecoupled,
                x.ForcedDecoupledWeight);
            double decoupled = bl.Decoupled;
            double rhSfc = bl.SurfaceRh;
            double eis = Eis(c, lat, hE, t0, rhSfc, tAnom, warmFront);
            double bIndex, cape;
            DeepInput di;
            Convective(c, lat, hE, t0, rhSfc, tAnom, warmFront, out bIndex, out cape, out di);
            double stable = Smooth(R.StableLoK, R.StableHiK, eis);
            double wetLow = Smooth(R.BlMoistLo, R.BlMoistHi, rhSfc);
            // the deep-convection moisture trigger on the column RH of the three RDF levels at their arrival heights (D-P21C-5 (A))
            ClimateTable ct = x.Climate ?? ClimateTable.Reference;
            double ziArr = ct.ZiE(lat, water);
            double z1 = RdfReference.ArrivalHeightE(1, hE, ziArr), z2 = RdfReference.ArrivalHeightE(2, hE, ziArr);
            double rCol = ColumnRh(c, lat, tAnom, warmFront, hE, bl.Z0E, z1, z2, x.RhLow, x.RhMid, x.RhHigh);

            // ---- 2. level fractions (P21C): ONE closure on the box ratio q_t / q_s,ref; low on the boundary-layer column
            // evaluated at the low level's height h + 1 km, or at the BL top where the layer is shallower (P21C-A2 fix 1: continuous in z_i;
            // a fixed 1 km jumped from BL air to free-tropospheric air where z_i crossed it) [CLAUDE]
            // THE CALIBRATED THRESHOLD per height class and band (D-P21C-4; ClimateTable.CoverB). (P21C-A2 round 3's EDMF updraft mode is
            // removed: a_u2 0.002-0.015 per band changed the low class by +0.00-0.01, below the probe's noise, and after the calibration the
            // threshold carries the low class.)
            double zLow = Math.Min(hE + RdfReference.LevelRefM(0), bl.ZiE - 1.0);
            double bL = ct.CoverB(lat, 0), bM = ct.CoverB(lat, 1), bH = ct.CoverB(lat, 2);
            I11Force.Blend blend = x.ForceBlend;
            // The last active force determines whether this is a mixture. A full core followed by a partial
            // second force is still a mixture even though the combined forced weight is one.
            double lastWeight = blend.Weight1 > 0.0 ? blend.Weight1 : blend.Weight0;
            bool ramp = lastWeight > 0.0 && lastWeight < 1.0;
            BlColumn natural = ramp ? Bl(c, ct, lat, hE, water, t0, tAnom, warmFront, blend.NaturalLow, blend.NaturalMid, wind0E, 0.0, 0.0) : bl;
            double fL = Fraction(natural.Ratio(zLow), bL);
            // the RDF's RH is q / q_s,mix already (one saturation reference, P21C-A2 F2)
            // Only CumulusAlone sets D=1. Its premultiplied value is its share after both forces.
            // The dry upper levels of this endpoint have zero cloud, including the closure's tanh tails.
            double cuShare = x.ForcedDecoupled;
            bool cuCore = !ramp && cuShare == 1.0;
            double fM = cuCore ? 0.0 : Fraction(Clamp01(ramp ? blend.NaturalMid : x.RhMid), bM);
            double fH = cuCore ? 0.0 : Fraction(Clamp01(ramp ? blend.NaturalHigh : x.RhHigh), bH);
            // I11 mixes the area fractions diagnosed on the endpoint columns (D-P21D-8). The nonlinear closure on
            // the mean RH alone would turn a smooth ramp into a sharp edge near the threshold.
            if (ramp)
            {
                for (int k = 0; k < I11Force.MaxForces; k++)
                {
                    double g = k == 0 ? blend.Weight0 : blend.Weight1;
                    if (!(g > 0.0)) continue;
                    I11Force f = blend.Forces[k];
                    BlColumn forced = Bl(c, ct, lat, hE, water, t0, tAnom, warmFront, f.RhLow, f.RhMid, wind0E, f.ForcedDecoupled, 1.0);
                    fL = Lerp(fL, Fraction(forced.Ratio(zLow), bL), g);
                    bool cuOnly = f.Kind == I11RegimeKind.CumulusAlone;
                    fM = Lerp(fM, cuOnly ? 0.0 : Fraction(Clamp01(f.RhMid), bM), g);
                    fH = Lerp(fH, cuOnly ? 0.0 : Fraction(Clamp01(f.RhHigh), bH), g);
                }
            }

            // ---- 3. genera
            // the free deep drive: the law's expected value over the unresolved spread (P21D, DeepDrive); an I11 force sets its own
            // deep-convective state (I11Force.ForcedDeep). The Cb top reads the conditional drive (fix F5), forced the same way.
            // D-P21D-6: mix states. The free component uses both surface and column RH before the force.
            // The shallow index, reported CAPE and in-cloud rain rate still use the local blended column.
            if (x.ForcedDeepWeight > 0.0 && x.ForcedDeepWeight < 1.0)
            {
                double indexNatural, capeNatural;
                Convective(c, lat, hE, t0, natural.SurfaceRh, tAnom, warmFront, out indexNatural, out capeNatural, out di);
                rCol = ColumnRh(c, lat, tAnom, warmFront, hE, bl.Z0E, z1, z2, blend.NaturalLow, blend.NaturalMid, blend.NaturalHigh);
            }
            double deepCond;
            double deepFree = DeepDrive(di, rCol, ct.DeepSpread(lat, water), out deepCond);
            double deep = deepFree * (1.0 - x.ForcedDeepWeight) + x.ForcedDeep;
            double deepTop = deepCond * (1.0 - x.ForcedDeepWeight) + x.ForcedDeep;
            double wOrg = Math.Max(0.0, (s.WMcs[1] + s.WTc[1]) / wf);
            double cbOrg = R.CbOrgMax * Smooth(0.0, R.WOrgE, wOrg);
            // (P21D: the former factor (1 - S(EIS)) is removed from the deep drive; S keeps the low cloud's form below)
            double cbFree = R.CbFreeMax * deep;
            double cb = 1.0 - (1.0 - cbFree) * (1.0 - cbOrg);
            if (cuShare > 0.0)
            {
                // Mix endpoint unions. Free Cb already carries the natural weight, so its overlap
                // uses the original organised share. NsSc retains organised Cb, Cu alone excludes it.
                cb = cbOrg * (1.0 - cuShare) + cbFree * (1.0 - cbOrg);
                cbOrg *= 1.0 - cuShare;
            }
            // OPTION A' (P22 round 2, D-P22-R2-1): the Cb amount floored at the steered cells' core share (rain under cloud in the one field)
            cb = Math.Max(cb, Clamp01(cells.Core));

            double ns = Math.Min(fM, fL) * Smooth(0.0, R.WNsE, wM);
            double asA = (fM - ns) * Smooth(0.0, R.WSheetE, wM);
            double ac = Math.Max(0.0, fM - ns - asA);
            double fLs = Math.Max(0.0, fL - ns);
            // THE LOW CLOUD'S FORM: cumuliform where the layer is decoupled (the flux criterion, Bretherton and Wyant 1997) OR has no
            // inversion to hold a sheet (stability S = smoothstep(StableLoK, StableHiK, EIS): stratiform cloud needs the inversion, Klein and
            // Hartmann 1993 / Wood and Bretherton 2006 as cited in P20B-CHECK A3.3 / C4); stratiform (St / Sc by EIS) in the rest:
            // D_form = 1 - (1 - D) S. (P21C merge check item 1: with the flux criterion alone the calm equatorial layer, LHF 38 W/m2 at the
            // field site, EIS 0.6 K, CAPE 1 200 J/kg, was called coupled and its low cloud drawn as 114 m flat Sc discs.)
            // An I11 force on the coupling sets the form as it sets D (weight w, value v pre-multiplied): D_form = (1 - (1 - D_n) S)(1 - w) + v,
            // with D = D_n (1 - w) + v written as (1 - w)(1 - S) + S (D - v) + v.
            double fw = x.ForcedDecoupledWeight, fv = x.ForcedDecoupled;
            double formCu = (1.0 - fw) * (1.0 - stable) + stable * (decoupled - fv) + fv;
            // THE SATURATING CUMULUS LAW (GEN-1 item 3, GENERATOR-DESIGN 5.3, check F6): the closure's cumuliform share x = fLs D_form
            // saturates at CuSatCover, Cu = C_s (1 - exp(-x / C_s)) (1 - Cb); the stratiform share stays fLs (1 - D_form)
            double cuX = fLs * formCu;
            double cu = R.CuSatCover * (1.0 - Math.Exp(-cuX / R.CuSatCover)) * (1.0 - cb);
            double fStrat = fLs * (1.0 - formCu);
            double stShare = R.StShareMax * Smooth(R.StLoK, R.StHiK, eis);
            double st = fStrat * stShare, sc = fStrat - st;
            double cs = fH * Smooth(0.0, R.WSheetE, wH);
            double cc = R.CcShare * (fH - cs);
            double anvil = Math.Min(Math.Max(0.0, 1.0 - fH), R.AnvilPerCb * cb);
            double ci = Math.Max(0.0, fH - cs - cc) + anvil;

            float[] amount = o.Amount;
            amount[Ci] = (float)Clamp01(ci);
            amount[Cc] = (float)Clamp01(cc);
            amount[Cs] = (float)Clamp01(cs);
            amount[Ac] = (float)Clamp01(ac);
            amount[As] = (float)Clamp01(asA);
            amount[Ns] = (float)Clamp01(ns);
            amount[Sc] = (float)Clamp01(sc);
            amount[St] = (float)Clamp01(st);
            amount[Cu] = (float)Clamp01(cu);
            amount[Cb] = (float)Clamp01(cb);

            // ---- 4. heights (reference m above sea level), tau, total cover
            var baseE = new double[I1Layout.Genera];
            var topE = new double[I1Layout.Genera];
            double clear = hE + R.GroundClearE;
            baseE[St] = hE + Lerp(R.StBaseLand, R.StBaseOcean, water);
            topE[St] = baseE[St] + R.StDepthE;
            baseE[Sc] = hE + Lerp(R.ScBaseLand, R.ScBaseOcean, water);
            topE[Sc] = baseE[Sc] + R.ScDepthE;
            baseE[Cu] = hE + Lerp(R.CuBaseLand, R.CuBaseOcean, water);
            topE[Cu] = baseE[Cu] + R.CuDepthMinE + R.CuDepthSpanE * Smooth(-R.ShallowSpanK, R.ShallowSpanK, bIndex);
            baseE[Cb] = hE + Lerp(R.CbBaseLand, R.CbBaseOcean, water);
            // the Cb top: at least the top of a steered cell whose core reaches the texel (P22 round 2)
            topE[Cb] = Math.Min(RdfReference.TropopauseE, Math.Max(Math.Max(baseE[Cb] + 1000.0, R.CbTopMinE + R.CbTopSpanE * Math.Max(deepTop, cbOrg / R.CbOrgMax)),
                cells.TopM * x.Sv));
            baseE[Ns] = hE + R.NsBaseE;
            topE[Ns] = Math.Max(R.NsTopE, baseE[Ns] + 2000.0);
            SetLayer(baseE, topE, Ac, R.AcBaseE, R.AcTopE, clear);
            SetLayer(baseE, topE, As, R.AsBaseE, R.AsTopE, clear);
            SetLayer(baseE, topE, Cc, R.CcBaseE, R.CcTopE, clear);
            SetLayer(baseE, topE, Cs, R.CsBaseE, R.CsTopE, clear);
            SetLayer(baseE, topE, Ci, R.CiBaseE, R.CiTopE, clear);
            for (int g = 0; g < I1Layout.Genera; g++)
            {
                o.BaseM[g] = (float)(baseE[g] / x.Sv);
                o.TopM[g] = (float)(topE[g] / x.Sv);
                double tl, to;
                R.TauLandOcean(g, out tl, out to);
                o.TauE[g] = amount[g] > 0f ? (float)Lerp(tl, to, water) : 0f;
            }
            var bb = new double[I1Layout.Genera];
            var tb = new double[I1Layout.Genera];
            var am = new double[I1Layout.Genera];
            for (int g = 0; g < I1Layout.Genera; g++)
            {
                bb[g] = o.BaseM[g];
                tb[g] = o.TopM[g];
                am[g] = amount[g];
            }
            double total = OverlapRule.ColumnCoverRef(am, bb, tb, x.LvBodyM);

            // ---- 5. precipitation (mm/h, real; P22 round 2, RegimeReference "precipitation")
            // Ns: R21's condensation of the body's own column, the ascent bridged by NsAscentK; the whole Ns share rains (WMO)
            // in-cloud rates per genus (mm/h inside the raining share)
            double rNs = NsRainMmH(c, lat, baseE[Ns], topE[Ns], tAnom, warmFront);
            // organised Cb: Schumacher and Houze 2003's convective rate of the texel's surface; free Cb does not rain (the steered cells do)
            double rCb = ConvRainMmH(water);
            // Cu (texel mean): eps x E x the cumuliform share of the low cloud
            double pCu = CuRainMmH(water, bl.Lhf, c.Condensable.LatentHeatJKg, amount[Cu], amount[Sc], amount[St]);
            double rCu = amount[Cu] > 0f ? pCu / amount[Cu] : 0.0, rDr = R.DrizzleMmH * wetLow;
            if (rain != null)
            {
                double[] inCloudRate = rain.InCloudRate;
                Array.Clear(inCloudRate, 0, inCloudRate.Length);
                inCloudRate[Ns] = amount[Ns] > 0f ? rNs : 0.0;
                inCloudRate[Cb] = cbOrg > 0.0 ? rCb : 0.0;
                inCloudRate[Cu] = rCu;
                inCloudRate[Sc] = amount[Sc] > 0f ? rDr : 0.0;
                inCloudRate[St] = amount[St] > 0f ? rDr : 0.0;
                rain.CbShare = cbOrg;
                rain.CellArea = Clamp01(cells.RainArea);
            }
            double pStrat = rNs * amount[Ns] + cells.StratMmH;
            double pConv = cbOrg * rCb + cells.ConvMmH + pCu;
            double pDriz = (amount[Sc] + amount[St]) * rDr;
            double rate = pStrat + pConv + pDriz;
            double rainF = 0.0, snowF = 0.0, sleetF = 0.0;
            if (rate > 0.0) PrecipType(c, lat, hE, tAnom, warmFront, out rainF, out snowF, out sleetF);

            // ---- 6. fog (index 0..1), regime scalars
            double windLowE = Math.Sqrt(s.WindE[1] * s.WindE[1] + s.WindN[1] * s.WindN[1]) / (x.SpeedFactor > 0.0 ? x.SpeedFactor : 1.0);
            double fogAdv = water * Smooth(R.FogRhLo, 1.0, rhSfc) * Smooth(0.0, R.FogWarmK, airAnom);
            double fogFront = Smooth(R.FogRhLo, 1.0, rhSfc) * warmFront * (rate > 0.0 ? 1.0 : 0.0);
            double fogRad = (1.0 - water) * Smooth(R.FogRadRhLo, 1.0, rhSfc) * Clamp01(1.0 - fL - fM) * (1.0 - Smooth(0.0, R.FogCalmE, windLowE)) * R.FogNightShare;
            double fog = Math.Max(fogAdv, Math.Max(fogFront, fogRad));
            double vis = R.ClearVisM * Math.Pow(R.FogVisOnsetM / R.ClearVisM, Smooth(0.0, 0.05, fog)) * Math.Pow(R.FogVisDenseM / R.FogVisOnsetM, fog);
            double cao = water * Smooth(0.0, 4.0, -airAnom);
            double blTopE = Math.Max(amount[Sc] > 0f ? topE[Sc] : 0.0, Math.Max(amount[St] > 0f ? topE[St] : 0.0, amount[Cu] > 0f ? baseE[Cu] : 0.0));
            if (!(blTopE > hE)) blTopE = hE + R.BlDepthDefaultE;

            o.ParticleClass = (byte)c.Condensable.Class;
            o["h_eff"] = (float)x.HEffBodyM;
            o["bl_depth"] = (float)((blTopE - hE) / x.Sv);
            o["fog_top"] = (float)((hE + R.FogDepthE * fog) / x.Sv);
            o["fog_visibility"] = (float)vis;
            for (int k = 0; k < 4; k++)
            {
                o["wind_u" + k] = (float)s.WindE[k];
                o["wind_v" + k] = (float)s.WindN[k];
            }
            o["w_bl_top"] = (float)s.W[0];
            o["w_mid"] = (float)s.W[1];
            o["w_jet"] = (float)s.W[2];
            o["u_p"] = (float)x.UpEast;
            o["v_p"] = (float)x.UpNorth;
            o["t_surface"] = (float)(t0 - 273.15);
            o["freezing_level"] = (float)(WetBulbFreezingLevel(c, lat, hE, rhSfc, x.RhMid, x.RhHigh, tAnom, warmFront) / x.Sv);
            o["eis"] = (float)eis;
            o["cape"] = (float)cape;
            o["precip_rate"] = (float)rate;
            o["deformation"] = (float)x.Deformation;
            o["total_cover"] = (float)total;
            o["rh_low"] = (float)Clamp01(x.RhLow);
            o["rh_mid"] = (float)Clamp01(x.RhMid);
            o["rh_high"] = (float)Clamp01(x.RhHigh);
            o["rain_fraction"] = (float)rainF;
            o["snow_fraction"] = (float)snowF;
            o["sleet_fraction"] = (float)sleetF;
            o["convective_fraction"] = rate > 0.0 ? (float)(pConv / rate) : 0f;
            o["cell_regime"] = (float)Math.Max(-1.0, Math.Min(1.0, 2.0 * stable * (1.0 - cao) - 1.0));
            o["organisation"] = cb > 1e-9 ? (float)Clamp01(cbOrg / cb) : 0f;
            o["cirrus_origin"] = ci > 1e-9 ? (float)Clamp01(anvil / ci) : 0f;
            o["deformation_axis"] = (float)Clamp01(x.DeformationAxis);
        }

        // ---------------------------------------------------------------- the rain laws (P22 round 2; RegimeReference "precipitation")

        // THE Ns IN-CLOUD RATE (mm/h): R21's condensation of the body's own column between the Ns base and top (reference m above sea
        // level), r = NsAscentK x rho(the layer's middle) x (q_s(base) - q_s(top))+ x 3 600 (kg m-2 s-1 = mm/s)
        internal static double NsRainMmH(BodyWeather c, double latRad, double baseE, double topE, double tAnomK, double warmFront)
        {
            double pNs = PressureHpa(c, latRad, baseE), pNt = PressureHpa(c, latRad, topE);
            double dq = Math.Max(0.0, Qs(c, ColumnT(c, latRad, baseE, tAnomK, warmFront), pNs) - Qs(c, ColumnT(c, latRad, topE, tAnomK, warmFront), pNt));
            double zNm = 0.5 * (baseE + topE);
            double rho = PressureHpa(c, latRad, zNm) * 100.0 / (c.Composition.Rd * ColumnT(c, latRad, zNm, tAnomK, warmFront));
            return R.NsAscentK * rho * dq * 3600.0;
        }

        // THE CONVECTIVE CONDITIONAL RATE (mm/h) of a surface with water share `water` (Schumacher and Houze 2003 Table 1, linear in water)
        internal static double ConvRainMmH(double water) { return Lerp(R.ConvRainLandMmH, R.ConvRainOceanMmH, Clamp01(water)); }

        // THE Cu RAIN (texel mean, mm/h): eps(water) x E x Cu / (Cu + Sc + St), E = lhf / L_v x 3 600 (the regime's bulk evaporation)
        internal static double CuRainMmH(double water, double lhfW, double latentHeatJKg, float cu, float sc, float st)
        {
            double evapMmH = lhfW / latentHeatJKg * 3600.0;
            double lowCloud = (double)cu + sc + st;
            return Lerp(R.CuRainEffLand, R.CuRainEffOcean, Clamp01(water)) * evapMmH * (lowCloud > 0.0 ? cu / lowCloud : 0.0);
        }

        private static void SetLayer(double[] b, double[] t, int g, double baseE, double topE, double clear)
        {
            b[g] = Math.Max(baseE, clear);
            t[g] = b[g] + (topE - baseE);
        }

        internal static double Smooth(double a, double b, double x)
        {
            double t = (x - a) / (b - a);
            if (t <= 0.0) return 0.0;
            if (t >= 1.0) return 1.0;
            return t * t * (3.0 - 2.0 * t);
        }

        private static double Ramp(double a, double b, double x)
        {
            if (x <= a) return 0.0;
            if (x >= b) return 1.0;
            return (x - a) / (b - a);
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        private static double Lerp(double land, double ocean, double water) { return land + (ocean - land) * water; }
    }
}
