using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.Sites
{
    // S0 package P03: the Cu site kernel (flat sharp base), the Sc deck closed forms, the q table, the union rules and the painted stub I1.
    // Done-criterion (S0-PLAN P03): base 10-90 % transition <= 2 w_f (P3-v4 3.4 T0) on the stub; realised Cu cover within 1 % of 0.3 over
    // the patch (absolute, as P3-v4 WP2 "n = 18 900 clouds for <= 1 % at c = 0.3", which is 1 % absolute at 3 sigma).
    [TestClass]
    public class SitesAndStubI1Tests
    {
        // Home-body facts and daily-mean sea-level temperatures as the P01 tests (G0 dump full-facts-Kerbin.json; -90..90 every 10 deg).
        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        // Calibration seed of the q table: disjoint from the stub's lattice seed.
        private const uint TableSeed = 0x7a1b1e5U;

        private static ActivationTable table;

        internal static ActivationTable Table
        {
            get
            {
                if (table == null)
                    table = ActivationTable.Build(CumulusPopulation.Standard, TableSeed, CumulusField.GroupCu, 1600, 1);
                return table;
            }
        }

        internal static ScaleSheet Home(VerticalScaleVariant variant)
        {
            return ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, variant);
        }

        internal static ReferenceColumn PlaceColumn()
        {
            return new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg);
        }

        internal static StubI1 Stub(VerticalScaleVariant variant, float cuAmount = StubI1.CuAmount)
        {
            return StubI1.Paint(Home(variant), PlaceColumn(), 0f, cuAmount);
        }

        // The stub's Cu record map as the field maps hold it (ProceduralField.ForStub's region: the patches plus 2 zones of 125 m texels,
        // zone 1; S0 P04c: the site build reads it by explicit float bilinear).
        internal const float MapTexelM = 125f;
        internal const float MapX0 = -StubI1.PatchSideM - 2f * MapTexelM, MapY0 = -0.5f * StubI1.PatchSideM - 2f * MapTexelM;
        internal const int MapNx = (int)((2f * StubI1.PatchSideM + 4f * MapTexelM) / MapTexelM);
        internal const int MapNy = (int)((StubI1.PatchSideM + 4f * MapTexelM) / MapTexelM);

        internal static SiteRecordMap RecordMap(StubI1 stub)
        {
            return SiteRecordMap.Paint(stub, stub.Sheet, Genus.Cu, MapX0, MapY0, MapTexelM, MapNx, MapNy, 1);
        }

        internal static CumulusField Field(StubI1 stub, uint seed = StubI1.Seed)
        {
            return new CumulusField(RecordMap(stub), stub.Sheet, CumulusPopulation.Standard, Table, seed);
        }

        private static string F(double v)
        {
            return v.ToString("0.######", CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------------ done-criterion 1: base transition (T0) on the stub

        // Height span between 10 % and 90 % of the mean density c_vol k at z_b + w_f, scanned upward from z_b - w_f.
        private static double BaseTransition(Func<float, float> density, float baseM, float wF)
        {
            float reference = density(baseM + wF);
            Assert.IsTrue(reference > 0f, "no cloud above the base");
            const int n = 4000;
            double z10 = double.NaN, z90 = double.NaN;
            double zPrev = baseM - wF, fPrev = density((float)zPrev);
            for (int i = 1; i <= n; i++)
            {
                double z = baseM - wF + 2.0 * wF * i / n;
                double f = density((float)z);
                if (double.IsNaN(z10) && f >= 0.1 * reference)
                    z10 = zPrev + (z - zPrev) * (0.1 * reference - fPrev) / Math.Max(f - fPrev, 1e-30);
                if (double.IsNaN(z90) && f >= 0.9 * reference)
                    z90 = zPrev + (z - zPrev) * (0.9 * reference - fPrev) / Math.Max(f - fPrev, 1e-30);
                zPrev = z;
                fPrev = f;
            }
            Assert.IsFalse(double.IsNaN(z10) || double.IsNaN(z90), "transition not found");
            return z90 - z10;
        }

        private static List<CumulusSite> ActiveSitesNear(CumulusField field, float x, float y, int count)
        {
            var list = new List<CumulusSite>();
            int cx = field.CellOf(x), cy = field.CellOf(y);
            for (int r = 0; list.Count < count && r < 50; r++)
            {
                for (int iy = cy - r; iy <= cy + r && list.Count < count; iy++)
                {
                    for (int ix = cx - r; ix <= cx + r && list.Count < count; ix++)
                    {
                        if (Math.Max(Math.Abs(ix - cx), Math.Abs(iy - cy)) != r)
                            continue;
                        CumulusSite s = field.Site(ix, iy);
                        if (s.Active)
                            list.Add(s);
                    }
                }
            }
            return list;
        }

        [TestMethod]
        public void TheCumulusBaseTransitionOnTheStubIsWithinTwoFootprints()
        {
            // w_f at the T0 views (P3-v4 2.0: w_lvl = 0.727 mrad x distance): a single Cu at 200 m and at 2 km, and a coarser 5.8 m (10 km
            // above a deck).
            float[] footprints = { 0.145f, 1.45f, 5.8f };
            var lines = new List<string>();
            foreach (VerticalScaleVariant variant in new[] { VerticalScaleVariant.WidthHorizontalSv30, VerticalScaleVariant.WidthVerticalSv35 })
            {
                StubI1 stub = Stub(variant);
                CumulusField field = Field(stub);
                List<CumulusSite> sites = ActiveSitesNear(field, -10000f, 0f, 5);
                Assert.AreEqual(5, sites.Count);
                foreach (CumulusSite s in sites)
                {
                    foreach (float wF in footprints)
                    {
                        CumulusSite site = s;
                        double t = BaseTransition(z =>
                        {
                            CoverageSample x = field.Sample(site.X, site.Y, z, wF, 0f, 0f, 1f);
                            return x.CVol * x.K;
                        }, site.BaseM, wF);
                        lines.Add(variant + " w_f " + F(wF) + " m: " + F(t / wF) + " w_f");
                        Assert.IsTrue(t <= 2.0 * wF, "T0: base 10-90 % transition " + F(t) + " m > 2 w_f = " + F(2 * wF) + " m");
                        Assert.IsTrue(t >= 0.75 * wF, "the box-filtered step gives 0.8 w_f; " + F(t / wF) + " w_f means another profile");
                    }
                }
                // The deck's base (same box-filtered step): informative, also within 2 w_f.
                ScDeck deck = stub.Deck;
                foreach (float wF in footprints)
                {
                    double t = BaseTransition(z => deck.FootprintCover(z, wF) * deck.Kappa, deck.BaseM, wF);
                    Assert.IsTrue(t <= 2.0 * wF);
                }
            }
            Console.WriteLine(string.Join(Environment.NewLine, lines.ToArray()));
        }

        // ------------------------------------------------------------------ done-criterion 2: realised cover over the patch

        private static double RealisedCuCover(StubI1 stub, CumulusField field, out int points)
        {
            float step = 0.5f * field.SpacingM;
            int nx = (int)Math.Floor(StubI1.PatchSideM / step), ny = nx;
            long covered = 0;
            points = 0;
            for (int j = 0; j < ny; j++)
            {
                float y = -0.5f * StubI1.PatchSideM + (j + 0.5f) * step;
                for (int i = 0; i < nx; i++)
                {
                    float x = -StubI1.PatchSideM + (i + 0.5f) * step;
                    points++;
                    if (field.ProjectionCovered(x, y))
                        covered++;
                }
            }
            return covered / (double)points;
        }

        [TestMethod]
        public void TheRealisedCumulusCoverOverThePatchIsWithinOnePercentOf03()
        {
            StubI1 stub30 = Stub(VerticalScaleVariant.WidthHorizontalSv30);
            CumulusField f30 = Field(stub30);
            int n30;
            double c30 = RealisedCuCover(stub30, f30, out n30);
            double sites30 = Math.Pow(StubI1.PatchSideM / f30.SpacingM, 2);

            StubI1 stub35 = Stub(VerticalScaleVariant.WidthVerticalSv35);
            CumulusField f35 = Field(stub35);
            int n35;
            double c35 = RealisedCuCover(stub35, f35, out n35);
            double sites35 = Math.Pow(StubI1.PatchSideM / f35.SpacingM, 2);

            Console.WriteLine("q(0.3) = " + F(Table.Probability(0.3f)) + ", table max cover " + F(Table.MaxCover) + " (" + Table.SamplePoints +
                              " points)");
            Console.WriteLine("s_v 3.0 W-h: realised " + F(c30) + " (" + n30 + " points, ~" + F(sites30) + " lattice sites, spacing " +
                              F(f30.SpacingM) + " m)");
            Console.WriteLine("s_v 3.5 W-v: realised " + F(c35) + " (" + n35 + " points, ~" + F(sites35) + " lattice sites, spacing " +
                              F(f35.SpacingM) + " m)");

            Assert.AreEqual(0.3, c30, 0.01, "realised Cu cover over the patch at the fixed base s_v 3.0");
            // W-v holds ~37 800 lattice sites, ~7 750 of them active: fewer than P3-v4 WP2's 18 900 clouds, so the binomial 3 sigma is
            // 3 sqrt(0.3 x 0.7 / 7 750) = 0.0156. A single realisation, informative only (the 3-sigma band over seeds is the generator's,
            // WP2/P16); the bound is that 3 sigma.
            Assert.AreEqual(0.3, c35, 0.0156, "realised Cu cover over the patch at s_v 3.5");
        }

        // ------------------------------------------------------------------ q table

        [TestMethod]
        public void TheQTableIsMonotoneAndSpansTheCovers()
        {
            ActivationTable t = Table;
            Assert.AreEqual(0f, t.Probability(0f));
            for (int i = 1; i <= ActivationTable.Steps; i++)
                Assert.IsTrue(t.Q[i] >= t.Q[i - 1], "q not monotone at node " + i);
            Assert.IsTrue(t.MaxCover > 0.7f && t.MaxCover < 0.95f, "max cover " + t.MaxCover);
            float q = t.Probability(0.3f);
            Assert.IsTrue(q > 0.1f && q < 0.6f, "q(0.3) " + q);
            Assert.AreEqual(1f, t.Probability(0.99f), "covers above MaxCover need every site");
        }

        // ------------------------------------------------------------------ site closed forms

        private static CumulusSite TestSite(Random rng)
        {
            float a = (float)(20 + 60 * rng.NextDouble());
            float b = a * (float)(0.6 + 0.4 * rng.NextDouble());
            float baseM = 150f, top = baseM + (float)(40 + 150 * rng.NextDouble());
            return CumulusSiteKernel.Make((float)(rng.NextDouble() * 10), (float)(rng.NextDouble() * 10), (float)(rng.NextDouble() * Math.PI), a, b,
                baseM, top, 0.156f, 0.1f, true);
        }

        [TestMethod]
        public void TheEllipseBoxCoverEqualsAFineGridCount()
        {
            var rng = new Random(3);
            double worst = 0;
            for (int n = 0; n < 200; n++)
            {
                CumulusSite s = TestSite(rng);
                float wF = (float)(1 + 120 * rng.NextDouble());
                float x = s.X + (float)((rng.NextDouble() * 2 - 1) * (s.SemiMajorM + wF));
                float y = s.Y + (float)((rng.NextDouble() * 2 - 1) * (s.SemiMajorM + wF));
                double closed = CumulusSiteKernel.ProjectedFootprintCover(s, x, y, wF);
                const int g = 400;
                int inside = 0;
                for (int j = 0; j < g; j++)
                {
                    for (int i = 0; i < g; i++)
                    {
                        float px = x - 0.5f * wF + (i + 0.5f) * wF / g, py = y - 0.5f * wF + (j + 0.5f) * wF / g;
                        if (CumulusSiteKernel.ProjectionContains(s, px, py))
                            inside++;
                    }
                }
                worst = Math.Max(worst, Math.Abs(closed - inside / (double)(g * g)));
            }
            Assert.IsTrue(worst < 0.003, "ellipse-box closed form vs 400^2 grid: worst " + worst);
        }

        [TestMethod]
        public void TheSiteColumnDepthAndVolumeEqualTheirNumericIntegrals()
        {
            var rng = new Random(5);
            for (int n = 0; n < 50; n++)
            {
                CumulusSite s = TestSite(rng);
                float wF = n % 3 == 0 ? 0f : (float)(0.1 + 20 * rng.NextDouble());
                float x = s.X + (float)((rng.NextDouble() * 2 - 1) * s.SemiMinorM * 0.9);
                float y = s.Y + (float)((rng.NextDouble() * 2 - 1) * s.SemiMinorM * 0.6);

                // Column: kappa x integral of the base step over the ellipsoid's chord.
                double r2 = CumulusSiteKernel.EllipseRadius2(x - s.X, y - s.Y, s.CosTheta, s.SinTheta, s.SemiMajorM, s.SemiMinorM);
                double numeric = 0;
                const int steps = 200000;
                double z0 = s.CentreM - s.SemiVerticalM, z1 = s.TopM, dz = (z1 - z0) / steps;
                for (int i = 0; i < steps; i++)
                {
                    double z = z0 + (i + 0.5) * dz;
                    double t = (z - s.CentreM) / s.SemiVerticalM;
                    if (r2 + t * t < 1.0)
                        numeric += s.Kappa * CumulusSiteKernel.BaseStep((float)z, s.BaseM, wF) * dz;
                }
                double closed = CumulusSiteKernel.ColumnDepth(s, x, y, wF);
                Assert.AreEqual(numeric, closed, 1e-4 * Math.Max(1, numeric), "column depth, site " + n);

                // Volume: pi a b kappa integral of B(z) (1 - ((z - z_c)/c)^2).
                double vNum = 0;
                for (int i = 0; i < steps; i++)
                {
                    double z = z0 + (i + 0.5) * dz;
                    double k = CumulusSiteKernel.CrossSectionScale(s, (float)z);
                    vNum += Math.PI * s.SemiMajorM * s.SemiMinorM * k * k * s.Kappa * CumulusSiteKernel.BaseStep((float)z, s.BaseM, wF) * dz;
                }
                Assert.AreEqual(vNum, CumulusSiteKernel.ExtinctionVolume(s, wF), 1e-4 * vNum, "extinction volume, site " + n);
            }

            // Through the centre with a sharp base: kappa x (top - base).
            var c0 = CumulusSiteKernel.Make(0, 0, 0, 40, 30, 155, 250, 0.156f, 0, true);
            Assert.AreEqual(0.156 * 95.0, CumulusSiteKernel.ColumnDepth(c0, 0, 0, 0), 1e-4);
        }

        [TestMethod]
        public void TheSiteVolumeEqualsADirectThreeDimensionalSum()
        {
            var s = CumulusSiteKernel.Make(0, 0, 0.4f, 40, 30, 155, 250, 0.156f, 0, true);
            const int g = 160;
            double sum = 0;
            float lo = s.CentreM - s.SemiVerticalM;
            double cell = 80.0 / g * (80.0 / g) * ((s.TopM - lo) / g);
            for (int k = 0; k < g; k++)
            {
                float z = lo + (k + 0.5f) * (s.TopM - lo) / g;
                for (int j = 0; j < g; j++)
                {
                    for (int i = 0; i < g; i++)
                    {
                        float x = -40f + (i + 0.5f) * 80f / g, y = -40f + (j + 0.5f) * 80f / g;
                        if (CumulusSiteKernel.FootprintCover(s, x, y, z, 0f) > 0f)
                            sum += s.Kappa * cell;
                    }
                }
            }
            double closed = CumulusSiteKernel.ExtinctionVolume(s, 0f);
            Assert.AreEqual(closed, sum, 0.005 * closed);
        }

        [TestMethod]
        public void ThePerimeterEqualsAFinePolyline()
        {
            var s = CumulusSiteKernel.Make(0, 0, 0, 47.4f, 37.9f, 0, 100, 0.1f, 0, true);
            const int n = 200000;
            double p = 0;
            for (int i = 0; i < n; i++)
            {
                double t0 = 2 * Math.PI * i / n, t1 = 2 * Math.PI * (i + 1) / n;
                p += Math.Sqrt(Math.Pow(s.SemiMajorM * (Math.Cos(t1) - Math.Cos(t0)), 2) + Math.Pow(s.SemiMinorM * (Math.Sin(t1) - Math.Sin(t0)), 2));
            }
            Assert.AreEqual(p, CumulusSiteKernel.Perimeter(s), 1e-7 * p);
        }

        [TestMethod]
        public void TheFieldSampleInsideASiteIsTheGenusMaterial()
        {
            StubI1 stub = Stub(VerticalScaleVariant.WidthHorizontalSv30);
            CumulusField field = Field(stub);
            CumulusSite s = ActiveSitesNear(field, -10000f, 0f, 1)[0];
            CoverageSample x = field.Sample(s.X, s.Y, s.CentreM, 0.5f, 0f, 0f, 1f);
            Assert.AreEqual(1f, x.CVol, 1e-6f);
            // k = the cover-weighted mean kappa (S0 P04c); one record, so the sites' kappa, to float rounding of the mean.
            Assert.AreEqual(s.Kappa, x.K, 1e-6f * s.Kappa);
            Assert.AreEqual(0f, x.R);
            Assert.AreEqual(2f * s.SemiVerticalM, x.LPar, 1e-3f, "vertical chord through the centre");
            Assert.AreEqual(1f, x.Omega0);
            // Above the top and below the base ramp nothing.
            Assert.AreEqual(0f, field.Sample(s.X, s.Y, s.TopM + 1f, 0.5f, 0, 0, 1).CVol);
            Assert.AreEqual(0f, field.Sample(s.X, s.Y, s.BaseM - 1f, 0.5f, 0, 0, 1).CVol);
            // Outside the Cu patch no site is active.
            for (int iy = -20; iy < 20; iy++)
            {
                for (int ix = field.CellOf(2000f); ix < field.CellOf(8000f); ix++)
                    Assert.IsFalse(field.Site(ix, iy).Active, "a Cu site in the deck patch");
            }
        }

        // ------------------------------------------------------------------ union rules

        [TestMethod]
        public void TheUnionRulesHaveTheirLimits()
        {
            Assert.AreEqual(0.65f, CoverUnion.RandomOverlap(0.3f, 0.5f), 1e-6f);
            float lv = 666.7f;
            var touching = new List<CoverLayer> { new CoverLayer(0.3f, 0, 100), new CoverLayer(0.6f, 100, 200) };
            Assert.AreEqual(0.6f, CoverUnion.ExponentialRandom(touching, lv), 1e-6f, "touching layers overlap maximally");
            var far = new List<CoverLayer> { new CoverLayer(0.3f, 0, 100), new CoverLayer(0.6f, 1e6f, 1e6f + 100) };
            Assert.AreEqual(0.72f, CoverUnion.ExponentialRandom(far, lv), 1e-6f, "far layers overlap randomly");
            float gap = 300f, alpha = (float)Math.Exp(-gap / lv);
            var mid = new List<CoverLayer> { new CoverLayer(0.6f, 400, 500), new CoverLayer(0.3f, 0, 100) };
            Assert.AreEqual(alpha * 0.6f + (1 - alpha) * 0.72f, CoverUnion.ExponentialRandom(mid, lv), 1e-6f, "exponential-random, any input order");
            Assert.AreEqual(0f, CoverUnion.ExponentialRandom(new List<CoverLayer>(), lv));
        }

        [TestMethod]
        public void TheGenusUnionEqualsAMarchThroughOpaqueLayers()
        {
            var rng = new Random(11);
            float lv = 2000f / 3f;
            for (int n = 0; n < 300; n++)
            {
                int count = 1 + rng.Next(4);
                var layers = new List<CoverLayer>();
                float z = 0f;
                for (int i = 0; i < count; i++)
                {
                    z += (float)(rng.NextDouble() < 0.3 ? 0 : 3000 * rng.NextDouble());
                    float depth = (float)(10 + 300 * rng.NextDouble());
                    layers.Add(new CoverLayer((float)rng.NextDouble(), z, z + depth));
                    z += depth;
                }
                float union = CoverUnion.ExponentialRandom(layers, lv);

                // The library's Step(): one step per layer, c_vol = layer cover (Delta / L_par -> 0), opaque (k Delta = 1e4).
                CoverageMarchState st = CoverageMarchState.Start();
                for (int i = 0; i < count; i++)
                {
                    float alpha = i == 0 ? 1f : CoverUnion.Alpha(layers[i - 1], layers[i], lv);
                    var sample = new CoverageSample { CVol = layers[i].Cover, K = 1e4f, R = 0f, LPar = 1e30f, Omega0 = 1f };
                    CoverageMarch.Step(ref st, sample, 1f, alpha, MarchRgb.Grey(0f), ContinuousMedia.None);
                }
                Assert.AreEqual(1f - CoverageMarch.ExpectedTransmittance(st), union, 1e-6f, "case " + n);
            }
        }

        // ------------------------------------------------------------------ deck closed forms

        [TestMethod]
        public void TheDeckClosedFormsEqualTheirNumericIntegrals()
        {
            var deck = new ScDeck(230f, 333.3f, 0.8f, 0.1035f);
            foreach (float wF in new[] { 0f, 0.1f, 5f, 50f, 500f })
            {
                double numeric = 0;
                const int steps = 400000;
                double z0 = deck.BaseM - Math.Max(wF, 1f), z1 = deck.TopM + Math.Max(wF, 1f), dz = (z1 - z0) / steps;
                for (int i = 0; i < steps; i++)
                    numeric += deck.FootprintCover((float)(z0 + (i + 0.5) * dz), wF) * deck.Kappa * dz;
                Assert.AreEqual(deck.ColumnTotalClosedForm(), numeric, 2e-4 * numeric, "column total at w_f " + wF);
            }

            // Partial column between two heights: m1 = c kappa overlap, m2 = c (kappa overlap)^2.
            ColumnValues v = deck.Column(250f, 300f);
            Assert.AreEqual(0.8f, v.CCol);
            Assert.AreEqual(0.8f * 0.1035f * 50f, v.M1, 1e-4f);
            Assert.AreEqual(0.8f * (float)Math.Pow(0.1035 * 50, 2), v.M2, 1e-3f);
            Assert.AreEqual(250f, v.BaseM);
            Assert.AreEqual(300f, v.TopM);
            Assert.AreEqual(0f, deck.Column(400f, 500f).CCol);

            // Slant path up from below the deck at mu 0.5: twice the vertical depth.
            ColumnValues sp = deck.SlantPathUp(0f, 0.5f);
            Assert.AreEqual(2f * 0.8f * deck.Tau, sp.M1, 1e-4f);
        }

        [TestMethod]
        public void TheDeckTransmittanceEqualsTheMarchLibrary()
        {
            foreach (float cover in new[] { 1f, 0.6f })
            {
                var deck = new ScDeck(230f, 333.3f, cover, 0.1035f);
                CoverageMarchState st = CoverageMarchState.Start();
                const float delta = 0.25f;
                for (float z = 200f; z < 360f; z += delta)
                {
                    float c = deck.FootprintCover(z + 0.5f * delta, 0f);
                    var sample = new CoverageSample { CVol = c, K = deck.Kappa, R = 0f, LPar = 1e9f, Omega0 = 1f };
                    CoverageMarch.Step(ref st, sample, delta, 1f, MarchRgb.Grey(0f), ContinuousMedia.None);
                }
                float closed = ScDeck.ExpectedTransmittance(deck.Column(0f, 1000f));
                Assert.AreEqual(closed, CoverageMarch.ExpectedTransmittance(st), 2e-4f, "cover " + cover);
            }
        }

        // ------------------------------------------------------------------ scale: s_v switch, extinction, widths, phase

        [TestMethod]
        public void TheSvSwitchMovesTheStubHeightsByThreeOverThreeAndAHalf()
        {
            StubI1 a = Stub(VerticalScaleVariant.WidthHorizontalSv30), b = Stub(VerticalScaleVariant.WidthVerticalSv35);
            double r = 3.5 / 3.0;
            Assert.AreEqual(r, a.Cu.BaseM / b.Cu.BaseM, 1e-6);
            Assert.AreEqual(r, a.Cu.TopM / b.Cu.TopM, 1e-6);
            Assert.AreEqual(r, a.Sc.BaseM / b.Sc.BaseM, 1e-6);
            Assert.AreEqual(r, a.Sc.TopM / b.Sc.TopM, 1e-6);
            Assert.AreEqual(466.0 / 3.0, a.Cu.BaseM, 1e-3);
            Assert.AreEqual(690.0 / 3.0, a.Sc.BaseM, 1e-3);
            Assert.AreEqual(1000.0 / 3.0, a.Sc.TopM, 1e-3);
            Assert.AreEqual((466.0 + 568.0) / 3.0, a.Cu.TopM, 1e-3);

            // Extinction x s_v (E-a), so the vertical optical depth stays: deck tau = tau_E on both.
            Assert.AreEqual(3.0 / 3.5, a.Deck.Kappa / b.Deck.Kappa, 1e-5);
            Assert.AreEqual(a.Sc.TauE, a.Deck.Tau, 1e-3f);
            Assert.AreEqual(b.Sc.TauE, b.Deck.Tau, 1e-3f);
            // WP3A-SOURCES 4 prints 0.0345 and 0.0520 (the latter cut, 1.32 / 25.36 = 0.05205).
            Assert.AreEqual(0.0345, CloudMaterial.StratocumulusRefPerM, 5e-5);
            Assert.AreEqual(0.0520, CloudMaterial.CumulusMaritimeRefPerM, 1e-4);
            Assert.AreEqual(0.0345 * 3.0, a.Deck.Kappa, 2e-4);
            Assert.AreEqual(10.70, a.Sc.TauE, 0.01);

            // Cu kappa through the field: sigma_ref x s_v. Since S0 P04c the site's kappa is the record map's (half-rounded as the GPU
            // reads it): 0.156 and 0.182 lie in [0.125, 0.25), half ulp 2^-13, so within 2^-14 = 6.1e-5.
            CumulusSite sa = ActiveSitesNear(Field(a), -10000f, 0f, 1)[0], sb = ActiveSitesNear(Field(b), -10000f, 0f, 1)[0];
            Assert.AreEqual(CloudMaterial.CumulusMaritimeRefPerM * 3.0, sa.Kappa, 6.2e-5);
            Assert.AreEqual(CloudMaterial.CumulusMaritimeRefPerM * 3.5, sb.Kappa, 6.2e-5);

            // Widths: W-h / s_h, W-v / s_v (C10); the lattice spacing follows the single-cloud width.
            CumulusPopulation p = CumulusPopulation.Standard;
            Assert.AreEqual(450.0 / a.Sheet.Sh, p.TypicalDiameterM(a.Sheet), 1e-3);
            Assert.AreEqual(450.0 / 3.5, p.TypicalDiameterM(b.Sheet), 1e-3);
            Assert.AreEqual(0.8 * 450.0 / a.Sheet.Sh, Field(a).SpacingM, 1e-3);

            // L_v reference-equivalent: body / s_v.
            Assert.AreEqual(r, CoverUnion.DecorrelationLengthM(a.Sheet) / CoverUnion.DecorrelationLengthM(b.Sheet), 1e-6);
        }

        [TestMethod]
        public void ThePhaseAtTheStubHeightsComesFromTheReferenceColumnAndIsLiquid()
        {
            foreach (VerticalScaleVariant v in new[] { VerticalScaleVariant.WidthHorizontalSv30, VerticalScaleVariant.WidthVerticalSv35 })
            {
                StubI1 s = Stub(v);
                var body = new BodyColumn(PlaceColumn(), s.Sheet);
                Assert.IsTrue(body.FreezingLevelM > s.Cu.TopM && body.FreezingLevelM > s.Sc.TopM, "0 C at " + body.FreezingLevelM + " m");
                Assert.AreEqual(CloudPhase.Liquid, body.PhaseAt(s.Cu.TopM));
                Assert.AreEqual(CloudPhase.Liquid, body.PhaseAt(s.Sc.TopM));
            }
            // A column cold enough to freeze at the stub heights refuses the liquid stub.
            Assert.ThrowsException<InvalidOperationException>(() => StubI1.Paint(Home(VerticalScaleVariant.WidthHorizontalSv30),
                ReferenceColumn.ForSurfaceTemperature(250.0)));
        }

        // ------------------------------------------------------------------ stub label, place, total cover

        [TestMethod]
        public void TheStubIsLabelledStubEverywhere()
        {
            StubI1 s = Stub(VerticalScaleVariant.WidthHorizontalSv30);
            Assert.AreEqual("stub", StubI1.Label);
            Assert.IsTrue(s.IsStub);
            Assert.AreEqual(WeatherStateSource.PaintedStub, s.Source);
            Assert.IsTrue(s.ViewData.StartsWith("stub I1"), s.ViewData);
            StringAssert.Contains(s.ViewData, "never acceptance/T1/T0/M2");
            foreach (WeatherTexel t in new[] { s.At(-5000, 0), s.At(5000, 0), s.At(50000, 0) })
            {
                Assert.IsTrue(t.IsStub);
                Assert.AreEqual(WeatherStateSource.PaintedStub, t.Source);
                Assert.ThrowsException<InvalidOperationException>(() => t.RequireGenerator("a T0 verdict"));
            }
            new WeatherTexel(WeatherStateSource.Generator).RequireGenerator("a T0 verdict");
            // Fail-closed: the enum's default is Unknown, rejected like a stub.
            Assert.AreEqual(WeatherStateSource.Unknown, default(WeatherStateSource));
            Assert.ThrowsException<InvalidOperationException>(() => new WeatherTexel(default(WeatherStateSource)).RequireGenerator("M2"));
        }

        [TestMethod]
        public void AnEllipseWhollyInsideTheBoxGivesItsAreaFraction()
        {
            var rng = new Random(17);
            for (int n = 0; n < 200; n++)
            {
                CumulusSite s = TestSite(rng);
                float wF = 2.5f * s.SemiMajorM + (float)(200 * rng.NextDouble());
                float slack = 0.5f * wF - s.SemiMajorM;
                float x = s.X + (float)((rng.NextDouble() * 2 - 1) * slack), y = s.Y + (float)((rng.NextDouble() * 2 - 1) * slack);
                double expected = Math.PI * s.SemiMajorM * s.SemiMinorM / (wF * (double)wF);
                Assert.AreEqual(expected, CumulusSiteKernel.ProjectedFootprintCover(s, x, y, wF), 1e-6 * Math.Max(1, expected), "case " + n);
            }
            // Box just around the ellipse's bounding box (still contained) and just inside it (full path) agree to float rounding.
            var e = CumulusSiteKernel.Make(0, 0, 0.7f, 40, 25, 0, 100, 0.1f, 0, true);
            float ex = (float)Math.Sqrt(Math.Pow(40 * Math.Cos(0.7), 2) + Math.Pow(25 * Math.Sin(0.7), 2));
            float ey = (float)Math.Sqrt(Math.Pow(40 * Math.Sin(0.7), 2) + Math.Pow(25 * Math.Cos(0.7), 2));
            float w = 2f * Math.Max(ex, ey);
            float inside = CumulusSiteKernel.ProjectedFootprintCover(e, 0, 0, w * 1.0001f);
            float straddle = CumulusSiteKernel.ProjectedFootprintCover(e, 0, 0, w * 0.9999f);
            Assert.AreEqual(inside, straddle, 1e-3f);
        }

        [TestMethod]
        public void TheExactScanSkipsChangeNoSample()
        {
            // Reference: every site of a wide cell range built in full, FootprintCover with the shared base step, as before fix round 1.
            StubI1 stub = Stub(VerticalScaleVariant.WidthHorizontalSv30);
            CumulusField field = Field(stub);
            var rng = new Random(23);
            for (int n = 0; n < 300; n++)
            {
                float x = (float)(-19000 + 18000 * rng.NextDouble()), y = (float)(-9000 + 18000 * rng.NextDouble());
                float z = stub.Cu.BaseM + (float)((rng.NextDouble() * 1.2 - 0.1) * stub.Cu.DepthM);
                float wF = n % 4 == 0 ? 73f : (float)(0.1 + 10 * rng.NextDouble());
                int cx = field.CellOf(x), cy = field.CellOf(y), r = 4 + (int)(wF / field.SpacingM);
                float clear = 1f, bMax = 0f;
                for (int iy = cy - r; iy <= cy + r; iy++)
                {
                    for (int ix = cx - r; ix <= cx + r; ix++)
                    {
                        CumulusSite s = field.Site(ix, iy);
                        if (!s.Active)
                            continue;
                        float b = CumulusSiteKernel.BaseStep(z, s.BaseM, wF);
                        float lat = b > 0f ? CumulusSiteKernel.LateralCover(s, x, y, z, wF) : 0f;
                        if (lat <= 0f)
                            continue;
                        bMax = Math.Max(bMax, b);
                        clear *= 1f - lat;
                    }
                }
                Assert.AreEqual(bMax * (1f - clear), field.Sample(x, y, z, wF, 0, 0, 1).CVol, 1e-6f, "sample " + n);
            }
        }

        [TestMethod]
        public void TheStubPlaceIsFiftyKilometresDueEastOfThePad()
        {
            double d = StubPlace.DistanceBetweenM(StubPlace.PadLatitudeDeg, StubPlace.PadLongitudeDeg, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg,
                StubPlace.HomeRadiusM);
            Assert.AreEqual(50000.0, d, 1e-6);
            Assert.AreEqual(-0.096870, StubPlace.LatitudeDeg, 1e-5);
            Assert.AreEqual(-69.783025, StubPlace.LongitudeDeg, 1e-5);
            StringAssert.Contains(StubPlace.ViewDataLine, "lat " + StubPlace.LatitudeDeg.ToString("0.000000", CultureInfo.InvariantCulture));
            StringAssert.Contains(StubPlace.ViewDataLine, "lon " + StubPlace.LongitudeDeg.ToString("0.000000", CultureInfo.InvariantCulture));
            double x, y, lat, lon;
            StubPlace.ToLocal(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg + 0.1, out x, out y);
            StubPlace.FromLocal(x, y, out lat, out lon);
            Assert.AreEqual(StubPlace.LongitudeDeg + 0.1, lon, 1e-9);
            Assert.AreEqual(StubPlace.LatitudeDeg, lat, 1e-9);
            Console.WriteLine(StubPlace.ViewDataLine);
        }

        [TestMethod]
        public void TheStubTexelsCarryTheGenusRecordsAndTheUnionCover()
        {
            StubI1 s = Stub(VerticalScaleVariant.WidthHorizontalSv30);
            WeatherTexel cu = s.At(-5000, 1000), deck = s.At(5000, 1000), clear = s.At(-25000, 0);
            Assert.AreEqual(0.3f, cu[Genus.Cu].Amount);
            Assert.AreEqual(0f, cu[Genus.Sc].Amount);
            Assert.AreEqual(0.3f, cu.TotalCover, 1e-6f);
            Assert.AreEqual(1f, deck[Genus.Sc].Amount);
            Assert.AreEqual(1f, deck.TotalCover, 1e-6f);
            Assert.AreEqual(0f, clear.TotalCover);
            Assert.AreEqual(0f, cu.HEffM);
            Assert.AreEqual(s.Sc.TopM, deck.BoundaryLayerDepthM, 1e-3f);
        }

        [TestMethod]
        public void SitesAreDeterministicFunctionsOfSeedAndCell()
        {
            CumulusPopulation p = CumulusPopulation.Standard;
            UnitSite a = p.Site(1, 1, 0, -3, 7), b = p.Site(1, 1, 0, -3, 7), c = p.Site(2, 1, 0, -3, 7);
            Assert.AreEqual(a.X, b.X);
            Assert.AreEqual(a.Rank, b.Rank);
            Assert.AreNotEqual(a.Rank, c.Rank);
            Assert.IsTrue(a.X >= -3f && a.X < -2f && a.Y >= 7f && a.Y < 8f);
            Assert.IsTrue(a.Size >= CumulusPopulation.SizeMin && a.Size <= CumulusPopulation.SizeMax);
            // lowbias32 reference value (Wellons): hash(0) = 0, hash(1) != 1.
            Assert.AreEqual(0U, SiteHash.Mix(0U));
            Assert.AreNotEqual(1U, SiteHash.Mix(1U));
        }
    }
}
