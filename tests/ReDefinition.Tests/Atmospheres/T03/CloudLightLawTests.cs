using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests
{
    // THE LAW of the clouds' light (master plan 47.1 (A), the third design; CloudLightMath.Streams, Leak, Source, Beam, Light, SkyShares): its functions against
    // numbers computed once by the offline law (the Python the design was measured with) and, as a whole, against photon walks of a slab that follow every
    // scattering order (tools/weather_metrics/light_mc_slab.py: the walk's radiance over a white card facing the sun, for a slab of a TRUE optical depth under a
    // sun elevation, seen at an elevation in the sun's azimuth; the scaled medium's depth is (1 - f) times the true one).
    [TestClass]
    public class CloudLightLawTests
    {
        private static readonly CloudLightMath.LightMedium M = CloudLightMath.MediumOf(0.85, -0.3, 0.92);

        [TestMethod]
        public void TheMediumOfTheDropletsPhaseFunction()
        {
            Assert.AreEqual(0.758, M.G, 1e-9);
            Assert.AreEqual(0.574564, M.F, 1e-9);
            Assert.AreEqual(0.4311717861, M.Gs, 1e-9);
            Assert.AreEqual(0.4266211604, M.Gamma, 1e-9);
        }

        [TestMethod]
        public void TheStreamsWithALeakAreTheOfflineLaws()
        {
            double fp, fm;
            CloudLightMath.Streams(0.5, 7.0, 0.6, 0.05, M, out fp, out fm);
            Assert.AreEqual(0.32578533, fp, 1e-6);
            Assert.AreEqual(0.27258082, fm, 1e-6);
            CloudLightMath.Streams(2.0, 7.0, 0.6, 0.05, M, out fp, out fm);
            Assert.AreEqual(0.21612155, fp, 1e-6);
            Assert.AreEqual(0.35562914, fm, 1e-6);
            CloudLightMath.Streams(3.0, 40.0, 0.3, 0.002, M, out fp, out fm);
            Assert.AreEqual(0.17150250, fp, 1e-6);
            Assert.AreEqual(0.19055342, fm, 1e-6);
            // the lit surface takes no diffuse light from outside
            CloudLightMath.Streams(0.0, 1.0, 1.0, 0.8, M, out fp, out fm);
            Assert.AreEqual(0.11709137, fp, 1e-6);
            Assert.AreEqual(0.0, fm, 1e-9);
        }

        [TestMethod]
        public void WithoutALeakTheStreamsAreTheConservativeSlabs()
        {
            double fp, fm;
            CloudLightMath.Streams(0.5, 7.0, 0.6, 0.0, M, out fp, out fm);
            Assert.AreEqual(0.40954900, fp, 1e-6);
            Assert.AreEqual(0.29177815, fm, 1e-6);
            CloudLightMath.Streams(3.0, 40.0, 0.3, 0.0, M, out fp, out fm);
            Assert.AreEqual(0.19005428, fp, 1e-6);
            Assert.AreEqual(0.20208062, fm, 1e-6);
            // a conservative slab returns or passes on all it takes: the net flux F- - F+ plus the beam's is the same at every depth
            double net0 = double.NaN;
            foreach (double t in new[] { 0.0, 1.0, 3.5, 7.0 })
            {
                CloudLightMath.Streams(t, 7.0, 0.6, 0.0, M, out fp, out fm);
                double net = fm - fp + 0.6 * Math.Exp(-t / 0.6);
                if (double.IsNaN(net0)) net0 = net;
                Assert.AreEqual(net0, net, 1e-9, "depth " + t);
            }
        }

        [TestMethod]
        public void TheGeneralSolutionMeetsTheClosedFormWhereTheLeakVanishes()
        {
            // on both sides of the switch (k T = 0.01) the two forms agree: no step in a deck's rim, where the leak rises from 0
            foreach (double T in new[] { 0.5, 5.0, 60.0 })
            {
                double k = 0.0101 / T, leak = k * k / (2.0 * M.Gamma);   // just above the switch
                double fpA, fmA, fpB, fmB;
                CloudLightMath.Streams(0.3 * T, T, 0.5, leak, M, out fpA, out fmA);
                CloudLightMath.Streams(0.3 * T, T, 0.5, 0.0, M, out fpB, out fmB);
                Assert.AreEqual(fpB, fpA, 2e-3 * Math.Max(fpB, 0.01), "F+ at T " + T);
                Assert.AreEqual(fmB, fmA, 2e-3 * Math.Max(fmB, 0.01), "F- at T " + T);
            }
        }

        [TestMethod]
        public void TheLeakFallsWithTheCloudsWidthAndADeckHasNone()
        {
            Assert.AreEqual(1.43693834, CloudLightMath.Leak(1.0, M), 1e-6);
            Assert.AreEqual(0.17795326, CloudLightMath.Leak(5.0, M), 1e-6);
            Assert.AreEqual(0.00258877, CloudLightMath.Leak(50.0, M), 1e-7);
            Assert.IsTrue(CloudLightMath.Leak(1e4, M) < 1e-7);
        }

        [TestMethod]
        public void TheBeamIsTheOfflineLaws()
        {
            Assert.AreEqual(4.36546430, CloudLightMath.Beam(1.0, 0.5, 0.2, M), 1e-6);
            Assert.AreEqual(0.01851120, CloudLightMath.Beam(0.3, 2.0, 1.0, M), 1e-7);
            Assert.AreEqual(0.06057597, CloudLightMath.Beam(-0.7, 0.1, 3.0, M), 1e-7);
            // at no optical depth it is the phase function over 1 - f
            Assert.AreEqual(CloudLightMath.Phase(0.4, 0.85, -0.3, 0.92, 1.0) / (1.0 - M.F), CloudLightMath.Beam(0.4, 0.0, 0.0, M), 1e-12);
        }

        // The radiance of a slab over a white card facing the sun, the law marched through it (the offline law3.slab_view).
        private static double SlabView(double tauTrue, double sunElevDeg, double elevDeg)
        {
            const int n = 800;
            double mu0 = Math.Sin(sunElevDeg * Math.PI / 180.0), sinV = Math.Sin(elevDeg * Math.PI / 180.0), mv = Math.Abs(sinV);
            bool fromBelow = elevDeg < 0;
            // the direction to the camera against the travel direction of the sun's light, both in the sun's azimuth
            double mu = -Math.Cos((elevDeg - sunElevDeg) * Math.PI / 180.0);
            double total = (1.0 - M.F) * tauTrue;
            // the ray travels from the cloud to the camera: its vertical component is the camera's elevation sine; its component along the sun's horizontal direction
            double dUp = -sinV, dSh = -Math.Cos(elevDeg * Math.PI / 180.0);
            var cloud = new CloudLightMath.LawCloud { T = total, Ta = 1e9, Nu = 1.0, Cover = 1.0 };
            double sum = 0.0;
            for (int i = 0; i < n; i++)
            {
                double tv = (i + 0.5) * total / n;
                double tr = (fromBelow ? total - tv : tv) / mv;
                cloud.Tn = tv;
                double j = CloudLightMath.Light(cloud, mu0, mu, dUp, dSh, tv / mu0, tv / mu0, tr, M);
                sum += j * Math.Exp(-tr) * (total / n) / mv;
            }
            return Math.PI * sum;
        }

        [TestMethod]
        public void ADecksTopIsThePhotonWalksWithinATenth()
        {
            // true optical depth, sun elevation, view elevation, the walk's radiance over a white card
            double[,] walk =
            {
                { 2, 20, 90, 0.07579 }, { 2, 20, 53, 0.10228 }, { 2, 46, 90, 0.11621 }, { 2, 46, 53, 0.16083 },
                { 10, 20, 90, 0.18108 }, { 10, 20, 53, 0.20985 }, { 10, 46, 90, 0.41817 }, { 10, 46, 53, 0.46292 },
                { 50, 20, 90, 0.26019 }, { 50, 20, 53, 0.27783 }, { 50, 46, 90, 0.65441 }, { 50, 46, 53, 0.67010 }
            };
            for (int i = 0; i < walk.GetLength(0); i++)
            {
                double ratio = SlabView(walk[i, 0], walk[i, 1], walk[i, 2]) / walk[i, 3];
                Assert.IsTrue(ratio > 0.90 && ratio < 1.11, "tau " + walk[i, 0] + " sun " + walk[i, 1] + " view " + walk[i, 2] + ": the law over the walk " + ratio);
            }
        }

        [TestMethod]
        public void ADecksTopSeenShallowAndItsBaseStayInTheMeasuredBands()
        {
            // the top seen at 20 degrees: 0.80 to 1.07 of the walk; the base seen from below at 53 degrees: 0.95 to 1.45 (a thin deck's base is the law's known excess)
            double[,] shallow = { { 2, 20, 0.19364 }, { 2, 46, 0.24434 }, { 10, 20, 0.27530 }, { 10, 46, 0.46420 }, { 50, 20, 0.32064 }, { 50, 46, 0.60267 } };
            for (int i = 0; i < shallow.GetLength(0); i++)
            {
                double ratio = SlabView(shallow[i, 0], shallow[i, 1], 20) / shallow[i, 2];
                Assert.IsTrue(ratio > 0.80 && ratio < 1.08, "top at 20 degrees, tau " + shallow[i, 0] + " sun " + shallow[i, 1] + ": " + ratio);
            }
            double[,] below = { { 2, 20, 0.08807 }, { 2, 46, 0.15497 }, { 10, 20, 0.09311 }, { 10, 46, 0.27280 }, { 50, 20, 0.02766 }, { 50, 46, 0.08140 } };
            for (int i = 0; i < below.GetLength(0); i++)
            {
                double ratio = SlabView(below[i, 0], below[i, 1], -53) / below[i, 2];
                Assert.IsTrue(ratio > 0.95 && ratio < 1.45, "base, tau " + below[i, 0] + " sun " + below[i, 1] + ": " + ratio);
            }
        }

        [TestMethod]
        public void AThickDecksTopIsBrighterThanAThinOnesAndRainCloudsAreTheWhitestFromAbove()
        {
            // the fault of the model before: a thin deck's top 4 to 9 times too bright, a thick one's too dark (the owner: rain clouds must be the whitest from above)
            double thin = SlabView(2, 46, 90), mid = SlabView(10, 46, 90), thick = SlabView(50, 46, 90);
            Assert.IsTrue(thick > 1.4 * mid && mid > 3.0 * thin, "thin " + thin + " mid " + mid + " thick " + thick);
        }

        [TestMethod]
        public void ASingleCloudsLeakDarkensItAgainstADeckOfTheSameDepth()
        {
            var deck = new CloudLightMath.LawCloud { Tn = 2.0, T = 8.0, Ta = 1e9, Nu = 1.0, Cover = 1.0 };
            var cell = new CloudLightMath.LawCloud { Tn = 2.0, T = 8.0, Ta = 4.0, Nu = 1.0, Cover = 0.0 };
            var field = new CloudLightMath.LawCloud { Tn = 2.0, T = 8.0, Ta = 4.0, Nu = 1.0, Cover = 0.75 };
            double a = CloudLightMath.Light(deck, 0.7, -0.7, -1.0, 0.0, 2.0 / 0.7, 2.0 / 0.7, 2.0, M);
            double b = CloudLightMath.Light(cell, 0.7, -0.7, -1.0, 0.0, 2.0 / 0.7, 2.0 / 0.7, 2.0, M);
            double c = CloudLightMath.Light(field, 0.7, -0.7, -1.0, 0.0, 2.0 / 0.7, 2.0 / 0.7, 2.0, M);
            Assert.IsTrue(b < c && c < a, "deck " + a + " field " + c + " cell " + b);
        }

        [TestMethod]
        public void UnderEqualRadiancesTheSkysAndTheGroundsSharesAddUpToOneAtEveryDepth()
        {
            foreach (double tu in new[] { 0.0, 0.3, 4.0, 60.0 })
                foreach (double tb in new[] { 0.0, 1.0, 25.0 })
                    foreach (double dUp in new[] { -1.0, -0.3, 0.0, 0.6 })
                    {
                        double sky, ground;
                        CloudLightMath.SkyShares(tu, tb, dUp, M, out sky, out ground);
                        Assert.AreEqual(1.0, sky + ground, 1e-12, "tu " + tu + " tb " + tb + " dUp " + dUp);
                    }
        }

        [TestMethod]
        public void TheSkysShareOfAThinSampleIsAHalfAndOfAThickTopSeenFromAboveNearlyOne()
        {
            double sky, ground;
            // a thin sample seen level: half the sky's radiance (a hemisphere's light on a scatterer), half the ground's
            CloudLightMath.SkyShares(0.0, 0.0, 0.0, M, out sky, out ground);
            Assert.AreEqual(0.5, sky, 1e-12);
            Assert.AreEqual(0.5, ground, 1e-12);
            // the top of a thick cloud seen from above: nearly the whole sky, nothing of the ground
            CloudLightMath.SkyShares(0.0, 80.0, -1.0, M, out sky, out ground);
            Assert.IsTrue(sky > 0.95 && sky <= 1.0, "sky " + sky);
            Assert.IsTrue(ground < 0.03, "ground " + ground);
            // its base seen from below: the sky's light that came through, 1 / (1 + gamma T) and a little more
            CloudLightMath.SkyShares(80.0, 0.0, 1.0, M, out sky, out ground);
            Assert.IsTrue(sky > 0.5 / (1.0 + M.Gamma * 80.0) && sky < 2.0 / (1.0 + M.Gamma * 80.0), "sky " + sky);
        }

        [TestMethod]
        public void TheFarMeansIncidenceIsTheLambertSpheres()
        {
            Assert.AreEqual(2.0 / 3.0, CloudLightMath.FarIncidence(1.0), 1e-12);            // the light behind the viewer: the full disc
            Assert.AreEqual(2.0 / (3.0 * Math.PI), CloudLightMath.FarIncidence(0.0), 1e-12);  // the half disc
            Assert.AreEqual(0.05, CloudLightMath.FarIncidence(-1.0), 1e-12);                 // against the light: the floor
        }
    }
}
