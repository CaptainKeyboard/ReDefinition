using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // Item 9.1 (konzepte/9.md step 1): the sky clock the clouds live and drift by.
    [TestClass]
    public class SkyClockTests
    {
        [TestMethod]
        public void WithoutWarpTheSkyClockIsTheUniversalTimePlusAConstant()
        {
            var c = new SkyClock();
            double s = 0.0, ut0 = 1486800.0;
            Assert.AreEqual(0.0, c.Step(ut0, 1.0, false), "the first call starts the clock");
            for (int k = 1; k <= 600; k++) s += c.Step(ut0 + k * 0.016, 1.0, false);
            Assert.AreEqual(600 * 0.016, s, 1e-6, "S - UT stays constant at 1x");
        }

        [TestMethod]
        public void TheSkyClockStopsInPauseAndAtACut()
        {
            var c = new SkyClock();
            c.Step(1000.0, 1.0, false);
            Assert.AreEqual(0.0, c.Step(1000.0, 1.0, false), "pause: the universal time does not move");
            Assert.AreEqual(0.0, c.Step(50000.0, 1.0, true), "a cut (a load, a vessel switch, the probe's pinned time) advances nothing");
            Assert.AreEqual(0.5, c.Step(50000.5, 1.0, false), 1e-9, "after the cut it counts from the new time");
            Assert.AreEqual(0.0, c.Step(49000.0, 1.0, false), "a step back in time advances nothing");
        }

        [TestMethod]
        public void UnderWarpTheCloudsLiveAtMostSixtyTimesTheRealRate()
        {
            var c = new SkyClock();
            c.Step(0.0, 1.0, false);
            Assert.AreEqual(1.0, c.Step(1.0, 1.0, false), 1e-9, "1x: one second a second");
            Assert.AreEqual(10.0, c.Step(11.0, 10.0, false), 1e-9, "10x: below the cap, the whole advance");
            // 1000x: a real 1/60 s frame is 16.7 s of universal time; the clouds take 60/1000 of it, one real second's worth at 60x
            Assert.AreEqual(1000.0 / 60.0 * 0.06, c.Step(11.0 + 1000.0 / 60.0, 1000.0, false), 1e-9);
        }
    }
}
