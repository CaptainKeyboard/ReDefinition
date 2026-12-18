using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // S0 P20 M1 (FIELD-I1-CHECK M1): the k20 pose rows' frame-time tail and build frames (S0FrameTail) on synthetic frames.
    [TestClass]
    public class S0FrameTailTests
    {
        [TestMethod]
        public void TheTailAndTheBuildFramesComeFromEveryFrame()
        {
            // 1 000 frames of 16 ms, frame 500 lasts 40 ms (a build applied in it), frame 501 30 ms, and 9 more frames of 25 ms
            const int n = 1000;
            var start = new double[n];
            var ms = new double[n];
            double t = 100.0;
            for (int i = 0; i < n; i++)
            {
                ms[i] = i == 500 ? 40.0 : (i == 501 ? 30.0 : (i % 100 == 7 ? 25.0 : 16.0));
                start[i] = t;
                t += ms[i] / 1000.0;
            }
            double apply = start[500] + 0.010;
            S0FrameTail tail = S0FrameTail.Of(new List<double[]> { start }, new List<double[]> { ms }, new List<double> { apply, 1.0 });
            Assert.AreEqual(n, tail.Frames);
            Assert.AreEqual(40.0, tail.MaxMs);
            // the slowest 1 % = 10 frames: 40, 30 and eight of 25
            Assert.AreEqual(1000.0 / ((40.0 + 30.0 + 8 * 25.0) / 10.0), tail.OnePercentLowFps, 1e-9);
            // nearest rank 0.99 of 1 000 sorted frames: index 990, the first of the ten slowest
            Assert.AreEqual(25.0, tail.P99Ms);
            Assert.AreEqual(1, tail.BuildFrames, "the apply time outside the window counts nowhere");
            Assert.AreEqual(40.0, tail.BuildFrameMsMax);
            Assert.AreEqual(40.0, tail.BuildFrameMsMean);
            Assert.AreEqual(30.0, tail.AfterBuildFrameMsMax);
            Assert.AreEqual(1, tail.BuildFramesOver48, "40 ms > 1 000 / 48 ms");
            // no frames, no applies: NaN rows, zero counts
            S0FrameTail none = S0FrameTail.Of(new List<double[]>(), new List<double[]>(), new List<double>());
            Assert.AreEqual(0, none.Frames);
            Assert.IsTrue(double.IsNaN(none.P99Ms) && double.IsNaN(none.BuildFrameMsMax));
            Assert.IsTrue(double.IsNaN(none.OrdinaryP99Ms));
            Assert.AreEqual(1000.0 / 50.0, none.ApplyBarMs, "no ordinary frames: the floor (D-FPS-8: 50 fps)");
        }

        // D-FPS-3 ADDENDUM: the ordinary p99 leaves out the applied frame, the frame after it and the staging frames, so the bar does not
        // grow with what it judges; the bar is max(1 000 / 48, ordinary p99) and both frames of an apply are judged against it.
        [TestMethod]
        public void TheOrdinaryTailLeavesOutApplyAfterAndStagingFrames()
        {
            // 1 000 frames of 16 ms; 8 ordinary slow frames of 23 ms (i % 100 == 7, i < 800); 33 staging frames 800..832 of 30 ms; an
            // applied frame 900 of 22 ms and its after frame 901 of 24 ms
            const int n = 1000;
            var start = new double[n];
            var ms = new double[n];
            var stages = new List<double>();
            double t = 50.0;
            for (int i = 0; i < n; i++)
            {
                ms[i] = 16.0;
                if (i % 100 == 7 && i < 800) ms[i] = 23.0;
                if (i >= 800 && i < 833) ms[i] = 30.0;
                if (i == 900) ms[i] = 22.0;
                if (i == 901) ms[i] = 24.0;
                start[i] = t;
                if (i >= 800 && i < 833) stages.Add(t + 0.001);
                t += ms[i] / 1000.0;
            }
            var applies = new List<double> { start[900] + 0.002 };
            S0FrameTail all = S0FrameTail.Of(new List<double[]> { start }, new List<double[]> { ms }, applies);
            // with every frame the p99 (index 990 of 1 000) is a staging frame's 30 ms
            Assert.AreEqual(30.0, all.P99Ms);
            S0FrameTail tail = S0FrameTail.Of(new List<double[]> { start }, new List<double[]> { ms }, applies, stages);
            Assert.AreEqual(33, tail.StageFrames);
            Assert.AreEqual(n - 33 - 2, tail.OrdinaryFrames);
            // 965 ordinary frames, nearest rank 0.99 (G0UnitTable.Quantile) -> index floor(0.99 x 965) = 955: the slowest 8 (23 ms) sit at
            // 957..964
            Assert.AreEqual(16.0, tail.OrdinaryP99Ms);
            Assert.AreEqual(1000.0 / 50.0, tail.ApplyBarMs, "max(20, 16)");
            Assert.AreEqual(1, tail.BuildFrames);
            Assert.AreEqual(1, tail.BuildFramesOverBar, "the applied frame 22 ms and its after frame 24 ms both exceed 20");
            // the same apply in a pose whose ordinary p99 is above both frames passes: 30 ordinary frames of 25 ms make p99 25 ms
            for (int i = 0; i < 30; i++) ms[100 + 3 * i] = 25.0;
            S0FrameTail slow = S0FrameTail.Of(new List<double[]> { start }, new List<double[]> { ms }, applies, stages);
            Assert.AreEqual(25.0, slow.OrdinaryP99Ms);
            Assert.AreEqual(25.0, slow.ApplyBarMs);
            Assert.AreEqual(0, slow.BuildFramesOverBar);
        }
    }
}
