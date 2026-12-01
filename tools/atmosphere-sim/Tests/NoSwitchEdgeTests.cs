using System;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AtmoSim.Tests
{
    // 12-01, PRUEFPROTOKOLL 468 (the owner's red box on ref-cmp-1: "warum gibt es hier eine ganz klar sichtbare Kante?"): the cloud's levels have no switch in
    // space. A term taken from the sample's hemisphere alone (the subtropical highs until then) or gated by a latitude put a straight edge along a parallel
    // on the maps. Here: two samples 1e-4 rad apart (about 60 m on Kerbin) never differ in a level's fraction or the cover by more than a smooth field can
    // change over that distance; the pairs straddle the equator, cross every latitude and cross in longitude too, at several times of the year.
    [TestClass]
    public class NoSwitchEdgeTests
    {
        [TestMethod]
        public void NoLevelJumpsBetweenTwoPlacesSixtyMetresApart()
        {
            var g = new WeatherGenerator(BodyParams.KerbinLike(), 3);
            var rng = new Rng(17);
            const double eps = 1e-4;
            double worst = 0.0; string where = "";
            int pairs = 0;
            for (int t = 0; t < 4; t++)
            {
                double ut = 2.0e6 + t * 0.25 * g.Body.YearS;
                for (int i = 0; i < 6000; i++)
                {
                    // a third of the pairs straddle the equator, the rest anywhere; half cross in latitude, half in longitude
                    double lat = i % 3 == 0 ? (rng.Uniform() - 0.5) * 2.0 * eps : Math.Asin(2.0 * rng.Uniform() - 1.0) * 0.98;
                    double lon = (2.0 * rng.Uniform() - 1.0) * Math.PI;
                    bool alongLat = i % 2 == 0;
                    double lat2 = alongLat ? lat + eps : lat, lon2 = alongLat ? lon : lon + eps / Math.Max(Math.Cos(lat), 0.1);
                    if (i % 3 == 0) { lat = -0.5 * eps; lat2 = 0.5 * eps; lon2 = lon; }
                    Weather a, b;
                    g.Sample(lat, lon, 0.0, ut, out a, true);
                    g.Sample(lat2, lon2, 0.0, ut, out b, true);
                    pairs++;
                    double d = Math.Max(Math.Max(Math.Abs(a.LevelLow - b.LevelLow), Math.Abs(a.LevelMid - b.LevelMid)),
                                        Math.Max(Math.Abs(a.LevelHigh - b.LevelHigh), Math.Abs(a.CoverOpaque - b.CoverOpaque)));
                    if (d > worst) { worst = d; where = "lat " + (lat * 180 / Math.PI).ToString("0.000") + ", lon " + (lon * 180 / Math.PI).ToString("0.0") + ", ut " + ut.ToString("0"); }
                }
            }
            Console.WriteLine(pairs + " pairs 60 m apart: the largest change of a level or the cover " + worst.ToString("0.0000") + " at " + where);
            // a texel's mean ramp is at least a texel (7.4 km) wide; over 60 m a smooth field changes by under a hundredth of its range there; the cells' towers
            // (radius of a few km) and the texture move it a little more. Measured 12-01: 0.023 with the fixes of PRUEFPROTOKOLL 468; with the highs taken from
            // the sample's hemisphere alone (the owner's red box) 0.26 at the equator, so the test sees that switch.
            Assert.IsTrue(worst < 0.03, "a level jumps by " + worst + " over 60 m at " + where);
        }
    }
}
