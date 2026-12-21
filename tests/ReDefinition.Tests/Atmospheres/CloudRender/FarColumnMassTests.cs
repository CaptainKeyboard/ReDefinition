using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ReDefinition.Tests.Atmospheres.CloudRender
{
    // S0 P04d design study (far / orbit site design): the EXACT column mass of one P03 cumulus site inside a vertical prism over an
    // axis-aligned box, the closed form the study's PCP bake (tests/WeatherPlayer/Assets/Runner/S0FarStudyResources/Resources/
    // S0FarStudy.cginc, FarSiteBoxColumn) transcribes. Checked here against brute-force quadrature and the site's exact volume.
    //
    // The site (CloudSites.cginc CloudSitesMake): horizontal ellipse semi-axes A, B, vertical centre c = base + h/4, semi-axis sV = 3h/4,
    // cut flat at the base (c - base = sV / 3), top = c + sV. In the unit space of the ellipse (u, v; rho^2 = u^2 + v^2) the column depth
    // is sV g(rho), g = S + min(S, 1/3), S = sqrt(1 - rho^2): g = S + 1/3 for rho < rho0 = sqrt(8/9), 2 S for rho0 <= rho < 1.
    //   mass   = kappa sV A B  int g dA'      = kappa sV A B  sum over the mapped box's edges of [2 S_1 - S_r0 + Area_r0 / 3]
    //   second = kappa^2 sV^2 A B int g^2 dA' = ...          sum over the edges of [4 Q_1 - 3 Q_r0 + 2/3 S_r0 + Area_r0 / 9]
    // with, for the triangle (0, p, q) intersected with the disc of radius R (signed by orientation): Area_R, S_R = int sqrt(1 - rho^2),
    // Q_R = int (1 - rho^2). Polar decomposition: arcs where the edge lies outside R, the edge's own closed form inside (s = tan u):
    //   S edge = 1/3 [dU - dI], U(l) = atan2(l, h), I(l) = atan2(l, h S(l)) - h (1 + k^2 / 2) asin(l / k) - (h l / 2) S(l),
    //            k = sqrt(1 - h^2), S(l) = sqrt(1 - h^2 - l^2)   (h = distance of the edge's line from the origin, l along the edge)
    //   S arc  = 1/3 (1 - (1 - R^2)^(3/2)) dTheta;  Q edge = [h l / 2 - h^3 l / 4 - h l^3 / 12];  Q arc = (R^2 / 2 - R^4 / 4) dTheta.
    // Whole site: int g = 80 pi / 81 (the cut ellipsoid's volume in unit space), int g^2 = 254 pi / 243.
    internal static class FarColumnMass
    {
        internal static readonly double Rho0 = Math.Sqrt(8.0 / 9.0);

        private static double Cross(double ax, double ay, double bx, double by)
        {
            return ax * by - ay * bx;
        }

        // Signed (area, S, Q) of the triangle (0, p, q) inside the disc of radius r.
        internal static void Triangle(double px, double py, double qx, double qy, double r, out double area, out double s, out double q)
        {
            area = s = q = 0.0;
            double cr = Cross(px, py, qx, qy);
            if (cr == 0.0)
                return;
            double sign = 1.0;
            if (cr < 0.0)
            {
                double tx = px, ty = py;
                px = qx;
                py = qy;
                qx = tx;
                qy = ty;
                sign = -1.0;
            }
            double dx = qx - px, dy = qy - py;
            double a2 = dx * dx + dy * dy;
            double b2 = px * dx + py * dy;
            double c2 = px * px + py * py - r * r;
            double disc = b2 * b2 - a2 * c2;
            double arcS = (1.0 - Math.Pow(Math.Max(0.0, 1.0 - r * r), 1.5)) / 3.0;
            double arcQ = r * r / 2.0 - r * r * r * r / 4.0;
            double arcA = r * r / 2.0;
            double arcAngle;
            if (disc <= 0.0)
            {
                arcAngle = Math.Atan2(Cross(px, py, qx, qy), px * qx + py * qy);
            }
            else
            {
                double sq = Math.Sqrt(disc);
                double t1 = Math.Min(1.0, Math.Max(0.0, (-b2 - sq) / a2));
                double t2 = Math.Min(1.0, Math.Max(0.0, (-b2 + sq) / a2));
                double r1x = px + t1 * dx, r1y = py + t1 * dy, r2x = px + t2 * dx, r2y = py + t2 * dy;
                arcAngle = Math.Atan2(Cross(px, py, r1x, r1y), px * r1x + py * r1y) + Math.Atan2(Cross(r2x, r2y, qx, qy), r2x * qx + r2y * qy);
                double len = Math.Sqrt(a2);
                double ex = dx / len, ey = dy / len;
                double h = Cross(px, py, ex, ey);
                double l1 = r1x * ex + r1y * ey, l2 = r2x * ex + r2y * ey;
                area += 0.5 * h * (l2 - l1);
                s += (EdgeU(h, l2) - EdgeU(h, l1) - (EdgeI(h, l2) - EdgeI(h, l1))) / 3.0;
                q += EdgeQ(h, l2) - EdgeQ(h, l1);
            }
            area += arcA * arcAngle;
            s += arcS * arcAngle;
            q += arcQ * arcAngle;
            area *= sign;
            s *= sign;
            q *= sign;
        }

        private static double EdgeU(double h, double l)
        {
            return Math.Atan2(l, h);
        }

        private static double EdgeI(double h, double l)
        {
            double k2 = Math.Max(1.0 - h * h, 0.0);
            double k = Math.Sqrt(k2);
            double sl = Math.Sqrt(Math.Max(0.0, k2 - l * l));
            double ratio = k > 0.0 ? Math.Max(-1.0, Math.Min(1.0, l / k)) : 0.0;
            return Math.Atan2(l, h * sl) - h * (1.0 + 0.5 * k2) * Math.Asin(ratio) - 0.5 * h * l * sl;
        }

        private static double EdgeQ(double h, double l)
        {
            return 0.5 * h * l - 0.25 * h * h * h * l - h * l * l * l / 12.0;
        }

        // (int g, int g^2) over the polygon (unit space, any orientation; counter-clockwise gives positive values).
        internal static void Polygon(double[] xs, double[] ys, out double g1, out double g2)
        {
            g1 = g2 = 0.0;
            int n = xs.Length;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                double a1, s1, q1, a0, s0, q0;
                Triangle(xs[i], ys[i], xs[j], ys[j], 1.0, out a1, out s1, out q1);
                Triangle(xs[i], ys[i], xs[j], ys[j], Rho0, out a0, out s0, out q0);
                g1 += 2.0 * s1 - s0 + a0 / 3.0;
                g2 += 4.0 * q1 - 3.0 * q0 + 2.0 / 3.0 * s0 + a0 / 9.0;
            }
        }

        // g at unit radius^2 rr (the column depth over sV).
        internal static double G(double rr)
        {
            if (rr >= 1.0)
                return 0.0;
            double s = Math.Sqrt(1.0 - rr);
            return s + Math.Min(s, 1.0 / 3.0);
        }
    }

    // Study: guards the P04d design study's closed form, not product code; D-GF-89.
    [TestClass, TestCategory("Explore")]
    public class FarColumnMassTests
    {
        [TestMethod]
        public void TheWholeSiteGivesTheCutEllipsoidsVolume()
        {
            double g1, g2;
            FarColumnMass.Polygon(new[] { -2.0, 2.0, 2.0, -2.0 }, new[] { -2.0, -2.0, 2.0, 2.0 }, out g1, out g2);
            Assert.AreEqual(80.0 * Math.PI / 81.0, g1, 1e-12);
            Assert.AreEqual(254.0 * Math.PI / 243.0, g2, 1e-12);
            // The same box clockwise: negative.
            FarColumnMass.Polygon(new[] { -2.0, -2.0, 2.0, 2.0 }, new[] { -2.0, 2.0, 2.0, -2.0 }, out g1, out g2);
            Assert.AreEqual(-80.0 * Math.PI / 81.0, g1, 1e-12);
        }

        // Mapped boxes (rotated, stretched parallelograms) straddling the disc: closed form vs a 2000 x 2000 midpoint quadrature.
        [TestMethod]
        public void TheClosedFormMatchesQuadratureOnMappedBoxes()
        {
            var rng = new Random(11);
            double worst1 = 0, worst2 = 0;
            for (int n = 0; n < 40; n++)
            {
                // a box of side w at centre (cx, cy) in metres, an ellipse with semi-axes A, B at angle th, mapped to unit space
                double A = 10 + 40 * rng.NextDouble(), B = A * (0.6 + 0.4 * rng.NextDouble()), th = Math.PI * rng.NextDouble();
                double w = 5 + 120 * rng.NextDouble();
                double cx = (rng.NextDouble() * 2 - 1) * (A + w / 2), cy = (rng.NextDouble() * 2 - 1) * (A + w / 2);
                double c = Math.Cos(th), s = Math.Sin(th);
                var xs = new double[4];
                var ys = new double[4];
                double[] ox = { -0.5, 0.5, 0.5, -0.5 }, oy = { -0.5, -0.5, 0.5, 0.5 };
                for (int i = 0; i < 4; i++)
                {
                    double dx = cx + ox[i] * w, dy = cy + oy[i] * w;
                    xs[i] = (dx * c + dy * s) / A;
                    ys[i] = (-dx * s + dy * c) / B;
                }
                double g1, g2;
                FarColumnMass.Polygon(xs, ys, out g1, out g2);
                // quadrature in metres over the box: g(rho) dA / (A B)
                const int m = 2000;
                double q1 = 0, q2 = 0, h = w / m;
                for (int j = 0; j < m; j++)
                for (int i = 0; i < m; i++)
                {
                    double dx = cx - w / 2 + (i + 0.5) * h, dy = cy - w / 2 + (j + 0.5) * h;
                    double u = (dx * c + dy * s) / A, v = (-dx * s + dy * c) / B;
                    double g = FarColumnMass.G(u * u + v * v);
                    q1 += g;
                    q2 += g * g;
                }
                q1 *= h * h / (A * B);
                q2 *= h * h / (A * B);
                double scale = 80.0 * Math.PI / 81.0;
                worst1 = Math.Max(worst1, Math.Abs(g1 - q1) / scale);
                worst2 = Math.Max(worst2, Math.Abs(g2 - q2) / scale);
            }
            Console.WriteLine("closed form vs quadrature, worst |diff| / whole-site value: int g " + worst1.ToString("E2") + ", int g^2 " +
                              worst2.ToString("E2"));
            Assert.IsTrue(worst1 < 2e-4, "int g " + worst1);
            Assert.IsTrue(worst2 < 2e-4, "int g^2 " + worst2);
        }

        // A tiling of the plane by boxes sums to the whole site exactly (the bake's totals are the enumeration's: C1-exact).
        [TestMethod]
        public void ATilingSumsToTheWholeSite()
        {
            double A = 37.3, B = 22.1, th = 0.7, w = 13.0, ox = 3.3, oy = -5.1;
            double c = Math.Cos(th), s = Math.Sin(th);
            double sum1 = 0, sum2 = 0;
            for (int j = -6; j <= 6; j++)
            for (int i = -6; i <= 6; i++)
            {
                var xs = new double[4];
                var ys = new double[4];
                double[] dxs = { i * w + ox, (i + 1) * w + ox, (i + 1) * w + ox, i * w + ox };
                double[] dys = { j * w + oy, j * w + oy, (j + 1) * w + oy, (j + 1) * w + oy };
                for (int k = 0; k < 4; k++)
                {
                    xs[k] = (dxs[k] * c + dys[k] * s) / A;
                    ys[k] = (-dxs[k] * s + dys[k] * c) / B;
                }
                double g1, g2;
                FarColumnMass.Polygon(xs, ys, out g1, out g2);
                sum1 += g1;
                sum2 += g2;
            }
            Console.WriteLine("tiling: sum int g " + sum1.ToString("R") + " vs " + (80.0 * Math.PI / 81.0).ToString("R") + ", sum int g^2 " +
                              sum2.ToString("R") + " vs " + (254.0 * Math.PI / 243.0).ToString("R"));
            Assert.AreEqual(80.0 * Math.PI / 81.0, sum1, 1e-10);
            Assert.AreEqual(254.0 * Math.PI / 243.0, sum2, 1e-10);
        }
    }
}
