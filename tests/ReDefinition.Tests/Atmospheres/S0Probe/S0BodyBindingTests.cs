using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // GF5 (D-BODY-1 multi-planet): the field host's body binding (S0BodyBinding). Stand-in bodies are plain objects (compared by reference,
    // as the host compares CelestialBody): home, an airless moon, another body with an atmosphere.
    [TestClass]
    public class S0BodyBindingTests
    {
        private static readonly object Home = new object(), Moon = new object(), Other = new object();

        [TestMethod]
        public void TheFirstBindTakesTheActiveBodyWithAnAtmosphereElseTheHomeBody()
        {
            Assert.AreSame(Other, S0BodyBinding.FirstBody(true, Other, true, Home), "in flight over another body with an atmosphere");
            Assert.AreSame(Home, S0BodyBinding.FirstBody(true, Moon, false, Home), "in flight over an airless moon");
            Assert.AreSame(Home, S0BodyBinding.FirstBody(false, Other, true, Home), "the tracking station");
            Assert.AreSame(Home, S0BodyBinding.FirstBody(true, null, false, Home), "no active body yet");
        }

        // home -> SOI of an airless moon -> home: no rebind (nothing drawn on the moon, the binding kept); home -> another body with an
        // atmosphere: one rebind, waiting while a field build runs; the tracking station never rebinds
        [TestMethod]
        public void AnSoiChangeRebindsOnlyToABodyWithAnAtmosphere()
        {
            Assert.AreEqual(S0BodyBinding.Step.Keep, S0BodyBinding.Next(true, Home, Home, true, false));
            Assert.AreEqual(S0BodyBinding.Step.Keep, S0BodyBinding.Next(true, Home, Moon, false, false), "to the moon");
            Assert.AreEqual(S0BodyBinding.Step.Keep, S0BodyBinding.Next(true, Home, Home, true, false), "and back");
            Assert.AreEqual(S0BodyBinding.Step.Rebind, S0BodyBinding.Next(true, Home, Other, true, false));
            Assert.AreEqual(S0BodyBinding.Step.Wait, S0BodyBinding.Next(true, Home, Other, true, true), "a running build ends first");
            Assert.AreEqual(S0BodyBinding.Step.Rebind, S0BodyBinding.Next(true, Other, Home, true, false), "back home");
            Assert.AreEqual(S0BodyBinding.Step.Keep, S0BodyBinding.Next(false, Home, Other, true, false), "the tracking station");
            Assert.AreEqual(S0BodyBinding.Step.Keep, S0BodyBinding.Next(true, Home, null, false, false), "no active body");
        }
    }
}
