using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // WOLKEN-KONZEPT F3 (2026-11-28): the field's clouds travel with the wind of their layer's height. The field is read at the place minus the layer's
    // drift (CloudField.Cloud on the CPU, FieldCloud in the shaders with the per-slot offset CloudFieldGpu.FieldOffset).
    [TestClass]
    public class CloudFieldMotionTests
    {
        private const int Size = 256;
        private const double Rm = 604000.0, Coverage = 0.35, Edge = 0.15, Amount = 1.0, TypeHeightM = 1200.0;
        // the body's numbers for the reach test (CloudFieldCloudTests' values)
        private const double Bulge = 0.5, Band = 10.0, Fine = 1.0;
        private static readonly CloudField.Living FieldData = CloudField.Living.Build(Size);

        private static int Read(float[] cls, double windCos, double windSin, double u, double v, double driftE, double driftN, out CloudCells.CellRead read)
        {
            return CloudField.Cloud(FieldData, cls, windCos, windSin, 0.6, Coverage, Edge, Amount, u, v, Rm, TypeHeightM, out read, driftE, driftN);
        }

        [TestMethod]
        public void ACloudThatDriftedEastIsReadFurtherEastAsTheSameCloud()
        {
            float[] cls = CloudField.Classes[CloudField.ClassOf("mediocris")];
            double v = 0.4, lat = (0.5 - v) * Math.PI;
            double metresPerU = 2.0 * Math.PI * Rm * Math.Cos(lat);
            foreach (double drift in new[] { 350.0, 2500.0, 1.0e7 })
            {
                for (int k = 0; k < 40; k++)
                {
                    double u = 0.1 + 0.0007 * k;
                    CloudCells.CellRead before, after;
                    int a = Read(cls, 1.0, 0.0, u, v, 0.0, 0.0, out before);
                    // the same cloud, carried east by the drift: read at the place plus the drift with the drift applied
                    int b = Read(cls, 1.0, 0.0, u + drift / metresPerU, v, drift, 0.0, out after);
                    Assert.AreEqual(a, b, "drift " + drift + ", place " + k);
                    if (a != 0) Assert.AreEqual(before.XBest, after.XBest, 1e-6, "drift " + drift + ", place " + k);
                }
            }
        }

        [TestMethod]
        public void TheShadersSlotOffsetIsTheDriftsPlaceInTheFieldWrappedToATile()
        {
            // FieldCloud subtracts FieldOffset from the place's texture coordinate; the CPU twin subtracts the drift in m before the same mapping. Both agree
            // when the offset is the drift's own coordinate modulo one tile: the field repeats every tile.
            foreach (string name in new[] { "mediocris", "stratocumulus", "altocumulus" })
            {
                float[] cls = CloudField.Classes[CloudField.ClassOf(name)];
                foreach (double deg in new[] { 0.0, 30.0 })
                {
                    double a = deg * Math.PI / 180.0, c = Math.Cos(a), s = Math.Sin(a);
                    double dE = 123456.7, dN = -9876.5;
                    double ox, oy;
                    CloudFieldDrift.FieldOffset(dE, dN, cls, c, s, out ox, out oy);
                    double along = (dE * c + dN * s) / cls[3], across = -dE * s + dN * c;
                    double px = (along * c - across * s) * cls[2] / CloudField.TileM, py = (along * s + across * c) * cls[2] / CloudField.TileM;
                    Assert.AreEqual(px - Math.Floor(px), ox, 1e-9, name + " " + deg);
                    Assert.AreEqual(py - Math.Floor(py), oy, 1e-9, name + " " + deg);
                    Assert.IsTrue(ox >= 0.0 && ox < 1.0 && oy >= 0.0 && oy < 1.0);
                }
            }
        }

        // ITEM 3.1 (12-01, the I1 port; replaces WOLKEN-KONZEPT F2's domes and saddles, which the height law removed): a closed layer is NOT ONE PLATEAU:
        // its tops spread over the height (konzepte/3.md M1: no 0.02 band holds more than 8 % of the clouded area, p90 - p10 >= 0.3), every place is cloud at its
        // base (the depth there is its whole top), and the map's surplus does not flatten it.
        [TestMethod]
        public void AClosedLayerIsNoPlateauAndEveryPlaceHasABody()
        {
            float[] cls = CloudField.Classes[CloudField.ClassOf("mediocris")];
            var tops = new System.Collections.Generic.List<double>();
            var rng = new Random(21);
            for (int k = 0; k < 4000; k++)
            {
                double u = rng.NextDouble(), v = 0.5 + (rng.NextDouble() - 0.5) * 0.1;
                CloudCells.CellRead r;
                // the map value at which the share just reaches 1 (M1 holds for shares to 1; a large surplus drives the tops to the type's cap by design: at cov 2.0,
                // 0.18 of the places in one band, PRUEFPROTOKOLL 490; the surplus gain is TUNING)
                double full = 1.0 - Coverage + 0.5 * (Edge + Amount);
                Assert.AreEqual(1, CloudField.Cloud(FieldData, cls, 1.0, 0.0, full, Coverage, Edge, Amount, u, v, Rm, TypeHeightM, out r), "a closed layer: cloud everywhere");
                Assert.AreEqual(1, CloudField.Body(ref r, 0.0, TypeHeightM, Bulge, Band, Fine), "a body at the base");
                Assert.IsTrue(r.Q > 0.0, "the base is inside: depth " + r.Q);
                tops.Add(r.Top);
            }
            tops.Sort();
            var bands = new int[51];
            foreach (double t in tops) bands[Math.Min(50, (int)(t / 0.02))]++;
            double most = bands.Max() / (double)tops.Count, spread = tops[(int)(0.9 * (tops.Count - 1))] - tops[(int)(0.1 * (tops.Count - 1))];
            Assert.IsTrue(most <= 0.08, "a plateau: " + most + " of the places in one 0.02 band");
            Assert.IsTrue(spread >= 0.3, "p90 - p10 of the tops " + spread);
        }

        [TestMethod]
        public void TheDriftAdvancesByTheWindAndStartsAgainOnReset()
        {
            CloudFieldDrift.Reset();
            CloudFieldDrift.Advance(1, 8.0, -3.0, 2.5);
            CloudFieldDrift.Advance(1, 8.0, -3.0, 0.5);
            double e, n;
            CloudFieldDrift.Of(1, out e, out n);
            Assert.AreEqual(24.0, e, 1e-9);
            Assert.AreEqual(-9.0, n, 1e-9);
            CloudFieldDrift.Of(0, out e, out n);
            Assert.AreEqual(0.0, e);
            CloudFieldDrift.Reset();
            CloudFieldDrift.Of(1, out e, out n);
            Assert.AreEqual(0.0, e);
            Assert.AreEqual(0.0, n);
        }
    }
}
