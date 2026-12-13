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
        }
    }
}
