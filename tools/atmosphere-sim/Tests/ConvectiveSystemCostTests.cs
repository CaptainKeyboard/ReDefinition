using System.Diagnostics;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // Item 9 step 3: what the systems' list costs a map round (a 512 x 256 sky round at one time, the systems on against off).
    [TestClass]
    public class ConvectiveSystemCostTests
    {
        public TestContext TestContext { get; set; }

        private static double RoundMs(BodyParams body, double ut)
        {
            var g = new WeatherGenerator(body, 3);
            Weather w;
            // warm up (the frame, the births)
            g.Sample(0.0, 0.0, 0.0, ut, out w, true);
            var sw = Stopwatch.StartNew();
            for (int j = 0; j < 256; j++)
            {
                double lat = (90.0 - (j + 0.5) * 180.0 / 256) * (System.Math.PI / 180.0);
                for (int i = 0; i < 512; i++)
                    g.Sample(lat, (-180.0 + (i + 0.5) * 360.0 / 512) * (System.Math.PI / 180.0), 0.0, ut, out w, true);
            }
            return sw.Elapsed.TotalMilliseconds;
        }

        // The surface layer's series: every site samples its 6-hour steps, each at another time (12-01: a first list rebuilt per time, and after the gate's
        // 28-day jump the game's map worker took tens of seconds). Samples at many times must cost what samples at one time cost, give or take.
        private static double SeriesMs(BodyParams body)
        {
            var g = new WeatherGenerator(body, 3);
            Weather w;
            g.Sample(0.0, 0.0, 0.0, 1983600.0, out w);
            var sw = Stopwatch.StartNew();
            for (int site = 0; site < 200; site++)
            {
                double lat = -0.6 + 1.2 * (site % 20) / 19.0, lon = -3.0 + 6.0 * (site / 20) / 9.0;
                for (int step = 0; step < 120; step++) g.Sample(lat, lon, 0.0, 1983600.0 + step * 21600.0, out w);
            }
            return sw.Elapsed.TotalMilliseconds;
        }

        [TestMethod]
        public void SamplesAtManyTimesCostWhatSamplesAtOneTimeCost()
        {
            BodyParams on = BodyParams.KerbinLike();
            BodyParams off = BodyParams.KerbinLike();
            off.ConvSystemShare = 0.0;
            SeriesMs(on); SeriesMs(off);
            double tOn = SeriesMs(on), tOff = SeriesMs(off);
            TestContext.WriteLine("24 000 samples at 120 times: systems on " + tOn.ToString("F0") + " ms, off " + tOff.ToString("F0") + " ms");
            Assert.IsTrue(tOn < 1.5 * tOff + 20.0, "the systems cost " + tOn.ToString("F0") + " ms against " + tOff.ToString("F0") + " ms without them");
        }

        [TestMethod]
        public void TheSystemsCostOfARoundIsMeasured()
        {
            double ut = 2048041.0;
            BodyParams on = BodyParams.KerbinLike();
            BodyParams off = BodyParams.KerbinLike();
            off.ConvSystemShare = 0.0;
            RoundMs(on, ut); RoundMs(off, ut);
            double tOn = RoundMs(on, ut), tOff = RoundMs(off, ut);
            TestContext.WriteLine("one sky round (one thread): systems on " + tOn.ToString("F0") + " ms, off " + tOff.ToString("F0") + " ms");
            Assert.IsTrue(tOn > 0.0);
        }
    }
}
