using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.T03
{
    // The pure parts of the cloud light (package T03): the droplets' phase function and its normalisation, the silver lining ratio, the tap layout of the
    // light march, the sun's colour through the air and the settings. The law of the sun's, the sky's and the ground's light
    // has its own tests (CloudLightLawTests). The shader mirrors these functions.
    [TestClass]
    public class CloudLightMathTests
    {
        private static readonly CloudLightMath.LightMedium D = CloudLightMath.Droplets;

        private static double At(double deg)
        {
            return CloudLightMath.Phase(Math.Cos(deg * Math.PI / 180.0), D);
        }

        [TestMethod]
        public void TheDropletsPhaseIntegratesToOneOverTheSphere()
        {
            // the Draine lobe and the diffraction peak are normalised each (the peak of g 0.993 needs a fine grid)
            Assert.AreEqual(1.0, CloudLightMath.PhaseIntegral(mu => CloudLightMath.Phase(mu, D), 2000001), 0.005);
            Assert.AreEqual(1.0, CloudLightMath.PhaseIntegral(mu => CloudLightMath.Draine(mu, D.DraineG, D.DraineAlpha), 20001), 1e-4);
        }

        [TestMethod]
        public void TheDropletsFitIsJendersieAndDEonsAtFifteenMicrometres()
        {
            // supplemental eq. 7 to 10 at d = 15 um (computed by hand from the source, WOLKEN-KONZEPT D14)
            Assert.AreEqual(0.9926, D.HgG, 1e-4);
            Assert.AreEqual(0.5795, D.DraineG, 1e-4);
            Assert.AreEqual(25.051, D.DraineAlpha, 1e-3);
            Assert.AreEqual(0.4928, D.DraineW, 1e-4);
            // the mean cosine of real cloud droplets (0.874; the dual lobe before had 0.758) and the backscatter 0.0116 / sr (before 0.0201)
            Assert.AreEqual(0.8737, D.G, 5e-4);
            Assert.AreEqual(0.0116, At(180.0), 2e-4);
        }

        [TestMethod]
        public void TheDropletsScatterStronglyForwardAndLittleToTheSide()
        {
            // the silver lining (10 degrees against 75) and Mie's side minimum near 90 degrees, below the backscatter
            Assert.IsTrue(At(10.0) / At(75.0) > 20.0, "near " + At(10.0) + " far " + At(75.0));
            Assert.IsTrue(At(90.0) < 0.2 * At(180.0), "side " + At(90.0) + " back " + At(180.0));
        }

        [TestMethod]
        public void TheDiffusePartsDecayIsTheDraineLobesAndMeetsTheTrueMediumsTwoStream()
        {
            // gamma K = 3 (1 - g_D) / 4 per unit of the march's depth; in the true depth ((1 - F) of it) within 4 % of 3 (1 - g) / 4 of the whole phase
            Assert.AreEqual(0.75 * (1.0 - D.DraineMeanCos), D.DiffuseDecay, 1e-9);
            Assert.AreEqual(0.75 * (1.0 - D.G), D.DiffuseDecay * (1.0 - D.F), 0.04 * 0.75 * (1.0 - D.G));
            Assert.AreEqual(D.DiffuseDecay, CloudShadowMath.DiffuseDecay, 0.0);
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
        public void TheStructsWhiteBalanceStaysForTheFixtures()
        {
            var d = new CloudLightSettings();
            Assert.IsTrue(d.SunAirWhiteBalance, "the struct's own default; the game's comes from the setting, which is off");
        }

        [TestMethod]
        public void TheIceIsAFeaturelessLobeOfTheMeasuredAsymmetryAndItsSheetIsTheLaw()
        {
            // Cole et al. 2014 (mean 0.77, median 0.75 at 0.865 um), van Diedenhoven et al. 2014 (medians 0.76 to 0.78): 0.76
            CloudLightMath.LightMedium ice = CloudLightMath.Ice;
            Assert.AreEqual(0.76, ice.G, 1e-12);
            Assert.AreEqual(0.0, ice.F, 0.0, "nothing counted as unscattered: the march's depth is the true one");
            Assert.AreEqual(0.75 * (1.0 - 0.76), ice.DiffuseDecay, 1e-12);
            // more side scattering than the droplets (Mie's side minimum), less straight ahead
            double side = Math.Cos(100.0 * Math.PI / 180.0);
            Assert.IsTrue(CloudLightMath.Hg(side, ice.HgG) > 3.0 * CloudLightMath.Phase(side, CloudLightMath.Droplets));
            // a sheet: no light below nothing, the sheet brighter from above the thicker it is (the backscatter of more ice), and toward the sun the beam
            double thin = CloudLightMath.SheetLight(0.0, 0.3, 0.7, -0.6, 1.0, 0.0, ice), thick = CloudLightMath.SheetLight(0.0, 3.0, 0.7, -0.6, 1.0, 0.0, ice);
            Assert.IsTrue(thick > thin && thin > 0.0, "thin " + thin + " thick " + thick);
            Assert.IsTrue(CloudLightMath.SheetLight(0.1, 0.3, 0.7, 0.95, -1.0, 0.0, ice) > 3.0 * thin, "the sheet toward the sun is far brighter");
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
