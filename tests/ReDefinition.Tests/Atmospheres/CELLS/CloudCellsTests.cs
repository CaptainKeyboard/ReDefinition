using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // The body of a cloud with a form and the cover share it is placed by (CloudCells, the C# twin of CloudCells.cginc). The placement itself is the cloud field's
    // (CloudFieldCloudTests); the first placement, a lattice of discs, went with master plan 47.U stage 1 and its tests with it.
    [TestClass]
    public class CloudCellsTests
    {
        private static CloudCells.CellRead Disc(double xBest)
        {
            var read = new CloudCells.CellRead { SlopeInv = 1.0, Axis = 1.0 };
            read.XBest = xBest;
            read.RBest = 1000.0;
            read.Core = 0.5;
            read.Hv = 0.0;   // on the body's base
            read.Top = 1.0;
            return read;
        }

        [TestMethod]
        public void AnOutlinesWidthIsTheHalfEllipsoidsAtItsEquivalentHeight()
        {
            // Master plan 47.U stage 3: the half ellipsoid is as wide as w at the height sqrt(1 - w^2); the whole footprint is its base, a closed outline its top.
            Assert.AreEqual(0.0, CloudField.OutlineHeight(1.0), 1e-12);
            Assert.AreEqual(1.0, CloudField.OutlineHeight(0.0), 1e-12);
            Assert.AreEqual(0.6, CloudField.OutlineHeight(0.8), 1e-12);
            // The half ellipsoid's own curve gives the height back: a type with that curve draws the body of a type without one.
            foreach (double h in new[] { 0.0, 0.3, 0.7, 1.0 })
                Assert.AreEqual(h, CloudField.OutlineHeight(Math.Sqrt(1.0 - h * h)), 1e-12);
        }

        // ITEM 3.1 (12-01, the I1 port; replaces the half ellipsoid's tests): the body's depth is the height law's, (1 - hv) x the top x H along the surface's
        // normal (Body), and CellBody's share rises over the band at that surface.
        [TestMethod]
        public void TheBodysDepthIsTheHeightLawsBelowItsTop()
        {
            // a top at 0.6 of a 1000 m type, a flat surface (SlopeInv 1)
            CloudCells.CellRead read = Disc(0.0);
            read.Top = 0.6;
            read.RBest = 1000.0 / CloudCells.EdgeX;
            Assert.AreEqual(1, CloudField.Body(ref read, 0.0, 1000.0, 0.0, 10.0, 0.0));
            Assert.AreEqual(600.0, read.Q, 1e-9, "at the base the depth is the whole top");
            Assert.AreEqual(1, CloudField.Body(ref read, 0.5, 1000.0, 0.0, 10.0, 0.0));
            Assert.AreEqual(300.0, read.Q, 1e-9, "half way up, half the top");
            // a sloped surface: the depth along its normal shrinks by 1 / sqrt(1 + slope^2)
            read.SlopeInv = 0.5;
            Assert.AreEqual(1, CloudField.Body(ref read, 0.5, 1000.0, 0.0, 10.0, 0.0));
            Assert.AreEqual(150.0, read.Q, 1e-9);
            // far above the top no body (the early out): 3 type heights up
            read.SlopeInv = 1.0;
            Assert.AreEqual(0, CloudField.Body(ref read, 3.0 / 0.6, 1000.0, 0.0, 10.0, 0.0));
        }

        [TestMethod]
        public void TheBodyIsOutsideInsideAndHalfOnTheSurface()
        {
            CloudCells.CellRead read = Disc(0.0);
            read.Axis = 500.0;
            // well inside (depth 50 m over a band of 10 m): fully inside; on the surface (depth 0) with the bulge rank at its mean: half; outside: nothing
            read.Q = 50.0;
            Assert.AreEqual(1.0, CloudCells.CellBody(read, 0.5, 0.0, 0.0, 1000.0, 0.5, 10.0, 0.0), 1e-12);
            read.Q = 0.0;
            Assert.AreEqual(0.5, CloudCells.CellBody(read, 0.5, 0.0, 0.0, 1000.0, 0.5, 10.0, 0.0), 1e-12);
            read.Q = -50.0;
            Assert.AreEqual(0.0, CloudCells.CellBody(read, 0.5, 0.0, 0.0, 1000.0, 0.5, 10.0, 0.0), 1e-12);
            // a bulge rank above the mean moves the surface out: a point on it is inside
            read.Q = 0.0;
            Assert.IsTrue(CloudCells.CellBody(read, 1.0, 0.0, 0.0, 1000.0, 0.5, 10.0, 0.0) > 0.5);
        }

        [TestMethod]
        public void TheCoverShareRisesFromNoneToAllWithTheMapValue()
        {
            // The mean of the layer's threshold over the uniform noise value: nothing far below the threshold, everything far above it, rising in between.
            const double coverage = 0.35, edge = 0.15, amount = 1.0;
            Assert.AreEqual(0.0, CloudCells.Share(0.0, coverage, edge, amount), 1e-12);
            Assert.AreEqual(1.0, CloudCells.Share(1.5, coverage, edge, amount), 1e-12);
            double last = 0.0;
            for (int i = 0; i <= 30; i++)
            {
                double f = CloudCells.Share(i * 0.05, coverage, edge, amount);
                Assert.IsTrue(f >= last - 1e-12 && f >= 0.0 && f <= 1.0 + 1e-12, "map value " + i * 0.05 + ": " + f.ToString("R"));
                last = f;
            }
            // Without noise the share is the threshold's own ramp.
            Assert.AreEqual(0.5, CloudCells.Share(1.0 - coverage, coverage, edge, 0.0), 1e-12);
        }
    }
}
