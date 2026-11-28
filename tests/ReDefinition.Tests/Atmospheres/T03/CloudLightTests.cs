using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests
{
    // The pure parts of the cloud light (package T03): the phase function and its normalisation, the silver lining ratio, the tap layout of the
    // light march, the sun's colour through the air, the ambient floor and the settings. The law of the sun's, the sky's and the ground's light
    // has its own tests (CloudLightLawTests). The shader mirrors these functions.
    [TestClass]
    public class CloudLightMathTests
    {
        private const double G1 = 0.85, G2 = -0.3, W1 = 0.92;

        [TestMethod]
        public void ThePhaseFunctionIntegratesToOneOverTheSphereAtEveryEccentricity()
        {
            foreach (double ecc in new[] { 1.0, 0.5, 0.25, 0.125 })
                Assert.AreEqual(1.0, CloudLightMath.PhaseIntegral(G1, G2, W1, ecc, 200001), 0.01, "ecc " + ecc);
        }

        [TestMethod]
        public void TheForwardLobeBrightensDirectionsNearTheSunTwoToOneAtLeast()
        {
            double near = CloudLightMath.Phase(Math.Cos(10.0 * Math.PI / 180.0), G1, G2, W1, 1.0);
            double far = CloudLightMath.Phase(Math.Cos(75.0 * Math.PI / 180.0), G1, G2, W1, 1.0);
            Assert.IsTrue(near / far >= 2.0, "near " + near + " far " + far);
        }

        [TestMethod]
        public void TheNegatedForwardLobeLosesTheSilverLining()
        {
            double near = CloudLightMath.Phase(Math.Cos(10.0 * Math.PI / 180.0), -G1, -G2, W1, 1.0);
            double far = CloudLightMath.Phase(Math.Cos(75.0 * Math.PI / 180.0), -G1, -G2, W1, 1.0);
            Assert.IsTrue(near / far < 2.0, "ratio " + near / far);
        }

        [TestMethod]
        public void TheSunComesOutRedWhenItIsLow()
        {
            double[] tau = { 0.0764, 0.138, 0.295 };
            double highR = CloudLightMath.SunAir(Math.Sin(60.0 * Math.PI / 180.0), tau[0], 2000.0, 8000.0);
            double highB = CloudLightMath.SunAir(Math.Sin(60.0 * Math.PI / 180.0), tau[2], 2000.0, 8000.0);
            double lowR = CloudLightMath.SunAir(Math.Sin(2.0 * Math.PI / 180.0), tau[0], 2000.0, 8000.0);
            double lowB = CloudLightMath.SunAir(Math.Sin(2.0 * Math.PI / 180.0), tau[2], 2000.0, 8000.0);
            Assert.IsTrue(highB / highR > 0.8, "a high sun stays nearly white");
            Assert.IsTrue(lowB / lowR < 0.1, "a sun at 2 degrees loses its blue first: " + lowB / lowR);
            Assert.AreEqual(0.0, CloudLightMath.SunAir(-0.2, tau[0], 0.0, 8000.0), 1e-12);
            Assert.AreEqual(1.0, CloudLightMath.SunAir(0.5, tau[0], 0.0, 0.0), 1e-12, "a zero height keeps the frame's colour");
        }

        [TestMethod]
        public void TheWhiteBalancedSunIsWhiteAtTheZenithAndKeepsOnlyThePathBeyondItReddening()
        {
            double[] tau = { 0.0764, 0.138, 0.295 };
            // At the zenith above the point the colour is the frame's own (T03v2); the air mass enters as (m - 1).
            double zenith = CloudLightMath.SunAir(1.0, tau[2], 3000.0, 8000.0, true);
            Assert.AreEqual(1.0, zenith, 2e-3);
            double s35 = Math.Sin(35.0 * Math.PI / 180.0);
            double r = CloudLightMath.SunAir(s35, tau[0], 3000.0, 8000.0, true), b = CloudLightMath.SunAir(s35, tau[2], 3000.0, 8000.0, true);
            Assert.IsTrue(b / r > 0.85, "a cloud top in the sun at 35 degrees is white, not sand-beige: " + b / r);
            double unbalancedB = CloudLightMath.SunAir(s35, tau[2], 3000.0, 8000.0, false), unbalancedR = CloudLightMath.SunAir(s35, tau[0], 3000.0, 8000.0, false);
            Assert.IsTrue(unbalancedB / unbalancedR < b / r, "the unbalanced law is the more yellow");
            double s2 = Math.Sin(2.0 * Math.PI / 180.0);
            Assert.IsTrue(CloudLightMath.SunAir(s2, tau[2], 3000.0, 8000.0, true) / CloudLightMath.SunAir(s2, tau[0], 3000.0, 8000.0, true) < 0.1,
                "a sun at 2 degrees still loses its blue first");
        }

        [TestMethod]
        public void TheCheapKindsAmbientGainIsAQuarterAndTheStructsWhiteBalanceStaysForTheFixtures()
        {
            var d = new CloudLightSettings();
            Assert.AreEqual(0.25f, d.AmbientGain, 1e-6f);
            Assert.IsTrue(d.SunAirWhiteBalance, "the struct's own default; the game's comes from the setting, which is off");
        }

        [TestMethod]
        public void TheLightMarchTapsCoverTheSpanWithGrowingOrEqualSteps()
        {
            double[] e = CloudLightMath.TapEdges(1000.0, 3, 2.0);
            Assert.AreEqual(0.0, e[0], 1e-12);
            Assert.AreEqual(1000.0, e[3], 1e-9);
            Assert.AreEqual((e[2] - e[1]) / (e[1] - e[0]), 2.0, 1e-9);
            double[] u = CloudLightMath.TapEdges(1000.0, 4, 1.0);
            for (int i = 0; i < 4; i++) Assert.AreEqual(250.0, u[i + 1] - u[i], 1e-9);
        }

        [TestMethod]
        public void ABeerLambertSlabMarchedWithTheTapsIsTheExactTransmittance()
        {
            // The midpoint sum of a constant density over any tap layout is the exact optical depth: T(2h) = T(h)^2.
            double sigma = 0.002;
            Func<double, double> t = h =>
            {
                double[] e = CloudLightMath.TapEdges(h, 4, 2.0);
                double tau = 0;
                for (int i = 0; i < 4; i++) tau += sigma * (e[i + 1] - e[i]);
                return Math.Exp(-tau);
            };
            Assert.AreEqual(t(2000.0), t(1000.0) * t(1000.0), 1e-12);
        }

        [TestMethod]
        public void TheAmbientFloorIsAShareOfTheSunsIsotropicLight()
        {
            Assert.AreEqual(0.03 * 3.0 / (4.0 * Math.PI), CloudLightMath.AmbientFloor(0.03, 3.0), 1e-12);
        }

        [TestMethod]
        public void ACloudPassesTheTwoStreamShareOfALightsFluxAsDiffuseLight()
        {
            // PRUEFPROTOKOLL 271: a non-absorbing cloud of tau 2 / 10 passes 1 / (1 + decay tau) of the flux, not exp(-tau)
            Assert.AreEqual(1.0, CloudLightMath.OtherLayersTransmission(0.0, 0.11), 1e-12);
            Assert.AreEqual(1.0 / 1.22, CloudLightMath.OtherLayersTransmission(2.0, 0.11), 1e-12);
            Assert.AreEqual(1.0 / 2.1, CloudLightMath.OtherLayersTransmission(10.0, 0.11), 1e-12);
            Assert.AreEqual(1.0, CloudLightMath.OtherLayersTransmission(-3.0, 0.11), 1e-12);
        }
    }

    [TestClass]
    public class CloudLightSettingsTests
    {
        [TestMethod]
        public void TheAmbientFloorNeverDropsBelowThreePercent()
        {
            var s = new CloudLightSettings { AmbientFloor = 0f };
            Assert.IsTrue(s.EffectiveFloor >= 0.03f && s.EffectiveFloor <= 0.031f);
            s.AmbientFloor = 0.1f;
            Assert.AreEqual(0.1f, s.EffectiveFloor, 1e-6f);
        }

        [TestMethod]
        public void TheQualityLevelsRaiseTheTaps()
        {
            CloudLightSettings low = CloudLightSettings.ForQuality(0), mid = CloudLightSettings.ForQuality(1), high = CloudLightSettings.ForQuality(2);
            Assert.IsTrue(low.SunStepsOverride < mid.SunStepsOverride && mid.SunStepsOverride < high.SunStepsOverride);
            Assert.IsTrue(high.SunStepsOverride <= 64);
        }

        [TestMethod]
        public void TheDefaultLightHasTwoExtraLightsFourBoltsAndNoCache()
        {
            var s = new CloudLightSettings();
            Assert.AreEqual(CloudLightSettings.MaxLights, s.Lights.Length);
            Assert.AreEqual(CloudLightSettings.MaxBolts, s.Bolts.Length);
            Assert.IsNull(s.Cache);
            Assert.AreEqual(0, s.BoltCount);
        }
    }
}
