using System;
using AtmoSim.Core;
using ReDefinition.Atmospheres.Advection;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE SKELETON AT A POINT (body units): the wind at the four I1 heights and w at the three I1 heights, with the parts that make them.
    internal sealed class SkeletonSample
    {
        internal const int WindLevels = 4, WLevels = 3;
        // wind east / north (m/s, body) at I1Layout.WindHeightsRefM / s_v above h_eff
        internal readonly double[] WindE = new double[WindLevels], WindN = new double[WindLevels];
        // w (m/s, body) at BL top, mid, jet (SkeletonBody.WHeightsM)
        internal readonly double[] W = new double[WLevels];
        // the parts of w (m/s, body): frontal / conveyor slabs and dry slots, belts (ITCZ ascent, subtropical subsidence), anticyclones, TC,
        // MCS; Ekman pumping and orographic lift at the BL top
        internal readonly double[] WFrontal = new double[WLevels], WBelts = new double[WLevels], WHighs = new double[WLevels];
        internal readonly double[] WTc = new double[WLevels], WMcs = new double[WLevels];
        // per-call scratch of Skeleton.Sample (the summed pressure gradient per wind level), cleared by Clear
        internal readonly double[] ScratchE = new double[WindLevels], ScratchN = new double[WindLevels];
        internal double WEkman, WOrographic;
        // skeleton-level fields for P19 / P20: belt presence, subtropical descent, pressure anomaly (Pa, reference), temperature anomaly (K),
        // front nearness, the moisture template's drying aloft, the Froude number at the BL top
        internal double Belt, Sub, PressurePa, TAnomK, ColdFront, WarmFront, DryMid, DryHigh, Froude;
        // relative vorticity (reference 1/s) of the balanced flow at the BL top (Laplacian(p) / (rho |f|_capped), hemisphere-signed) and of
        // the TCs (Holland, hemisphere-signed); P19's vortex substep rule reads |ZetaGeoE| + |ZetaTcE|
        internal double ZetaGeoE, ZetaTcE;
        // how many systems were in reach (the cost row's count)
        internal int SystemsInReach;

        internal void Clear()
        {
            Array.Clear(WindE, 0, WindLevels);
            Array.Clear(WindN, 0, WindLevels);
            Array.Clear(W, 0, WLevels);
            Array.Clear(WFrontal, 0, WLevels);
            Array.Clear(WBelts, 0, WLevels);
            Array.Clear(WHighs, 0, WLevels);
            Array.Clear(WTc, 0, WLevels);
            Array.Clear(WMcs, 0, WLevels);
            Array.Clear(ScratchE, 0, WindLevels);
            Array.Clear(ScratchN, 0, WindLevels);
            WEkman = WOrographic = 0.0;
            Belt = Sub = PressurePa = TAnomK = ColdFront = WarmFront = DryMid = DryHigh = Froude = 0.0;
            ZetaGeoE = ZetaTcE = 0.0;
            SystemsInReach = 0;
        }
    }

    // THE SKELETON (S0-PLAN P18; P2-v4 4.0 point 1; PRE-P18 steps 1-5): the catalogue at a UT and the skeleton's fields at a point.
    // W TERMS (PRE-P18 step 5; P2 106 "Divergent wind and w from Ekman pumping, frontal and conveyor-belt ascent, subsidence, orographic
    // lift"): the cyclone templates' slabs without texture (frontal and conveyor ascent; dry slot descent), the belts (ITCZ mean ascent,
    // subtropical subsidence), anticyclone subsidence, TC eyewall / bands / eye, MCS cores; Ekman pumping w = sqrt(K / 2|f|) zeta_g at the
    // BL top (NEW); orographic lift w = min(1, Fr) U . grad h_eff on P11's raster (NEW; P2 4.T: Fr >= 1 linear lift, Fr < 1 only the air
    // above the dividing streamline h_d = h_eff (1 - Fr) is lifted, by h_eff - h_d = Fr h_eff). All in reference units, w = w_E s_t / s_v.
    // THE PV-BLOB FLOW (PRE-P18 C6; P2 104-105, NEW): per system an analytic balanced flow at the four I1 wind heights: the cyclones' and
    // highs' pressure bumps (ported, ST 575-596) -> geostrophic wind with the old Coriolis cap, saturation and surface friction turning
    // [OLD Generator.cs:1340-1356], the cyclones' pattern tilted west with height (0 / 0 / 0.15 L / 0.3 L) and weighted 1 / 1 / 0.9 / 0.7,
    // the highs 1 / 1 / 0.9 / 0.6 [CLAUDE]; the TC's Holland vortex with its warm-core profile; plus the climatological wind per height.
    // W(z) between the heights is P17's WindProfile (WindAt). MCS give w only (no mesoscale vortex: named). This is the wind P19's
    // trajectories integrate; the STEERING of the tracks is the separate climatological field (ClimatologicalSteering, no transients).
    // Pure: a function of (body record, seed, UT, place); the snapshot is immutable; nothing is cached across calls except Advect's track memo.
    internal sealed class Skeleton
    {
        internal readonly SkeletonBody Body;
        internal readonly SkeletonCatalogue Catalogue;
        private readonly double zL, zM, zH;

        internal Skeleton(SkeletonBody body, int bodyIndex = 1, Func<ISteeringWind, ISteeringWind> trackWind = null)
        {
            Body = body;
            Catalogue = new SkeletonCatalogue(body, bodyIndex, trackWind);
            zL = SkeletonReference.WHeightRefM(0) / SkeletonReference.TroposphereE;
            zM = SkeletonReference.WHeightRefM(1) / SkeletonReference.TroposphereE;
            zH = SkeletonReference.WHeightRefM(2) / SkeletonReference.TroposphereE;
        }


        // the climatological wind (body m/s) at level k and latitude lat (rad) at the snapshot's season
        internal void ClimateWind(SkeletonSnapshot snap, int k, double lat, out double east, out double north)
        {
            double d = (lat < 0.0 ? -lat : lat) / SkeletonReference.Deg;
            int hs = lat < 0.0 ? -1 : 1;
            double jetDeg = SkeletonReference.JetLatDeg + SkeletonReference.BeltSeasonFactor * hs * snap.DeclinationLag / SkeletonReference.Deg;
            double t = (d - SkeletonReference.TradeLatDeg) / SkeletonReference.TradeWidthDeg, w = (d - jetDeg) / SkeletonReference.WesterlyWidthDeg;
            double p = (d - SkeletonReference.PolarEasterlyLatDeg) / SkeletonReference.PolarEasterlyWidthDeg;
            double et = DMath.Exp(-t * t);
            double u0 = -SkeletonReference.TradeSteerE * et + SkeletonReference.WesterlySurfaceE * DMath.Exp(-w * w) - SkeletonReference.PolarEasterlyE * DMath.Exp(-p * p);
            double v0 = -SmoothSign(lat) * SkeletonReference.TradeEquatorwardE * et;
            double jw = (d - jetDeg) / SkeletonReference.JetWidthDeg;
            double jet = SkeletonReference.JetSpeedE * DMath.Exp(-jw * jw);
            double sf = SkeletonReference.LevelSurfaceFactor(k);
            east = Body.BodySpeed(sf * u0 + SkeletonReference.LevelJetFactor(k) * jet);
            north = k <= 1 ? Body.BodySpeed(sf * v0) : 0.0;
        }

        private static double CycloneLevelAmp(int k) { return SkeletonReference.CycloneLevelAmp(k); }
        private static double CycloneLevelTilt(int k) { return SkeletonReference.CycloneLevelTilt(k); }
        private static double HighLevelAmp(int k) { return SkeletonReference.HighLevelAmp(k); }

        // an elliptical Gaussian high (Pa) in the local east / north plane about the system (equirectangular, as the old highs)
        private void HighPressure(SkeletonSystem s, double latRad, double lonRad, ref double p, ref double ge, ref double gn, ref double lap,
            out double weight)
        {
            double a = Body.RadiusM;
            double dx = DMath.WrapPi(lonRad - s.LonRad) * a * DMath.Cos(latRad), dy = (latRad - s.LatRad) * a;
            double ax2 = s.AxisEastM * s.AxisEastM, ay2 = s.AxisNorthM * s.AxisNorthM;
            double e = dx * dx / ax2 + dy * dy / ay2;
            weight = 0.0;
            if (e >= HighCut) return;
            // P19 round 2 (smooth wind): the compact C1 Gaussian (CycloneTemplates.CompactGauss) instead of the hard cut at e 16
            double g, g1, g2;
            CycloneTemplates.CompactGauss(e, HighCut, out g, out g1, out g2);
            weight = g;
            double amp = s.PressurePa * s.Window;
            p += amp * g;
            ge += amp * g1 * 2.0 * dx / ax2;
            gn += amp * g1 * 2.0 * dy / ay2;
            lap += amp * (g2 * (4.0 * dx * dx / (ax2 * ax2) + 4.0 * dy * dy / (ay2 * ay2)) + g1 * (2.0 / ax2 + 2.0 / ay2));
        }

        internal const double HighCut = 16.0;

        // a smooth hemisphere sign (-1 .. 1 over +-2 deg about the equator): the trades' equatorward wind changes sign without a step
        internal static double SmoothSign(double latRad)
        {
            return 2.0 * DMath.SmoothStep(-2.0 * SkeletonReference.Deg, 2.0 * SkeletonReference.Deg, latRad) - 1.0;
        }

        // THE SKELETON'S FIELDS at (lat, lon) (rad) at the snapshot's UT. warpTier: the stamped head spiral of the warp tier (P21) instead
        // of the full classes' broad head.
        internal void Sample(SkeletonSnapshot snap, double latRad, double lonRad, SkeletonSample o, bool warpTier = false)
        {
            o.Clear();
            double ut = snap.Ut;
            double sinLat = DMath.Sin(latRad), cosLat = DMath.Cos(latRad);
            double belt, sub;
            Belts.At(Body, latRad, lonRad, ut, out belt, out sub);
            o.Belt = belt;
            o.Sub = sub;
            for (int k = 0; k < 3; k++)
                o.WBelts[k] = SkeletonReference.WBeltE * belt - (k == 0 ? 0.5 : 1.0) * SkeletonReference.WSubE * sub;

            // ---- cyclones: slabs (max over systems) and pressure per level (sum)
            var to = new TemplateOutput();
            to.Clear(sub);
            // the caller's scratch (no allocation per call; P18 fix minor item)
            double[] ge = o.ScratchE, gn = o.ScratchN;
            double lap1 = 0.0;
            CycloneTemplate[] t = snap.Templates;
            for (int i = 0; i < t.Length; i++)
            {
                if (!CycloneTemplates.InReach(t[i], sinLat, cosLat, lonRad)) continue;
                o.SystemsInReach++;
                CycloneTemplates.Evaluate(t[i], sinLat, cosLat, latRad, lonRad, zL, zM, zH, warpTier, ref to);
                for (int k = 1; k < 4; k++)
                {
                    double p, de, dn, lap;
                    double shift = CycloneLevelTilt(k) * t[i].L;
                    if (!CycloneTemplates.Pressure(t[i], sinLat, cosLat, lonRad, shift, out p, out de, out dn, out lap)) continue;
                    double f = CycloneLevelAmp(k);
                    ge[k] += f * de;
                    gn[k] += f * dn;
                    if (k == 1)
                    {
                        // levels 0 and 1 share the untilted pattern
                        ge[0] += de;
                        gn[0] += dn;
                        lap1 += lap;
                        o.PressurePa += p;
                    }
                }
            }
            o.TAnomK = to.TAnom;
            o.ColdFront = to.ColdFront;
            o.WarmFront = to.WarmFront;
            o.DryMid = to.DryMid;
            o.DryHigh = to.DryHigh;
            o.WFrontal[0] = SkeletonReference.WFrontE * (to.AscentLow + to.EnvLow) - SkeletonReference.WDryE * to.Descent;
            o.WFrontal[1] = SkeletonReference.WFrontE * (to.AscentMid + to.EnvMid) - SkeletonReference.WDryE * to.Descent;
            o.WFrontal[2] = SkeletonReference.WFrontE * (to.AscentHigh + to.EnvHigh) - SkeletonReference.WDryE * to.Descent;

            // ---- anticyclones, TC, MCS
            double mcs0 = 0.0, mcs1 = 0.0, mcs2 = 0.0, zetaTc = 0.0;
            foreach (SkeletonSystem s in snap.Systems)
            {
                switch (s.Kind)
                {
                    case SystemKind.SubtropicalHigh:
                    case SystemKind.MigratoryHigh:
                    {
                        double p = 0.0, he = 0.0, hn = 0.0, hl = 0.0, wgt;
                        HighPressure(s, latRad, lonRad, ref p, ref he, ref hn, ref hl, out wgt);
                        if (!(wgt > 0.0)) break;
                        o.SystemsInReach++;
                        o.PressurePa += p;
                        lap1 += hl;
                        for (int k = 0; k < 4; k++)
                        {
                            double f = HighLevelAmp(k);
                            ge[k] += f * he;
                            gn[k] += f * hn;
                        }
                        // the subtropical highs' subsidence is the belts' term; a migratory high adds its own
                        if (s.Kind == SystemKind.MigratoryHigh)
                            for (int k = 0; k < 3; k++) o.WHighs[k] -= (k == 0 ? 0.5 : 1.0) * SkeletonReference.WHighE * s.Window * wgt;
                        break;
                    }
                    case SystemKind.TropicalCyclone:
                    {
                        double r, bearing, gamma;
                        if (!TropicalCyclones.Polar(s.Tc, Body.RadiusM, sinLat, cosLat, lonRad, out r, out bearing, out gamma)) break;
                        o.SystemsInReach++;
                        TropicalCyclones.Evaluate(Body, s.Tc, sinLat, cosLat, lonRad, o.WTc, o.WindE, o.WindN);
                        zetaTc += TropicalCyclones.VorticityE(Body, s.Tc, r) * s.Tc.W * TropicalCyclones.ReachTaper(s.Tc, r);
                        // the TC's pressure deficit (P18 fix minor item); its wind is the Holland vortex itself, not the balanced sum
                        o.PressurePa += TropicalCyclones.PressureE(s.Tc, r, Body.Sh);
                        break;
                    }
                    case SystemKind.Mcs:
                    case SystemKind.SquallLine:
                    {
                        double a = Body.RadiusM;
                        double dx = DMath.WrapPi(lonRad - s.LonRad) * a * DMath.Cos(latRad), dy = (latRad - s.LatRad) * a;
                        double reach = SkeletonReference.McsReach * s.McsRadiusM * s.Aspect;
                        if (dx * dx + dy * dy > reach * reach) break;
                        o.SystemsInReach++;
                        double ca = DMath.Cos(s.AxisRad), sa = DMath.Sin(s.AxisRad);
                        double invAlong = 1.0 / (s.McsRadiusM * s.Aspect), invAcross = s.Aspect / s.McsRadiusM;
                        double px = (dx * ca + dy * sa) * invAlong, py = (-dx * sa + dy * ca) * invAcross;
                        double r2 = px * px + py * py;
                        // squall line: the convective low-level core on the leading edge (0.3 of the across radius ahead, toward the motion)
                        double r2L = r2;
                        if (s.Kind == SystemKind.SquallLine)
                        {
                            double dxL = dx - s.MotionEast * SkeletonReference.SquallLeadShare * s.McsRadiusM / s.Aspect;
                            double qx = (dxL * ca + dy * sa) * invAlong, qy = (-dxL * sa + dy * ca) * invAcross;
                            r2L = qx * qx + qy * qy;
                        }
                        double st = s.Strength * s.Window * SkeletonReference.WMcsE;
                        // [OLD Generator.cs:1766-1771] low core, wider middle level (trailing stratiform), widest high level (anvil outflow)
                        double l = st * DMath.Exp(-r2L), m = st * DMath.Exp(-r2 / 1.44), hh = st * DMath.Exp(-r2 / 2.56);
                        if (l > mcs0) mcs0 = l;
                        if (m > mcs1) mcs1 = m;
                        if (hh > mcs2) mcs2 = hh;
                        break;
                    }
                }
            }
            o.WMcs[0] = mcs0;
            o.WMcs[1] = mcs1;
            o.WMcs[2] = mcs2;

            // ---- the PV-blob flow at the four heights: climatological wind + balanced wind of the summed pressure + TC (added above)
            double fE = TropicalCyclones.CoriolisE(latRad);
            double fCap = 2.0 * SkeletonReference.OmegaE * DMath.Sin(SkeletonReference.CoriolisCapDeg * SkeletonReference.Deg);
            double f0 = 2.0 * SkeletonReference.OmegaE * sinLat;
            // [OLD Generator.cs:1343] f / (f^2 + f_cap^2): 1/f away from the equator, 0 at it
            double fe = f0 / (f0 * f0 + fCap * fCap);
            double rho = SkeletonReference.AirDensityE;
            double vsat = SkeletonReference.SaturationJetFactor * SkeletonReference.JetSpeedE;
            int hs = latRad < 0.0 ? -1 : 1;
            for (int k = 0; k < 4; k++)
            {
                // reference gradient: Pa per reference metre = body gradient / s_h
                double gE = ge[k] / Body.Sh, gN = gn[k] / Body.Sh;
                double ug = -gN / rho * fe, vg = gE / rho * fe;
                double vgm = DMath.Sqrt(ug * ug + vg * vg);
                if (vgm > 1e-9)
                {
                    double sc = vsat * DMath.Tanh(vgm / vsat) / vgm;
                    ug *= sc;
                    vg *= sc;
                }
                if (k == 0)
                {
                    double tr = SkeletonReference.FrictionTurnDeg * SkeletonReference.Deg, cr = DMath.Cos(tr), sr = DMath.Sin(tr);
                    double us = SkeletonReference.FrictionSpeed * (cr * ug - hs * sr * vg), vs = SkeletonReference.FrictionSpeed * (hs * sr * ug + cr * vg);
                    ug = us;
                    vg = vs;
                }
                double ce, cn;
                ClimateWind(snap, k, latRad, out ce, out cn);
                o.WindE[k] += ce + Body.BodySpeed(ug);
                o.WindN[k] += cn + Body.BodySpeed(vg);
            }

            // ---- Ekman pumping at the BL top (NEW): zeta_g = Laplacian(p) / (rho f); w = sqrt(K / 2|f|) zeta_g sign(f)
            {
                double af = DMath.Max(DMath.Abs(fE), fCap);
                double lapE = lap1 / (Body.Sh * Body.Sh);
                double ek = DMath.Sqrt(SkeletonReference.EkmanViscosityE / (2.0 * af));
                double wek = ek * (lapE / (rho * af) + zetaTc * hs);
                o.WEkman = Body.WFactor * wek;
                o.ZetaGeoE = lapE / (rho * af) * hs;
                o.ZetaTcE = zetaTc;
            }

            // ---- orographic lift at the BL top on P11's raster (NEW; P2 4.T)
            if (Body.HEff != null)
            {
                double h0 = Body.HEffAt(latRad, lonRad);
                if (h0 > 0.0)
                {
                    double dM = Body.GridL0TexelM, a = Body.RadiusM;
                    double dLon = dM / (a * DMath.Max(cosLat, 1e-6)), dLat = dM / a;
                    double dhdx = (Body.HEffAt(latRad, lonRad + dLon) - Body.HEffAt(latRad, lonRad - dLon)) / (2.0 * dM);
                    double dhdy = (Body.HEffAt(latRad + dLat, lonRad) - Body.HEffAt(latRad - dLat, lonRad)) / (2.0 * dM);
                    double u = o.WindE[1], v = o.WindN[1];
                    double uE = DMath.Sqrt(u * u + v * v) * Body.Sh / Body.St;
                    double fr = uE / (SkeletonReference.BruntE * h0 * Body.Sv);
                    o.Froude = fr;
                    o.WOrographic = DMath.Min(1.0, fr) * (u * dhdx + v * dhdy);
                }
                else o.Froude = double.PositiveInfinity;
            }

            // ---- w per level (body m/s)
            double wf = Body.WFactor;
            for (int k = 0; k < 3; k++)
            {
                o.WFrontal[k] *= wf;
                o.WBelts[k] *= wf;
                o.WHighs[k] *= wf;
                o.WTc[k] *= wf;
                o.WMcs[k] *= wf;
                double ek = k == 0 ? o.WEkman : (k == 1 ? 0.5 * o.WEkman : 0.0);
                double oro = k == 0 ? o.WOrographic : (k == 1 ? 0.5 * o.WOrographic : 0.0);
                o.W[k] = o.WFrontal[k] + o.WBelts[k] + o.WHighs[k] + o.WTc[k] + o.WMcs[k] + ek + oro;
                // the global mass balance (Balance): the snapshot's area mean, removed where the air does not rise
                if (snap.WComp != null) o.W[k] -= snap.WComp[k] * BalanceWeight(o.W[k]);
            }
        }

        // the descent weight of a raw w (body m/s): 1 where the air does not rise, 0 above BalanceAscentE (reference)
        internal double BalanceWeight(double wRaw)
        {
            return 1.0 - DMath.SmoothStep(0.0, SkeletonReference.BalanceAscentE * Body.WFactor, wRaw);
        }

        // THE CATALOGUE AT A UT WITH ITS MASS BALANCE (P19 round 2; continuity: the area-mean w per level is ~0). Per level m the raw w's
        // area mean M_m and the mean descent weight D_m over BalancePoints Fibonacci points (equal-area) give WComp[m] = M_m / D_m; Sample
        // subtracts WComp[m] x weight(w_raw), so the mean over the same points is 0 and the compensating subsidence sits where the air does
        // not rise. Pure: a function of the snapshot.
        internal SkeletonSnapshot At(double ut)
        {
            SkeletonSnapshot snap = Catalogue.At(ut);
            Balance(snap);
            return snap;
        }

        internal void Balance(SkeletonSnapshot snap)
        {
            snap.WComp = null;
            int n = SkeletonReference.BalancePoints;
            var o = new SkeletonSample();
            double[] m = new double[3], d = new double[3];
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
            for (int i = 0; i < n; i++)
            {
                double z = 1.0 - (2.0 * i + 1.0) / n;
                double lat = Math.Asin(z), lon = DMath.WrapPi(golden * i);
                Sample(snap, lat, lon, o);
                for (int k = 0; k < 3; k++)
                {
                    m[k] += o.W[k];
                    d[k] += BalanceWeight(o.W[k]);
                }
            }
            var c = new double[3];
            for (int k = 0; k < 3; k++) c[k] = d[k] > 0.0 ? m[k] / d[k] : 0.0;
            snap.WComp = c;
        }

        // the wind (body m/s) at height z (m, body) above h_eff through P17's W(z) between the four heights (roughness by the water share)
        internal void WindAt(SkeletonSample s, double zM, double waterShare, out double east, out double north)
        {
            double z0 = (waterShare >= 0.5 ? WeatherState.WindProfile.SeaRoughnessRefM : WeatherState.WindProfile.LandRoughnessRefM) / Body.Sv;
            WeatherState.WindProfile.AtRef(zM, Body.WindHeightsM, s.WindE, s.WindN, z0, out east, out north);
        }
    }
}
