namespace AtmoSim.Core
{
    // ITEM 1b, THE SYNOPTIC TEMPLATE (konzepte/1b.md with review2-1b and INTEGRATION A3): one mid-latitude system as a pure function of the place. A cold-front band
    // trailing equatorward with its tail turning west, a warm-front shield with a sharp, anticyclonically curved poleward edge, a comma head (a log spiral about the
    // low), the dry slot, the warm and the cold sector. Every cloud part is a SLAB (amount, base share, top share): the ascent a level receives is the largest slab
    // over it (I7: the slabs feed 1a's CoverBudget, they make no cover themselves). The frame is azimuthal-equidistant about the triple point T, so lengths and
    // angles hold on a small body. The pressure and temperature come from the same template (they feed the wind and the front strength only, never the descent).
    public static class SynopticTemplate
    {
        [global::System.ThreadStatic] private static double[] WsScratch;

        // The broad weak ascent's share of the amplitude; a static for the calibration measures of 1a's acceptance, set before any template is built.
        // (12-01, PRUEFPROTOKOLL 522-534: 1.2, was 0.6 since the coarse calibration of 11-30: with it the planet's C_total was 0.32-0.36 against ISCCP's 0.675
        // (1a: 0.60-0.70), the storm tracks 0.33-0.36; at 1.2 with its own rain channel (EnvelopeAscentMid, EnvelopeRainShare) and the other parts of rows 521-534:
        // C_total 0.563, ocean 0.646, land 0.474, the sea raining 0.133 of the time)
        // (PRUEFPROTOKOLL 538-539: 1.6 since the subtropical descent cuts the envelope (Output.EnvelopeCut): the cut took C_total to 0.485; 2.2 gave 0.598 but
        // its taper between 2.5 and 3.8 L, twice as steep in absolute ascent, raised the low level's budget 0.09 in 10 s where a system passed (the map smoothness
        // test's bound 0.08); at 1.6 C_total 0.542, ocean 0.615, land 0.463, the high cloud's tropical mean (30 S-30 N) about 0.27 against ISCCP's 0.244 and
        // MODIS' 0.260 (Wright et al. 2020), the subtropics 20-40 its minimum 0.12-0.18)
        public static double EnvelopeShareDefault = 1.6;

        // The slabs' texture contrast (1: the factor 0.25 to 1.75 since 11-30); a static for the calibration measures. (12-01, PRUEFPROTOKOLL 529-531: 4: with the
        // envelope at 1.2 the cumulus layer's type field correlated over 112-176 km against TypeMixTests' 130 / 120; at 4 53-81 km, and the factor reaches 0
        // over part of the lattice, clear gaps in the envelope)
        public static double TextureContrast = 4.0;

        // The share of the envelope's middle-level ascent that counts for the rain, damped by the subtropical descent in the generator (PRUEFPROTOKOLL 531-532:
        // 0 left the storm tracks' sea raining 0.056-0.074 of the time, Ellis et al. 2009 measure above 0.2 poleward of 40 degrees and 0.109 over the whole sea;
        // 0.25: the sea 0.130, the ITCZ zone 0.203, the northern subtropics 0.034, the storm-track zones 0.096-0.120); a static for the calibration measures
        // (PRUEFPROTOKOLL 538-539: 0.1875 = 0.25 x 1.2 / 1.6 with the envelope at 1.6: the same rain drive, the sea raining 0.132 of the time; 0.25 at 1.8 gave 0.187)
        public static double EnvelopeRainShare = 0.1875;

        // One system, set up once per generation (SetupHemisphere). Lengths in metres, angles in radians; the frame is x east, y poleward (hemisphere-mirrored).
        public struct System
        {
            public bool Valid;
            public double LatT, LonT, SinLatT, CosLatT;   // the triple point
            public int Hs;                                // +1 north, -1 south
            public double Rot;                            // the frame's hashed rotation
            public double L;                              // the system's scale (m)
            public double GW, GM, GO, GD;                 // stage weights: wave, mature, occluded, decay
            public double Amp;                            // the cloud amplitude (0.7 to 1.2) times the life window
            public double PAmp, Bk;                       // pressure (Pa) and temperature (K) amplitudes times the life window
            // cold-front band
            public double SinTc, CosTc, Kappa, Lc, Wc;
            // warm-front shield
            public double SinTw, CosTw, Ds, C, X0, Lw;
            // comma head
            public double Cx, Cy, Rh, K, Phi0, PhiMax;
            // dry slot axis (unit) and warm sector amplitude
            public double DsAx, DsAy, Omega;
            public bool HeadOnly;                         // a cut-off low or decaying vortex: the head alone
            public double ClipLat;                        // the band and shield fade equatorward of this |latitude|
            public ulong Seed;                            // the system's own texture (it travels with the system)
            public double W;                              // the life window 0..1 (the fronts' nearness fades with it)
            public double WsMean;                         // the warm sector's mean share under the temperature envelope (the anomaly is centred on it)
            public double EnvelopeShare;                  // the broad weak ascent's share of the amplitude (EnvelopeShareDefault; a test sets 0 to see the parts alone)
            public double RadiusM, CullCos;               // the body's radius and the cosine of the cull distance's arc (Evaluate's cheap first test)
        }

        // THE SYSTEM'S TEXTURE (globe-1b.png: saturated slabs read as stamped shapes, a smooth C and boxes; real shields and heads have holes, banding and frayed
        // rims): value noise of three octaves (0.5, 0.25, 0.12 L) in the system's own frame, so it moves and turns with the system; 0..1, mean about 0.5.
        private static double Lattice(double x, double y, ulong seed)
        {
            double fx = DMath.Floor(x), fy = DMath.Floor(y);
            long ix = (long)fx, iy = (long)fy;
            double tx = x - fx, ty = y - fy;
            tx = tx * tx * (3.0 - 2.0 * tx); ty = ty * ty * (3.0 - 2.0 * ty);
            double v00 = Hash.Unit(Hash.Of(seed, ix, iy, 7)), v10 = Hash.Unit(Hash.Of(seed, ix + 1, iy, 7));
            double v01 = Hash.Unit(Hash.Of(seed, ix, iy + 1, 7)), v11 = Hash.Unit(Hash.Of(seed, ix + 1, iy + 1, 7));
            return (v00 + (v10 - v00) * tx) * (1.0 - ty) + (v01 + (v11 - v01) * tx) * ty;
        }

        public static double Texture(in System s, double x, double y)
        {
            double u = x / (0.5 * s.L), v = y / (0.5 * s.L);
            return 0.5 * Lattice(u, v, s.Seed) + 0.3 * Lattice(2.03 * u + 17.1, 2.03 * v - 5.3, s.Seed ^ 0x51UL)
                + 0.2 * Lattice(4.1 * u - 9.7, 4.1 * v + 3.1, s.Seed ^ 0xA7UL);
        }

        // Builds a system from its triple point, scale, life phase u (0 birth .. 1 death), life window w (0..1) and twelve hashed draws h[0..11] in 0..1 (the
        // generation's hashes: thetaC, kappa, the band length h, the band width, thetaW, Ds, c, x0, Rh, k, rotation, omega). Pure.
        public static System Build(int hs, double latT, double lonT, double L, double u, double w, double[] h, double ampCloud, double pAmp, double bk, double clipLat,
            bool headOnly, double radiusM, ulong seed = 0UL)
        {
            var s = new System();
            s.Seed = seed;
            s.Valid = w > 1e-4;
            s.Hs = hs; s.LatT = latT; s.LonT = lonT; s.SinLatT = DMath.Sin(latT); s.CosLatT = DMath.Cos(latT);
            s.L = L;
            s.GW = headOnly ? 0.0 : 1.0 - DMath.SmoothStep(0.15, 0.35, u);
            s.GO = headOnly ? 0.0 : DMath.SmoothStep(0.55, 0.8, u);
            s.GD = DMath.SmoothStep(0.8, 0.95, u);
            s.GM = headOnly ? 1.0 - s.GD : DMath.Max(0.0, 1.0 - s.GW - s.GO);
            if (!headOnly) s.GO = DMath.Max(0.0, s.GO - s.GD);
            s.Amp = ampCloud * w; s.PAmp = pAmp * w; s.Bk = bk * w; s.W = w;
            s.Rot = (h[10] * 2.0 - 1.0) * 0.349;
            double minW = MinWidthM(radiusM);
            // cold-front band: 15 to 55 degrees west of due equatorward; the tail turns west (kappa < 0); length (2 + h) L, longer with the age; width 8 to 12 % of L, >= 3 texels
            double tc = (15.0 + 40.0 * h[0]) * (DMath.Pi / 180.0);
            s.SinTc = DMath.Sin(tc); s.CosTc = DMath.Cos(tc);
            s.Kappa = -(0.1 + 0.25 * h[1]) / L;
            s.Lc = L * (2.0 + h[2]) * (0.4 + 0.6 * DMath.SmoothStep(0.0, 0.4, u));
            // (1b step 1, measured on full-disk-africa.jpg by eye at 1000 px, foreshortening not corrected: the South Atlantic band is about 40 to 50 degrees of arc
            // long and 4 to 5 wide, the systems 15 to 25 degrees, the Cape Town vortex 5 to 6: the band is about a tenth as wide as long, 0.15 to 0.22 L)
            s.Wc = DMath.Max(L * (0.15 + 0.07 * h[3]), minW);
            // warm-front shield: 70 to 110 degrees from north; depth Ds 0.6 to 1.1 L, growing over the first half of the life; the anticyclonic bulge c at x0
            double tw = (70.0 + 40.0 * h[4]) * (DMath.Pi / 180.0);
            s.SinTw = DMath.Sin(tw); s.CosTw = DMath.Cos(tw);
            s.Ds = L * (0.6 + 0.5 * h[5]) * (0.4 + 0.6 * DMath.SmoothStep(0.0, 0.5, u));
            s.C = 0.15 + 0.2 * h[6];
            s.Lw = 1.2 * L;
            s.X0 = (0.3 + 0.3 * h[7]) * s.Lw;
            // comma head: the low moves poleward-west of T with the age; the spiral winds up (2 pi when mature, 3.5 pi occluded and in decay)
            // (12-01, owner on the far1000 picture "einen richtigen Wirbel mit mehreren Armen seh ich noch keinen"; the offline maps showed every head as ONE fat
            // C of constant radius around a dark hole: k 0.08 to 0.15 shrank a winding only to 0.4 to 0.6 of its radius, and ridges 0.25 r + 3 texels wide filled
            // the gap, over half a turn when mature. The reference's southern-ocean vortices wind 1.5 to 2 turns of thin bands with dark gaps between. Now k 0.16
            // to 0.26 (a winding 0.2 to 0.37 of the one outside it), ridges 0.25 r + 1.5 texels (LogSpiral), 2 pi mature, 3.5 pi occluded: a head of 12 to 21
            // texels shows two windings with a gap on the 512 map; the smallest heads (7 texels) stay one curl, below the map's resolution.)
            double gHeadOld = s.GO + s.GD;
            s.Cx = L * (-0.15 * s.GM - 0.3 * gHeadOld);
            s.Cy = L * (0.15 * s.GM + 0.35 * gHeadOld);
            if (headOnly) { s.Cx = 0.0; s.Cy = 0.0; }
            s.Rh = L * (0.35 + 0.25 * h[8]);
            s.K = 0.2 * (0.8 + 0.5 * h[9]);
            s.Phi0 = DMath.Atan2(s.CosTw, s.SinTw);   // the warm front's direction as a math angle (x east, y poleward)
            s.PhiMax = headOnly ? 3.5 * DMath.Pi : 2.0 * DMath.Pi * s.GM + 3.5 * DMath.Pi * (s.GO + s.GD);
            // dry slot: the bisector of the band's direction and the direction from T to the low
            double ax = -s.SinTc, ay = -s.CosTc;
            double cl = DMath.Sqrt(s.Cx * s.Cx + s.Cy * s.Cy);
            double bx = cl > 1.0 ? s.Cx / cl : -1.0, by = cl > 1.0 ? s.Cy / cl : 0.0;
            double dx = ax + bx, dy = ay + by, dl = DMath.Sqrt(dx * dx + dy * dy);
            s.DsAx = dl > 1e-6 ? dx / dl : -1.0; s.DsAy = dl > 1e-6 ? dy / dl : 0.0;
            s.Omega = h[11];
            s.HeadOnly = headOnly;
            s.ClipLat = clipLat;
            // the warm sector's mean share under the envelope exp(-rho^2 / 4 L^2), on a plane grid of 12 x 12 over +-3 L: the systems warm and cool without
            // shifting the zonal mean temperature (the game's climate curves; the old wave trains were zero-mean by their sine)
            // (12 x 12: a frame builds every template anew, and 24 x 24 doubled the forecast's cost per step, TheCostOnTheRealFieldIsReported 11-30)
            // (the envelope is separable, twelve exponentials per axis; the sector's soft edges are a few percent of the 6 L square, so the mean takes the sector
            // as its sharp wedge: the forecast's cost per step stayed 0.7 ms over its bound with the tanh edges, TheCostOnTheRealFieldIsReported 11-30)
            double sw = 0.0, sws = 0.0, step = 6.0 * L / 12.0;
            var ex = WsScratch ?? (WsScratch = new double[12]);
            for (int q = 0; q < 12; q++) { double pq = -3.0 * L + (q + 0.5) * step; ex[q] = DMath.Exp(-(pq * pq) / (4.0 * L * L)); }
            for (int iy = 0; iy < 12 && s.Valid; iy++)
                for (int ix = 0; ix < 12; ix++)
                {
                    double px = -3.0 * L + (ix + 0.5) * step, py = -3.0 * L + (iy + 0.5) * step;
                    double env = ex[ix] * ex[iy];
                    double along = px * -s.SinTc + py * -s.CosTc, nRaw = px * s.CosTc + py * -s.SinTc;
                    double n = nRaw - s.Kappa * along * along;
                    double d = px * -s.CosTw + py * s.SinTw;
                    sw += env;
                    if (n > 0.0 && d < 0.0) sws += env;
                }
            s.WsMean = sw > 0.0 ? sws / sw : 0.25;
            s.EnvelopeShare = EnvelopeShareDefault;
            s.RadiusM = radiusM;
            SetCull(ref s);
            return s;
        }

        // A place in a system's frame (x east, y poleward of T; the system's rotation and mirror applied).
        public static void LatLonToFrame(in System s, double radiusM, double lat, double lon, out double x, out double y)
        {
            double rho, bf, gamma;
            Frame(s, radiusM, DMath.Sin(lat), DMath.Cos(lat), lon, out x, out y, out rho, out bf, out gamma);
        }

        // THE FAMILY (owner 11-30 "Greifen die Seamless ineinander?"): the cold-front band of a system is bent and lengthened to end at the triple point q (frame
        // coordinates) of its western neighbour, so the frontal zone runs from one system into the next one's warm front, as the polar front does. Only when q
        // lies ahead along the band (1.5 to 4 L) and the needed curvature stays in the band's own range; otherwise the band is left as it is. Returns whether it chained.
        // wN: the neighbour's presence 0..1 (its life window); every condition is a smooth weight, so a chain forms and dissolves without a jump.
        public static bool ChainTo(ref System s, double qx, double qy, double wN)
        {
            if (s.HeadOnly || !s.Valid || !(wN > 0.0)) return false;
            double along = qx * -s.SinTc + qy * -s.CosTc;
            double nq = qx * s.CosTc + qy * -s.SinTc;
            double L = s.L;
            double wAlong = DMath.SmoothStep(1.3 * L, 1.6 * L, along) * (1.0 - DMath.SmoothStep(3.8 * L, 4.2 * L, along));
            if (!(wAlong > 0.0)) return false;
            double kq = nq / (along * along) * L;   // the curvature in units of 1 / L
            double wK = DMath.SmoothStep(-0.7, -0.55, kq) * (1.0 - DMath.SmoothStep(-0.05, -0.02, kq));
            double wt = wN * wAlong * wK * (1.0 - s.GD);
            if (!(wt > 0.0)) return false;
            // the band bends onto the neighbour's triple point and ends just past it (its taper overlaps the neighbour's shield rim)
            s.Kappa = s.Kappa + (kq / L - s.Kappa) * wt;
            double lq = along + 0.15 * L;
            if (lq > s.Lc) s.Lc = s.Lc + (lq - s.Lc) * wt;
            SetCull(ref s);
            return true;
        }

        // The cull distance (4 L, or past a chained band's end) and its cosine of arc, for the cheap test before the frame's trigonometry.
        private static double CullRho(in System s) { return DMath.Max(4.0 * s.L, 1.3 * (s.Lc + s.Wc) + s.Wc); }
        private static void SetCull(ref System s) { s.CullCos = DMath.Cos(DMath.Min(DMath.Pi, CullRho(s) / s.RadiusM)); }

        // The place of a frame point (x east, y poleward of T, in the system's rotated and mirrored frame): the inverse of Frame.
        public static void FrameToLatLon(in System s, double radiusM, double x, double y, out double lat, out double lon)
        {
            double bf = DMath.Atan2(x, y) - s.Rot;
            double b = s.Hs > 0 ? bf : DMath.Pi - bf;
            double c = DMath.Sqrt(x * x + y * y) / radiusM;
            double sinLat = s.SinLatT * DMath.Cos(c) + s.CosLatT * DMath.Sin(c) * DMath.Cos(b);
            lat = DMath.Asin(DMath.Clamp(sinLat, -1.0, 1.0));
            lon = DMath.WrapPi(s.LonT + DMath.Atan2(DMath.Sin(b) * DMath.Sin(c) * s.CosLatT, DMath.Cos(c) - s.SinLatT * sinLat));
        }

        // What a system gives a point. The ascent and drying are maxima over the system's parts; Sample takes the maximum over the systems.
        public struct Output
        {
            public double AscentLow, AscentMid, AscentHigh;  // the slabs' ascent per level
            // the middle level's ascent of the raining parts (the band, the shield, the head, the waves); the system's broad weak ascent is EnvelopeAscentMid, which
            // rains only at a damped share (12-01, PRUEFPROTOKOLL 522, 532: counted in full it gave the planet 0.17 to 0.28 against about 0.1)
            public double RainAscentMid;
            // the envelope's own middle-level ascent (the generator lets it rain at a share damped by the subtropical descent, PRUEFPROTOKOLL 532)
            public double EnvelopeAscentMid;
            public double Descent;                           // the dry slot (all levels)
            public double DryMid, DryHigh;                   // the sectors' drying aloft (middle and high level only)
            public double ColdSector, ColdFront, WarmFront;  // 0..1
            public double MidSheetKind, HighSheetKind;       // 0 Ac .. 0.5 As translucidus .. 1 As opacus; 0 Ci .. 1 Cs
            public double MidSheetWeight, HighSheetWeight;   // the ascent that chose the kinds (the strongest wins)
            public double P, DpdE, DpdN;                     // pressure anomaly (Pa) and its gradient (Pa/m, east and north)
            public double TAnom;                             // temperature anomaly (K)

            // an INPUT to the evaluation: the share of the envelope's ascent the place's subtropical descent removes (0 to 1; the generator's 1 - sub damping,
            // PRUEFPROTOKOLL 538: the broad weak ascent of a cyclone does not happen inside the subtropical highs' subsidence; set by Clear)
            public double EnvelopeCut;

            public void Clear(double envelopeCut = 0.0)
            {
                EnvelopeCut = envelopeCut < 0.0 ? 0.0 : (envelopeCut > 1.0 ? 1.0 : envelopeCut);
                AscentLow = AscentMid = AscentHigh = Descent = DryMid = DryHigh = RainAscentMid = EnvelopeAscentMid = 0.0;
                ColdSector = ColdFront = WarmFront = 0.0;
                MidSheetKind = HighSheetKind = MidSheetWeight = HighSheetWeight = 0.0;
                P = DpdE = DpdN = TAnom = 0.0;
            }

            // The two hemispheres' templates across the equator (12-01): this output weighted by w and the other's by 1 - w, the maxima of the weighted
            // parts, the sums weighted; the kinds of the stronger weighted ascent.
            public void BlendAcrossEquator(in Output other, double w)
            {
                double v = 1.0 - w;
                AscentLow = DMath.Max(w * AscentLow, v * other.AscentLow);
                AscentMid = DMath.Max(w * AscentMid, v * other.AscentMid);
                AscentHigh = DMath.Max(w * AscentHigh, v * other.AscentHigh);
                RainAscentMid = DMath.Max(w * RainAscentMid, v * other.RainAscentMid);
                EnvelopeAscentMid = DMath.Max(w * EnvelopeAscentMid, v * other.EnvelopeAscentMid);
                Descent = DMath.Max(w * Descent, v * other.Descent);
                DryMid = DMath.Max(w * DryMid, v * other.DryMid);
                DryHigh = DMath.Max(w * DryHigh, v * other.DryHigh);
                ColdSector = DMath.Max(w * ColdSector, v * other.ColdSector);
                ColdFront = DMath.Max(w * ColdFront, v * other.ColdFront);
                WarmFront = DMath.Max(w * WarmFront, v * other.WarmFront);
                if (v * other.MidSheetWeight > w * MidSheetWeight) MidSheetKind = other.MidSheetKind;
                if (v * other.HighSheetWeight > w * HighSheetWeight) HighSheetKind = other.HighSheetKind;
                MidSheetWeight = DMath.Max(w * MidSheetWeight, v * other.MidSheetWeight);
                HighSheetWeight = DMath.Max(w * HighSheetWeight, v * other.HighSheetWeight);
                P = w * P + v * other.P; DpdE = w * DpdE + v * other.DpdE; DpdN = w * DpdN + v * other.DpdN; TAnom = w * TAnom + v * other.TAnom;
            }
        }

        // The minimum width of any map feature: three texels of the 512 x 256 maps on the body (review F4; 22 km on Kerbin).
        public static double MinWidthM(double radiusM) { return 3.0 * DMath.TwoPi * radiusM / 512.0; }

        // A log spiral's ridge nearness at a point given in polar coordinates about its centre: the ridge is r = rh exp(-k phi) for phi in [0, phiMax], phi counted
        // counter-clockwise from phi0; up to three windings are tested and the nearest kept. Returns 0..1 (1 on the ridge), with the ridge's width 0.25 r + minW / 2 and a
        // fade over the last half turn. Shared with item 9's cyclone bands (I9).
        public static double LogSpiral(double r, double psi, double rh, double k, double phi0, double phiMax, double minW)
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
                // (12-01: 0.25 r + half the minimum width, 1.5 texels: the 0.25 r + 3 texels before filled the gap between two windings, comma head above; 0.15
                // and 0.2 r took the head's outer arm, where its rain falls, below the planet's rain share of 0.05 at UT 1767600, MapSkyRainTests (0.0493, 0.0498);
                // with a winding 0.2 to 0.37 of the one outside, the gap stays open for heads beyond about 12 texels)
                double w = 0.25 * rr + 0.5 * minW;
                double dr = (r - rr) / w;
                // (the start ramp is 0 at phi = 0: the ray psi = phi0 is where a winding begins, and a ramp that started above 0 put a step along that ray)
                double v = DMath.Exp(-dr * dr) * (1.0 - DMath.SmoothStep(phiMax - DMath.Pi, phiMax, phi)) * DMath.SmoothStep(0.0, 0.5, phi);
                if (v > best) best = v;
            }
            return best;
        }

        // A slab's share at a level: the level's height z inside [b, t], with soft edges 0.15 of the troposphere wide (A3 1b: the levels' steps inside a shield are
        // smoothed, half a level spacing), so a slab whose base rises across a level does not cut the level's cloud at one line.
        private const double WindowEdge = 0.15;

        private static double Window(double b, double t, double z)
        {
            return DMath.SmoothStep(b - WindowEdge, b, z) * (1.0 - DMath.SmoothStep(t, t + WindowEdge, z));
        }

        // the texture's factor on a slab's amount at the point being evaluated (set by Evaluate; mean 1)
        // (computed on the first slab that needs it: the texture is three value-noise octaves, and most evaluated templates give a place no slab or one below the
        // level's present maximum even at the texture's largest factor 1.75; the timing gate 12-01)
        [global::System.ThreadStatic] private static double texNoise, texU, texV;
        [global::System.ThreadStatic] private static ulong texSeed;
        [global::System.ThreadStatic] private static bool texReady;

        // envelope: the system's broad weak ascent (its middle-level ascent goes to EnvelopeAscentMid, not to the raining parts' RainAscentMid)
        private static void Slab(ref Output o, double a, double b, double t, double zL, double zM, double zH, bool envelope = false)
        {
            if (envelope) a *= 1.0 - o.EnvelopeCut;
            if (!(a > 0.0)) return;
            // (the texture's largest factor: 1.75 at contrast 1, 1 + 0.75 c at the envelope's contrast c; a bound below it skipped slabs that would win, a step where
            // the maxima crossed it, PRUEFPROTOKOLL 533)
            double top = (1.0 + 0.75 * (envelope ? TextureContrast : 1.0)) * a;
            if (top <= o.AscentLow && top <= o.AscentMid && top <= o.AscentHigh && top <= (envelope ? o.EnvelopeAscentMid : o.RainAscentMid)) return;
            if (!texReady)
            {
                texNoise = 0.5 * Lattice(texU, texV, texSeed) + 0.3 * Lattice(2.03 * texU + 17.1, 2.03 * texV - 5.3, texSeed ^ 0x51UL)
                    + 0.2 * Lattice(4.1 * texU - 9.7, 4.1 * texV + 3.1, texSeed ^ 0xA7UL);
                texReady = true;
            }
            // (12-01, PRUEFPROTOKOLL 533: the texture's contrast on the ENVELOPE alone (its gaps between fields); the bands, shields and heads keep the factor 0.25
            // to 1.75 of 11-30: with the contrast on them their measured widths and edges left the 1b tests' bounds)
            a *= DMath.Max(0.0, 1.0 + (envelope ? TextureContrast : 1.0) * 1.5 * (texNoise - 0.5));
            double aL = a * Window(b, t, zL), aM = a * Window(b, t, zM), aH = a * Window(b, t, zH);
            if (aL > o.AscentLow) o.AscentLow = aL;
            if (aM > o.AscentMid) o.AscentMid = aM;
            if (aH > o.AscentHigh) o.AscentHigh = aH;
            if (envelope) { if (aM > o.EnvelopeAscentMid) o.EnvelopeAscentMid = aM; }
            else if (aM > o.RainAscentMid) o.RainAscentMid = aM;
        }

        private static void Kinds(ref Output o, double aM, double depth, double aH, double cs)
        {
            // the mid sheet's kind: As where the ascent is strong, thick As (opacus) where the slab is deep; Ac only in weak ascent (rims, warm sector)
            if (aM > o.MidSheetWeight)
            {
                o.MidSheetWeight = aM;
                o.MidSheetKind = DMath.SmoothStep(0.3, 0.6, aM) * (0.5 + 0.5 * DMath.SmoothStep(0.3, 0.6, depth));
            }
            if (aH > o.HighSheetWeight)
            {
                o.HighSheetWeight = aH;
                o.HighSheetKind = cs;
            }
        }

        // The frame coordinates of a point: x east, y poleward (mirrored for the south), rotated by the system's rotation; rho the great-circle distance (m) and the
        // frame bearing; gamma the bearing at the point of the great circle running away from T (for the gradient back to east and north).
        private static void Frame(in System s, double radiusM, double sinLat, double cosLat, double lon, out double x, out double y, out double rho, out double bf,
            out double gamma)
        {
            double dl = DMath.WrapPi(lon - s.LonT);
            double sdl = DMath.Sin(dl), cdl = DMath.Cos(dl);
            double cosC = s.SinLatT * sinLat + s.CosLatT * cosLat * cdl;
            if (cosC > 1.0) cosC = 1.0; else if (cosC < -1.0) cosC = -1.0;
            double c = DMath.Acos(cosC);
            rho = c * radiusM;
            // bearing at T toward the point (clockwise from north)
            double b = DMath.Atan2(sdl * cosLat, s.CosLatT * sinLat - s.SinLatT * cosLat * cdl);
            // bearing at the point of the line from T continued: the bearing from the point to T plus pi
            double bpt = DMath.Atan2(-sdl * s.CosLatT, cosLat * s.SinLatT - sinLat * s.CosLatT * cdl);
            gamma = bpt + DMath.Pi;
            double bm = s.Hs > 0 ? b : DMath.Pi - b;
            bf = bm + s.Rot;
            x = rho * DMath.Sin(bf);
            y = rho * DMath.Cos(bf);
        }

        // Adds a Gaussian pressure bump amp exp(-|p - q|^2 / w^2) and its frame gradient.
        private static void Bump(double x, double y, double qx, double qy, double w, double amp, ref double p, ref double gx, ref double gy)
        {
            double dx = x - qx, dy = y - qy;
            double e = (dx * dx + dy * dy) / (w * w);
            if (e > 16.0) return;
            double v = amp * DMath.Exp(-e);
            p += v;
            gx += -2.0 * dx / (w * w) * v;
            gy += -2.0 * dy / (w * w) * v;
        }

        // The system at a point. zL, zM, zH: the three levels' heights as shares of the troposphere (BodyParams.SkyLevel*Share). latRad must lie in the system's
        // hemisphere's reach; the caller culls by rho.
        public static void Evaluate(in System s, double radiusM, double latRad, double lonRad, double zL, double zM, double zH, ref Output o)
        {
            if (!s.Valid) return;
            Evaluate(s, radiusM, latRad, DMath.Sin(latRad), DMath.Cos(latRad), lonRad, zL, zM, zH, ref o);
        }

        // The same with the place's sine and cosine of latitude given (the generator evaluates every template at one place).
        // ascentOnly: the slabs alone (the texel spread differentiates the ascent; the nearness, the dry slot, the sectors' drying, the pressure and the temperature
        // are skipped, the timing gate 12-01).
        public static void Evaluate(in System s, double radiusM, double latRad, double sinLat, double cosLat, double lonRad, double zL, double zM, double zH, ref Output o,
            bool ascentOnly = false)
        {
            if (!s.Valid) return;
            // (4 L: the ridge's pressure bump 1.6 L east of T, 0.8 L wide, is below 1e-4 of its amplitude there, so the cull leaves no edge)
            // (and beyond the band's end: a chained band reaches up to about 4.2 L along its bent line, and a cull inside it cut the band off)
            // The cull first by the cosine of the arc alone, before the frame's inverse trigonometry (the timing gate, 11-30: a sample cost 12.5 us against 3)
            if (s.SinLatT * sinLat + s.CosLatT * cosLat * DMath.Cos(lonRad - s.LonT) < s.CullCos) return;
            double x, y, rho, bf, gamma;
            Frame(s, radiusM, sinLat, cosLat, lonRad, out x, out y, out rho, out bf, out gamma);
            double L = s.L;
            if (rho > CullRho(s)) return;
            texU = x / (0.5 * s.L); texV = y / (0.5 * s.L); texSeed = s.Seed; texReady = false;
            double minW = MinWidthM(radiusM);
            double fade = 1.0 - s.GD;
            // the band and the shield fade equatorward of the clip latitude
            // (12-01, PRUEFPROTOKOLL 467: over 15 degrees, was 5: the saturating budget turned the 5-degree fade into a straight latitude edge of the bands and
            // shields on the offline maps; a front's tail thins out into the subtropics, it is not cut along a parallel)
            double clip = DMath.SmoothStep(s.ClipLat - 0.2618, s.ClipLat, s.Hs * latRad);
            double frontsOn = s.HeadOnly ? 0.0 : fade * clip;
            // the fronts' nearness fades with the life window (the cloud amplitude carries the window already)
            double nearOn = frontsOn * DMath.Min(1.0, s.W);

            // ---- cold-front band: from T, direction thetaC west of due equatorward ----
            double dcx = -s.SinTc, dcy = -s.CosTc;               // along the band
            double ecx = s.CosTc, ecy = -s.SinTc;                // across, toward the warm side (east)
            double along = x * dcx + y * dcy;
            double nRaw = x * ecx + y * ecy;
            double n = nRaw - s.Kappa * along * along;           // kappa < 0: the line n = 0 bends west with distance
            double band = 0.0;
            if (frontsOn > 0.0 && along > -s.Wc && along < s.Lc + s.Wc)
            {
                // every edge at least three texels wide (review F4: narrower edges only alias on the 7.4 km map, and a passing edge then steps the column in time)
                // a full core from 0.25 wc ahead of the line to 0.5 wc behind it, the edges outward from the core (both sides are 1 at the line: an edge that began inside
                // the core put a step on the line itself)
                double eL = DMath.Max(0.25 * s.Wc, minW), eT = DMath.Max(0.5 * s.Wc, minW);
                double prof = n >= 0.0 ? 1.0 - DMath.SmoothStep(0.25 * s.Wc, 0.25 * s.Wc + eL, n) : 1.0 - DMath.SmoothStep(0.5 * s.Wc, 0.5 * s.Wc + eT, -n);
                double taper = DMath.SmoothStep(-0.05 * s.Lc, 0.15 * s.Lc, along) * (1.0 - DMath.SmoothStep(0.85 * s.Lc, s.Lc, along));
                band = prof * taper * frontsOn;
                if (band > 0.0)
                {
                    double tBand = 1.0 - 0.6 * DMath.Clamp(along / s.Lc, 0.0, 1.0);
                    Slab(ref o, s.Amp * band, 0.05, tBand, zL, zM, zH);
                    if (!ascentOnly) Kinds(ref o, s.Amp * band, tBand - 0.05, s.Amp * band * Window(0.05, tBand, zH), 1.0);
                }
                // the front's nearness (the wind's front strength, the cells' trigger, the sky column's fronts): a smooth measure about the band's line, as wide as the band
                // plus three texels, so it changes from map texel to texel by little while the cloud's own edge stays sharp
                if (!ascentOnly)
                {
                    double sn = s.Wc + minW;
                    double near = DMath.Exp(-(n * n) / (sn * sn)) * DMath.SmoothStep(-0.05 * s.Lc, 0.15 * s.Lc, along) * (1.0 - DMath.SmoothStep(0.85 * s.Lc, s.Lc, along)) * nearOn;
                    if (near > o.ColdFront) o.ColdFront = near;
                }
            }

            // ---- warm-front shield: poleward of the warm front from T (bearing thetaW) ----
            double dwx = s.SinTw, dwy = s.CosTw;                 // along the warm front (eastward)
            double ewx = -s.CosTw, ewy = s.SinTw;                // poleward normal
            double xw = x * dwx + y * dwy, d = x * ewx + y * ewy;
            // the warm front's line, curved poleward toward the shield's ends (the shield's rim and the warm sector's edge follow it)
            double dc = d - 0.25 * (xw - 0.45 * s.Lw) * (xw - 0.45 * s.Lw) / L;
            double rim = 0.0;
            if (frontsOn > 0.0 && xw > -0.35 * L && xw < s.Lw + 0.2 * L && d > -(0.35 * s.Ds + 2.0 * minW))
            {
                double q = (xw - s.X0) / s.Lw;
                // (12-01, PRUEFPROTOKOLL 467: the shield's equatorward rim follows the curved line dc, bending poleward toward both ends, and fades over a fifth
                // of the depth: on the straight warm-front line with a rim of 0.07 the southern shields' equatorward edges were straight east-west cuts on the maps)
                double edge = s.Ds * (1.0 + s.C * (1.0 - q * q));
                // (12-01, PRUEFPROTOKOLL 467: the poleward reach also falls toward both ends of the shield, to 0.55 of it at the along-front taper's start, so the
                // shield is a lens: with the bulge alone its high slab read as a quadrilateral with straight sides on the offline maps, which the reference never shows)
                double ax0 = (xw - 0.45 * s.Lw) / (0.62 * s.Lw);
                edge *= 1.0 - 0.45 * DMath.Min(1.0, ax0 * ax0);
                if (edge < 0.3 * s.Ds) edge = 0.3 * s.Ds;
                double rel = d / edge, relRim = dc / edge;
                double e = minW / edge;
                // the shield's ends are rounded, not cut: it grows out of the head and the band over 0.6 L at T's side and frays out over the eastern half
                // (a short taper drew hard-edged rectangles, globe-1b.png)
                // The CoverBudget saturates a slab above ASat, so a smooth taper alone still gives a straight cut where it crosses saturation: the shield's along-front
                // extent narrows toward its poleward edge (half-width x (1 - 0.45 rel^2)), which rounds its corners; the eastern end is softer than the western.
                double xm = 0.45 * s.Lw, hwA = 0.62 * s.Lw * (1.0 - 0.45 * rel * rel);
                double ax = (xw - xm) / hwA;
                // (12-01: the ends fray over most of the half-width, 0.35 / 0.15 to 1: with 0.7 / 0.45 the saturating budget cut them as straight sides)
                double taper = ax < 0.0 ? 1.0 - DMath.SmoothStep(0.35, 1.0, -ax) : 1.0 - DMath.SmoothStep(0.15, 1.0, ax);
                // (the rim's own start, 0.02 - eRim in rel, lies inside the evaluated box: d > -(0.1 Ds + 2 minW) covers it, as eRim x edge <= max(0.07 edge, minW))
                double eRim = DMath.Max(0.2, e);
                double a = s.Amp * DMath.SmoothStep(0.02 - eRim, 0.02, relRim) * (1.0 - DMath.SmoothStep(1.0 - e, 1.0, rel)) * taper * frontsOn;
                if (a > 0.0)
                {
                    // the frontal surface rises poleward: the base climbs to 0.75 of the troposphere at the edge, so the sequence across the shield is Ns, As, then Cs alone
                    // at the sharp poleward edge (N8)
                    double bShield = 0.75 * DMath.Clamp(rel, 0.0, 1.0);
                    Slab(ref o, a, bShield, 1.0, zL, zM, zH);
                    if (!ascentOnly) Kinds(ref o, a * Window(bShield, 1.0, zM), 1.0 - bShield, a * Window(bShield, 1.0, zH), 1.0);
                }
            }
            if (frontsOn > 0.0 && !ascentOnly)
            {
                // the warm front's nearness: smooth about the front's line (0.15 of the shield's depth plus three texels), as the cold front's; outside the shield's
                // own culling box, so it has no edge of its own
                double sw = 0.15 * s.Ds + minW;
                double taperN = DMath.SmoothStep(-0.35 * L, 0.25 * L, xw) * (1.0 - DMath.SmoothStep(0.55 * s.Lw, s.Lw + 0.2 * L, xw));
                rim = DMath.Exp(-(d * d) / (sw * sw)) * taperN * nearOn;
                if (rim > o.WarmFront) o.WarmFront = rim;
            }

            // ---- comma head: a log spiral about the low C ----
            double hx = x - s.Cx, hy = y - s.Cy;
            double hr = DMath.Sqrt(hx * hx + hy * hy);
            double headOn = s.HeadOnly ? 1.0 : (s.GM + s.GO + s.GD);
            // (the cull lies three ridge widths outside the outermost ridge, where the arm is below 1e-4: a cull at 1.6 Rh cut the arm at about a quarter of its height)
            if (headOn > 0.0 && hr < s.Rh + 3.0 * (0.25 * s.Rh + minW))
            {
                double psi = DMath.Atan2(hy, hx);
                double arm = LogSpiral(hr, psi, s.Rh, s.K, s.Phi0, s.PhiMax, minW) * headOn;
                if (arm > 0.0)
                {
                    Slab(ref o, s.Amp * arm, 0.05, 1.0, zL, zM, zH);
                    if (!ascentOnly) Kinds(ref o, s.Amp * arm, 0.95, s.Amp * arm, 1.0);
                }
                // THE DRY SPIRAL (PRUEFPROTOKOLL 510, 542): the dry intrusion wraps into the head between its cloud arms: the same log spiral half a winding
                // inward (its ridge at r exp(-k pi), midway in log between two windings of the cloud), as descent 0.9 of the head's stage; the reference's
                // vortices show dark arms between the bright ones. (Built 12-01 and held back while the planet's rain share sat at the floor; the rain is at the
                // sourced level since f5501500.)
                if (!ascentOnly && s.PhiMax > DMath.Pi)
                {
                    // (its ridge at least 2 minW wide, as the dry slot's rim: the dry air dries every level at once and the budget answers steeply; with the cloud
                    // arms' 0.5 minW the map's StratiformAmount changed 0.099 in 10 s where an inner winding passed a texel)
                    double dryArm = LogSpiral(hr, psi, s.Rh * DMath.Exp(-s.K * DMath.Pi), s.K, s.Phi0, s.PhiMax - DMath.Pi, 4.0 * minW) * headOn * 0.9;
                    if (dryArm > o.Descent) o.Descent = dryArm;
                }
            }

            // ---- the system's broad weak ascent (coarse calibration 11-30): a cyclone lifts a wide area weakly, not only its bands and head, so broken cloud fields
            // stand around it (the storm tracks are cloudy far beyond the fronts); EnvelopeShare of the amplitude (1.6 since 12-01, cut by the subtropical descent) over 2.5 L, low and middle levels,
            // textured at TextureContrast, raining only through its own damped channel (EnvelopeAscentMid) ----
            if (headOn > 0.0 || frontsOn > 0.0)
            {
                // (tapered to zero by 3.8 L, inside the cull at 4 L or more: the Gaussian alone was still 0.08 of the amplitude there, a step of 0.027 of ascent in one
                // second where a system's cull radius passed a place, TheSkyMapsLeaveTheOtherMapsAsTheyWere... 11-30)
                double env = DMath.Exp(-(rho * rho) / (6.25 * L * L)) * (1.0 - DMath.SmoothStep(2.5 * L, 3.8 * L, rho)) * DMath.Max(headOn, frontsOn);
                Slab(ref o, s.EnvelopeShare * s.Amp * env, 0.05, 0.7, zL, zM, zH, true);
            }

            // ---- dry slot: a wedge from T along its axis, opening away from T ----
            double ds = 0.0;
            if (!ascentOnly && !s.HeadOnly && (s.GM + s.GO + s.GD) > 0.0)
            {
                double al = (x * s.DsAx + y * s.DsAy) / L;
                if (al > 0.0 && al < 1.1)
                {
                    // (12-01, PRUEFPROTOKOLL 468: a tongue, not a wedge: its axis bends by 0.3 L al^2 toward the cold side and its half-width grows with the root of al,
                    // a rounded tip; the straight wedge read as a black triangle with straight sides on the offline maps, which the reference never shows)
                    double perpM = DMath.Abs(-x * s.DsAy + y * s.DsAx - 0.3 * s.Hs * al * al * L);
                    // (the dry air dries every level at once and the budget answers steeply, so the slot's rim is twice the map's smallest feature: the column's
                    // humidity then changes from texel to texel by at most about a third, SkyColumnTests.NeighbouringColumnsDifferLittleWhereNoCellStands)
                    double hwM = (0.08 + 0.3 * DMath.Sqrt(al)) * L, eD = DMath.Max(0.5 * hwM, 2.0 * minW);
                    double eA = DMath.Max(0.2, 2.0 * minW / L);
                    ds = (1.0 - DMath.SmoothStep(hwM - eD, hwM, perpM)) * DMath.SmoothStep(0.0, eA, al) * (1.0 - DMath.SmoothStep(1.1 - eA, 1.1, al))
                        * (s.GM + s.GO + s.GD) * 0.95;
                    if (ds > o.Descent) o.Descent = ds;
                }
            }

            // ---- warm and cold sector ----
            double env15 = DMath.Exp(-(rho * rho) / (2.25 * L * L));
            // (12-01, PRUEFPROTOKOLL 468: the warm sector begins over a third of the shield's depth behind the curved warm-front line, not over 0.1 L behind the
            // straight one: its drying aloft cut the high and middle levels along that straight line, east-west edges of one texel on the maps at 34 to 45 S)
            double ws = s.HeadOnly ? 0.0 : DMath.SmoothStep(0.0, s.Wc, n) * DMath.SmoothStep(0.0, DMath.Max(0.35 * s.Ds, 3.0 * minW), -dc) * env15 * fade;
            if (ws > 0.0)
            {
                Slab(ref o, 0.3 * s.Omega * ws, 0.0, 0.12, zL, zM, zH);
                double dAloft = 0.5 * ws;
                if (dAloft > o.DryMid) o.DryMid = dAloft;
                if (dAloft > o.DryHigh) o.DryHigh = dAloft;
            }
            if (ascentOnly) return;
            double cs = s.HeadOnly ? 0.0 : DMath.SmoothStep(-2.0 * s.Wc, -6.0 * s.Wc, n) * DMath.Exp(-(rho * rho) / (4.0 * L * L)) * (s.GM + s.GO + s.GD);
            if (cs > o.ColdSector) o.ColdSector = cs;
            if (0.3 * cs > o.DryMid) o.DryMid = 0.3 * cs;
            if (0.3 * cs > o.DryHigh) o.DryHigh = 0.3 * cs;

            // ---- pressure and temperature (the wind and the front strength) ----
            double p = 0.0, gx = 0.0, gy = 0.0;
            Bump(x, y, s.Cx, s.Cy, 0.6 * L, -s.PAmp, ref p, ref gx, ref gy);
            if (!s.HeadOnly)
            {
                Bump(x, y, 1.6 * L * (s.Hs > 0 ? 1.0 : 1.0), 0.0, 0.8 * L, 0.6 * s.PAmp, ref p, ref gx, ref gy);
                double bx = 0.5 * s.Lc * dcx - 0.8 * L * ecx, by = 0.5 * s.Lc * dcy - 0.8 * L * ecy;
                Bump(x, y, bx, by, 0.6 * L, 0.4 * s.PAmp, ref p, ref gx, ref gy);
            }
            o.P += p;
            if (rho > 1.0)
            {
                // back from the frame to east and north: radial and tangential parts (azimuthal-equidistant metric), the mirror flips the tangential sense
                double sbf = DMath.Sin(bf), cbf = DMath.Cos(bf);
                double dRho = gx * sbf + gy * cbf;
                double dBeta = s.Hs * rho * (gx * cbf - gy * sbf);
                double c = rho / radiusM;
                double tang = dBeta / (radiusM * DMath.Max(DMath.Sin(c), 1e-9));
                double sg = DMath.Sin(gamma), cg = DMath.Cos(gamma);
                o.DpdE += dRho * sg + tang * cg;
                o.DpdN += dRho * cg - tang * sg;
            }
            if (!s.HeadOnly)
            {
                double wsT = 0.5 * (1.0 + DMath.Tanh(n / s.Wc)) * 0.5 * (1.0 + DMath.Tanh(-d / (0.15 * s.Ds)));
                // (the warm sector holds about a quarter of the envelope, so the anomaly is centred on that share: the systems warm and cool, they do not shift
                // the zonal mean temperature, which follows the game's curves; TheZonalMeanTemperatureAtSeaLevel...)
                // (the warm sector lies equatorward and the cold air poleward, so even a zero-mean anomaly leans the zonal means; its amplitude is the front's
                // contrast Bk across the sector's edge, not twice it: TheZonalMeanTemperatureAtSeaLevel... within 3 K)
                // (coarse calibration 11-30: 0.6 of it; each unit of the factor leant the worst zonal mean by about 1.1 K, the rest of the 3 K budget is the climate's)
                o.TAnom += 0.6 * s.Bk * DMath.Exp(-(rho * rho) / (4.0 * L * L)) * (wsT - s.WsMean) * fade;
            }
        }
    }
}
