using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using UnityEngine.Rendering;

namespace ReDefinition.Tests.Atmospheres.G0
{
    // The arithmetic of the G0 probe's measured base (P9-v4 2.1 and 3.1 T1): batch means by time, the 95 % half-width, the Welch
    // difference, the stand-in agreement, the window rule, the frame model's slack and budget, the dummy's scaling.
    // Harness: tests the game-run test harness (src/Atmospheres/Testing, not shipped), not the product.
    [TestClass, TestCategory("Harness")]
    public class G0StatsTests
    {
        [TestMethod]
        public void TQuantileMatchesTheTableAndTheNormalLimit()
        {
            Assert.AreEqual(2.262, G0Stats.TQuantile975(9), 1e-9);
            Assert.AreEqual(2.042, G0Stats.TQuantile975(30), 1e-9);
            Assert.AreEqual(2.0395, G0Stats.TQuantile975(31), 1e-3);
            Assert.AreEqual(1.9623, G0Stats.TQuantile975(1000), 1e-3);
            double half = G0Stats.TQuantile975(9.5);
            Assert.IsTrue(half < 2.262 && half > 2.228, "a fractional df lies between its neighbours: " + half);
            Assert.IsTrue(double.IsNaN(G0Stats.TQuantile975(0.5)));
        }

        [TestMethod]
        public void BatchMeansCutTheWindowByTimeAndLeaveOutsideAndBadSamplesOut()
        {
            var t = new List<double>();
            var v = new List<double>();
            for (int i = 0; i < 1000; i++)
            {
                double time = 100.0 + i * 0.01;
                t.Add(time);
                v.Add(Math.Floor((time - 100.0) / 1.0));
            }
            t.Add(99.0);
            v.Add(1e6);
            t.Add(111.0);
            v.Add(1e6);
            t.Add(100.5);
            v.Add(double.NaN);
            double[] means = G0Stats.BatchMeans(t, v, 100.0, 10.0);
            Assert.AreEqual(10, means.Length);
            for (int b = 0; b < 10; b++) Assert.AreEqual(b, means[b], 1e-9, "batch " + b);
        }

        [TestMethod]
        public void AnEmptyBatchIsNaNAndIsLeftOutOfTheSummary()
        {
            double[] means = G0Stats.BatchMeans(new[] { 0.5, 2.5 }, new[] { 4.0, 6.0 }, 0.0, 10.0);
            Assert.AreEqual(4.0, means[0]);
            Assert.IsTrue(double.IsNaN(means[1]));
            Assert.AreEqual(6.0, means[2]);
            BatchSummary s = G0Stats.Summarise(means);
            Assert.AreEqual(2, s.Count);
            Assert.AreEqual(5.0, s.Mean, 1e-12);
        }

        [TestMethod]
        public void SummaryHalfWidthIsTTimesTheStandardError()
        {
            var values = new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            BatchSummary s = G0Stats.Summarise(values);
            Assert.AreEqual(10, s.Count);
            Assert.AreEqual(5.5, s.Mean, 1e-12);
            Assert.AreEqual(3.0276503540974917, s.Sd, 1e-12);
            Assert.AreEqual(2.262 * 3.0276503540974917 / Math.Sqrt(10), s.HalfWidth, 1e-12);
            // P9-v4 2.1's factor for ten batches.
            Assert.AreEqual(0.715, G0Stats.TQuantile975(9) / Math.Sqrt(10), 1e-3);
        }

        [TestMethod]
        public void OneBatchHasAMeanButNoHalfWidthAndNoneIsNaN()
        {
            BatchSummary one = G0Stats.Summarise(new[] { 3.0 });
            Assert.AreEqual(3.0, one.Mean);
            Assert.IsTrue(double.IsNaN(one.HalfWidth));
            BatchSummary none = G0Stats.Summarise(new double[0]);
            Assert.AreEqual(0, none.Count);
            Assert.IsTrue(double.IsNaN(none.Mean));
        }

        [TestMethod]
        public void DifferenceUsesWelchsDegreesOfFreedom()
        {
            var on = new List<double>();
            var off = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                on.Add(i % 2 == 0 ? 1.0 : 3.0);
                off.Add(i % 2 == 0 ? 0.0 : 2.0);
            }
            BatchDifference d = G0Stats.Difference(G0Stats.Summarise(on), G0Stats.Summarise(off));
            Assert.AreEqual(1.0, d.Mean, 1e-12);
            // Equal spreads and counts: df = 2 (n - 1) = 18, se = sqrt(2 s^2 / n).
            Assert.AreEqual(18.0, d.Df, 1e-9);
            double sd = Math.Sqrt(10.0 / 9.0);
            Assert.AreEqual(G0Stats.TQuantile975(18) * Math.Sqrt(2 * sd * sd / 10), d.HalfWidth, 1e-9);
        }

        [TestMethod]
        public void DifferenceWithoutSpreadHasAZeroHalfWidthAndTooFewBatchesHaveNone()
        {
            BatchDifference flat = G0Stats.Difference(G0Stats.Summarise(new[] { 2.0, 2.0, 2.0 }), G0Stats.Summarise(new[] { 1.0, 1.0 }));
            Assert.AreEqual(1.0, flat.Mean, 1e-12);
            Assert.AreEqual(0.0, flat.HalfWidth);
            BatchDifference few = G0Stats.Difference(G0Stats.Summarise(new[] { 2.0 }), G0Stats.Summarise(new[] { 1.0, 1.5 }));
            Assert.IsTrue(double.IsNaN(few.HalfWidth));
        }

        private static BatchSummary Direct(double mean, double hw)
        {
            return new BatchSummary { Mean = mean, HalfWidth = hw, Sd = 0, Count = 10 };
        }

        [TestMethod]
        public void TheStandInAgreesWithinThreeHalfWidthsAndAtMostPointThreeMilliseconds()
        {
            double gap, gapHw;
            Assert.IsTrue(G0Stats.StandInAgrees(new BatchDifference { Mean = 2.05, HalfWidth = 0.1 }, Direct(2.0, 0.01), out gap, out gapHw));
            Assert.AreEqual(0.05, gap, 1e-12);
            Assert.AreEqual(Math.Sqrt(0.1 * 0.1 + 0.01 * 0.01), gapHw, 1e-12);
            // Inside 3 half-widths but more than 0.3 ms off.
            Assert.IsFalse(G0Stats.StandInAgrees(new BatchDifference { Mean = 2.4, HalfWidth = 0.2 }, Direct(2.0, 0.0), out gap, out gapHw));
            // Under 0.3 ms but more than 3 half-widths off.
            Assert.IsFalse(G0Stats.StandInAgrees(new BatchDifference { Mean = 2.2, HalfWidth = 0.02 }, Direct(2.0, 0.01), out gap, out gapHw));
            // A missing half-width is no agreement.
            Assert.IsFalse(G0Stats.StandInAgrees(new BatchDifference { Mean = 2.0, HalfWidth = double.NaN }, Direct(2.0, 0.0), out gap, out gapHw));
        }

        [TestMethod]
        public void TheWindowIsRaisedOnlyAsFarAsThePredictedHalfWidthNeeds()
        {
            var lengths = new[] { 10.0, 20.0, 40.0 };
            Assert.AreEqual(10.0, G0Stats.WindowFor(0.1, 10.0, 0.22, lengths));
            Assert.AreEqual(20.0, G0Stats.WindowFor(0.3, 10.0, 0.22, lengths));
            Assert.AreEqual(40.0, G0Stats.WindowFor(0.4, 10.0, 0.22, lengths));
            Assert.AreEqual(40.0, G0Stats.WindowFor(0.9, 10.0, 0.22, lengths));
            Assert.AreEqual(10.0, G0Stats.WindowFor(double.NaN, 10.0, 0.22, lengths));
        }

        [TestMethod]
        public void SlackAndBudgetFollowTheFrameModel()
        {
            Assert.AreEqual(4.0, G0Stats.Slack(16.0, 10.0, double.NaN, 12.0), 1e-12);
            Assert.AreEqual(2.0, G0Stats.Slack(16.0, 14.0, double.NaN, double.NaN), 1e-12);
            Assert.IsTrue(double.IsNaN(G0Stats.Slack(16.0, double.NaN, double.NaN, double.NaN)));
            Assert.AreEqual(1000.0 / 48.0 - 4.0 - 12.0, G0Stats.Budget(4.0, 12.0), 1e-12);
        }

        [TestMethod]
        public void TheDummyCountScalesToTheTargetWithinItsCap()
        {
            Assert.AreEqual(16, G0Stats.ScaleCount(8, 1.0, 2.0, 400));
            Assert.AreEqual(8, G0Stats.ScaleCount(8, double.NaN, 2.0, 400));
            Assert.AreEqual(400, G0Stats.ScaleCount(8, 0.01, 2.0, 400));
            Assert.AreEqual(1, G0Stats.ScaleCount(8, 100.0, 2.0, 400));
        }

        [TestMethod]
        public void AWindowBatchesItsFramesFromItsOwnStart()
        {
            var frames = new G0FrameSample[20];
            for (int i = 0; i < frames.Length; i++) frames[i] = new G0FrameSample { Time = 50.0 + i * 0.5, FrameMs = i < 10 ? 10.0 : 20.0 };
            var window = new G0Window { Start = 50.0, End = 60.0, Frames = frames, Gpu = new G0GpuSample[0] };
            double[] batches = window.FrameBatches(f => f.FrameMs);
            Assert.AreEqual(10.0, batches[0]);
            Assert.AreEqual(10.0, batches[4]);
            Assert.AreEqual(20.0, batches[5]);
            Assert.AreEqual(20.0, batches[9]);
            Assert.IsTrue(double.IsNaN(window.GpuBatches(g => g.SpanMs)[0]));
        }

        [TestMethod]
        public void TheCompositePointLiesBetweenTheOpaqueAndTheTransparentEvents()
        {
            int composite = G0Probe.Rank(G0Probe.CompositeEvent);
            Assert.IsTrue(G0Probe.Rank(CameraEvent.AfterForwardOpaque) < composite);
            Assert.IsTrue(G0Probe.Rank(CameraEvent.AfterSkybox) < composite);
            Assert.IsTrue(G0Probe.Rank(CameraEvent.AfterForwardAlpha) > composite);
            Assert.IsTrue(G0Probe.Rank(CameraEvent.BeforeImageEffects) > composite);
            Assert.IsTrue(G0Probe.Rank(CameraEvent.AfterEverything) > G0Probe.Rank(CameraEvent.AfterImageEffects));
            // Every event of the enum has a place.
            foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent))) Assert.IsTrue(G0Probe.Rank(e) >= 0, e + " has no rank");
        }

        [TestMethod]
        public void MetricKeysKeepOnlyTheRowsCharacters()
        {
            Assert.AreEqual("Camera_00", G0Probe.Key("Camera 00"));
            Assert.AreEqual("ReDefinition.VesselShadowMask", G0Probe.Key("ReDefinition.VesselShadowMask"));
            Assert.AreEqual("a_b_c", G0Probe.Key("a(b)c"));
            Assert.AreEqual("_", G0Probe.Key(""));
        }

        [TestMethod]
        public void TheBaseViewsAreTheSixOfOneStartAndTheOptionalTerminatorLast()
        {
            // Fix round 3: the terminator before the map view.
            CollectionAssert.AreEqual(new[] { "ksc", "tracking", "flight_ground", "flight_10km", "orbit_day", "terminator", "map" }, G0Probe.BaseViews);
            Assert.AreEqual(G0Probe.OptionalView, G0Probe.BaseViews[G0Probe.BaseViews.Length - 2]);
        }

        [TestMethod]
        public void LogLinesAreCountedByTheirLeadingTagAndOursAreLeftOut()
        {
            Assert.AreEqual("[Collision Enhancer]", G0Sampler.LogSource("[Collision Enhancer] EXPLODE on launchClamp"));
            Assert.AreEqual("Packing Kerbal X Debris", G0Sampler.LogSource("Packing Kerbal X Debris"));
            Assert.AreEqual(40, G0Sampler.LogSource(new string('x', 80)).Length);
            Assert.AreEqual("(empty)", G0Sampler.LogSource(""));
            Assert.IsTrue(G0Sampler.IsOwnLine("ATMORESULT {\"series\":\"K-G0\"}"));
            Assert.IsTrue(G0Sampler.IsOwnLine("[ReDefinition] Atmospheres: Probe: G0: x"));
            Assert.IsFalse(G0Sampler.IsOwnLine("[Scatterer][Debug] Mapping EVE clouds"));
        }

        [TestMethod]
        public void TheTopSourcesAreTheLoudestFirstWithTheirRate()
        {
            var sources = new System.Collections.Generic.Dictionary<string, int> { { "[A]", 10 }, { "[B]", 300 }, { "[C]", 50 }, { "[D]", 5 } };
            Assert.AreEqual("[B]: 300 (30/s) | [C]: 50 (5/s) | [A]: 10 (1/s)", G0Probe.TopSources(sources, 3, 10.0));
            Assert.AreEqual("none", G0Probe.TopSources(new System.Collections.Generic.Dictionary<string, int>(), 3, 10.0));
        }

        [TestMethod]
        public void TheBoundResourceNeedsAMarginOfHalfAMillisecondOrFivePercent()
        {
            // K-G0 full 12-04: tracking M 2.31 G 0.17 -> main; flight_10km M 12.07 G 11.68 T 12.39 -> balanced; orbit_day M 11.02 G 11.40 T 12.08 -> balanced.
            Assert.AreEqual("main", G0Stats.Bound(2.41, 2.31, 0.17));
            Assert.AreEqual("balanced", G0Stats.Bound(12.39, 12.07, 11.68));
            Assert.AreEqual("balanced", G0Stats.Bound(12.08, 11.02, 11.40));
            Assert.AreEqual("gpu", G0Stats.Bound(16.0, 10.0, 15.5));
            Assert.AreEqual("main", G0Stats.Bound(19.3, 18.8, 8.0));
            // 5 % of a 20 ms frame is 1 ms: 0.8 ms apart is balanced.
            Assert.AreEqual("balanced", G0Stats.Bound(20.0, 19.0, 19.8));
            Assert.AreEqual("unknown", G0Stats.Bound(10.0, double.NaN, 5.0));
        }

        [TestMethod]
        public void TheWindowFollowsWhicheverOfGAndMIsFurtherAboveItsLimit()
        {
            var lengths = new[] { 10.0, 20.0, 40.0 };
            // G inside its limit, M at 0.4 ms against 0.3: M decides (ratio 1.33 -> 20 s gives 0.94).
            Assert.AreEqual(20.0, G0Stats.WindowForBoth(0.1, 0.22, 0.4, 0.3, 10.0, lengths));
            // G at 0.4 against 0.22 (ratio 1.82 -> 40 s), M inside.
            Assert.AreEqual(40.0, G0Stats.WindowForBoth(0.4, 0.22, 0.2, 0.3, 10.0, lengths));
            Assert.AreEqual(10.0, G0Stats.WindowForBoth(0.1, 0.22, 0.2, 0.3, 10.0, lengths));
            // A missing half-width does not count; both missing keep the measured length.
            Assert.AreEqual(20.0, G0Stats.WindowForBoth(double.NaN, 0.22, 0.4, 0.3, 10.0, lengths));
            Assert.AreEqual(10.0, G0Stats.WindowForBoth(double.NaN, 0.22, double.NaN, 0.3, 10.0, lengths));
        }
    }
}
