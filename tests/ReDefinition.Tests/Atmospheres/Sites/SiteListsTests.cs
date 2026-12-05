using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.Sites
{
    // S0 package P04c (DECISIONS D3-P04b): the active-site lists' CPU twin against the brute-force scan, the order-independent kappa, the
    // record by explicit float bilinear (and how it changes the realisation against P03's point record), the seed's uint path and the head
    // layout. The GPU build vs this twin is the player's check (S0FieldQueryCostScene, p04c.parity.*).
    [TestClass]
    public class SiteListsTests
    {
        private static StubI1 stub;
        private static CumulusField field;
        private static SiteLists lists;

        private static StubI1 Stub
        {
            get { return stub ?? (stub = SitesAndStubI1Tests.Stub(VerticalScaleVariant.WidthHorizontalSv30)); }
        }

        private static CumulusField Field
        {
            get { return field ?? (field = SitesAndStubI1Tests.Field(Stub)); }
        }

        // Lists over the west half of the Cu patch and the patch edges around it (x -21..-9 km, y -11..+1 km).
        private static SiteLists Lists
        {
            get
            {
                if (lists == null)
                    lists = SiteLists.Build(Field, SiteListLayout.Covering(-21000f, -11000f, -9000f, 1000f, Field.SpacingM));
                return lists;
            }
        }

        private static string F(double v)
        {
            return v.ToString("0.########", CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------------ twin lists = brute-force scan

        [TestMethod]
        public void TheTwinListsGiveTheBruteForceScanSiteSetAndValues()
        {
            SiteLists l = Lists;
            var rng = new Random(29);
            int samples = 0, contributing = 0, multi = 0;
            double worstC = 0, worstK = 0, worstL = 0;
            for (int n = 0; n < 20000; n++)
            {
                // Interior points, the patch's west and south edges, footprints 1 cm - 73 m (near to orbit nadir), heights over the layer.
                float x = (float)(-20500 + 11000 * rng.NextDouble()), y = (float)(-10500 + 11000 * rng.NextDouble());
                if (n % 5 == 0) x = (float)(-20000 + 300 * (rng.NextDouble() - 0.5));
                if (n % 5 == 1) y = (float)(-10000 + 300 * (rng.NextDouble() - 0.5));
                float z = Stub.Cu.BaseM + (float)((rng.NextDouble() * 1.2 - 0.1) * Stub.Cu.DepthM);
                float wF = (float)Math.Exp(Math.Log(0.01) + rng.NextDouble() * Math.Log(7300.0));
                float dx = (float)(rng.NextDouble() - 0.5), dy = (float)(rng.NextDouble() - 0.5), dz = -1f;
                float norm = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                dx /= norm;
                dy /= norm;
                dz /= norm;
                var scanSet = new List<long>();
                var listSet = new List<long>();
                CoverageSample a = Field.Sample(x, y, z, wF, dx, dy, dz, scanSet);
                CoverageSample b = l.Sample(x, y, z, wF, dx, dy, dz, listSet);
                samples++;
                Assert.AreEqual(listSet.Count, new HashSet<long>(listSet).Count, "a site evaluated twice, sample " + n);
                scanSet.Sort();
                listSet.Sort();
                CollectionAssert.AreEqual(scanSet, listSet, "site set, sample " + n + " at " + x + ", " + y + ", w_f " + wF);
                if (scanSet.Count > 0) contributing++;
                if (scanSet.Count > 1) multi++;
                // Same sites, other order: the union product and the weighted sums agree to float rounding.
                worstC = Math.Max(worstC, Math.Abs(a.CVol - b.CVol));
                worstK = Math.Max(worstK, Math.Abs(a.K - b.K) / Math.Max(1e-6, a.K));
                worstL = Math.Max(worstL, Math.Abs(a.LPar - b.LPar) / Math.Max(1e-3, a.LPar));
            }
            Console.WriteLine("samples " + samples + ", with sites " + contributing + ", with >= 2 sites " + multi + "; max |dc| " + F(worstC) +
                              ", max rel dk " + F(worstK) + ", max rel dL " + F(worstL) + "; lists: active " + l.ActiveSites + ", entries " +
                              l.Entries.Length + ", cells " + l.Layout.ListCells + ", max per cell " + l.MaxPerCell);
            Assert.IsTrue(contributing > 2000 && multi > 400, "the sample must hit sites and overlaps");
            Assert.IsTrue(worstC < 1e-5 && worstK < 1e-5 && worstL < 1e-5);
        }

        [TestMethod]
        public void TheHeadsAreExclusiveOffsetsAndEveryActiveSiteIsListedInEveryCellItsBoxTouches()
        {
            SiteLists l = Lists;
            SiteListLayout g = l.Layout;
            Assert.AreEqual(g.ListCells + 1, l.Heads.Length);
            Assert.AreEqual(0u, l.Heads[0]);
            Assert.AreEqual((uint)l.Entries.Length, l.Heads[g.ListCells]);
            for (int t = 0; t < g.ListCells; t++)
                Assert.IsTrue(l.Heads[t + 1] >= l.Heads[t]);
            // Count the cells per active candidate site from the boxes and compare with the entries.
            long expected = 0;
            for (int c = 0; c < g.CandidateCells; c++)
            {
                if (!l.Active[c])
                    continue;
                int x0 = Math.Max(l.Boxes[c * 4], g.ListX0), x1 = Math.Min(l.Boxes[c * 4 + 2], g.ListX0 + g.ListNx - 1);
                int y0 = Math.Max(l.Boxes[c * 4 + 1], g.ListY0), y1 = Math.Min(l.Boxes[c * 4 + 3], g.ListY0 + g.ListNy - 1);
                if (x1 >= x0 && y1 >= y0)
                    expected += (long)(x1 - x0 + 1) * (y1 - y0 + 1);
            }
            Assert.AreEqual(expected, l.Entries.Length);
        }

        // ------------------------------------------------------------------ kappa order-independent

        // A dense synthetic record (every site active) whose kappa changes from texel to texel, so overlapping sites differ in kappa.
        private static SiteLists KappaRampLists(out CumulusField f)
        {
            const float texel = 30f;
            const int nx = 80, ny = 80;
            var rgba = new float[nx * ny * 4];
            var rng = new Random(31);
            for (int t = 0; t < nx * ny; t++)
            {
                rgba[t * 4] = 1f;
                rgba[t * 4 + 1] = 150f;
                rgba[t * 4 + 2] = 340f;
                rgba[t * 4 + 3] = (float)(0.05 + 0.3 * rng.NextDouble());
            }
            var map = new SiteRecordMap(rgba, 0f, 0f, texel, nx, ny);
            f = new CumulusField(map, Stub.Sheet, CumulusPopulation.Standard, SitesAndStubI1Tests.Table, StubI1.Seed);
            return SiteLists.Build(f, SiteListLayout.Covering(300f, 300f, 2100f, 2100f, f.SpacingM));
        }

        [TestMethod]
        public void TheSampleKappaIsTheCoverWeightedMeanAndIndependentOfTheOrder()
        {
            CumulusField f;
            SiteLists l = KappaRampLists(out f);
            // The same entries with every cell's list reversed.
            var reversed = (CloudSiteEntry[])l.Entries.Clone();
            for (int t = 0; t < l.Layout.ListCells; t++)
                Array.Reverse(reversed, (int)l.Heads[t], (int)(l.Heads[t + 1] - l.Heads[t]));
            var rng = new Random(37);
            int overlaps = 0, lastDiffers = 0;
            double worst = 0, worstFormula = 0;
            for (int n = 0; n < 4000; n++)
            {
                float x = (float)(600 + 1200 * rng.NextDouble()), y = (float)(600 + 1200 * rng.NextDouble());
                float z = 150f + (float)(190 * rng.NextDouble());
                float wF = (float)Math.Exp(Math.Log(0.05) + rng.NextDouble() * Math.Log(1000.0));
                CoverageSample a = l.Sample(x, y, z, wF, 0f, 0f, -1f);
                CoverageSample b = l.Sample(reversed, x, y, z, wF, 0f, 0f, -1f);
                worst = Math.Max(worst, Math.Abs(a.K - b.K) / Math.Max(1e-6, a.K));
                Assert.AreEqual(a.CVol, b.CVol, 1e-6f);

                // The formula directly over the contributing sites: sum(b lat kappa) / sum(b lat); and the old "last site" rule.
                double w = 0, wk = 0;
                var kappas = new List<float>();
                foreach (CloudSiteEntry e in UniqueEntries(l))
                {
                    // "Major" is the first axis (aspect < 1 makes it the shorter one): reject by the larger semi-axis.
                    float reach = Math.Max(e.Major, e.Minor) + wF;
                    if (Math.Abs(e.X - x) > reach || Math.Abs(e.Y - y) > reach)
                        continue;
                    CumulusSite s = SiteLists.SiteOf(e);
                    float bs = CumulusSiteKernel.BaseStep(z, s.BaseM, wF);
                    float lat = bs > 0f ? CumulusSiteKernel.LateralCover(s, x, y, z, wF) : 0f;
                    if (lat <= 0f)
                        continue;
                    w += bs * lat;
                    wk += bs * lat * s.Kappa;
                    kappas.Add(s.Kappa);
                }
                if (kappas.Count < 2)
                    continue;
                overlaps++;
                worstFormula = Math.Max(worstFormula, Math.Abs(a.K - wk / w) / (wk / w));
                if (Math.Abs(kappas[0] - kappas[kappas.Count - 1]) > 1e-6f)
                    lastDiffers++;
            }
            Console.WriteLine("samples with >= 2 sites " + overlaps + ", where the first and the last site differ in kappa (the old rule's " +
                              "order dependence) " + lastDiffers + "; max rel dk reversed " + F(worst) + ", vs the formula " + F(worstFormula));
            Assert.IsTrue(overlaps > 300 && lastDiffers > 300, "the test must see overlapping sites of different kappa");
            Assert.IsTrue(worst < 2e-6, "k depends on the list order");
            Assert.IsTrue(worstFormula < 2e-6, "k is not the cover-weighted mean");
        }

        private static List<CloudSiteEntry> uniqueCache;
        private static SiteLists uniqueOf;

        private static List<CloudSiteEntry> UniqueEntries(SiteLists l)
        {
            if (uniqueOf == l)
                return uniqueCache;
            var seen = new HashSet<long>();
            var r = new List<CloudSiteEntry>();
            foreach (CloudSiteEntry e in l.Entries)
                if (seen.Add(SiteLists.SiteId(e.X, e.Y)))
                    r.Add(e);
            uniqueOf = l;
            uniqueCache = r;
            return r;
        }

        // ------------------------------------------------------------------ realisation: explicit float bilinear vs P03's point record

        [TestMethod]
        public void TheBilinearRecordChangesActivationsOnlyAtThePatchEdgeAndThroughTheHalfRoundedAmount()
        {
            CumulusField f = Field;
            float a = f.SpacingM;
            ActivationTable table = SitesAndStubI1Tests.Table;
            float qOld = table.Probability(StubI1.CuAmount);
            float amountHalf = f.Records.Record(-10000f, 0f).Amount;
            float qNew = table.Probability(amountHalf);
            int x0 = f.CellOf(SitesAndStubI1Tests.MapX0), x1 = f.CellOf(SitesAndStubI1Tests.MapX0 + SitesAndStubI1Tests.MapNx * SitesAndStubI1Tests.MapTexelM);
            int y0 = f.CellOf(SitesAndStubI1Tests.MapY0), y1 = f.CellOf(SitesAndStubI1Tests.MapY0 + SitesAndStubI1Tests.MapNy * SitesAndStubI1Tests.MapTexelM);
            int cells = 0, activeOld = 0, activeNew = 0, flipsEdge = 0, flipsInterior = 0;
            float edgeBand = 0.5f * SitesAndStubI1Tests.MapTexelM + 1e-2f;
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    cells++;
                    uint key = SiteHash.Cell(StubI1.Seed, CumulusField.GroupCu, 0, ix, iy);
                    UnitSite u = CumulusPopulation.Head(key, ix, iy);
                    float cx = u.X * a, cy = u.Y * a;
                    // P03's twin: the stub's point record at the centre.
                    GenusRecord rec = Stub.At(cx, cy)[Genus.Cu];
                    bool old = rec.Amount > 0f && u.Rank < table.Probability(rec.Amount);
                    bool now = f.Site(ix, iy).Active;
                    if (old) activeOld++;
                    if (now) activeNew++;
                    if (old == now)
                        continue;
                    double edge = Math.Min(Math.Min(Math.Abs(cx + StubI1.PatchSideM), Math.Abs(cx)),
                        Math.Min(Math.Abs(cy + 0.5 * StubI1.PatchSideM), Math.Abs(cy - 0.5 * StubI1.PatchSideM)));
                    if (edge <= edgeBand)
                    {
                        flipsEdge++;
                    }
                    else
                    {
                        flipsInterior++;
                        Assert.IsTrue(StubI1.InCuPatch(cx, cy), "a flip outside the patch away from its edge");
                        Assert.IsTrue(u.Rank >= Math.Min(qOld, qNew) && u.Rank < Math.Max(qOld, qNew),
                            "an interior flip not explained by the half-rounded amount");
                    }
                }
            }
            Console.WriteLine("lattice cells " + cells + ", active P03 point record " + activeOld + ", active bilinear map " + activeNew +
                              "; flips within half a texel of the patch edge " + flipsEdge + ", interior flips (amount 0.3 -> half " +
                              F(amountHalf) + ", q " + F(qOld) + " -> " + F(qNew) + ") " + flipsInterior);
            Assert.IsTrue(flipsEdge + flipsInterior < 0.01 * activeOld, "more than 1 % of the active sites changed");
        }

        // ------------------------------------------------------------------ seed and head layout

        [TestMethod]
        public void TheSeedAndTheGridIntegersTravelAsBitsAndTheTestSeedIsOneAFloatChanges()
        {
            // The stub's seed is changed by a float conversion (+44, D3-P04b): the uint path must keep it.
            uint seed = StubI1.Seed;
            Assert.AreNotEqual(seed, (uint)(float)seed);
            Assert.AreEqual(44L, (long)(uint)(float)seed - seed);
            var layout = new SiteListLayout(-600, -300, 1200, 600, 33.96f);
            foreach (uint s in new[] { seed, 0xFFFFFFFFu, 0x7FC00001u, 0x00000001u, 0x80000000u })
            {
                uint[] p = layout.Params(s, 7u, 123456789u);
                Assert.AreEqual(s, p[SiteListLayout.ParamSeed]);
                Assert.AreEqual(7u, p[SiteListLayout.ParamPhase]);
                Assert.AreEqual(-602, unchecked((int)p[SiteListLayout.ParamCandX0]));
                Assert.AreEqual(-302, unchecked((int)p[SiteListLayout.ParamCandY0]));
                Assert.AreEqual(-600, unchecked((int)p[SiteListLayout.ParamListX0]));
                Assert.AreEqual(1204u, p[SiteListLayout.ParamCandNx]);
                Assert.AreEqual(123456789u, p[SiteListLayout.ParamCapacity]);
                Assert.AreEqual((uint)((1200 * 600 + 1 + 1023) / 1024), p[SiteListLayout.ParamBlocks]);
                // Through a byte buffer (what ComputeBuffer.SetData copies) and back: bit-identical.
                var bytes = new byte[p.Length * 4];
                Buffer.BlockCopy(p, 0, bytes, 0, bytes.Length);
                var back = new uint[p.Length];
                Buffer.BlockCopy(bytes, 0, back, 0, bytes.Length);
                CollectionAssert.AreEqual(p, back);
            }
            // A different seed gives another realisation in the twin (the seed reaches the hash).
            CumulusField other = SitesAndStubI1Tests.Field(Stub, (uint)(float)seed);
            int differ = 0;
            for (int ix = -500; ix < -400; ix++)
                if (other.Site(ix, 0).Active != Field.Site(ix, 0).Active)
                    differ++;
            Assert.IsTrue(differ > 10, "the float-rounded seed must change the realisation");
        }

        [TestMethod]
        public void TheHeadsHaveNo24BitOffsetCap()
        {
            // Heads are n + 1 uint offsets (count = difference): offsets above 2^24 are representable; the old offset << 8 | count was not.
            uint offset = (1u << 24) + 12345u, next = offset + 7u;
            var heads = new[] { offset, next };
            Assert.AreEqual(7u, heads[1] - heads[0]);
            Assert.AreNotEqual(offset, ((offset << 8) | 7u) >> 8, "the old packed layout loses offsets >= 2^24");
            // The layout refuses regions the float grid constant or one dispatch dimension cannot hold.
            Assert.ThrowsException<ArgumentException>(() => new SiteListLayout(1 << 24, 0, 10, 10, 34f));
            Assert.ThrowsException<ArgumentException>(() => new SiteListLayout(0, 0, 5000, 5000, 34f));
        }

        // ------------------------------------------------------------------ the explicit atan2 (P04c attempt 2)

        [TestMethod]
        public void TheExplicitAtan2IsAccurateOverThePlane()
        {
            var rng = new Random(41);
            double worstAbs = 0, worstRelSmall = 0;
            for (int n = 0; n < 2000000; n++)
            {
                double ang = (rng.NextDouble() * 2 - 1) * Math.PI, mag = Math.Exp(Math.Log(1e-6) + rng.NextDouble() * Math.Log(1e7));
                float y = (float)(mag * Math.Sin(ang)), x = (float)(mag * Math.Cos(ang));
                double exact = Math.Atan2(y, x), got = CumulusSiteKernel.Atan2(y, x);
                worstAbs = Math.Max(worstAbs, Math.Abs(got - exact));
                if (Math.Abs(exact) < 0.01 && exact != 0)
                    worstRelSmall = Math.Max(worstRelSmall, Math.Abs(got - exact) / Math.Abs(exact));
            }
            Console.WriteLine("explicit atan2: max abs error " + worstAbs.ToString("E3", CultureInfo.InvariantCulture) + " rad, max relative " +
                              "error below 0.01 rad " + worstRelSmall.ToString("E3", CultureInfo.InvariantCulture));
            Assert.IsTrue(worstAbs < 4e-7, "abs " + worstAbs);
            Assert.IsTrue(worstRelSmall < 3e-7, "rel " + worstRelSmall);
            Assert.AreEqual(0f, CumulusSiteKernel.Atan2(0f, 1f));
            Assert.AreEqual((float)Math.PI, CumulusSiteKernel.Atan2(0f, -1f));
            Assert.AreEqual((float)(Math.PI / 2), CumulusSiteKernel.Atan2(1f, 0f));
            Assert.AreEqual((float)(-Math.PI / 2), CumulusSiteKernel.Atan2(-1f, 0f));
        }

        // ------------------------------------------------------------------ dense cover

        [TestMethod]
        public void AtTheDensestStubCoverEveryInteriorSiteIsActive()
        {
            StubI1 dense = SitesAndStubI1Tests.Stub(VerticalScaleVariant.WidthHorizontalSv30, 1f);
            CumulusField f = SitesAndStubI1Tests.Field(dense);
            SiteLists l = SiteLists.Build(f, SiteListLayout.Covering(-12000f, -2000f, -8000f, 2000f, f.SpacingM));
            Assert.AreEqual(l.Layout.CandidateCells, l.ActiveSites, "q(1) = 1: every site active");
            double perCell = l.Entries.Length / (double)l.Layout.ListCells;
            Console.WriteLine("dense: entries per cell " + F(perCell) + ", max per cell " + l.MaxPerCell + ", list bytes per cell " +
                              F(l.ListBytes / (double)l.Layout.ListCells));
            Assert.IsTrue(perCell > 4 && perCell < 10, "entries per cell " + perCell);
        }
    }
}
