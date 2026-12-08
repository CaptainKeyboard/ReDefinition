using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 FS6 (8) THE DOME N: the footprint field, the billow volume and the far re-derivation (S0-PLAN FS6 items 8a-8d and FAR). The field is
    // the shared product field of DensityFieldSliceTests (DensityFieldSliceTests.Field).
    [TestClass]
    public class Fs6FieldTests
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static DensityFieldSlice Field { get { return DensityFieldSliceTests.Field; } }

        private static DensityFieldSlice fs5;

        // The knob fs5form's field (the FS5 N; its cover tables, without the g(C) and union calibrations, which do not change the form).
        internal static DensityFieldSlice Fs5Field
        {
            get
            {
                if (fs5 == null)
                {
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, VerticalScaleVariant.WidthHorizontalSv30);
                    double[] k =
                    {
                        240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                        305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
                    };
                    StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
                    fs5 = DensityFieldSlice.Build(stub, calibrateCover: false, calibrateUnion: false, configure: f => f.HeapProfileForm = true);
                }
                return fs5;
            }
        }

        // ------------------------------------------------------------------ gates (bars written before the run)

        // The shared normal quantile (Giles 2011 erfinv, single precision) against the double reference: |Phi(Phi^-1(f)) - f| via the double
        // quantile, |g_f - InverseNormal(f)| <= 2e-4 over f in [0.001, 0.999].
        [TestMethod]
        public void TheNormalQuantileMatchesTheDoubleReference()
        {
            double worst = 0;
            for (int i = 1; i < 1000; i++)
            {
                float f = i / 1000f;
                worst = Math.Max(worst, Math.Abs(FootprintField.NormalQuantile(f) - FootprintField.InverseNormal(f)));
            }
            Console.WriteLine("worst |g_f - Phi^-1(f)| " + worst.ToString("0.000000", CultureInfo.InvariantCulture));
            Assert.IsTrue(worst <= 2e-4, "Giles erfinv coefficients: worst " + worst);
        }

        // 8a: the footprint set {g < g_f} holds the map share at every footprint lod (expectation over 8 periods, 40 000 points): within 0.01
        // abs of f = 0.25 and 0.7 at w 0.1, 16, 128, 512 m.
        [TestMethod]
        public void TheFootprintSetHoldsTheMapShareAtEveryLod()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            var fp = new float[4];
            double worst = 0;
            foreach (float cover in new[] { 0.25f, 0.7f })
                foreach (float w in new[] { 0.1f, 16f, 128f, 512f })
                {
                    var r = new Random(3);
                    float gf = FootprintField.NormalQuantile(cover);
                    int inside = 0;
                    const int n = 40000;
                    for (int i = 0; i < n; i++)
                    {
                        f.FootAt(cu, (float)r.NextDouble() * 8f * f.Foot.PeriodM, (float)r.NextDouble() * 8f * f.Foot.PeriodM, w, fp);
                        if (fp[0] < gf) inside++;
                    }
                    double share = inside / (double)n;
                    Console.WriteLine("cover " + F(cover) + " w " + w + ": footprint share " + F(share));
                    worst = Math.Max(worst, Math.Abs(share - cover));
                }
            Assert.IsTrue(worst <= 0.01, "cover = map share by construction: worst " + worst);
        }

        // 6+: the cheap test is exact: wherever it skips the billow fetch, the full evaluation gives share 0 too (20 000 points in and
        // around the Cu and Sc layers at 0.1, 4 and 64 m).
        [TestMethod]
        public void TheCheapTestNeverDropsCloud()
        {
            DensityFieldSlice f = Field;
            var r = new Random(19);
            int checkedN = 0, wrong = 0;
            float clear;
            foreach (float w in new[] { 0.1f, 4f, 64f })
                for (int i = 0; i < 20000; i++)
                {
                    FieldType t = f.Types[r.Next(2)];
                    float x = t.Index == 0 ? -20000f + 20000f * (float)r.NextDouble() : 30000f + 20000f * (float)r.NextDouble();
                    float y = t.Index == 0 ? -20000f + 20000f * (float)r.NextDouble() : -12000f + 12000f * (float)r.NextDouble();
                    float z = t.BaseM - 10f + (t.TopM - t.BaseM + 20f) * (float)r.NextDouble();
                    float a = f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                    float b;
                    f.CheapTestOn = false;
                    try
                    {
                        b = f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                    }
                    finally
                    {
                        f.CheapTestOn = true;
                    }
                    checkedN++;
                    if (Math.Abs(a - b) > 1e-6f) wrong++;
                }
            Console.WriteLine("points " + checkedN + ", differing " + wrong);
            Assert.AreEqual(0, wrong);
        }

        // The top height of a column (the highest z with c > 0.5 on a 0.5 m scan through the layer; NaN if clear).
        private static float ColumnTop(DensityFieldSlice f, FieldType t, float x, float y)
        {
            float clear;
            for (float z = t.TopM; z >= t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM; z -= 0.5f)
                if (f.Sample(x, y, z, 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                    return z;
            return float.NaN;
        }

        // The share of cloudy columns whose top lies within 1 m of the most common top height (1 m bins), Cu at forced cover 0.3, near
        // footprint, 1500 columns; baseRelative: the top above the column's own region base (a plane parallel to the lumped base).
        private static double CommonPlaneShare(DensityFieldSlice f, bool baseRelative, out int cloudy)
        {
            FieldType cu = f.Types[0];
            f.ForcedCover = new[] { 0.3f, 0f };
            bool warp = f.Warp;
            f.Warp = false;   // the column's base read where FootAt reads
            var r = new Random(29);
            var hist = new Dictionary<int, int>();
            var tops = new List<float>();
            var fp = new float[4];
            try
            {
                for (int i = 0; i < 1500; i++)
                {
                    float x = -9000f + 6000f * (float)r.NextDouble(), y = -9000f + 6000f * (float)r.NextDouble();
                    float top = ColumnTop(f, cu, x, y);
                    if (float.IsNaN(top)) continue;
                    if (baseRelative)
                    {
                        f.FootAt(cu, x, y, 0.1f, fp);
                        top -= cu.BaseLumpM * Math.Max(-DensityFieldSlice.LumpClamp, Math.Min(DensityFieldSlice.LumpClamp, fp[3]));
                    }
                    tops.Add(top);
                    int bin = (int)Math.Floor(top);
                    hist[bin] = hist.TryGetValue(bin, out int c) ? c + 1 : 1;
                }
            }
            finally
            {
                f.ForcedCover = null;
                f.Warp = warp;
            }
            cloudy = tops.Count;
            int modeBin = 0, best = -1;
            foreach (var kv in hist)
                if (kv.Value > best)
                {
                    best = kv.Value;
                    modeBin = kv.Key;
                }
            float plane = modeBin + 0.5f;
            int near = 0;
            foreach (float t in tops) if (Math.Abs(t - plane) <= 1f) near++;
            return tops.Count > 0 ? near / (double)tops.Count : 0;
        }

        // NO HORIZONTAL PLANE (FS5-CHECK 4: flat-cut shelves): the share of cloudy columns whose top lies within 1 m of a common plane, in
        // absolute height and above the column's region base; bar <= 0.05 in both. The bar: tops spread over at least 0.3 of the layer
        // (TheFieldIsThreeDimensionalAndTheTopsSpread, 57 m on the Cu layer) put ~2 m / (57 m / 0.8) = 0.028 of the columns into a 2 m window
        // when spread evenly; 0.05 is that share less than twice. fs5form is printed for information (its planes stand at several heights,
        // which this metric does not catch).
        [TestMethod]
        public void TheDomeTopsShowNoCommonPlane()
        {
            int n6, n6b, n5;
            double s6 = CommonPlaneShare(Field, false, out n6), s6b = CommonPlaneShare(Field, true, out n6b), s5 = CommonPlaneShare(Fs5Field, false, out n5);
            Console.WriteLine("share of tops within 1 m of the common plane: dome N " + F(s6) + " absolute, " + F(s6b) + " above the region base (" + n6
                              + " cloudy columns); fs5form " + F(s5) + " (" + n5 + ")");
            Assert.IsTrue(n6 > 100, "enough cloudy columns");
            Assert.IsTrue(s6 <= 0.05 && s6b <= 0.05, "no common top plane: absolute " + s6 + ", base-relative " + s6b);
        }

        // The FS5 span test's intent, re-stated with absolute bars: over cloudy Cu columns the tops spread over at least 0.3 of the layer
        // (p10-p90 of z_rel; the bar of TheFieldIsThreeDimensionalAndTheTopsSpread) and at most 0.05 of the columns hold two or more
        // separate cloudy runs (stacked "pancakes": FS5 0.415). fs5form printed for information.
        [TestMethod]
        public void TheDomeTopsSpreadWithoutStackedRuns()
        {
            double[] d6 = DensityFieldSliceTests.ColumnShape(Field, Field.Types[0]), d5 = DensityFieldSliceTests.ColumnShape(Fs5Field, Fs5Field.Types[0]);
            Console.WriteLine("dome N: tops p10-p90 " + F(d6[0]) + ", bases " + F(d6[1]) + ", stacked-run share " + F(d6[2]) + "; fs5form: " + F(d5[0]) + ", "
                              + F(d5[1]) + ", " + F(d5[2]));
            Assert.IsTrue(d6[0] >= 0.3, "tops spread over >= 0.3 of the layer: " + d6[0]);
            Assert.IsTrue(d6[2] <= 0.05, "stacked runs <= 0.05: " + d6[2]);
        }

        // SIZE SPECTRUM of the footprint set (Cu, forced cover 0.3, one period at 4.7 m pixels, 2048 x 2048): the slope of n(D) (number per
        // diameter interval, log-log; D = 2 sqrt(A / pi) of 8-connected components) within -1.66 +- 0.35. Components touching the window's
        // border are left out (their size is cut); the fit range is the inside of the synthesis band, 2 lambda_min .. lambda_max / 4
        // (800 m .. 5 km reference): near the band's ends the set sizes follow the band cuts, not the law. 1.66: Wood and Field 2011 as cited
        // by the 11-19 CloudField.cs, for n(l) per unit l (that comment's equivalent n(A) ~ A^-1.33 implies the density form); the paper
        // was not re-read (403); the tolerance 0.35 is ours.
        [TestMethod]
        public void TheFootprintSizesFollowThePowerLaw()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            const int n = 2048;
            float px = f.Foot.PeriodM / n;
            var mask = new bool[n * n];
            var fp = new float[4];
            float gf = FootprintField.NormalQuantile(0.3f);
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    f.FootAt(cu, (i + 0.5f) * px, (j + 0.5f) * px, 0.1f, fp);
                    mask[j * n + i] = fp[0] < gf;
                }
            double wf = f.Foot.PeriodM / FootprintField.PeriodRefM;
            double dMin = 2.0 * FootprintField.LambdaMinRefM * wf, dMax = 0.25 * FootprintField.LambdaMaxRefM * wf;
            var sizes = new List<double>();
            var label = new bool[n * n];
            var stack = new Stack<int>();
            for (int k = 0; k < n * n; k++)
            {
                if (!mask[k] || label[k]) continue;
                int area = 0;
                bool border = false;
                label[k] = true;
                stack.Push(k);
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    int x = p % n, y = p / n;
                    area++;
                    if (x == 0 || y == 0 || x == n - 1 || y == n - 1) border = true;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                            int q = yy * n + xx;
                            if (mask[q] && !label[q])
                            {
                                label[q] = true;
                                stack.Push(q);
                            }
                        }
                }
                if (!border) sizes.Add(2.0 * Math.Sqrt(area / Math.PI) * px);
            }
            var lx = new List<double>();
            var ly = new List<double>();
            string hist = "";
            for (double lo = dMin; lo < dMax * 0.999; lo *= Math.Sqrt(2.0))
            {
                double hi = lo * Math.Sqrt(2.0);
                int c = 0;
                foreach (double d in sizes) if (d >= lo && d < hi) c++;
                hist += F(lo) + "-" + F(hi) + " m: " + c + "; ";
                if (c >= 5)
                {
                    lx.Add(Math.Log(Math.Sqrt(lo * hi)));
                    ly.Add(Math.Log(c / (hi - lo)));
                }
            }
            double mx = 0, my = 0;
            for (int i = 0; i < lx.Count; i++)
            {
                mx += lx[i] / lx.Count;
                my += ly[i] / lx.Count;
            }
            double sxy = 0, sxx = 0;
            for (int i = 0; i < lx.Count; i++)
            {
                sxy += (lx[i] - mx) * (ly[i] - my);
                sxx += (lx[i] - mx) * (lx[i] - mx);
            }
            double slope = sxx > 0 ? sxy / sxx : double.NaN;
            Console.WriteLine("components inside the window " + sizes.Count + "; fit " + F(dMin) + " .. " + F(dMax) + " m (" + lx.Count + " bins): " + hist);
            Console.WriteLine("n(D) slope " + F(slope) + " (target -1.66)");
            Assert.IsTrue(lx.Count >= 3, "enough bins");
            Assert.IsTrue(Math.Abs(slope + 1.66) <= 0.35, "size law: n(D) slope " + slope);
        }

        // MERGE: two footprint sets that touch become one dome. Gap pixels of Cu sets at cover 0.3 (outside, with inside pixels on two opposite
        // sides); the cover is raised until the gap pixel is inside (+0.01); then (a) the column over the neck holds cloud, (b) its top rises
        // further when the cover rises by 0.05 more, and (c) every column on the segment between the two sets' deepest points (the lowest g
        // along the neck's axis on each side, within 24 px) is cloudy: one set, one dome. The dome is tested without the billows (BillowAmp 0:
        // the billows are an additive displacement independent of the sets; they may carve a thin neck by themselves).
        [TestMethod]
        public void TwoTouchingSetsBecomeOneDome()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            const int n = 256, Reach = 24;
            float px = f.Foot.TexelM;
            float x0 = 1234f, y0 = 2345f;
            var g = new float[n * n];
            var fp = new float[4];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    f.FootAt(cu, x0 + i * px, y0 + j * px, 0.1f, fp);
                    g[j * n + i] = fp[0];
                }
            float gf = FootprintField.NormalQuantile(0.3f);
            float amp = cu.BillowAmp;
            float[] threshold = cu.ThresholdCover;
            bool warp = f.Warp;
            int tested = 0, ok = 0;
            try
            {
                f.Warp = false;   // the samples read the footprint at the same position as FootAt
                cu.BillowAmp = 0f;
                cu.ThresholdCover = null;   // the threshold at the map cover itself (the necks' joining cover is computed from it)
                for (int j = Reach; j < n - Reach && tested < 12; j++)
                    for (int i = Reach; i < n - Reach && tested < 12; i++)
                    {
                        int c = j * n + i;
                        if (g[c] < gf) continue;
                        bool lr = g[c - 1] < gf && g[c + 1] < gf, ud = g[c - n] < gf && g[c + n] < gf;
                        if (!lr && !ud) continue;
                        int sx = lr ? 1 : 0, sy = lr ? 0 : 1, stride = sy * n + sx;
                        // the deepest point of each set along the axis (walking while inside at cover 0.3)
                        int ka = -1, kb = 1;
                        float ga = g[c - stride], gb = g[c + stride];
                        for (int k = 1; k <= Reach && g[c - k * stride] < gf; k++)
                            if (g[c - k * stride] <= ga)
                            {
                                ga = g[c - k * stride];
                                ka = -k;
                            }
                        for (int k = 1; k <= Reach && g[c + k * stride] < gf; k++)
                            if (g[c + k * stride] <= gb)
                            {
                                gb = g[c + k * stride];
                                kb = k;
                            }
                        float coverJoin = 0.3f;
                        while (FootprintField.NormalQuantile(coverJoin) <= g[c] && coverJoin < 0.9f) coverJoin += 0.005f;
                        // one more step: at the joining cover itself the neck's share is ~1/2 (the surface band), not yet c > 0.5
                        coverJoin += 0.01f;
                        float nx = x0 + i * px, ny = y0 + j * px;
                        f.ForcedCover = new[] { coverJoin, 0f };
                        float top1 = ColumnTop(f, cu, nx, ny);
                        bool connected = true;
                        for (int k = ka; k <= kb && connected; k++)
                            if (float.IsNaN(ColumnTop(f, cu, nx + k * sx * px, ny + k * sy * px))) connected = false;
                        f.ForcedCover = new[] { coverJoin + 0.05f, 0f };
                        float top2 = ColumnTop(f, cu, nx, ny);
                        f.ForcedCover = null;
                        tested++;
                        bool pass = !float.IsNaN(top1) && !float.IsNaN(top2) && top2 > top1 && connected;
                        if (pass) ok++;
                        Console.WriteLine("neck at (" + F(nx) + ", " + F(ny) + "): joins at cover " + F(coverJoin) + ", top " + F(top1) + " -> " + F(top2)
                                          + " at +0.05, segment " + ka + ".." + kb + " px cloudy " + connected);
                        // the next neck at least 6 px further (necks closer test the same join twice)
                        i += 6;
                    }
            }
            finally
            {
                f.Warp = warp;
                cu.BillowAmp = amp;
                cu.ThresholdCover = threshold;
                f.ForcedCover = null;
            }
            Assert.IsTrue(tested >= 5, "necks found: " + tested);
            Assert.IsTrue(ok >= tested - 1, "touching sets become one dome: " + ok + " of " + tested);
        }

        // The layer-mean volume cover (16 heights) of a region at footprint w (the gate's estimator, CoverIsEqualAcrossFootprintLevels).
        internal static double LayerMeanCover(DensityFieldSlice f, FieldType t, float x0, float y0, float side, float w, int pointsPerHeight)
        {
            const int Heights = 16;
            double mean = 0;
            float clear;
            for (int h = 0; h < Heights; h++)
            {
                float z = t.BaseM + (h + 0.5f) / Heights * (t.TopM - t.BaseM);
                var r = new Random(7 + h);
                double c = 0;
                for (int i = 0; i < pointsPerHeight; i++)
                {
                    float x = x0 + (float)r.NextDouble() * side, y = y0 + (float)r.NextDouble() * side;
                    c += f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                }
                mean += c / pointsPerHeight / Heights;
            }
            return mean;
        }

        // FAR MEASUREMENT: the layer-mean cover across footprints at footprint lod factors k and band footprint factors.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFs6CoverAcrossLevelsByFarRule()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0], sc = f.Types[1];
            var regions = new[]
            {
                new { Name = "cu_field", X = -30000f, Y = -30000f, S = 20000f, T = cu },
                new { Name = "cu_high", X = FieldWeatherMap.HighX - 6000f, Y = FieldWeatherMap.HighY - 6000f, S = 12000f, T = cu },
                new { Name = "sc_deck", X = FieldWeatherMap.DeckX - 2500f, Y = FieldWeatherMap.DeckY - 2500f, S = 5000f, T = sc },
            };
            float[] ws = { 0.1f, 4f, 16f, 64f, 128f, 512f };
            var variants = new[] { new { K = 1f, B = 1f }, new { K = 1f, B = 0.5f }, new { K = 2f, B = 0.5f } };
            try
            {
                foreach (var v in variants)
                {
                    f.FootLodK = v.K;
                    f.BandFootFactor = v.B;
                    Console.WriteLine("band footprint factor " + v.B + ":");
                    double worst = 0;
                    foreach (var reg in regions)
                    {
                        double c0 = LayerMeanCover(f, reg.T, reg.X, reg.Y, reg.S, ws[0], 8000);
                        string line = "lod factor k " + v.K + " " + reg.Name + ": w 0.1 " + F(c0);
                        for (int i = 1; i < ws.Length; i++)
                        {
                            double c = LayerMeanCover(f, reg.T, reg.X, reg.Y, reg.S, ws[i], 8000);
                            line += "; w " + ws[i] + " rel " + F((c - c0) / c0);
                            worst = Math.Max(worst, Math.Abs((c - c0) / c0));
                        }
                        Console.WriteLine(line);
                    }
                    Console.WriteLine("lod factor k " + v.K + ": worst " + F(worst));
                }
            }
            finally
            {
                f.FootLodK = 1f;
                f.BandFootFactor = 1f;
            }
        }

        // FS6 FAR DIAGNOSIS: cu_field layer-mean cover change 0.1 -> 64 / 128 / 512 m with single parts of the form switched off.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFs6CoverLossByPart()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            float amp = cu.BillowAmp, lump = cu.BaseLumpM, gain = cu.TopGain;
            try
            {
                for (int v = 0; v < 4; v++)
                {
                    cu.BillowAmp = v == 1 ? 0f : amp;
                    cu.BaseLumpM = v == 2 ? 0f : lump;
                    cu.TopGain = v == 3 ? 0f : gain;
                    double c0 = LayerMeanCover(f, cu, -30000f, -30000f, 20000f, 0.1f, 8000);
                    string line = (v == 0 ? "product" : v == 1 ? "no billows" : v == 2 ? "no base lumps" : "no cluster lift") + ": w 0.1 " + F(c0);
                    foreach (float w in new[] { 64f, 128f, 512f })
                        line += "; w " + w + " rel " + F((LayerMeanCover(f, cu, -30000f, -30000f, 20000f, w, 8000) - c0) / c0);
                    Console.WriteLine(line);
                }
            }
            finally
            {
                cu.BillowAmp = amp;
                cu.BaseLumpM = lump;
                cu.TopGain = gain;
            }
            // the base share {e > 0} of the footprint read (no dome) and the read's mean / variance at the footprints
            var fp = new float[4];
            var map = new float[4];
            foreach (float w in new[] { 0.1f, 16f, 128f, 512f })
            {
                var r = new Random(3);
                int inside = 0;
                double target = 0, s = 0, s2 = 0;
                const int n = 40000;
                for (int i = 0; i < n; i++)
                {
                    float x = -30000f + (float)r.NextDouble() * 20000f, y = -30000f + (float)r.NextDouble() * 20000f;
                    f.Map.Sample(x, y, map);
                    f.FootAt(cu, x, y, w, fp);
                    if (fp[0] < FootprintField.NormalQuantile(map[0])) inside++;
                    target += map[0];
                    s += fp[0];
                    s2 += fp[0] * fp[0];
                }
                Console.WriteLine("w " + w + ": base share " + F(inside / (double)n) + " vs map " + F(target / n) + "; footprint g mean " + F(s / n) + " var "
                                  + F(s2 / n - s / n * (s / n)) + " lod " + F(f.FootLod(cu, w)));
                // the same over a domain of 8 periods at a uniform cover 0.25 (the expectation, not one 20 km window's realisation), and the
                // layer-mean cover there
                int insideBig = 0;
                float gf = FootprintField.NormalQuantile(0.25f);
                for (int i = 0; i < n; i++)
                {
                    f.FootAt(cu, (float)r.NextDouble() * 8f * f.Foot.PeriodM, (float)r.NextDouble() * 8f * f.Foot.PeriodM, w, fp);
                    if (fp[0] < gf) insideBig++;
                }
                double layer;
                f.ForcedCover = new[] { 0.25f, 0f };
                try
                {
                    layer = LayerMeanCover(f, cu, 0f, 0f, 8f * f.Foot.PeriodM, w, 8000);
                }
                finally
                {
                    f.ForcedCover = null;
                }
                Console.WriteLine("  8 periods, cover 0.25: base share " + F(insideBig / (double)n) + ", layer-mean cover " + F(layer));
            }
        }

        // FAR DIAGNOSIS: per-height cover of cu_field at w 0.1 / 4 / 128 / 512, with the rim ramp on and off (FS8: the edge power is the knob
        // fs7form's only).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFs6CoverPerHeight()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            float ep = cu.RimKnee;
            foreach (float p in new[] { ep, 0f })
            {
                cu.RimKnee = p;
                float[] ws = { 0.1f, 4f, 128f, 512f };
                var rows = new double[ws.Length][];
                for (int i = 0; i < ws.Length; i++)
                {
                    rows[i] = new double[16];
                    float clear;
                    for (int h = 0; h < 16; h++)
                    {
                        float z = cu.BaseM + (h + 0.5f) / 16f * (cu.TopM - cu.BaseM);
                        var r = new Random(7 + h);
                        double c = 0;
                        for (int k = 0; k < 6000; k++)
                            c += f.Sample(-30000f + (float)r.NextDouble() * 20000f, -30000f + (float)r.NextDouble() * 20000f, z, ws[i], 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                        rows[i][h] = c / 6000;
                    }
                }
                for (int h = 0; h < 16; h++)
                {
                    string line = "rim knee " + p + " height " + h + ":";
                    for (int i = 0; i < ws.Length; i++) line += " w " + ws[i] + " " + F(rows[i][h]);
                    Console.WriteLine(line);
                }
            }
            cu.RimKnee = ep;
        }

        // FS6 FAR MEASUREMENT: the column alpha of the CPU march twin with the GLOBAL L_v (no union calibration) against the geometric sub-ray
        // reference, per type and map cover, at far footprints.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFs6FarUnionWithoutCalibration()
        {
            DensityFieldSlice f = Field;
            foreach (FieldType t in f.Types)
                Console.WriteLine(t.Name + ": base " + F(t.BaseM) + " top " + F(t.TopM) + " lower share " + F(t.LowerShare) + " band " + F(t.BandM) + " curl " + F(t.CurlM)
                                  + " lump " + F(t.BaseLumpM) + " topFill " + F(t.TopFill) + " chord width " + F(t.WidthM) + " depth " + F(t.DepthM));
            Console.WriteLine("kappa Cu " + F(f.Types[0].KappaPerM) + " Sc " + F(f.Types[1].KappaPerM) + "; vertical filter max " + F(f.VerticalFilterMaxM));
            Console.WriteLine("foot period " + F(f.Foot.PeriodM) + " texel " + F(f.Foot.TexelM) + " bake " + F(f.Foot.BakeMs / 1000.0) + " s; billow period "
                              + F(f.Types[0].BillowPeriodM) + " (Cu) bake " + F(f.Billow.BakeMs / 1000.0) + " s; G max " + F(f.Foot.GradMax));
            for (int k = 0; k < f.Foot.Levels; k++) Console.WriteLine("  foot level " + k + " var " + F(f.Foot.GVariance[k]) + " cov " + F(f.Foot.GCovariance[k]));
            var rule = new FieldColumnUnion.Rule { GlobalLvM = 667f, HCellM = 0.25f * (f.Types[1].TopM - f.Types[0].BaseM) };
            var cases = new[] { new { T = 0, C = 0.3f }, new { T = 0, C = 0.7f }, new { T = 1, C = 0.7f }, new { T = 1, C = 0.95f } };
            float[] ws = { 24f, 96f, 384f, 1536f };
            int columns = int.TryParse(Environment.GetEnvironmentVariable("REDEF_FS6_COLUMNS"), out int nc) ? nc : 1000;
            float lvBefore = f.OverlapLengthM;
            foreach (var cs in cases)
            {
                f.ForcedCover = new float[2];
                f.ForcedCover[cs.T] = cs.C;
                foreach (float w in ws)
                {
                    double global = 0, nested = 0, reference = 0, opaque = 0, ideal = 0, step0 = 0, step1 = 0;
                    int n;
                    for (int i = 0; i < columns; i++)
                    {
                        float x = CellularNoise.Hash(0x464152u, i, 0, 0, 1u) * 4f * f.Foot.PeriodM, y = CellularNoise.Hash(0x464152u, i, 0, 0, 2u) * 4f * f.Foot.PeriodM;
                        f.OverlapLengthM = 0f;
                        global += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out n);
                        f.OverlapLengthM = lvBefore;
                        nested += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out n);
                        float vs = f.VStepFactor;
                        f.VStepFactor = 0f;
                        step0 += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out n);
                        f.VStepFactor = 1f;
                        step1 += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out n);
                        f.VStepFactor = vs;
                        // the same march with 100 x the extinction: the share of the deficit that is the thin parts' transparency
                        float k0 = f.Types[0].KappaPerM, k1 = f.Types[1].KappaPerM;
                        try
                        {
                            f.Types[0].KappaPerM = 100f * k0;
                            f.Types[1].KappaPerM = 100f * k1;
                            opaque += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out n);
                        }
                        finally
                        {
                            f.Types[0].KappaPerM = k0;
                            f.Types[1].KappaPerM = k1;
                        }
                        // the ideal union: the largest share of the column over 192 heights at this footprint
                        float mx = 0f, clear;
                        FieldType tt = f.Types[cs.T];
                        for (int k = 0; k < 192; k++)
                            mx = Math.Max(mx, f.Sample(x, y, tt.BaseM - 6f + (k + 0.5f) / 192f * (tt.TopM - tt.BaseM + 12f), w, 0f, 0f, 0f, -1f, 0f, out clear).CVol);
                        ideal += mx;
                        reference += FieldColumnUnion.SubColumnCover(f, x, y, w);
                    }
                    Console.WriteLine(f.Types[cs.T].Name + " cover " + F(cs.C) + " w " + w + ": march global L_v 667 m " + F(global / columns) + ", nested L_v "
                                      + lvBefore + " m " + F(nested / columns) + ", opaque (100 kappa) " + F(opaque / columns) + ", column max share "
                                      + F(ideal / columns) + ", step band 0 " + F(step0 / columns) + ", step band 1 " + F(step1 / columns) + " vs sub-ray reference "
                                      + F(reference / columns) + " (map " + F(cs.C) + ", " + columns + " columns)");
                }
            }
            f.OverlapLengthM = lvBefore;
            f.ForcedCover = null;
        }
    }
}
