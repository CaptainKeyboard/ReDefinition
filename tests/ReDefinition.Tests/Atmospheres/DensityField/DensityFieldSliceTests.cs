using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 FS1 (DECISIONS D-FIELD-1): the CPU twin of the one density field. Cover across footprint levels (FEATURE-PLAN F3 test "cover
    // differs by no more than 2 % between levels"; L-a / L-c), flat base and narrowing head, the stub weather map, no tiling at the tile
    // period, per-band advection, the safety of the clear-distance skip, the stand-in light's pieces, D3-P05's floor cap. The GPU numbers
    // (cost, pictures, twin parity) are the player scene fs1-field's.
    [TestClass]
    public class DensityFieldSliceTests
    {
        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private static DensityFieldSlice field;

        internal static DensityFieldSlice Field
        {
            get
            {
                if (field == null)
                {
                    // FS13 (2): the product's sheet (W-v s_v 3.5)
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa,
                        ScaleSheet.ProductVariant);
                    StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
                    field = DensityFieldSlice.Build(stub);
                }
                return field;
            }
        }

        private static DensityFieldSlice fs5Field;

        // The fs5form knob's field (the FS5 N with its heap texture, tiles, threshold rows and cover tables), for the tests of those parts.
        internal static DensityFieldSlice Fs5Field
        {
            get
            {
                if (fs5Field == null)
                {
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa,
                        VerticalScaleVariant.WidthHorizontalSv30);
                    StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
                    fs5Field = DensityFieldSlice.Build(stub, configure: f => f.HeapProfileForm = true, calibrateUnion: false);
                }
                return fs5Field;
            }
        }

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static float U(Random r, float lo, float hi)
        {
            return lo + (float)r.NextDouble() * (hi - lo);
        }

        // Mean realised cover c_vol and mean extinction c k over n random points of a square region at height z, footprint w (vertical ray).
        private static void Means(DensityFieldSlice f, float x0, float y0, float side, float z, float w, int n, int seed, out double cover,
            out double ext)
        {
            var r = new Random(seed);
            double c = 0, e = 0;
            float clear;
            for (int i = 0; i < n; i++)
            {
                CoverageSample s = f.Sample(U(r, x0, x0 + side), U(r, y0, y0 + side), z, w, 0f, 0f, 0f, 1f, 0f, out clear);
                c += s.CVol;
                e += s.CVol * s.K;
            }
            cover = c / n;
            ext = e / n;
        }

        // ------------------------------------------------------------------ the Cu cells: clustered, a size spread, no lattice

        // The dome N's cumulus mask (FieldPatternStats.CuMask on the product field) near the base and in the layer's lower part.
        [TestMethod]
        public void TheCumulusCellsAreClusteredWithASizeSpreadAndNoFixedSpacing()
        {
            const int n = 512;
            const float px = 6f;
            FieldPatternStats.Result atBase = null;
            foreach (float zr in new[] { 0.05f, 0.4f })
            {
                bool[] m = FieldPatternStats.CuMask(Field, -9000f, -9000f, n, px, zr);
                FieldPatternStats.Result r = FieldPatternStats.Measure(m, n, px, 96.0, 12.0, 400.0);
                Console.WriteLine("z_rel " + zr + ": " + r);
                Console.WriteLine("  sizes " + r.SizeHistogram);
                Console.WriteLine("  spectrum " + r.Spectrum);
                if (zr == 0.05f) atBase = r;
            }
            Assert.IsNotNull(atBase);
            Assert.IsTrue(atBase.ClarkEvansR <= 1.0, "clustered or random, not a lattice: R " + atBase.ClarkEvansR);
            Assert.IsTrue(atBase.PeakRatio < 1.5, "no spectral peak at a fixed spacing: " + atBase.PeakRatio);
            Assert.IsTrue(atBase.P95OverMedianArea > 8.0, "many small, few large: p95 / median area " + atBase.P95OverMedianArea);
        }

        // The scene's 4 096 parity points (same generator) through the 8-bit filter twin against the float twin (the size of the parity
        // differences the hardware filter's weight precision alone makes on the dome N).
        [TestMethod, TestCategory("Explore")]
        public void ExploreEightBitFilterTwinAgainstFloatTwin()
        {
            DensityFieldSlice f = Field;
            var r = new Random(17);
            const int n = 4096;
            var pts = new float[n, 4];
            float[] ws = { 0.2f, 4f, 64f, 512f };
            for (int i = 0; i < n; i++)
            {
                FieldType t = f.Types[i % 2];
                pts[i, 0] = t.Index == 0 ? (float)(-10000 + 30000 * r.NextDouble()) : (float)(30000 + 20000 * r.NextDouble());
                pts[i, 1] = t.Index == 0 ? (float)(-10000 + 20000 * r.NextDouble()) : (float)(-12000 + 12000 * r.NextDouble());
                pts[i, 2] = (float)(t.BaseM - 10 + (t.TopM - t.BaseM + 20) * r.NextDouble());
                pts[i, 3] = ws[(i / 2) % ws.Length];
            }
            var fc = new float[n];
            var fk = new float[n];
            var fx = new float[n];
            float clear;
            f.SetFilterEmulation(0, true);
            for (int i = 0; i < n; i++)
            {
                CoverageSample s = f.Sample(pts[i, 0], pts[i, 1], pts[i, 2], pts[i, 3], 0f, 0f, 0f, 1f, 0f, out clear);
                fc[i] = s.CVol;
                fk[i] = s.CVol * s.K;
                fx[i] = f.LastType >= 0 ? f.LastX : float.NaN;
            }
            foreach (var mode in new[] { new { Bits = 8, Round = true }, new { Bits = 8, Round = false }, new { Bits = 6, Round = true } })
            {
                f.SetFilterEmulation(mode.Bits, mode.Round);
                double cMax = 0, cSum = 0, extMax = 0, dxMax = 0, fSum = 0, fBias = 0;
                int cN = 0, fN = 0, fOver = 0, cMaxAt = -1;
                for (int i = 0; i < n; i++)
                {
                    CoverageSample s = f.Sample(pts[i, 0], pts[i, 1], pts[i, 2], pts[i, 3], 0f, 0f, 0f, 1f, 0f, out clear);
                    double dc = Math.Abs(s.CVol - fc[i]);
                    if (pts[i, 3] >= 64f)
                    {
                        if (dc > cMax)
                        {
                            cMax = dc;
                            cMaxAt = i;
                        }
                        cSum += dc;
                        cN++;
                        if (s.CVol > 0.05f && fc[i] > 0.05f) extMax = Math.Max(extMax, Math.Abs(s.CVol * s.K - fk[i]) / Math.Max(fk[i], 1e-6f));
                        if (f.LastType >= 0 && !float.IsNaN(fx[i])) dxMax = Math.Max(dxMax, Math.Abs(f.LastX - fx[i]));
                    }
                    else
                    {
                        fSum += dc;
                        fBias += s.CVol - fc[i];
                        fN++;
                        if (dc > 0.02) fOver++;
                    }
                }
                Console.WriteLine(mode.Bits + "-bit " + (mode.Round ? "round" : "truncate") + " vs float twin: coarse max |dc| " + F(cMax) + " (point " + cMaxAt +
                                  ", w " + (cMaxAt >= 0 ? pts[cMaxAt, 3] : 0) + "), coarse mean " + F(cSum / cN) + ", coarse max rel d extinction " + F(extMax) +
                                  ", coarse max dx " + F(dxMax) + "; fine mean |dc| " + F(fSum / fN) + ", fine bias " + F(fBias / fN) + ", fine share > 0.02 " +
                                  F(fOver / (double)fN));
            }
            f.SetFilterEmulation(0, true);
        }

        // FS6 (FS5-CHECK 1): the cause of stage_dump.z_jittered_max_abs_diff 0.01275 (FS3 0.00087). The scene compares the GPU's jittered
        // profile height z_p = clamp01(z_s + ZJitter x Perlin) with the twin's at the GPU's own q and lods. Two inputs differ: z_s through the
        // element span's strength read (a heap read at max(SpanLod, lod H), smoothstep of heap / SpanSigma) and the jitter's tile-A Perlin
        // read. At the scene's parity points: max |dz_p| of the twin with the span's heap value offset by the measured GPU heap-read
        // difference (+-0.0112, heap_blended_centred_max_abs_diff), of the 8-bit filter twin against the float twin split into the span
        // part and the jitter part, and the same without the span (FS3's form).

        // FS5 1c parity: the keyed cover table's sensitivity to the table x (the GPU's N read differs from the CPU by up to 0.012, as in FS3)
        // per table build (samples, key bins): at the parity points, coarse mean |dc| for x +-0.012 and for the 8-bit filter twin; and the
        // gate's layer-mean cover at w 128 / 512 m (cu_field, cu_high, sc_deck, 8 heights x 12 000 points). FS5_TABLE_ONLY filters by name.

        // ------------------------------------------------------------------ the stub weather map

        [TestMethod]
        public void TheStubMapHasTheFieldTheHighRegionAndTheDeck()
        {
            FieldWeatherMap m = Field.Map;
            var v = new float[4];
            m.Sample(0f, -2000f, v);
            Assert.IsTrue(v[0] > 0.03f && v[0] < 0.6f, "Cu field at the ground view (FS3 mesoscale: 0.30 x M, M in 0.15 .. 1.9): " + v[0]);
            Assert.AreEqual(0.0, v[1], 1e-6);
            // FS3 mesoscale organisation: over a 100 km window of the Cu field the mean stays near 0.30 and the cover is organised (spread)
            double sum = 0, sum2 = 0;
            int n = 0;
            for (float y = -100000f; y < 0f; y += 1000f)
                for (float x = -150000f; x < -50000f; x += 1000f)
                {
                    m.Sample(x, y, v);
                    sum += v[0];
                    sum2 += v[0] * v[0];
                    n++;
                }
            double mean = sum / n, sd = Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
            Console.WriteLine("Cu field 100 km window: mean " + F(mean) + ", std " + F(sd));
            Assert.IsTrue(mean > 0.2 && mean < 0.36, "mean Cu near 0.30: " + mean);
            Assert.IsTrue(sd > 0.06, "mesoscale organisation present: std " + sd);
            m.Sample(FieldWeatherMap.HighX, FieldWeatherMap.HighY, v);
            Assert.AreEqual(0.70, v[0], 0.02, "high-cover region");
            m.Sample(FieldWeatherMap.DeckX, FieldWeatherMap.DeckY, v);
            Assert.AreEqual(0.0, v[0], 0.01, "no Cu in the deck");
            // FS5 (8b): the deck has closed cells: inside its core (half the semi-axes) the cover reaches 0.95 in the cells and falls toward
            // 0.95 (1 - DeckWallDepth) on the edges; FS4's flat deck was 0.95 everywhere
            double dMax = 0, dMin = 1, dSum = 0;
            int dn = 0;
            for (float y = FieldWeatherMap.DeckY - 0.5f * FieldWeatherMap.DeckB; y <= FieldWeatherMap.DeckY + 0.5f * FieldWeatherMap.DeckB; y += 500f)
                for (float x = FieldWeatherMap.DeckX - 0.5f * FieldWeatherMap.DeckA; x <= FieldWeatherMap.DeckX + 0.5f * FieldWeatherMap.DeckA; x += 500f)
                {
                    m.Sample(x, y, v);
                    dMax = Math.Max(dMax, v[1]);
                    dMin = Math.Min(dMin, v[1]);
                    dSum += v[1];
                    dn++;
                }
            Console.WriteLine("deck core: max " + F(dMax) + ", min " + F(dMin) + ", mean " + F(dSum / dn));
            Assert.AreEqual(0.95, dMax, 0.01, "deck cells at the deck cover");
            Assert.IsTrue(dMin < 0.95 * (1.0 - 0.5 * FieldWeatherMap.DeckWallDepth), "closed-cell edges inside the deck: min " + dMin);
            Assert.IsTrue(dSum / dn > 0.8, "mostly closed deck: mean " + dSum / dn);
            float cu, sc, wx, wy;
            FieldWeatherMap.Paint(FieldWeatherMap.DeckX, FieldWeatherMap.DeckY, out cu, out sc, out wx, out wy, true, false);
            Assert.AreEqual(0.95, sc, 0.01, "without the deck cells (formoff): FS4's flat deck");
        }

        // S0 FS4 (6), FS3-CHECK 4: the open cells are less regular than FS3's stratified honeycomb (one jittered point per 12 km cell), their
        // mean size lies in the sourced range (Wood and Hartmann 2006: aspect ratio 30:1-40:1 on the stub's 345 m body boundary layer), and
        // the walls vary in width and are broken. Cell areas by rasterising the nearest-point id over a 320 km window (cells touching the
        // window edge dropped); the old pattern measured the same way.
        [TestMethod]
        public void TheMesoscaleCellsAreIrregularInTheSourcedSizeRangeWithVaryingBrokenWalls()
        {
            const float w = 320000f, step = 400f;
            var areaNew = new Dictionary<long, int>();
            var areaOld = new Dictionary<long, int>();
            var edgeNew = new HashSet<long>();
            var edgeOld = new HashSet<long>();
            double wSum = 0, wSum2 = 0, lineN = 0, broken = 0;
            int n = (int)(w / step);
            for (int jy = 0; jy < n; jy++)
                for (int ix = 0; ix < n; ix++)
                {
                    float x = -0.5f * w + (ix + 0.5f) * step, y = -0.5f * w + (jy + 0.5f) * step;
                    bool edge = ix == 0 || jy == 0 || ix == n - 1 || jy == n - 1;
                    long id;
                    float width, open, gap;
                    FieldWeatherMap.OpenCellWall(x, y, out id, out width, out open, out gap);
                    int c;
                    areaNew.TryGetValue(id, out c);
                    areaNew[id] = c + 1;
                    if (edge) edgeNew.Add(id);
                    if (gap < 0.05f)
                    {
                        wSum += width;
                        wSum2 += width * width;
                        lineN++;
                        if (open < 0.5f) broken++;
                    }
                    long oldId = OldStratifiedCell(x, y);
                    areaOld.TryGetValue(oldId, out c);
                    areaOld[oldId] = c + 1;
                    if (edge) edgeOld.Add(oldId);
                }
            double meanNew, cvNew, meanOld, cvOld;
            int cellsNew = AreaStats(areaNew, edgeNew, step, out meanNew, out cvNew);
            int cellsOld = AreaStats(areaOld, edgeOld, step, out meanOld, out cvOld);
            double sizeNew = Math.Sqrt(meanNew), wMean = wSum / lineN, wCv = Math.Sqrt(Math.Max(0, wSum2 / lineN - wMean * wMean)) / wMean;
            Console.WriteLine("open cells: new " + cellsNew + " cells, sqrt(mean area) " + F(sizeNew / 1000.0) + " km, area CV " + F(cvNew) +
                              "; old stratified " + cellsOld + " cells, sqrt(mean area) " + F(Math.Sqrt(meanOld) / 1000.0) + " km, area CV " + F(cvOld) +
                              "; wall width factor mean " + F(wMean) + ", CV " + F(wCv) + "; broken share of the wall lines " + F(broken / lineN));
            Assert.IsTrue(sizeNew > 0.9 * FieldWeatherMap.CellSizeMinM && sizeNew < 1.1 * FieldWeatherMap.CellSizeMaxM, "cell size in the sourced range: " + sizeNew);
            Assert.IsTrue(cvNew > 1.2 * cvOld, "cells less regular than the stratified honeycomb: CV " + cvNew + " vs " + cvOld);
            Assert.IsTrue(wCv > 0.15, "wall width varies: CV " + wCv);
            double share = broken / lineN;
            Assert.IsTrue(share > 0.08 && share < 0.4, "walls broken over part of their length: " + share);
        }

        // FS3's pattern: one jittered point per 12 km cell (seed Seed + 57, Hash components 1 and 2), the nearest point's cell.
        private static long OldStratifiedCell(float x, float y)
        {
            const float cellM = 12000f;
            uint seed = FieldWeatherMap.Seed + 57u;
            int ci = (int)Math.Floor(x / cellM), cj = (int)Math.Floor(y / cellM);
            float best = float.MaxValue;
            long id = 0;
            for (int dj = -2; dj <= 2; dj++)
                for (int di = -2; di <= 2; di++)
                {
                    int i = ci + di, j = cj + dj;
                    float px = (i + CellularNoise.Hash(seed, i, j, 0, 1u)) * cellM, py = (j + CellularNoise.Hash(seed, i, j, 0, 2u)) * cellM;
                    float d = (px - x) * (px - x) + (py - y) * (py - y);
                    if (d < best)
                    {
                        best = d;
                        id = ((long)i << 32) | (uint)j;
                    }
                }
            return id;
        }

        // Mean area (m^2) and coefficient of variation of the cell areas, cells touching the window edge excluded; returns the cell count.
        private static int AreaStats(Dictionary<long, int> counts, HashSet<long> edge, float step, out double mean, out double cv)
        {
            double s = 0, s2 = 0;
            int k = 0;
            foreach (KeyValuePair<long, int> e in counts)
            {
                if (edge.Contains(e.Key)) continue;
                double a = e.Value * (double)step * step;
                s += a;
                s2 += a * a;
                k++;
            }
            mean = s / k;
            cv = Math.Sqrt(Math.Max(0, s2 / k - mean * mean)) / mean;
            return k;
        }

        // ------------------------------------------------------------------ tiles (the FS5 N's, knob fs5form; the product field bakes none)

        // Information only: guards the retired knob fs5form's tiles, not the product path; D-GF-89.
        [TestMethod, TestCategory("Explore")]
        public void TheFs5TilesAreNormalisedPerChannel()
        {
            DensityFieldSlice f = Fs5Field;
            Assert.IsNull(Field.A, "the product field bakes no tile A");
            // FS8 (2): the heap channels are the footprint read at the heap lod + FootHeapLodOffset (their variance is the footprint field's there)
            for (int c = 0; c < 2; c++)
                Assert.IsTrue(f.HeapVarianceAt(c, 0f) > 0.8f && f.HeapVarianceAt(c, 0f) < 1.02f, "heap channel " + c + ": " + f.HeapVarianceAt(c, 0f));
            foreach (WaveletNoiseTile t in new[] { f.A, f.B })
                for (int c = t == f.A ? 2 : 0; c < 4; c++)
                {
                    // texel variance 1; the trilinear read removes part of the finest structure (WaveletNoiseTile.SampledMoments; the
                    // 4-texel inverted Worley keeps 0.77)
                    Assert.IsTrue(t.MipVariance[c][0] > 0.7f && t.MipVariance[c][0] < 1.02f, "channel " + c + " sampled variance " + t.MipVariance[c][0]);
                }
        }

        [TestMethod]
        public void FromChannelsRejectsWrongSizes()
        {
            Assert.ThrowsException<ArgumentException>(() => WaveletNoiseTile.FromChannels(8, new[] { new float[8], new float[8], new float[8], new float[8] }, 1u));
        }

        // ------------------------------------------------------------------ L-a / L-c: cover equal across footprint levels

        [TestMethod]
        public void CoverIsEqualAcrossFootprintLevels()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0], sc = f.Types[1];
            var regions = new[]
            {
                // FS2: the Cu field region is 20 x 20 km (several clustering scales; the heap texture is no longer one 1.5 km tile)
                new { Name = "cu_field", X = -30000f, Y = -30000f, S = 20000f, T = cu },
                new { Name = "cu_high", X = FieldWeatherMap.HighX - 6000f, Y = FieldWeatherMap.HighY - 6000f, S = 12000f, T = cu },
                new { Name = "sc_deck", X = FieldWeatherMap.DeckX - 2500f, Y = FieldWeatherMap.DeckY - 2500f, S = 5000f, T = sc },
            };
            // The plan's definition (FEATURE-PLAN F3, line 217: "one region from 1 km, 30 km, 300 km; fails if cover differs by more than 2 %
            // between levels or a cloud edge moves by more than 1 pixel at a level change"): the cover is the IMAGE cover. FS8 (3), coordinator
            // decision 2026-12-06 (TEST ALIGNED TO THE PLAN'S IMAGE DEFINITION): the image is the march's optical alpha, 1 - T of the vertical
            // column marched by the march's CPU twin (FieldColumnUnion.MarchAlpha, the scene's march settings) at the footprint w, averaged
            // over the same columns at every footprint; bar 2 % relative to w 0.1 m (unchanged). Before FS8 the test measured the largest
            // zero-step share over 24 heights, a geometric proxy the march does not render (FS7-CHECK 3f). The edge criterion:
            // Fs7FieldTests.ACloudEdgeMovesAtMostOnePixelAtALevelChange. The geometric projected share is printed beside it (no bar).
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(cu.TopM, sc.TopM) - Math.Min(cu.BaseM, sc.BaseM)) / 4f,
            };
            float[] ws = { 0.1f, 1f, 4f, 16f, 64f, 128f, 512f };
            const int Columns = 8000;
            double worst = 0;
            foreach (var reg in regions)
            {
                double alpha0 = 0;
                for (int i = 0; i < ws.Length; i++)
                {
                    var r = new Random(17);
                    double alpha = 0, proj = 0, samples = 0;
                    for (int c = 0; c < Columns; c++)
                    {
                        float x = U(r, reg.X, reg.X + reg.S), y = U(r, reg.Y, reg.Y + reg.S);
                        double ct;
                        int used;
                        alpha += FieldColumnUnion.MarchAlpha(f, x, y, ws[i], rule, out used);
                        samples += used;
                        proj += ProjectedShare(f, reg.T, x, y, ws[i], out ct);
                    }
                    alpha /= Columns;
                    proj /= Columns;
                    samples /= Columns;
                    if (i == 0)
                    {
                        alpha0 = alpha;
                        Console.WriteLine("cover " + reg.Name + " w " + ws[i] + ": image (march alpha) " + F(alpha) + " (" + F(samples) + " samples per column); geometric projected share "
                                          + F(proj));
                        continue;
                    }
                    double rel = (alpha - alpha0) / alpha0;
                    Console.WriteLine("cover " + reg.Name + " w " + ws[i] + ": image (march alpha) " + F(alpha) + " vs " + F(alpha0) + " rel " + F(rel) + " (" + F(samples)
                                      + " samples per column); geometric projected share " + F(proj));
                    worst = Math.Max(worst, Math.Abs(rel));
                }
            }
            Console.WriteLine("worst relative image cover difference " + F(worst));
            Assert.IsTrue(worst <= 0.02, "image cover (march alpha) across levels within 2 %: worst " + worst);
        }

        // FS8 (3) DIAGNOSIS (one explore, no tuning): is the cu_field image drift across footprints (CoverIsEqualAcrossFootprintLevels) the
        // map's cover variation inside the region, or the calibration itself? The image (march alpha, the restated test's estimator) of the
        // cu_field columns at w 0.1 / 16 / 64 / 128 / 512 m (a) on the real map, (b) with the Cu cover forced uniform to the region's mean map
        // cover (Sc empty, as in the calibration); printed with the map cover's mean and spread over the columns.
        [TestMethod, TestCategory("Explore")]
        public void ExploreImageDriftMapVariationVsUniform()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0], sc = f.Types[1];
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(cu.TopM, sc.TopM) - Math.Min(cu.BaseM, sc.BaseM)) / 4f,
            };
            const int Columns = 8000;
            float x0 = -30000f, y0 = -30000f, side = 20000f;
            var m4 = new float[4];
            var rr = new Random(17);
            double mean = 0, m2 = 0, scMean = 0;
            for (int c = 0; c < Columns; c++)
            {
                f.Map.Sample(U(rr, x0, x0 + side), U(rr, y0, y0 + side), m4);
                mean += m4[0];
                m2 += m4[0] * m4[0];
                scMean += m4[1];
            }
            mean /= Columns;
            double sd = Math.Sqrt(Math.Max(m2 / Columns - mean * mean, 0));
            Console.WriteLine("cu_field map Cu cover mean " + F(mean) + " sd " + F(sd) + "; Sc mean " + F(scMean / Columns));
            foreach (bool uniform in new[] { false, true })
            {
                f.ForcedCover = uniform ? new[] { (float)mean, 0f } : null;
                try
                {
                    double a0 = 0;
                    foreach (float w in new[] { 0.1f, 16f, 64f, 128f, 512f })
                    {
                        var r = new Random(17);
                        double a = 0;
                        for (int c = 0; c < Columns; c++)
                        {
                            int used;
                            a += FieldColumnUnion.MarchAlpha(f, U(r, x0, x0 + side), U(r, y0, y0 + side), w, rule, out used);
                        }
                        a /= Columns;
                        if (w < 1f) a0 = a;
                        Console.WriteLine((uniform ? "uniform forced Cu " + F(mean) : "real map") + " w " + w + ": image " + F(a) + " rel " + F((a - a0) / a0));
                    }
                }
                finally
                {
                    f.ForcedCover = null;
                }
            }
        }

        // The projected share of a vertical column at footprint w: the largest c over 24 heights of type t's layer; tau: the column optical
        // depth sum c k dz over those heights.
        internal static double ProjectedShare(DensityFieldSlice f, FieldType t, float x, float y, float w, out double tau)
        {
            const int Heights = 24;
            float clear, dz = (t.TopM - t.BaseM) / Heights;
            double m = 0;
            tau = 0;
            for (int k = 0; k < Heights; k++)
            {
                CoverageSample s = f.Sample(x, y, t.BaseM + (k + 0.5f) * dz, w, 0f, 0f, 0f, 1f, 0f, out clear);
                m = Math.Max(m, s.CVol);
                tau += s.CVol * s.K * dz;
            }
            return m;
        }

        // Diagnosis aid (FS2 re-gate): the coarse-footprint cover error of 20 km Cu windows at 8 places, with and without the stochastic
        // tiling: is a window's error the place it happens to sample (a lottery of the 49 km texture's clustering), or the tiling?

        // Diagnosis aid: the Cu cover at one height and footprint, plain (tile coordinates, no map, no warp) against the table.

        // ------------------------------------------------------------------ form

        // FS8 (2) re-stated (S0-PLAN FS8 (2): "rounded underside ... no hard base plane"; the FS6 / FS7 half of this test, "the region base is
        // flat: the lowest cloudy height within BandM + 1 m of the column's own base in >= 95 % of the columns", asserted the base plane that
        // FS8 removes, so it is replaced by Fs8FormTests.TheDomeHasNoBasePlaneAndNoShelf): NO CLOUD OUTSIDE THE LAYER and a NARROWING HEAD.
        // No cloud below the region's lowest base (BaseM - 2.5 BaseLumpM) or above the layer top; the cover is largest in the lowest fifth of
        // the layer and narrows upward (each height at most 0.01 above the one below it from z_rel 0.2 on). Printed (no bar): the share of
        // columns with cloud near the base whose lowest cloudy height lies within BandM + 1 m of the region base.
        [TestMethod]
        public void RoundedBaseAndNarrowingHead()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            double prev = 2, low = 0;
            float lowest = cu.BaseM - DensityFieldSlice.LumpClamp * cu.BaseLumpM;
            foreach (float zr in new[] { -0.15f, 0.02f, 0.1f, 0.2f, 0.35f, 0.5f, 0.65f, 0.8f, 0.95f, 1.02f })
            {
                float z = zr < 0f ? lowest - 2f : cu.BaseM + zr * (cu.TopM - cu.BaseM);
                double c, e;
                Means(f, -9000f, -9000f, 5000f, z, 0.1f, 20000, 3, out c, out e);
                Console.WriteLine("Cu volume cover at z_rel " + zr + ": " + F(c));
                if (zr < 0f || zr > 1f) Assert.AreEqual(0.0, c, 1e-9, "no cloud outside the layer");
                else if (zr < 0.2f) low = Math.Max(low, c);
                else
                {
                    if (zr < 0.25f) Assert.IsTrue(c <= low + 0.01, "the widest part is near the base: " + low + " vs " + c);
                    Assert.IsTrue(c <= prev + 0.01, "cover narrows upward");
                    prev = c;
                }
            }
            // the flat base of the column's region (no map warp: the samples read the footprint where FootAt does)
            f.Warp = false;
            var r = new Random(5);
            int columns = 0, flat = 0;
            float clear;
            var fp = new float[4];
            for (int i = 0; i < 3000 && columns < 400; i++)
            {
                float x = U(r, -9000f, -4000f), y = U(r, -9000f, -4000f);
                float baseM = 0f, lowestCloud = float.NaN;
                for (int k = 0; k < 200; k++)
                {
                    float z = lowest + k * 0.5f;
                    if (f.Sample(x, y, z, 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                    {
                        lowestCloud = z;
                        break;
                    }
                }
                if (float.IsNaN(lowestCloud)) continue;
                var map = new float[4];
                f.Map.Sample(x, y, map);
                f.FootAt(cu, x, y, 0.1f, fp);
                baseM = cu.BaseM + cu.BaseLumpM * Math.Max(-DensityFieldSlice.LumpClamp, Math.Min(DensityFieldSlice.LumpClamp, fp[3]));
                if (lowestCloud > baseM + 0.25f * (cu.TopM - cu.BaseM)) continue;   // a column whose cloud starts high: an overhang, not the base
                columns++;
                if (Math.Abs(lowestCloud - baseM) <= cu.BandM + 1f) flat++;
            }
            f.Warp = true;
            Console.WriteLine("columns with cloud near the base " + columns + ", lowest cloud within BandM + 1 m of the region base " + flat);
            Assert.IsTrue(columns > 50, "columns with cloud near the base: " + columns);
        }

        // The cumulus tops spread over the height (no mesas cut by the layer top). The dome N's 3D structure is tested in
        // Fs7FieldTests.TheBillowsAreThreeDimensionalAndTwoSigned.
        [TestMethod]
        public void TheTopsSpreadWithoutMesas()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            // column tops: the share of cloudy columns whose top reaches the top 3 % of the layer
            var r = new Random(41);
            int cloudy = 0, atTop = 0;
            var tops = new List<double>();
            float clear;
            for (int i = 0; i < 4000; i++)
            {
                float x = -9000f + 5000f * (float)r.NextDouble(), y = -9000f + 5000f * (float)r.NextDouble();
                double top = -1;
                for (int k = 0; k < 40; k++)
                {
                    float zr = (k + 0.5f) / 40f;
                    if (f.Sample(x, y, cu.BaseM + zr * (cu.TopM - cu.BaseM), 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f) top = zr;
                }
                if (top < 0) continue;
                cloudy++;
                tops.Add(top);
                if (top >= 0.97) atTop++;
            }
            tops.Sort();
            Console.WriteLine("cloudy columns " + cloudy + ": tops p10 " + F(tops[tops.Count / 10]) + ", median " + F(tops[tops.Count / 2]) + ", p90 " +
                              F(tops[tops.Count * 9 / 10]) + "; share at the layer top " + F(atTop / (double)cloudy));
            Assert.IsTrue(atTop / (double)cloudy < 0.03, "no mesas at the layer top");
            Assert.IsTrue(tops[tops.Count * 9 / 10] - tops[tops.Count / 10] > 0.3, "the tops spread over the height");
        }

        // The FS5 N's anisotropic heap read (knob fs5form): one read near the footprint, two taps at grazing steps.
        // Information only: guards the retired knob fs5form's heap read, not the product path; D-GF-89.
        [TestMethod, TestCategory("Explore")]
        public void TheFs5HeapReadTakesTwoTapsAtGrazingSteps()
        {
            DensityFieldSlice f = Fs5Field;
            float lodH, tapM, sigmaLod;
            f.HeapRead(10f, 10f, 20f, 1f, out lodH, out tapM, out sigmaLod);
            Assert.AreEqual(0f, tapM, "along 10 m <= 2 w_F: one read");
            f.HeapRead(10f, 100f, 400f, 1f, out lodH, out tapM, out sigmaLod);
            Assert.AreEqual(50f, tapM, 1e-3f, "along 200 m > 2 w_F (w = delta / 4 = 100 m): taps at +-L / 4");
            Assert.AreEqual(lodH + 0.5f, sigmaLod, 1e-4f);
        }

        // The intent of the removed FS5 span test (tops spread, no stacked "pancake" runs) is re-stated with absolute bars in
        // Fs6FieldTests.TheDomeTopsSpreadWithoutStackedRuns; its "bases spread more" is dropped on purpose: the dome N's base is flat per
        // region, FlatBaseAndNarrowingHead.

        // p90 - p10 of the column tops and bases (z_rel) and the share of columns with >= 2 cloudy runs separated by >= 2 empty heights.
        internal static double[] ColumnShape(DensityFieldSlice f, FieldType t)
        {
            var r = new Random(43);
            var tops = new List<double>();
            var bases = new List<double>();
            int cloudy = 0, stacked = 0;
            float clear;
            const int nz = 60;
            for (int i = 0; i < 4000; i++)
            {
                float x = -9000f + 5000f * (float)r.NextDouble(), y = -9000f + 5000f * (float)r.NextDouble();
                double topZ = -1, baseZ = -1;
                int runs = 0, gap = 99;
                for (int k = 0; k < nz; k++)
                {
                    float zr = (k + 0.5f) / nz;
                    bool c = f.Sample(x, y, t.BaseM + zr * (t.TopM - t.BaseM), 0.1f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f;
                    if (c)
                    {
                        if (baseZ < 0) baseZ = zr;
                        topZ = zr;
                        if (gap >= 2) runs++;
                        gap = 0;
                    }
                    else gap++;
                }
                if (topZ < 0) continue;
                cloudy++;
                tops.Add(topZ);
                bases.Add(baseZ);
                if (runs >= 2) stacked++;
            }
            tops.Sort();
            bases.Sort();
            return new[]
            {
                tops[tops.Count * 9 / 10] - tops[tops.Count / 10], bases[bases.Count * 9 / 10] - bases[bases.Count / 10], stacked / (double)Math.Max(cloudy, 1),
            };
        }

        // FS5 (6): the closed-form bound is never below the exact (bisection) bound beyond the bisection's resolution, a step at it overshoots
        // alpha_max at most where the projected cover grows, and KeepStep follows kappa.
        [TestMethod]
        public void TheClosedFormBoundIsAtLeastTheExactBoundAndKeepStepFollowsKappa()
        {
            var r = new Random(7);
            for (int i = 0; i < 2000; i++)
            {
                var x = new CoverageSample
                {
                    CVol = 0.05f + 0.95f * (float)r.NextDouble(), K = 0.001f + 0.2f * (float)r.NextDouble(), R = 2f * (float)r.NextDouble(),
                    LPar = 20f + 500f * (float)r.NextDouble(), Omega0 = 1f,
                };
                float lo = 0.25f, hi = 500f;
                float exact = StepAllocator.OpacityBound(x, lo, hi, 0.25f);
                float closed = StepAllocator.OpacityBoundClosed(x, lo, hi, 0.25f);
                // the bisection keeps the lower end: within (hi / lo)^(1/64) below the true bound
                Assert.IsTrue(closed >= exact * 0.999f, "closed " + closed + " < exact " + exact);
                Assert.AreEqual(StepAllocator.Opacity(x, closed) <= 2f * 0.25f, StepAllocator.KeepStep(x, closed, 0.25f, 2f));
            }
        }

        // FS5 (8c): the sun path reaches the shell top (at least FS2's 78 m), the last step carries the rest, and the ambient falls with the
        // optical depth above.
        [TestMethod]
        public void TheSunPathReachesTheShellTopAndTheAmbientFallsWithDepth()
        {
            float path = StandInLight.SunPathM(300f, 197f, 0.5f);
            Assert.AreEqual(206f, path, 1e-3f, "103 m of deck at mu0 0.5");
            Assert.AreEqual(78f, StandInLight.SunPathM(300f, 290f, 0.5f), 1e-3f, "near the top: FS2's 6 + 18 + 54 m");
            Assert.AreEqual(StandInLight.SunPathMaxM, StandInLight.SunPathM(300f, 0f, 0.01f), 1e-3f, "capped");
            float[] s = StandInLight.SunSteps(path);
            Assert.AreEqual(6f, s[0], 1e-6f);
            Assert.AreEqual(18f, s[1], 1e-6f);
            Assert.AreEqual(path, s[0] + s[1] + s[2], 1e-3f);
            Assert.AreEqual(1f, StandInLight.AmbientThrough(0f, 0.5f), 1e-6f);
            Assert.IsTrue(StandInLight.AmbientThrough(20f, 0.5f) < StandInLight.AmbientThrough(5f, 0.5f));
        }

        // FS2 rank 4: the PROJECTED cover from nadir (a column covered when any of 24 heights holds c > 0.5, fine footprint) against the map's
        // target cover over the same columns, per region: within 2 % absolute.
        [TestMethod]
        public void ProjectedCoverMatchesTheMap()
        {
            DensityFieldSlice f = Field;
            var r = new Random(41);
            var v = new float[4];
            float clear;
            // regions as large as the map allows (the heap clustering reaches 6 km, so small windows carry a real regional spread; reported
            // below as the spread over 12 km windows of a uniform field)
            var regions = new[]
            {
                new { Name = "cu_field", X = -70000f, Y = -70000f, S = 50000f, T = 0 },
                new { Name = "cu_high", X = FieldWeatherMap.HighX - 6000f, Y = FieldWeatherMap.HighY - 6000f, S = 12000f, T = 0 },
                new { Name = "sc_deck", X = FieldWeatherMap.DeckX - 12000f, Y = FieldWeatherMap.DeckY - 7000f, S = 14000f, T = 1 },
            };
            double worst = 0;
            foreach (var reg in regions)
            {
                FieldType t = f.Types[reg.T];
                int hit = 0;
                double target = 0;
                const int n = 12000;
                for (int i = 0; i < n; i++)
                {
                    float x = U(r, reg.X, reg.X + reg.S), y = U(r, reg.Y, reg.Y + reg.S);
                    f.Map.Sample(x, y, v);
                    target += v[reg.T];
                    for (int k = 0; k < 24; k++)
                    {
                        float z = t.BaseM + (k + 0.5f) / 24f * (t.TopM - t.BaseM);
                        if (f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                        {
                            hit++;
                            break;
                        }
                    }
                }
                double proj = hit / (double)n;
                target /= n;
                Console.WriteLine("projected cover " + reg.Name + ": " + F(proj) + " vs map " + F(target));
                // the 2 % abs bar on the regions large against the clustering (50 km field, 14 km deck); the 12 km high region is reported
                // against the uniform field's own 12 km window spread (below)
                if (reg.Name != "cu_high") worst = Math.Max(worst, Math.Abs(proj - target));
            }
            // the natural regional spread: projected cover of a uniform forced Cu 0.70 field (calibrated) in 8 windows of 12 x 12 km
            f.ForcedCover = new[] { f.Types[0].MapCover(0.70f), 0f };
            f.UseCoverMap = false;
            var win = new List<double>();
            for (int wdw = 0; wdw < 8; wdw++)
            {
                int hit = 0;
                for (int i = 0; i < 3000; i++)
                {
                    float x = -300000f + wdw * 30000f + U(r, 0f, 12000f), y = 200000f + U(r, 0f, 12000f);
                    for (int k = 0; k < 24; k++)
                    {
                        float z = f.Types[0].BaseM + (k + 0.5f) / 24f * (f.Types[0].TopM - f.Types[0].BaseM);
                        if (f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                        {
                            hit++;
                            break;
                        }
                    }
                }
                win.Add(hit / 3000.0);
            }
            f.ForcedCover = null;
            f.UseCoverMap = true;
            win.Sort();
            Console.WriteLine("uniform Cu 0.70 in 12 km windows: min " + F(win[0]) + ", max " + F(win[win.Count - 1]));
            for (int ty = 0; ty < 2; ty++)
                Console.WriteLine("cover map g " + f.Types[ty].Name + ": " + string.Join(" ", Array.ConvertAll(f.Types[ty].CoverMap, x => F(x))));
            Assert.IsTrue(worst <= 0.02, "projected cover within 2 % abs of the map: worst " + worst);
        }

        // ------------------------------------------------------------------ tiling (FS2 rank 1): a metric that would have caught FS1

        // FieldPatternStats.AnnulusPeak (rotation-agnostic, FS2-PLAUSIBILITY C5) on the field and on synthetic repetitions.

        // The column alpha-like image (max c over `heights` heights) of a forced Cu 0.30 field at a view footprint w over an n x n window
        // (pixel w).
        private static double[] ColumnImage(DensityFieldSlice f, float x0, float y0, int n, float w, int heights = 6)
        {
            f.ForcedCover = new[] { 0.30f, 0f };
            FieldType cu = f.Types[0];
            var img = new double[n * n];
            float clear;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    double m = 0;
                    for (int k = 0; k < heights; k++)
                    {
                        float z = cu.BaseM + (k + 0.5f) / heights * (cu.TopM - cu.BaseM);
                        m = Math.Max(m, f.Sample(x0 + (i + 0.5f) * w, y0 + (j + 0.5f) * w, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol);
                    }
                    img[j * n + i] = m;
                }
            f.ForcedCover = null;
            return img;
        }

        // A synthetic repetition: white-noise blobs repeated every p px on a lattice ROTATED by rotDeg, each copy shifted by a slowly varying
        // displacement of up to 3 px (as FS1's warp did).
        private static double[] SyntheticRepetition(int n, int p, double rotDeg, int seed)
        {
            var r = new Random(seed);
            var tile = new double[p * p];
            for (int i = 0; i < tile.Length; i++) tile[i] = r.NextDouble();
            double a = rotDeg * Math.PI / 180.0, ca = Math.Cos(a), sa = Math.Sin(a);
            var img = new double[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double u = ca * x + sa * y + 3 * Math.Sin(x * 0.02), v = -sa * x + ca * y + 3 * Math.Cos(y * 0.017);
                    int iu = (int)Math.Floor(u), iv = (int)Math.Floor(v);
                    img[y * n + x] = tile[((iv % p + p) % p) * p + (iu % p + p) % p];
                }
            return img;
        }

        // The metric flags a displaced repetition at ANY lattice rotation (0, FS2's heap 23.7 and tile-A 61.9 deg; the box search of phase 1
        // read 0.044 and 0.038 there, FS2-PLAUSIBILITY section 4) and stays quiet on plain noise.
        [TestMethod]
        public void TheMetricCatchesADisplacedRepetitionAtAnyRotation()
        {
            const int n = 256, p = 32;
            foreach (double rot in new[] { 0.0, DensityFieldSlice.RotHDeg, DensityFieldSlice.RotADeg, 45.0 })
            {
                double peak, baseline, ang, lag;
                FieldPatternStats.AnnulusPeak(SyntheticRepetition(n, p, rot, 3), n, p, out peak, out baseline, out ang, out lag);
                Console.WriteLine("synthetic repetition rotated " + rot + " deg: peak " + F(peak) + " at " + F(ang) + " deg, lag " + F(lag) +
                                  " px; baseline " + F(baseline));
                Assert.IsTrue(peak > baseline + 0.15, "the metric flags it at " + rot + " deg: " + peak + " vs " + baseline);
            }
            var r = new Random(4);
            var noise = new double[n * n];
            for (int i = 0; i < noise.Length; i++) noise[i] = r.NextDouble();
            double pn, bn, an, ln;
            FieldPatternStats.AnnulusPeak(noise, n, p, out pn, out bn, out an, out ln);
            Console.WriteLine("plain noise: peak " + F(pn) + ", baseline " + F(bn));
            Assert.IsTrue(pn < bn + 0.1, "and not plain noise: " + pn + " vs " + bn);
        }

        // FS2 rank 1 gate on the field AT THE RUN'S FOOTPRINTS (FS2-PLAUSIBILITY C5; 1080 rows, FOV 60 deg: 1.07 mrad per pixel):
        //   tile A's 1.5 km period at 43 m (flight_20km) and 105 m (orbit_nadir), 512 px windows;
        //   the heap texture's 49 km period at 105 m over a 1024 px = 107.5 km window (2.2 periods) and at 200 m over 512 px = 102 km;
        // gate per case: annulus peak < baseline + 0.1. Columns of 4 heights (cost).
        [TestMethod]
        public void NoRepetitionAtTheTilePeriods()
        {
            DensityFieldSlice f = Field;
            // FS6 (8): the product N's periods are the footprint field's (9.6 km on the W-h sheet, stochastic tiling on a third of it) and the
            // billow volume's at the Cu period (FS8: the type's BillowPeriodM, the coarsest read; at near footprints only); tile A and the heap
            // texture belong to the knob fs5form only
            var cases = new[]
            {
                new { Name = "foot @ 43 m", W = 43f, N = 512, P = f.Foot.PeriodM },
                new { Name = "foot @ 105 m", W = 105f, N = 1024, P = f.Foot.PeriodM },
                new { Name = "foot @ 200 m", W = 200f, N = 512, P = f.Foot.PeriodM },
                new { Name = "billow @ 2 m", W = 2f, N = 512, P = f.Types[0].BillowPeriodM },
            };
            bool ok = true;
            foreach (var c0 in cases)
            {
                // FS13 (2): the window holds at least 2.2 periods (the gate's design above); at W-v s_v 3.5 the footprint tile is 29.3 km, so
                // the 43 m case grows from 512 to 2048 px (at 512 px the period, 680 px, lay outside the window and the annulus read the ACF's
                // noisy edge). The bar is unchanged.
                int nWin = c0.N;
                while (nWin < 2.2 * c0.P / c0.W) nWin *= 2;
                var c = new { c0.Name, c0.W, N = nWin, c0.P };
                double[] img = ColumnImage(f, -200000f, -150000f, c.N, c.W, 4);
                double peak, baseline, ang, lag;
                FieldPatternStats.AnnulusPeak(img, c.N, c.P / c.W, out peak, out baseline, out ang, out lag);
                bool pass = peak < baseline + 0.1;
                ok &= pass;
                Console.WriteLine("tiling " + c.Name + " (period " + F(c.P / c.W) + " px, window " + F(c.N * c.W / 1000.0) + " km): peak " + F(peak) +
                                  " at " + F(ang) + " deg, lag " + F(lag) + " px; baseline " + F(baseline) + (pass ? "" : "  FAIL"));
            }
            Assert.IsTrue(ok, "no visible period at the run's footprints (see the lines above)");
        }

        // ------------------------------------------------------------------ tiling from orbit

        // Column cover (the max of c over five heights) on a 24 m grid, correlation of the image with itself shifted by the tile period
        // against the correlation at a non-period lag.
        private static double Correlation(double[] a, double[] b)
        {
            double ma = 0, mb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                ma += a[i];
                mb += b[i];
            }
            ma /= a.Length;
            mb /= b.Length;
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                sab += (a[i] - ma) * (b[i] - mb);
                saa += (a[i] - ma) * (a[i] - ma);
                sbb += (b[i] - mb) * (b[i] - mb);
            }
            return sab / Math.Sqrt(Math.Max(saa * sbb, 1e-30));
        }

        // ------------------------------------------------------------------ advection per band

        [TestMethod]
        public void EachBandMovesWithItsOwnWind()
        {
            DensityFieldSlice f = Field;
            FieldType cu = f.Types[0];
            const float T = 60f;
            const int n = 64;
            var at0 = new double[n * n];
            var withWind = new double[n * n];
            var otherWind = new double[n * n];
            float clear;
            FieldType sc = f.Types[1];
            float z = cu.BaseM + 0.1f * (cu.TopM - cu.BaseM);
            // The window must hold cloud, else the correlation is undefined (all zero): take the first 384 m window (on a 2 km
            // grid) whose 16 x 16 pre-scan has at least 10 % covered points.
            float ox = -9000f, oy = -9000f;
            for (int k = 0; k < 400; k++)
            {
                float cx = -9000f + 2000f * (k % 20), cy = -9000f + 2000f * (k / 20);
                int hit = 0;
                for (int j = 0; j < 16; j++)
                for (int i = 0; i < 16; i++)
                    if (f.Sample(cx + 24f * i, cy + 24f * j, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0f) hit++;
                if (hit >= 26)
                {
                    ox = cx;
                    oy = cy;
                    break;
                }
            }
            for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float x = ox + 6f * i, y = oy + 6f * j;
                at0[j * n + i] = f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                withWind[j * n + i] = f.Sample(x + cu.WindEastMs * T, y + cu.WindNorthMs * T, z, 0.5f, 0f, 0f, 0f, 1f, T, out clear).CVol;
                otherWind[j * n + i] = f.Sample(x + sc.WindEastMs * T, y + sc.WindNorthMs * T, z, 0.5f, 0f, 0f, 0f, 1f, T, out clear).CVol;
            }
            double cw = Correlation(at0, withWind), co = Correlation(at0, otherWind);
            Console.WriteLine("window origin " + ox + ", " + oy + " m");
            Console.WriteLine("Cu band after " + T + " s: along its wind " + F(cw) + ", along the Sc wind " + F(co) + " (Cu wind " + cu.WindEastMs + ", " +
                              cu.WindNorthMs + " m/s; Sc " + sc.WindEastMs + ", " + sc.WindNorthMs + ")");
            Assert.IsTrue(cw > 0.95, "the Cu pattern moves with the Cu wind");
            Assert.IsTrue(co < 0.6, "and not with the Sc wind");
        }

        // ------------------------------------------------------------------ empty-space skipping is safe

        [TestMethod]
        public void TheClearDistanceIsCloudFree()
        {
            DensityFieldSlice f = Field;
            var r = new Random(11);
            int proven = 0, violated = 0;
            double sumR = 0;
            foreach (float w in new[] { 0.2f, 4f, 64f })
            {
                for (int i = 0; i < 4000; i++)
                {
                    FieldType t = f.Types[r.Next(2)];
                    float x = t.Index == 0 ? U(r, -10000f, 20000f) : U(r, 30000f, 50000f);
                    float y = t.Index == 0 ? U(r, -10000f, 10000f) : U(r, -12000f, 0f);
                    float z = U(r, t.BaseM - 20f, t.TopM + 20f);
                    float clear;
                    CoverageSample s = f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear);
                    if (s.CVol > 0f || !(clear > 0f)) continue;
                    proven++;
                    sumR += clear;
                    for (int k = 0; k < 8; k++)
                    {
                        double a = r.NextDouble() * 2 * Math.PI, cz = 2 * r.NextDouble() - 1, sz = Math.Sqrt(1 - cz * cz);
                        float d = (float)(r.NextDouble() * clear * 0.999);
                        float c2;
                        CoverageSample s2 = f.Sample(x + d * (float)(sz * Math.Cos(a)), y + d * (float)(sz * Math.Sin(a)), z + d * (float)cz, w, 0f, 0f, 0f,
                            1f, 0f, out c2);
                        if (s2.CVol > 1e-3f)
                        {
                            violated++;
                            if (violated <= 10)
                                Console.WriteLine("violation w " + w + " type " + t.Name + " z " + F(z) + " r " + F(clear) + " d " + F(d) + " c " + F(s2.CVol));
                        }
                    }
                }
            }
            Console.WriteLine("clear samples with a proven distance " + proven + ", mean distance " + F(proven > 0 ? sumR / proven : 0) + " m, violations " +
                              violated);
            Assert.IsTrue(proven > 100, "the bound proves something");
            Assert.AreEqual(0, violated, "no cloud inside a proven clear distance");
        }

        // FS1-PLAUSIBILITY 2: balls along the deck edge and the high-region edge (where the map cover changes within a ball and a type can be
        // 0 at the sample but present in the cell).
        [TestMethod]
        public void TheClearDistanceIsCloudFreeAtTheMapEdges()
        {
            DensityFieldSlice f = Field;
            var r = new Random(23);
            int proven = 0, violated = 0;
            foreach (float w in new[] { 0.2f, 4f, 64f })
            {
                for (int i = 0; i < 6000; i++)
                {
                    double a = r.NextDouble() * 2 * Math.PI;
                    float x, y;
                    if (i % 2 == 0)
                    {
                        // the deck ellipse's edge band (+-4 km)
                        double s = 1.0 + (r.NextDouble() * 8000 - 4000) / Math.Min(FieldWeatherMap.DeckA, FieldWeatherMap.DeckB);
                        x = FieldWeatherMap.DeckX + (float)(FieldWeatherMap.DeckA * s * Math.Cos(a));
                        y = FieldWeatherMap.DeckY + (float)(FieldWeatherMap.DeckB * s * Math.Sin(a));
                    }
                    else
                    {
                        double rr = FieldWeatherMap.HighR + r.NextDouble() * 8000 - 4000;
                        x = FieldWeatherMap.HighX + (float)(rr * Math.Cos(a));
                        y = FieldWeatherMap.HighY + (float)(rr * Math.Sin(a));
                    }
                    float z = U(r, Math.Min(f.Types[0].BaseM, f.Types[1].BaseM) - 20f, Math.Max(f.Types[0].TopM, f.Types[1].TopM) + 20f);
                    float clear;
                    CoverageSample s0 = f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear);
                    if (s0.CVol > 0f || !(clear > 0f)) continue;
                    proven++;
                    for (int k = 0; k < 8; k++)
                    {
                        double b = r.NextDouble() * 2 * Math.PI, cz = 2 * r.NextDouble() - 1, sz = Math.Sqrt(1 - cz * cz);
                        float d = (float)(r.NextDouble() * clear * 0.999);
                        float c2;
                        CoverageSample s2 = f.Sample(x + d * (float)(sz * Math.Cos(b)), y + d * (float)(sz * Math.Sin(b)), z + d * (float)cz, w, 0f, 0f, 0f,
                            1f, 0f, out c2);
                        if (s2.CVol > 1e-3f) violated++;
                    }
                }
            }
            Console.WriteLine("edge balls: proven " + proven + ", violations " + violated);
            Assert.IsTrue(proven > 100);
            Assert.AreEqual(0, violated);
        }

        [TestMethod]
        public void TheMapSkipsCellsWithoutCover()
        {
            FieldWeatherMap m = Field.Map;
            // the map is Cu everywhere in the stub; a cell without cover gives a positive distance, a covered one 0
            Assert.AreEqual(0f, m.ClearCellDistance(0f, 0f));
        }

        // ------------------------------------------------------------------ stand-in light

        [TestMethod]
        public void HenyeyGreensteinIsNormalised()
        {
            foreach (float g in new[] { 0f, 0.4f, 0.8f })
            {
                double sum = 0;
                const int n = 20000;
                for (int i = 0; i < n; i++)
                {
                    double mu = -1 + 2 * (i + 0.5) / n;
                    sum += StandInLight.HenyeyGreenstein((float)mu, g) * 2 * Math.PI * 2.0 / n;
                }
                Assert.AreEqual(1.0, sum, 2e-3, "g " + g);
            }
        }

        [TestMethod]
        public void TheOctavesAreBoundedAndPowderOnlyDimsThinLight()
        {
            // a = b = c = 1/2: contribution b <= extinction attenuation a (Hillaire 2016's energy condition); at tau 0 the octave sum is at
            // most sum b^i times the largest phase value
            float s0 = StandInLight.Sun(1f, 0f);
            Assert.IsTrue(s0 <= StandInLight.HenyeyGreenstein(1f, StandInLight.G) * 2f);
            Assert.IsTrue(StandInLight.Sun(-1f, 50f) >= 0f);
            Assert.AreEqual(1f, StandInLight.Powder(1f, 0f), 1e-6f, "no powder looking into the sun");
            Assert.AreEqual(1f, StandInLight.Powder(-1f, 20f), 1e-6f, "deep inside, powder is 1");
            Assert.IsTrue(StandInLight.Powder(-1f, 0.05f) < 0.2f, "thin, away from the sun: dimmed");
        }

        // FS2 rank 3: the stand-in is not too grey. Slab estimate (homogeneous, sun 60 deg, E = pi, ambient as the scene's): radiance of a thick
        // cloud seen from above (backscatter) and of the base of a tau-15 cloud seen from below, both in the display law x^(1/2.2).
        [TestMethod]
        public void TheStandInIsBrightOnTopAndGreyBelow()
        {
            float mu0 = (float)Math.Sin(60.0 * Math.PI / 180.0);
            const float ambient = 0.30f;
            Func<float, float, float> J = (cosT, tauSun) =>
                (float)Math.PI * (StandInLight.Sun(cosT, tauSun, StandInLight.OctavesFs2) + StandInLight.Diffuse(mu0, tauSun)) + ambient;
            // from above, looking down: cos theta = dot(view, sun) = -mu0; tau_sun = tau / mu0 at view depth tau
            double top = 0, dt = 0.01;
            for (double t = 0; t < 30; t += dt) top += J(-mu0, (float)(t / mu0)) * Math.Exp(-t) * dt;
            // from below, looking up through a tau-15 cloud: at depth t from the base, tau_sun = (15 - t) / mu0; cos theta = +mu0
            double bottom = 0;
            for (double t = 0; t < 15; t += dt) bottom += J(mu0, (float)((15 - t) / mu0)) * Math.Exp(-t) * dt;
            double dTop = Math.Pow(top, 1 / 2.2), dBottom = Math.Pow(bottom, 1 / 2.2);
            Console.WriteLine("stand-in slab: top " + F(top) + " linear (display " + F(dTop) + "), tau-15 base from below " + F(bottom) + " (display " +
                              F(dBottom) + ")");
            Assert.IsTrue(dTop > 0.8 && dTop <= 1.05, "white-ish from above");
            Assert.IsTrue(dBottom < dTop - 0.1, "darker below");
        }

        // ------------------------------------------------------------------ D3-P05 floor cap

        [TestMethod]
        public void TheFloorNeverExceedsTheVerticalBound()
        {
            // map pose: w 6 840 m, h_cell 47 m, nadir: floor w / 4 = 1 710 m capped to 47 m
            Assert.AreEqual(47f, StepAllocator.Floor(6840f, 2f, 0.25f, 47f, -1f), 1e-3f);
            Assert.AreEqual(0.25f, StepAllocator.Floor(6840f, 0.5f, 0.25f, 47f, -1f), "entry regime unchanged");
            Assert.AreEqual(73f / 4f, StepAllocator.Floor(73f, 1f, 0.25f, 47f, -1f), 1e-4f, "below the cap unchanged");
        }

        // ------------------------------------------------------------------ poses

        [TestMethod]
        public void TheViewsSitWhereTheyAreDescribed()
        {
            foreach (string name in FieldSlicePoses.Names)
            {
                MarchCamera c = FieldSlicePoses.Pose(name, 400.0);
                double alt = c.Position.Length - StubPlace.HomeRadiusM;
                Console.WriteLine(name + " altitude " + F(alt));
                if (name == "ground_up") Assert.AreEqual(2.0, alt, 0.01);
                if (name == "flight_3km") Assert.AreEqual(3000.0, alt, 0.01);
                if (name == "flight_20km") Assert.AreEqual(20000.0, alt, 0.01);
                if (name.StartsWith("orbit")) Assert.AreEqual(100000.0, alt, 1.0);
            }
            // FS2's deck_edge_above: 3 km up, above the Cu and Sc tops, its centre ray meets the sea near the deck's west edge (x 29 km)
            MarchCamera de = FieldSlicePoses.Pose("deck_edge_above", 400.0);
            double deAlt = de.Position.Length - StubPlace.HomeRadiusM;
            Assert.IsTrue(deAlt > Math.Max(Field.Types[0].TopM, Field.Types[1].TopM), "above the tops");
            double t = deAlt / -Double3.Dot(de.Forward, de.Position.Normalized), hx, hy, hz;
            S0MarchPoses.Place.Chart(de.Position + de.Forward * t, out hx, out hy, out hz);
            Console.WriteLine("deck_edge_above: altitude " + F(deAlt) + ", centre ray meets the sea at x " + F(hx) + ", y " + F(hy));
            Assert.AreEqual(29000.0, hx, 1500.0);
            foreach (string name in FieldSlicePoses.Fs4Names)
                Assert.IsNotNull(FieldSlicePoses.Pose(name, 400.0), name);
            // FS4: deck_nadir looks straight down onto the deck at (40, -6) km from the orbit altitude
            MarchCamera dn = FieldSlicePoses.Pose("deck_nadir", 400.0);
            Assert.AreEqual(100000.0, dn.Position.Length - StubPlace.HomeRadiusM, 1.0);
            Assert.AreEqual(-1.0, Double3.Dot(dn.Forward, dn.Position.Normalized), 1e-6);
            double dx, dy, dz;
            S0MarchPoses.Place.Chart(dn.Position, out dx, out dy, out dz);
            Assert.AreEqual(40000.0, dx, 100.0);
            Assert.AreEqual(-6000.0, dy, 100.0);
            float e, n, u;
            FieldSlicePoses.SunLocal(out e, out n, out u);
            Assert.AreEqual(1.0, Math.Sqrt(e * e + n * n + u * u), 1e-6);
        }

        // ------------------------------------------------------------------ FS4

        // FS4 (2): with the calibrated union lengths the column twin's mean alpha meets the geometric sub-column cover within 0.02 at the far
        // footprints (an independent column set). FS5 (7): at several map covers (Cu 0.15, 0.3, 0.6 (between two calibration levels), 0.7
        // (cu_high); Sc 0.5, 0.7, 0.95 (the deck)) and three footprints (96 m and 384 m calibrated, 136 m a half-octave slice between), and
        // the fine projected cover within 0.02 of the map cover at each of these covers (the g(C) calibration: FS4-CHECK 2f, cu_high's sub-ray
        // 0.625 vs map 0.698).
        // FS6 (8): the same outcome bars on the dome N, which has NO union calibration and no g(C) (its sections are nested: one long L_v,
        // DensityFieldSlice.UnionLvN6M; the cover is the map's by construction). Bars unchanged.
        // FS7: the reference of the far march is OPTICAL: the mean alpha of the fine march (FineOpticalCover: 2 x 2 sub-columns at a 2 m
        // footprint, N_max 4096) over the same pixel square, not the geometric share of sub-columns with c > 0.5 (which counts a thin rim as
        // opaque and a transparent column part as cover). The geometric reference is printed beside it.
        [TestMethod]
        public void TheMarchUnionMeetsTheGeometricCoverAtFarFootprints()
        {
            DensityFieldSlice f = Field;
            foreach (string line in f.UnionLog) Console.WriteLine("union " + line);
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            var failures = new List<string>();
            foreach (FieldType t in f.Types)
            {
                float[] covers = t.Index == 0 ? new[] { 0.15f, 0.30f, 0.60f, 0.70f } : new[] { 0.50f, 0.70f, 0.95f };
                float[] before = f.ForcedCover;
                foreach (float cover in covers)
                {
                    // the g(C) check on 5000 independent columns (another seed than CalibrateCover's)
                    double proj = f.ProjectedCover(t, t.MapCover(cover), 5000, 0x47434b31u);
                    string gLine = t.Name + " cover " + F(cover) + ": projected cover " + F(proj) + " (5000 columns) vs map " + F(cover);
                    Console.WriteLine(gLine);
                    if (Math.Abs(proj - cover) > 0.02) failures.Add("g(C): " + gLine);
                    f.ForcedCover = new float[2];
                    f.ForcedCover[t.Index] = cover;
                    foreach (int k in new[] { 14, 15, 18 })
                    {
                        float w = CoverTable.SliceFootprintM(k, f.TexelBM);
                        double reference = 0, geometric = 0, alpha = 0;
                        var r = new Random(1000 + k + 10 * t.Index + (int)(1000 * cover));
                        const int n = 1500;
                        for (int i = 0; i < n; i++)
                        {
                            float x = U(r, 0f, f.SampleDomainM), y = U(r, 0f, f.SampleDomainM);
                            int used;
                            reference += FineOpticalCover(f, x, y, w, rule);
                            if (i < 300) geometric += FieldColumnUnion.SubColumnCover(f, x, y, w) / 300.0;
                            alpha += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used);
                        }
                        reference /= n;
                        alpha /= n;
                        string line = t.Name + " cover " + F(cover) + " slice " + k + " (w " + F(w) + " m): optical reference " + F(reference) + ", march " + F(alpha)
                                      + " (geometric c > 0.5 reference over 300 columns " + F(geometric) + ")";
                        Console.WriteLine(line);
                        if (Math.Abs(reference - alpha) > 0.02) failures.Add("union: " + line);
                    }
                }
                f.ForcedCover = before;
            }
            Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): the far march's deficit against the optical reference at Cu 0.6 / 0.7 and Sc 0.5
        // (TheMarchUnionMeetsTheGeometricCoverAtFarFootprints): per forced cover and footprint, on the test's columns and on the threshold
        // calibration's own columns (CalPoint's hash), the optical reference (2 x 2 sub-columns at 2 m), the calibration's near image (one
        // column at ThresholdLevelW0 0.5 m, N_max 4096) and the march at w; footprints on the table's levels (256, 512 m) and between (384 m).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarMarchDeficitByColumnsAndLevel()
        {
            DensityFieldSlice f = Field;
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            var fine = new FieldColumnUnion.Rule
            {
                GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, NMax = DensityFieldSlice.ThresholdCalFineNMax,
            };
            float[] before = f.ForcedCover;
            try
            {
                foreach (var c in new[] { new { T = 0, C = 0.7f }, new { T = 0, C = 0.6f }, new { T = 1, C = 0.5f }, new { T = 0, C = 0.3f } })
                {
                    FieldType t = f.Types[c.T];
                    f.ForcedCover = new float[2];
                    f.ForcedCover[c.T] = c.C;
                    foreach (float w in new[] { 64f, 96f, 128f, 256f, 384f, 512f, 1024f, 2048f, 5000f })
                    foreach (bool cal in new[] { false, true })
                    {
                        var r = new Random(1000 + 18 + 10 * c.T + (int)(1000 * c.C));
                        const int n = 1000;
                        double opt = 0, near = 0, march = 0;
                        for (int i = 0; i < n; i++)
                        {
                            float x, y;
                            if (cal)
                            {
                                x = CellularNoise.Hash(0x54484331u + (uint)t.Index, i, 0, 0, 1u) * 8f * f.Foot.PeriodM;
                                y = CellularNoise.Hash(0x54484331u + (uint)t.Index, i, 0, 0, 2u) * 8f * f.Foot.PeriodM;
                            }
                            else
                            {
                                x = U(r, 0f, f.SampleDomainM);
                                y = U(r, 0f, f.SampleDomainM);
                            }
                            int used;
                            opt += FineOpticalCover(f, x, y, w, rule);
                            near += FieldColumnUnion.MarchAlpha(f, x, y, FieldType.ThresholdLevelW0, fine, out used);
                            march += FieldColumnUnion.MarchAlpha(f, x, y, w, rule, out used);
                        }
                        Console.WriteLine(t.Name + " " + F(c.C) + " w " + w + (cal ? " cal columns " : " test columns") + ": optical ref " + F(opt / n) + ", near image "
                                          + F(near / n) + ", march " + F(march / n) + " (march - ref " + F((march - opt) / n) + ", march - near " + F((march - near) / n)
                                          + "); threshold cover " + F(t.ThresholdCoverOf(c.C, w)));
                    }
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): CoverIsEqualAcrossFootprintLevels' cu_high columns split by the map: Cu alone (Sc 0) and Cu
        // with Sc, by map Cu bins; the image (march alpha) at w 0.1 and 512 m per group; and the same Cu-only columns with the forced uniform
        // cover at the column's own map Cu (no map gradient).
        [TestMethod, TestCategory("Explore")]
        public void ExploreCuHighDriftByMapGroup()
        {
            DensityFieldSlice f = Field;
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            float x0 = FieldWeatherMap.HighX - 6000f, y0 = FieldWeatherMap.HighY - 6000f;
            var r = new Random(17);
            var m4 = new float[4];
            // groups: 0 Sc present, 1..: Cu-only bins of 0.1
            var n = new int[12];
            var a0 = new double[12];
            var a5 = new double[12];
            var cuSum = new double[12];
            var scSum = new double[12];
            for (int c = 0; c < 8000; c++)
            {
                float x = U(r, x0, x0 + 12000f), y = U(r, y0, y0 + 12000f);
                f.Map.Sample(x, y, m4);
                int g = m4[1] > 0f ? 0 : 1 + Math.Min(10, (int)(m4[0] * 10f));
                int used;
                n[g]++;
                cuSum[g] += m4[0];
                scSum[g] += m4[1];
                a0[g] += FieldColumnUnion.MarchAlpha(f, x, y, 0.1f, rule, out used);
                a5[g] += FieldColumnUnion.MarchAlpha(f, x, y, 512f, rule, out used);
            }
            for (int g = 0; g < 12; g++)
            {
                if (n[g] == 0) continue;
                Console.WriteLine((g == 0 ? "Sc present" : "Cu only bin " + (g - 1) / 10.0) + ": " + n[g] + " columns, map Cu " + F(cuSum[g] / n[g]) + " Sc " + F(scSum[g] / n[g])
                                  + "; image w 0.1 " + F(a0[g] / n[g]) + ", w 512 " + F(a5[g] / n[g]) + " (rel " + F((a5[g] - a0[g]) / a0[g]) + ")");
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): the far image at the table's cover nodes (10/15, 11/15) and between them (0.70), against the
        // near image at 0.1 / 0.5 / 2 m, on 4000 sample-domain columns (the node interpolation and the near footprint).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarAtNodesAndBetween()
        {
            DensityFieldSlice f = Field;
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            var fine = new FieldColumnUnion.Rule { GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, NMax = DensityFieldSlice.ThresholdCalFineNMax };
            float[] before = f.ForcedCover;
            try
            {
                foreach (float cov in new[] { 10f / 15f, 0.7f, 11f / 15f })
                {
                    f.ForcedCover = new[] { cov, 0f };
                    float[] ws = { 0.1f, 0.5f, 2f, 128f, 512f, 2048f };
                    var a = new double[ws.Length];
                    var r = new Random(4242);
                    const int n = 4000;
                    for (int i = 0; i < n; i++)
                    {
                        float x = U(r, 0f, f.SampleDomainM), y = U(r, 0f, f.SampleDomainM);
                        for (int k = 0; k < ws.Length; k++)
                        {
                            int used;
                            a[k] += FieldColumnUnion.MarchAlpha(f, x, y, ws[k], ws[k] <= 2f ? fine : rule, out used);
                        }
                    }
                    var line = new System.Text.StringBuilder("Cu " + F(cov) + ":");
                    for (int k = 0; k < ws.Length; k++) line.Append(" w " + ws[k] + " " + F(a[k] / n) + " (thr " + F(f.Types[0].ThresholdCoverOf(cov, ws[k])) + ")");
                    Console.WriteLine(line.ToString());
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar; V8 nadir excess): both types at once (Cu and the deck type forced), the near image (0.5 m) and
        // the far image (128 m .. 5 km) against the random-overlap union 1 - (1 - Cu)(1 - Sc) (the V8 row's "drawable").
        [TestMethod, TestCategory("Explore")]
        public void ExploreTwoTypeUnionAcrossFootprints()
        {
            DensityFieldSlice f = Field;
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            var fine = new FieldColumnUnion.Rule { GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, NMax = DensityFieldSlice.ThresholdCalFineNMax };
            float[] before = f.ForcedCover;
            try
            {
                foreach (float[] fc in new[] { new[] { 0.31f, 0.43f }, new[] { 0.5f, 0.6f }, new[] { 0.31f, 0f }, new[] { 0f, 0.43f } })
                {
                    f.ForcedCover = fc;
                    float[] ws = { 0.5f, 128f, 1024f, 5000f };
                    var a = new double[ws.Length];
                    var r = new Random(77);
                    const int n = 2000;
                    for (int i = 0; i < n; i++)
                    {
                        float x = U(r, 0f, f.SampleDomainM), y = U(r, 0f, f.SampleDomainM);
                        for (int k = 0; k < ws.Length; k++)
                        {
                            int used;
                            a[k] += FieldColumnUnion.MarchAlpha(f, x, y, ws[k], ws[k] <= 2f ? fine : rule, out used);
                        }
                    }
                    var line = new System.Text.StringBuilder("Cu " + F(fc[0]) + " Sc " + F(fc[1]) + ", random union " + F(1 - (1 - fc[0]) * (1 - fc[1])) + ":");
                    for (int k = 0; k < ws.Length; k++) line.Append(" w " + ws[k] + " " + F(a[k] / n));
                    Console.WriteLine(line.ToString());
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): the spread of the calibration's near image (fine march at ThresholdLevelW0) over independent
        // column sets of 1000: on the calibration's domain (8 footprint periods, CalPoint's) and on the sample domain (SampleDomainM).
        [TestMethod, TestCategory("Explore")]
        public void ExploreNearImageSpreadByDomain()
        {
            DensityFieldSlice f = Field;
            Console.WriteLine("Foot.PeriodM " + F(f.Foot.PeriodM) + ", SampleDomainM " + F(f.SampleDomainM) + ", FootScale Cu " + F(f.Types[0].FootScale) + " Sc " + F(f.Types[1].FootScale));
            var fine = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(SheetW()),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
                NMax = DensityFieldSlice.ThresholdCalFineNMax,
            };
            float[] before = f.ForcedCover;
            try
            {
                foreach (var c in new[] { new { T = 0, C = 0.7f }, new { T = 0, C = 0.6f }, new { T = 1, C = 0.5f } })
                {
                    f.ForcedCover = new float[2];
                    f.ForcedCover[c.T] = c.C;
                    foreach (bool calDomain in new[] { true, false })
                    {
                        float dom = calDomain ? 8f * f.Foot.PeriodM : f.SampleDomainM;
                        var means = new List<string>();
                        for (int set = 0; set < 6; set++)
                        {
                            double s = 0;
                            const int n = 1000;
                            for (int i = 0; i < n; i++)
                            {
                                uint seed = 0x54484331u + (uint)c.T + (uint)set * 7919u;
                                float x = CellularNoise.Hash(seed, i, 0, 0, 1u) * dom, y = CellularNoise.Hash(seed, i, 0, 0, 2u) * dom;
                                int used;
                                s += FieldColumnUnion.MarchAlpha(f, x, y, FieldType.ThresholdLevelW0, fine, out used);
                            }
                            means.Add(F(s / n));
                        }
                        Console.WriteLine(f.Types[c.T].Name + " " + F(c.C) + (calDomain ? " cal domain" : " sample domain") + " (" + F(dom) + " m): near image per set of 1000 (set 0 on the cal domain = the calibration's) "
                                          + string.Join(" ", means));
                    }
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
        }

        // The optical reference of a far pixel: the mean alpha of the fine march (2 m footprint, N_max 4096, otherwise the rule's settings) over
        // 2 x 2 sub-columns of the pixel square of side w centred at (x, y).
        internal static double FineOpticalCover(DensityFieldSlice f, float x, float y, float w, FieldColumnUnion.Rule rule)
        {
            var fine = new FieldColumnUnion.Rule
            {
                AlphaMax = rule.AlphaMax, CStep = rule.CStep, MinStepM = rule.MinStepM, ClearFloorM = rule.ClearFloorM, NMax = 4096f, TMin = rule.TMin,
                Requeries = rule.Requeries, GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, ClosedFormRequery = rule.ClosedFormRequery,
                OvershootKappa = rule.OvershootKappa,
            };
            double a = 0;
            for (int sj = 0; sj < 2; sj++)
                for (int si = 0; si < 2; si++)
                {
                    int used;
                    a += FieldColumnUnion.MarchAlpha(f, x + ((si + 0.5f) / 2f - 0.5f) * w, y + ((sj + 0.5f) / 2f - 0.5f) * w, 2f, fine, out used);
                }
            return a / 4.0;
        }

        private static ScaleSheet SheetW()
        {
            return ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
        }

        private static void Rot(float x, float y, float deg, out float rx, out float ry)
        {
            double a = deg * Math.PI / 180.0;
            rx = (float)(Math.Cos(a) * x - Math.Sin(a) * y);
            ry = (float)(Math.Sin(a) * x + Math.Cos(a) * y);
        }

        private static double MeanOf(float[] v)
        {
            double s = 0;
            foreach (float x in v) s += x;
            return s / v.Length;
        }

        private static double HighPassVar(float[] v, int n)
        {
            double s = 0, s2 = 0;
            int cnt = 0;
            for (int j = 2; j < n - 2; j++)
                for (int i = 2; i < n - 2; i++)
                {
                    double m = 0;
                    for (int dj = -2; dj <= 2; dj++)
                        for (int di = -2; di <= 2; di++)
                            m += v[(j + dj) * n + i + di];
                    double d = v[j * n + i] - m / 25.0;
                    s += d;
                    s2 += d * d;
                    cnt++;
                }
            double mean = s / cnt;
            return s2 / cnt - mean * mean;
        }

        private static double GrainShare(float[] v, int n)
        {
            int over = 0, cnt = 0;
            for (int j = 2; j < n - 2; j++)
                for (int i = 2; i < n - 2; i++)
                {
                    double m = 0;
                    for (int dj = -2; dj <= 2; dj++)
                        for (int di = -2; di <= 2; di++)
                            m += v[(j + dj) * n + i + di];
                    if (v[j * n + i] - m / 25.0 > 40.0 / 255.0) over++;
                    cnt++;
                }
            return over / (double)cnt;
        }
    }
}
