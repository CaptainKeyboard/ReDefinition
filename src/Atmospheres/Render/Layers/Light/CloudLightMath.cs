using System;

namespace ReDefinition.Atmospheres
{
    // The pure maths of the own clouds' light (package T03; the law of master plan 47.1 below): the phase function, the light march's tap layout, the sun's
    // colour through the air and the law of the sun's, the sky's and the ground's light. The shader (ReDefinitionAtmospheresCloudLight.cginc) mirrors every
    // function here; the unit tests judge these.
    //
    // Technique sources: the dual-lobe Henyey-Greenstein phase (Henyey and Greenstein 1941) with the forward lobe for the silver lining; the growing taps of
    // the light march follow Schneider ("The real-time volumetric cloudscapes of Horizon Zero Dawn", SIGGRAPH 2015); the law's sources stand at the law.
    // (Until 2026-11-28 the multiple scattering was the octave approximation of Wrenninge, Kulla and Lundqvist 2013 as applied by Hillaire 2016, with a
    // diffusion term, a cell diffusion and Schneider's powder, their constants fitted.)
    internal static class CloudLightMath
    {
        internal const double InvFourPi = 1.0 / (4.0 * Math.PI);

        // The Henyey-Greenstein function: integrates to 1 over the sphere.
        internal static double Hg(double mu, double g)
        {
            return (1.0 - g * g) / (4.0 * Math.PI * Math.Pow(Math.Max(1.0 + g * g - 2.0 * g * mu, 1e-6), 1.5));
        }

        // The dual-lobe phase function; ecc scales both lobes' g.
        internal static double Phase(double mu, double forwardG, double backG, double forwardWeight, double ecc)
        {
            return forwardWeight * Hg(mu, forwardG * ecc) + (1.0 - forwardWeight) * Hg(mu, backG * ecc);
        }

        // The integral of the phase function over the sphere by the trapezoid rule on mu in [-1, 1]: 2 pi times the integral of p dmu.
        internal static double PhaseIntegral(double forwardG, double backG, double forwardWeight, double ecc, int samples)
        {
            double sum = 0;
            double h = 2.0 / (samples - 1);
            for (int i = 0; i < samples; i++)
            {
                double mu = -1.0 + i * h;
                double w = (i == 0 || i == samples - 1) ? 0.5 : 1.0;
                sum += w * Phase(mu, forwardG, backG, forwardWeight, ecc);
            }
            return 2.0 * Math.PI * sum * h;
        }

        // The edges of the light march's steps along a span of length `length` with `steps` taps whose sizes grow by `ratio`: the tap i covers
        // [edges[i], edges[i + 1]] and is read at its middle. ratio 1 gives equal steps.
        internal static double[] TapEdges(double length, int steps, double ratio)
        {
            var edges = new double[steps + 1];
            double norm = ratio == 1.0 ? steps : (Math.Pow(ratio, steps) - 1.0) / (ratio - 1.0);
            double gain = 1.0;
            for (int i = 0; i < steps; i++)
            {
                edges[i + 1] = edges[i] + length * gain / norm;
                gain *= ratio;
            }
            return edges;
        }

        // The ambient floor in the units of the source function: a share of the sun's light scattered isotropically (sun luminance / 4 pi).
        internal static double AmbientFloor(double floorShare, double sunLuminance)
        {
            return floorShare * sunLuminance * InvFourPi;
        }

        // The share of the sun's light that reaches a point after the air above it (mirrors SunAir of the shader): Beer-Lambert with the extinction
        // tauZenith (per channel, at sea level along the zenith), the airmass of Kasten and Young (1989, Applied Optics 28: 1 / (sin h +
        // 0.50572 (h + 6.07995 deg)^-1.6364)) and the air thinning exponentially with the altitude. Zero for a sun below the horizon.
        // whiteBalance (T03v2): the frame's sun colour is the colour of the sun at the zenith above the point (the white point of the exposure); only the
        // air path beyond the zenith's reddens it, so the air mass enters as (m - 1). Without it the sun is yellow already at 35 degrees (a cloud top in
        // the sun comes out sand-beige, 0.69 blue-to-red) because the frame's colour is then counted as outside the air and a camera or an eye would
        // have removed that cast again.
        internal static double SunAir(double sinElevation, double tauZenith, double altitudeM, double scaleHeightM, bool whiteBalance = false)
        {
            return SunAir(sinElevation, tauZenith, scaleHeightM, 0.0, 1.0, altitudeM, whiteBalance);
        }

        // The same with the air in two components (E40; the shader's SunAir): the Rayleigh share tauZenith with its scale height and the aerosol share tauMieZenith with
        // its own, each the vertical optical depth above sea level of one channel. The aerosol component is grey in Scatterer's air (one scalar for the three channels).
        internal static double SunAir(double sinElevation, double tauZenith, double scaleHeightM, double tauMieZenith, double mieHeightM, double altitudeM, bool whiteBalance = false)
        {
            if (scaleHeightM <= 0.0) return 1.0;
            double s = Math.Max(-1.0, Math.Min(1.0, sinElevation));
            double elevation = Math.Asin(s) * 180.0 / Math.PI;
            double airmass = 1.0 / (Math.Max(s, 0.0) + 0.50572 * Math.Pow(Math.Max(elevation + 6.07995, 0.05), -1.6364));
            if (whiteBalance) airmass = Math.Max(airmass - 1.0, 0.0);
            double h = Math.Max(altitudeM, 0.0);
            double tau = tauZenith * Math.Exp(-h / scaleHeightM) + Math.Max(tauMieZenith, 0.0) * Math.Exp(-h / Math.Max(mieHeightM, 1.0));
            double t = Math.Max(0.0, Math.Min(1.0, (s + 0.02) / 0.02));
            return Math.Exp(-tau * airmass) * t * t * (3.0 - 2.0 * t);
        }

        // The floor of the camera's air share (E40): below it the division that takes the camera's air out of Scatterer's sun colour would blow the colour up
        // (a camera in the shadow of the horizon, where the share goes to zero).
        internal const double CameraAirFloor = 0.05;

        // The factor that takes the air above the viewer out of a sun colour that Scatterer filtered through it (E40): the colour of the pass is the colour the sun
        // has outside the air, the shader puts the air above each sample back. One channel; the colour is capped at the unextinguished sun by the caller.
        internal static double CameraAirFactor(double sinElevation, double tauZenith, double scaleHeightM, double tauMieZenith, double mieHeightM, double altitudeM, bool whiteBalance = false)
        {
            return 1.0 / Math.Max(SunAir(sinElevation, tauZenith, scaleHeightM, tauMieZenith, mieHeightM, altitudeM, whiteBalance), CameraAirFloor);
        }

        // The share of a light's flux that passes a non-absorbing cloud of the optical depth tau as diffuse light: the two-stream transmission 1 / (1 + decay tau)
        // (it scatters what it takes from the direct beam onwards, so the flux below it is not exp(-tau)). Read by the scene's light under the clouds (OwnCloudProbeLight).
        internal static double OtherLayersTransmission(double tauOther, double decay)
        {
            return 1.0 / (1.0 + Math.Max(decay, 0.0) * Math.Max(tauOther, 0.0));
        }

        // ---- THE LAW (master plan 47.1 (A), the third design D3 with D3.10; the shader's LawStreams, LawLeak, LawSource, LawBeam, LawLight and LightSource's sky part) ----
        //
        // The cloud is the delta-scaled medium (Joseph, Wiscombe, Weinman 1976): the forward peak's share f = g^2 of the scattering counts as not scattered, every optical
        // depth is the scaled one (what the march sees through; the layers' extinctions are that medium's), g' = g / (1 + g), gamma = 3 (1 - g') / 4. The diffuse light is
        // the Eddington two-stream's (Meador and Weaver 1980) with a transverse leak for a cloud of finite width; the beam the first scattering and the forward peak's.
        // No fitted constant. Measured against photon walks that follow every scattering order (tools/weather_metrics/light_mc_slab.py, light_mc_sphere.py; the
        // tests hold a table of them): decks' tops 0.93 to 1.09 of the walk, single clouds from the lit front to 120 degrees 0.86 to 1.48 (the model before: 0.5 to 9.3).

        // The medium of a dual-lobe phase function: g the mean cosine, F the forward peak's share, Gs and Gamma the scaled medium's asymmetry and two-stream coefficient.
        internal struct LightMedium
        {
            public double G, F, Gs, Gamma, ForwardG, BackG, ForwardWeight;
        }

        internal static LightMedium MediumOf(double forwardG, double backG, double forwardWeight)
        {
            double g = forwardWeight * forwardG + (1.0 - forwardWeight) * backG;
            double gs = g / (1.0 + g);
            return new LightMedium { G = g, F = g * g, Gs = gs, Gamma = 0.75 * (1.0 - gs), ForwardG = forwardG, BackG = backG, ForwardWeight = forwardWeight };
        }

        // The streams F+ (back toward the lit surface) and F- (onward) at the depth t of a cloud of the depth T under the incidence mu0 with the transverse leak, per unit
        // of the light's irradiance on a plane facing it: gamma1 = gamma + leak, gamma2 = gamma, gamma3 = (2 - 3 g' mu0) / 4, single-scattering albedo 1, F-(0) = 0,
        // F+(T) = 0. Without a leak (k T below 0.01) the conservative closed form (the general solution divides by k there).
        internal static void Streams(double t, double T, double mu0, double leak, LightMedium m, out double fp, out double fm)
        {
            double gam = m.Gamma;
            double g3 = 0.25 * (2.0 - 3.0 * m.Gs * mu0);
            double im = 1.0 / mu0;
            double k = Math.Sqrt(leak * (2.0 * gam + leak));
            double e = Math.Exp(-t * im);
            if (k * T < 0.01)
            {
                double kk = gam * mu0 - g3;
                double c = -mu0 * ((1.0 + kk) - kk * Math.Exp(-T * im)) / (1.0 + gam * T);
                fp = gam * c * t - mu0 * kk * e + c + mu0 * (1.0 + kk);
                fm = fp - (mu0 * e + c);
                return;
            }
            double g1 = gam + leak, g4 = 1.0 - g3;
            double det = gam * gam - (g1 + im) * (g1 - im);
            if (Math.Abs(det) < 1e-5) det = det < 0.0 ? -1e-5 : 1e-5;
            double a = (-g3 * (g1 - im) - gam * g4) / det;
            double b = (-(g1 + im) * g4 - gam * g3) / det;
            double rp = (g1 - k) / gam, rm = (g1 + k) / gam;
            double eT = Math.Exp(-k * T), eb = Math.Exp(-T * im);
            double d2 = rp * eT * eT - rm;
            double c1 = (-b * eT + rm * a * eb) / d2;
            double c2 = (-a * eb * rp * eT + b) / d2;
            double e1 = Math.Exp(-k * (T - t)), e2 = Math.Exp(-k * t);
            fp = c1 * e1 + c2 * e2 + a * e;
            fm = c1 * rp * e1 + c2 * rm * e2 + b * e;
        }

        // The leak of a cloud of the optical half width ta: the diffusion equation's fundamental mode across a column (the Bessel function's first zero, 2.405) with
        // Marshak's extrapolation length 2 / (3 (1 - g')).
        internal static double Leak(double ta, LightMedium m)
        {
            double b = 2.405 / (ta + 2.0 / (3.0 * (1.0 - m.Gs)));
            return b * b / (2.0 * m.Gamma);
        }

        // The Eddington source toward a viewer whose cosine to the lit surface's normal is mView, per unit extinction.
        internal static double Source(double fp, double fm, double mView, LightMedium m)
        {
            return Math.Max((fp + fm) / (2.0 * Math.PI) + 3.0 * m.Gs * (fp - fm) * mView / (4.0 * Math.PI), 0.0);
        }

        // The beam: the first scattering and the forward peak's scatterings. ts the optical depth toward the light, tr back along the ray; x = f (ts + tr) / (1 - f) the
        // mean number of forward-peak scatterings on that way (Poisson); the orders 0 and 1 with the forward lobe at g1 and g1^2, the rest at g1^4; per unit extinction
        // of the scaled medium (hence the 1 / (1 - f)).
        internal static double Beam(double mu, double ts, double tr, LightMedium m)
        {
            double x = m.F * (ts + tr) / (1.0 - m.F);
            double g1 = m.ForwardG, g2 = g1 * g1;
            double h3 = Hg(mu, g2 * g2);
            double forward = Math.Exp(-x) * (Hg(mu, g1) + x * Hg(mu, g2) - (1.0 + x) * h3) + h3;
            return Math.Exp(-ts) * (m.ForwardWeight * forward + (1.0 - m.ForwardWeight) * Hg(mu, m.BackG)) / (1.0 - m.F);
        }

        // The weight of the local incidence: the damping of the diffusion's second mode in a cloud of the optical half width ta (a cloud thinner than its transport
        // path spreads the light over itself and has no local incidence).
        internal static double IncidenceWeight(double ta, LightMedium m)
        {
            return 1.0 / (1.0 + (4.0 / 3.0) / ((1.0 - m.Gs) * ta));
        }

        // The far mean's incidence: the Lambert sphere's mean at the phase angle whose cosine is cosAlpha (1: the light behind the viewer).
        internal static double FarIncidence(double cosAlpha)
        {
            double ca = Math.Max(-1.0, Math.Min(1.0, cosAlpha)), alpha = Math.Acos(ca);
            return Math.Max(0.05, Math.Min(1.0, (2.0 / 3.0) * (Math.Sqrt(1.0 - ca * ca) + (Math.PI - alpha) * ca) / Math.PI));
        }

        // The cloud at a sample as the law sees it (the shader's LawCloud).
        internal struct LawCloud
        {
            // Tn the optical depth to the cloud's nearest surface, T the cloud's along the lit normal, Ta its optical half width, Nu the lit normal's vertical share,
            // Cover the cover share (the leak is the cloud's times 1 - Cover), FarW the far mean's weight, TrLayer the ray's optical depth inside the layer so far.
            public double Tn, T, Ta, Nu, Cover, FarW, TrLayer;
        }

        // One light's source at a sample per unit of its irradiance, D + beam (the shader's LawLight). sinE the light's elevation sine at the sample, mu the cosine
        // between the ray and the light, dUp and dSh the ray's components along the vertical and along the light's horizontal direction, ts the optical depth toward
        // the light through everything, tsOwn its part inside the sample's own cloud (the rest counts as a deck above, lit at the light's sine), tr along the ray.
        internal static double Light(LawCloud c, double sinE, double mu, double dUp, double dSh, double ts, double tsOwn, double tr, LightMedium m)
        {
            sinE = Math.Max(1e-3, Math.Min(1.0, sinE));
            double cosE = Math.Max(Math.Sqrt(1.0 - sinE * sinE), 1e-3);
            tsOwn = Math.Min(tsOwn, ts);
            double tsOther = ts - tsOwn;
            double mi = Math.Max(0.05, Math.Min(1.0, (c.Tn + 0.01) / (tsOwn + 0.01)));
            double tsBeam = ts, beamShare = 1.0;
            if (c.FarW > 0.0)
            {
                // The far mean: the sample stands for a whole cloud; of its visible surface the share p is lit, the rest lies a chord (4/3 ta) deeper: one beam at
                // the lit share's depth times p + (1 - p) exp(-4/3 ta) (the deeper share's lobes taken as the lit share's).
                double ca = Math.Max(-1.0, Math.Min(1.0, -mu));
                double p = 0.5 * (1.0 + ca);
                mi += (FarIncidence(ca) - mi) * c.FarW;
                tsOwn += c.TrLayer * c.FarW;
                tsBeam = ts + c.FarW * c.TrLayer;
                beamShare = 1.0 + (p + (1.0 - p) * Math.Exp(-(4.0 / 3.0) * c.Ta) - 1.0) * c.FarW;
            }
            double beam = Beam(mu, tsBeam, tr, m) * beamShare;
            double mie = 1.0 - IncidenceWeight(c.Ta, m) * (1.0 - mi);
            double t = mie * tsOwn + sinE * tsOther;
            double total = Math.Max(c.T, mie * tsOwn) + sinE * tsOther;
            double fp, fm;
            Streams(t, total, mie, Leak(c.Ta, m) * (1.0 - c.Cover), m, out fp, out fm);
            double side = Math.Sqrt(Math.Max(0.0, 1.0 - c.Nu * c.Nu));
            double nb = Math.Max(-side, Math.Min(side, (mi - c.Nu * sinE) / cosE));
            double mView = -(c.Nu * dUp + nb * dSh);
            return Source(fp, fm, mView, m) + beam;
        }

        // The sky's and the ground's light at a sample, as shares of the sky's and the ground's radiance (the radiance of a white card under each): the conservative
        // streams under a uniform sky at the vertical column through the sample, tuV the optical depth up to the cloud's surface, tb down to its base, dUp the ray's
        // vertical component. Under equal radiances the two shares add up to 1 at every depth (the equilibrium of a conservative medium).
        internal static void SkyShares(double tuV, double tb, double dUp, LightMedium m, out double sky, out double ground)
        {
            double inv = 1.0 / (1.0 + m.Gamma * (tuV + tb));
            double aniso = 0.75 * m.Gs * dUp * inv;
            sky = Math.Max((0.5 + m.Gamma * tb) * inv + aniso, 0.0);
            ground = Math.Max((0.5 + m.Gamma * tuV) * inv - aniso, 0.0);
        }
    }
}
