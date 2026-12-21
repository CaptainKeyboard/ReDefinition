using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.SkeletonTests
{
    // S0 P18 MASS BALANCE OF w (P19-CHECK 3, D-P18-2). 12 UTs over 240 Kerbin days x 20 000 uniform points on the sphere (area-weighted,
    // independent of the balance's own Fibonacci points), per w level, raw (WComp null) and balanced.
    // THE SOURCED ORDER OF THE SUBSIDENCE (reference m/s; per level the upper clear-air subsidence of the sources at that height):
    //   level 0 (1 km): 0.65 cm/s (Siebesma et al. 2003, JAS 60, Table B1, BOMEX trades: -0.65 cm/s at 1.5 km; Wood 2012, MWR 140,
    //                   sect. 6c(1), p. 2406: 2-4 mm/s at the subtropical inversion);
    //   levels 1-2 (5 / 9 km): 0.34 cm/s (Bony et al. 2004, Clim. Dyn. 22, p. 74: clear-sky -2 K/day at 5 K/km -> 15-20 hPa/day, "a few
    //                   mm/s"; the tropical omega500 PDF peaks at 10-20 hPa/day = 0.17-0.34 cm/s; level 2 uses the 500 hPa value [CLAUDE]).
    // The ascending area: O'Gorman 2011, JAS 68, sect. 4 (NCEP2, 6-hourly, extratropics): "the area fraction of updrafts is generally less
    // than 0.5, with typical values of ~0.45".
    [TestClass]
    public class P18MassBalanceTests
    {
        private static readonly double[] Subsidence = { 0.0065, 0.0034, 0.0034 };

        private sealed class Field
        {
            internal readonly List<double>[] Raw = new List<double>[3], Bal = new List<double>[3], Corr = new List<double>[3], BalX = new List<double>[3];
            internal readonly List<double> Coeff = new List<double>();
            internal double EkmanMean, EkmanAbs, WFactor;
            // the orographic w (level 0) per meridional cell: sum phi_j w_oro and sum phi_j |w_oro| (GEN-1 item 1 rev 7b: out of the closure)
            internal readonly double[] OroNet = new double[4], OroGross = new double[4];
        }

        private static Field field;
        private static readonly object Gate = new object();

        private static Field Measure()
        {
            lock (Gate)
            {
                if (field != null) return field;
                ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
                TerrainRaster r = P11TerrainRasterTests.HomeRaster();
                r.Derive(sheet);
                var body = new SkeletonBody(sheet, 600000.0, 0.0, 9203544.6, 0x5EEDUL, r);
                var sk = new Skeleton(body);
                var f = new Field { WFactor = body.WFactor };
                for (int k = 0; k < 3; k++)
                {
                    f.Raw[k] = new List<double>();
                    f.Bal[k] = new List<double>();
                    f.Corr[k] = new List<double>();
                    f.BalX[k] = new List<double>();
                }
                var rng = new Random(1812);
                var o = new SkeletonSample();
                var phi = new double[4];
                double wf = body.WFactor;
                int n = 0;
                for (int u = 0; u < 12; u++)
                {
                    double ut = 1e7 + Math.Floor(rng.NextDouble() * 240.0 * 21549.425 / 600.0) * 600.0;
                    SkeletonSnapshot snap = sk.At(ut);
                    double[] comp = snap.WComp;
                    foreach (double c in comp) f.Coeff.Add(c / wf);
                    for (int i = 0; i < 20000; i++)
                    {
                        double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                        snap.WComp = null;
                        sk.Sample(snap, lat, lon, o);
                        var raw = new double[3];
                        for (int k = 0; k < 3; k++) raw[k] = o.W[k] / wf;
                        f.EkmanMean += o.WEkman / wf;
                        f.EkmanAbs += Math.Abs(o.WEkman) / wf;
                        sk.CellWeights(lat, snap.DeclinationLag, out phi[0], out phi[1], out phi[2], out phi[3]);
                        for (int j = 0; j < 4; j++)
                        {
                            f.OroNet[j] += phi[j] * o.WOrographic / wf;
                            f.OroGross[j] += phi[j] * Math.Abs(o.WOrographic) / wf;
                        }
                        snap.WComp = comp;
                        sk.Sample(snap, lat, lon, o);
                        for (int k = 0; k < 3; k++)
                        {
                            double w = o.W[k] / wf;
                            f.Raw[k].Add(raw[k]);
                            f.Bal[k].Add(w);
                            f.Corr[k].Add(raw[k] - w);
                            if (Math.Abs(lat) > 30.0 * Math.PI / 180.0) f.BalX[k].Add(w);
                        }
                        n++;
                    }
                }
                f.EkmanMean /= n;
                f.EkmanAbs /= n;
                return field = f;
            }
        }

        private static string F(double v, string fmt = "+0.00000;-0.00000") { return v.ToString(fmt, CultureInfo.InvariantCulture); }

        private static double Median(List<double> v)
        {
            double[] s = v.ToArray();
            Array.Sort(s);
            return s[s.Length / 2];
        }

        // continuity per level on independent points (the closure zeroes its own Fibonacci quadrature; this checks the quadrature and that
        // Sample applies the cells' compensation)
        [TestMethod]
        public void TheAreaMeanWIsBalancedPerLevel()
        {
            Field f = Measure();
            bool ok = true;
            for (int k = 0; k < 3; k++)
            {
                double mr = f.Raw[k].Average(), ar = f.Raw[k].Select(Math.Abs).Average();
                double m = f.Bal[k].Average(), a = f.Bal[k].Select(Math.Abs).Average();
                Console.WriteLine("level " + k + ": raw mean " + F(mr) + " (ratio " + F(mr / ar, "+0.000;-0.000") + "), balanced mean " + F(m) + " m/s ref, mean |w| "
                                  + F(a, "0.00000") + ", ratio " + F(m / a, "+0.000;-0.000"));
                if (Math.Abs(m) > 0.1 * a) ok = false;
            }
            Assert.IsTrue(ok, "|area mean w| <= 0.1 x area mean |w| on every level");
        }

        // D-P18-2: the raw field's own net ascent is small (the source fixes), and the closure's subsidence, the median w, the share of fast
        // descent and the ascending area are of the sourced order (bars above). Before D-P18-2 (dce236f7) the same measure gave: closure
        // 1.61 / 1.15 / 0.90 cm/s where applied, median w -0.74 / -1.21 / -1.02 cm/s, descent > 5 mm/s on 52 / 60 / 65 % of the area: every
        // bar below failed.
        [TestMethod]
        public void TheSubsidenceIsOfTheSourcedOrder()
        {
            Field f = Measure();
            var fails = new List<string>();
            for (int k = 0; k < 3; k++)
            {
                double up = Subsidence[k];
                double corr = f.Corr[k].Where(v => v > 1e-9).DefaultIfEmpty(0.0).Average();
                double med = Median(f.Bal[k]);
                double fast = (double)f.Bal[k].Count(v => v < -0.005) / f.Bal[k].Count;
                double riseX = (double)f.BalX[k].Count(v => v > 0.0) / f.BalX[k].Count;
                double rawRatio = f.Raw[k].Average() / f.Raw[k].Select(Math.Abs).Average();
                Console.WriteLine("level " + k + ": closure where applied " + F(corr) + " (bar <= " + F(up, "0.0000") + "), median w " + F(med) + " (bar -"
                                  + F(up, "0.0000") + " .. 0), descent > 5 mm/s " + F(100.0 * fast, "0.0") + " % (bar < 50 %), rising |lat| > 30 "
                                  + F(100.0 * riseX, "0.0") + " % (bar 35-55 %), raw |mean| / mean|w| " + F(rawRatio, "+0.000;-0.000") + " (bar <= 0.25)");
                // the closure's mean subsidence where it applies: at most the sourced clear-air subsidence of the level
                if (corr > up) fails.Add("level " + k + " closure " + F(corr));
                // the median w: descending (ascent area < 0.5, O'Gorman) and not faster than the sourced subsidence
                if (!(med <= 0.0 && med >= -up)) fails.Add("level " + k + " median " + F(med));
                // most of the planet descends slower than 5 mm/s (every source above is <= 0.65 cm/s; CLAUDE bound: a majority)
                if (fast >= 0.5) fails.Add("level " + k + " fast descent " + F(fast, "0.000"));
                // the ascending area in the extratropics: O'Gorman's ~0.45 +- 0.1 [CLAUDE tolerance]
                if (riseX < 0.35 || riseX > 0.55) fails.Add("level " + k + " rising " + F(riseX, "0.000"));
                // the raw field's own net ascent (before the closure) is a minor part of its mean |w| [CLAUDE bar; dce236f7: 0.39 / 0.44 / 0.62]
                if (Math.Abs(rawRatio) > 0.25) fails.Add("level " + k + " raw ratio " + F(rawRatio, "0.000"));
            }
            // monotone closure: w -> w - C weight(w) folds where -C > BalanceAscentE / 1.5 (smoothstep's slope)
            double minC = f.Coeff.Min(), maxC = f.Coeff.Max();
            double ascentE = DynamicsReferenceTable.Earth.BalanceAscentE;
            Console.WriteLine("cell coefficients over 12 UTs: min " + F(minC) + ", max " + F(maxC) + " m/s ref (monotone while > -" + F(ascentE / 1.5, "0.00000") + ")");
            if (minC <= -ascentE / 1.5) fails.Add("closure map folds: C " + F(minC));
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // D-P18-2: the Ekman pumping in divergence form integrates to ~0 over the sphere (the plain G Laplacian(p) left +0.00053 m/s ref net
        // at level 0, i.e. 5 % of the raw imbalance)
        [TestMethod]
        public void TheEkmanPumpingHasNoNetAscent()
        {
            Field f = Measure();
            Console.WriteLine("Ekman: area mean " + F(f.EkmanMean) + ", mean |w| " + F(f.EkmanAbs) + " m/s ref");
            Assert.IsTrue(Math.Abs(f.EkmanMean) <= 0.05 * f.EkmanAbs, "|mean Ekman w| <= 0.05 x mean |Ekman w|");
        }

        // GEN-1 item 1 rev 7b (PATCH-AUDIT C2, GEN1-ITEM1-REV7-CHECK F2): the orographic w is left out of the cell closure (Skeleton.Balance)
        // because it is a local forced ascent / descent pair over the terrain, near mass-neutral by itself. Measured per cell on these 12 UTs x
        // 20 000 uniform points (about 15 km apart on Kerbin, finer than SkeletonTexelM): net / gross +0.005 / +0.025 / +0.019 / +0.010 (the
        // 512 Fibonacci points mis-integrate it, up to +0.342). Bar 0.05 per cell [CLAUDE]: the sampling noise of the land points
        // (~1 / sqrt(N_land) per cell, 1-2 %) and the measured 2.5 %, doubled. Level 1 carries 0.5 x the same field, level 2 none.
        [TestMethod]
        public void TheOrographicPairIsNearMassNeutralPerCell()
        {
            Field f = Measure();
            var fails = new List<string>();
            for (int j = 0; j < 4; j++)
            {
                double r = f.OroGross[j] > 0.0 ? f.OroNet[j] / f.OroGross[j] : 0.0;
                Console.WriteLine("cell " + j + ": orographic net / gross " + F(r, "+0.000;-0.000") + " (net " + F(f.OroNet[j], "+0.000;-0.000") + ", gross "
                                  + F(f.OroGross[j], "0.000") + ", sum phi w / WFactor over 240 000 points)");
                if (!(Math.Abs(r) <= 0.05)) fails.Add("cell " + j + " " + F(r, "0.000"));
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // D-P18-2: the cyclone envelope pair integrates to 0 over the SPHERE (independent quadrature: 20 000 trapezoid nodes in the arc
        // distance, area element 2 pi R sin(rho / R)); the plane form's ring weight (a / b)^2 is shown to leave the +10-25 % net it had
        [TestMethod]
        public void TheEnvelopePairIntegratesToZeroOnTheSphere()
        {
            var b = new double[] { 0.6, 0.9, 1.0, 1.5, 1.76 };
            foreach (double reach in b)
            {
                // a template of scale L with 4 L = reach x R (Kerbin: L 156-264 km body, 4 L / R = 1.0-1.76)
                double R = 600000.0, L = reach * R / 4.0;
                CycloneTemplate t = CycloneTemplates.Build(1, 0.8, 0.3, L, 0.5, 1.0, 0x1234UL, 0, 1.2, 2000.0, 4.5, 0.4, false, false, R, 11000.0, DynamicsReferenceTable.Earth);
                CycloneTemplates.SetEnvelope(ref t, 0.0);
                double net = 0.0, pos = 0.0, netPlane = 0.0, posPlane = 0.0;
                const int nodes = 20000;
                double top = Math.Min(4.0 * L, Math.PI * R), h = top / nodes;
                double ring = t.EnvRing;
                for (int i = 0; i <= nodes; i++)
                {
                    double rho = i * h, wgt = (i == 0 || i == nodes ? 0.5 : 1.0) * h * 2.0 * Math.PI * R * Math.Sin(rho / R);
                    double v = CycloneTemplates.EnvelopeShape(t, rho);
                    net += wgt * v;
                    if (v > 0.0) pos += wgt * v;
                    t.EnvRing = (t.EnvelopeCoreL / t.EnvelopeRingL) * (t.EnvelopeCoreL / t.EnvelopeRingL);
                    double vp = CycloneTemplates.EnvelopeShape(t, rho);
                    t.EnvRing = ring;
                    netPlane += wgt * vp;
                    if (vp > 0.0) posPlane += wgt * vp;
                }
                Console.WriteLine("4 L / R " + F(reach, "0.00") + ": ring weight " + F(ring, "0.00000") + " (plane 0.25); net / positive part " + F(net / pos, "+0.000000;-0.000000")
                                  + " (plane form " + F(netPlane / posPlane, "+0.000;-0.000") + ")");
                Assert.IsTrue(Math.Abs(net / pos) < 1e-4, "the sphere pair integrates to 0");
                Assert.IsTrue(netPlane / posPlane > 0.05, "the plane form keeps a net ascent (the defect this fixes)");
            }
        }
    }
}
