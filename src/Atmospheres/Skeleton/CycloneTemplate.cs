using System;
using AtmoSim.Core;

namespace ReDefinition.Atmospheres.Skeleton
{
    // ONE EXTRATROPICAL SYSTEM AS A PURE FUNCTION OF THE PLACE (PRE-P18 "SynopticTemplate geometry ... TAKE OVER with changes"). Ported from
    // the old item-1b template [OLD tools/atmosphere-sim/AtmoSim.Core/SynopticTemplate.cs]: cold-front band trailing equatorward with its tail
    // turning west, warm-front lens shield, comma head about the low, dry-slot tongue, warm and cold sector, broad envelope ascent, pressure
    // bumps, temperature anomaly. The parts are SLABS OF ASCENT per level (w terms), never cloud (D-FIELD-1; the old file says so too, ST 3-7).
    // CHANGES against the old file (PRE-P18 section 2 row "SynopticTemplate", (1)-(7)):
    // (1) every tunable is a const of SkeletonReference or a field of the immutable SkeletonBody; no public static (old ST 20, 25, 31);
    // (2) no ThreadStatic (old ST 10, 304-306): the warm-sector mean is computed without scratch, the texture is gone;
    // (3) the Shapiro-Keyser sequence beside the Norwegian one: T-bone cold front, frontal fracture near the triple point, bent-back warm
    //     front around the low, warm seclusion [NEW; the four features as listed by Steenburgh's lecture notes (Univ. of Utah, citing
    //     Shapiro & Keyser 1990 and Schultz et al. 1998; read); the geometry and stage times are Claude's]. Named by the frontal model, not
    //     LC1/LC2 (the LC1/LC2 pairing was not verified; SystemKind header);
    // (4) the triple point T is the system's Advect() track position at the UT (SkeletonCatalogue), not a rigid zonal drift;
    // (5) the system texture is removed (P2 173-175: structure comes from RDF; TA stamped-repeat test);
    // (6) the slab set: the sheet kinds (cloud types) are not ported, they are P20's regime diagnosis; the cull stays;
    // (7) MinWidthM is the body record's three skeleton texels (SkeletonBody.SkeletonTexelM, the 256 grid, D-GF-39; 11 km on Kerbin; old three texels of the 512 x 256 map, 22 km): every
    //     ridge and edge width that used it (old ST 283, 407, 429, 549; G 394) uses the new value.
    // THE HEAD: in the full classes a broad head ascent (P2 142/175: comma arms emerge from the RDF winding of P19); the stamped log-spiral
    // arms and the dry spiral [OLD ST 499-524] are kept ONLY for the warp tier (warpTier = true; P2 228, PRE-P18 row "Comma head").
    // Frame: azimuthal-equidistant about T, x east, y poleward (mirrored in the south, so the cyclonic sense is counter-clockwise in the frame).
    internal struct CycloneTemplate
    {
        internal bool Valid;
        internal bool ShapiroKeyser;
        internal double LatT, LonT, SinLatT, CosLatT;
        internal int Hs;
        internal double Rot, L;
        // stage weights. Norwegian: wave, mature, occluded, decay. Shapiro-Keyser: wave, fracture, bent-back, seclusion, decay (GM = the
        // head's weight)
        internal double GW, GM, GO, GD, GF, GB, GS;
        internal double Amp, PAmp, Bk, W;
        internal double SinTc, CosTc, Kappa, Lc, Wc;
        internal double SinTw, CosTw, Ds, C, X0, Lw;
        internal double Cx, Cy, Rh, K, Phi0, PhiMax;
        internal double DsAx, DsAy, Omega;
        internal bool HeadOnly;
        internal double ClipLat;
        internal double WsMean, EnvelopeShare;
        // the envelope pair's core and ring radii in L (the dynamics reference table's EnvelopeCoreL / EnvelopeRingL, D-MOD-1 G1)
        internal double EnvelopeCoreL, EnvelopeRingL;
        // the envelope pair as w (SetEnvelope, D-P18-2): the core's amplitude (slab units) and the ring's weight that makes the pair's
        // integral over the sphere exactly 0
        internal double EnvAmp, EnvRing;
        // GENERATOR-DESIGN 5.1 (C), the per-template compensation (SetCompensation): the template's own mid / high ascent integral returned
        // as descent CompMid / CompHigh (m/s ref) x CompShape (its cold sector and dry intrusion), so the template's net w is 0 at those levels
        internal double CompMid, CompHigh;
        internal double RadiusM, CullCos, MinW;

        // the frontal stages' names (for the list and the tests)
        internal string StageName
        {
            get
            {
                if (GD > 0.5) return "decay";
                if (HeadOnly) return "cut-off";
                if (GW > 0.5) return "wave";
                if (ShapiroKeyser) return GS > 0.5 ? "seclusion" : (GB > 0.5 ? "bent-back" : "fracture");
                return GO > GM ? "occluded" : "mature";
            }
        }
    }

    // What a template gives a point (the skeleton's w terms and the moisture template's drying; maxima over the parts).
    internal struct TemplateOutput
    {
        internal double AscentLow, AscentMid, AscentHigh;
        internal double Descent;
        internal double DryMid, DryHigh;
        internal double ColdSector, ColdFront, WarmFront;
        internal double TAnom;
        // the envelope's signed ascent per w level (summed over the templates, P19 round 2)
        internal double EnvLow, EnvMid, EnvHigh;
        // INPUT: the share of the envelope's ascent the place's subtropical descent removes (0..1) [OLD ST 226-228]
        internal double EnvelopeCut;
        // GEN-1 item 1 (GENERATOR-DESIGN 5.1 REV 5, D-GF-64): the cold-front band's own slab per level (slab units, max over templates; the
        // mid / high levels rise at WBandE there), and the warm-conveyor mask Ms (max over templates) for the subsidence terms (warm sector
        // and band core)
        internal double BandLow, BandMid, BandHigh;
        internal double Ms;
        // GENERATOR-DESIGN 5.1 (C): the templates' compensating descent at the mid / high level (m/s ref, >= 0, SUMMED over the templates)
        internal double CompMid, CompHigh;

        internal void Clear(double envelopeCut)
        {
            this = new TemplateOutput();
            EnvelopeCut = envelopeCut < 0.0 ? 0.0 : (envelopeCut > 1.0 ? 1.0 : envelopeCut);
        }
    }

    internal static class CycloneTemplates
    {
        // Builds a system from its triple point, scale, life phase u (0 birth .. 1 death), life window w (0..1) and twelve draws h(k) 0..1
        // [OLD ST 83-161]. lc2: the Shapiro-Keyser sequence. minW: the body's minimum feature width.
        internal static CycloneTemplate Build(int hs, double latT, double lonT, double L, double u, double w, ulong drawHash, int drawBase,
            double ampCloud, double pAmp, double bk, double clipLat, bool headOnly, bool shapiroKeyser, double radiusM, double minW,
            DynamicsReferenceTable table)
        {
            var s = new CycloneTemplate();
            s.Valid = w > 1e-4;
            s.ShapiroKeyser = shapiroKeyser && !headOnly;
            s.Hs = hs;
            s.LatT = latT;
            s.LonT = lonT;
            s.SinLatT = DMath.Sin(latT);
            s.CosLatT = DMath.Cos(latT);
            s.L = L;
            s.MinW = minW;
            s.GW = headOnly ? 0.0 : 1.0 - DMath.SmoothStep(0.15, 0.35, u);
            s.GD = DMath.SmoothStep(0.8, 0.95, u);
            if (s.ShapiroKeyser)
            {
                // Shapiro-Keyser stages [NEW, Claude]: fracture from 0.2-0.4, bent-back front 0.35-0.6, warm seclusion 0.6-0.8 of the life
                s.GF = DMath.SmoothStep(0.2, 0.4, u) * (1.0 - s.GD);
                s.GB = DMath.SmoothStep(0.35, 0.6, u) * (1.0 - s.GD);
                s.GS = DMath.SmoothStep(0.6, 0.8, u) * (1.0 - s.GD);
                s.GO = 0.0;
                s.GM = DMath.Max(0.0, 1.0 - s.GW - s.GD);
            }
            else
            {
                s.GO = headOnly ? 0.0 : DMath.SmoothStep(0.55, 0.8, u);
                s.GM = headOnly ? 1.0 - s.GD : DMath.Max(0.0, 1.0 - s.GW - s.GO);
                if (!headOnly) s.GO = DMath.Max(0.0, s.GO - s.GD);
            }
            s.Amp = ampCloud * w;
            s.PAmp = pAmp * w;
            s.Bk = bk * w;
            s.W = w;
            s.Rot = (H(drawHash, drawBase, 10) * 2.0 - 1.0) * 0.349;
            // cold-front band: Norwegian 15 to 55 deg west of due equatorward [OLD ST 100]; Shapiro-Keyser 0 to 20 deg (the T-bone: the cold front runs
            // equatorward, at right angles to the warm front) [NEW, Claude]
            double tc = (s.ShapiroKeyser ? 20.0 * H(drawHash, drawBase, 0) : 15.0 + 40.0 * H(drawHash, drawBase, 0)) * (DMath.Pi / 180.0);
            s.SinTc = DMath.Sin(tc);
            s.CosTc = DMath.Cos(tc);
            s.Kappa = -(0.1 + 0.25 * H(drawHash, drawBase, 1)) / L;
            s.Lc = L * (2.0 + H(drawHash, drawBase, 2)) * (0.4 + 0.6 * DMath.SmoothStep(0.0, 0.4, u));
            s.Wc = DMath.Max(L * (0.15 + 0.07 * H(drawHash, drawBase, 3)), minW);
            double tw = (70.0 + 40.0 * H(drawHash, drawBase, 4)) * (DMath.Pi / 180.0);
            s.SinTw = DMath.Sin(tw);
            s.CosTw = DMath.Cos(tw);
            s.Ds = L * (0.6 + 0.5 * H(drawHash, drawBase, 5)) * (0.4 + 0.6 * DMath.SmoothStep(0.0, 0.5, u));
            s.C = 0.15 + 0.2 * H(drawHash, drawBase, 6);
            s.Lw = 1.2 * L;
            s.X0 = (0.3 + 0.3 * H(drawHash, drawBase, 7)) * s.Lw;
            double gHeadOld = s.GO + s.GD + s.GS;
            s.Cx = L * (-0.15 * s.GM - 0.3 * gHeadOld);
            s.Cy = L * (0.15 * s.GM + 0.35 * gHeadOld);
            if (headOnly) { s.Cx = 0.0; s.Cy = 0.0; }
            s.Rh = L * (0.35 + 0.25 * H(drawHash, drawBase, 8));
            s.K = 0.2 * (0.8 + 0.5 * H(drawHash, drawBase, 9));
            s.Phi0 = DMath.Atan2(s.CosTw, s.SinTw);
            s.PhiMax = headOnly ? 3.5 * DMath.Pi : 2.0 * DMath.Pi * s.GM + 3.5 * DMath.Pi * (s.GO + s.GD + s.GS);
            double ax = -s.SinTc, ay = -s.CosTc;
            double cl = DMath.Sqrt(s.Cx * s.Cx + s.Cy * s.Cy);
            double bx = cl > 1.0 ? s.Cx / cl : -1.0, by = cl > 1.0 ? s.Cy / cl : 0.0;
            double dx = ax + bx, dy = ay + by, dl = DMath.Sqrt(dx * dx + dy * dy);
            s.DsAx = dl > 1e-6 ? dx / dl : -1.0;
            s.DsAy = dl > 1e-6 ? dy / dl : 0.0;
            s.Omega = H(drawHash, drawBase, 11);
            s.HeadOnly = headOnly;
            s.ClipLat = clipLat;
            // the warm sector's mean share under exp(-rho^2 / 4 L^2) on 12 x 12 points over +-3 L [OLD ST 137-156; no scratch array]
            double sw = 0.0, sws = 0.0, step = 6.0 * L / 12.0;
            for (int iy = 0; iy < 12 && s.Valid; iy++)
            {
                double py = -3.0 * L + (iy + 0.5) * step;
                double ey = DMath.Exp(-(py * py) / (4.0 * L * L));
                for (int ix = 0; ix < 12; ix++)
                {
                    double px = -3.0 * L + (ix + 0.5) * step;
                    double env = DMath.Exp(-(px * px) / (4.0 * L * L)) * ey;
                    double along = px * -s.SinTc + py * -s.CosTc, nRaw = px * s.CosTc + py * -s.SinTc;
                    double n = nRaw - s.Kappa * along * along;
                    double d = px * -s.CosTw + py * s.SinTw;
                    sw += env;
                    if (n > 0.0 && d < 0.0) sws += env;
                }
            }
            s.WsMean = sw > 0.0 ? sws / sw : 0.25;
            s.EnvelopeShare = table.EnvelopeShare;
            s.EnvelopeCoreL = table.EnvelopeCoreL;
            s.EnvelopeRingL = table.EnvelopeRingL;
            s.RadiusM = radiusM;
            SetCull(ref s);
            return s;
        }

        // draw k of a template's chain
        private static double H(ulong hash, int drawBase, int k) { return Hash.Draw(hash, drawBase + k); }

        // THE FAMILY [OLD ST 170-192]: the band bends onto the triple point q (frame coordinates) of its western neighbour (found in the
        // catalogue by position, not by slot index: SkeletonCatalogue.ChainFamily); wN the neighbour's presence 0..1.
        internal static bool ChainTo(ref CycloneTemplate s, double qx, double qy, double wN)
        {
            if (s.HeadOnly || !s.Valid || !(wN > 0.0)) return false;
            double along = qx * -s.SinTc + qy * -s.CosTc;
            double nq = qx * s.CosTc + qy * -s.SinTc;
            double L = s.L;
            double wAlong = DMath.SmoothStep(1.3 * L, 1.6 * L, along) * (1.0 - DMath.SmoothStep(3.8 * L, 4.2 * L, along));
            if (!(wAlong > 0.0)) return false;
            double kq = nq / (along * along) * L;
            double wK = DMath.SmoothStep(-0.7, -0.55, kq) * (1.0 - DMath.SmoothStep(-0.05, -0.02, kq));
            double wt = wN * wAlong * wK * (1.0 - s.GD);
            if (!(wt > 0.0)) return false;
            s.Kappa = s.Kappa + (kq / L - s.Kappa) * wt;
            double lq = along + 0.15 * L;
            if (lq > s.Lc) s.Lc = s.Lc + (lq - s.Lc) * wt;
            SetCull(ref s);
            return true;
        }

        internal static double CullRho(in CycloneTemplate s) { return DMath.Max(4.0 * s.L, 1.3 * (s.Lc + s.Wc) + s.Wc); }

        private static void SetCull(ref CycloneTemplate s) { s.CullCos = DMath.Cos(DMath.Min(DMath.Pi, CullRho(s) / s.RadiusM)); }

        // frame point -> place [OLD ST 199-207]
        internal static void FrameToLatLon(in CycloneTemplate s, double x, double y, out double lat, out double lon)
        {
            double bf = DMath.Atan2(x, y) - s.Rot;
            double b = s.Hs > 0 ? bf : DMath.Pi - bf;
            double c = DMath.Sqrt(x * x + y * y) / s.RadiusM;
            double sinLat = s.SinLatT * DMath.Cos(c) + s.CosLatT * DMath.Sin(c) * DMath.Cos(b);
            lat = DMath.Asin(DMath.Clamp(sinLat, -1.0, 1.0));
            lon = DMath.WrapPi(s.LonT + DMath.Atan2(DMath.Sin(b) * DMath.Sin(c) * s.CosLatT, DMath.Cos(c) - s.SinLatT * sinLat));
        }

        // the cold front's normal coordinate n at a frame point (Evaluate's n: across the curved band, > 0 on the warm side, < 0 cold)
        internal static double FrontNormal(in CycloneTemplate s, double x, double y)
        {
            double along = x * -s.SinTc + y * -s.CosTc;
            return x * s.CosTc + y * -s.SinTc - s.Kappa * along * along;
        }

        internal static void LatLonToFrame(in CycloneTemplate s, double lat, double lon, out double x, out double y)
        {
            double rho, bf, gamma;
            Frame(s, DMath.Sin(lat), DMath.Cos(lat), lon, out x, out y, out rho, out bf, out gamma);
        }

        // [OLD ST 351-369]
        private static void Frame(in CycloneTemplate s, double sinLat, double cosLat, double lon, out double x, out double y, out double rho,
            out double bf, out double gamma)
        {
            double dl = DMath.WrapPi(lon - s.LonT);
            double sdl = DMath.Sin(dl), cdl = DMath.Cos(dl);
            double cosC = s.SinLatT * sinLat + s.CosLatT * cosLat * cdl;
            if (cosC > 1.0) cosC = 1.0; else if (cosC < -1.0) cosC = -1.0;
            double c = DMath.Acos(cosC);
            rho = c * s.RadiusM;
            double b = DMath.Atan2(sdl * cosLat, s.CosLatT * sinLat - s.SinLatT * cosLat * cdl);
            double bpt = DMath.Atan2(-sdl * s.CosLatT, cosLat * s.SinLatT - sinLat * s.CosLatT * cdl);
            gamma = bpt + DMath.Pi;
            double bm = s.Hs > 0 ? b : DMath.Pi - b;
            bf = bm + s.Rot;
            x = rho * DMath.Sin(bf);
            y = rho * DMath.Cos(bf);
        }

        // A log spiral's ridge nearness [OLD ST 269-290, unchanged; the ridge width 0.25 r + 0.5 minW with the NEW minW]: the ridge
        // r = rh exp(-k phi), phi in [0, phiMax] counter-clockwise from phi0. Used by the warp-tier head and the TC band forcing.
        internal static double LogSpiral(double r, double psi, double rh, double k, double phi0, double phiMax, double minW)
        {
            if (phiMax <= 0.0 || r <= 0.0) return 0.0;
            double best = 0.0;
            double phiBase = psi - phi0;
            phiBase -= DMath.TwoPi * DMath.Floor(phiBase / DMath.TwoPi);
            for (int n = 0; n < 3; n++)
            {
                double phi = phiBase + n * DMath.TwoPi;
                if (phi > phiMax) break;
                double rr = rh * DMath.Exp(-k * phi);
                double w = 0.25 * rr + 0.5 * minW;
                double dr = (r - rr) / w;
                double v = DMath.Exp(-dr * dr) * (1.0 - DMath.SmoothStep(phiMax - DMath.Pi, phiMax, phi)) * DMath.SmoothStep(0.0, 0.5, phi);
                if (v > best) best = v;
            }
            return best;
        }

        private const double WindowEdge = 0.15;

        // the fronts' fade width (rad) below the clip latitude: 10 deg, so with the clip at the subtropical-high latitude phi_H the fade
        // spans [phi_H - 10, phi_H] (Earth 20-30 deg; before GEN-1 item 4: 15 deg under phi_H - 15). The literal 0.1745 in
        // PackedSkeleton.cs, RdfSkeleton.cginc and I1Regime.cginc is pinned to this by P18SkeletonTests.TheTwinCopiesCarryTheBeltAndClipConstants.
        internal const double ClipFade = 0.1745;

        // GENERATOR-DESIGN 5.1 medium (F), section 8 item 1 "the high-level floor 0.85 (fixed)": the cold-front band's slab top tBand falls
        // from 1 at T to 0.4 at the band's end, so the HIGH level (z_H = 9 000 / 11 000 = 0.818 on the reference) kept its lift only to
        // along / Lc 0.30 and none beyond 0.55: no cirrus top along the band (check C1, F-1). The high level's top is floored at 0.85
        // (> z_H, so its Window is 1 along the whole band); the low and mid levels keep tBand. Twins: PackedSkeleton (level m == 2),
        // RdfSkeleton.cginc and I1Regime.cginc (SK_HighBandTopFloor, P19RdfTests pin), SetCompensation's band integral (sh).
        internal const double HighBandTopFloor = 0.85;

        internal static double HighBandTop(double tBand) { return DMath.Max(tBand, HighBandTopFloor); }

        private static double Window(double b, double t, double z)
        {
            return DMath.SmoothStep(b - WindowEdge, b, z) * (1.0 - DMath.SmoothStep(t, t + WindowEdge, z));
        }

        // a slab of ascent a over [b, t] (troposphere shares) at the three w levels; the envelope is cut by the subtropical descent
        private static void Slab(ref TemplateOutput o, double a, double b, double t, double zL, double zM, double zH, bool envelope = false)
        {
            if (envelope) a *= 1.0 - o.EnvelopeCut;
            if (!(a > 0.0)) return;
            double aL = a * Window(b, t, zL), aM = a * Window(b, t, zM), aH = a * Window(b, t, zH);
            if (aL > o.AscentLow) o.AscentLow = aL;
            if (aM > o.AscentMid) o.AscentMid = aM;
            if (aH > o.AscentHigh) o.AscentHigh = aH;
        }

        // Is the place within the template's cull? (the cheap cosine test first)
        internal static bool InReach(in CycloneTemplate s, double sinLat, double cosLat, double lonRad)
        {
            return s.Valid && s.SinLatT * sinLat + s.CosLatT * cosLat * DMath.Cos(lonRad - s.LonT) >= s.CullCos;
        }

        // THE SKELETON'S W TERMS OF ONE SYSTEM [OLD ST 394-574 without texture, sheet kinds, nearness-only parts kept]: slabs of ascent per
        // level (zL, zM, zH: the three w heights as troposphere shares), the dry slot's descent, the sectors' drying, front nearness, T anomaly.
        internal static void Evaluate(in CycloneTemplate s, double sinLat, double cosLat, double latRad, double lonRad, double zL, double zM,
            double zH, bool warpTier, ref TemplateOutput o)
        {
            if (!InReach(s, sinLat, cosLat, lonRad)) return;
            double x, y, rho, bf, gamma;
            Frame(s, sinLat, cosLat, lonRad, out x, out y, out rho, out bf, out gamma);
            double L = s.L, minW = s.MinW;
            if (rho > CullRho(s)) return;
            double fade = 1.0 - s.GD;
            // the fronts fade in over ClipFade (10 deg) equatorward of the clip latitude (GEN-1 item 4, GENERATOR-DESIGN rev 3 5.4 C)
            double clip = DMath.SmoothStep(s.ClipLat - ClipFade, s.ClipLat, s.Hs * latRad);
            double frontsOn = s.HeadOnly ? 0.0 : fade * clip;
            double nearOn = frontsOn * DMath.Min(1.0, s.W);

            // ---- cold-front band [OLD ST 417-447]; Shapiro-Keyser: the frontal fracture weakens it near T [NEW]
            double dcx = -s.SinTc, dcy = -s.CosTc;
            double ecx = s.CosTc, ecy = -s.SinTc;
            double along = x * dcx + y * dcy;
            double nRaw = x * ecx + y * ecy;
            double n = nRaw - s.Kappa * along * along;
            if (frontsOn > 0.0 && along > -s.Wc && along < s.Lc + s.Wc)
            {
                double eL = DMath.Max(0.25 * s.Wc, minW), eT = DMath.Max(0.5 * s.Wc, minW);
                double prof = n >= 0.0 ? 1.0 - DMath.SmoothStep(0.25 * s.Wc, 0.25 * s.Wc + eL, n) : 1.0 - DMath.SmoothStep(0.5 * s.Wc, 0.5 * s.Wc + eT, -n);
                double taper = DMath.SmoothStep(-0.05 * s.Lc, 0.15 * s.Lc, along) * (1.0 - DMath.SmoothStep(0.85 * s.Lc, s.Lc, along));
                double fracture = 1.0;
                if (s.ShapiroKeyser && s.GF > 0.0)
                {
                    // the gap between the cold front and the low: 0.9 of the band removed at T, falling off over 0.6 L along the band
                    double fa = along / (0.6 * L);
                    fracture = 1.0 - 0.9 * s.GF * DMath.Exp(-fa * fa);
                }
                double band = prof * taper * frontsOn * fracture;
                if (band > 0.0)
                {
                    double tBand = 1.0 - 0.6 * DMath.Clamp(along / s.Lc, 0.0, 1.0);
                    double bL = s.Amp * band * Window(0.05, tBand, zL), bM = s.Amp * band * Window(0.05, tBand, zM);
                    double bH = s.Amp * band * Window(0.05, HighBandTop(tBand), zH);
                    if (bL > o.AscentLow) o.AscentLow = bL;
                    if (bM > o.AscentMid) o.AscentMid = bM;
                    if (bH > o.AscentHigh) o.AscentHigh = bH;
                    if (bL > o.BandLow) o.BandLow = bL;
                    if (bM > o.BandMid) o.BandMid = bM;
                    if (bH > o.BandHigh) o.BandHigh = bH;
                }
                double sn = s.Wc + minW;
                double near = DMath.Exp(-(n * n) / (sn * sn)) * taper * nearOn * fracture;
                if (near > o.ColdFront) o.ColdFront = near;
            }

            // ---- warm-front shield [OLD ST 449-497]
            double dwx = s.SinTw, dwy = s.CosTw;
            double ewx = -s.CosTw, ewy = s.SinTw;
            double xw = x * dwx + y * dwy, d = x * ewx + y * ewy;
            double dc = d - 0.25 * (xw - 0.45 * s.Lw) * (xw - 0.45 * s.Lw) / L;
            if (frontsOn > 0.0 && xw > -0.35 * L && xw < s.Lw + 0.2 * L && d > -(0.35 * s.Ds + 2.0 * minW))
            {
                double q = (xw - s.X0) / s.Lw;
                double edge = s.Ds * (1.0 + s.C * (1.0 - q * q));
                double ax0 = (xw - 0.45 * s.Lw) / (0.62 * s.Lw);
                edge *= 1.0 - 0.45 * DMath.Min(1.0, ax0 * ax0);
                if (edge < 0.3 * s.Ds) edge = 0.3 * s.Ds;
                double rel = d / edge, relRim = dc / edge;
                double e = minW / edge;
                double xm = 0.45 * s.Lw, hwA = 0.62 * s.Lw * (1.0 - 0.45 * rel * rel);
                double ax = (xw - xm) / hwA;
                double taper = ax < 0.0 ? 1.0 - DMath.SmoothStep(0.35, 1.0, -ax) : 1.0 - DMath.SmoothStep(0.15, 1.0, ax);
                double eRim = DMath.Max(0.2, e);
                double a = s.Amp * DMath.SmoothStep(0.02 - eRim, 0.02, relRim) * (1.0 - DMath.SmoothStep(1.0 - e, 1.0, rel)) * taper * frontsOn;
                if (a > 0.0) Slab(ref o, a, 0.75 * DMath.Clamp(rel, 0.0, 1.0), 1.0, zL, zM, zH);
            }
            if (frontsOn > 0.0)
            {
                double sw = 0.15 * s.Ds + minW;
                double taperN = DMath.SmoothStep(-0.35 * L, 0.25 * L, xw) * (1.0 - DMath.SmoothStep(0.55 * s.Lw, s.Lw + 0.2 * L, xw));
                double rim = DMath.Exp(-(d * d) / (sw * sw)) * taperN * nearOn;
                if (rim > o.WarmFront) o.WarmFront = rim;
            }

            // ---- the head about the low C
            double hx = x - s.Cx, hy = y - s.Cy;
            double hr = DMath.Sqrt(hx * hx + hy * hy);
            double headOn = s.HeadOnly ? 1.0 : (s.GM + s.GO + s.GD);
            if (headOn > 0.0 && hr < s.Rh + 3.0 * (0.25 * s.Rh + minW))
            {
                if (warpTier)
                {
                    // WARP TIER ONLY: the stamped log-spiral arm and the dry spiral [OLD ST 499-524]
                    double psi = DMath.Atan2(hy, hx);
                    double arm = LogSpiral(hr, psi, s.Rh, s.K, s.Phi0, s.PhiMax, minW) * headOn;
                    if (arm > 0.0) Slab(ref o, s.Amp * arm, 0.05, 1.0, zL, zM, zH);
                    if (s.PhiMax > DMath.Pi)
                    {
                        double dryArm = LogSpiral(hr, psi, s.Rh * DMath.Exp(-s.K * DMath.Pi), s.K, s.Phi0, s.PhiMax - DMath.Pi, 4.0 * minW) * headOn * 0.9;
                        if (dryArm > o.Descent) o.Descent = dryArm;
                    }
                }
                else
                {
                    // FULL CLASSES: one broad head ascent (P2 142/175; the arms come from P19's winding) [Claude: Gaussian of 0.6 Rh]
                    double g = hr / (0.6 * s.Rh);
                    double head = DMath.Exp(-g * g) * headOn;
                    if (head > 1e-4) Slab(ref o, s.Amp * head, 0.05, 1.0, zL, zM, zH);
                }
            }

            // ---- Shapiro-Keyser: the bent-back warm front around the low and the warm seclusion [NEW, Claude]: an arc of ascent at 0.7 Rh about C,
            // from the triple point's side counter-clockwise (cyclonic in the frame) over GB x 1.5 pi, closed to 2 pi by the seclusion;
            // inside the closed ring a warm, descending core (0.6 GS)
            if (s.ShapiroKeyser && (s.GB > 0.0 || s.GS > 0.0))
            {
                double rb = 0.7 * s.Rh, wb = DMath.Max(0.12 * L, minW);
                double dr = (hr - rb) / wb;
                if (dr * dr < 16.0)
                {
                    double start = DMath.Atan2(-s.Cy, -s.Cx);
                    double ext = DMath.Min(DMath.TwoPi, s.GB * 1.5 * DMath.Pi + s.GS * 0.5 * DMath.Pi);
                    double phi = DMath.Atan2(hy, hx) - start;
                    phi -= DMath.TwoPi * DMath.Floor(phi / DMath.TwoPi);
                    double arc = DMath.SmoothStep(0.0, 0.3, phi) * (1.0 - DMath.SmoothStep(ext - 0.5, ext, phi));
                    double a = 0.8 * s.Amp * DMath.Exp(-dr * dr) * arc * fade;
                    if (a > 0.0) Slab(ref o, a, 0.05, 0.8, zL, zM, zH);
                }
                if (s.GS > 0.0)
                {
                    double core = 1.0 - DMath.SmoothStep(0.25 * rb, 0.5 * rb, hr);
                    double ds = 0.6 * s.GS * core;
                    if (ds > o.Descent) o.Descent = ds;
                }
            }

            // ---- the broad weak ascent [OLD ST 526-535 as a SHAPE; P19 round 2 mass-balance fix; D-P18-2]: the old envelope was a CLOUD-amount
            // shape (Gaussian of radius 2.5 L at 1.6 x Amp, max-combined); read as w it made ~90 % of the planet rise (P19-CHECK 3). As w it is
            // a pair: an ascent core of radius EnvelopeCoreL L and a compensating ring of radius EnvelopeRingL L, faded to 0 over 3-4 L
            // (inside the cull), SUMMED (signed). Its integral over the SPHERE is exactly 0 (the system's own mass compensation): the ring's
            // weight EnvRing and the amplitude EnvAmp (share x Amp x presence x the subtropical cut, all taken at the triple point) are
            // per-template constants (SetEnvelope), so no factor that varies over the footprint breaks the balance.
            // GENERATOR-DESIGN 5.1 (C): at the mid / high levels the ring is dropped and the core's ascent joins the template's own integral,
            // returned by the compensation below; level 0 keeps the pair (its ascent stays with the cell-wide balance)
            if (s.EnvAmp > 0.0)
            {
                o.EnvLow += s.EnvAmp * EnvelopeShape(s, rho) * Window(0.05, 0.7, zL);
                double core = s.EnvAmp * EnvelopeCore(s, rho);
                o.EnvMid += core * Window(0.05, 0.7, zM);
                o.EnvHigh += core * Window(0.05, 0.7, zH);
            }

            // ---- GENERATOR-DESIGN 5.1 (C): the template's compensating descent in its cold sector and dry intrusion (summed)
            if (s.CompMid > 0.0 || s.CompHigh > 0.0)
            {
                double csh = CompShape(s, x, y, rho, n);
                o.CompMid += s.CompMid * csh;
                o.CompHigh += s.CompHigh * csh;
            }

            // ---- dry slot [OLD ST 537-555]
            if (!s.HeadOnly && (s.GM + s.GO + s.GD) > 0.0)
            {
                double al = (x * s.DsAx + y * s.DsAy) / L;
                if (al > 0.0 && al < 1.1)
                {
                    double perpM = DMath.Abs(-x * s.DsAy + y * s.DsAx - 0.3 * s.Hs * al * al * L);
                    double hwM = (0.08 + 0.3 * DMath.Sqrt(al)) * L, eD = DMath.Max(0.5 * hwM, 2.0 * minW);
                    double eA = DMath.Max(0.2, 2.0 * minW / L);
                    double ds = (1.0 - DMath.SmoothStep(hwM - eD, hwM, perpM)) * DMath.SmoothStep(0.0, eA, al) * (1.0 - DMath.SmoothStep(1.1 - eA, 1.1, al))
                                * (s.GM + s.GO + s.GD) * 0.95;
                    if (ds > o.Descent) o.Descent = ds;
                }
            }

            // ---- the warm-conveyor mask (GEN-1 item 1)
            {
                double ms = WcbMask(s, rho, n, dc);
                if (ms > o.Ms) o.Ms = ms;
            }

            // ---- warm and cold sector [OLD ST 557-573]
            double env15 = DMath.Exp(-(rho * rho) / (2.25 * L * L));
            double ws = s.HeadOnly ? 0.0 : DMath.SmoothStep(0.0, s.Wc, n) * DMath.SmoothStep(0.0, DMath.Max(0.35 * s.Ds, 3.0 * minW), -dc) * env15 * fade;
            if (ws > 0.0)
            {
                Slab(ref o, 0.3 * s.Omega * ws, 0.0, 0.12, zL, zM, zH);
                double dAloft = 0.5 * ws;
                if (dAloft > o.DryMid) o.DryMid = dAloft;
                if (dAloft > o.DryHigh) o.DryHigh = dAloft;
            }
            double cs = s.HeadOnly ? 0.0 : DMath.SmoothStep(-2.0 * s.Wc, -6.0 * s.Wc, n) * DMath.Exp(-(rho * rho) / (4.0 * L * L)) * (s.GM + s.GO + s.GD);
            if (cs > o.ColdSector) o.ColdSector = cs;
            if (0.3 * cs > o.DryMid) o.DryMid = 0.3 * cs;
            if (0.3 * cs > o.DryHigh) o.DryHigh = 0.3 * cs;

            // ---- temperature anomaly [OLD ST 597-606]
            if (!s.HeadOnly)
            {
                double wsT = 0.5 * (1.0 + DMath.Tanh(n / s.Wc)) * 0.5 * (1.0 + DMath.Tanh(-d / (0.15 * s.Ds)));
                o.TAnom += 0.6 * s.Bk * DMath.Exp(-(rho * rho) / (4.0 * L * L)) * (wsT - s.WsMean) * fade;
            }
        }

        // THE WARM-CONVEYOR MASK (GENERATOR-DESIGN 5.1 REV 5 (M), owner D-GF-64): per template, in its frame,
        //   P   = (1 - ss(2.5 L, 3.5 L, rho_T)) (1 - ss(0.85 CullRho, CullRho, rho_T)) fade (HeadOnly ? 0 : 1)
        //   S_w = ss(0, max(0.35 Ds, 3 minW), -dc)            (the warm-front side, as ws)
        //   M_s = ss(-0.5 Wc - eT, 0, n) S_w P                (the warm sector AND the band core: the subsidence terms)
        // The plateau covers the measured warm-sector path distances (1.4-2.5 L from C, step 0); CullRho >= 4 L, so both tapers end inside
        // the cull. Skeleton.Sample applies it x X(lat) = c0 + c3 (rev 7b). Rev 5's balance mask M_b is gone: the cell-wide balance spreads
        // its remainder by the raw w's descent weight alone (rev 7, GEN1-ITEM1-REV7.md). The four copies (PackedSkeleton, RdfSkeleton.cginc,
        // I1Regime.cginc) read the same constants (P19's define test).
        internal const double WcbPlateauInL = 2.5, WcbPlateauOutL = 3.5, WcbCullTaper = 0.85;

        internal static double WcbMask(in CycloneTemplate s, double rho, double n, double dc)
        {
            if (s.HeadOnly || !s.Valid) return 0.0;
            double cull = CullRho(s);
            double p = (1.0 - DMath.SmoothStep(WcbPlateauInL * s.L, WcbPlateauOutL * s.L, rho)) * (1.0 - DMath.SmoothStep(WcbCullTaper * cull, cull, rho)) * (1.0 - s.GD);
            if (!(p > 0.0)) return 0.0;
            double sw = DMath.SmoothStep(0.0, DMath.Max(0.35 * s.Ds, 3.0 * s.MinW), -dc);
            if (!(sw > 0.0)) return 0.0;
            double eT = DMath.Max(0.5 * s.Wc, s.MinW);
            return DMath.SmoothStep(-0.5 * s.Wc - eT, 0.0, n) * sw * p;
        }

        // the mask at a place, max over the snapshot's templates (Skeleton.Renormalise's quadratures; without X(lat))
        internal static double MaskAt(CycloneTemplate[] t, double latRad, double lonRad)
        {
            double ms = 0.0;
            if (t == null) return 0.0;
            double sinLat = DMath.Sin(latRad), cosLat = DMath.Cos(latRad);
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i].HeadOnly || !InReach(t[i], sinLat, cosLat, lonRad)) continue;
                CycloneTemplate s = t[i];
                double x, y, rho, bf, gamma;
                Frame(s, sinLat, cosLat, lonRad, out x, out y, out rho, out bf, out gamma);
                if (rho > CullRho(s)) continue;
                double along = -x * s.SinTc - y * s.CosTc, n = x * s.CosTc - y * s.SinTc - s.Kappa * along * along;
                double xw = x * s.SinTw + y * s.CosTw, d = -x * s.CosTw + y * s.SinTw;
                double dc = d - 0.25 * (xw - 0.45 * s.Lw) * (xw - 0.45 * s.Lw) / s.L;
                double a = WcbMask(s, rho, n, dc);
                if (a > ms) ms = a;
            }
            return ms;
        }

        // THE LINE TROUGH ON THE COLD-FRONT BAND (GENERATOR-DESIGN 5.1 (D) [CLAUDE]): a compact Gaussian in the band normal n of width Wc,
        // tapered along the band like the slab, amplitude LineTroughPAmp x PAmp x (1 - GD). Its geostrophic wind runs front-parallel on both
        // sides of the band. p = A g(e) tau(a), e = n^2 / Wc^2, n = nRaw - Kappa a^2 (a: along): grad n = e_c - 2 Kappa a d_c, |grad n|^2 =
        // 1 + 4 Kappa^2 a^2, Lap n = -2 Kappa; Lap p = A (tau (g'' |grad e|^2 + g' Lap e) + 2 g' tau' grad e . grad a + g tau''). The frame
        // point (xs, y) already carries the level's westward tilt.
        internal const double LineTroughPAmp = -0.3;

        // TEST-ONLY SWITCH: the raster fallback of GENERATOR-DESIGN 5.1 (D) ("if G-TEST-C finds raster > 1.99 ms with the fourth bump, the line
        // trough REPLACES the post-frontal ridge"). 1 = the product (ridge kept), 0 = the fallback (no ridge bump; same bump count as before
        // item 1). Set only by the environment variable REDEF_GEN1_RIDGE_FALLBACK=1 of a measurement process (GenLookExplore, P18 / P20 tests,
        // the WeatherPlayer's gen-gpu-parity); never by the game. The GPU twins read it from the body constants (RdfPack.Body c[28]).
        internal static readonly double PostFrontalRidgeShare =
            Environment.GetEnvironmentVariable("REDEF_GEN1_RIDGE_FALLBACK") == "1" ? 0.0 : 1.0;

        // smoothstep and its first two derivatives in x
        private static double SmoothD(double a, double b, double x, out double d1, out double d2)
        {
            double h = b - a, t = (x - a) / h;
            if (t <= 0.0 || t >= 1.0)
            {
                d1 = d2 = 0.0;
                return t <= 0.0 ? 0.0 : 1.0;
            }
            d1 = 6.0 * t * (1.0 - t) / h;
            d2 = (6.0 - 12.0 * t) / (h * h);
            return t * t * (3.0 - 2.0 * t);
        }

        internal static void LineTrough(in CycloneTemplate s, double xs, double y, double amp, ref double p, ref double gx, ref double gy, ref double lap)
        {
            double dcx = -s.SinTc, dcy = -s.CosTc, ecx = s.CosTc, ecy = -s.SinTc;
            double a = xs * dcx + y * dcy;
            if (!(a > -0.05 * s.Lc && a < s.Lc)) return;
            double n = xs * ecx + y * ecy - s.Kappa * a * a;
            double w2 = s.Wc * s.Wc;
            double e = n * n / w2;
            if (e >= BumpCut) return;
            double g, g1, g2;
            CompactGauss(e, BumpCut, out g, out g1, out g2);
            double s1d1, s1d2, s2d1, s2d2;
            double s1 = SmoothD(-0.05 * s.Lc, 0.15 * s.Lc, a, out s1d1, out s1d2);
            double s2 = SmoothD(0.85 * s.Lc, s.Lc, a, out s2d1, out s2d2);
            double tau = s1 * (1.0 - s2), tau1 = s1d1 * (1.0 - s2) - s1 * s2d1, tau2 = s1d2 * (1.0 - s2) - 2.0 * s1d1 * s2d1 - s1 * s2d2;
            double nx = ecx - 2.0 * s.Kappa * a * dcx, ny = ecy - 2.0 * s.Kappa * a * dcy;
            double ex = 2.0 * n * nx / w2, ey = 2.0 * n * ny / w2;
            double gn2 = 1.0 + 4.0 * s.Kappa * s.Kappa * a * a;
            double lapE = 2.0 * (gn2 - 2.0 * s.Kappa * n) / w2;
            double eDotA = -4.0 * n * s.Kappa * a / w2;
            p += amp * g * tau;
            gx += amp * (g1 * tau * ex + g * tau1 * dcx);
            gy += amp * (g1 * tau * ey + g * tau1 * dcy);
            lap += amp * (tau * (g2 * (ex * ex + ey * ey) + g1 * lapE) + 2.0 * g1 * tau1 * eDotA + g * tau2);
        }

        // the line trough's part of Pressure alone (diagnostics: its Ekman share, D-GF-70 (2)), with the fronts' clip like Pressure
        private static bool TroughPressure(in CycloneTemplate s, double sinLat, double cosLat, double lonRad, double shiftM, out double p,
            out double dpdE, out double dpdN, out double lap)
        {
            p = dpdE = dpdN = lap = 0.0;
            double x, y, rho, bf, gamma;
            Frame(s, sinLat, cosLat, lonRad, out x, out y, out rho, out bf, out gamma);
            if (rho > CullRho(s) || s.HeadOnly) return false;
            double pt = 0.0, gx = 0.0, gy = 0.0, lapt = 0.0, de, dn;
            LineTrough(s, x + shiftM, y, LineTroughPAmp * s.PAmp * (1.0 - s.GD), ref pt, ref gx, ref gy, ref lapt);
            FrameToEastNorth(s, rho, bf, gamma, gx, gy, out de, out dn);
            AddClipped(s, sinLat, cosLat, pt, de, dn, lapt, ref p, ref dpdE, ref dpdN, ref lap);
            return true;
        }

        // a frame gradient (Pa per body metre, frame x / y) -> east / north [OLD ST 585-596]; 0 within 1 m of T
        private static void FrameToEastNorth(in CycloneTemplate s, double rho, double bf, double gamma, double gx, double gy, out double dpdE,
            out double dpdN)
        {
            dpdE = dpdN = 0.0;
            if (!(rho > 1.0)) return;
            double sbf = DMath.Sin(bf), cbf = DMath.Cos(bf);
            double dRho = gx * sbf + gy * cbf;
            double dBeta = s.Hs * rho * (gx * cbf - gy * sbf);
            double c = rho / s.RadiusM;
            double tang = dBeta / (s.RadiusM * DMath.Max(DMath.Sin(c), 1e-9));
            double sg = DMath.Sin(gamma), cg = DMath.Cos(gamma);
            dpdE = dRho * sg + tang * cg;
            dpdN = dRho * cg - tang * sg;
        }

        // THE LINE TROUGH UNDER THE FRONTS' CLIP (D-GF-134; SURFACE-WIND-CHECK spec 4): the trough (pt, its east / north gradient and Laplacian)
        // times c = SmoothStep(ClipLat - ClipFade, ClipLat, Hs lat) at the place, as Evaluate clips the fronts (same latitude, same edges). c
        // depends on the latitude only: grad c = (0, Hs c' / R) north, Lap c = (c'' - tan(lat) Hs c') / R^2; the product rule gives
        // grad(c pt) = c grad pt + pt grad c and Lap(c pt) = c Lap pt + 2 grad c . grad pt + pt Lap c (Ekman reads the Laplacian)
        private static void AddClipped(in CycloneTemplate s, double sinLat, double cosLat, double pt, double de, double dn, double lapt, ref double p,
            ref double dpdE, ref double dpdN, ref double lap)
        {
            double c1, c2;
            double c = SmoothD(s.ClipLat - ClipFade, s.ClipLat, s.Hs * DMath.Atan2(sinLat, cosLat), out c1, out c2);
            double R = s.RadiusM;
            double cy = s.Hs * c1 / R, clap = (c2 - sinLat / cosLat * s.Hs * c1) / (R * R);
            p += c * pt;
            dpdE += c * de;
            dpdN += c * dn + pt * cy;
            lap += c * lapt + 2.0 * cy * dn + pt * clap;
        }

        // THE ENVELOPE PAIR'S SHAPE at the arc distance rho (body m) from T: (core - EnvRing x ring) x the 3-4 L fade
        internal static double EnvelopeShape(in CycloneTemplate s, double rho)
        {
            double a = s.EnvelopeCoreL * s.L, b = s.EnvelopeRingL * s.L;
            double r2 = rho * rho;
            return (DMath.Exp(-r2 / (a * a)) - s.EnvRing * DMath.Exp(-r2 / (b * b))) * (1.0 - DMath.SmoothStep(3.0 * s.L, 4.0 * s.L, rho));
        }

        // the envelope's core alone (the mid / high levels, GENERATOR-DESIGN 5.1 (C): the ring is dropped there)
        internal static double EnvelopeCore(in CycloneTemplate s, double rho)
        {
            double a = s.EnvelopeCoreL * s.L;
            return DMath.Exp(-rho * rho / (a * a)) * (1.0 - DMath.SmoothStep(3.0 * s.L, 4.0 * s.L, rho));
        }

        // THE COMPENSATION'S SHAPE (GENERATOR-DESIGN 5.1 (C): "compensated inside the template by descent in its cold sector and dry intrusion
        // (ColdSector, Descent shapes; Browning 1997 [V])"): the max of the cold-sector shape (Evaluate's cs) and the dry slot's tongue (Evaluate's
        // dry slot), both as GEOMETRY without their stage weights (the stage weights sit in the ascent integral, so a wave-stage template's
        // band is returned too), faded to 0 over 3-4 L like the envelope (inside the cull, CullRho >= 4 L). 0..1.
        internal static double CompShape(in CycloneTemplate s, double x, double y, double rho, double n)
        {
            double L = s.L;
            if (!(rho < 4.0 * L)) return 0.0;
            double v = DMath.SmoothStep(-2.0 * s.Wc, -6.0 * s.Wc, n) * DMath.Exp(-(rho * rho) / (4.0 * L * L));
            double al = (x * s.DsAx + y * s.DsAy) / L;
            if (al > 0.0 && al < 1.1)
            {
                double perpM = DMath.Abs(-x * s.DsAy + y * s.DsAx - 0.3 * s.Hs * al * al * L);
                double hwM = (0.08 + 0.3 * DMath.Sqrt(al)) * L, eD = DMath.Max(0.5 * hwM, 2.0 * s.MinW);
                double eA = DMath.Max(0.2, 2.0 * s.MinW / L);
                double dsg = (1.0 - DMath.SmoothStep(hwM - eD, hwM, perpM)) * DMath.SmoothStep(0.0, eA, al) * (1.0 - DMath.SmoothStep(1.1 - eA, 1.1, al));
                if (dsg > v) v = dsg;
            }
            return v * (1.0 - DMath.SmoothStep(3.0 * L, 4.0 * L, rho));
        }

        // the latitude (rad) of a frame point (FrameToLatLon's latitude alone)
        private static double FrameLat(in CycloneTemplate s, double x, double y)
        {
            double bf = DMath.Atan2(x, y) - s.Rot;
            double b = s.Hs > 0 ? bf : DMath.Pi - bf;
            double c = DMath.Sqrt(x * x + y * y) / s.RadiusM;
            return DMath.Asin(DMath.Clamp(s.SinLatT * DMath.Cos(c) + s.CosLatT * DMath.Sin(c) * DMath.Cos(b), -1.0, 1.0));
        }

        // the sphere's area element against the frame's plane one at frame radius rho: R sin(rho / R) / rho
        private static double AreaJ(in CycloneTemplate s, double rho)
        {
            double c = rho / s.RadiusM;
            return c > 1e-9 ? DMath.Sin(c) / c : 1.0;
        }

        // THE PER-TEMPLATE COMPENSATION (GENERATOR-DESIGN 5.1 medium (C), rev 5 K3 "(C) returns ONLY the template's own ascent: slab including
        // WBandE, shield, head / arc, envelope core"; rev 7 replaces the 0.6 mask guard, PATCH-AUDIT C1). Per level (mid zM, high zH): the
        // template's ascent integral over the SPHERE (m/s ref x m^2), PER PART as 5.1 specifies (not on a coarse grid):
        //   band   WBandE Amp (1 - GD) x closed-form cross profile (0.75 Wc + (eL + eT) / 2; n = nRaw - Kappa a^2 has Jacobian 1) x a 1-D
        //          quadrature along the band (CompAlongNodes) of taper x fracture x clip(latitude) x Window(0.05, tBand, z) x the sphere factor
        //          (the high level's top floored, HighBandTop, 5.1 (F));
        //   shield WFrontE x a 2-D quadrature in its own (xw, d) frame (CompShieldNodes^2; the rim's curvature and the edge make it
        //          non-separable) with the clip and the sphere factor per node;
        //   head   WFrontE Amp headOn x pi (0.6 Rh)^2 Window(0.05, 1, z) (closed form, sphere factor at C);
        //   arc    WFrontE 0.8 Amp (1 - GD) Window(0.05, 0.8, z) x wb sqrt(pi) x a 1-D quadrature of the arc over its angle (CompArcNodes);
        //   core   WFrontE EnvAmp Window(0.05, 0.7, z) x the core's sphere integral (Simpson, EnvelopeNodes);
        // the warm sector's slab [0, 0.12] has no mid / high part. The parts are summed (Sample max-combines overlapping slabs; the overlap's
        // excess and the (1 - M_s) cut return through the cell-wide balance, which closes any field). The descent is CompMid / CompHigh x
        // CompShape with Comp = integral / the shape's sphere integral (polar quadrature CompRadii x CompAzimuths about T). Pure; once per
        // template build (the catalogue, after ChainFamily and SetEnvelope).
        internal const int CompAlongNodes = 96, CompShieldNodes = 32, CompArcNodes = 64, CompRadii = 32, CompAzimuths = 64;

        internal static void SetCompensation(ref CycloneTemplate s, DynamicsReferenceTable table, double zM, double zH)
        {
            s.CompMid = s.CompHigh = 0.0;
            if (!s.Valid) return;
            double L = s.L, R = s.RadiusM, minW = s.MinW;
            // the shape's sphere integral
            double top = DMath.Min(4.0 * L, DMath.Pi * R), dr = top / CompRadii, dt = DMath.TwoPi / CompAzimuths, shape = 0.0;
            for (int ir = 0; ir < CompRadii; ir++)
            {
                double rho = (ir + 0.5) * dr, wr = dr * dt * R * DMath.Sin(rho / R);
                for (int ia = 0; ia < CompAzimuths; ia++)
                {
                    double th = (ia + 0.5) * dt, x = rho * DMath.Sin(th), y = rho * DMath.Cos(th);
                    shape += wr * CompShape(s, x, y, rho, FrontNormal(s, x, y));
                }
            }
            if (!(shape > 0.0)) return;
            double fade = 1.0 - s.GD;
            double mid = 0.0, high = 0.0;
            // ---- the band
            if (!s.HeadOnly && fade > 0.0)
            {
                double eL = DMath.Max(0.25 * s.Wc, minW), eT = DMath.Max(0.5 * s.Wc, minW);
                double across = 0.75 * s.Wc + 0.5 * (eL + eT);
                double a0 = -0.05 * s.Lc, da = (1.05 * s.Lc) / CompAlongNodes;
                double dcx = -s.SinTc, dcy = -s.CosTc, ecx = s.CosTc, ecy = -s.SinTc;
                double sm = 0.0, sh = 0.0;
                for (int i = 0; i < CompAlongNodes; i++)
                {
                    double a = a0 + (i + 0.5) * da;
                    double taper = DMath.SmoothStep(-0.05 * s.Lc, 0.15 * s.Lc, a) * (1.0 - DMath.SmoothStep(0.85 * s.Lc, s.Lc, a));
                    if (!(taper > 0.0)) continue;
                    double fracture = 1.0;
                    if (s.ShapiroKeyser && s.GF > 0.0)
                    {
                        double fa = a / (0.6 * L);
                        fracture = 1.0 - 0.9 * s.GF * DMath.Exp(-fa * fa);
                    }
                    double nRaw = s.Kappa * a * a, x = a * dcx + nRaw * ecx, y = a * dcy + nRaw * ecy;
                    double rho = DMath.Sqrt(x * x + y * y);
                    double clip = DMath.SmoothStep(s.ClipLat - ClipFade, s.ClipLat, s.Hs * FrameLat(s, x, y));
                    double tBand = 1.0 - 0.6 * DMath.Clamp(a / s.Lc, 0.0, 1.0);
                    double v = taper * fracture * clip * AreaJ(s, rho) * da;
                    sm += v * Window(0.05, tBand, zM);
                    sh += v * Window(0.05, HighBandTop(tBand), zH);
                }
                double k = table.WBandE * s.Amp * fade * across;
                mid += k * sm;
                high += k * sh;
            }
            // ---- the warm-front shield
            if (!s.HeadOnly && fade > 0.0)
            {
                double dwx = s.SinTw, dwy = s.CosTw, ewx = -s.CosTw, ewy = s.SinTw;
                double xw0 = -0.35 * L, xw1 = s.Lw + 0.2 * L, d0 = -(0.35 * s.Ds + 2.0 * minW), d1 = s.Ds * (1.0 + s.C) + minW;
                double dx = (xw1 - xw0) / CompShieldNodes, dd = (d1 - d0) / CompShieldNodes;
                double sm = 0.0, sh = 0.0;
                for (int i = 0; i < CompShieldNodes; i++)
                {
                    double xw = xw0 + (i + 0.5) * dx;
                    double q = (xw - s.X0) / s.Lw;
                    double edge = s.Ds * (1.0 + s.C * (1.0 - q * q));
                    double ax0 = (xw - 0.45 * s.Lw) / (0.62 * s.Lw);
                    edge *= 1.0 - 0.45 * DMath.Min(1.0, ax0 * ax0);
                    if (edge < 0.3 * s.Ds) edge = 0.3 * s.Ds;
                    double e = minW / edge, eRim = DMath.Max(0.2, e);
                    for (int j = 0; j < CompShieldNodes; j++)
                    {
                        double d = d0 + (j + 0.5) * dd;
                        double dc = d - 0.25 * (xw - 0.45 * s.Lw) * (xw - 0.45 * s.Lw) / L;
                        double rel = d / edge, relRim = dc / edge;
                        double hwA = 0.62 * s.Lw * (1.0 - 0.45 * rel * rel);
                        double ax = (xw - 0.45 * s.Lw) / hwA;
                        double taper = ax < 0.0 ? 1.0 - DMath.SmoothStep(0.35, 1.0, -ax) : 1.0 - DMath.SmoothStep(0.15, 1.0, ax);
                        double a = DMath.SmoothStep(0.02 - eRim, 0.02, relRim) * (1.0 - DMath.SmoothStep(1.0 - e, 1.0, rel)) * taper;
                        if (!(a > 0.0)) continue;
                        double x = xw * dwx + d * ewx, y = xw * dwy + d * ewy;
                        double rho = DMath.Sqrt(x * x + y * y);
                        double clip = DMath.SmoothStep(s.ClipLat - ClipFade, s.ClipLat, s.Hs * FrameLat(s, x, y));
                        double v = a * clip * AreaJ(s, rho) * dx * dd;
                        double b = 0.75 * DMath.Clamp(rel, 0.0, 1.0);
                        sm += v * Window(b, 1.0, zM);
                        sh += v * Window(b, 1.0, zH);
                    }
                }
                double k = table.WFrontE * s.Amp * fade;
                mid += k * sm;
                high += k * sh;
            }
            // ---- the head
            {
                double headOn = s.HeadOnly ? 1.0 : (s.GM + s.GO + s.GD);
                if (headOn > 0.0)
                {
                    double r6 = 0.6 * s.Rh;
                    double v = table.WFrontE * s.Amp * headOn * DMath.Pi * r6 * r6 * AreaJ(s, DMath.Sqrt(s.Cx * s.Cx + s.Cy * s.Cy));
                    mid += v * Window(0.05, 1.0, zM);
                    high += v * Window(0.05, 1.0, zH);
                }
            }
            // ---- the Shapiro-Keyser arc
            if (s.ShapiroKeyser && (s.GB > 0.0 || s.GS > 0.0) && fade > 0.0)
            {
                double rb = 0.7 * s.Rh, wb = DMath.Max(0.12 * L, minW);
                double start = DMath.Atan2(-s.Cy, -s.Cx);
                double ext = DMath.Min(DMath.TwoPi, s.GB * 1.5 * DMath.Pi + s.GS * 0.5 * DMath.Pi);
                double dp = DMath.TwoPi / CompArcNodes, sum = 0.0;
                for (int i = 0; i < CompArcNodes; i++)
                {
                    double phi = (i + 0.5) * dp;
                    double arc = DMath.SmoothStep(0.0, 0.3, phi) * (1.0 - DMath.SmoothStep(ext - 0.5, ext, phi));
                    if (!(arc > 0.0)) continue;
                    double x = s.Cx + rb * DMath.Cos(start + phi), y = s.Cy + rb * DMath.Sin(start + phi);
                    sum += arc * rb * AreaJ(s, DMath.Sqrt(x * x + y * y)) * dp;
                }
                double v = table.WFrontE * 0.8 * s.Amp * fade * wb * DMath.Sqrt(DMath.Pi) * sum;
                mid += v * Window(0.05, 0.8, zM);
                high += v * Window(0.05, 0.8, zH);
            }
            // ---- the envelope's core
            if (s.EnvAmp > 0.0)
            {
                double topE = DMath.Min(4.0 * L, DMath.Pi * R), h = topE / EnvelopeNodes, ic = 0.0;
                for (int i = 0; i <= EnvelopeNodes; i++)
                {
                    double rho = i * h;
                    double wgt = (i == 0 || i == EnvelopeNodes ? 1.0 : (i % 2 == 1 ? 4.0 : 2.0)) * DMath.Sin(rho / R);
                    ic += wgt * EnvelopeCore(s, rho);
                }
                double v = table.WFrontE * s.EnvAmp * ic * h / 3.0 * DMath.TwoPi * R;
                mid += v * Window(0.05, 0.7, zM);
                high += v * Window(0.05, 0.7, zH);
            }
            s.CompMid = mid / shape;
            s.CompHigh = high / shape;
        }

        // THE ENVELOPE PAIR'S CONSTANTS (D-P18-2; the catalogue calls it once per template with the subtropical descent share at T):
        // EnvRing = I_core / I_ring, I = integral over the spherical cap of exp(-rho^2 / r^2) x fade(rho) x 2 pi R sin(rho / R) d rho
        // (Simpson, EnvelopeNodes intervals, the fade's knee at 3 L on a node), so the pair's integral over the sphere is 0 (the plane
        // form's a^2 / b^2 leaves +16-25 % net ascent on Kerbin's sphere with the fade, P18-FIX-CHECK 1a); EnvAmp = EnvelopeShare x Amp x
        // max(head presence, front presence at T) x (1 - the subtropical cut at T).
        internal const int EnvelopeNodes = 128;

        internal static void SetEnvelope(ref CycloneTemplate s, double cutAtT)
        {
            s.EnvAmp = 0.0;
            s.EnvRing = 0.0;
            if (!s.Valid) return;
            double L = s.L, R = s.RadiusM;
            double a = s.EnvelopeCoreL * L, b = s.EnvelopeRingL * L;
            double top = DMath.Min(4.0 * L, DMath.Pi * R), h = top / EnvelopeNodes;
            double ic = 0.0, ir = 0.0;
            for (int i = 0; i <= EnvelopeNodes; i++)
            {
                double rho = i * h;
                double wgt = (i == 0 || i == EnvelopeNodes ? 1.0 : (i % 2 == 1 ? 4.0 : 2.0)) * DMath.Sin(rho / R) * (1.0 - DMath.SmoothStep(3.0 * L, 4.0 * L, rho));
                ic += wgt * DMath.Exp(-rho * rho / (a * a));
                ir += wgt * DMath.Exp(-rho * rho / (b * b));
            }
            s.EnvRing = ir > 0.0 ? ic / ir : 0.0;
            double headOn = s.HeadOnly ? 1.0 : (s.GM + s.GO + s.GD);
            double clip = DMath.SmoothStep(s.ClipLat - ClipFade, s.ClipLat, s.Hs * s.LatT);
            double frontsOn = s.HeadOnly ? 0.0 : (1.0 - s.GD) * clip;
            double cut = cutAtT < 0.0 ? 0.0 : (cutAtT > 1.0 ? 1.0 : cutAtT);
            s.EnvAmp = s.EnvelopeShare * s.Amp * DMath.Max(headOn, frontsOn) * (1.0 - cut);
        }

        // Gaussian bump amp exp(-|p - q|^2 / w^2): value, frame gradient and frame Laplacian [OLD ST 372-381 + Laplacian, NEW for Ekman]
        // P19 round 2 (smooth wind): the bump is COMPACT and C1, g(e) = exp(-e) - exp(-Ec) (1 + Ec - e) for e < Ec, 0 beyond (g(Ec) = 0,
        // g'(Ec) = 0), Ec = BumpCut = 6.25 (2.5 widths), so its support ends inside the template's cull (CullRho >= 4 L, the westward tilt
        // 0.3 L included) and the old hard cuts (e > 16 here, CullRho in Pressure: e ~ 9 for the ridge) left no step in the wind.
        internal const double BumpCut = 6.25;

        internal static void CompactGauss(double e, double ec, out double g, out double g1, out double g2)
        {
            if (e >= ec)
            {
                g = g1 = g2 = 0.0;
                return;
            }
            double ex = DMath.Exp(-e), ee = DMath.Exp(-ec);
            g = ex - ee * (1.0 + ec - e);
            g1 = ee - ex;
            g2 = ex;
        }

        private static void Bump(double x, double y, double qx, double qy, double w, double amp, ref double p, ref double gx, ref double gy, ref double lap)
        {
            double dx = x - qx, dy = y - qy;
            double w2 = w * w;
            double e = (dx * dx + dy * dy) / w2;
            if (e >= BumpCut) return;
            double g, g1, g2;
            CompactGauss(e, BumpCut, out g, out g1, out g2);
            p += amp * g;
            gx += amp * g1 * 2.0 * dx / w2;
            gy += amp * g1 * 2.0 * dy / w2;
            lap += amp * (g2 * 4.0 * e / w2 + g1 * 4.0 / w2);
        }

        // THE TEMPLATE'S PRESSURE (Pa, reference amplitudes) at a place [OLD ST 575-596]: the low at C, the ridge east of T, the post-frontal
        // RIDGE 0.8 L behind the band (+0.4 PAmp; the old comment's "trough behind the band" was wrong, GENERATOR-DESIGN R4: it is kept as the
        // real post-frontal ridge) and the line trough on the band (LineTrough, GEN-1 item 1); shiftM moves the whole pattern WEST by shiftM (body metres, frame x) for the PV-blob flow's westward tilt with height
        // [NEW]. Out: anomaly, gradient (Pa per body metre, east and north) and Laplacian (Pa per body metre^2). Returns false out of reach.
        internal static bool Pressure(in CycloneTemplate s, double sinLat, double cosLat, double lonRad, double shiftM, out double p,
            out double dpdE, out double dpdN, out double lap, bool troughOnly = false)
        {
            p = dpdE = dpdN = lap = 0.0;
            if (!InReach(s, sinLat, cosLat, lonRad)) return false;
            if (troughOnly) return TroughPressure(s, sinLat, cosLat, lonRad, shiftM, out p, out dpdE, out dpdN, out lap);
            double x, y, rho, bf, gamma;
            Frame(s, sinLat, cosLat, lonRad, out x, out y, out rho, out bf, out gamma);
            double L = s.L;
            if (rho > CullRho(s)) return false;
            double xs = x + shiftM;
            double gx = 0.0, gy = 0.0;
            Bump(xs, y, s.Cx, s.Cy, 0.6 * L, -s.PAmp, ref p, ref gx, ref gy, ref lap);
            double pt = 0.0, gxt = 0.0, gyt = 0.0, lapt = 0.0;
            if (!s.HeadOnly)
            {
                Bump(xs, y, 1.6 * L, 0.0, 0.8 * L, 0.6 * s.PAmp, ref p, ref gx, ref gy, ref lap);
                double dcx = -s.SinTc, dcy = -s.CosTc, ecx = s.CosTc, ecy = -s.SinTc;
                double bx = 0.5 * s.Lc * dcx - 0.8 * L * ecx, by = 0.5 * s.Lc * dcy - 0.8 * L * ecy;
                if (PostFrontalRidgeShare > 0.0) Bump(xs, y, bx, by, 0.6 * L, 0.4 * s.PAmp * PostFrontalRidgeShare, ref p, ref gx, ref gy, ref lap);
                LineTrough(s, xs, y, LineTroughPAmp * s.PAmp * (1.0 - s.GD), ref pt, ref gxt, ref gyt, ref lapt);
            }
            FrameToEastNorth(s, rho, bf, gamma, gx, gy, out dpdE, out dpdN);
            if (!s.HeadOnly)
            {
                double de, dn;
                FrameToEastNorth(s, rho, bf, gamma, gxt, gyt, out de, out dn);
                AddClipped(s, sinLat, cosLat, pt, de, dn, lapt, ref p, ref dpdE, ref dpdN, ref lap);
            }
            return true;
        }
    }
}
