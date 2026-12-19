using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Chain;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GPF-1 item 3 (b, e) THE CHAIN READ'S CPU TWIN (FieldChainRead; the GPU parity is the player's fs8-field on the same texels):
    //   1. the read at level 0 follows a smooth weather through the place frame (geographic and anchor charts, across face edges) within the
    //      bilinear error of the texels;
    //   2. the cell bound holds: every read within the bound's ball and footprint range lies inside its cover and delta ranges;
    //   3. the empty cell's exit holds: along the ray up to the exit every read is empty.
    [TestClass]
    public class GpfChainReadTests
    {
        private const double R = 600000.0;
        private const float Base0 = 1000f, Base1 = 600f;

        // a smooth weather of the direction: covers in [0.1, 0.9], bases 200 m around BaseM
        private static void Smooth(double x, double y, double z, double[] c, double[] h)
        {
            double cu = 0.5 + 0.4 * Math.Sin(3.0 * x + 2.0 * z), deck = 0.5 + 0.4 * Math.Cos(2.0 * y - z);
            c[0] = cu;
            c[1] = deck;
            h[0] = cu * (Base0 + 200.0 * Math.Sin(5.0 * y));
            h[1] = deck * (Base1 + 200.0 * Math.Cos(4.0 * x));
        }

        // a patchy weather: cells of cloud on a lattice of directions, empty between
        private static void Patchy(double x, double y, double z, double[] c, double[] h)
        {
            double s = Math.Sin(40.0 * x) * Math.Sin(37.0 * y) * Math.Sin(43.0 * z);
            double cu = Math.Max(0.0, s - 0.3) * 1.4, deck = Math.Max(0.0, -s - 0.5) * 2.0;
            c[0] = cu;
            c[1] = deck;
            h[0] = cu * (Base0 + 300.0 * y);
            h[1] = deck * (Base1 - 150.0 * x);
        }

        private static PlaceFrame[] Frames()
        {
            return new[]
            {
                new PlaceFrame(-0.1, -74.6, R), new PlaceFrame(44.0, 45.0, R), new PlaceFrame(new Double3(0.6, 0.0, 0.8), new Double3(-0.8, 0.0, 0.6), R)
            };
        }

        [TestMethod]
        public void TheLevelZeroReadFollowsASmoothWeather()
        {
            FieldChainRead r = FieldChainRead.FromFunction(64, Smooth);
            var o = new float[4];
            var c = new double[4];
            var h = new double[4];
            var rng = new Random(3);
            double worst = 0.0, worstD = 0.0;
            foreach (PlaceFrame p in Frames())
            {
                r.SetFrame(p, Base0, Base1);
                for (int k = 0; k < 4000; k++)
                {
                    float x = (float)((rng.NextDouble() - 0.5) * 3.0e6), y = (float)((rng.NextDouble() - 0.5) * 1.6e6);
                    r.Sample(x, y, 0f, o);
                    Double3 d = p.Inverse(x, y);
                    Smooth(d.X, d.Z, d.Y, c, h);
                    worst = Math.Max(worst, Math.Max(Math.Abs(o[0] - c[0]), Math.Abs(o[1] - c[1])));
                    worstD = Math.Max(worstD, Math.Max(Math.Abs(o[2] - (h[0] / c[0] - Base0)), Math.Abs(o[3] - (h[1] / c[1] - Base1))));
                }
            }
            Console.WriteLine("chain read: cover error max " + worst.ToString("0.0000") + ", delta error max " + worstD.ToString("0.0") + " m");
            // [CLAUDE] the bilinear error of a 3-5 rad^-1 field on 64-texel faces (~0.025 rad texels): 0.5 x 25^2 x 0.025^2 x 0.4 ~ 0.01
            Assert.IsTrue(worst < 0.02, "cover error " + worst);
            Assert.IsTrue(worstD < 15.0, "delta error " + worstD);
        }

        [TestMethod]
        public void TheCellBoundHoldsInItsBallAndFootprints()
        {
            FieldChainRead r = FieldChainRead.FromFunction(64, Patchy);
            var hi = new float[2];
            var lo = new float[2];
            var dLo = new float[2];
            var dHi = new float[2];
            var o = new float[4];
            var rng = new Random(5);
            int checks = 0, empty = 0;
            foreach (PlaceFrame p in Frames())
            {
                r.SetFrame(p, Base0, Base1);
                for (int k = 0; k < 3000; k++)
                {
                    // within 200 km of the place: chart x stretches body metres by at most cos(lat) / cos(lat0) < 1.25 here
                    float x = (float)((rng.NextDouble() - 0.5) * 4.0e5), y = (float)((rng.NextDouble() - 0.5) * 4.0e5);
                    float wF = (float)(Math.Exp(rng.NextDouble() * 9.0) * 2.0), wFar = wF * (1f + (float)rng.NextDouble());
                    float edge;
                    int l0, l1;
                    r.Bound(x, y, wF, wFar, hi, lo, dLo, dHi, out edge, out l0, out l1);
                    if (!(hi[0] > 0f) && !(hi[1] > 0f)) empty++;
                    for (int q = 0; q < 8; q++)
                    {
                        // [CLAUDE] a point inside the ball in body metres (chart metres x 0.75 < body metres / 1.25 x 0.95)
                        double a = rng.NextDouble() * 2.0 * Math.PI, s = 0.75 * edge * Math.Sqrt(rng.NextDouble());
                        float wq = wF + (wFar - wF) * (float)rng.NextDouble();
                        r.Sample(x + (float)(s * Math.Cos(a)), y + (float)(s * Math.Sin(a)), wq, o);
                        for (int t = 0; t < 2; t++)
                        {
                            // (a read below FieldChainRead.CoverMin is 0: it may lie under a cell minimum below CoverMin)
                            bool cut = o[t] == 0f && lo[t] < FieldChainRead.CoverMin;
                            Assert.IsTrue(o[t] <= hi[t] + 1e-4f && (o[t] >= lo[t] - 1e-4f || cut), "cover " + o[t] + " outside [" + lo[t] + ", " + hi[t] + "]");
                            if (o[t] > 1e-3f)
                                Assert.IsTrue(o[2 + t] >= dLo[t] - 1f && o[2 + t] <= dHi[t] + 1f,
                                    "delta " + o[2 + t] + " outside [" + dLo[t] + ", " + dHi[t] + "]");
                        }
                        checks++;
                    }
                }
            }
            Console.WriteLine("chain bound: " + checks + " reads inside their bounds, " + empty + " empty cells");
            Assert.IsTrue(empty > 100, "the patchy field has empty cells");
        }

        [TestMethod]
        public void TheEmptyCellExitHolds()
        {
            FieldChainRead r = FieldChainRead.FromFunction(64, Patchy);
            var hi = new float[2];
            var lo = new float[2];
            var dLo = new float[2];
            var dHi = new float[2];
            var o = new float[4];
            var rng = new Random(9);
            int rays = 0;
            double meanExit = 0.0;
            foreach (PlaceFrame p in Frames())
            {
                r.SetFrame(p, Base0, Base1);
                for (int k = 0; k < 6000 && rays < 3000; k++)
                {
                    float x = (float)((rng.NextDouble() - 0.5) * 3.0e6), y = (float)((rng.NextDouble() - 0.5) * 1.6e6);
                    float wF = (float)(Math.Exp(rng.NextDouble() * 6.0) * 2.0), wFar = wF + 0.001f * 10000f;
                    float edge;
                    int l0, l1;
                    r.Bound(x, y, wF, wFar, hi, lo, dLo, dHi, out edge, out l0, out l1);
                    if (hi[0] > 0f || hi[1] > 0f) continue;
                    double a = rng.NextDouble() * 2.0 * Math.PI, hz = 0.2 + 0.8 * rng.NextDouble();
                    float vx = (float)(hz * Math.Cos(a)), vy = (float)(hz * Math.Sin(a));
                    float tol = (float)((Math.Sqrt(x * x + y * y) + 10000.0) / R + 0.01);
                    float exit = Math.Min(r.CellExit(x, y, vx, vy, tol, edge, l0, l1), 10000f);
                    Assert.IsTrue(exit >= edge, "the exit is never below the ball");
                    meanExit += exit;
                    rays++;
                    for (int q = 0; q <= 16; q++)
                    {
                        float s = exit * q / 16f * 0.999f, wq = wF + (wFar - wF) * q / 16f;
                        r.Sample(x + s * vx, y + s * vy, wq, o);
                        Assert.IsTrue(!(o[0] > 0f) && !(o[1] > 0f), "cloud at " + s + " m of an exit " + exit + " m");
                    }
                }
            }
            Console.WriteLine("chain empty exit: " + rays + " rays, mean exit " + (meanExit / Math.Max(rays, 1)).ToString("0") + " m");
            Assert.IsTrue(rays > 500, "enough empty rays");
        }
    }
}
