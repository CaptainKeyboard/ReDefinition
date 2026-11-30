using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.CELLS
{
    // WOLKEN-KONZEPT N3: the forms' axis and stretch from the local flow (CloudFlow) and the field read about anchors (CloudFlow.AnchoredChannels, the shader's FieldReadAnchored).
    [TestClass]
    public class CloudFlowTests
    {
        private static readonly CloudField.Living FieldData = CloudField.Living.Build(256);
        private const double Scale = 1.0;

        private static double G(double x, double y, double axCos, double axSin, double stretch)
        {
            double g, grad, cc;
            CloudFlow.AnchoredChannels(FieldData, x, y, Scale, axCos, axSin, stretch, out g, out grad, out cc);
            return g;
        }

        [TestMethod]
        public void TheBandsAxisFollowsTheWindAndTheDeformation()
        {
            double x, y, c, s, st;
            // a fresh east wind: an east-west axis, full strength
            CloudFlow.Band(15.0, 0.0, 0.0, 0.0, out x, out y);
            CloudFlow.Axis(x, y, 3.0, out c, out s, out st);
            Assert.AreEqual(1.0, Math.Abs(c), 1e-9, "east-west");
            Assert.AreEqual(3.0, st, 1e-9);
            // a north wind: a north-south axis (a wind from north and from south give the same axis)
            CloudFlow.Band(0.0, -15.0, 0.0, 0.0, out x, out y);
            CloudFlow.Axis(x, y, 3.0, out c, out s, out st);
            Assert.AreEqual(1.0, Math.Abs(s), 1e-9, "north-south");
            // calm air: round
            CloudFlow.Band(1.0, 1.0, 0.0, 0.0, out x, out y);
            CloudFlow.Axis(x, y, 3.0, out c, out s, out st);
            Assert.AreEqual(1.0, st, 1e-9, "calm");
            // a strong deformation in calm air: the dilatation axis (45 degrees)
            CloudFlow.Band(0.0, 0.0, 1e-3, Math.PI / 4, out x, out y);
            CloudFlow.Axis(x, y, 3.0, out c, out s, out st);
            Assert.AreEqual(Math.PI / 4, Math.Atan2(s, c), 1e-9, "the dilatation axis");
            Assert.AreEqual(3.0, st, 1e-9);
        }

        [TestMethod]
        public void TheFlowTextureIsTheBandsOfTheMapsAndSamplesBilinearly()
        {
            int n = CloudFlow.Width * CloudFlow.Height;
            var east = new float[n];
            var zero = new float[n];
            var north = new float[n];
            for (int k = 0; k < n; k++)
            {
                east[k] = 20f;
                north[k] = 20f;
            }
            float[] data = CloudFlow.Build(east, zero, zero, north, zero, zero, zero, zero);
            double x, y;
            CloudFlow.Sample(data, 0.3, 0.6, 0, out x, out y);
            Assert.AreEqual(1.0, x, 1e-6, "low band: east, cos 2a = 1");
            CloudFlow.Sample(data, -0.7, 0.6, 1, out x, out y);
            Assert.AreEqual(-1.0, x, 1e-6, "high band: north, cos 2a = -1 (u wraps)");
        }

        // The anchored read keeps the field's distribution: G stays a unit Gaussian (mean 0, variance 1) in the cells and across their borders.
        [TestMethod]
        public void TheAnchoredReadKeepsTheFieldsDistribution()
        {
            var rnd = new Random(5);
            double sum = 0.0, sq = 0.0, below = 0.0, sumP = 0.0, sqP = 0.0, belowP = 0.0;
            const int count = 40000;
            double a = 0.6, c = Math.Cos(a), s = Math.Sin(a);
            for (int i = 0; i < count; i++)
            {
                double x = rnd.NextDouble() * 2e6, y = (rnd.NextDouble() - 0.5) * 2e6;
                double g = G(x, y, c, s, 3.0);
                sum += g;
                sq += g * g;
                if (g < -0.5244) below++;   // the 30 % quantile of a unit Gaussian
                // the plain read of the same field (no anchors), the reference
                double gp, gx, gy, cc;
                CloudField.LifeChannels(FieldData, x, y, Scale, out gp, out gx, out gy, out cc);
                sumP += gp;
                sqP += gp * gp;
                if (gp < -0.5244) belowP++;
            }
            double mean = sum / count, variance = sq / count - mean * mean, varP = sqP / count - (sumP / count) * (sumP / count);
            Console.WriteLine("anchored G: mean " + mean.ToString("0.000") + ", variance " + variance.ToString("0.000") + ", share below the 30 % quantile " + (below / count).ToString("0.000")
                              + "; the plain read: variance " + varP.ToString("0.000") + ", share " + (belowP / count).ToString("0.000"));
            Assert.AreEqual(0.0, mean, 0.05, "mean");
            Assert.AreEqual(varP, variance, 0.05, "variance against the plain read");
            Assert.AreEqual(belowP / count, below / count, 0.015, "the cover share at 0.3 against the plain read");
        }

        // The stretch draws the features long along the axis: G at a distance along the axis is more alike than at the same distance across it.
        [TestMethod]
        public void TheStretchDrawsTheFeaturesAlongTheAxis()
        {
            var rnd = new Random(9);
            double a = 1.1, c = Math.Cos(a), s = Math.Sin(a);
            const double d = 1500.0;
            double along = 0.0, across = 0.0, norm = 0.0;
            for (int i = 0; i < 20000; i++)
            {
                double x = rnd.NextDouble() * 2e6, y = (rnd.NextDouble() - 0.5) * 2e6;
                double g0 = G(x, y, c, s, 3.0);
                along += g0 * G(x + d * c, y + d * s, c, s, 3.0);
                across += g0 * G(x - d * s, y + d * c, c, s, 3.0);
                norm += g0 * g0;
            }
            double ra = along / norm, rc = across / norm;
            Console.WriteLine("correlation at " + d + " m: along " + ra.ToString("0.000") + ", across " + rc.ToString("0.000"));
            Assert.IsTrue(ra > rc + 0.2, "along " + ra + " vs across " + rc);
        }

        // No seam: along a line through many cells' borders G changes by no more between two points 20 m apart than inside a cell.
        [TestMethod]
        public void TheAnchorsLeaveNoSeam()
        {
            double a = 0.3, c = Math.Cos(a), s = Math.Sin(a);
            double cell = CloudFlow.CellM(Scale);
            double worstBorder = 0.0, worstInside = 0.0;
            double prev = G(0.0, 1234.0, c, s, 3.0);
            for (int i = 1; i < 40000; i++)
            {
                double x = i * 20.0;
                double g = G(x, 1234.0, c, s, 3.0);
                double q = x / cell - 0.5, t = q - Math.Floor(q);
                double step = Math.Abs(g - prev);
                if (Math.Abs(t - 0.5) < CloudFlow.BorderShare) worstBorder = Math.Max(worstBorder, step);
                else worstInside = Math.Max(worstInside, step);
                prev = g;
            }
            Console.WriteLine("largest step per 20 m: across the borders " + worstBorder.ToString("0.000") + ", inside the cells " + worstInside.ToString("0.000"));
            Assert.IsTrue(worstBorder < 2.5 * worstInside, "a seam at the borders: " + worstBorder + " against " + worstInside);
        }

        // The drift wraps to a whole number of anchor periods: the read at a place with the drift and with the wrapped drift is the same.
        [TestMethod]
        public void TheWrappedDriftReadsTheSameField()
        {
            double p = CloudFlow.PeriodCells * CloudFlow.CellM(Scale);
            double a = 0.9, c = Math.Cos(a), s = Math.Sin(a);
            for (int i = 0; i < 50; i++)
            {
                double x = 1000.0 + 37000.0 * i, y = -500000.0 + 23000.0 * i;
                Assert.AreEqual(G(x, y, c, s, 2.5), G(x + p, y - 2.0 * p, c, s, 2.5), 1e-6, "at " + i);
            }
            Assert.AreEqual(1000.0, CloudFlow.WrapDrift(1000.0 + 3.0 * p, Scale), 1e-6);
        }
    }
}
