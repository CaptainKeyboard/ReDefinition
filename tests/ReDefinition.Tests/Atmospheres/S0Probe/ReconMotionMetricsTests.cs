using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;
using M = ReDefinition.Atmospheres.DensityField.Host.ReconMotionMetrics;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // SAV-1 item 0 (d) the motion tool's metrics (ReconMotionMetrics; SAVINGS-DESIGN rev 2 section 6) on synthetic pictures with known
    // answers: ghost energy, edge width, warped residual, the D-GF-8 sharpness / error, the occluder ghost.
    [TestClass]
    public class ReconMotionMetricsTests
    {
        // a W x H picture of premultiplied white (rgb = a) from an opacity function
        private static float[] Picture(int w, int h, Func<int, int, float> alpha)
        {
            var p = new float[4 * w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float a = alpha(x, y);
                    int k = 4 * (y * w + x);
                    p[k] = p[k + 1] = p[k + 2] = p[k + 3] = a;
                }
            return p;
        }

        private static bool Right(int x, int y, out double vx, out double vy)
        {
            vx = 1.0;
            vy = 0.0;
            return true;
        }

        // a step edge at x 32 moving right: the trailing band lies left of it; A = R gives 0; a trail of opacity .25 over x 28..31 gives
        // (3 + 4) x .25 / (2 edges x 16 x contrast 1) per row
        [TestMethod]
        public void GhostEnergyCountsTheTrailBehindAMovingEdge()
        {
            int w = 64, h = 8;
            float[] r = Picture(w, h, (x, y) => x >= 32 ? 1f : 0f);
            List<M.Edge> edges = M.Edges(r, w, h);
            Assert.AreEqual(2 * (h - 2), edges.Count, "columns 31 and 32 of the inner rows");
            foreach (M.Edge e in edges) Assert.AreEqual(1f, e.Nx, 1e-6f, "the normal points to rising opacity");
            Assert.AreEqual(0.0, M.Ghost(r, r, w, h, edges, Right), 1e-12);
            float[] a = Picture(w, h, (x, y) => x >= 32 ? 1f : x >= 28 ? 0.25f : 0f);
            Assert.AreEqual(1.75 / 32.0, M.Ghost(a, r, w, h, edges, Right), 1e-12);
            // D-GF-71 (check F6: the old sub-case used A = R): an error AHEAD of the moving edge (x 32..47 at .75 instead of 1) is no ghost
            // of the trailing band; it shows in the lead row only
            float[] ahead = Picture(w, h, (x, y) => x >= 32 && x < 48 ? 0.75f : x >= 32 ? 1f : 0f);
            double own, lead;
            Assert.AreEqual(0.0, M.Ghost(ahead, r, null, w, h, edges, Right, out own, out lead), 1e-12, "nothing behind the edge");
            Assert.IsTrue(lead > 0.1, "the lead row sees it: " + lead);
            Assert.IsTrue(double.IsNaN(own), "no own still: no own row");
        }

        // D-GF-71 (SAV1-METRIC-CHECK F2 / F3) the reference case: an edge 0 -> .8 moving right, the own still S carries a cloud-interior error
        // of .015 (ahead of the edge, x >= 32), A = S plus a trailing copy of .025 over the whole 16 px band (~3 % of the contrast .8):
        // G_own and G_raw read >= .03 (32 x .025 / (2 x 16 x .8) = .03125); the withdrawn trail - lead form would read ~.012 (hidden)
        [TestMethod]
        public void ATrailingGhostReadsFullyWithLeadSideErrorPresent()
        {
            int w = 64, h = 8;
            float[] r = Picture(w, h, (x, y) => x >= 32 ? 0.8f : 0f);
            float[] s = Picture(w, h, (x, y) => x >= 32 ? 0.815f : 0f);
            float[] a = Picture(w, h, (x, y) => x >= 32 ? 0.815f : x >= 15 ? 0.025f : 0f);
            List<M.Edge> edges = M.Edges(r, w, h);
            double own, lead;
            double raw = M.Ghost(a, r, s, w, h, edges, Right, out own, out lead);
            Assert.IsTrue(own >= 0.03, "G_own " + own);
            Assert.AreEqual(0.03125, own, 1e-6);
            Assert.IsTrue(raw >= 0.03, "G_raw " + raw);
            Assert.AreEqual(0.015 / 0.8, lead, 1e-6, "the lead band carries the interior error only");
            Assert.IsTrue(raw - lead < 0.02, "trail - lead would hide two thirds of it: " + (raw - lead));
        }

        // D-GF-71: the own still's pixel-matched difference from R is no ghost: A = S (no motion error) gives G_own 0 while G_raw counts the
        // still-state difference (here .02 everywhere, both sides)
        [TestMethod]
        public void TheOwnStillsDifferenceIsNoGhost()
        {
            int w = 64, h = 8;
            float[] r = Picture(w, h, (x, y) => x >= 32 ? 0.9f : 0.1f);
            float[] s = Picture(w, h, (x, y) => (x >= 32 ? 0.9f : 0.1f) + 0.02f);
            List<M.Edge> edges = M.Edges(r, w, h);
            double own, lead;
            double raw = M.Ghost(s, r, s, w, h, edges, Right, out own, out lead);
            Assert.AreEqual(0.0, own, 1e-9);
            Assert.AreEqual(0.02 / 0.8, raw, 1e-6, "the still-state difference over the contrast");
        }

        // a linear ramp over 10 px: the 10-90 % rise is 8 px at the edges whose +-8 px profile spans the whole ramp (the median)
        [TestMethod]
        public void EdgeWidthIsTheTenToNinetyPercentRise()
        {
            int w = 64, h = 8;
            float[] r = Picture(w, h, (x, y) => Math.Max(0f, Math.Min(1f, (x - 27) / 10f)));
            List<M.Edge> edges = M.Edges(r, w, h);
            Assert.AreEqual(8.0, M.EdgeWidthMedian(r, w, h, edges), 1e-5);
            float[] step = Picture(w, h, (x, y) => x >= 32 ? 1f : 0f);
            double ws = M.EdgeWidthMedian(step, w, h, M.Edges(step, w, h));
            Assert.IsTrue(ws < 1.0, "a step's bilinear rise is below 1 px: " + ws);
        }

        // D-GF-71 (check F4): a .001 noise dip in the shoulder (at ~30 % height) does not end the monotone walk: the 10-90 % rise of
        // 0 / .24 / .239 / .6 / .8 at x 30..34 is (33.6 - 30.333) px
        [TestMethod]
        public void ANoiseDipInTheShoulderKeepsTheWholeRise()
        {
            int w = 64, h = 8;
            float[] r = Picture(w, h, (x, y) => x <= 30 ? 0f : x == 31 ? 0.24f : x == 32 ? 0.239f : x == 33 ? 0.6f : 0.8f);
            double width = M.EdgeWidth(r, w, h, new M.Edge { X = 32, Y = 4, Nx = 1f, Ny = 0f });
            Assert.AreEqual(33.6 - (30.0 + 0.08 / 0.24), width, 1e-5);
        }

        // D-GF-71 (check F5): the width medians run over the edges valid in BOTH pictures: an edge flattened below MinRise in A leaves both
        [TestMethod]
        public void WidthMediansArePaired()
        {
            int w = 64, h = 16;
            // two edges: row 4 a sharp step at x 32, row 12 a 6 px ramp; A keeps the ramp and loses the step (flat .5)
            float[] r = Picture(w, h, (x, y) => y < 8 ? (x >= 32 ? 1f : 0f) : Math.Max(0f, Math.Min(1f, (x - 29) / 6f)));
            float[] a = Picture(w, h, (x, y) => y < 8 ? 0.5f : Math.Max(0f, Math.Min(1f, (x - 29) / 6f)));
            var edges = new List<M.Edge> { new M.Edge { X = 32, Y = 4, Nx = 1f }, new M.Edge { X = 32, Y = 12, Nx = 1f } };
            double ma, mr;
            int pairs, va, vr;
            M.PairedWidthMedians(a, r, w, h, edges, 1, out ma, out mr, out pairs, out va, out vr);
            Assert.AreEqual(1, pairs);
            Assert.AreEqual(1, va);
            Assert.AreEqual(2, vr);
            Assert.AreEqual(ma, mr, 1e-9, "the ramp alone in both medians");
        }

        // D-GF-69 metric check 2: an edge in textured cloud (the profile high again 8 px behind it) has its rise measured on the monotone
        // segment through the edge, not over the whole +-8 px profile (which gave 0)
        [TestMethod]
        public void EdgeWidthInTexturedCloudIsTheLocalRise()
        {
            int w = 64, h = 8;
            float[] r = Picture(w, h, (x, y) => x < 28 ? 1f : x < 32 ? 0f : 1f);
            double width = M.EdgeWidth(r, w, h, new M.Edge { X = 32, Y = 4, Nx = 1f, Ny = 0f });
            Assert.AreEqual(0.8, width, 1e-6, "the bilinear step's 10-90 % rise");
        }

        // the previous frame shifted by 3 px: read at the true previous position the residual is 0; read in place it is not
        [TestMethod]
        public void TheWarpedResidualVanishesForTheTrueReprojection()
        {
            int w = 64, h = 16;
            Func<int, int, float> blob = (x, y) => (float)Math.Max(0.0, 1.0 - Math.Sqrt((x - 30.0) * (x - 30.0) + (y - 8.0) * (y - 8.0)) / 6.0);
            float[] prev = Picture(w, h, blob);
            float[] cur = Picture(w, h, (x, y) => blob(x - 3, y));
            double med, p95;
            int n;
            M.WarpedResidual(cur, prev, w, h, (int x, int y, out double sx, out double sy) =>
            {
                sx = x - 3;
                sy = y;
                return true;
            }, out med, out p95, out n);
            Assert.IsTrue(n > 0);
            Assert.AreEqual(0.0, med, 1e-9);
            Assert.AreEqual(0.0, p95, 1e-9);
            M.WarpedResidual(cur, prev, w, h, (int x, int y, out double sx, out double sy) =>
            {
                sx = x;
                sy = y;
                return true;
            }, out med, out p95, out n);
            Assert.IsTrue(p95 > 0.1, "in place: " + p95);
        }

        // the D-GF-8 metric: equal pictures err 0, sharp 1; a blurred moving picture is less sharp
        [TestMethod]
        public void SharpnessFallsWithBlur()
        {
            int w = 32, h = 8;
            // a thin cloud (.1) beside a thick one (1): every pixel inside the mask (the metric reads right neighbours on it)
            float[] still = Picture(w, h, (x, y) => x >= 16 ? 1f : 0.1f);
            double err, sharp, mask;
            M.SharpnessError(still, still, w, h, out err, out sharp, out mask);
            Assert.AreEqual(0.0, err, 1e-12);
            Assert.AreEqual(1.0, sharp, 1e-12);
            float[] blur = Picture(w, h, (x, y) => 0.1f + 0.9f * Math.Max(0f, Math.Min(1f, (x - 12) / 8f)));
            M.SharpnessError(blur, still, w, h, out err, out sharp, out mask);
            Assert.IsTrue(err > 0.0);
            Assert.AreEqual(1.0, sharp, 1e-6, "a monotone ramp has the step's total variation on a row");
            float[] soft = Picture(w, h, (x, y) => x >= 16 ? 0.55f : 0.1f);
            M.SharpnessError(soft, still, w, h, out err, out sharp, out mask);
            Assert.AreEqual(0.5, sharp, 1e-6, "half the step");
        }

        // a near box (no cloud inside in R, cloud around it): A = R gives 0; cloud leaking 2 px into the box gives a positive ghost
        [TestMethod]
        public void TheOccluderGhostSeesCloudOverTheNearerObject()
        {
            int w = 64, h = 64;
            var mask = new bool[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) mask[y * w + x] = x >= 20 && x < 44 && y >= 20 && y < 44;
            float[] r = Picture(w, h, (x, y) => mask[y * w + x] ? 0f : 1f);
            Assert.AreEqual(0.0, M.OccluderGhost(r, r, w, h, mask), 1e-12);
            float[] a = Picture(w, h, (x, y) => !mask[y * w + x] ? 1f : (x < 22 ? 0.5f : 0f));
            double g = M.OccluderGhost(a, r, w, h, mask);
            Assert.IsTrue(g > 0.0 && g < 1.0, "ghost " + g);
        }
    }
}
