using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.Air
{
    // The air of a body (BodyAir) from its own data and from Scatterer's atmosphere node (ScattererAirReader). The nodes are those of StockScattererConfigs.
    [TestClass]
    public class BodyAirTests
    {
        private const string Nodes = @"
Scatterer_atmosphere
{
    Atmo
    {
        name = Kerbin
        HR = 3.83999991
        HM = 1
        m_betaR = 0.0153407799,0.0357074998,0.0875488967
        BETA_MSca = 0.0121406196,0.0121406196,0.0121406196
        m_mieG = 0.850000024
        averageGroundReflectance = 0.100000001
        configPoints
        {
            Item
            {
                altitude = 0
                skyExposure = 0.200000003
            }
        }
    }
    Atmo
    {
        name = Duna
        HR = 5
        HM = 3
        m_betaR = 0.0448499992,0.0225000009,0.00779999979
        BETA_MSca = 0.00449999981,0.00899999961,0.00899999961
        m_mieG = 0.699999988
    }
}";

        private static ConfigNode[] Roots(string text)
        {
            return new[] { ConfigNode.Parse(text).GetNode("Scatterer_atmosphere") };
        }

        private static BodyAir.Air Read(string text, string body)
        {
            string why;
            BodyAir.Air a = ScattererAirReader.Read(Roots(text), body, out why);
            Assert.IsTrue(a.Valid, why);
            return a;
        }

        [TestMethod]
        public void TheNodeIsReadIntoPerMetreCoefficientsAndTheMieExtinctionIsTheScatteringOver0Point9()
        {
            BodyAir.Air a = Read(Nodes, "Kerbin");
            Assert.IsTrue(a.FromScatterer);
            Assert.AreEqual(1.53407799e-5f, a.RayleighPerM.x, 1e-9f);
            Assert.AreEqual(3.57074998e-5f, a.RayleighPerM.y, 1e-9f);
            Assert.AreEqual(8.75488967e-5f, a.RayleighPerM.z, 1e-9f);
            Assert.AreEqual(0.0121406196e-3f / 0.9f, a.MiePerM, 1e-10f, "SkyNode: betaMEx = BETA_MSca / 1000 / 0.9");
            Assert.AreEqual(3839.99991f, a.RayleighHeightM, 0.01f);
            Assert.AreEqual(1000f, a.MieHeightM, 1e-3f);
            Assert.AreEqual(4.485e-5f, Read(Nodes, "Duna").RayleighPerM.x, 1e-8f, "the node that names the body");
        }

        [TestMethod]
        public void ANodeThatIsMissingOrBrokenGivesNoAirAndAReason()
        {
            string why;
            Assert.IsFalse(ScattererAirReader.Read(Roots(Nodes), "Eve", out why).Valid);
            StringAssert.Contains(why, "Eve");
            Assert.IsFalse(ScattererAirReader.Read((ConfigNode[])null, "Kerbin", out why).Valid);
            Assert.IsFalse(ScattererAirReader.Read(new ConfigNode[0], "Kerbin", out why).Valid);
            Assert.IsFalse(ScattererAirReader.Read(Roots(Nodes.Replace("m_betaR = 0.0153407799,0.0357074998,0.0875488967", "m_betaR = 0.01,0.02")), "Kerbin", out why).Valid);
            StringAssert.Contains(why, "m_betaR");
            Assert.IsFalse(ScattererAirReader.Read(Roots(Nodes.Replace("HM = 1", "HM = 0")), "Kerbin", out why).Valid);
            Assert.IsFalse(ScattererAirReader.Read(Roots(Nodes.Replace("HR = 3.83999991", "")), "Kerbin", out why).Valid);
            StringAssert.Contains(why, "HR");
            Assert.IsFalse(ScattererAirReader.Read(Roots(Nodes.Replace("0.0875488967", "nan")), "Kerbin", out why).Valid);
        }

        [TestMethod]
        public void TheNodeGivesTheMiePhaseTheGroundAndTheSkyExposure()
        {
            BodyAir.Air kerbin = Read(Nodes, "Kerbin");
            Assert.IsTrue(kerbin.HasSky);
            Assert.AreEqual(0.85f, kerbin.MieG, 1e-6f);
            Assert.AreEqual(0.1f, kerbin.GroundAlbedo, 1e-6f);
            Assert.AreEqual(0.2f, kerbin.SkyExposureAt(0.0), 1e-6f);
            Assert.AreEqual(0.2f, kerbin.SkyExposureAt(50000.0), 1e-6f, "one config point: the same everywhere");
            string text = Nodes.Replace("skyExposure = 0.200000003", "skyExposure = 0.2 } Item { altitude = 10000 skyExposure = 0.4");
            text = text.Replace(" } ", "\n}\n").Replace(" { ", "\n{\n").Replace("10000 sky", "10000\nsky");
            BodyAir.Air two = Read(text, "Kerbin");
            Assert.AreEqual(0.2f, two.SkyExposureAt(0.0), 1e-6f);
            Assert.AreEqual(0.3f, two.SkyExposureAt(5000.0), 1e-5f, "linear between the points");
            Assert.AreEqual(0.4f, two.SkyExposureAt(20000.0), 1e-6f, "the last point holds above it");
            BodyAir.Air bare = Read(Nodes.Replace("m_mieG = 0.850000024", "").Replace("averageGroundReflectance = 0.100000001", ""), "Kerbin");
            Assert.AreEqual(BodyAir.DefaultMieG, bare.MieG, 1e-6f);
            Assert.AreEqual(BodyAir.DefaultGroundAlbedo, bare.GroundAlbedo, 1e-6f);
        }

        [TestMethod]
        public void TheAirOfEarthGivesTheEarthCoefficientsAndAScaleHeightFromTheTwoPressures()
        {
            // 101325 Pa at 288.15 K, air; 26436 Pa at 10 km (the standard atmosphere): the scale height is 10 km / ln(3.833) = 7.44 km.
            BodyAir.Air a = BodyAir.From(101325.0, 288.15, 0.0289644, 26436.0, 10000.0);
            Assert.IsTrue(a.Valid);
            Assert.AreEqual(5.802e-6f, a.RayleighPerM.x, 0.02f * 5.802e-6f);
            Assert.AreEqual(33.1e-6f, a.RayleighPerM.z, 0.02f * 33.1e-6f);
            Assert.AreEqual(4.44e-6f, a.MiePerM, 0.02f * 4.44e-6f);
            Assert.AreEqual(7440f, a.RayleighHeightM, 80f);
            Assert.AreEqual(a.RayleighHeightM * BodyAir.MieToRayleighHeight, a.MieHeightM, 1f);
            Assert.IsFalse(BodyAir.From(0.0, 288.0, 0.029, 0.0, 0.0).Valid, "data that cannot describe an air");
        }

        [TestMethod]
        public void ADenserOrThinnerAirScalesTheCoefficientsWithItsDensity()
        {
            BodyAir.Air earth = BodyAir.From(101325.0, 288.15, 0.0289644, 0.0, 0.0);
            BodyAir.Air thin = BodyAir.From(50662.5, 288.15, 0.0289644, 0.0, 0.0);
            Assert.AreEqual(0.5f, thin.RayleighPerM.z / earth.RayleighPerM.z, 0.001f);
            Assert.AreEqual(0.5f, thin.MiePerM / earth.MiePerM, 0.001f);
            // Without a second pressure the scale height is that of the isothermal column, R T / (M g).
            Assert.AreEqual(8.314462618 * 288.15 / (0.0289644 * 9.81), earth.RayleighHeightM, 1.0);
        }
    }
}
