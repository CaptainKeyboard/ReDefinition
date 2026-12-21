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
        // the cyclone envelopes' signed share of WFrontal (m/s, body; a diagnostic of the mass budget, already inside WFrontal)
        internal readonly double[] WEnvelope = new double[WLevels];
        // per-call scratch of Skeleton.Sample (the summed pressure gradient per wind level), cleared by Clear
        internal readonly double[] ScratchE = new double[WindLevels], ScratchN = new double[WindLevels];
        internal double WEkman, WOrographic;
        // skeleton-level fields for P19 / P20: belt presence, subtropical descent, pressure anomaly (Pa, reference), temperature anomaly (K),
        // front nearness, the moisture template's drying aloft, the Froude number at the BL top
        internal double Belt, Sub, PressurePa, TAnomK, ColdFront, WarmFront, DryMid, DryHigh, Froude;
        // relative vorticity (reference 1/s) of the balanced flow at the BL top (Laplacian(p) / (rho |f|_capped), hemisphere-signed) and of
        // the TCs (Holland, hemisphere-signed); P19's vortex substep rule reads |ZetaGeoE| + |ZetaTcE|
        internal double ZetaGeoE, ZetaTcE;
        // the warm-conveyor masks at the place (GEN-1 item 1; CycloneTemplates.WcbMasks, max over templates): M_s on the subsidence terms,
        // M_b on the balance weight, both at the mid and high levels only
        internal double Ms, Mb;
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
            Array.Clear(WEnvelope, 0, WLevels);
            Array.Clear(ScratchE, 0, WindLevels);
            Array.Clear(ScratchN, 0, WindLevels);
            WEkman = WOrographic = 0.0;
            Belt = Sub = PressurePa = TAnomK = ColdFront = WarmFront = DryMid = DryHigh = Froude = 0.0;
            ZetaGeoE = ZetaTcE = 0.0;
            Ms = Mb = 0.0;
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
        // the body's dynamics reference table (D-MOD-1 G1)
        private readonly DynamicsReferenceTable T;

        internal Skeleton(SkeletonBody body, int bodyIndex = 1, Func<ISteeringWind, ISteeringWind> trackWind = null)
        {
            Body = body;
            T = body.Ref;
            Catalogue = new SkeletonCatalogue(body, bodyIndex, trackWind);
            zL = T.WHeightRefM(0) / T.TroposphereE;
            zM = T.WHeightRefM(1) / T.TroposphereE;
            zH = T.WHeightRefM(2) / T.TroposphereE;
        }


        // the climatological wind (body m/s) at level k and latitude lat (rad) at the snapshot's season
        internal void ClimateWind(SkeletonSnapshot snap, int k, double lat, out double east, out double north)
        {
            double d = (lat < 0.0 ? -lat : lat) / SkeletonUnits.Deg;
            int hs = lat < 0.0 ? -1 : 1;
            double jetDeg = T.JetLatDeg + T.BeltSeasonFactor * hs * snap.DeclinationLag / SkeletonUnits.Deg;
            double t = (d - T.TradeLatDeg) / T.TradeWidthDeg, w = (d - jetDeg) / T.WesterlyWidthDeg;
            double p = (d - T.PolarEasterlyLatDeg) / T.PolarEasterlyWidthDeg;
            double et = DMath.Exp(-t * t);
            double u0 = -T.TradeSteerE * et + T.WesterlySurfaceE * DMath.Exp(-w * w) - T.PolarEasterlyE * DMath.Exp(-p * p);
            double v0 = -SmoothSign(lat) * T.TradeEquatorwardE * et;
            double jw = (d - jetDeg) / T.JetWidthDeg;
            double jet = T.JetSpeedE * DMath.Exp(-jw * jw);
            double sf = T.LevelSurfaceFactor(k);
            east = Body.BodySpeed(sf * u0 + T.LevelJetFactor(k) * jet);
            north = k <= 1 ? Body.BodySpeed(sf * v0) : 0.0;
        }

        private double CycloneLevelAmp(int k) { return T.CycloneLevelAmp(k); }
        private double CycloneLevelTilt(int k) { return T.CycloneLevelTilt(k); }
        private double HighLevelAmp(int k) { return T.HighLevelAmp(k); }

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
            return 2.0 * DMath.SmoothStep(-2.0 * SkeletonUnits.Deg, 2.0 * SkeletonUnits.Deg, latRad) - 1.0;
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
            // level 0 here; the mid / high levels after the template loop (their subsidence carries the warm-conveyor mask, GEN-1 item 1)
            o.WBelts[0] = T.WBeltE * belt - 0.5 * T.WSubE * sub;

            // ---- cyclones: slabs (max over systems) and pressure per level (sum)
            var to = new TemplateOutput();
            to.Clear(sub);
            // the caller's scratch (no allocation per call; P18 fix minor item)
            double[] ge = o.ScratchE, gn = o.ScratchN;
            double lap1 = 0.0;
            // the line trough's part of the level-1 gradient (D-GF-76: kept out of the orographic lift's wind)
            double troughE1 = 0.0, troughN1 = 0.0;
            CycloneTemplate[] t = snap.Templates;
            for (int i = 0; i < t.Length; i++)
            {
                if (!CycloneTemplates.InReach(t[i], sinLat, cosLat, lonRad)) continue;
                o.SystemsInReach++;
                CycloneTemplates.Evaluate(t[i], sinLat, cosLat, latRad, lonRad, zL, zM, zH, warpTier, ref to);
                for (int k = 1; k < 4; k++)
                {
                    double p, de, dn, lap, te, tn;
                    double shift = CycloneLevelTilt(k) * t[i].L;
                    if (!CycloneTemplates.Pressure(t[i], sinLat, cosLat, lonRad, shift, out p, out de, out dn, out lap, out te, out tn)) continue;
                    double f = CycloneLevelAmp(k);
                    ge[k] += f * de;
                    gn[k] += f * dn;
                    if (k == 1)
                    {
                        troughE1 += f * te;
                        troughN1 += f * tn;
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
            // GEN-1 item 1 (GENERATOR-DESIGN 5.1 REV 5, D-GF-64), mid and high levels only (level 0 unchanged): the cold-front band rises at
            // WBandE (max with the other slabs at WFrontE: the slabs are max-combined and WBandE > WFrontE); every template's dry-slot descent,
            // the subtropical subsidence and the migratory highs' subsidence are removed from the warm sector and the band core (x (1 - M_s));
            // the subtropical and high subsidence return inside their own fields (R_j, R_h: Renormalise), the rest through the balance
            double c0 = 0.0, c1 = 0.0, c2 = 0.0, c3 = 0.0;
            CellWeights(latRad, snap.DeclinationLag, out c0, out c1, out c2, out c3);
            // the masks' guard per cell (D-GF-70): both masks scaled by sum_j phi_j MaskK_j
            double mk = MaskScale(snap, c0, c1, c2, c3);
            double ms = to.Ms * mk, mb = to.Mb * mk;
            o.Ms = ms;
            o.Mb = mb;
            double subR = 0.0;
            if (snap.SubR != null) subR = snap.SubR[0] * c0 + snap.SubR[1] * c1 + snap.SubR[2] * c2 + snap.SubR[3] * c3;
            o.WBelts[1] = T.WBeltE * belt - T.WSubE * sub * (1.0 - ms) * (1.0 + subR);
            o.WBelts[2] = o.WBelts[1];
            o.WFrontal[0] = T.WFrontE * (to.AscentLow + to.EnvLow) - T.WDryE * to.Descent;
            o.WFrontal[1] = DMath.Max(T.WFrontE * to.AscentMid, T.WBandE * to.BandMid) + T.WFrontE * to.EnvMid - T.WDryE * to.Descent * (1.0 - ms);
            o.WFrontal[2] = DMath.Max(T.WFrontE * to.AscentHigh, T.WBandE * to.BandHigh) + T.WFrontE * to.EnvHigh - T.WDryE * to.Descent * (1.0 - ms);
            o.WEnvelope[0] = T.WFrontE * to.EnvLow;
            o.WEnvelope[1] = T.WFrontE * to.EnvMid;
            o.WEnvelope[2] = T.WFrontE * to.EnvHigh;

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
                        {
                            o.WHighs[0] -= 0.5 * T.WHighE * s.Window * wgt;
                            double hm = T.WHighE * s.Window * wgt * (1.0 - ms) * (1.0 + s.RenormR);
                            o.WHighs[1] -= hm;
                            o.WHighs[2] -= hm;
                        }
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
                        double reach = T.McsReach * s.McsRadiusM * s.Aspect;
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
                            double dxL = dx - s.MotionEast * T.SquallLeadShare * s.McsRadiusM / s.Aspect;
                            double qx = (dxL * ca + dy * sa) * invAlong, qy = (-dxL * sa + dy * ca) * invAcross;
                            r2L = qx * qx + qy * qy;
                        }
                        double st = s.Strength * s.Window * T.WMcsE;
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
            double fE = TropicalCyclones.CoriolisE(T, latRad);
            double fCap = 2.0 * T.OmegaE * DMath.Sin(T.CoriolisCapDeg * SkeletonUnits.Deg);
            double f0 = 2.0 * T.OmegaE * sinLat;
            // [OLD Generator.cs:1343] f / (f^2 + f_cap^2): 1/f away from the equator, 0 at it
            double fe = f0 / (f0 * f0 + fCap * fCap);
            double rho = T.AirDensityE;
            double vsat = T.SaturationJetFactor * T.JetSpeedE;
            int hs = latRad < 0.0 ? -1 : 1;
            double oroE = 0.0, oroN = 0.0;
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
                    double tr = T.FrictionTurnDeg * SkeletonUnits.Deg, cr = DMath.Cos(tr), sr = DMath.Sin(tr);
                    double us = T.FrictionSpeed * (cr * ug - hs * sr * vg), vs = T.FrictionSpeed * (hs * sr * ug + cr * vg);
                    ug = us;
                    vg = vs;
                }
                double ce, cn;
                ClimateWind(snap, k, latRad, out ce, out cn);
                o.WindE[k] += ce + Body.BodySpeed(ug);
                o.WindN[k] += cn + Body.BodySpeed(vg);
                if (k == 1)
                {
                    // the orographic lift's wind (D-GF-76): the level-1 wind without the line trough's balanced part
                    double gE2 = (ge[1] - troughE1) / Body.Sh, gN2 = (gn[1] - troughN1) / Body.Sh;
                    double ug2 = -gN2 / rho * fe, vg2 = gE2 / rho * fe;
                    double vgm2 = DMath.Sqrt(ug2 * ug2 + vg2 * vg2);
                    if (vgm2 > 1e-9)
                    {
                        double sc2 = vsat * DMath.Tanh(vgm2 / vsat) / vgm2;
                        ug2 *= sc2;
                        vg2 *= sc2;
                    }
                    oroE = o.WindE[1] - Body.BodySpeed(ug) + Body.BodySpeed(ug2);
                    oroN = o.WindN[1] - Body.BodySpeed(vg) + Body.BodySpeed(vg2);
                }
            }

            // ---- Ekman pumping at the BL top (NEW): zeta_g = Laplacian(p) / (rho f); w = sqrt(K / 2|f|) zeta_g sign(f). D-P18-2: in the
            // DIVERGENCE form w = div(G grad p), G = sqrt(K / 2|f|) / (rho |f|) (|f| capped): G Laplacian(p) + dG/dy dp/dy. The plain
            // G Laplacian(p) left a net +0.35 cm/s ref over 0-15 deg (G grows toward the equator under the highs' flanks); the divergence of a
            // flux integrates to 0 over the sphere.
            {
                double af = DMath.Max(DMath.Abs(fE), fCap);
                double lapE = lap1 / (Body.Sh * Body.Sh);
                double ek = DMath.Sqrt(T.EkmanViscosityE / (2.0 * af));
                // d|f|/dy (1 / (s ref m)) where |f| is above the cap, 0 below it; dG/dy = -1.5 G / |f| d|f|/dy; dp/dy = gn[1] / s_h
                double dfdy = DMath.Abs(fE) > fCap ? 2.0 * T.OmegaE * cosLat * hs / (Body.RadiusM * Body.Sh) : 0.0;
                double flux = -1.5 / af * dfdy * gn[1] / Body.Sh;
                double wek = ek * ((lapE + flux) / (rho * af) + zetaTc * hs);
                o.WEkman = Body.WFactor * wek;
                o.ZetaGeoE = lapE / (rho * af) * hs;
                o.ZetaTcE = zetaTc;
            }

            // ---- orographic lift at the BL top on P11's raster (NEW; P2 4.T)
            // No lift over sea (h <= 0). Over land the slope term ramps in linearly with h over one texel's height change,
            // min(1, h / (|grad h| texel)), so it is continuous at the coast. (P21C merge check item 3: the former gate h > 0 switched the full
            // term on at h = 0+, where min(1, U / (N h)) is already 1, and GPU / CPU sampling of h_eff near 0 differed there by up to 0.054 m/s.)
            if (Body.HEff != null)
            {
                double h0 = Body.HEffAt(latRad, lonRad);
                if (h0 > 0.0)
                {
                    double dM = Body.SkeletonTexelM, a = Body.RadiusM;
                    double dLon = dM / (a * DMath.Max(cosLat, 1e-6)), dLat = dM / a;
                    double dhdx = (Body.HEffAt(latRad, lonRad + dLon) - Body.HEffAt(latRad, lonRad - dLon)) / (2.0 * dM);
                    double dhdy = (Body.HEffAt(latRad + dLat, lonRad) - Body.HEffAt(latRad - dLat, lonRad)) / (2.0 * dM);
                    // D-GF-76: the level-1 wind without the line trough's balanced part. The trough's narrow front-parallel jet is a frontal
                    // feature; fed to U . grad h it added -0.95 of cell 3's -1.393 level-0 M_j at ut 13 038 000 (the one fold act; atmo/s0: 0)
                    double u = oroE, v = oroN;
                    double uE = DMath.Sqrt(u * u + v * v) * Body.Sh / Body.St;
                    double fr = uE / (T.BruntE * h0 * Body.Sv);
                    double ramp = DMath.Min(1.0, h0 / (DMath.Sqrt(dhdx * dhdx + dhdy * dhdy) * dM));
                    o.Froude = fr;
                    o.WOrographic = ramp * DMath.Min(1.0, fr) * (u * dhdx + v * dhdy);
                }
                else o.Froude = double.PositiveInfinity;
            }

            // ---- w per level (body m/s)
            double wf = Body.WFactor;
            for (int k = 0; k < 3; k++)
            {
                o.WFrontal[k] *= wf;
                o.WEnvelope[k] *= wf;
                o.WBelts[k] *= wf;
                o.WHighs[k] *= wf;
                o.WTc[k] *= wf;
                o.WMcs[k] *= wf;
                double ek = k == 0 ? o.WEkman : (k == 1 ? 0.5 * o.WEkman : 0.0);
                double oro = k == 0 ? o.WOrographic : (k == 1 ? 0.5 * o.WOrographic : 0.0);
                o.W[k] = o.WFrontal[k] + o.WBelts[k] + o.WHighs[k] + o.WTc[k] + o.WMcs[k] + ek + oro;
                // the mass balance per meridional cell (Balance): the cells' compensation, removed where the air does not rise
                if (snap.WComp != null)
                {
                    double[] c = snap.WComp;
                    int b = k * SkeletonLayout.BalanceCells;
                    double comp = c[b] * c0 + c[b + 1] * c1 + c[b + 2] * c2 + c[b + 3] * c3;
                    o.W[k] -= comp * BalanceWeight(o.W[k]) * (k == 0 ? 1.0 : 1.0 - mb);
                }
            }
        }

        // THE MERIDIONAL CELLS (D-P18-2): a smooth partition of unity in latitude, south to north: south extratropics, south Hadley, north
        // Hadley, north extratropics. Edges: the subtropical edges (Belts.HighLatitude: 30 deg shifted by BeltSeasonFactor x the lagged
        // declination) and the ITCZ (ItczSeasonFactor x the lagged declination); each blends over +- BalanceCellBlendDeg. The weights are
        // >= 0 and sum to 1.
        internal void CellWeights(double latRad, double declLag, out double c0, out double c1, out double c2, out double c3)
        {
            double h = T.BalanceCellBlendDeg * SkeletonUnits.Deg;
            double shift = T.BeltSeasonFactor * declLag;
            double sub = T.SubtropicalLatDeg * SkeletonUnits.Deg;
            double s0 = DMath.SmoothStep(-sub + shift - h, -sub + shift + h, latRad);
            double itcz = T.ItczSeasonFactor * declLag;
            double s1 = DMath.SmoothStep(itcz - h, itcz + h, latRad);
            double s2 = DMath.SmoothStep(sub + shift - h, sub + shift + h, latRad);
            c0 = 1.0 - s0;
            c1 = s0 - s1;
            c2 = s1 - s2;
            c3 = s2;
        }

        // the descent weight of a raw w (body m/s): 1 where the air does not rise, 0 above BalanceAscentE (reference)
        internal double BalanceWeight(double wRaw)
        {
            return 1.0 - DMath.SmoothStep(0.0, T.BalanceAscentE * Body.WFactor, wRaw);
        }

        // THE CATALOGUE AT A UT WITH ITS MASS BALANCE (P19 round 2, D-P18-2; continuity). The mean meridional circulation closes its mass
        // within each cell: the zonal-mean streamfunction is 0 on the cell edges, so the area integral of w over a cell's latitude band is 0
        // at every level. Per level m, with the cell weights phi_j (CellWeights) and the descent weight d = weight(w_raw), over BalancePoints
        // Fibonacci points (equal area): M_j = sum phi_j w_raw, D_jk = sum phi_j phi_k d; the compensation C(lat) = sum_k c_k phi_k(lat) with
        // D c = M (Galerkin: every cell's weighted mean of w_raw - C d is 0, so the global mean is 0 too). WComp[m x BalanceCells + j] = c_j;
        // Sample subtracts C(lat) x weight(w_raw): the compensating subsidence sits in the air that does not rise, inside the cell whose
        // ascent it balances. Pure: a function of the snapshot.
        internal SkeletonSnapshot At(double ut)
        {
            System.Threading.Thread o = owner;
            if (o != null && o != System.Threading.Thread.CurrentThread)
                throw new InvalidOperationException("the skeleton is owned by the thread '" + o.Name + "' (RdfSnapshotWorker): its catalogue's track memo is not "
                                                    + "shared across threads");
            SkeletonSnapshot snap = Catalogue.At(ut);
            Balance(snap);
            return snap;
        }

        // THE SINGLE USER (P20a R2, P20A-CHECK C5a): while a thread owns the skeleton (RdfSnapshotWorker claims it for its thread), At from
        // any other thread throws. Sample on a built snapshot stays free for every thread (it reads the immutable snapshot and the body only).
        private volatile System.Threading.Thread owner;

        internal void ClaimOwner(System.Threading.Thread t)
        {
            if (t == null) throw new ArgumentNullException("t");
            lock (Catalogue)
            {
                if (owner != null && owner != t) throw new InvalidOperationException("the skeleton already has an owner thread '" + owner.Name + "'");
                owner = t;
            }
        }

        internal void ReleaseOwner(System.Threading.Thread t)
        {
            lock (Catalogue)
                if (owner == t) owner = null;
        }

        internal System.Threading.Thread Owner { get { return owner; } }

        internal void Balance(SkeletonSnapshot snap)
        {
            Balance(snap, FoldGuardShare);
        }

        // foldShare: the guard's share of the exact fold bound (FoldGuardShare in production; a test seam drives the clamp path with a
        // smaller share, P20A-CHECK C5b)
        internal void Balance(SkeletonSnapshot snap, double foldShare)
        {
            snap.WComp = null;
            snap.MaskK = null;
            // the warm-conveyor renormalisations first: the raw w below carries them (GEN-1 item 1); the cache keeps their quadratures'
            // geometry for the guarded re-run below
            var renorm = new RenormCache();
            Renormalise(snap, renorm);
            int n = SkeletonLayout.BalancePoints, nc = SkeletonLayout.BalanceCells;
            var o = new SkeletonSample();
            var m = new double[3, nc];
            var d = new double[3, nc, nc];
            var phi = new double[nc];
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
            // THE MASKS' GUARD (D-GF-70; GENERATOR-DESIGN 5.1 REV 6 M6 2 alone, every cell, no latitude limit): per cell j and mid / high level,
            // the masked descent-weight sum sum(phi_j d (1 - M_b)) must stay >= MaskGuardShare of the unmasked sum(phi_j d); where it does not,
            // the cell's masks are scaled by k_j = (1 - share) U / (U - masked) (the smaller over the two levels), M = M x sum_j phi_j k_j, and the
            // renormalisations are recomputed with the scaled masks. d is taken from the unguarded raw w (one pre-pass of Balance's points).
            {
                var su = new double[3, nc];
                var sm = new double[3, nc];
                var kj = new double[nc];
                for (int i = 0; i < n; i++)
                {
                    double z = 1.0 - (2.0 * i + 1.0) / n;
                    double lat = Math.Asin(z), lon = DMath.WrapPi(golden * i);
                    Sample(snap, lat, lon, o);
                    CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                    for (int k = 1; k < 3; k++)
                    {
                        double bw0 = BalanceWeight(o.W[k]);
                        for (int j = 0; j < nc; j++)
                        {
                            su[k, j] += phi[j] * bw0;
                            sm[k, j] += phi[j] * bw0 * (1.0 - o.Mb);
                        }
                    }
                }
                for (int j = 0; j < nc; j++)
                {
                    kj[j] = 1.0;
                    for (int k = 1; k < 3; k++)
                        if (sm[k, j] < MaskGuardShare * su[k, j] && su[k, j] - sm[k, j] > 0.0)
                            kj[j] = Math.Min(kj[j], (1.0 - MaskGuardShare) * su[k, j] / (su[k, j] - sm[k, j]));
                }
                bool any = false;
                for (int j = 0; j < nc; j++) any |= kj[j] < 1.0;
                if (any)
                {
                    snap.MaskK = kj;
                    Renormalise(snap, renorm);
                }
            }
            for (int i = 0; i < n; i++)
            {
                double z = 1.0 - (2.0 * i + 1.0) / n;
                double lat = Math.Asin(z), lon = DMath.WrapPi(golden * i);
                Sample(snap, lat, lon, o);
                CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                for (int k = 0; k < 3; k++)
                {
                    // the warm sector proper keeps out of the cell-wide compensation at the mid / high levels (x (1 - M_b), as Sample)
                    double bw = BalanceWeight(o.W[k]) * (k == 0 ? 1.0 : 1.0 - o.Mb);
                    for (int j = 0; j < nc; j++)
                    {
                        if (phi[j] == 0.0) continue;
                        m[k, j] += phi[j] * o.W[k];
                        for (int q = 0; q < nc; q++) d[k, j, q] += phi[j] * phi[q] * bw;
                    }
                }
            }
            var c = new double[3 * nc];
            var a = new double[nc, nc];
            var r = new double[nc];
            for (int k = 0; k < 3; k++)
            {
                for (int j = 0; j < nc; j++)
                {
                    r[j] = m[k, j];
                    for (int q = 0; q < nc; q++) a[j, q] = d[k, j, q];
                }
                Solve(a, r);
                for (int j = 0; j < nc; j++) c[k * nc + j] = r[j];
            }
            // THE FOLD GUARD (D-P18-2 "the fold bound ... or a runtime check in Balance before game wiring"; P20): w -> w - C weight(w) is
            // monotone only while -C < BalanceAscentE / 1.5 (smoothstep's slope 1.5 / width); C(lat) is a convex combination of the cell
            // coefficients, so a coefficient at or below -FoldBound could fold. Such a coefficient is raised to FoldGuardShare x the bound
            // and counted (WCompClamped: the snapshot's mass closure is then incomplete by that part, never folded). The 240-UT sweep
            // (P20 test) asserts that the guard never acts on Kerbin.
            double bound = foldShare * FoldBound;
            int clamped = 0;
            for (int i = 0; i < c.Length; i++)
                if (c[i] < -bound)
                {
                    c[i] = -bound;
                    clamped++;
                }
            snap.WComp = c;
            snap.WCompClamped = clamped;
        }

        // THE WARM-CONVEYOR RENORMALISATIONS (GENERATOR-DESIGN 5.1 REV 5 K3, conserving Galerkin form D-GF-59; owner D-GF-64): the mid / high
        // levels remove the subtropical and the migratory highs' subsidence under M_s and return it inside the same descent field, so the
        // returned descent stays in the highs' centre and east flank, not in polar or cold-sector air:
        //   subtropical: G R = b per meridional cell, G_jq = sum phi_j phi_q sub (1 - M_s), b_j = sum phi_j sub M_s over Balance's Fibonacci
        //     points; sub_eff = sub (1 - M_s) (1 + sum_j R_j phi_j) keeps every cell's weighted sub integral exactly (the design's ratio form
        //     does not, once blended across the cell edges);
        //   migratory highs: one unknown per high over a 16 x 8 polar quadrature of its ellipse (e < HighCut), R_h = sum g M_s / sum g (1 - M_s)
        //     (the one-unknown Galerkin form), so each high's own integral is kept.
        // The dry-slot cut and the balance-weight change go to the cell-wide Galerkin balance (Balance). Pure: a function of the snapshot's
        // geometry (templates, highs, belts); sets snap.SubR and every migratory high's RenormR.
        internal const int RenormHighRadii = 8, RenormHighAzimuths = 16;

        // the masks' guard share (D-GF-70; GENERATOR-DESIGN 5.1 REV 6 M6 2 [CLAUDE]: the compensation never concentrates on less than 60 % of
        // a cell's descending area)
        internal const double MaskGuardShare = 0.6;

        // the guard's mask scale at a place: sum_j phi_j MaskK_j (1 without a guard)
        internal static double MaskScale(SkeletonSnapshot snap, double c0, double c1, double c2, double c3)
        {
            double[] k = snap.MaskK;
            return k == null ? 1.0 : k[0] * c0 + k[1] * c1 + k[2] * c2 + k[3] * c3;
        }

        // the guarded masks at a place (Renormalise's quadratures)
        private void GuardedMasks(SkeletonSnapshot snap, double lat, double lon, out double ms, out double mb)
        {
            CycloneTemplates.MasksAt(snap.Templates, lat, lon, out ms, out mb);
            if (snap.MaskK == null) return;
            double c0, c1, c2, c3;
            CellWeights(lat, snap.DeclinationLag, out c0, out c1, out c2, out c3);
            double k = MaskScale(snap, c0, c1, c2, c3);
            ms *= k;
            mb *= k;
        }

        internal void Renormalise(SkeletonSnapshot snap)
        {
            Renormalise(snap, null);
        }

        // THE QUADRATURES' GEOMETRY, KEPT FOR THE GUARDED RE-RUN (Balance): the unguarded masks MasksAt, the belts' sub, the cell weights
        // and the guard's place scale inputs are functions of the snapshot's geometry alone, so Balance's second Renormalise (after the
        // guard sets MaskK) reads them instead of evaluating every template again at every quadrature point. ms x MaskScale is the same
        // product GuardedMasks forms, so the result is bit-identical.
        private sealed class RenormCache
        {
            internal bool Filled;
            // per migratory-high quadrature node (in visiting order): the unguarded M_s, the node's cell weights
            internal readonly System.Collections.Generic.List<double> HighMs = new System.Collections.Generic.List<double>();
            internal readonly System.Collections.Generic.List<double> HighPhi = new System.Collections.Generic.List<double>();
            // per Fibonacci point: sub (0 = skipped), the unguarded M_s, the cell weights
            internal readonly double[] Sub = new double[SkeletonLayout.BalancePoints];
            internal readonly double[] Ms = new double[SkeletonLayout.BalancePoints];
            internal readonly double[] Phi = new double[SkeletonLayout.BalancePoints * SkeletonLayout.BalanceCells];
        }

        private void Renormalise(SkeletonSnapshot snap, RenormCache cache)
        {
            bool read = cache != null && cache.Filled, write = cache != null && !cache.Filled;
            snap.SubR = null;
            double a = Body.RadiusM, rMax = Math.Sqrt(HighCut);
            int node = 0;
            foreach (SkeletonSystem y in snap.Systems)
            {
                y.RenormR = 0.0;
                if (y.Kind != SystemKind.MigratoryHigh) continue;
                double rem = 0.0, keep = 0.0;
                for (int ir = 0; ir < RenormHighRadii; ir++)
                {
                    double rr = (ir + 0.5) / RenormHighRadii * rMax;
                    double ee = rr * rr, g, g1, g2;
                    CycloneTemplates.CompactGauss(ee, HighCut, out g, out g1, out g2);
                    if (!(g > 0.0)) continue;
                    for (int ia = 0; ia < RenormHighAzimuths; ia++)
                    {
                        double th = (ia + 0.5) / RenormHighAzimuths * 2.0 * Math.PI;
                        double lat = y.LatRad + rr * Math.Sin(th) * y.AxisNorthM / a;
                        if (Math.Abs(lat) >= 0.5 * Math.PI) continue;
                        double ms, mb;
                        if (read)
                        {
                            ms = cache.HighMs[node];
                            if (snap.MaskK != null)
                            {
                                int p = 4 * node;
                                ms *= MaskScale(snap, cache.HighPhi[p], cache.HighPhi[p + 1], cache.HighPhi[p + 2], cache.HighPhi[p + 3]);
                            }
                        }
                        else
                        {
                            double lon = DMath.WrapPi(y.LonRad + rr * Math.Cos(th) * y.AxisEastM / (a * Math.Cos(lat)));
                            if (write)
                            {
                                CycloneTemplates.MasksAt(snap.Templates, lat, lon, out ms, out mb);
                                double c0, c1, c2, c3;
                                CellWeights(lat, snap.DeclinationLag, out c0, out c1, out c2, out c3);
                                cache.HighMs.Add(ms);
                                cache.HighPhi.Add(c0);
                                cache.HighPhi.Add(c1);
                                cache.HighPhi.Add(c2);
                                cache.HighPhi.Add(c3);
                                if (snap.MaskK != null) ms *= MaskScale(snap, c0, c1, c2, c3);
                            }
                            else GuardedMasks(snap, lat, lon, out ms, out mb);
                        }
                        node++;
                        rem += g * rr * ms;
                        keep += g * rr * (1.0 - ms);
                    }
                }
                y.RenormR = keep > 0.0 ? rem / keep : 0.0;
            }
            int n = SkeletonLayout.BalancePoints, nc = SkeletonLayout.BalanceCells;
            var gm = new double[nc, nc];
            var b = new double[nc];
            var phi = new double[nc];
            double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
            for (int i = 0; i < n; i++)
            {
                double sub, ms, mb;
                if (read)
                {
                    sub = cache.Sub[i];
                    if (!(sub > 0.0)) continue;
                    for (int j = 0; j < nc; j++) phi[j] = cache.Phi[i * nc + j];
                    ms = cache.Ms[i];
                    if (snap.MaskK != null) ms *= MaskScale(snap, phi[0], phi[1], phi[2], phi[3]);
                }
                else
                {
                    double z = 1.0 - (2.0 * i + 1.0) / n;
                    double lat = Math.Asin(z), lon = DMath.WrapPi(golden * i);
                    double belt;
                    Belts.At(Body, lat, lon, snap.Ut, out belt, out sub);
                    if (write) cache.Sub[i] = sub;
                    if (!(sub > 0.0)) continue;
                    if (write)
                    {
                        CycloneTemplates.MasksAt(snap.Templates, lat, lon, out ms, out mb);
                        CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                        cache.Ms[i] = ms;
                        for (int j = 0; j < nc; j++) cache.Phi[i * nc + j] = phi[j];
                        if (snap.MaskK != null) ms *= MaskScale(snap, phi[0], phi[1], phi[2], phi[3]);
                    }
                    else
                    {
                        GuardedMasks(snap, lat, lon, out ms, out mb);
                        CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                    }
                }
                for (int j = 0; j < nc; j++)
                {
                    if (phi[j] == 0.0) continue;
                    b[j] += phi[j] * sub * ms;
                    for (int q = 0; q < nc; q++) gm[j, q] += phi[j] * phi[q] * sub * (1.0 - ms);
                }
            }
            if (write) cache.Filled = true;
            Solve(gm, b);
            snap.SubR = b;
        }

        // the share of the fold bound the guard keeps a cell coefficient above [CLAUDE: a 1 % margin below the exact fold]
        internal const double FoldGuardShare = 0.99;

        // the exact fold bound of the closure map (body m/s): -C must stay below BalanceAscentE x WFactor / 1.5
        internal double FoldBound { get { return T.BalanceAscentE * Body.WFactor / 1.5; } }

        // Gaussian elimination with partial pivoting of the small symmetric system a x = r (r becomes x); a cell without descent weight
        // (a zero pivot) keeps 0 compensation
        private static void Solve(double[,] a, double[] r)
        {
            int n = r.Length;
            for (int col = 0; col < n; col++)
            {
                int p = col;
                for (int i = col + 1; i < n; i++)
                    if (Math.Abs(a[i, col]) > Math.Abs(a[p, col])) p = i;
                if (p != col)
                {
                    for (int q = 0; q < n; q++)
                    {
                        double t = a[col, q];
                        a[col, q] = a[p, q];
                        a[p, q] = t;
                    }
                    double tr = r[col];
                    r[col] = r[p];
                    r[p] = tr;
                }
                if (!(Math.Abs(a[col, col]) > 1e-12)) continue;
                for (int i = col + 1; i < n; i++)
                {
                    double f = a[i, col] / a[col, col];
                    if (f == 0.0) continue;
                    for (int q = col; q < n; q++) a[i, q] -= f * a[col, q];
                    r[i] -= f * r[col];
                }
            }
            for (int i = n - 1; i >= 0; i--)
            {
                if (!(Math.Abs(a[i, i]) > 1e-12))
                {
                    r[i] = 0.0;
                    continue;
                }
                double s = r[i];
                for (int q = i + 1; q < n; q++) s -= a[i, q] * r[q];
                r[i] = s / a[i, i];
            }
        }

        // the wind (body m/s) at height z (m, body) above h_eff through P17's W(z) between the four heights (roughness by the water share)
        internal void WindAt(SkeletonSample s, double zM, double waterShare, out double east, out double north)
        {
            double z0 = (waterShare >= 0.5 ? WeatherState.WindProfile.SeaRoughnessRefM : WeatherState.WindProfile.LandRoughnessRefM) / Body.Sv;
            WeatherState.WindProfile.AtRef(zM, Body.WindHeightsM, s.WindE, s.WindN, z0, out east, out north);
        }
    }
}
