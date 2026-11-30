using System;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // N1 (WOLKEN-KONZEPT, the flow field in the maps): the kinematic fields on the sphere and the wind of every height from one Sample.
    [TestClass]
    public class FlowFieldTests
    {
        private const double A = 600000.0;

        private static void Grid(int w, int h, Func<double, double, double> east, Func<double, double, double> north, out float[] e, out float[] n)
        {
            e = new float[w * h];
            n = new float[w * h];
            for (int j = 0; j < h; j++)
            {
                double phi = FlowField.RowLatRad(j, h);
                for (int i = 0; i < w; i++)
                {
                    double lam = (-180.0 + (i + 0.5) * 360.0 / w) * Math.PI / 180.0;
                    e[j * w + i] = (float)east(phi, lam);
                    n[j * w + i] = (float)north(phi, lam);
                }
            }
        }

        // A solid-body rotation u = U cos(phi) has the vorticity 2 U sin(phi) / a, no divergence and no deformation.
        [TestMethod]
        public void ASolidRotationHasItsVorticityAndNoDivergenceOrDeformation()
        {
            const int w = 512, h = 256;
            const double u0 = 20.0;
            float[] e, n;
            Grid(w, h, (p, l) => u0 * Math.Cos(p), (p, l) => 0.0, out e, out n);
            var vort = new float[w * h];
            var div = new float[w * h];
            var def = new float[w * h];
            FlowField.Derive(e, n, w, h, A, vort, div, def, null);
            for (int j = 1; j < h - 1; j++)
            {
                double phi = FlowField.RowLatRad(j, h);
                if (Math.Abs(phi) > 80.0 * Math.PI / 180.0) continue;
                double want = 2.0 * u0 * Math.Sin(phi) / A;
                for (int i = 0; i < w; i += 37)
                {
                    int k = j * w + i;
                    Assert.AreEqual(want, vort[k], 1e-3 * 2.0 * u0 / A + 1e-4 * Math.Abs(want), "vorticity at row " + j);
                    Assert.AreEqual(0.0, div[k], 1e-3 * u0 / A, "divergence at row " + j);
                    Assert.AreEqual(0.0, def[k], 2e-3 * u0 / A, "deformation at row " + j);
                }
            }
        }

        // A meridional flow v = V sin(phi) cos(phi) (out of the equator toward both poles) has the divergence V (cos 2phi - sin^2 phi) / a.
        [TestMethod]
        public void AMeridionalFlowHasItsDivergence()
        {
            const int w = 256, h = 128;
            const double v0 = 10.0;
            float[] e, n;
            Grid(w, h, (p, l) => 0.0, (p, l) => v0 * Math.Sin(p) * Math.Cos(p), out e, out n);
            var div = new float[w * h];
            var vort = new float[w * h];
            FlowField.Derive(e, n, w, h, A, vort, div, null, null);
            for (int j = 1; j < h - 1; j++)
            {
                double phi = FlowField.RowLatRad(j, h);
                if (Math.Abs(phi) > 80.0 * Math.PI / 180.0) continue;
                double want = v0 * (Math.Cos(2.0 * phi) - Math.Sin(phi) * Math.Sin(phi)) / A;
                Assert.AreEqual(want, div[j * w + 5], 2e-3 * v0 / A, "divergence at row " + j);
                Assert.AreEqual(0.0, vort[j * w + 5], 1e-6 * v0 / A, "vorticity at row " + j);
            }
        }

        // A pure stretching along the parallels near the equator (u = S a lambda cos(phi), v = 0 at small lambda) has its dilatation axis east-west.
        [TestMethod]
        public void TheDilatationAxisLiesAlongTheStretch()
        {
            const int w = 512, h = 256;
            float[] e, n;
            // u grows eastward, v shrinks northward: stretching along east, squeezing along north (D1 > 0, D2 = 0 at the equator)
            Grid(w, h, (p, l) => 1e-5 * A * Math.Sin(l), (p, l) => -1e-5 * A * Math.Sin(p), out e, out n);
            var axis = new float[w * h];
            var def = new float[w * h];
            FlowField.Derive(e, n, w, h, A, null, null, def, axis);
            int k = (h / 2) * w + w / 2;
            Assert.IsTrue(def[k] > 1.5e-5, "deformation " + def[k]);
            Assert.AreEqual(0.0, axis[k], 0.02, "axis");
        }

        // The wind WindAt makes for a height from a Sample at the ground is the wind Sample gives at that height (both height profiles).
        [TestMethod]
        public void WindAtGivesTheWindSampleGivesAtThatHeight()
        {
            foreach (bool heightWind in new[] { true, false })
            {
                BodyParams p = BodyParams.KerbinLike();
                p.HeightWind = heightWind;
                var g = new WeatherGenerator(p, 7);
                var rnd = new Random(3);
                double worst = 0.0;
                for (int s = 0; s < 300; s++)
                {
                    double lat = (rnd.NextDouble() * 2.0 - 1.0) * 1.5, lon = (rnd.NextDouble() * 2.0 - 1.0) * Math.PI, ut = rnd.NextDouble() * 4e6;
                    Weather w0;
                    g.Sample(lat, lon, 0.0, ut, out w0);
                    foreach (double alt in new[] { 0.0, 800.0, 3000.0, 6000.0, 9000.0, 14000.0 })
                    {
                        Weather wh;
                        g.Sample(lat, lon, alt, ut, out wh);
                        double e, n;
                        g.WindAt(ref w0, alt, out e, out n);
                        worst = Math.Max(worst, Math.Max(Math.Abs(e - wh.WindEast), Math.Abs(n - wh.WindNorth)));
                    }
                }
                Console.WriteLine("heightWind " + heightWind + ": largest difference " + worst + " m/s");
                Assert.IsTrue(worst < 1e-9, "heightWind " + heightWind + ": WindAt differs from Sample by " + worst + " m/s");
            }
        }

        // The wind turns round a low: the low band's vorticity at the generator's pressure minima is cyclonic (positive in the north, negative in the south).
        [TestMethod]
        public void TheWindTurnsCyclonicallyRoundALow()
        {
            var g = new WeatherGenerator(BodyParams.KerbinLike(), 1);
            const int w = 256, h = 128;
            double lowM, midM, highM;
            FlowField.BandHeights(g.Body, out lowM, out midM, out highM);
            int right = 0, total = 0;
            foreach (double ut in new[] { 1486800.0, 1767600.0, 2091600.0, 3171600.0 })
            {
                var pa = new double[w * h];
                var e = new float[w * h];
                var n = new float[w * h];
                for (int j = 0; j < h; j++)
                {
                    double lat = FlowField.RowLatRad(j, h);
                    for (int i = 0; i < w; i++)
                    {
                        double lon = (-180.0 + (i + 0.5) * 360.0 / w) * Math.PI / 180.0;
                        Weather s;
                        g.Sample(lat, lon, 0.0, ut, out s);
                        double we, wn;
                        g.WindAt(ref s, lowM, out we, out wn);
                        int k = j * w + i;
                        pa[k] = s.PressureAnomPa;
                        e[k] = (float)we;
                        n[k] = (float)wn;
                    }
                }
                var vort = new float[w * h];
                FlowField.Derive(e, n, w, h, g.Body.RadiusM, vort, null, null, null);
                // the deep lows of the storm tracks: a minimum over a 9 x 9 window, 30 to 65 degrees, at least 6 hPa below the mean
                for (int j = 4; j < h - 4; j++)
                {
                    double latDeg = FlowField.RowLatRad(j, h) * 180.0 / Math.PI;
                    if (Math.Abs(latDeg) < 30.0 || Math.Abs(latDeg) > 65.0) continue;
                    for (int i = 0; i < w; i++)
                    {
                        double c = pa[j * w + i];
                        if (c > -600.0) continue;
                        bool min = true;
                        for (int dj = -4; dj <= 4 && min; dj++)
                            for (int di = -4; di <= 4; di++)
                            {
                                if (di == 0 && dj == 0) continue;
                                if (pa[(j + dj) * w + ((i + di) % w + w) % w] < c) { min = false; break; }
                            }
                        if (!min) continue;
                        double sum = 0.0;
                        for (int dj = -1; dj <= 1; dj++)
                            for (int di = -1; di <= 1; di++)
                                sum += vort[(j + dj) * w + ((i + di) % w + w) % w];
                        total++;
                        if (Math.Sign(sum) == Math.Sign(latDeg)) right++;
                        Console.WriteLine("low at " + latDeg.ToString("0.0") + ", ut " + ut + ": " + (c / 100.0).ToString("0.0") + " hPa, vorticity " + (sum / 9.0).ToString("E2") + " 1/s");
                    }
                }
            }
            Console.WriteLine(right + " of " + total + " lows cyclonic");
            Assert.IsTrue(total >= 4, "too few deep lows found: " + total);
            Assert.AreEqual(total, right, "lows with an anticyclonic turn");
        }
    }
}
