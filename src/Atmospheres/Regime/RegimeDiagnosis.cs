using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using R = ReDefinition.Atmospheres.Regime.RegimeReference;

namespace ReDefinition.Atmospheres.Regime
{
    // WHAT THE DIAGNOSIS OF ONE TEXEL READS (all at the keyframe UT): the place, the surface (P11 raster), the RDF arrival humidity per level
    // (P19), the skeleton's fields (P18), the body's scale factors and the pattern velocity. RhSpread: the RH standard deviation inside the
    // texel per level (the texel mean of the closure; 0 = the point closure); Deformation / DeformationAxis: the caller's (0 without).
    internal struct RegimeInput
    {
        internal double LatRad, LonRad, Water, HEffBodyM;
        internal double RhLow, RhMid, RhHigh;
        internal double SpreadLow, SpreadMid, SpreadHigh;
        internal SkeletonSample Skeleton;
        // s_v, s_t; w = w_E WFactor and U = U_E SpeedFactor (SkeletonBody)
        internal double Sv, St, WFactor, SpeedFactor;
        internal double UpEast, UpNorth;
        internal double Deformation, DeformationAxis;
        // the overlap rule's decorrelation length (body m; CoverUnion.DecorrelationLengthM)
        internal double LvBodyM;
        // the body's I6 generator record (D-MOD-1: column G2, condensable and air G3; SkeletonBody.RequiredWeather)
        internal BodyWeather Weather;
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
    //  2. level fractions f_low / f_mid / f_high = smoothstep(RHc, 1, RH) as the texel mean over the RH spread (CoverBudget, ported); over
    //     water the low stratiform floor CF = 0.14 + 0.060 EIS of Wood and Bretherton (ocean stratus regions) times the BL wetness.
    //  3. genera: high -> Cs (sheet share by w_high) / Cc / Ci (+ anvil cirrus from Cb); mid -> Ns (deep saturated ascent) / As (sheet) / Ac;
    //     low -> Cb (free convection by CAPE and mid moisture; organised by the skeleton's MCS / squall / TC ascent) / Cu (shallow drive,
    //     suppressed by stability) / St / Sc (the stable share).
    //  4. heights (EWH11 bases for the low genera), tau_E (HRW01 means), total cover by the shared overlap rule (OverlapRule).
    //  5. precipitation: stratiform condensation of the Ns ascent + Cb / Cu congestus in-cloud rates + Sc / St drizzle; type by Bourgouin's
    //     area method on the column; convective fraction.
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
            CompositionTable a = w.Composition;
            double lv = a.Condensable.LatentHeatJKg;
            double zm = RdfReference.LevelRefM(1);
            double p0 = PressureHpa(w, latRad, z0E), pm = PressureHpa(w, latRad, zm);
            double tm = ColumnT(w, latRad, zm, tAnomK, warmFront);
            double hb = a.Cp * t0K + a.G * z0E + lv * Clamp01(rhLow) * Qs(w, t0K, p0);
            double qm = Qs(w, tm, pm);
            double hm = a.Cp * tm + a.G * zm + lv * qm;
            double moist = 1.0 + lv * lv * qm * a.Condensable.Epsilon / (a.Cp * a.Rd * tm * tm);
            indexK = (hb - hm) / (a.Cp * moist);
            cape = indexK > 0.0 ? a.G * indexK / tm * R.CapeDepthE : 0.0;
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

        // ---------------------------------------------------------------- the closure

        internal static double Fraction(int level, double rh)
        {
            return Smooth(R.Rhc(level), 1.0, rh);
        }

        // the texel mean of the closure over a uniform RH spread of standard deviation sd (5-point Gauss-Legendre, CoverBudget's form)
        internal static double FractionMean(int level, double rh, double sd)
        {
            if (!(sd > 1e-6)) return Fraction(level, rh);
            double h = 1.7320508075688772 * sd, sum = 0.0;
            for (int i = 0; i < 5; i++) sum += R.GlW[i] * Fraction(level, Math.Min(1.0, Math.Max(0.0, rh + h * R.GlX[i])));
            return 0.5 * sum;
        }

        // ---------------------------------------------------------------- the diagnosis

        // THE RAINING AREA of a texel (P20a R2, P20A-CHECK F3; Trenberth and Zhang 2018's rain area is a fraction of AREA at or above the
        // threshold): the union of the shares of the genera whose IN-CLOUD rate reaches the threshold. Within a level the shares are
        // disjoint (added), across the stratiform level, Cu and Cb independent (random): 1 - (1 - Cb)(1 - Cu)(1 - (Ns + Sc + St)), each term
        // only where its in-cloud rate >= threshold. NOT the texel mean rate (round 1 counted a texel with 3 % Cb at 10 mm/h as wholly
        // raining).
        internal static double RainArea(float[] amount, double[] inCloudRate, double thresholdMmH)
        {
            double strat = 0.0;
            foreach (int g in new[] { Ns, Sc, St })
                if (inCloudRate[g] >= thresholdMmH) strat += amount[g];
            double cb = inCloudRate[Cb] >= thresholdMmH ? amount[Cb] : 0.0, cu = inCloudRate[Cu] >= thresholdMmH ? amount[Cu] : 0.0;
            return 1.0 - (1.0 - Clamp01(cb)) * (1.0 - Clamp01(cu)) * (1.0 - Clamp01(strat));
        }

        internal static void Diagnose(ref RegimeInput x, I1Record o, double[] inCloudRate = null)
        {
            SkeletonSample s = x.Skeleton;
            double lat = x.LatRad, water = Clamp01(x.Water);
            double hE = Math.Max(0.0, x.HEffBodyM * x.Sv);
            double wf = x.WFactor > 0.0 ? x.WFactor : 1.0;
            double wL = s.W[0] / wf, wM = s.W[1] / wf, wH = s.W[2] / wf;
            double tAnom = s.TAnomK, warmFront = Clamp01(s.WarmFront);
            BodyWeather c = x.Weather;
            if (c == null || c.Column == null) throw new ArgumentException("the regime input has no body record with a column (BodyWeather)", "x");

            // ---- 1. the column
            double t0 = ColumnT(c, lat, hE, tAnom, warmFront);
            double eis = Eis(c, lat, hE, t0, x.RhLow, tAnom, warmFront);
            double bIndex, cape;
            Convective(c, lat, hE, t0, x.RhLow, tAnom, warmFront, out bIndex, out cape);
            double stable = Smooth(R.StableLoK, R.StableHiK, eis);
            double wetLow = Smooth(R.BlMoistLo, R.BlMoistHi, x.RhLow);
            double moistMid = Smooth(R.MidMoistLo, R.MidMoistHi, x.RhMid);

            // ---- 2. level fractions
            double fL = FractionMean(0, x.RhLow, x.SpreadLow);
            double fM = FractionMean(1, x.RhMid, x.SpreadMid);
            double fH = FractionMean(2, x.RhHigh, x.SpreadHigh);
            double wb = Clamp01(R.WbA + R.WbB * eis) * wetLow * water;
            if (wb > fL) fL = wb;

            // ---- 3. genera
            double deep = Smooth(0.0, R.CapeDeepJ, cape) * moistMid;
            double wOrg = Math.Max(0.0, (s.WMcs[1] + s.WTc[1]) / wf);
            double cbOrg = R.CbOrgMax * Smooth(0.0, R.WOrgE, wOrg);
            double cbFree = R.CbFreeMax * deep * (1.0 - stable);
            double cb = 1.0 - (1.0 - cbFree) * (1.0 - cbOrg);
            double shallow = Smooth(-R.ShallowSpanK, 0.0, bIndex) * (1.0 - stable) * wetLow;
            double cu = R.CuMax * shallow * (1.0 - cb);

            double ns = Math.Min(fM, fL) * Smooth(0.0, R.WNsE, wM);
            double asA = (fM - ns) * Smooth(0.0, R.WSheetE, wM);
            double ac = Math.Max(0.0, fM - ns - asA);
            double fLs = Math.Max(0.0, fL - ns);
            double stShare = R.StShareMax * Smooth(R.StLoK, R.StHiK, eis);
            double st = fLs * stShare, sc = fLs - st;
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
            topE[Cb] = Math.Min(RdfReference.TropopauseE, Math.Max(baseE[Cb] + 1000.0, R.CbTopMinE + R.CbTopSpanE * Math.Max(deep, cbOrg / R.CbOrgMax)));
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

            // ---- 5. precipitation (mm/h, real)
            double pNs = PressureHpa(c, lat, baseE[Ns]), pNt = PressureHpa(c, lat, topE[Ns]);
            double dq = Math.Max(0.0, Qs(c, ColumnT(c, lat, baseE[Ns], tAnom, warmFront), pNs) - Qs(c, ColumnT(c, lat, topE[Ns], tAnom, warmFront), pNt));
            // in-cloud rates per genus (mm/h inside the genus' share; the texel mean is the amount-weighted sum)
            double rNs = R.EffStrat * R.AirDensity0 * dq * Math.Max(0.0, wM) * 3600.0;
            double rCb = R.CbRainMmH * moistMid, rCu = R.CuShowerMmH * deep, rDr = R.DrizzleMmH * wetLow;
            if (inCloudRate != null)
            {
                Array.Clear(inCloudRate, 0, inCloudRate.Length);
                inCloudRate[Ns] = amount[Ns] > 0f ? rNs : 0.0;
                inCloudRate[Cb] = amount[Cb] > 0f ? rCb : 0.0;
                inCloudRate[Cu] = amount[Cu] > 0f ? rCu : 0.0;
                inCloudRate[Sc] = amount[Sc] > 0f ? rDr : 0.0;
                inCloudRate[St] = amount[St] > 0f ? rDr : 0.0;
            }
            double pStrat = rNs * amount[Ns];
            double pConv = amount[Cb] * rCb + amount[Cu] * rCu;
            double pDriz = (amount[Sc] + amount[St]) * rDr;
            double rate = pStrat + pConv + pDriz;
            double rainF = 0.0, snowF = 0.0, sleetF = 0.0;
            if (rate > 0.0) PrecipType(c, lat, hE, tAnom, warmFront, out rainF, out snowF, out sleetF);

            // ---- 6. fog (index 0..1), regime scalars
            double windLowE = Math.Sqrt(s.WindE[1] * s.WindE[1] + s.WindN[1] * s.WindN[1]) / (x.SpeedFactor > 0.0 ? x.SpeedFactor : 1.0);
            double fogAdv = water * Smooth(R.FogRhLo, 1.0, x.RhLow) * Smooth(0.0, R.FogWarmK, tAnom);
            double fogFront = Smooth(R.FogRhLo, 1.0, x.RhLow) * warmFront * (rate > 0.0 ? 1.0 : 0.0);
            double fogRad = (1.0 - water) * Smooth(R.FogRadRhLo, 1.0, x.RhLow) * Clamp01(1.0 - fL - fM) * (1.0 - Smooth(0.0, R.FogCalmE, windLowE)) * R.FogNightShare;
            double fog = Math.Max(fogAdv, Math.Max(fogFront, fogRad));
            double vis = R.ClearVisM * Math.Pow(R.FogVisOnsetM / R.ClearVisM, Smooth(0.0, 0.05, fog)) * Math.Pow(R.FogVisDenseM / R.FogVisOnsetM, fog);
            double cao = water * Smooth(0.0, 4.0, -tAnom);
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
            o["freezing_level"] = (float)(WetBulbFreezingLevel(c, lat, hE, x.RhLow, x.RhMid, x.RhHigh, tAnom, warmFront) / x.Sv);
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
