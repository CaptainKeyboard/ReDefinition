using System;
using AtmoSim.Core;

namespace ReDefinition.Atmospheres.Skeleton
{
    // A TROPICAL CYCLONE (NEW; S0-PLAN P18 Out "TC (Holland + bands)"; P2-v4 4.0 point 1 "tropical cyclones (Holland wind profile +
    // explicit spiral-band forcing)", 4.1 "TC arms: explicit band forcing in the TC template (principal band, 2-4 outer bands as log spirals
    // with sourced crossing angle and spacing)"). The old code had no TC (PRE-P18 section 1).
    // Wind: Holland 1980 (plan-cited, P2 46): v(r) = sqrt((B dp / rho) (R/r)^B exp(-(R/r)^B) + (r f / 2)^2) - r f / 2, evaluated in
    // REFERENCE-EQUIVALENT units (r_E = r s_h, f_E, dp_E) and returned in body m/s (x s_t / s_h). The formula is written from the plan's
    // citation; the paper was not read here (named in the report).
    // Bands: the ported LogSpiral (old ST 269-290) with k = tan(crossing angle) (Claude's 15 deg, open); one principal band (amplitude 1) and
    // 1-4 secondary bands (0.5), phases evenly spread; the band count 2-5 is D-P14-1 (3)'s Claude proposal.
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
    }

    internal static class TropicalCyclones
    {
        internal static TropicalCycloneState Build(SkeletonBody b, int hs, double lat, double lon, ulong hash, double w)
        {
            var s = new TropicalCycloneState();
            s.Hs = hs;
            s.LatC = lat;
            s.LonC = lon;
            s.SinLatC = DMath.Sin(lat);
            s.CosLatC = DMath.Cos(lat);
            s.RmwE = SkeletonReference.TcRmwMinE + (SkeletonReference.TcRmwMaxE - SkeletonReference.TcRmwMinE) * Hash.Draw(hash, 10);
            s.DeficitE = SkeletonReference.TcDeficitMinE + (SkeletonReference.TcDeficitMaxE - SkeletonReference.TcDeficitMinE) * Hash.Draw(hash, 11);
            s.B = SkeletonReference.TcHollandBMin + (SkeletonReference.TcHollandBMax - SkeletonReference.TcHollandBMin) * Hash.Draw(hash, 12);
            s.W = w;
            s.Bands = SkeletonReference.TcBandsMin + (int)DMath.Floor((SkeletonReference.TcBandsMax - SkeletonReference.TcBandsMin + 1) * Hash.Draw(hash, 13));
            if (s.Bands > SkeletonReference.TcBandsMax) s.Bands = SkeletonReference.TcBandsMax;
            s.K = DMath.Sin(SkeletonReference.TcCrossingAngleDeg * SkeletonReference.Deg) / DMath.Cos(SkeletonReference.TcCrossingAngleDeg * SkeletonReference.Deg);
            s.Phi0 = DMath.TwoPi * Hash.Draw(hash, 14);
            s.OuterE = s.RmwE * (SkeletonReference.TcBandOuterMin + (SkeletonReference.TcBandOuterMax - SkeletonReference.TcBandOuterMin) * Hash.Draw(hash, 15));
            s.RmwM = b.BodyLength(s.RmwE);
            s.ReachM = 1.5 * b.BodyLength(s.OuterE);
            s.MinW = b.MinWidthM;
            return s;
        }

        // the Coriolis parameter (1/s, reference) at a latitude, with the 12-degree cap's magnitude as a floor
        internal static double CoriolisE(double latRad)
        {
            double f = 2.0 * SkeletonReference.OmegaE * DMath.Sin(latRad);
            double cap = 2.0 * SkeletonReference.OmegaE * DMath.Sin(SkeletonReference.CoriolisCapDeg * SkeletonReference.Deg);
            double a = f < 0.0 ? -f : f;
            return a < cap ? (latRad < 0.0 ? -cap : cap) : f;
        }

        // Holland tangential speed (reference m/s, >= 0) at reference radius rE
        internal static double HollandE(in TropicalCycloneState s, double rE)
        {
            if (!(rE > 1.0)) return 0.0;
            double f = DMath.Abs(CoriolisE(s.LatC));
            double q = DMath.Pow(s.RmwE / rE, s.B);
            double dp = s.DeficitE * s.W;
            double a = s.B * dp / SkeletonReference.AirDensityE * q * DMath.Exp(-q);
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
            double ew = (rn - 1.0) / 0.3;
            double eyewall = SkeletonReference.WTcEyewallE * DMath.Exp(-ew * ew);
            double eye = SkeletonReference.WTcEyeE * (1.0 - DMath.SmoothStep(0.3, 0.8, rn));
            // bands: the frame's cyclonic sense counter-clockwise (south mirrored); bearing (clockwise from north) -> math angle
            double psi = DMath.HalfPi - bearing;
            if (s.Hs < 0) psi = -psi;
            double band = 0.0, outer = b.BodyLength(s.OuterE);
            for (int k = 0; k < s.Bands; k++)
            {
                double amp = k == 0 ? 1.0 : 0.5;
                double v = CycloneTemplates.LogSpiral(r, psi, outer, s.K, s.Phi0 + DMath.TwoPi * k / s.Bands, 2.5 * DMath.Pi, s.MinW) * amp;
                if (v > band) band = v;
            }
            // the bands start outside the eyewall (inner 2 RMW have the eyewall only)
            band *= DMath.SmoothStep(1.5, 2.5, rn);
            double bandW = SkeletonReference.WTcBandE * band;
            double win = s.W;
            wE[0] += win * (eyewall + eye + bandW);
            wE[1] += win * (eyewall + eye + bandW);
            wE[2] += win * (eyewall + eye + 0.3 * bandW);
            // wind
            double vE = HollandE(s, r * b.Sh);
            double vBody = b.BodySpeed(vE);
            double sg = DMath.Sin(gamma), cg = DMath.Cos(gamma);
            // outward radial unit (east, north) = (sin gamma, cos gamma); cyclonic tangential: NH counter-clockwise = the radial turned left
            double te = -cg * s.Hs, tn = sg * s.Hs;
            double inflow = SkeletonReference.TcInflowDeg * SkeletonReference.Deg;
            for (int k = 0; k < 4; k++)
            {
                double f = k == 0 ? 0.85 : (k == 1 ? 1.0 : (k == 2 ? 0.8 : -0.15));
                double ang = k <= 1 ? inflow : 0.0;
                double ct = DMath.Cos(ang), st = DMath.Sin(ang);
                // tangential with an inward radial share sin(ang)
                windE[k] += f * vBody * (ct * te - st * sg);
                windN[k] += f * vBody * (ct * tn - st * cg);
            }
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
