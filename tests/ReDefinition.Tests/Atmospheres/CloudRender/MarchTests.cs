using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.CloudRender
{
    // S0 package P05 (P4-v4 WP1 frame core, step allocator, R28 MV by contribution, 3.3 FT3 geometry): CPU parts and float twins of
    // CloudMarch.cginc / ReDefinitionAtmospheresComposite.shader. The GPU measurements are the player scene s0-march's.
    [TestClass]
    public class MarchTests
    {
        private const double ShellTopM = 344.7;

        // ---------------------------------------------------------------- spatio-temporal blue noise

        private static SpatioTemporalBlueNoise stbn;

        private static SpatioTemporalBlueNoise Stbn
        {
            get
            {
                if (stbn == null)
                    stbn = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                        SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
                return stbn;
            }
        }

        // Share of the power (mean removed) at radial frequency index below cut, for one 2D slice (separable DFT).
        private static double LowShare2D(Func<int, int, double> f, int n, double cut)
        {
            var re = new double[n, n];
            var im = new double[n, n];
            double mean = 0;
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                mean += f(x, y);
            mean /= n * n;
            var tr = new double[n, n];
            var ti = new double[n, n];
            for (int y = 0; y < n; y++)
            for (int k = 0; k < n; k++)
            {
                double sr = 0, si = 0;
                for (int x = 0; x < n; x++)
                {
                    double a = -2 * Math.PI * k * x / n, v = f(x, y) - mean;
                    sr += v * Math.Cos(a);
                    si += v * Math.Sin(a);
                }
                tr[y, k] = sr;
                ti[y, k] = si;
            }
            double low = 0, all = 0;
            for (int kx = 0; kx < n; kx++)
            for (int ky = 0; ky < n; ky++)
            {
                double sr = 0, si = 0;
                for (int y = 0; y < n; y++)
                {
                    double a = -2 * Math.PI * ky * y / n, c = Math.Cos(a), s = Math.Sin(a);
                    sr += tr[y, kx] * c - ti[y, kx] * s;
                    si += tr[y, kx] * s + ti[y, kx] * c;
                }
                re[ky, kx] = sr;
                im[ky, kx] = si;
                double p = sr * sr + si * si;
                int fx = kx <= n / 2 ? kx : n - kx, fy = ky <= n / 2 ? ky : n - ky;
                all += p;
                if (Math.Sqrt(fx * fx + fy * fy) < cut) low += p;
            }
            return low / all;
        }

        private static double LowShare1D(double[] v, double cut)
        {
            int n = v.Length;
            double mean = 0;
            foreach (double x in v) mean += x;
            mean /= n;
            double low = 0, all = 0;
            for (int k = 0; k < n; k++)
            {
                double sr = 0, si = 0;
                for (int i = 0; i < n; i++)
                {
                    double a = -2 * Math.PI * k * i / n;
                    sr += (v[i] - mean) * Math.Cos(a);
                    si += (v[i] - mean) * Math.Sin(a);
                }
                double p = sr * sr + si * si;
                int f = k <= n / 2 ? k : n - k;
                all += p;
                if (f < cut) low += p;
            }
            return low / all;
        }

        [TestMethod]
        public void TheBlueNoiseIsBlueInEverySliceAndInEveryPixelsSequence()
        {
            var watch = Stopwatch.StartNew();
            SpatioTemporalBlueNoise b = Stbn;
            Console.WriteLine("STBN " + b.Size + "x" + b.Size + "x" + b.Slices + " generated in " + watch.Elapsed.TotalSeconds.ToString("0.00") + " s (or cached)");
            int n = b.Size, d = b.Slices;
            // A permutation of the ranks: every value (rank + 0.5) / N once.
            var seen = new bool[b.Values.Length];
            foreach (float v in b.Values)
            {
                int r = (int)Math.Floor(v * b.Values.Length);
                Assert.IsTrue(r >= 0 && r < seen.Length && !seen[r], "rank " + r + " twice or out of range");
                seen[r] = true;
            }
            // White noise of the same size for the comparison (expected low share = area fraction).
            var rng = new Random(7);
            var white = new double[n * n];
            for (int i = 0; i < white.Length; i++) white[i] = rng.NextDouble();
            double cut2 = n / 8.0;
            double whiteLow = LowShare2D((x, y) => white[y * n + x], n, cut2);
            double worstSlice = 0, meanSlice = 0, worstHist = 0;
            for (int z = 0; z < d; z++)
            {
                double s = LowShare2D((x, y) => b.At(x, y, z), n, cut2);
                worstSlice = Math.Max(worstSlice, s);
                meanSlice += s / d;
                var hist = new int[16];
                for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                    hist[Math.Min(15, (int)(b.At(x, y, z) * 16))]++;
                foreach (int h in hist) worstHist = Math.Max(worstHist, Math.Abs(h - n * n / 16.0) / (n * n / 16.0));
            }
            double cut1 = d / 8.0;
            double worstPixel = 0, meanPixel = 0, whitePixel = 0;
            int pixels = 0;
            for (int y = 0; y < n; y += 3)
            for (int x = 0; x < n; x += 3)
            {
                var seq = new double[d];
                var wseq = new double[d];
                for (int z = 0; z < d; z++)
                {
                    seq[z] = b.At(x, y, z);
                    wseq[z] = rng.NextDouble();
                }
                double s = LowShare1D(seq, cut1);
                worstPixel = Math.Max(worstPixel, s);
                meanPixel += s;
                whitePixel += LowShare1D(wseq, cut1);
                pixels++;
            }
            meanPixel /= pixels;
            whitePixel /= pixels;
            Console.WriteLine("slice low-frequency share (r < n/8): mean " + meanSlice.ToString("0.0000") + ", worst " + worstSlice.ToString("0.0000") +
                              ", white " + whiteLow.ToString("0.0000") + "; slice histogram worst deviation " + worstHist.ToString("0.000"));
            Console.WriteLine("pixel sequence low-frequency share (f < d/8): mean " + meanPixel.ToString("0.0000") + ", worst " +
                              worstPixel.ToString("0.0000") + ", white mean " + whitePixel.ToString("0.0000"));
            // Blue: the low band carries far less power than white noise's (a white field's share is the band's area fraction).
            Assert.IsTrue(worstSlice < 0.25 * whiteLow, "a slice is not blue: " + worstSlice + " vs white " + whiteLow);
            Assert.IsTrue(meanPixel < 0.25 * whitePixel, "the pixel sequences are not blue: " + meanPixel + " vs white " + whitePixel);
            Assert.IsTrue(worstHist < 0.25, "slice histogram deviates " + worstHist);
        }

        // ---------------------------------------------------------------- frame core

        [TestMethod]
        public void TheTwoFloatSplitCarriesTheDoublePosition()
        {
            foreach (string name in S0MarchPoses.Names)
            {
                MarchCamera cam = S0MarchPoses.Pose(name, ShellTopM);
                var t = new TwoFloat3(cam.Position);
                double ex = Math.Abs((double)t.Hx + t.Lx - cam.Position.X), ey = Math.Abs((double)t.Hy + t.Ly - cam.Position.Y),
                    ez = Math.Abs((double)t.Hz + t.Lz - cam.Position.Z);
                double err = Math.Max(ex, Math.Max(ey, ez)) / cam.Position.Length;
                Console.WriteLine(name + ": |o| " + cam.Position.Length.ToString("0") + " m, hi + lo relative error " + err.ToString("E2"));
                Assert.IsTrue(err < 1e-13, name + " split error " + err);
            }
        }

        // The march's chart (R atan2 in the place's frame) against P03's StubPlace.ToLocal over the painted region.
        [TestMethod]
        public void TheChartMatchesTheStubsLocalFrame()
        {
            PlaceFrame p = S0MarchPoses.Place;
            double worst = 0;
            for (double x = -20500; x <= 20500; x += 512.5)
            for (double y = -10500; y <= 10500; y += 512.5)
            {
                double lat, lon;
                StubPlace.FromLocal(x, y, out lat, out lon);
                double cx, cy, cz;
                p.Chart(p.Point(lat, lon, 250.0), out cx, out cy, out cz);
                worst = Math.Max(worst, Math.Max(Math.Abs(cx - x), Math.Abs(cy - y)));
                Assert.AreEqual(250.0, cz, 1e-6);
            }
            Console.WriteLine("chart vs StubPlace.ToLocal over 41 x 21 km: max " + worst.ToString("0.0000") + " m");
            Assert.IsTrue(worst < 0.1, "chart differs by " + worst + " m");
        }

        // The shader's float chart (camera offsets in double, t d in float, CloudSitesAtan2) against the double chart at points of the painted
        // region seen from each S0 pose: the error must stay below a tenth of the footprint there (P4-v4 precision line).
        [TestMethod]
        public void TheFloatChartIsPreciseAtEveryPose()
        {
            PlaceFrame p = S0MarchPoses.Place;
            foreach (string name in S0MarchPoses.Names)
            {
                MarchCamera cam = S0MarchPoses.Pose(name, ShellTopM);
                MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, p, Region(), new MarchSettings(), 667f, 0);
                double worst = 0, worstRel = 0;
                for (double x = -20000; x <= 20000; x += 2500)
                for (double y = -10000; y <= 10000; y += 2500)
                {
                    double lat, lon;
                    StubPlace.FromLocal(x, y, out lat, out lon);
                    Double3 target = p.Point(lat, lon, 250.0);
                    Double3 rel = target - cam.Position;
                    double t = rel.Length;
                    Double3 d = rel * (1.0 / t);
                    double rx, ry, rz;
                    p.Chart(cam.Position + d * t, out rx, out ry, out rz);
                    float fx, fy;
                    k.StubChart((float)t, (float)d.X, (float)d.Y, (float)d.Z, out fx, out fy);
                    double err = Math.Max(Math.Abs(fx - rx), Math.Abs(fy - ry));
                    worst = Math.Max(worst, err);
                    worstRel = Math.Max(worstRel, err / (k.Footprint[0] * t));
                }
                Console.WriteLine(name + ": float chart vs double max " + worst.ToString("0.0000") + " m = " + worstRel.ToString("E2") + " of the footprint");
                Assert.IsTrue(worstRel < 0.1, name + " chart error " + worst + " m");
            }
        }

        // FT3 limb geometry on the CPU: the float twin of the march's two-float shell form against the exact double limb, at the limb and map
        // poses (orbit nadir sees no limb: the horizon lies 59 deg from nadir, the half FOV is 30 deg). The GPU measures the same in s0-march.
        [TestMethod]
        public void TheShellFormPlacesTheLimbWithinHalfAPixel()
        {
            foreach (string name in new[] { "limb", "map" })
            {
                MarchCamera cam = S0MarchPoses.Pose(name, ShellTopM);
                MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, S0MarchPoses.Place, Region(), new MarchSettings(), 667f, 0);
                double r = StubPlace.HomeRadiusM + ShellTopM;
                float rf = (float)r;
                double worstP = 0, worstN = 0;
                int columns = 0;
                for (int px = 0; px < cam.Width; px += name == "map" ? 1 : 7)
                {
                    // Rows with a sign change of the float precise form.
                    float prev = float.NaN, prevN = float.NaN;
                    for (int py = 0; py < cam.Height; py++)
                    {
                        float dx, dy, dz;
                        k.Ray(px + 0.5f, py + 0.5f, out dx, out dy, out dz);
                        float f = k.SignedDistancePrecise(dx, dy, dz, rf), fn = k.SignedDistanceNaive(dx, dy, dz, rf);
                        if (py > 0 && Math.Sign(f) != Math.Sign(prev) && f != 0f && prev != 0f)
                        {
                            double yGpu = py - 1 + 0.5 + prev / (prev - f);
                            double yRef = LimbReference.CrossingRow(cam, px + 0.5, py - 1 + 0.5, py + 0.5, r);
                            if (!double.IsNaN(yRef))
                            {
                                worstP = Math.Max(worstP, Math.Abs(yGpu - yRef));
                                columns++;
                            }
                        }
                        if (py > 0 && Math.Sign(fn) != Math.Sign(prevN) && fn != 0f && prevN != 0f)
                        {
                            double yN = py - 1 + 0.5 + prevN / (prevN - fn);
                            double yRef = LimbReference.CrossingRow(cam, px + 0.5, py - 1.5, py + 1.5, r);
                            if (!double.IsNaN(yRef)) worstN = Math.Max(worstN, Math.Abs(yN - yRef));
                        }
                        prev = f;
                        prevN = fn;
                    }
                }
                Console.WriteLine(name + ": limb crossings " + columns + ", float twin precise form max error " + worstP.ToString("0.00000") +
                                  " px, naive form " + worstN.ToString("0.00000") + " px");
                Assert.IsTrue(columns > 50, name + ": too few limb crossings " + columns);
                Assert.IsTrue(worstP <= 0.5, name + " limb error " + worstP);
            }
        }

        private static OccupiedRegion Region()
        {
            PlaceFrame p = S0MarchPoses.Place;
            return new OccupiedRegion(155.3, ShellTopM, p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 250.0), 23500.0);
        }

        [TestMethod]
        public void TheShellGrowsByHalfTheVerticalFilterOnly()
        {
            // D3-P05: theta per P4-v4 (FOV / rows: 0.727 / 1.09 mrad); the shell grows by min(w_far, shell / 4) / 2, never below the ground.
            double hCell = (ShellTopM - 155.3) / 4.0;
            foreach (string name in S0MarchPoses.Names)
            {
                MarchCamera cam = S0MarchPoses.Pose(name, ShellTopM);
                MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, S0MarchPoses.Place, Region(), new MarchSettings(), 667f, 0);
                double far = (Region().Centre - cam.Position).Length + 23500.0;
                double half = 0.5 * Math.Min(Math.PI / 3.0 / 1440.0 * far, hCell);
                Assert.AreEqual(Math.PI / 3.0 / 1440.0, k.Footprint[0], 1e-9);
                Assert.AreEqual(Math.PI / 3.0 / 960.0, k.Footprint[1], 1e-9);
                Assert.AreEqual(155.3 - half, k.ShellBottomM, 1e-6);
                Assert.AreEqual(ShellTopM + half, k.ShellTopM, 1e-6);
                Assert.AreEqual(hCell, k.Step[2], 1e-4);
                Console.WriteLine(name + ": theta_disp " + k.Footprint[0].ToString("E4") + " rad, theta_int " + k.Footprint[1].ToString("E4") +
                                  ", shell " + k.ShellBottomM.ToString("0.0") + " .. " + k.ShellTopM.ToString("0.0") + " m, h_cell " + k.Step[2].ToString("0.0") + " m");
            }
        }

        // ---------------------------------------------------------------- step allocator

        [TestMethod]
        public void TheOpacityBoundNeverExceedsAlphaMaxAndStaysNearTheLargestStep()
        {
            var rng = new Random(5);
            double worstRatio = 1;
            for (int i = 0; i < 20000; i++)
            {
                var x = new CoverageSample
                {
                    CVol = (float)Math.Pow(rng.NextDouble(), 2),
                    K = (float)Math.Exp(Math.Log(1e-4) + rng.NextDouble() * Math.Log(1e4)),
                    R = (float)(rng.NextDouble() * 2.0),
                    LPar = (float)(5 + rng.NextDouble() * 500),
                    Omega0 = 1f,
                };
                float lo = 0.25f, hi = (float)(0.5 + rng.NextDouble() * 400);
                float b = StepAllocator.OpacityBound(x, lo, hi, 0.25f);
                Assert.IsTrue(b >= lo * 0.9999f && b <= hi, "bound outside [lo, hi]");
                if (b > lo * 1.0001f)
                    Assert.IsTrue(StepAllocator.Opacity(x, b) <= 0.25f + 1e-6f, "opacity " + StepAllocator.Opacity(x, b) + " at the bound");
                if (StepAllocator.Opacity(x, hi) <= 0.25f) Assert.AreEqual(hi, b);
                else if (StepAllocator.Opacity(x, lo) <= 0.25f)
                {
                    // The true largest step by fine bisection.
                    double a = lo, c = hi;
                    for (int j = 0; j < 60; j++)
                    {
                        double m = 0.5 * (a + c);
                        if (StepAllocator.Opacity(x, (float)m) > 0.25f) c = m;
                        else a = m;
                    }
                    worstRatio = Math.Max(worstRatio, a / b);
                }
            }
            double allowed = Math.Pow(400.0 / 0.25, 1.0 / 64.0);
            Console.WriteLine("opacity bound: worst true / chosen " + worstRatio.ToString("0.0000") + " (allowed " + allowed.ToString("0.0000") + ")");
            Assert.IsTrue(worstRatio <= allowed * 1.0001, "bound too small by " + worstRatio);
        }

        [TestMethod]
        public void TheFloorYieldsOnlyInTheEntryRegime()
        {
            Assert.AreEqual(0.25f, StepAllocator.Floor(73f, 0.5f, 0.25f));
            Assert.AreEqual(73f / 4f, StepAllocator.Floor(73f, 1f, 0.25f));
            Assert.AreEqual(0.25f, StepAllocator.Floor(0.4f, 3f, 0.25f));
            Assert.AreEqual(4f * 73f, StepAllocator.GeometricBound(73f, 0.1f, 4f, 50f));
            Assert.AreEqual(50f, StepAllocator.GeometricBound(73f, 1f, 4f, 50f));
            Assert.AreEqual(50f, StepAllocator.GeometricBound(30f, 1f, 4f, 50f));
            Assert.AreEqual(47f, StepAllocator.GeometricBound(7500f, 1f, 4f, 47f));   // D3-P05: h_cell never grows with w
        }

        // ---------------------------------------------------------------- motion vectors

        // P4-v4 WP5 "MV projection unit test <= 0.1 px": the float formula of the composite shader's Motion() against the double reprojection,
        // at the S0 poses, for points at cloud altitude along the pixel rays and for the direction-only case.
        [TestMethod]
        public void TheMotionVectorProjectionIsWithinATenthOfAPixel()
        {
            const double dt = 1.0 / 60.0;
            foreach (string name in S0MarchPoses.Names)
            {
                MarchCamera cam = S0MarchPoses.Pose(name, ShellTopM);
                MarchCamera prev = S0MarchPoses.Previous(name, cam, dt);
                MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, S0MarchPoses.Place, Region(), new MarchSettings(), 667f, 0);
                MarchConstants kp = MarchConstants.Build(prev, S0MarchPoses.DisplayHeight, S0MarchPoses.Place, Region(), new MarchSettings(), 667f, 0);
                Double3 delta = cam.Position - prev.Position;
                var pd = new[] { (float)delta.X, (float)delta.Y, (float)delta.Z, (float)dt };
                double worst = 0;
                int points = 0;
                double r = StubPlace.HomeRadiusM + 250.0;
                for (int py = 5; py < cam.Height; py += 37)
                for (int px = 3; px < cam.Width; px += 41)
                {
                    Double3 d = cam.Ray(px + 0.5, py + 0.5);
                    double b = Double3.Dot(cam.Position, d), c = Double3.Dot(cam.Position, cam.Position) - r * r, disc = b * b - c;
                    double t = disc >= 0 ? -b - Math.Sqrt(disc) : 1e30;
                    double ex, ey, qx, qy;
                    if (t < 1e29 && t > 0)
                    {
                        Double3 x = d * t;
                        cam.Project(x, out ex, out ey);
                        prev.Project(x + delta, out qx, out qy);
                    }
                    else
                    {
                        cam.Project(d, out ex, out ey);
                        prev.Project(d, out qx, out qy);
                        t = 1e30;
                    }
                    float fx, fy, fz;
                    k.Ray(px + 0.5f, py + 0.5f, out fx, out fy, out fz);
                    float mu, mv;
                    if (t < 1e29)
                        MotionVectorRule.Motion(k, kp.CamFwd, kp.CamRight, kp.CamUp, pd, (float)t * fx, (float)t * fy, (float)t * fz, out mu, out mv);
                    else
                    {
                        var zero = new float[4];
                        float u0, v0, u1, v1;
                        MotionVectorRule.Project(fx, fy, fz, k.CamFwd, k.CamRight, k.CamUp, out u0, out v0);
                        MotionVectorRule.Project(fx, fy, fz, kp.CamFwd, kp.CamRight, kp.CamUp, out u1, out v1);
                        mu = u0 - u1;
                        mv = v0 - v1;
                    }
                    double err = Math.Max(Math.Abs(mu * cam.Width - (ex - qx)), Math.Abs(mv * cam.Height - (ey - qy)));
                    worst = Math.Max(worst, err);
                    points++;
                }
                Console.WriteLine(name + ": " + points + " points, float MV vs double reprojection max " + worst.ToString("0.00000") + " px");
                Assert.IsTrue(worst <= 0.1, name + " MV error " + worst);
            }
        }

        // ---------------------------------------------------------------- D3-P05 (P05 fix round 1)

        private static StubI1 stub;
        private static ReDefinition.Atmospheres.FieldQuery.ProceduralField field;

        private static ReDefinition.Atmospheres.FieldQuery.ProceduralField Field
        {
            get
            {
                if (field == null)
                {
                    var sheet = ReDefinition.Atmospheres.BodyParameters.ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true,
                        101.324996948242, ReDefinition.Atmospheres.BodyParameters.VerticalScaleVariant.WidthHorizontalSv30);
                    double[] k =
                    {
                        240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                        305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
                    };
                    stub = StubI1.Paint(sheet, new ReDefinition.Atmospheres.BodyParameters.SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
                    field = ReDefinition.Atmospheres.FieldQuery.ProceduralField.ForStub(stub, 128, 16384, 20000, 0x50345030u);
                }
                return field;
            }
        }

        // c_vol k of the twin's sample at (x, y, z), footprint w, vertical direction (no sites: the deck patch).
        private static double MeanDensity(float x, float y, float z, float w)
        {
            var q = Field.Query.Sample(x, y, z, w, 0.1f, 0f, 0f, -1f, ReDefinition.Atmospheres.FieldQuery.FieldMotion.Static);
            CoverageSample s = ReDefinition.Atmospheres.FieldQuery.ProceduralQuery.Combine(q, 0f, 0f);
            return s.CVol * s.K;
        }

        // Fine vertical integral of c_vol k over [0, 600] m at dz 0.05 m.
        private static double Column(float x, float y, float w)
        {
            double sum = 0;
            for (double z = 0.025; z < 600.0; z += 0.05)
                sum += MeanDensity(x, y, (float)z, w) * 0.05;
            return sum;
        }

        // D3-P05: the column total of the deck under the vertical filter min(w_f, shell / 4) (clipped at the ground, renormalised) equals a
        // fine vertical reference without vertical filtering (same lateral footprint) within 1 %, at near / orbit / map footprints; the
        // vertical smear never becomes cover (c_vol at the deck's interior stays the texture's, not raised outside the layer).
        [TestMethod]
        public void TheVerticalFilterKeepsTheColumnTotal()
        {
            ReDefinition.Atmospheres.FieldQuery.ProceduralQuery q = Field.Query;
            float keep = q.VerticalFilterMaxM;
            Console.WriteLine("stub shell / 4 = " + keep.ToString("0.00") + " m, ground " + q.GroundM.ToString("0.0") + " m, deck " +
                              stub.Sc.BaseM.ToString("0.0") + " .. " + stub.Sc.TopM.ToString("0.0") + " m");
            foreach (float w in new[] { 1f, 73f, 6830f })
            {
                foreach (float x in new[] { 6000f, 10000f, 14000f })
                {
                    q.VerticalFilterMaxM = 1e-3f;
                    double reference = Column(x, 0f, w);
                    q.VerticalFilterMaxM = keep;
                    double filtered = Column(x, 0f, w);
                    double rel = filtered / reference - 1.0;
                    Console.WriteLine("w_f " + w + " m, x " + x + ": column " + filtered.ToString("0.0000") + " vs fine reference " +
                                      reference.ToString("0.0000") + " (" + (100 * rel).ToString("0.000") + " %)");
                    Assert.IsTrue(Math.Abs(rel) <= 0.01, "column not kept: " + rel);
                }
            }
            // Cover below / above the layer: zero once the clipped box no longer meets it (no smear into cover).
            float zOut = stub.Sc.BaseM - 0.5f * keep - 1f;
            var below = q.Sample(10000f, 0f, zOut, 6830f, 0.1f, 0f, 0f, -1f, ReDefinition.Atmospheres.FieldQuery.FieldMotion.Static);
            Assert.AreEqual(0f, ReDefinition.Atmospheres.FieldQuery.ProceduralQuery.Combine(below, 0f, 0f).CVol, "smeared cover below the deck");
            // Clipping at the ground: a layer [10, 60] m with a 47 m filter and the ground at 0 (renormalised; reported, the stub needs none).
            double clipped = 0;
            for (double z = 0.0025; z < 200; z += 0.005)
                clipped += ReDefinition.Atmospheres.FieldQuery.ProceduralQuery.VerticalFraction((float)z, 10f, 60f, 47.35f, 0f) * 0.005;
            Console.WriteLine("layer 10-60 m, filter 47.35 m, ground 0: column " + clipped.ToString("0.000") + " m of 50 m (" +
                              (100 * (clipped / 50.0 - 1)).ToString("0.00") + " %)");
            Assert.IsTrue(clipped >= 49.0, "column lost at the ground: " + clipped);
        }

        // D3-P05 at the map pose: nadir through the closed deck at the map footprint: >= 4 steps through the shell (R14) and alpha >= 0.95
        // (as near), with the march's own step rule (h_cell, 4 w) and P02's Step().
        [TestMethod]
        public void TheMapNadirTakesFourStepsAndTheDeckIsOpaque()
        {
            var unused = Field;
            MarchCamera cam = S0MarchPoses.Pose("map", ShellTopM);
            var region = new OccupiedRegion(Math.Min(stub.Cu.BaseM, stub.Sc.BaseM), Math.Max(stub.Cu.TopM, stub.Sc.TopM), Region().Centre, 23500.0);
            MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, S0MarchPoses.Place, region, new MarchSettings(), 667f, 0);
            double distance = cam.Position.Length - StubPlace.HomeRadiusM - 250.0;
            float w = (float)(k.Footprint[0] * distance);
            float step = StepAllocator.GeometricBound(w, 1f, k.Step[1], k.Step[2]);
            double top = k.ShellTopM, bottom = k.ShellBottomM;
            int steps = (int)Math.Ceiling((top - bottom) / step);
            var s = CoverageMarchState.Start();
            double z = top;
            float lv = 667f;
            for (int i = 0; i < steps; i++)
            {
                float dl = (float)Math.Min(step, z - bottom);
                var q = Field.Query.Sample(10000f, 0f, (float)(z - 0.5 * dl), w, dl, 0f, 0f, -1f, ReDefinition.Atmospheres.FieldQuery.FieldMotion.Static);
                CoverageSample x = ReDefinition.Atmospheres.FieldQuery.ProceduralQuery.Combine(q, 0f, 0f);
                if (x.CVol > 0f)
                    CoverageMarch.Step(ref s, x, dl, CoverageMarch.OverlapAlpha(dl, lv, 0f, 1f), new MarchRgb(1f, 1f, 1f), ContinuousMedia.None);
                z -= dl;
            }
            float alpha = 1f - CoverageMarch.ExpectedTransmittance(s);
            Console.WriteLine("map nadir: w_f " + w.ToString("0") + " m, h_cell " + k.Step[2].ToString("0.00") + " m, shell " + bottom.ToString("0.0") + " .. " +
                              top.ToString("0.0") + " m, steps " + steps + ", deck alpha " + alpha.ToString("0.00000"));
            Assert.IsTrue(steps >= 4, "map nadir steps " + steps);
            Assert.IsTrue(alpha >= 0.95f, "map deck alpha " + alpha);
        }

        [TestMethod]
        public void TheVectorRuleChoosesOneVectorNeverABlend()
        {
            // (i) featureless background: the cloud's vector from a >= 0.05.
            Assert.IsTrue(MotionVectorRule.UseCloud(0.05f, 0.01f, true, 1f));
            Assert.IsFalse(MotionVectorRule.UseCloud(0.049f, 0.9f, true, 1f));
            Assert.IsTrue(MotionVectorRule.UseCloud(0.2f, 0.1f, false, 0.001f));
            // (ii) structured background: by s_c.
            Assert.IsTrue(MotionVectorRule.UseCloud(0.2f, 0.5f, false, 0.5f));
            Assert.IsFalse(MotionVectorRule.UseCloud(0.9f, 0.49f, false, 0.5f));
            // (iii) mask.
            Assert.AreEqual(1f, MotionVectorRule.Mask(0.5f, 0.6f), 1e-6f);
            Assert.AreEqual(0f, MotionVectorRule.Mask(0.5f, 0.5f));
            Assert.AreEqual(0f, MotionVectorRule.Mask(0.96f, 3f));
            Assert.AreEqual(0.1f, MotionVectorRule.Mask(0.05f, 3f), 1e-6f);
        }
    }
}
