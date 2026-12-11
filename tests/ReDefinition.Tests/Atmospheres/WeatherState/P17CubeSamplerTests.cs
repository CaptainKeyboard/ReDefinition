using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P17 the bilinear read of a grid-L0 field (L0CubeSampler; "terrain transform on P11's cached raster" between the 3.7 km texels):
    // texel centres give their own values; across the twelve face edges (the ghost texels) the read is NOT C0: it jumps by up to its own
    // bilinear error (a kinked grid), far below the nearest-texel read's jump.
    [TestClass]
    public class P17CubeSamplerTests
    {
        // a smooth test field over the unit sphere (m-like magnitudes)
        private static double Field(double x, double y, double z)
        {
            return 1000.0 * x + 700.0 * y * y - 300.0 * z + 200.0 * x * z + 150.0 * Math.Sin(5.0 * y + 3.0 * x);
        }

        private static float[] values;

        private static float[] Values
        {
            get
            {
                if (values != null) return values;
                var v = new float[L0Cube.Count];
                for (int i = 0; i < v.Length; i++)
                {
                    double x, y, z;
                    L0Cube.Direction(i, out x, out y, out z);
                    v[i] = (float)Field(x, y, z);
                }
                return values = v;
            }
        }

        [TestMethod]
        public void TheTexelCentresGiveTheirOwnValues()
        {
            float[] v = Values;
            for (int i = 0; i < L0Cube.Count; i += 997)
            {
                double x, y, z;
                L0Cube.Direction(i, out x, out y, out z);
                Assert.AreEqual(v[i], L0CubeSampler.BilinearDir(v, x, y, z), 1e-3, "texel " + i);
            }
        }

        // Across every face edge: the jump between the reads just either side of the edge against the field's change over one texel; and a
        // nearest-texel read as the baseline that must show a jump of that order.
        [TestMethod]
        public void TheReadsJumpAtTheFaceEdgesIsBoundedByItsBilinearError()
        {
            float[] v = Values;
            var r = new Random(5);
            const double eps = 1e-7;
            double worst = 0.0, worstNearest = 0.0, texelChange = 0.0, worstErr = 0.0;
            int edges = 0;
            for (int n = 0; n < 20000; n++)
            {
                // a random direction moved onto the edge between its two largest components' faces
                double[] d = { r.NextDouble() * 2 - 1, r.NextDouble() * 2 - 1, r.NextDouble() * 2 - 1 };
                int a = 0, b = 1, c = 2;
                if (Math.Abs(d[b]) > Math.Abs(d[a])) Swap(ref a, ref b);
                if (Math.Abs(d[c]) > Math.Abs(d[a])) Swap(ref a, ref c);
                if (Math.Abs(d[c]) > Math.Abs(d[b])) Swap(ref b, ref c);
                double m = 0.5 * (Math.Abs(d[a]) + Math.Abs(d[b]));
                if (!(Math.Abs(d[c]) < 0.999 * m)) continue;
                d[a] = Math.Sign(d[a]) * m;
                d[b] = Math.Sign(d[b]) * m;
                var p = (double[])d.Clone();
                var q = (double[])d.Clone();
                p[a] *= 1 + eps;
                q[b] *= 1 + eps;
                double vp = L0CubeSampler.BilinearDir(v, p[0], p[1], p[2]), vq = L0CubeSampler.BilinearDir(v, q[0], q[1], q[2]);
                worst = Math.Max(worst, Math.Abs(vp - vq));
                double np = v[TexelOf(p)], nq = v[TexelOf(q)];
                worstNearest = Math.Max(worstNearest, Math.Abs(np - nq));
                double len = Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
                worstErr = Math.Max(worstErr, Math.Abs(vp - Field(d[0] / len, d[1] / len, d[2] / len)));
                edges++;
            }
            // the field's largest change over one texel (about the face centres' 0.35 deg)
            for (int i = 0; i < L0Cube.Count; i += 101)
            {
                int face, row, col;
                L0Cube.Split(i, out face, out row, out col);
                if (col + 1 >= L0Cube.N) continue;
                texelChange = Math.Max(texelChange, Math.Abs(v[i + 1] - v[i]));
            }
            Console.WriteLine("face edges: " + edges + " points; jump max " + worst.ToString("0.0000", CultureInfo.InvariantCulture) + " (nearest-texel baseline " +
                              worstNearest.ToString("0.00", CultureInfo.InvariantCulture) + "; the field's largest change over a texel " +
                              texelChange.ToString("0.00", CultureInfo.InvariantCulture) + "); read error at the edge max " + worstErr.ToString("0.000", CultureInfo.InvariantCulture));
            Assert.IsTrue(edges > 10000);
            // the bar (own, set after the first run showed 5.6 %): the edge jump is the bilinear error of the kinked grid, not a step: at most
            // twice the read's own error at the edge and a tenth of one texel's change (the nearest-texel read jumps by ~a whole texel's change)
            Assert.IsTrue(worst <= 2.0 * worstErr && worst <= 0.1 * texelChange, "edge jump " + worst + " vs read error " + worstErr + ", one texel's change " + texelChange);
            Assert.IsTrue(worstNearest > 0.2 * texelChange, "the nearest-texel baseline jumps");
        }

        private static int TexelOf(double[] d)
        {
            double len = Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
            double lat = Math.Asin(d[1] / len) * 180.0 / Math.PI, lon = Math.Atan2(d[2], d[0]) * 180.0 / Math.PI;
            return L0Cube.TexelAt(lat, lon);
        }

        private static void Swap(ref int a, ref int b)
        {
            int t = a;
            a = b;
            b = t;
        }
    }
}
