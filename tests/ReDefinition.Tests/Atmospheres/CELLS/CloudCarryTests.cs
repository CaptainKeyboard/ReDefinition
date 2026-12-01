using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // WOLKEN-KONZEPT N2: the clouds carried by the local flow (CloudFlow.PhasesAt, CloudFlow.CarriedChannels; the shader's FieldReadCarried).
    [TestClass]
    public class CloudCarryTests
    {
        private static readonly CloudField.Living FieldData = CloudField.Living.Build(256);
        // a round class (stretch 1) and a stretched one, scale 1
        private static readonly float[] Round = { 1f, 0f, 1f, 1f, 0f, 0f }, Long = { 1f, 0f, 1f, 3f, 0f, 0f };

        private static double G(double x, double y, float[] cls, double windE, double windN, CloudFlow.Phases p, bool anchored = false, double pick = 0.5)
        {
            double g, grad, cc;
            double a = 0.7;
            CloudFlow.CarriedChannels(FieldData, x, y, cls, windE, windN, p, anchored, Math.Cos(a), Math.Sin(a), anchored ? cls[3] : 1.0, 1.0, 0.0, out g, out grad, out cc, pick);
            return g;
        }

        // The share of the pixels (picks evenly over 0 to 1) whose read at a place is inside a cloud of the share 0.3: what the history shows there.
        private static double CoverOverPicks(double x, double y, CloudFlow.Phases p)
        {
            const int picks = 64;
            double inside = 0.0;
            for (int k = 0; k < picks; k++)
                if (G(x, y, Round, 0.0, 0.0, p, false, (k + 0.5) / picks) < -0.5244) inside++;
            return inside / picks;
        }

        [TestCleanup]
        public void Cleanup()
        {
            CloudFlow.ForceFade = false;
        }

        // The phases: always one at least; in a fade the two weights add to 1; a phase with a weight is younger than (0.5 + the fade) of the period and grows steadily;
        // the two phases alive together read different parts of the field.
        [TestMethod]
        public void ThePhasesOverlapOnlyInTheFadeAndReadIndependentParts()
        {
            double maxAge = (0.5 + CloudFlow.FadeShare) * CloudFlow.PeriodS, both = 0.0;
            const int steps = 20000;
            CloudFlow.Phases last = CloudFlow.PhasesAt(0.0);
            for (int i = 1; i <= steps; i++)
            {
                double t = i * 3.0 * CloudFlow.PeriodS / steps;
                CloudFlow.Phases p = CloudFlow.PhasesAt(t);
                Assert.IsTrue(p.W0 > 0.0 || p.W1 > 0.0, "no phase at " + t);
                if (p.W0 > 0.0 && p.W1 > 0.0)
                {
                    both++;
                    Assert.AreEqual(1.0, p.W0 + p.W1, 1e-9, "the fade's weights at " + t);
                    Assert.IsTrue(Math.Abs(p.Ox0 - p.Ox1) > 0.25 || Math.Abs(p.Oy0 - p.Oy1) > 0.25, "the same offset at " + t);
                }
                if (p.W0 > 0.0) Assert.IsTrue(p.Tau0 <= maxAge + 1e-6, "phase 0 too old at " + t);
                if (p.W1 > 0.0) Assert.IsTrue(p.Tau1 <= maxAge + 1e-6, "phase 1 too old at " + t);
                // a phase that had a weight a step before and still has one has aged by the step (no restart while it is drawn)
                if (last.W0 > 0.0 && p.W0 > 0.0) Assert.AreEqual(3.0 * CloudFlow.PeriodS / steps, p.Tau0 - last.Tau0, 1e-6, "phase 0 at " + t);
                if (last.W1 > 0.0 && p.W1 > 0.0) Assert.AreEqual(3.0 * CloudFlow.PeriodS / steps, p.Tau1 - last.Tau1, 1e-6, "phase 1 at " + t);
                last = p;
            }
            Assert.AreEqual(2.0 * CloudFlow.FadeShare, both / steps, 0.01, "the share of the time with two reads");
        }

        // Carried by an even wind, the field moves with it: with one phase alive the read at x + v dt a time dt later is the read at x.
        [TestMethod]
        public void AnEvenWindCarriesTheField()
        {
            const double ve = 12.0, vn = -5.0, t0 = 0.3 * 7200.0, dt = 600.0;
            CloudFlow.Phases p0 = CloudFlow.PhasesAt(t0), p1 = CloudFlow.PhasesAt(t0 + dt);
            Assert.IsTrue(p0.W1 == 0.0 && p1.W1 == 0.0 && p0.W0 == 1.0 && p1.W0 == 1.0, "one phase alone over the step");
            var rnd = new Random(3);
            for (int i = 0; i < 200; i++)
            {
                double x = rnd.NextDouble() * 1e6, y = (rnd.NextDouble() - 0.5) * 1e6;
                Assert.AreEqual(G(x, y, Round, ve, vn, p0), G(x + ve * dt, y + vn * dt, Round, ve, vn, p1), 1e-9, "round at " + i);
                Assert.AreEqual(G(x, y, Long, ve, vn, p0, true), G(x + ve * dt, y + vn * dt, Long, ve, vn, p1, true), 1e-9, "anchored at " + i);
            }
        }

        // The pick: phase 0 for the share of the pixels equal to its weight; the dissolve keeps the cover's share (the forced even fade against one phase alone).
        [TestMethod]
        public void TheDissolveKeepsTheCoverShare()
        {
            CloudFlow.Phases fade = CloudFlow.PhasesAt(0.55 * CloudFlow.PeriodS);
            Assert.IsTrue(fade.W0 > 0.0 && fade.W1 > 0.0, "in a fade");
            int first = 0;
            for (int k = 0; k < 1000; k++) if (CloudFlow.TakesPhase0(fade, (k + 0.5) / 1000.0)) first++;
            Assert.AreEqual(fade.W0, first / 1000.0, 0.002, "the share of phase 0");
            var rnd = new Random(11);
            const int count = 4000;
            CloudFlow.ForceFade = true;
            CloudFlow.Phases even = CloudFlow.PhasesAt(1000.0);
            CloudFlow.ForceFade = false;
            CloudFlow.Phases one = CloudFlow.PhasesAt(1000.0);
            double cover1 = 0.0, coverF = 0.0;
            for (int i = 0; i < count; i++)
            {
                double x = rnd.NextDouble() * 2e6, y = (rnd.NextDouble() - 0.5) * 2e6;
                cover1 += CoverOverPicks(x, y, one);
                coverF += CoverOverPicks(x, y, even);
            }
            Console.WriteLine("cover one phase " + (cover1 / count).ToString("0.000") + ", the even dissolve " + (coverF / count).ToString("0.000"));
            Assert.AreEqual(cover1 / count, coverF / count, 0.02, "the cover share at 0.3");
        }

        // No pop: at a fixed place what the pixels show (the cover over the picks) changes smoothly through a phase's start and end: per 5 s by no more than the share of
        // the picks the weight passes (a pick's step of 1 / 64) plus that again.
        [TestMethod]
        public void APlaceChangesSmoothlyThroughTheFades()
        {
            var rnd = new Random(17);
            double worst = 0.0;
            const double dt = 5.0;
            for (int k = 0; k < 10; k++)
            {
                double x = rnd.NextDouble() * 1e6, y = (rnd.NextDouble() - 0.5) * 1e6;
                double prev = CoverOverPicks(x, y, CloudFlow.PhasesAt(0.0));
                for (double t = dt; t <= CloudFlow.PeriodS; t += dt)
                {
                    double c = CoverOverPicks(x, y, CloudFlow.PhasesAt(t));
                    worst = Math.Max(worst, Math.Abs(c - prev));
                    prev = c;
                }
            }
            Console.WriteLine("largest change of the cover over the picks per " + dt + " s at a place in calm air: " + worst.ToString("0.0000"));
            Assert.IsTrue(worst <= 2.0 / 64 + 1e-9, "a jump of " + worst);
        }

        // The CPU twin: Cloud with a band wind reads the carried field; without it (NaN) the drift path as before.
        [TestMethod]
        public void TheTwinTakesTheCarriedReadWhenAWindIsGiven()
        {
            CloudCells.CellRead a, b;
            int ra = CloudField.Cloud(FieldData, Round, 1.0, 0.0, 0.6, 0.6, 0.1, 0.0, 0.3, 0.4, 6e5, 1000.0, out a);
            int rb = CloudField.Cloud(FieldData, Round, 1.0, 0.0, 0.6, 0.6, 0.1, 0.0, 0.3, 0.4, 6e5, 1000.0, out b, 0.0, 0.0, double.NaN, 0.0, double.NaN, 0.0, 4000.0);
            Assert.AreEqual(ra, rb);
            Assert.AreEqual(a.XBest, b.XBest, 0.0, "no wind: unchanged");
            // a wind and a phase: the read differs from the still field in general; in calm air at the first phase's age 0 with its offset it is the offset field
            double diff = 0.0;
            for (int i = 0; i < 50; i++)
            {
                double u = 0.1 + 0.015 * i;
                CloudCells.CellRead s, w;
                CloudField.Cloud(FieldData, Round, 1.0, 0.0, 0.6, 0.6, 0.1, 0.0, u, 0.4, 6e5, 1000.0, out s);
                CloudField.Cloud(FieldData, Round, 1.0, 0.0, 0.6, 0.6, 0.1, 0.0, u, 0.4, 6e5, 1000.0, out w, 0.0, 0.0, double.NaN, 0.0, 15.0, 4.0, 2000.0);
                // (since the height law, 12-01: this map is closed, so the outline's coordinate is 0 at every place in both reads; the top eta carries the place,
                // where the heap's domes did before)
                diff += Math.Abs(s.XBest - w.XBest) + Math.Abs(s.Top - w.Top);
            }
            Assert.IsTrue(diff > 0.0, "the carried read is another read");
        }
    }
}
