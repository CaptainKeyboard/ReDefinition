using System;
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

        // WOLKEN-KONZEPT F2: a heap keeps the domes of its clouds. Below the threshold a cloud is the dome it was; far past it the merged region is not one
        // plateau: its points stand at different heights in the body (domes and saddles), and every point of it is cloud at the saddle's height.
        [TestMethod]
        public void AHeapKeepsTheDomesOfItsCloudsAndASingleCloudIsUnchanged()
        {
            float[] cls = CloudField.Classes[CloudField.ClassOf("mediocris")];
            double v = 0.4;
            int plateau = 0, inside = 0, below = 0;
            for (int k = 0; k < 400; k++)
            {
                double u = 0.1 + 0.00005 * k;
                CloudCells.CellRead r;
                // cov 2.0: a share far past the threshold (a closed heap)
                if (CloudField.Cloud(FieldData, cls, 1.0, 0.0, 2.0, Coverage, Edge, Amount, u, v, Rm, TypeHeightM, out r) == 0) continue;
                inside++;
                double xv = r.XBest / CloudCells.EdgeX;
                if (xv < 1e-6) plateau++;
                // the saddle: the point is inside the body at least up to the saddle height
                Assert.IsTrue(xv <= Math.Sqrt(1.0 - CloudField.HeapSaddle * CloudField.HeapSaddle) + 1e-9, "point " + k + " xv " + xv);
                if (xv > 0.5) below++;
            }
            Assert.IsTrue(inside > 300, "a closed heap: " + inside);
            Assert.IsTrue(below > inside / 10, "saddles between the domes: " + below + " of " + inside);
            Assert.IsTrue(plateau < inside * 0.9, "not one plateau: " + plateau + " of " + inside + " at the full height");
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
