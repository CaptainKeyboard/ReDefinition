using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Field
{
    // Item 2 step 3 (konzepte/2.md section 8): the compositing twin against its algebra, its level invariance and sampling over a real field.
    [TestClass]
    public class FarCompositeTests
    {
        private const double Kc = 0.4, MC = 0.5;
        // the renewal length l in units of the field's correlation length (the lag of 1/e): measured 12-01 (PRUEFPROTOKOLL 489) the best fit is 1.5 at
        // f 0.6 and 2.3 to 2.7 at f 0.3; 2 holds every case within 0.023
        private const double RenewalFactor = FarComposite.RenewalPerCorrelation;

        // The march with sigma_eff gives exactly 1 - a (1 - T_b) and the emission a T_b sigma_b (to the step's order).
        [TestMethod]
        public void TheEffectiveExtinctionCompositesAsOpaqueCover()
        {
            double[] table = HeightLaw.BuildTable(Kc, MC);
            foreach (double f in new[] { 0.2, 0.5, 0.9 })
                foreach (double w in new[] { 0.05, 0.5, 1.0 })
                {
                    double zf = HeightLaw.Zf(f, f), a = HeightLaw.A(table, f), m = 0.1;
                    double cover = FarComposite.Cover(zf, m, w);
                    const int n = 4000;
                    double heightM = 1000.0, sigma = 3.0 / heightM, ds = heightM / n;
                    var s = FarComposite.Span.Entry;
                    double tbDirect = 1.0;
                    for (int i = 0; i < n; i++)
                    {
                        double hv = (i + 0.5) / n;
                        double aH = HeightLaw.InsideMean(hv, m, w, 0.0, zf, Kc, a, 1.0);
                        FarComposite.Step(ref s, cover, aH, sigma, ds, 0.0, 0.0, 1.0);
                        tbDirect *= Math.Exp(-sigma * aH / Math.Max(cover, 1e-12) * ds);
                    }
                    double expected = 1.0 - cover * (1.0 - tbDirect);
                    Assert.AreEqual(expected, s.T, 2e-3, "f " + f + ", w " + w);
                    // the emission with a unit source is what the layer takes out of the light: 1 - T
                    Assert.AreEqual(1.0 - s.T, s.Emission, 2e-3, "f " + f + ", w " + w + ": the emission");
                }
        }

        // E[a] = f at every level of the field's mip (the share holds from near to far): m ~ N(0, 1 - w), a = Phi((z_f - m) / sqrt(w)).
        [TestMethod]
        public void TheCoverMeansTheWeathersShareAtEveryLevel()
        {
            foreach (double f in new[] { 0.1, 0.3, 0.6, 0.9 })
                foreach (double w in new[] { 0.02, 0.1, 0.3, 0.6, 0.95 })
                {
                    double zf = HeightLaw.Zf(f, f), sm = Math.Sqrt(1.0 - w), sum = 0.0, wsum = 0.0;
                    for (int i = -400; i <= 400; i++)
                    {
                        double x = i * 0.02, wt = CloudField.Density(x);
                        sum += wt * FarComposite.Cover(zf, sm * x, w);
                        wsum += wt;
                    }
                    Assert.AreEqual(CloudField.Phi(zf), sum / wsum, 0.005 * f, "f " + f + ", w " + w);
                }
        }

        // Against a real field (a 256^2 tile, slope -3) in footprint boxes of 4, 8 and 16 texels, seen from above: the model's 1 - a (1 - T_b) from the
        // box's mean and residual variance against the mean of the box's columns' own transmittance (exp(-tau eta) inside, 1 outside).
        [TestMethod]
        public void FromAboveTheModelMatchesTheFieldsColumnsInFootprints()
        {
            const int size = 256;
            double[] g = Tile(size, 21u);
            double[] table = HeightLaw.BuildTable(Kc, MC);
            double worstMean = 0.0; string at = "";
            foreach (double f in new[] { 0.3, 0.6, 0.9 })
                foreach (int box in new[] { 4, 8, 16 })
                    foreach (double tau in new[] { 1.0, 5.0 })
                    {
                        double zf = HeightLaw.Zf(f, f), a = HeightLaw.A(table, f);
                        double errSum = 0.0; int boxes = 0;
                        for (int by = 0; by + box <= size; by += box)
                            for (int bx = 0; bx + box <= size; bx += box)
                            {
                                double mean = 0.0, truth = 0.0;
                                for (int y = by; y < by + box; y++)
                                    for (int x = bx; x < bx + box; x++) mean += g[y * size + x];
                                mean /= box * box;
                                double var = 0.0;
                                for (int y = by; y < by + box; y++)
                                    for (int x = bx; x < bx + box; x++)
                                    {
                                        double v = g[y * size + x];
                                        var += (v - mean) * (v - mean);
                                        truth += v < zf ? Math.Exp(-tau * HeightLaw.Eta(v, zf, Kc, a, 1.0)) : 1.0;
                                    }
                                var /= box * box;
                                truth /= box * box;
                                double alpha, model = HeightLaw.SpanTransmittance(mean, var, zf, Kc, a, 1.0, tau / 1000.0, 1000.0, 1.0, 0.05, out alpha);
                                errSum += model - truth;
                                boxes++;
                            }
                        double bias = errSum / boxes;
                        if (Math.Abs(bias) > Math.Abs(worstMean)) { worstMean = bias; at = "f " + f + ", box " + box + ", tau " + tau; }
                    }
            Console.WriteLine("from above, the model against the field's columns: the worst mean bias over the boxes " + worstMean.ToString("0.0000") + " at " + at);
            Assert.IsTrue(Math.Abs(worstMean) < 0.02, "bias " + worstMean + " at " + at);
        }

        // Slant rays through the layer over the real field (mu 0.5 and 0.25): the march with the renewal at the field's correlation length against the
        // rays' own transmittance (inside where the ray's height lies under the top at its place), the far limit (the whole field one footprint).
        [TestMethod]
        public void SlantRaysRenewTheBodyColumnsAtTheFieldsCorrelationLength()
        {
            const int size = 256;
            double[] g = Tile(size, 33u);
            double[] table = HeightLaw.BuildTable(Kc, MC);
            const double texelM = 50.0, heightM = 1000.0;
            double corrM = CorrelationLength(g, size) * texelM;
            var rng = new Random(5);
            double worst = 0.0; string at = "";
            foreach (double f in new[] { 0.3, 0.6 })
                foreach (double mu in new[] { 0.5, 0.25 })
                {
                    double zf = HeightLaw.Zf(f, f), a = HeightLaw.A(table, f), sigma = 3.0 / heightM;
                    double sinT = Math.Sqrt(1.0 - mu * mu);
                    // the truth: 2000 rays from random places, each marched in 400 steps through the layer's height
                    const int rays = 2000, steps = 400;
                    double truth = 0.0;
                    for (int r = 0; r < rays; r++)
                    {
                        double x0 = rng.NextDouble() * size * texelM, y0 = rng.NextDouble() * size * texelM, az = rng.NextDouble() * 2.0 * Math.PI;
                        double len = heightM / mu, ds = len / steps, tauR = 0.0;
                        for (int i = 0; i < steps; i++)
                        {
                            double s = (i + 0.5) * ds, hv = s * mu / heightM, h = s * sinT;
                            double gv = Bilinear(g, size, (x0 + h * Math.Cos(az)) / texelM, (y0 + h * Math.Sin(az)) / texelM);
                            if (gv < zf && hv < HeightLaw.Eta(gv, zf, Kc, a, 1.0)) tauR += sigma * ds;
                        }
                        truth += Math.Exp(-tauR);
                    }
                    truth /= rays;
                    // the model, far limit (m 0, w 1), at renewal lengths k x the correlation length
                    double cover = FarComposite.Cover(zf, 0.0, 1.0);
                    string line = "slant f " + f + ", mu " + mu + ": rays " + truth.ToString("0.000") + "; model at l = k x " + corrM.ToString("0") + " m:";
                    foreach (double k in new[] { 1.0, 2.0, 3.0, 4.0, 6.0, RenewalFactor })
                    {
                        var st = FarComposite.Span.Entry;
                        double dsM = heightM / mu / steps;
                        for (int i = 0; i < steps; i++)
                        {
                            double hv = (i + 0.5) * dsM * mu / heightM;
                            double aH = HeightLaw.InsideMean(hv, 0.0, 1.0, 0.0, zf, Kc, a, 1.0);
                            FarComposite.Step(ref st, cover, aH, sigma, dsM, dsM * sinT, k * corrM, 0.0);
                        }
                        line += " k " + k + " " + st.T.ToString("0.000");
                        if (k == RenewalFactor)
                        {
                            double d = Math.Abs(st.T - truth);
                            if (d > worst) { worst = d; at = "f " + f + ", mu " + mu; }
                        }
                    }
                    Console.WriteLine(line);
                }
            Assert.IsTrue(worst < 0.03, "slant worst " + worst + " at " + at);
        }

        // P(shadow | gap) against correlated samples.
        [TestMethod]
        public void TheShadowInAGapMatchesCorrelatedSamples()
        {
            var rng = new Random(13);
            foreach (double rho in new[] { 0.0, 0.4, 0.8 })
                foreach (double zc in new[] { -0.5, 0.3 })
                {
                    double zg = 0.2;
                    int gaps = 0, shaded = 0;
                    for (int i = 0; i < 200000; i++)
                    {
                        double x = Normal(rng), y = rho * x + Math.Sqrt(1.0 - rho * rho) * Normal(rng);
                        // x the caster's place, y the gap's
                        if (y >= zg) { gaps++; if (x < zc) shaded++; }
                    }
                    Assert.AreEqual(shaded / (double)gaps, FarComposite.ShadowGivenGap(zc, zg, rho), 0.01, "rho " + rho + ", z_c " + zc);
                }
        }

        private static double[] Tile(int size, uint seed)
        {
            double[] g = CloudField.Gaussian(size, size * 50.0, -3.0, 200.0, size * 50.0 / 2.0, seed, 0.0);
            double mean = g.Average(), sd = Math.Sqrt(g.Select(x => (x - mean) * (x - mean)).Average());
            for (int i = 0; i < g.Length; i++) g[i] = (g[i] - mean) / sd;
            return g;
        }

        // the lag (texels) at which the field's autocorrelation along x falls to 1/e
        private static double CorrelationLength(double[] g, int size)
        {
            for (int lag = 1; lag < size / 2; lag++)
            {
                double c = 0.0;
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++) c += g[y * size + x] * g[y * size + (x + lag) % size];
                c /= size * size;
                if (c < Math.Exp(-1.0)) return lag;
            }
            return size / 2;
        }

        private static double Bilinear(double[] g, int size, double x, double y)
        {
            x = ((x % size) + size) % size; y = ((y % size) + size) % size;
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            int x1 = (x0 + 1) % size, y1 = (y0 + 1) % size;
            double a = g[y0 * size + x0] * (1 - fx) + g[y0 * size + x1] * fx, b = g[y1 * size + x0] * (1 - fx) + g[y1 * size + x1] * fx;
            return a * (1 - fy) + b * fy;
        }

        private static double Normal(Random r)
        {
            double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }
    }
}
