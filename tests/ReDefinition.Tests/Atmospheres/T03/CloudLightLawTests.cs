using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.T03
{
    // THE LAW of the clouds' light (master plan 47.1 (A), the third design; CloudLightMath.Streams, Leak, Source, Beam, Light, SkyShares): its functions against
    // numbers computed once by the offline law (the Python the design was measured with) and, as a whole, against photon walks of a slab that follow every
    // scattering order (tools/weather_metrics/light_mc_slab.py: the walk's radiance over a white card facing the sun, for a slab of a TRUE optical depth under a
    // sun elevation, seen at an elevation in the sun's azimuth; the scaled medium's depth is (1 - f) times the true one).
    [TestClass]
    public class CloudLightLawTests
    {
        // The clouds' medium (the droplets of 15 um; WOLKEN-KONZEPT F7a).
        private static readonly CloudLightMath.LightMedium M = CloudLightMath.Droplets;
        // The streams' and the leak's formulas are checked in the medium their offline numbers were computed in (the delta-scaled dual lobe of 2026-11-28: g' and gamma; the
        // diffuse depth scale 1): the formulas take nothing else of a medium.
        private static readonly CloudLightMath.LightMedium M0 = new CloudLightMath.LightMedium { Gs = 0.4311717861, Gamma = 0.4266211604, K = 1.0 };

        [TestMethod]
        public void TheMediumOfTheDroplets()
        {
            // the diffraction peak's share, the Draine lobe's mean cosine and its delta-scaled two-stream (Joseph, Wiscombe, Weinman 1976 with f = chi2)
            Assert.AreEqual(1.0 - M.DraineW, M.F, 1e-12);
            Assert.AreEqual(0.7514, M.DraineMeanCos, 2e-4);
            Assert.AreEqual(0.3949, M.K, 2e-4);
            Assert.AreEqual(0.3705, M.Gs, 5e-4);
            Assert.AreEqual(0.75 * (1.0 - M.Gs), M.Gamma, 1e-12);
            Assert.AreEqual(0.1865, M.DiffuseDecay, 2e-4);
        }

        [TestMethod]
        public void TheStreamsWithALeakAreTheOfflineLaws()
        {
            double fp, fm;
            CloudLightMath.Streams(0.5, 7.0, 0.6, 0.05, M0, out fp, out fm);
            Assert.AreEqual(0.32578533, fp, 1e-6);
            Assert.AreEqual(0.27258082, fm, 1e-6);
            CloudLightMath.Streams(2.0, 7.0, 0.6, 0.05, M0, out fp, out fm);
            Assert.AreEqual(0.21612155, fp, 1e-6);
            Assert.AreEqual(0.35562914, fm, 1e-6);
            CloudLightMath.Streams(3.0, 40.0, 0.3, 0.002, M0, out fp, out fm);
            Assert.AreEqual(0.17150250, fp, 1e-6);
            Assert.AreEqual(0.19055342, fm, 1e-6);
            // the lit surface takes no diffuse light from outside
            CloudLightMath.Streams(0.0, 1.0, 1.0, 0.8, M0, out fp, out fm);
            Assert.AreEqual(0.11709137, fp, 1e-6);
            Assert.AreEqual(0.0, fm, 1e-9);
        }

        [TestMethod]
        public void WithoutALeakTheStreamsAreTheConservativeSlabs()
        {
            double fp, fm;
            CloudLightMath.Streams(0.5, 7.0, 0.6, 0.0, M0, out fp, out fm);
            Assert.AreEqual(0.40954900, fp, 1e-6);
            Assert.AreEqual(0.29177815, fm, 1e-6);
            CloudLightMath.Streams(3.0, 40.0, 0.3, 0.0, M0, out fp, out fm);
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
            Assert.AreEqual(1.43693834, CloudLightMath.Leak(1.0, M0), 1e-6);
            Assert.AreEqual(0.17795326, CloudLightMath.Leak(5.0, M0), 1e-6);
            Assert.AreEqual(0.00258877, CloudLightMath.Leak(50.0, M0), 1e-7);
            Assert.IsTrue(CloudLightMath.Leak(1e4, M0) < 1e-7);
        }

        [TestMethod]
        public void TheBeamIsThePhaseAtNoDepthAndThePeaksOrdersBeyond()
        {
            // at no optical depth it is the droplets' phase over 1 - F
            foreach (double mu in new[] { -0.9, -0.2, 0.4, 0.95, 1.0 })
                Assert.AreEqual(CloudLightMath.Phase(mu, M) / (1.0 - M.F), CloudLightMath.Beam(mu, 0.0, 0.0, M), 1e-9 * CloudLightMath.Phase(mu, M) / (1.0 - M.F), "mu " + mu);
            // the beam falls with the depth toward the light (exp(-ts); the peak's orders move light between angles, they add none)
            Assert.IsTrue(CloudLightMath.Beam(0.3, 2.0, 1.0, M) < CloudLightMath.Beam(0.3, 0.0, 1.0, M) && CloudLightMath.Beam(0.3, 2.0, 1.0, M) > 0.0);
            // through more depth the peak's orders widen it: less straight ahead, more a little off it
            Assert.IsTrue(CloudLightMath.Beam(1.0, 0.0, 3.0, M) < CloudLightMath.Beam(1.0, 0.0, 0.0, M));
            Assert.IsTrue(CloudLightMath.Beam(Math.Cos(0.1), 0.0, 3.0, M) > CloudLightMath.Beam(Math.Cos(0.1), 0.0, 0.0, M));
        }

        // The radiance of a slab over a white card facing the sun, the law marched through it (the offline law3.slab_view).
        private static double SlabView(double tauTrue, double sunElevDeg, double elevDeg)
        {
            return SlabView(tauTrue, sunElevDeg, elevDeg, M);
        }

        // The medium of 2026-11-28 in the new code (alpha 0 turns the Draine lobe into the back HG lobe; F its own f = g^2, K 1).
        private static readonly CloudLightMath.LightMedium MOld = new CloudLightMath.LightMedium
        {
            Gs = 0.4311717861, Gamma = 0.4266211604, K = 1.0, F = 0.574564, HgG = 0.85, DraineG = -0.3, DraineAlpha = 0.0, DraineW = 0.08
        };

        [TestMethod, TestCategory("Explore")]
        public void ExploreTheOldAndTheNewLawAgainstTheDropletsWalks()
        {
            double[,] views =
            {
                { 2, 20, 90, 0.03375 }, { 2, 20, 53, 0.05936 }, { 2, 46, 90, 0.05184 }, { 2, 46, 53, 0.08145 },
                { 10, 20, 90, 0.11353 }, { 10, 20, 53, 0.14588 }, { 10, 46, 90, 0.27234 }, { 10, 46, 53, 0.35410 },
                { 50, 20, 90, 0.20807 }, { 50, 20, 53, 0.25735 }, { 50, 46, 90, 0.56924 }, { 50, 46, 53, 0.59957 },
                { 2, 20, 20, 0.13851 }, { 2, 46, 20, 0.15503 }, { 10, 20, 20, 0.22071 }, { 10, 46, 20, 0.31555 }, { 50, 20, 20, 0.26664 }, { 50, 46, 20, 0.49482 },
                { 2, 20, -53, 0.03836 }, { 2, 46, -53, 0.05676 }, { 10, 20, -53, 0.10488 }, { 10, 46, -53, 0.31868 }, { 50, 20, -53, 0.04573 }, { 50, 46, -53, 0.15581 }
            };
            string s = "";
            for (int i = 0; i < views.GetLength(0); i++)
                s += string.Format("\n tau {0} sun {1} view {2}: new {3:0.000} old {4:0.000}", views[i, 0], views[i, 1], views[i, 2],
                                   SlabView(views[i, 0], views[i, 1], views[i, 2], M) / views[i, 3], SlabView(views[i, 0], views[i, 1], views[i, 2], MOld) / views[i, 3]);
            Assert.Inconclusive(s);
        }

        private static double SlabView(double tauTrue, double sunElevDeg, double elevDeg, CloudLightMath.LightMedium M)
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
        public void ADecksTopIsThePhotonWalksWithinAQuarter()
        {
            // true optical depth, sun elevation, view elevation, the walk's radiance over a white card
            // the droplets' walks (light_mc_slab.py --droplet 15, 400000 photons, albedo 0.99999; 2026-11-29, WOLKEN-KONZEPT F7a). MEASURED: 0.81 to 1.24 (the law of
            // 2026-11-28 against these real droplets: 1.11 to 2.46, thin decks twice too bright); the remaining error is the Eddington source's angular shape
            // (a thin deck at a low sun seen from the zenith too bright, a deck seen at 53 degrees with a high sun too dark): a tuning item of the law, not of the medium.
            double[,] walk =
            {
                { 2, 20, 90, 0.03375 }, { 2, 20, 53, 0.05936 }, { 2, 46, 90, 0.05184 }, { 2, 46, 53, 0.08145 },
                { 10, 20, 90, 0.11353 }, { 10, 20, 53, 0.14588 }, { 10, 46, 90, 0.27234 }, { 10, 46, 53, 0.35410 },
                { 50, 20, 90, 0.20807 }, { 50, 20, 53, 0.25735 }, { 50, 46, 90, 0.56924 }, { 50, 46, 53, 0.59957 }
            };
            string all = "";
            bool ok = true;
            for (int i = 0; i < walk.GetLength(0); i++)
            {
                double ratio = SlabView(walk[i, 0], walk[i, 1], walk[i, 2]) / walk[i, 3];
                all += " [" + walk[i, 0] + "/" + walk[i, 1] + "/" + walk[i, 2] + " " + ratio.ToString("0.000") + "]";
                ok &= ratio > 0.79 && ratio < 1.26;
            }
            Assert.IsTrue(ok, "the law over the walk (tau / sun / view):" + all);
        }

        [TestMethod]
        public void ADecksTopSeenShallowAndItsBaseStayInTheMeasuredBands()
        {
            // MEASURED against the droplets' walks (2026-11-29): the top seen at 20 degrees 0.69 to 0.90 of the walk (the law of 2026-11-28: 1.20 to 1.50); the base seen
            // from below at 53 degrees 0.75 to 1.54 (before: 0.52 to 3.89; a thin deck's base is the law's known excess). Known and kept for the law's tuning: a deck seen
            // shallow is up to 31 % too dark, a thin deck's base up to 54 % too bright, a thick base up to 25 % too dark.
            double[,] shallow = { { 2, 20, 0.13851 }, { 2, 46, 0.15503 }, { 10, 20, 0.22071 }, { 10, 46, 0.31555 }, { 50, 20, 0.26664 }, { 50, 46, 0.49482 } };
            string all = "";
            bool ok = true;
            for (int i = 0; i < shallow.GetLength(0); i++)
            {
                double ratio = SlabView(shallow[i, 0], shallow[i, 1], 20) / shallow[i, 2];
                all += " [top20 " + shallow[i, 0] + "/" + shallow[i, 1] + " " + ratio.ToString("0.000") + "]";
                ok &= ratio > 0.67 && ratio < 0.92;
            }
            double[,] below = { { 2, 20, 0.03836 }, { 2, 46, 0.05676 }, { 10, 20, 0.10488 }, { 10, 46, 0.31868 }, { 50, 20, 0.04573 }, { 50, 46, 0.15581 } };
            for (int i = 0; i < below.GetLength(0); i++)
            {
                double ratio = SlabView(below[i, 0], below[i, 1], -53) / below[i, 2];
                all += " [base " + below[i, 0] + "/" + below[i, 1] + " " + ratio.ToString("0.000") + "]";
                ok &= ratio > 0.73 && ratio < 1.56;
            }
            Assert.IsTrue(ok, all);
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
            // the ground's light that came up through it: below the diffuse transmission 1 / (1 + decay T)
            Assert.IsTrue(ground < 1.0 / (1.0 + M.DiffuseDecay * 80.0), "ground " + ground);
            // its base seen from below: the sky's light that came through, 1 / (1 + decay T) and a little more
            CloudLightMath.SkyShares(80.0, 0.0, 1.0, M, out sky, out ground);
            Assert.IsTrue(sky > 0.5 / (1.0 + M.DiffuseDecay * 80.0) && sky < 2.0 / (1.0 + M.DiffuseDecay * 80.0), "sky " + sky);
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
