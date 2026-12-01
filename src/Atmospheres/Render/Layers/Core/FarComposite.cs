using System;

namespace ReDefinition.Atmospheres
{
    // ITEM 2 (konzepte/2.md section 3), THE CPU TWIN: deterministic compositing of the unresolved field as opaque coverage, one formula near and far.
    // Per sample of a layer at relative height hv, with the footprint's field mean m and residual variance w (G = m + residual):
    //   a   = Phi((z_f - m) / sqrt(w))           the column cover (the share of the footprint with a body)
    //   a_h = FieldInsideMean(hv)                 the share inside at this height (HeightLaw)
    //   sigma_b = sigma_body a_h / a              the body's mean density at this height given a body column
    //   sigma_eff = a sigma_b T_b / (1 - a + a T_b)   with T_b the body columns' running transmittance, reset at the layer's entry
    // so that the ordinary march gives T = 1 - a (1 - T_b) and the emission a T_b sigma_b S. On a slant ray T_b relaxes toward 1 by the horizontal path:
    //   T_b += (1 - T_b) (1 - exp(-ds_h / l)), l the class's correlation length (from above exact maximum overlap, toward the limb the random chord law).
    // Pure; the shader port follows (the I1 step).
    internal static class FarComposite
    {
        // The renewal length l in units of the field's correlation length (its autocorrelation's 1/e lag): FarCompositeTests against slant rays over a real
        // field (12-01, PRUEFPROTOKOLL 489): the best fit 1.5 (f 0.6) to 2.7 (f 0.3), 2 within 0.023 everywhere; the share's dependence is open (TUNING).
        internal const double RenewalPerCorrelation = 2.0;

        internal static double Cover(double zf, double m, double w)
        {
            if (w <= 1e-12) return m < zf ? 1.0 : 0.0;
            return CloudField.Phi((zf - m) / Math.Sqrt(w));
        }

        // One layer's march state: T the total transmittance since the layer's entry (relative), Tb the body columns' own.
        internal struct Span
        {
            internal double T, Tb, Emission;
            internal static Span Entry { get { return new Span { T = 1.0, Tb = 1.0 }; } }
        }

        // One step of length ds (m) with horizontal part dsH (m): the body's density sigmaBody (1/m) at this height, the cover a and the inside share
        // aH, the source S (the light, any unit), the class's correlation length lM. Returns the effective extinction the march used.
        internal static double Step(ref Span s, double a, double aH, double sigmaBody, double ds, double dsH, double lM, double source)
        {
            // the slant ray meets new columns: the body columns' transmittance relaxes toward 1 by the horizontal path
            if (dsH > 0.0 && lM > 0.0) s.Tb += (1.0 - s.Tb) * (1.0 - Math.Exp(-dsH / lM));
            if (a <= 0.0) return 0.0;
            double sigmaB = sigmaBody * aH / a;
            double denom = 1.0 - a + a * s.Tb;
            double sigmaEff = denom > 1e-12 ? a * sigmaB * s.Tb / denom : 0.0;
            // the march's own update (midpoint-free, exact for a constant step): the total and the body columns'
            s.Emission += s.T * (1.0 - Math.Exp(-sigmaEff * ds)) * source;
            s.T *= Math.Exp(-sigmaEff * ds);
            s.Tb *= Math.Exp(-sigmaB * ds);
            return sigmaEff;
        }

        // P(shadow | gap) (konzepte/2.md section 5, to item 4): a surface pixel in a gap (outside the cover a_g at its place) shaded by a body at the
        // caster's place h tan(z) away (cover a_c), the two places' field correlation rho: (a_c - Phi2(z_c, z_g; rho)) / (1 - a_g), with z the inside
        // thresholds (the footprints' w = 0 limit; a w > 0 footprint scales them by sqrt(w)).
        internal static double ShadowGivenGap(double zc, double zg, double rho)
        {
            double ac = CloudField.Phi(zc), ag = CloudField.Phi(zg);
            if (ag >= 1.0 - 1e-9) return 0.0;
            return Math.Max(0.0, (ac - BivariatePhi(zc, zg, rho)) / (1.0 - ag));
        }

        // The bivariate standard normal distribution P(X < x, Y < y; rho) by Gauss-Legendre over the correlation (Drezner and Wesolowsky 1990's form:
        // Phi(x) Phi(y) + (1 / 2 pi) integral over r from 0 to rho of exp(-(x^2 - 2 r x y + y^2) / (2 (1 - r^2))) / sqrt(1 - r^2) dr).
        internal static double BivariatePhi(double x, double y, double rho)
        {
            double[] gx = { -0.9739065285171717, -0.8650633666889845, -0.6794095682990244, -0.4333953941292472, -0.1488743389816312,
                            0.1488743389816312, 0.4333953941292472, 0.6794095682990244, 0.8650633666889845, 0.9739065285171717 };
            double[] gw = { 0.0666713443086881, 0.1494513491505806, 0.2190863625159820, 0.2692667193099963, 0.2955242247147529,
                            0.2955242247147529, 0.2692667193099963, 0.2190863625159820, 0.1494513491505806, 0.0666713443086881 };
            double sum = 0.0;
            for (int i = 0; i < gx.Length; i++)
            {
                double r = 0.5 * rho * (gx[i] + 1.0);
                double q = 1.0 - r * r;
                sum += gw[i] * Math.Exp(-(x * x - 2.0 * r * x * y + y * y) / (2.0 * q)) / Math.Sqrt(q);
            }
            return CloudField.Phi(x) * CloudField.Phi(y) + 0.5 * rho * sum / (2.0 * Math.PI);
        }
    }
}
