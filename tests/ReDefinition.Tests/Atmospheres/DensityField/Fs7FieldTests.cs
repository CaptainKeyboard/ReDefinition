using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 FS7 (2) dome form and (3) far read (S0-PLAN FS7; FS6-CHECK 2a, 2b, 3).
    [TestClass]
    public class Fs7FieldTests
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static DensityFieldSlice Field { get { return DensityFieldSliceTests.Field; } }

        private static DensityFieldSlice fs7;

        // The knob fs7form's field (the FS7 dome N on the product's footprint field, billow volume and map, its own threshold calibration as
        // in the scene; no union calibration, which the dome N does not use).
        internal static DensityFieldSlice Fs7FormField
        {
            get
            {
                if (fs7 == null)
                {
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, VerticalScaleVariant.WidthHorizontalSv30);
                    double[] k =
                    {
                        240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                        305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
                    };
                    StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
                    fs7 = DensityFieldSlice.Build(stub, calibrateUnion: false, configure: f => f.Fs7DomeForm = true);
                }
                return fs7;
            }
        }

        // ------------------------------------------------------------------ the CPU gate of the dome form (S0-PLAN FS7 "Form")

        // The top-height map of type t at forced cover: n x n columns at the spacing step from (x0, y0); z_top the highest z with c > 0.5 at
        // the near footprint (4 m scan from the layer top, then 4 bisection steps: 0.25 m); NaN where the column is clear.
        internal static float[] TopMap(DensityFieldSlice f, FieldType t, float cover, float x0, float y0, int n, float step)
        {
            var forced = new float[f.Types.Length];
            forced[t.Index] = cover;
            f.ForcedCover = forced;
            var top = new float[n * n];
            float clear, lo = t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM - 2f;
            try
            {
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float x = x0 + i * step, y = y0 + j * step;
                        float z = float.NaN;
                        for (float s = t.TopM + 2f; s >= lo; s -= 4f)
                            if (f.Sample(x, y, s, 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                            {
                                float a = s, b = s + 4f;
                                for (int k = 0; k < 4; k++)
                                {
                                    float m = 0.5f * (a + b);
                                    if (f.Sample(x, y, m, 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f) a = m;
                                    else b = m;
                                }
                                z = a;
                                break;
                            }
                        top[j * n + i] = z;
                    }
            }
            finally
            {
                f.ForcedCover = null;
            }
            return top;
        }

        internal sealed class TopStats
        {
            public int Cloudy, Interior, Sets, Peaks;
            public double SteepShare, PeaksPerSet, HighPassRmsM, SpreadRel;

            public override string ToString()
            {
                return "cloudy " + Cloudy + ", interior " + Interior + ", steep (> 2:1) share " + F(SteepShare) + ", sets " + Sets + ", peaks " + Peaks + " (" + F(PeaksPerSet)
                       + " per set), high-pass RMS " + F(HighPassRmsM) + " m, top spread p10-p90 / H " + F(SpreadRel);
            }
        }

        // The gate's statistics of a top map (see FS7-FINDINGS CHECK 3 GATE for the bars).
        internal static TopStats Stats(float[] z, int n, float step, float layerH)
        {
            var s = new TopStats();
            Func<int, int, bool> c = (i, j) => i >= 0 && j >= 0 && i < n && j < n && !float.IsNaN(z[j * n + i]);
            var tops = new System.Collections.Generic.List<float>();
            int steep = 0, hpN = 0;
            double hp2 = 0;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    if (!c(i, j)) continue;
                    s.Cloudy++;
                    float zc = z[j * n + i];
                    tops.Add(zc);
                    if (c(i - 1, j) && c(i + 1, j) && c(i, j - 1) && c(i, j + 1))
                    {
                        s.Interior++;
                        double gx = (z[j * n + i + 1] - z[j * n + i - 1]) / (2.0 * step), gy = (z[(j + 1) * n + i] - z[(j - 1) * n + i]) / (2.0 * step);
                        if (Math.Sqrt(gx * gx + gy * gy) > 2.0) steep++;
                    }
                    // the 5 x 5 mean (all cloudy) for the high-pass RMS
                    bool full = true;
                    double mean = 0;
                    for (int dj = -2; dj <= 2 && full; dj++)
                        for (int di = -2; di <= 2 && full; di++)
                        {
                            if (!c(i + di, j + dj)) full = false;
                            else mean += z[(j + dj) * n + i + di];
                        }
                    if (full)
                    {
                        double d = zc - mean / 25.0;
                        hp2 += d * d;
                        hpN++;
                    }
                    // a peak: all 8 neighbours cloudy, z above every other cloudy column within 3 cells by >= 1 m
                    bool ring = true;
                    for (int dj = -1; dj <= 1 && ring; dj++)
                        for (int di = -1; di <= 1 && ring; di++)
                            if (!c(i + di, j + dj)) ring = false;
                    if (!ring) continue;
                    float other = float.NegativeInfinity;
                    for (int dj = -3; dj <= 3; dj++)
                        for (int di = -3; di <= 3; di++)
                            if ((di != 0 || dj != 0) && c(i + di, j + dj)) other = Math.Max(other, z[(j + dj) * n + i + di]);
                    if (zc >= other + 1f) s.Peaks++;
                }
            // sets: 4-connected cloudy components of >= 4 columns
            var label = new int[n * n];
            var stack = new System.Collections.Generic.Stack<int>();
            for (int k = 0; k < n * n; k++)
            {
                if (label[k] != 0 || float.IsNaN(z[k])) continue;
                int size = 0;
                label[k] = -1;
                stack.Push(k);
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    size++;
                    int pi = p % n, pj = p / n;
                    foreach (int q in new[] { p - 1, p + 1, p - n, p + n })
                    {
                        int qi = q - pj * n, qj = q / n;
                        if (q < 0 || q >= n * n || label[q] != 0 || float.IsNaN(z[q])) continue;
                        if ((q == p - 1 && pi == 0) || (q == p + 1 && pi == n - 1)) continue;
                        label[q] = -1;
                        stack.Push(q);
                    }
                }
                if (size >= 4) s.Sets++;
            }
            s.SteepShare = s.Interior > 0 ? steep / (double)s.Interior : 0;
            s.PeaksPerSet = s.Sets > 0 ? s.Peaks / (double)s.Sets : 0;
            s.HighPassRmsM = hpN > 0 ? Math.Sqrt(hp2 / hpN) : 0;
            tops.Sort();
            s.SpreadRel = tops.Count > 10 ? (tops[tops.Count * 9 / 10] - tops[tops.Count / 10]) / layerH : 0;
            return s;
        }

        // THE CPU GATE (bars in FS7-FINDINGS CHECK 3 GATE, written before the measurement): Cu at forced cover 0.3 and 0.6, 160 x 160 columns
        // at 6 m. B1 steep-top share product <= fs5form; B2 peaks per set product <= fs5form; B3 high-pass RMS product >= 0.5 fs5form (else
        // the fallback decision point). FS8: all three on the same footprint field (fs5form's heap channel is the product's footprint read,
        // fs7form the FS7 dome on it), so the columns are the same clouds; fs7form is printed beside them.
        // FS14 phase F (2) (coordinator's decision 12-08, FS14-REPORT phase F): THE WINDOW BY A SEED-INDEPENDENT RULE. The fixed window at
        // (-9000, -9000) m fell into a cleared meso zone of the FS14 field (window alpha 0.021 at cover 0.3 against 0.283 around it): the field
        // moved, the form did not fail. The window is now the FIRST of a raster scan (7 x 7 origins every 960 m from (-9000, -9000) m, x
        // fastest) whose estimated cover (12 x 12 columns, 8 heights, c > 0.5) is at or above the scan's mean, per forced cover, on the product
        // field; the three fields use that same window. Criterion and bars unchanged.
        internal const int WindowScan = 7;
        internal const float WindowScanStepM = 960f, WindowScanX0 = -9000f, WindowScanY0 = -9000f;

        internal static void ChooseWindow(DensityFieldSlice f, FieldType t, float cover, int n, float step, out float x0, out float y0, out double winCover,
            out double meanCover)
        {
            var forced = new float[f.Types.Length];
            forced[t.Index] = cover;
            float[] keep = f.ForcedCover;
            f.ForcedCover = forced;
            var c = new double[WindowScan * WindowScan];
            float clear;
            try
            {
                for (int wj = 0; wj < WindowScan; wj++)
                    for (int wi = 0; wi < WindowScan; wi++)
                    {
                        float ox = WindowScanX0 + wi * WindowScanStepM, oy = WindowScanY0 + wj * WindowScanStepM;
                        int hit = 0;
                        for (int j = 0; j < 12; j++)
                            for (int i = 0; i < 12; i++)
                            {
                                float x = ox + (i + 0.5f) / 12f * n * step, y = oy + (j + 0.5f) / 12f * n * step;
                                for (int k = 0; k < 8; k++)
                                {
                                    float z = t.BaseM + (k + 0.5f) / 8f * (t.TopM - t.BaseM);
                                    if (f.Sample(x, y, z, 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                                    {
                                        hit++;
                                        break;
                                    }
                                }
                            }
                        c[wj * WindowScan + wi] = hit / 144.0;
                    }
            }
            finally
            {
                f.ForcedCover = keep;
            }
            meanCover = 0;
            foreach (double v in c) meanCover += v;
            meanCover /= c.Length;
            int pick = 0;
            for (int w = 0; w < c.Length; w++)
                if (c[w] >= meanCover)
                {
                    pick = w;
                    break;
                }
            x0 = WindowScanX0 + (pick % WindowScan) * WindowScanStepM;
            y0 = WindowScanY0 + (pick / WindowScan) * WindowScanStepM;
            winCover = c[pick];
        }

        // Information only: the bars compare the product with the retired knob fs5form, not a product property; D-GF-89.
        [TestMethod, TestCategory("Explore")]
        public void TheDomeTopsPassTheCpuGateAgainstFs5Form()
        {
            const int n = 160;
            const float step = 6f;
            bool b1 = true, b2 = true, b3 = true;
            foreach (float cover in new[] { 0.3f, 0.6f })
            {
                float x0, y0;
                double wc, mc;
                ChooseWindow(Field, Field.Types[0], cover, n, step, out x0, out y0, out wc, out mc);
                Console.WriteLine("cover " + F(cover) + ": window at (" + x0 + ", " + y0 + ") m, estimated cover " + F(wc) + " (scan mean " + F(mc) + ")");
                var stats = new TopStats[3];
                var names = new[] { "product", "fs7form", "fs5form" };
                var fields = new[] { Field, Fs7FormField, Fs6FieldTests.Fs5Field };
                for (int k = 0; k < 3; k++)
                {
                    FieldType t = fields[k].Types[0];
                    stats[k] = Stats(TopMap(fields[k], t, cover, x0, y0, n, step), n, step, t.TopM - t.BaseM);
                    Console.WriteLine("cover " + F(cover) + " " + names[k] + ": " + stats[k]);
                }
                b1 &= stats[0].SteepShare <= stats[2].SteepShare;
                b2 &= stats[0].PeaksPerSet <= stats[2].PeaksPerSet;
                b3 &= stats[0].HighPassRmsM >= 0.5 * stats[2].HighPassRmsM;
            }
            Assert.IsTrue(b1, "B1 steep-top share <= fs5form's");
            Assert.IsTrue(b2, "B2 peaks per set <= fs5form's");
            Assert.IsTrue(b3, "B3 lobes reached (high-pass RMS >= 0.5 fs5form's): else the fallback decision point");
        }

        // GATE DIAGNOSIS: the product's top statistics with single terms changed (billows off; amplitude x 2/3; period x 1.5), Cu 0.3 / 0.6.
        [TestMethod, TestCategory("Explore")]
        public void ExploreDomeTopsByTerm()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            float amp = cu.BillowAmp, per = cu.BillowPeriodM, curl = cu.CurlM;
            const int n = 160;
            const float step = 6f;
            try
            {
                for (int v = 0; v < 3; v++)
                {
                    cu.BillowAmp = v == 0 ? 0f : (v == 1 ? amp * 2f / 3f : amp);
                    cu.BillowPeriodM = v == 2 ? 1.5f * per : per;
                    cu.CurlM = v == 2 ? 1.5f * curl : curl;
                    foreach (float cover in new[] { 0.3f, 0.6f })
                        Console.WriteLine((v == 0 ? "no billows" : v == 1 ? "amplitude x 2/3" : "period x 1.5") + " cover " + F(cover) + ": "
                                          + Stats(TopMap(f, cu, cover, -9000f, -9000f, n, step), n, step, cu.TopM - cu.BaseM));
                }
            }
            finally
            {
                cu.BillowAmp = amp;
                cu.BillowPeriodM = per;
                cu.CurlM = curl;
            }
        }

        // COVER DIAGNOSIS: the layer-mean cover change against w 0.1 (CoverIsEqualAcrossFootprintLevels' estimator, 4000 points per height)
        // with the near rule only / the far rule only, billows on / off, at cu_field, cu_high and sc_deck.
        [TestMethod, TestCategory("Explore")]
        public void ExploreCoverByRuleAndTerm()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0], sc = f.Types[1];
            var regions = new[]
            {
                new { Name = "cu_field", X = -30000f, Y = -30000f, S = 20000f, T = cu },
                new { Name = "cu_high", X = FieldWeatherMap.HighX - 6000f, Y = FieldWeatherMap.HighY - 6000f, S = 12000f, T = cu },
                new { Name = "sc_deck", X = FieldWeatherMap.DeckX - 2500f, Y = FieldWeatherMap.DeckY - 2500f, S = 5000f, T = sc },
            };
            float a0 = cu.BillowAmp, a1 = sc.BillowAmp;
            try
            {
                foreach (float over in new[] { float.NaN, 0f, 1f })
                    foreach (bool bill in new[] { true, false })
                    {
                        cu.BillowAmp = bill ? a0 : 0f;
                        sc.BillowAmp = bill ? a1 : 0f;
                        foreach (var reg in regions)
                        {
                            f.FarWeightOverride = float.NaN;
                            double c0 = Fs6FieldTests.LayerMeanCover(f, reg.T, reg.X, reg.Y, reg.S, 0.1f, 4000);
                            f.FarWeightOverride = over;
                            string line = (float.IsNaN(over) ? "rule" : over == 0f ? "near only" : "far only") + (bill ? "" : ", no billows") + " " + reg.Name
                                          + ": w 0.1 (rule) " + F(c0);
                            foreach (float w in new[] { 4f, 16f, 64f, 128f, 512f })
                                line += "; w " + w + " rel " + F((Fs6FieldTests.LayerMeanCover(f, reg.T, reg.X, reg.Y, reg.S, w, 4000) - c0) / c0);
                            Console.WriteLine(line);
                        }
                    }
            }
            finally
            {
                f.FarWeightOverride = float.NaN;
                cu.BillowAmp = a0;
                sc.BillowAmp = a1;
            }
        }

        // ------------------------------------------------------------------ the far read (S0-PLAN FS7 "Far read")

        // COVER PRESERVED BY THE FAR RULE: over the footprint read g_w (box mips, stochastic tiling) the mean of the far share at the base,
        // Phi((g_f - g_w) / sqrt(1 - V(lod))), is Phi(g_f) = f at every lod (E over g_w ~ N(0, V)). 40 000 points over 8 periods, Cu, covers
        // 0.25 and 0.7, w 16 m .. 16 km: within 0.01 abs (the sampling error of the 40 000 correlated points is ~0.005 at the coarse lods).
        [TestMethod]
        public void TheFarShareKeepsTheCoverAtEveryLod()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            var fp = new float[4];
            double worst = 0;
            foreach (float cover in new[] { 0.25f, 0.7f })
                foreach (float w in new[] { 16f, 64f, 256f, 1024f, 4096f, 16384f })
                {
                    var r = new Random(5);
                    float gf = FootprintField.NormalQuantile(cover), lod = f.FootLod(cu, w);
                    float v = Math.Max(f.Foot.VarianceAt(lod), FootprintField.VarianceMin);
                    float sr = (float)Math.Sqrt(Math.Max(1f - v, DensityFieldSlice.ResidualMin));
                    double sum = 0, near = 0;
                    const int n = 40000;
                    for (int i = 0; i < n; i++)
                    {
                        f.FootAt(cu, (float)r.NextDouble() * 8f * f.Foot.PeriodM, (float)r.NextDouble() * 8f * f.Foot.PeriodM, w, fp);
                        float gw = fp[0] * (float)Math.Sqrt(v);
                        sum += FootprintField.Phi((gf - gw) / sr);
                        if (fp[0] < gf) near++;
                    }
                    Console.WriteLine("cover " + F(cover) + " w " + w + " lod " + F(lod) + " V " + F(v) + ": far share mean " + F(sum / n) + ", near threshold share " + F(near / n));
                    worst = Math.Max(worst, Math.Abs(sum / n - cover));
                }
            Assert.IsTrue(worst <= 0.01, "far rule keeps the cover: worst " + worst);
        }

        // The shared normal CDF (A and S 7.1.26 in single precision) against the double quantile: |Phi(Phi^-1(p)) - p| <= 2e-6.
        [TestMethod]
        public void ThePhiMatchesTheDoubleQuantile()
        {
            double worst = 0;
            for (int i = 1; i < 2000; i++)
            {
                double p = i / 2000.0;
                worst = Math.Max(worst, Math.Abs(FootprintField.Phi((float)FootprintField.InverseNormal(p)) - p));
            }
            Console.WriteLine("worst |Phi(Phi^-1(p)) - p| " + worst.ToString("E2", CultureInfo.InvariantCulture));
            Assert.IsTrue(worst <= 2e-6, "Phi: worst " + worst);
        }

        // The box mip chain: the read's variance V falls with the footprint (no re-normalisation above level 0): V(lod) strictly decreasing
        // over lods 0..10, V(0) within 0.02 of 1, V(10) < 0.2.
        [TestMethod]
        public void TheFootprintVarianceFallsWithTheFootprint()
        {
            FootprintField ff = Field.Foot;
            string line = "V(lod):";
            for (int k = 0; k <= 10; k++) line += " " + F(ff.VarianceAt(k));
            Console.WriteLine(line);
            Assert.AreEqual(1.0, ff.VarianceAt(0f), 0.02);
            for (int k = 1; k <= 10; k++) Assert.IsTrue(ff.VarianceAt(k) < ff.VarianceAt(k - 1), "V falls at lod " + k);
            Assert.IsTrue(ff.VarianceAt(10f) < 0.2f, "V(10) " + ff.VarianceAt(10f));
        }

        // FS8 (3) DIAGNOSIS: per type, map cover and threshold level w_k, over 1000 columns (another seed than the calibration's) the mean
        // march alpha (the far twin, the calibration's far estimator), the mean largest share over 24 heights (the former estimator) and the
        // geometric c > 0.5 union at w_k, beside the fitted threshold cover; plus the march alpha between the levels (w_k x 2).
        [TestMethod, TestCategory("Explore")]
        public void ExploreThresholdEstimatorsPerLevel()
        {
            DensityFieldSlice f = Field;
            foreach (string line in f.UnionLog) Console.WriteLine("log " + line);
            var rule = new FieldColumnUnion.Rule
            {
                // the dome N sets its own overlap length (OverlapLengthM); the rule's global L_v is not read
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            foreach (FieldType t in f.Types)
                foreach (float cover in t.Index == 0 ? new[] { 0.3f, 0.6f, 0.7f } : new[] { 0.5f, 0.7f, 0.95f })
                {
                    var forced = new float[f.Types.Length];
                    forced[t.Index] = cover;
                    f.ForcedCover = forced;
                    try
                    {
                        for (int k = 0; k < FieldType.ThresholdCoverLevels; k++)
                            foreach (float mult in new[] { 1f, 2f })
                            {
                                float w = FieldType.ThresholdLevelW(k) * (mult > 1f ? 1.41421356f : 1f);
                                double alpha = 0, maxShare = 0, geo = 0, tau;
                                const int n = 1000;
                                for (int c = 0; c < n; c++)
                                {
                                    float x = (float)(CellularNoise.Hash(0x45585031u, c, 0, 0, 1u) * 8.0 * f.Foot.PeriodM);
                                    float y = (float)(CellularNoise.Hash(0x45585031u, c, 0, 0, 2u) * 8.0 * f.Foot.PeriodM);
                                    int used;
                                    alpha += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used);
                                    double m = DensityFieldSliceTests.ProjectedShare(f, t, x, y, w, out tau);
                                    maxShare += m;
                                    geo += m > 0.5 ? 1 : 0;
                                }
                                Console.WriteLine(t.Name + " cover " + F(cover) + " w " + F(w) + (mult > 1f ? " (between levels)" : " (level " + k + (k > 0 ? ", optical" : ", geometric") + ")")
                                                  + ": threshold cover " + F(t.ThresholdCoverOf(cover, w)) + ", march alpha " + F(alpha / n) + ", max share " + F(maxShare / n)
                                                  + ", geometric " + F(geo / n));
                            }
                    }
                    finally
                    {
                        f.ForcedCover = null;
                    }
                }
        }

        // FS8 (3) DIAGNOSIS: one far column (Cu forced 0.3, threshold cover forced 0.9999, w 8 / 128 / 512 m): per height the sample's c_vol,
        // k and c k at step extents 0 and the march's c_step w (capped at h_cell), and the twin's column alpha.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarColumnTrace()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            float hCell = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f;
            var rule = new FieldColumnUnion.Rule { HCellM = hCell };
            try
            {
                // Cu 0.3 at threshold cover 0.9999; Sc 0.95 at its level-0 threshold cover
                foreach (int ti in new[] { 0, 1 })
                {
                    FieldType t = f.Types[ti];
                    float cover = ti == 0 ? 0.3f : 0.95f;
                    var forcedT = new float[f.Types.Length];
                    forcedT[ti] = cover;
                    f.ForcedCover = forcedT;
                    t.ThresholdCoverOverride = ti == 0 ? 0.9999f : t.ThresholdCoverOf(cover, FieldType.ThresholdLevelW0);
                    foreach (float w in new[] { 8f, 128f, 512f })
                        for (int col = 0; col < 3; col++)
                        {
                            float x = 1000f + col * 3777f, y = 2000f + col * 1913f, clear;
                            int used;
                            var sb = new System.Text.StringBuilder();
                            float a = FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used, s => sb.Append("  q " + s + "\n"));
                            float step = Math.Min(4f * w, hCell);
                            sb.Append(t.Name + " w " + w + " col " + col + ": twin alpha " + F(a) + " (" + used + " samples), step " + F(step) + ", h_cell " + F(hCell) + "\n");
                            for (int k = 0; k < 16; k++)
                            {
                                float z = t.BaseM - 5f + (k + 0.5f) / 16f * (t.TopM - t.BaseM + 10f);
                                CoverageSample s0 = f.Sample(x, y, z, w, 0f, 0f, 0f, -1f, 0f, out clear);
                                CoverageSample s1 = f.Sample(x, y, z, w, step, 0f, 0f, -1f, 0f, out clear);
                                sb.Append("  z " + F(z) + ": c " + F(s0.CVol) + " k " + F(s0.K) + " | step: c " + F(s1.CVol) + " k " + F(s1.K)
                                          + " L " + F(s1.LPar) + " c k step " + F(s1.CVol * s1.K * step) + "\n");
                            }
                            Console.WriteLine(sb.ToString());
                        }
                    t.ThresholdCoverOverride = float.NaN;
                }
                // the mean over 400 columns at the level-0 threshold (near image cover = map cover), per VStepFactor (the step's vertical
                // band: the share a sample sees reaches VStepFactor x stepV / 2 above and below it)
                float vsf = f.VStepFactor;
                foreach (FieldType t in f.Types)
                    foreach (float cover in new[] { 0.3f, 0.7f, 0.95f })
                    {
                        var forced = new float[f.Types.Length];
                        forced[t.Index] = cover;
                        f.ForcedCover = forced;
                        cu.ThresholdCoverOverride = float.NaN;
                        t.ThresholdCoverOverride = t.ThresholdCoverOf(cover, FieldType.ThresholdLevelW0);
                        foreach (float w in new[] { 8f, 32f, 128f, 512f })
                        {
                            string line = t.Name + " cover " + F(cover) + " threshold " + F(t.ThresholdCoverOverride) + " w " + w + ":";
                            foreach (float v in new[] { 0.5f, 1f })
                            {
                                f.VStepFactor = v;
                                double a = 0, ms = 0, tau;
                                for (int c = 0; c < 400; c++)
                                {
                                    float x = (float)(CellularNoise.Hash(0x54524331u, c, 0, 0, 1u) * 8.0 * f.Foot.PeriodM);
                                    float y = (float)(CellularNoise.Hash(0x54524331u, c, 0, 0, 2u) * 8.0 * f.Foot.PeriodM);
                                    int used;
                                    a += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used);
                                    ms += DensityFieldSliceTests.ProjectedShare(f, t, x, y, w, out tau);
                                }
                                line += " VStepFactor " + F(v) + ": twin alpha " + F(a / 400) + " max share " + F(ms / 400) + ";";
                            }
                            f.VStepFactor = vsf;
                            Console.WriteLine(line);
                        }
                        t.ThresholdCoverOverride = float.NaN;
                    }
            }
            finally
            {
                foreach (FieldType t in f.Types) t.ThresholdCoverOverride = float.NaN;
                f.ForcedCover = null;
            }
        }

        // FS8 (3) DIAGNOSIS: IS THE FAR SHARE THE FOOTPRINT MEAN OF THE NEAR FORM? Per field (product, fs7form), type and map cover, with the
        // threshold cover forced to the level-0 table value (the same footprint set near and far), per footprint w over 160 columns: the
        // near form at 0.5 m on 8 x 8 sub-columns over the w x w square, 48 heights through the layer; the far share at w on the column
        // centre at the same heights (step extent 0); printed:
        //   vol: the layer integral of the share (m), near mean vs far (the far share must be the near footprint mean: equal);
        //   proj: the image cover, near the share of covered sub-columns (c > 0.5 at any height) vs far the largest share over the heights
        //     (the nested-section assumption of the far image);
        //   thick: the near body's mean vertical extent in covered sub-columns (m) vs the far body's (heights with share > 0.05 x 2.5 m);
        //   twin: the march twin's alpha at w (its rule), and the step it takes in clear air (min(c_step w, h_cell)).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarAgainstNearMean()
        {
            foreach (var pair in new[] { new { N = "product", F = Field }, new { N = "fs7form", F = Fs7FormField } })
            {
                DensityFieldSlice f = pair.F;
                float hCell = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f;
                var rule = new FieldColumnUnion.Rule { HCellM = hCell };
                foreach (FieldType t in f.Types)
                    foreach (float cover in t.Index == 0 ? new[] { 0.3f, 0.7f } : new[] { 0.5f, 0.95f })
                    {
                        var forced = new float[f.Types.Length];
                        forced[t.Index] = cover;
                        f.ForcedCover = forced;
                        float thr = t.ThresholdCoverOf(cover, FieldType.ThresholdLevelW0);
                        t.ThresholdCoverOverride = thr;
                        try
                        {
                            const int H = 48, S = 8, Cols = 160;
                            float z0 = t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM - 5f, z1 = t.TopM + 5f, dz = (z1 - z0) / H;
                            foreach (float w in new[] { 8f, 32f, 128f, 512f })
                            {
                                double volN = 0, volF = 0, projN = 0, projF = 0, thickN = 0, thickF = 0, twin = 0, covN = 0;
                                float clear;
                                for (int c = 0; c < Cols; c++)
                                {
                                    float x = (float)(CellularNoise.Hash(0x464e4d31u, c, 0, 0, 1u) * 8.0 * f.Foot.PeriodM);
                                    float y = (float)(CellularNoise.Hash(0x464e4d31u, c, 0, 0, 2u) * 8.0 * f.Foot.PeriodM);
                                    double mf = 0, tf = 0;
                                    for (int k = 0; k < H; k++)
                                    {
                                        float z = z0 + (k + 0.5f) * dz;
                                        float s = f.Sample(x, y, z, w, 0f, 0f, 0f, -1f, 0f, out clear).CVol;
                                        volF += s * dz;
                                        mf = Math.Max(mf, s);
                                        if (s > 0.05f) tf += dz;
                                    }
                                    projF += mf;
                                    thickF += tf;
                                    for (int sj = 0; sj < S; sj++)
                                        for (int si = 0; si < S; si++)
                                        {
                                            float sx = x + ((si + 0.5f) / S - 0.5f) * w, sy = y + ((sj + 0.5f) / S - 0.5f) * w;
                                            bool covered = false;
                                            double tn = 0;
                                            for (int k = 0; k < H; k++)
                                            {
                                                float z = z0 + (k + 0.5f) * dz;
                                                float s = f.Sample(sx, sy, z, 0.5f, 0f, 0f, 0f, -1f, 0f, out clear).CVol;
                                                volN += s * dz / (S * S);
                                                if (s > 0.5f)
                                                {
                                                    covered = true;
                                                    tn += dz;
                                                }
                                            }
                                            if (covered)
                                            {
                                                projN += 1.0 / (S * S);
                                                thickN += tn;
                                                covN += 1;
                                            }
                                        }
                                    int used;
                                    twin += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used);
                                }
                                Console.WriteLine(pair.N + " " + t.Name + " cover " + F(cover) + " (threshold " + F(thr) + ") w " + w + ": vol near " + F(volN / Cols)
                                                  + " far " + F(volF / Cols) + "; proj near " + F(projN / Cols) + " far " + F(projF / Cols) + "; thick near "
                                                  + F(covN > 0 ? thickN / covN : 0) + " far " + F(thickF / Cols) + "; twin " + F(twin / Cols) + " (clear step "
                                                  + F(Math.Min(4f * w, hCell)) + ")");
                            }
                        }
                        finally
                        {
                            t.ThresholdCoverOverride = float.NaN;
                            f.ForcedCover = null;
                        }
                    }
            }
        }

        // FS8 (6) THE FOOTPRINT TEXTURE AS HALF: the stored values are binary16 patterns (the RGBAHalf upload's bytes) and the twin reads
        // exactly them: (a) every pattern decodes to a finite value in [0, 1]; (b) the twin's read at a texel centre is the decoded pattern
        // (the value the GPU filter returns there); (c) the R, B, A channels of level k are the box mean of level k - 1 within one binary16
        // step of [0.5, 1) (2^-11: the child's and the parents' rounding, each <= half a step).
        [TestMethod]
        public void TheFootprintTextureHoldsHalfValuesOfTheBoxChain()
        {
            FootprintField ff = Field.Foot;
            var s = new float[FootprintField.Channels];
            int bad = 0, readBad = 0;
            double worstBox = 0;
            for (int k = 0; k < ff.Levels; k++)
            {
                ushort[] m = ff.Mips[k];
                int n = ff.LevelSize(k);
                foreach (ushort b in m)
                {
                    float v = FootprintField.Decode(b);
                    if (float.IsNaN(v) || v < 0f || v > 1f) bad++;
                }
                for (int p = 0; p < 512; p++)
                {
                    int i = (p * 7919) % n, j = (p * 104729) % n;
                    ff.SampleLevel(k, (i + 0.5f) / n, (j + 0.5f) / n, s);
                    for (int c = 0; c < FootprintField.Channels; c++)
                        if (s[c] != FootprintField.Decode(m[(j * n + i) * FootprintField.Channels + c])) readBad++;
                    if (k == 0) continue;
                    ushort[] up = ff.Mips[k - 1];
                    int nu = ff.LevelSize(k - 1);
                    foreach (int c in new[] { 0, 2, 3 })
                    {
                        double mean = 0;
                        for (int dj = 0; dj < 2; dj++)
                            for (int di = 0; di < 2; di++)
                                mean += 0.25 * FootprintField.Decode(up[((2 * j + dj) % nu * nu + (2 * i + di) % nu) * FootprintField.Channels + c]);
                        worstBox = Math.Max(worstBox, Math.Abs(FootprintField.Decode(m[(j * n + i) * FootprintField.Channels + c]) - mean));
                    }
                }
            }
            long bytes = 0;
            for (int k = 0; k < ff.Levels; k++) bytes += 2L * ff.Mips[k].Length;
            Console.WriteLine("footprint texture " + (bytes / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB (RGBAHalf, all levels; RGBAFloat "
                              + (2 * bytes / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB); patterns out of [0, 1] " + bad
                              + "; texel-centre reads != pattern " + readBad + "; worst |level k - box mean of k - 1| " + worstBox.ToString("E2", CultureInfo.InvariantCulture));
            Assert.AreEqual(0, bad);
            Assert.AreEqual(0, readBad);
            Assert.IsTrue(worstBox <= Math.Pow(2, -11), "box chain within one binary16 step: " + worstBox);
        }

        // A CPU-rendered nadir tile: per pixel (pixel = w) the column-mean c over 16 heights of the Cu layer at footprint w, forced cover 0.3,
        // 64 x 64 pixels. Returns the high-pass RMS (c minus its 3 x 3 mean) and the tile mean.
        internal static double TileHighPass(DensityFieldSlice f, float w, out double mean)
        {
            const int n = 64, heights = 16;
            FieldType t = f.Types[0];
            f.ForcedCover = new[] { 0.3f, 0f };
            var c = new double[n * n];
            float clear;
            try
            {
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        double s = 0;
                        for (int h = 0; h < heights; h++)
                        {
                            float z = t.BaseM + (h + 0.5f) / heights * (t.TopM - t.BaseM);
                            s += f.Sample(-20000f + (i + 0.5f) * w, -20000f + (j + 0.5f) * w, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                        }
                        c[j * n + i] = s / heights;
                    }
            }
            finally
            {
                f.ForcedCover = null;
            }
            double hp2 = 0, sum = 0;
            int cnt = 0;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    sum += c[j * n + i];
                    if (i == 0 || j == 0 || i == n - 1 || j == n - 1) continue;
                    double m = 0;
                    for (int dj = -1; dj <= 1; dj++)
                        for (int di = -1; di <= 1; di++)
                            m += c[(j + dj) * n + i + di];
                    double d = c[j * n + i] - m / 9.0;
                    hp2 += d * d;
                    cnt++;
                }
            mean = sum / (n * n);
            return Math.Sqrt(hp2 / cnt);
        }

        // FAR GRAIN PROXY, printed (no bar): the high-pass RMS of the CPU nadir tile at w 256, 1024 and 4096 m, product and fs7form. The
        // FS7 test TheFarGrainFallsAgainstFs6Form (product <= 0.5 x fs6form) is retired with the knob fs6form (S0-PLAN FS8: fs7form replaces
        // it); the far grain bars are the GPU run's.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarGrainAgainstFs7Form()
        {
            foreach (float w in new[] { 256f, 1024f, 4096f })
            {
                double m7, m8;
                double h8 = TileHighPass(Field, w, out m8), h7 = TileHighPass(Fs7FormField, w, out m7);
                Console.WriteLine("w " + w + ": high-pass RMS product " + F(h8) + " (tile mean " + F(m8) + "), fs7form " + F(h7) + " (tile mean " + F(m7) + ")");
            }
        }

        // THE PLAN'S EDGE CRITERION (FEATURE-PLAN F3, line 217: "fails if ... a cloud edge moves by more than 1 pixel at a level change"):
        // along 20 transects of 300 pixels (pixel = w, Cu forced cover 0.3), the projected share at footprint w and at 2 w (one level up) at the
        // same pixel centres; the edges are the 0.5 crossings (linear between pixels); each edge at w is matched to the nearest edge at 2 w
        // within 4 coarse pixels (8 pixels of w). "1 pixel" is read as one pixel AT the level change, i.e. the coarser level's pixel (2 w):
        // a level change happens where the pixel footprint reaches the coarser level. This reading is OUR interpretation of F3 line 217, not
        // an owner statement. Bar: every matched edge moves by <= 1 coarse pixel, at w 4, 16, 64 and 256 m. Unmatched edges (clouds smaller
        // than the coarser level resolves) are printed, not gated (their cover is the cover test's).
        [TestMethod]
        public void ACloudEdgeMovesAtMostOnePixelAtALevelChange()
        {
            Assert.IsTrue(EdgeMoves(Field, "product"), "every matched cloud edge moves by <= 1 coarse pixel at a level change");
        }

        // Prints the edge statistics per level change; true if no matched edge moves by more than 1 coarse pixel.
        internal static bool EdgeMoves(DensityFieldSlice f, string label)
        {
            FieldType cu = f.Types[0];
            const int Px = 300, Transects = 20;
            bool ok = true;
            f.ForcedCover = new[] { 0.3f, 0f };
            try
            {
                foreach (float w in new[] { 4f, 16f, 64f, 256f })
                {
                    var moves = new System.Collections.Generic.List<double>();
                    int unmatched = 0;
                    for (int tr = 0; tr < Transects; tr++)
                    {
                        float y = -20000f + tr * 997f, x0 = -20000f + tr * 311f;
                        var a = new double[Px];
                        var b = new double[Px];
                        double tau;
                        for (int i = 0; i < Px; i++)
                        {
                            a[i] = DensityFieldSliceTests.ProjectedShare(f, cu, x0 + (i + 0.5f) * w, y, w, out tau);
                            b[i] = DensityFieldSliceTests.ProjectedShare(f, cu, x0 + (i + 0.5f) * w, y, 2f * w, out tau);
                        }
                        var ea = Crossings(a);
                        var eb = Crossings(b);
                        foreach (double e in ea)
                        {
                            double best = double.MaxValue;
                            foreach (double g in eb) best = Math.Min(best, Math.Abs(g - e));
                            // in coarse pixels
                            if (best <= 8.0) moves.Add(0.5 * best);
                            else unmatched++;
                        }
                    }
                    moves.Sort();
                    double p95 = moves.Count > 0 ? moves[(int)(0.95 * (moves.Count - 1))] : 0, max = moves.Count > 0 ? moves[moves.Count - 1] : 0;
                    int over = 0;
                    foreach (double m in moves) if (m > 1.0) over++;
                    Console.WriteLine(label + " w " + w + " -> " + 2f * w + ": matched edges " + moves.Count + ", moved > 1 coarse px " + over + ", p95 " + F(p95)
                                      + " coarse px, max " + F(max) + "; unmatched " + unmatched);
                    ok &= over == 0;
                }
            }
            finally
            {
                f.ForcedCover = null;
            }
            return ok;
        }

        // EDGE DIAGNOSIS: the edge statistics with the billows on (product) and off (BillowAmp 0: no billow fade between levels), one run.
        [TestMethod, TestCategory("Explore")]
        public void ExploreEdgeMovesByBillowFade()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            float amp = cu.BillowAmp;
            EdgeMoves(f, "billows on");
            try
            {
                cu.BillowAmp = 0f;
                EdgeMoves(f, "billows off");
            }
            finally
            {
                cu.BillowAmp = amp;
            }
        }

        // The 0.5 crossings of a profile (pixel units, linear between pixel centres).
        private static System.Collections.Generic.List<double> Crossings(double[] p)
        {
            var e = new System.Collections.Generic.List<double>();
            for (int i = 0; i + 1 < p.Length; i++)
                if ((p[i] - 0.5) * (p[i + 1] - 0.5) < 0.0)
                    e.Add(i + (0.5 - p[i]) / (p[i + 1] - p[i]));
            return e;
        }

        // ------------------------------------------------------------------ dome and billow units (TESTS S4 #1, #3, #4)

        // THE DOME is a signed metric distance with a rounded underside (FS8 (2)): with a hand-made footprint read (cover 1/2, g_f = 0),
        // semiL = LowerShare semiH, semiU = semiH - semiL, M_U the hull's lift, z_c = base + M_U + semiL, q the hull's (bare + M_U): (a) on the
        // plateau (large excess, small slope) q = (1 - hv) semiU + M_U above z_c and the normal is vertical up; (b) below the plateau q > 0
        // where F < 1 + .., q < 0 outside, (nh, nv) a unit vector; (c) the plateau starts at dm = rC (e / (G FootScale) = rC); (d) below z_c on
        // the plateau q = (1 - |hv|) semiL + M_U with the normal down, and q <= 0 at the base (the hull's lowest point at or above the base);
        // (e) NO SHELF: at the rim (dm = 0.1 rC) the base height lies outside the dome (q < 0) while
        // z_c lies inside: the dome is widest above the base.
        [TestMethod]
        public void TheDomeIsASignedMetricDistanceWithAPlateau()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            float baseM, semiH, rim, e, q, nh, nv, ramp;
            cu.ThresholdCoverOverride = 0.5f;   // g_f = 0 for the hand-made reads
            try
            {
                var plateau = new[] { -1f, 1e-6f, 0f, 0f };
                f.Dome(cu, 0.5f, plateau, 0f, out baseM, out semiH, out rim, out e, out q, out nh, out nv, out ramp);
                // FS14: the hull's lift at the dome's own ErosionUnit(S) (the size dome; S = 0 gives ErosionUnit)
                float liftM = cu.BillowAmp * f.LastErosionUnit * semiH;
                float semiL = cu.LowerShare * semiH, semiU = semiH - semiL, zc = baseM + liftM + semiL;
                // (a) (q is the hull's: the bare dome's + M_U)
                f.Dome(cu, 0.5f, plateau, zc + 0.5f * semiU, out baseM, out semiH, out rim, out e, out q, out nh, out nv, out ramp);
                Console.WriteLine("plateau: semiH " + F(semiH) + " semiL " + F(semiL) + " M_U " + F(liftM) + " rC " + F(rim) + " q at hv 1/2 " + F(q) + " normal ("
                                  + F(nh) + ", " + F(nv) + "), rim ramp " + F(ramp));
                Assert.AreEqual(0.5f * semiU + liftM, q, 1e-3f * semiH);
                Assert.AreEqual(0f, nh, 1e-6f);
                Assert.AreEqual(1f, nv, 1e-6f);
                Assert.AreEqual(cu.RimKnee * semiU, ramp, 1e-3f * semiH, "the ramp at the top: RimKnee semiU");
                // (b) below the plateau: dm = 0.5 rC at z_c and z_c + 1.3 semiU (inside / outside of the hull: sqrt(0.25 + 1.69) > 1 by more
                // than M_U)
                float g = 0.5f * rim * 0.03f * cu.FootScale;
                var fp = new[] { -g, 0.03f, 0f, 0f };
                f.Dome(cu, 0.5f, fp, zc, out baseM, out semiH, out rim, out e, out q, out nh, out nv, out ramp);
                Assert.IsTrue(q > 0f, "inside: q " + q);
                Assert.AreEqual(1f, nh * nh + nv * nv, 1e-4f);
                f.Dome(cu, 0.5f, fp, zc + 1.3f * semiU, out baseM, out semiH, out rim, out e, out q, out nh, out nv, out ramp);
                Assert.IsTrue(q < 0f, "outside: q " + q);
                Assert.AreEqual(1f, nh * nh + nv * nv, 1e-4f);
                // (c) the plateau's start
                f.Dome(cu, 0.5f, new[] { -1.001f * rim * 0.03f * cu.FootScale, 0.03f, 0f, 0f }, zc + 0.3f * semiU, out baseM, out semiH, out rim, out e, out q,
                    out nh, out nv, out ramp);
                Assert.AreEqual(0f, nh, 1e-6f, "on the plateau beyond dm = rC");
                // (d) the underside on the plateau
                f.Dome(cu, 0.5f, plateau, zc - 0.5f * semiL, out baseM, out semiH, out rim, out e, out q, out nh, out nv, out ramp);
                Assert.AreEqual(0.5f * semiL + liftM, q, 1e-3f * semiH);
                Assert.AreEqual(-1f, nv, 1e-6f, "the normal points down below z_c");
                f.Dome(cu, 0.5f, plateau, baseM, out baseM, out semiH, out rim, out e, out q, out nh, out nv, out ramp);
                Console.WriteLine("hull q at the base (core): " + F(q));
                Assert.IsTrue(q <= 1e-3f * semiH, "the hull's lowest point is at or above the base: q " + q);
                // (e) the rim: lifted off the base level
                var rimRead = new[] { -0.1f * rim * 0.03f * cu.FootScale, 0.03f, 0f, 0f };
                float qBase, qMid;
                f.Dome(cu, 0.5f, rimRead, baseM, out baseM, out semiH, out rim, out e, out qBase, out nh, out nv, out ramp);
                f.Dome(cu, 0.5f, rimRead, zc, out baseM, out semiH, out rim, out e, out qMid, out nh, out nv, out ramp);
                Console.WriteLine("rim at dm 0.1 rC: q at the base " + F(qBase) + ", at z_c " + F(qMid));
                Assert.IsTrue(qBase < 0f && qMid > 0f, "the rim is lifted: widest above the base");
            }
            finally
            {
                cu.ThresholdCoverOverride = float.NaN;
            }
        }

        // THE EROSION (BillowDisp, FS8 (2); bars written before the measurement): over 20 000 points above the wisp zone (a = 1), amplitude
        // 10 m: (i) d <= 0 everywhere at w 0.1, 1, 4, 16 m (no point lifted: 0 violations); (ii) the mean at w 0.1 within 3 % of the analytic
        // -amp g_e sum_k s_k B(0) (B(0) the volume's mean billowy erosion); (iii) the means at w 1, 4, 16 m within 5 % of the mean at w 0.1
        // (the mean erosion is kept at every footprint); (iv) three-dimensional: the rms change over a quarter period in z > 0.1 |mean|;
        // (v) far (w = 64 voxels of the coarsest read, every read faded): d is the analytic mean within 1e-4 relative.
        [TestMethod]
        public void TheErosionIsThreeDimensionalOnlyLowersAndKeepsItsMean()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            const float amp = 10f;
            double sumS = 0;
            for (int k = 0; k < DensityFieldSlice.BillowOctaves; k++) sumS += DensityFieldSlice.BillowScale[k];
            double analytic = -amp * f.Billow.ErosionGain * sumS * f.Billow.ErodeMeanB[0];
            float zLo = cu.BaseM + cu.WispHeight * (cu.TopM - cu.BaseM);
            int lifted = 0;
            double mean0 = 0, zVar = 0;
            bool keep = true;
            foreach (float w in new[] { 0.1f, 1f, 4f, 16f })
            {
                var r = new Random(13);
                double sum = 0;
                const int n = 20000;
                for (int i = 0; i < n; i++)
                {
                    float x = 5000f * (float)r.NextDouble(), y = 5000f * (float)r.NextDouble(), z = zLo + (cu.TopM - zLo) * (float)r.NextDouble();
                    float d = f.BillowDisp(cu, x, y, z, cu.BaseM, amp, w);
                    sum += d;
                    if (d > 0f) lifted++;
                    if (w == 0.1f && i < 500)
                    {
                        float d2 = f.BillowDisp(cu, x, y, z + 0.25f * cu.BillowPeriodM, cu.BaseM, amp, w);
                        zVar += (d - d2) * (d - d2) / 500.0;
                    }
                }
                double mean = sum / n;
                if (w == 0.1f) mean0 = mean;
                else keep &= Math.Abs(mean - mean0) <= 0.05 * Math.Abs(mean0);
                Console.WriteLine("w " + w + ": mean erosion " + F(mean) + " m (analytic " + F(analytic) + ")");
            }
            float wFar = 64f * cu.BillowPeriodM / f.Billow.Size;
            float dFar = f.BillowDisp(cu, 123f, 456f, cu.BaseM + 50f, cu.BaseM, amp, wFar);
            Console.WriteLine("gain " + F(f.Billow.ErosionGain) + ", B(0) " + F(f.Billow.ErodeMeanB[0]) + ", W(0) " + F(f.Billow.ErodeMeanW[0]) + "; lifted points "
                              + lifted + "; rms change over a quarter period in z " + F(Math.Sqrt(zVar)) + "; at w " + F(wFar) + ": " + F(dFar));
            Assert.AreEqual(0, lifted, "the erosion never lifts");
            Assert.IsTrue(Math.Abs(mean0 - analytic) <= 0.03 * Math.Abs(analytic), "mean at w 0.1 vs analytic: " + mean0 + " vs " + analytic);
            Assert.IsTrue(keep, "the mean erosion is kept across footprints");
            Assert.IsTrue(Math.Sqrt(zVar) > 0.1 * Math.Abs(mean0), "varies over z");
            Assert.AreEqual(analytic, dFar, 1e-4 * Math.Abs(analytic), "far: the faded reads give the mean");
        }

        // THE BILLOW VOLUME: the R channel rank-equalised (mean 0.5 within 0.005, the 8 deciles within 0.01 of their value), its level-1 mip
        // the 2 x 2 x 2 box mean of level 0 (within one 8-bit step), the curl channels centred (mean 0.5 within 0.01).
        [TestMethod]
        public void TheBillowVolumeIsRankedWithBoxMips()
        {
            BillowVolume b = Field.Billow;
            int n = b.Size, n3 = n * n * n;
            byte[] l0 = b.Mips[0], l1 = b.Mips[1];
            var hist = new int[10];
            double mean = 0, cx = 0;
            for (int i = 0; i < n3; i++)
            {
                mean += l0[4 * i] / 255.0 / n3;
                cx += l0[4 * i + 2] / 255.0 / n3;
                hist[Math.Min(9, l0[4 * i] * 10 / 256)]++;
            }
            int worstMip = 0, h = n / 2;
            for (int z = 0; z < h; z += 7)
                for (int y = 0; y < h; y += 5)
                    for (int x = 0; x < h; x++)
                    {
                        int s = 0;
                        for (int dz = 0; dz < 2; dz++)
                            for (int dy = 0; dy < 2; dy++)
                                for (int dx = 0; dx < 2; dx++)
                                    s += l0[4 * (((2 * z + dz) * n + 2 * y + dy) * n + 2 * x + dx)];
                        worstMip = Math.Max(worstMip, Math.Abs(l1[4 * ((z * h + y) * h + x)] * 8 - s) / 8 + 0);
                    }
            int cum = 0;
            double worstDecile = 0;
            for (int k = 0; k < 9; k++)
            {
                cum += hist[k];
                worstDecile = Math.Max(worstDecile, Math.Abs(cum / (double)n3 - (k + 1) / 10.0));
            }
            Console.WriteLine("R mean " + F(mean) + ", worst decile " + F(worstDecile) + ", curl x mean " + F(cx) + ", worst mip difference " + worstMip + " steps");
            Assert.AreEqual(0.5, mean, 0.005);
            Assert.IsTrue(worstDecile <= 0.01, "rank-equalised");
            Assert.AreEqual(0.5, cx, 0.01);
            Assert.IsTrue(worstMip <= 1, "box mip");
        }

        // ------------------------------------------------------------------ owner rules (TESTS S4 #9)

        // ONE CODE FOR ALL TYPES: a copy of the Cu type's parameters under the Sc index and name gives the same share everywhere (the form
        // reads parameters only; no branch on the type).
        [TestMethod]
        public void EveryTypeUsesTheSameCode()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0], twin = new FieldType();
            foreach (System.Reflection.FieldInfo fi in typeof(FieldType).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                                                                                   | System.Reflection.BindingFlags.NonPublic))
                if (!fi.IsInitOnly) fi.SetValue(twin, fi.GetValue(cu));
            twin.Index = 1;
            twin.Name = "Sc";
            var r = new Random(23);
            int differ = 0;
            for (int i = 0; i < 20000; i++)
            {
                float x = -20000f + 20000f * (float)r.NextDouble(), y = -20000f + 20000f * (float)r.NextDouble();
                float z = cu.BaseM - 10f + (cu.TopM - cu.BaseM + 20f) * (float)r.NextDouble();
                float w = (float)Math.Pow(2.0, -3.0 + 15.0 * r.NextDouble()), cover = (float)r.NextDouble();
                float a = f.DomeShare(cu, cover, x, y, z, w, 0f, 0.5f, false), b = f.DomeShare(twin, cover, x, y, z, w, 0f, 0.5f, false);
                if (Math.Abs(a - b) > 0f) differ++;
            }
            Console.WriteLine("points differing " + differ + " of 20000");
            Assert.AreEqual(0, differ);
        }

        // SAME N NEAR AND FAR, NO HAND-OVER TO THE MAP VALUE: (a) at a far footprint (256 m, far weight 1 at cover 0.3) the share still
        // follows the footprint field (points of the same map cover differ: sd > 0.02; at 2 km the field's band, <= 1.9 km, is averaged out
        // and the share is the map's f by construction), (b) c is continuous in w through the near / far blend (|c(w) - c(1.02 w)| <= 0.05 over w 1 m .. 8 km
        // at 2000 points; a switch would jump), (c) the result does not depend on the evaluation order (no state across samples: no object
        // lists built from neighbours).
        [TestMethod]
        public void TheSameFieldServesNearAndFar()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            var r = new Random(31);
            float z = cu.BaseM + 0.2f * (cu.TopM - cu.BaseM);
            // (a)
            double s = 0, s2 = 0;
            for (int i = 0; i < 400; i++)
            {
                float c = f.DomeShare(cu, 0.3f, (float)r.NextDouble() * 4f * f.Foot.PeriodM, (float)r.NextDouble() * 4f * f.Foot.PeriodM, z, 256f, 0f, 0f, false);
                s += c;
                s2 += c * c;
            }
            double sd = Math.Sqrt(Math.Max(s2 / 400 - (s / 400) * (s / 400), 0));
            Console.WriteLine("w 256 m, cover 0.3: share mean " + F(s / 400) + " sd " + F(sd));
            Assert.IsTrue(sd > 0.02, "far share follows the field, not one map value: sd " + sd);
            // (b)
            double worstJump = 0;
            for (int i = 0; i < 2000; i++)
            {
                float x = (float)r.NextDouble() * 4f * f.Foot.PeriodM, y = (float)r.NextDouble() * 4f * f.Foot.PeriodM;
                float zz = cu.BaseM + (float)r.NextDouble() * (cu.TopM - cu.BaseM), cover = 0.1f + 0.8f * (float)r.NextDouble();
                float w = (float)Math.Pow(2.0, 13.0 * r.NextDouble());
                float a = f.DomeShare(cu, cover, x, y, zz, w, 0f, 0f, false), b = f.DomeShare(cu, cover, x, y, zz, 1.02f * w, 0f, 0f, false);
                worstJump = Math.Max(worstJump, Math.Abs(a - b));
            }
            Console.WriteLine("worst |c(w) - c(1.02 w)| " + F(worstJump));
            Assert.IsTrue(worstJump <= 0.05, "no switch in w: " + worstJump);
            // (c)
            var pts = new float[500 * 4];
            for (int i = 0; i < pts.Length; i++) pts[i] = (float)r.NextDouble();
            var first = new float[500];
            float clear;
            for (int i = 0; i < 500; i++)
                first[i] = f.Sample(-9000f + 5000f * pts[4 * i], -9000f + 5000f * pts[4 * i + 1], cu.BaseM + 190f * pts[4 * i + 2], 0.1f + 100f * pts[4 * i + 3], 0f, 0f, 0f, 1f, 0f, out clear).CVol;
            for (int i = 499; i >= 0; i--)
                Assert.AreEqual(first[i], f.Sample(-9000f + 5000f * pts[4 * i], -9000f + 5000f * pts[4 * i + 1], cu.BaseM + 190f * pts[4 * i + 2], 0.1f + 100f * pts[4 * i + 3], 0f,
                    0f, 0f, 1f, 0f, out clear).CVol, "order-independent sample " + i);
        }

        // The chords of the footprint set {g < g_f} along the field's rows (level 0, one period, Cu): the mean chord, the length-weighted mean
        // chord (the chord through a random cloudy point) and the Rice level-crossing mean chord 2 pi f exp(g_f^2 / 2) / sqrt(lambda_2).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFootprintChords()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            const int n = 2048;
            float px = f.Foot.PeriodM / n;
            var g = new float[n * n];
            var fp = new float[4];
            for (int j = 0; j < n; j += 8)
                for (int i = 0; i < n; i++)
                {
                    f.FootAt(cu, (i + 0.5f) * px, (j + 0.5f) * px, 0.1f, fp);
                    g[j * n + i] = fp[0];
                }
            double sumG2 = 0;
            int cnt = 0;
            for (int j = 0; j < n; j += 8)
                for (int i = 0; i < n; i++)
                {
                    double d = (g[j * n + (i + 1) % n] - g[j * n + (i + n - 1) % n]) / (2.0 * px);
                    sumG2 += d * d;
                    cnt++;
                }
            double lambda2 = sumG2 / cnt;
            Console.WriteLine("px " + F(px) + " m; lambda2 (central diff) " + lambda2.ToString("E3", CultureInfo.InvariantCulture) + "; GMean0 " + F(f.Foot.GMean0)
                              + "; layer Cu " + F(cu.BaseM) + ".." + F(cu.TopM) + ", Sc " + F(f.Types[1].BaseM) + ".." + F(f.Types[1].TopM));
            foreach (float cover in new[] { 0.1f, 0.3f, 0.5f, 0.7f, 0.9f })
            {
                float gf = FootprintField.NormalQuantile(cover);
                double s1 = 0, s2 = 0;
                int chords = 0;
                for (int j = 0; j < n; j += 8)
                {
                    int start = -1;
                    for (int i = 0; i < 2 * n; i++)
                    {
                        bool inside = g[j * n + i % n] < gf;
                        if (inside && start < 0 && i > 0 && !(g[j * n + (i - 1) % n] < gf)) start = i;
                        if (!inside && start >= 0)
                        {
                            if (start < n)
                            {
                                double len = (i - start) * px;
                                s1 += len;
                                s2 += len * len;
                                chords++;
                            }
                            start = -1;
                        }
                    }
                }
                double rice = 2.0 * Math.PI * cover * Math.Exp(0.5 * gf * gf) / Math.Sqrt(lambda2);
                Console.WriteLine("cover " + F(cover) + ": chords " + chords + ", mean " + F(s1 / chords) + " m, length-weighted " + F(s2 / s1) + " m, Rice " + F(rice)
                                  + " m, Rice (spectral lambda_2) " + F(f.Foot.MeanChordM(cover) / cu.FootScale) + " m");
            }
            foreach (FieldType t in f.Types)
                foreach (float cover in new[] { 0.25f, 0.5f, 0.7f, 0.9f })
                {
                    float semiH = DensityFieldSlice.TopShare(t, cover, 0f) * t.TopFill * (t.TopM - t.BaseM), rim = DensityFieldSlice.RimM(t, cover);
                    Console.WriteLine(t.Name + " cover " + F(cover) + ": semiH (c = 0) " + F(semiH) + " m, rC " + F(rim) + " m, body aspect rC / semiH " + F(rim / semiH)
                                      + "; billow period " + F(t.BillowPeriodM) + " m, amplitude / lobe " + F(t.BillowAmp * semiH / t.BillowPeriodM));
                }
        }
    }
}
