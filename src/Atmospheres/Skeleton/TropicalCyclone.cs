using System;
using AtmoSim.Core;

namespace ReDefinition.Atmospheres.Skeleton
{
    // A TROPICAL CYCLONE (NEW; S0-PLAN P18 Out "TC (Holland + bands)"; P2-v4 4.0 point 1 "tropical cyclones (Holland wind profile +
    // explicit spiral-band forcing)", 4.1 "TC arms: explicit band forcing in the TC template (principal band, 2-4 outer bands as log spirals
    // with sourced crossing angle and spacing)"). The old code had no TC (PRE-P18 section 1).
    // Wind: Holland 1980 (plan-cited, P2 46): v(r) = sqrt((B dp / rho) (R/r)^B exp(-(R/r)^B) + (r f / 2)^2) - r f / 2, evaluated in
    // REFERENCE-EQUIVALENT units (r_E = r s_h, f_E, dp_E) and returned in body m/s (x s_t / s_h). The form was checked against Willoughby &
    // Rahn 2004 (MWR 132, 3033-3048, eqs. 1-4, read): the mass distribution exp[-(Rmax/r)^B] with g (Z_e - Z_c) = dp / rho, here with the
    // gradient-wind term; B = 1.31 +- 0.36 from the same paper (p. 3040). Holland 1980 itself could not be read (publisher 403).
    // Bands: the ported LogSpiral (old ST 269-290) with k = tan(crossing angle) (Claude's 15 deg: no source could be read, P18-REPORT 0);
    // one principal band (amplitude 1) and 1-4 secondary bands (0.5), phases evenly spread; the band count 2-5 is D-P14-1 (3)'s Claude
    // proposal; the ridge width follows grid L2's rule (P18 fix C3).
    // w (reference m/s): eyewall ascent at the RMW, band ascent, eye subsidence. Never drawn (D-FIELD-1): a TC steers w, wind and pressure.
    internal struct TropicalCycloneState
    {
        internal int Hs;
        internal double LatC, LonC, SinLatC, CosLatC;
        // reference-equivalent: radius of maximum wind (m), central deficit (Pa), Holland B
        internal double RmwE, DeficitE, B;
        // the life window 0..1 (intensity scales the deficit)
        internal double W;
        internal int Bands;
        internal double K, Phi0, OuterE;
        // body metres: RMW and the cull radius
        internal double RmwM, ReachM, MinW;
        // from the body's dynamics reference table at Build (D-MOD-1 G1): air density (kg/m^3), the reference rotation (rad/s) and Coriolis
        // cap (deg) for |f| at the CURRENT centre (a shifted copy moves LatC), and the pressure taper share of the reach
        internal double AirDensityE, OmegaE, CoriolisCapDeg, PressureTaper;
    }

    internal static class TropicalCyclones
    {
        internal static TropicalCycloneState Build(SkeletonBody b, int hs, double lat, double lon, ulong hash, double w)
        {
            DynamicsReferenceTable T = b.Ref;
            var s = new TropicalCycloneState();
            s.Hs = hs;
            s.LatC = lat;
            s.LonC = lon;
            s.SinLatC = DMath.Sin(lat);
            s.CosLatC = DMath.Cos(lat);
            s.RmwE = b.Ref.TcRmwMinE + (b.Ref.TcRmwMaxE - b.Ref.TcRmwMinE) * Hash.Draw(hash, 10);
            s.DeficitE = b.Ref.TcDeficitMinE + (b.Ref.TcDeficitMaxE - b.Ref.TcDeficitMinE) * Hash.Draw(hash, 11);
            // Willoughby & Rahn 2004 (p. 3040): B = 1.31 +- 0.36; drawn uniformly over the mean +- one standard deviation
            s.B = b.Ref.TcHollandBMean + b.Ref.TcHollandBSd * (2.0 * Hash.Draw(hash, 12) - 1.0);
            s.W = w;
            s.Bands = b.Ref.TcBandsMin + (int)DMath.Floor((b.Ref.TcBandsMax - b.Ref.TcBandsMin + 1) * Hash.Draw(hash, 13));
            if (s.Bands > b.Ref.TcBandsMax) s.Bands = b.Ref.TcBandsMax;
            s.K = DMath.Sin(b.Ref.TcCrossingAngleDeg * SkeletonUnits.Deg) / DMath.Cos(b.Ref.TcCrossingAngleDeg * SkeletonUnits.Deg);
            s.Phi0 = DMath.TwoPi * Hash.Draw(hash, 14);
            s.OuterE = s.RmwE * (b.Ref.TcBandOuterMin + (b.Ref.TcBandOuterMax - b.Ref.TcBandOuterMin) * Hash.Draw(hash, 15));
            s.RmwM = b.BodyLength(s.RmwE);
            s.ReachM = 1.5 * b.BodyLength(s.OuterE);
            // the band width rule of grid L2 (P18 fix C3: P2 resolves TC bands on grid L1/L2), not grid L0's
            s.MinW = b.MinWidthL2M;
            s.AirDensityE = T.AirDensityE;
            s.OmegaE = T.OmegaE;
            s.CoriolisCapDeg = T.CoriolisCapDeg;
            s.PressureTaper = T.TcPressureTaper;
            return s;
        }

        // the Coriolis parameter (1/s, reference) at a latitude, with the cap's magnitude (the table's CoriolisCapDeg) as a floor
        internal static double CoriolisE(DynamicsReferenceTable T, double latRad) { return CoriolisE(T.OmegaE, T.CoriolisCapDeg, latRad); }

        internal static double CoriolisE(double omegaE, double capDeg, double latRad)
        {
            double f = 2.0 * omegaE * DMath.Sin(latRad);
            double cap = 2.0 * omegaE * DMath.Sin(capDeg * SkeletonUnits.Deg);
            double a = f < 0.0 ? -f : f;
            return a < cap ? (latRad < 0.0 ? -cap : cap) : f;
        }

        // Holland tangential speed (reference m/s, >= 0) at reference radius rE
        internal static double HollandE(in TropicalCycloneState s, double rE)
        {
            if (!(rE > 1.0)) return 0.0;
            double f = DMath.Abs(CoriolisE(s.OmegaE, s.CoriolisCapDeg, s.LatC));
            double q = DMath.Pow(s.RmwE / rE, s.B);
            double dp = s.DeficitE * s.W;
            double a = s.B * dp / s.AirDensityE * q * DMath.Exp(-q);
            double h = 0.5 * rE * f;
            double v = DMath.Sqrt(a + h * h) - h;
            return v > 0.0 ? v : 0.0;
        }

        // The distance (body m) and the bearing of a place from the centre (clockwise from north at the centre); false out of reach.
        internal static bool Polar(in TropicalCycloneState s, double radiusM, double sinLat, double cosLat, double lonRad, out double r, out double bearing,
            out double gamma)
        {
            r = bearing = gamma = 0.0;
            double dl = DMath.WrapPi(lonRad - s.LonC);
            double sdl = DMath.Sin(dl), cdl = DMath.Cos(dl);
            double cosC = s.SinLatC * sinLat + s.CosLatC * cosLat * cdl;
            if (cosC < DMath.Cos(DMath.Min(DMath.Pi, s.ReachM / radiusM))) return false;
            if (cosC > 1.0) cosC = 1.0;
            r = DMath.Acos(cosC) * radiusM;
            bearing = DMath.Atan2(sdl * cosLat, s.CosLatC * sinLat - s.SinLatC * cosLat * cdl);
            // the bearing at the place of the great circle running away from the centre
            gamma = DMath.Atan2(-sdl * s.CosLatC, cosLat * s.SinLatC - sinLat * s.CosLatC * cdl) + DMath.Pi;
            return true;
        }

        // THE TC'S w TERMS (reference m/s, three levels) and its wind at the four I1 heights (body m/s, added to east / north).
        // levelFactor(k): the warm core's vertical structure [CLAUDE: 0.85 surface (friction), 1.0 BL top, 0.8 mid, -0.15 outflow at the jet
        // level]; at the surface and BL top an inflow angle (Claude 20 deg) gives the divergent part.
        internal static void Evaluate(SkeletonBody b, in TropicalCycloneState s, double sinLat, double cosLat, double lonRad, double[] wE,
            double[] windE, double[] windN)
        {
            double r, bearing, gamma;
            if (!Polar(s, b.RadiusM, sinLat, cosLat, lonRad, out r, out bearing, out gamma)) return;
            double rn = r / s.RmwM;
            // w: eyewall, eye, bands
            double ew = (rn - 1.0) / b.Ref.TcEyewallWidth;
            double eyewall = b.Ref.WTcEyewallE * DMath.Exp(-ew * ew);
            double eye = b.Ref.WTcEyeE * (1.0 - DMath.SmoothStep(b.Ref.TcEyeIn, b.Ref.TcEyeOut, rn));
            double bandW = b.Ref.WTcBandE * BandForcing(b, s, r, bearing);
            // P19 FIX (step-doubling finding, P19-REPORT): the cull at the reach cut the Holland wind off (about 4 m/s body at 9-15 RMW), a
            // step in the field every back trajectory crossing the reach lost RK2's order on; wind, w and vorticity now fade with the
            // pressure's taper (Reach x (1 - TcPressureTaper) .. Reach)
            double win = s.W * ReachTaper(s, r);
            wE[0] += win * (eyewall + eye + bandW);
            wE[1] += win * (eyewall + eye + bandW);
            wE[2] += win * (eyewall + eye + b.Ref.TcBandJetShare * bandW);
            // wind (faded at the reach)
            double vE = HollandE(s, r * b.Sh);
            double vBody = b.BodySpeed(vE) * ReachTaper(s, r);
            double sg = DMath.Sin(gamma), cg = DMath.Cos(gamma);
            // outward radial unit (east, north) = (sin gamma, cos gamma); cyclonic tangential: NH counter-clockwise = the radial turned left
            double te = -cg * s.Hs, tn = sg * s.Hs;
            double inflow = b.Ref.TcInflowDeg * SkeletonUnits.Deg;
            for (int k = 0; k < 4; k++)
            {
                double f = b.Ref.TcLevelFactor(k);
                double ang = k <= 1 ? inflow : 0.0;
                double ct = DMath.Cos(ang), st = DMath.Sin(ang);
                // tangential with an inward radial share sin(ang)
                windE[k] += f * vBody * (ct * te - st * sg);
                windN[k] += f * vBody * (ct * tn - st * cg);
            }
        }

        // The band forcing 0..1 at body radius r and bearing (clockwise from north at the centre): the principal band (1) and the secondary
        // bands (TcSecondaryBandAmp) as log spirals of the grid-L2 width rule; 0 inside the eyewall zone.
        internal static double BandForcing(SkeletonBody b, in TropicalCycloneState s, double r, double bearing)
        {
            // the frame's cyclonic sense counter-clockwise (south mirrored); bearing -> math angle
            double psi = DMath.HalfPi - bearing;
            if (s.Hs < 0) psi = -psi;
            double band = 0.0, outer = b.BodyLength(s.OuterE);
            for (int k = 0; k < s.Bands; k++)
            {
                double amp = k == 0 ? 1.0 : b.Ref.TcSecondaryBandAmp;
                double v = CycloneTemplates.LogSpiral(r, psi, outer, s.K, s.Phi0 + DMath.TwoPi * k / s.Bands, b.Ref.TcBandTurns * DMath.Pi, s.MinW) * amp;
                if (v > band) band = v;
            }
            return band * DMath.SmoothStep(b.Ref.TcBandStartLo, b.Ref.TcBandStartHi, r / s.RmwM);
        }

        // The TC's pressure anomaly (Pa, reference) at body radius r: Holland's p(r) = p_c + dp exp(-(R/r)^B) relative to the environment,
        // -dp (1 - exp(-(R/r)^B)), tapered to 0 over the last TcPressureTaper of the reach so the cull leaves no step [taper: CLAUDE].
        internal static double PressureE(in TropicalCycloneState s, double r, double radiusBodyToRef)
        {
            double rE = r * radiusBodyToRef;
            double dp = s.DeficitE * s.W;
            double q = rE > 1.0 ? DMath.Pow(s.RmwE / rE, s.B) : 1e9;
            return -dp * (1.0 - DMath.Exp(-q)) * ReachTaper(s, r);
        }

        // 1 inside (1 - TcPressureTaper) of the reach, 0 at the reach (body radius r); the pressure's taper, also on wind, w and vorticity (P19)
        internal static double ReachTaper(in TropicalCycloneState s, double r)
        {
            return 1.0 - DMath.SmoothStep((1.0 - s.PressureTaper) * s.ReachM, s.ReachM, r);
        }

        // The relative vorticity (reference 1/s) of the Holland vortex at body radius r: dv/dr + v / r, by a central difference (Ekman pumping)
        internal static double VorticityE(SkeletonBody b, in TropicalCycloneState s, double r)
        {
            double rE = r * b.Sh;
            if (!(rE > 100.0)) rE = 100.0;
            double h = 0.01 * rE;
            double v = HollandE(s, rE);
            double dv = (HollandE(s, rE + h) - HollandE(s, rE - h)) / (2.0 * h);
            return (dv + v / rE) * s.Hs;
        }
    }
}
