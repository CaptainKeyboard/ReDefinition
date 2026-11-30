using System;
using System.Collections.Generic;
using AtmoSim.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Core;

namespace ReDefinition.Tests.Atmospheres.C25
{
    // N1 (WOLKEN-KONZEPT, the flow field in the maps): the maps of kinds 23 to 42 are the generator's wind of the three bands at the texel's centre and the kinematic fields made from it.
    [TestClass]
    public class FlowMapsTests
    {
        private const int Body = FieldFixture.BodyIndex;

        private static Dictionary<WeatherMapKind, float[]> Maps(double ut)
        {
            GeneratorField field = FieldFixture.Field();
            var maps = new Dictionary<WeatherMapKind, float[]>();
            var map = new WeatherMap();
            for (WeatherMapKind k = WeatherMapKind.FlowLowEast; k <= WeatherMapKind.ShearNorth; k++)
            {
                Assert.IsTrue(field.GetMap(Body, k, ut, map), k.ToString());
                Assert.AreEqual(GeneratorMaps.Width, map.Width, k.ToString());
                Assert.AreEqual(GeneratorMaps.Height, map.Height, k.ToString());
                maps[k] = (float[])map.Values.Clone();
            }
            return maps;
        }

        [TestMethod]
        public void TheFlowMapsAreTheBandsWindAndItsKinematics()
        {
            const double ut = 1486800.0;
            Dictionary<WeatherMapKind, float[]> maps = Maps(ut);
            WeatherGenerator g = FieldFixture.Field().StateOf(Body).Generator;
            const int W = GeneratorMaps.Width, H = GeneratorMaps.Height;
            double lowM, midM, highM;
            FlowField.BandHeights(g.Body, out lowM, out midM, out highM);
            for (int j = 3; j < H; j += 17)
            {
                double lat = FlowField.RowLatRad(j, H);
                for (int i = 5; i < W; i += 23)
                {
                    double lon = (-180.0 + (i + 0.5) * 360.0 / W) * (Math.PI / 180.0);
                    int k = j * W + i;
                    foreach (var band in new[] { Tuple.Create(lowM, WeatherMapKind.FlowLowEast), Tuple.Create(midM, WeatherMapKind.FlowMidEast), Tuple.Create(highM, WeatherMapKind.FlowHighEast) })
                    {
                        Weather w;
                        g.Sample(lat, lon, band.Item1, ut, out w);
                        Assert.AreEqual((float)w.WindEast, maps[band.Item2][k], 1e-4f, band.Item2 + " at " + k);
                        Assert.AreEqual((float)w.WindNorth, maps[band.Item2 + 1][k], 1e-4f, (band.Item2 + 1) + " at " + k);
                    }
                    Assert.AreEqual(maps[WeatherMapKind.FlowHighEast][k] - maps[WeatherMapKind.FlowLowEast][k], maps[WeatherMapKind.ShearEast][k], 1e-3f, "shear east at " + k);
                    Assert.AreEqual(maps[WeatherMapKind.FlowHighNorth][k] - maps[WeatherMapKind.FlowLowNorth][k], maps[WeatherMapKind.ShearNorth][k], 1e-3f, "shear north at " + k);
                }
            }
            // the kinematic maps are FlowField.Derive of the band's wind
            var vort = new float[W * H];
            var div = new float[W * H];
            var def = new float[W * H];
            var axis = new float[W * H];
            FlowField.Derive(maps[WeatherMapKind.FlowMidEast], maps[WeatherMapKind.FlowMidNorth], W, H, g.Body.RadiusM, vort, div, def, axis);
            CollectionAssert.AreEqual(vort, maps[WeatherMapKind.VorticityMid]);
            CollectionAssert.AreEqual(div, maps[WeatherMapKind.DivergenceMid]);
            CollectionAssert.AreEqual(def, maps[WeatherMapKind.DeformationMid]);
            CollectionAssert.AreEqual(axis, maps[WeatherMapKind.DeformationAxisMid]);
            for (int k = 0; k < W * H; k++)
            {
                for (WeatherMapKind kind = WeatherMapKind.FlowLowEast; kind <= WeatherMapKind.ShearNorth; kind++)
                    Assert.IsFalse(float.IsNaN(maps[kind][k]) || float.IsInfinity(maps[kind][k]), kind + " at " + k);
                Assert.IsTrue(maps[WeatherMapKind.DeformationLow][k] >= 0f && maps[WeatherMapKind.DeformationHigh][k] >= 0f, "deformation at " + k);
                Assert.IsTrue(Math.Abs(maps[WeatherMapKind.DeformationAxisLow][k]) <= Math.PI / 2 + 1e-5, "axis at " + k);
            }
        }

        // The jet: the high band's wind is stronger than the low band's over the storm tracks (the shear the anvils and the cirrus streaks are drawn by).
        [TestMethod]
        public void TheHighBandCarriesTheJet()
        {
            Dictionary<WeatherMapKind, float[]> maps = Maps(1767600.0);
            const int W = GeneratorMaps.Width, H = GeneratorMaps.Height;
            double low = 0.0, high = 0.0;
            int n = 0;
            for (int j = 0; j < H; j++)
            {
                double latDeg = FlowField.RowLatRad(j, H) * 180.0 / Math.PI;
                if (Math.Abs(latDeg) < 35.0 || Math.Abs(latDeg) > 55.0) continue;
                for (int i = 0; i < W; i++)
                {
                    int k = j * W + i;
                    low += Math.Sqrt(maps[WeatherMapKind.FlowLowEast][k] * maps[WeatherMapKind.FlowLowEast][k] + maps[WeatherMapKind.FlowLowNorth][k] * maps[WeatherMapKind.FlowLowNorth][k]);
                    high += maps[WeatherMapKind.FlowHighEast][k];
                    n++;
                }
            }
            Console.WriteLine("storm tracks: low band speed " + (low / n).ToString("0.0") + " m/s, high band east " + (high / n).ToString("0.0") + " m/s");
            Assert.IsTrue(high / n > 1.5 * low / n && high / n > 10.0, "no jet in the high band");
        }
    }
}
