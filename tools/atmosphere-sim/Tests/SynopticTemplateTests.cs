using System;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 1b step 2 (konzepte/1b.md section 8): the template's geometry, one question per test, on a Kerbin-sized body.
    [TestClass]
    public class SynopticTemplateTests
    {
        private const double R = 600000.0, L = 150000.0;
        private const double ZL = 1.0 / 13.0, ZM = 0.45, ZH = 0.8;
        private static readonly double LatT = 48.0 * Math.PI / 180.0;

        private static SynopticTemplate.System Mature(int hs = 1, double u = 0.5)
        {
            var h = new[] { 0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.5 };
            return SynopticTemplate.Build(hs, hs * LatT, 0.0, L, u, 1.0, h, 1.0, 1000.0, 5.0, 25.0 * Math.PI / 180.0, false, R);
        }

        // a point at frame offset (x east, y poleward) metres from T, for a north-hemisphere system without rotation (h[10] = 0.5 gives rotation 0)
        // the exact inverse of the template's azimuthal-equidistant frame (the destination point from T at the bearing atan2(x, y) and the distance |(x, y)|)
        private static void At(double x, double y, out double lat, out double lon)
        {
            double c = Math.Sqrt(x * x + y * y) / R, b = Math.Atan2(x, y);
            lat = Math.Asin(Math.Sin(LatT) * Math.Cos(c) + Math.Cos(LatT) * Math.Sin(c) * Math.Cos(b));
            lon = Math.Atan2(Math.Sin(b) * Math.Sin(c) * Math.Cos(LatT), Math.Cos(c) - Math.Sin(LatT) * Math.Sin(lat));
        }

        private static SynopticTemplate.Output Eval(in SynopticTemplate.System s, double x, double y)
        {
            double lat, lon; At(x, y, out lat, out lon);
            var o = new SynopticTemplate.Output(); o.Clear();
            SynopticTemplate.Evaluate(s, R, lat, lon, ZL, ZM, ZH, ref o);
            return o;
        }

        [TestMethod]
        public void TheColdFrontBandIsLongNarrowAndItsTailTurnsWest()
        {
            var s = Mature();
            // (the band alone: since the coarse calibration 11-30 the system's broad weak ascent, textured up to 1.05 of the amplitude, lies under all parts)
            s.EnvelopeShare = 0.0;
            // (and without the comma head: since 12-01 its spiral winds 2 pi when mature, and its outer arm crosses the band's first L, which the width measure took for
            // the band)
            s.PhiMax = 0.0;
            // walk along the band's straight direction and find, at each distance, the across-band extent where the band (ColdFront) exceeds 0.5
            double dcx = -s.SinTc, dcy = -s.CosTc, ecx = s.CosTc, ecy = -s.SinTc;
            double lastOn = 0.0, maxWidth = 0.0, offsetNear = double.NaN, offsetFar = double.NaN;
            for (double a = 0.1 * L; a <= 4.0 * L; a += 0.05 * L)
            {
                double lo = double.NaN, hi = double.NaN;
                for (double nn = -1.5 * L; nn <= 1.0 * L; nn += 0.004 * L)
                {
                    // the band's cloud (its low-level ascent; the nearness ColdFront is a wider smooth measure since the suite's continuity test)
                    var o = Eval(s, a * dcx + nn * ecx, a * dcy + nn * ecy);
                    if (o.AscentLow > 0.25) { if (double.IsNaN(lo)) lo = nn; hi = nn; }
                }
                if (double.IsNaN(lo)) continue;
                lastOn = a;
                maxWidth = Math.Max(maxWidth, hi - lo);
                double mid = 0.5 * (lo + hi);
                if (double.IsNaN(offsetNear)) offsetNear = mid;
                offsetFar = mid;
            }
            Console.WriteLine("band length " + (lastOn / L).ToString("F2") + " L, width " + (maxWidth / L).ToString("F3") + " L, tail offset " + ((offsetFar - offsetNear) / L).ToString("F2") + " L");
            Assert.IsTrue(lastOn > 2.0 * L, "band longer than 2 L");
            // (1b step 1 on the reference: the band 4-5 degrees wide on systems of 15-25 degrees, 0.2 to 0.33 L)
            Assert.IsTrue(maxWidth <= 0.35 * L, "band at most 0.35 L wide");
            Assert.IsTrue(offsetFar < offsetNear - 0.05 * L, "the tail turns west (toward the cold side)");
        }

        [TestMethod]
        public void TheShieldsPolewardEdgeIsSharpAndBulgesAnticyclonically()
        {
            // the wave stage: the shield without the comma head over it (the head's arms would mask the edge near T)
            var s = Mature(1, 0.12);
            // (the shield alone: the system's broad weak ascent of 11-30 lies under every part, B-2)
            s.EnvelopeShare = 0.0;
            double dwx = s.SinTw, dwy = s.CosTw, ewx = -s.CosTw, ewy = s.SinTw;
            double minW = SynopticTemplate.MinWidthM(R);
            // the edge (where the high level's ascent falls through 0.5 of its maximum) along three across lines
            Func<double, double, double> edgeAt = (xw, step) =>
            {
                double prev = -1.0, max = 0.0;
                for (double d = 0.0; d < 2.5 * L; d += step) max = Math.Max(max, Eval(s, xw * dwx + d * ewx, xw * dwy + d * ewy).AscentHigh);
                for (double d = 0.0; d < 2.5 * L; d += step)
                {
                    double v = Eval(s, xw * dwx + d * ewx, xw * dwy + d * ewy).AscentHigh;
                    if (prev >= 0.5 * max && v < 0.5 * max) return d;
                    prev = v;
                }
                return double.NaN;
            };
            double mid = edgeAt(s.X0, 500.0), west = edgeAt(0.1 * s.Lw, 500.0), east = edgeAt(0.85 * s.Lw, 500.0);
            Console.WriteLine("edge depth at x0 " + (mid / L).ToString("F2") + " L, near T " + (west / L).ToString("F2") + " L, east " + (east / L).ToString("F2") + " L");
            Assert.IsTrue(mid > west && mid > east, "the edge bulges poleward at x0 (anticyclonic)");
            // sharpness: across the edge at x0, from 0.8 to 0.2 of the maximum
            double max0 = 0.0;
            for (double d = 0.0; d < mid; d += 500.0) max0 = Math.Max(max0, Eval(s, s.X0 * dwx + d * ewx, s.X0 * dwy + d * ewy).AscentHigh);
            double d80 = double.NaN, d20 = double.NaN;
            for (double d = 0.5 * mid; d < 1.5 * mid; d += 100.0)
            {
                double v = Eval(s, s.X0 * dwx + d * ewx, s.X0 * dwy + d * ewy).AscentHigh;
                if (double.IsNaN(d80) && v < 0.8 * max0) d80 = d;
                if (double.IsNaN(d20) && v < 0.2 * max0) { d20 = d; break; }
            }
            Console.WriteLine("edge 0.8 -> 0.2 over " + ((d20 - d80) / 1000.0).ToString("F1") + " km (minimum width " + (minW / 1000.0).ToString("F1") + " km)");
            Assert.IsTrue(d20 - d80 <= minW, "the poleward edge falls within three texels");
        }

        [TestMethod]
        public void AMatureSystemHasOneHeadAndAWaveHasNone()
        {
            var m = Mature(1, 0.6);
            var w = Mature(1, 0.05);
            // the head's ascent near the spiral's outer ridge, at its start direction
            double best = 0.0, bestWave = 0.0;
            for (double ang = 0.0; ang < 2.0 * Math.PI; ang += 0.05)
                for (double r = 0.1 * L; r < 0.8 * L; r += 0.01 * L)
                {
                    best = Math.Max(best, Eval(m, m.Cx + r * Math.Cos(ang), m.Cy + r * Math.Sin(ang)).AscentMid);
                    bestWave = Math.Max(bestWave, Eval(w, w.Cx + r * Math.Cos(ang), w.Cy + r * Math.Sin(ang)).AscentMid * (w.GM + w.GO + w.GD > 0 ? 1 : 1));
                }
            Console.WriteLine("head ascent mature " + best.ToString("F2") + ", wave stage head weight " + (w.GM + w.GO + w.GD).ToString("F2"));
            Assert.IsTrue(best > 0.7, "a mature system has its comma head");
            Assert.AreEqual(0.0, w.GM + w.GO + w.GD, 1e-9, "the wave stage has no head");
        }

        // The dry slot (it replaced the old spiral test's slot check): a mature system clears a wedge west of T between the band and the head, and it is absent in the wave.
        [TestMethod]
        public void AMatureSystemHasADrySlotAndAWaveHasNone()
        {
            var m = Mature(1, 0.6);
            double best = 0.0;
            // (12-01: along the slot's bent axis, 0.3 L (al / L)^2 to the side, a tongue rather than a wedge)
            Func<SynopticTemplate.System, double, SynopticTemplate.Output> onAxis = (sy, al) =>
            {
                double side = 0.3 * sy.Hs * (al / L) * (al / L) * L;
                return Eval(sy, al * sy.DsAx - side * sy.DsAy, al * sy.DsAy + side * sy.DsAx);
            };
            for (double al = 0.2 * L; al < 0.8 * L; al += 0.05 * L) best = Math.Max(best, onAxis(m, al).Descent);
            var w = Mature(1, 0.05);
            double bestWave = 0.0;
            for (double al = 0.2 * L; al < 0.8 * L; al += 0.05 * L) bestWave = Math.Max(bestWave, onAxis(w, al).Descent);
            Console.WriteLine("dry slot mature " + best.ToString("F2") + ", wave " + bestWave.ToString("F2") + ", axis (" + m.DsAx.ToString("F2") + ", " + m.DsAy.ToString("F2") + ")");
            Assert.IsTrue(best > 0.8, "a mature system has its dry slot");
            Assert.IsTrue(bestWave < 0.05, "the wave has none");
            Assert.IsTrue(m.DsAx < 0.0, "the slot opens toward the west (behind the band, below the head)");
        }

        [TestMethod]
        public void TheStagesChangeSlowly()
        {
            // no pops: the parts' edges move, so a point near an edge changes, but continuously: the largest change over a tenth of the step is about a tenth
            // (a pop would stay as large). A life of 3 days: one hour is 1/72 of u.
            Func<double, double> worst = du =>
            {
                double w = 0.0;
                for (double u = 0.05; u < 0.95; u += 0.1)
                {
                    var a = Mature(1, u); var b = Mature(1, u + du);
                    for (double x = -2.0 * L; x <= 2.0 * L; x += 0.1 * L)
                        for (double y = -2.0 * L; y <= 2.0 * L; y += 0.1 * L)
                        {
                            var oa = Eval(a, x, y); var ob = Eval(b, x, y);
                            w = Math.Max(w, Math.Max(Math.Abs(oa.AscentLow - ob.AscentLow), Math.Max(Math.Abs(oa.AscentHigh - ob.AscentHigh), Math.Abs(oa.Descent - ob.Descent))));
                        }
                }
                return w;
            };
            double hour = worst(1.0 / 72.0), sixMin = worst(1.0 / 720.0);
            Console.WriteLine("largest change: one hour " + hour.ToString("F4") + ", six minutes " + sixMin.ToString("F4"));
            Assert.IsTrue(sixMin < 0.25 * hour + 1e-6, "the change shrinks with the step (no pop)");
            Assert.IsTrue(sixMin < 0.06, "six minutes " + sixMin);
        }

        [TestMethod]
        public void ThePressureGradientIsTheGradientOfThePressure()
        {
            var s = Mature();
            double worst = 0.0, scale = 0.0;
            for (double x = -1.5 * L; x <= 1.5 * L; x += 0.37 * L)
                for (double y = -1.5 * L; y <= 1.5 * L; y += 0.41 * L)
                {
                    double lat, lon; At(x, y, out lat, out lon);
                    var o = new SynopticTemplate.Output(); o.Clear();
                    SynopticTemplate.Evaluate(s, R, lat, lon, ZL, ZM, ZH, ref o);
                    double e = 200.0;
                    var oe = new SynopticTemplate.Output(); oe.Clear();
                    SynopticTemplate.Evaluate(s, R, lat, lon + e / (R * Math.Cos(lat)), ZL, ZM, ZH, ref oe);
                    var on = new SynopticTemplate.Output(); on.Clear();
                    SynopticTemplate.Evaluate(s, R, lat + e / R, lon, ZL, ZM, ZH, ref on);
                    double fe = (oe.P - o.P) / e, fn = (on.P - o.P) / e;
                    worst = Math.Max(worst, Math.Max(Math.Abs(fe - o.DpdE), Math.Abs(fn - o.DpdN)));
                    scale = Math.Max(scale, Math.Sqrt(fe * fe + fn * fn));
                }
            Console.WriteLine("gradient error " + worst.ToString("E2") + " of " + scale.ToString("E2"));
            Assert.IsTrue(worst < 0.03 * scale, "analytic gradient against finite differences");
        }

        // Occupancy (1b step 4): 3 to 5 systems per hemisphere on most times (measured over 40 times; the target, fitted by TemplateEmptyShare and TemplateSpacing).
        [TestMethod]
        public void EachHemisphereHoldsThreeToFiveSystems()
        {
            var g = new WeatherGenerator(BodyParams.KerbinLike(), 1);
            int inRange = 0, n = 0, commas = 0, waves = 0;
            var hist = new int[9];
            for (int k = 0; k < 40; k++)
            {
                double ut = 1.0e6 + k * 37000.0;
                for (int hemi = 0; hemi < 2; hemi++)
                {
                    int c, w, p = g.TemplateCount(hemi, ut, out c, out w);
                    hist[Math.Min(8, p)]++; n++; commas += c; waves += w;
                    if (p >= 3 && p <= 5) inRange++;
                }
            }
            Console.WriteLine("systems per hemisphere: " + string.Join(" ", hist) + " (0..8); polar commas " + commas + ", secondary waves " + waves + " over " + n
                + "; slots per hemisphere " + g.D.SlotsPerHemisphere + ", active slots at the first time " + g.ActiveSystems(0, 1.0e6, null));
            Assert.IsTrue(inRange >= 0.8 * n, "3 to 5 systems on " + inRange + " of " + n);
        }

        [TestMethod]
        public void TheSouthernSystemIsTheMirrorOfTheNorthernOne()
        {
            var n = Mature(1); var s = Mature(-1);
            foreach (var p in new[] { new[] { 0.3 * L, -0.8 * L }, new[] { -0.4 * L, 0.3 * L }, new[] { 0.6 * L, 0.5 * L } })
            {
                double latN, lon; At(p[0], p[1], out latN, out lon);
                var on = new SynopticTemplate.Output(); on.Clear(); SynopticTemplate.Evaluate(n, R, latN, lon, ZL, ZM, ZH, ref on);
                var os = new SynopticTemplate.Output(); os.Clear(); SynopticTemplate.Evaluate(s, R, -latN, lon, ZL, ZM, ZH, ref os);
                Assert.AreEqual(on.AscentLow, os.AscentLow, 1e-9);
                Assert.AreEqual(on.P, os.P, 1e-6);
                Assert.AreEqual(on.DpdE, os.DpdE, 1e-9);
                Assert.AreEqual(on.DpdN, -os.DpdN, 1e-9);
            }
        }
    }
}
