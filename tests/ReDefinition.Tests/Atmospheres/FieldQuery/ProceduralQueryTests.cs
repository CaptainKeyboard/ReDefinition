using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.FieldQuery
{
    // S0 package P04, variant (i) procedural (P3-v4 2.1 L-a, 3, 5): partition, type maps, wavelet tiles with mips, knee tables and the
    // per-sample query of 9 fetches (CPU twin). The cost (T3) is measured in the player (S0FieldQueryCostScene), not here.
    [TestClass]
    public class ProceduralQueryTests
    {
        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private const int TileSize = 32;

        private static StubI1 stub;
        private static ProceduralField field;

        private static StubI1 Stub
        {
            get
            {
                if (stub == null)
                {
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
                    stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
                }
                return stub;
            }
        }

        private static ProceduralField Field
        {
            get
            {
                if (field == null)
                    field = ProceduralField.ForStub(Stub, TileSize, 16384, 20000, 0x50345030u);
                return field;
            }
        }

        private static float Uniform(Random r, float lo, float hi)
        {
            return lo + (float)r.NextDouble() * (hi - lo);
        }

        // ------------------------------------------------------------------ half rounding (the maps' upload)

        // S0 P04c: the site build's record map from the weather view (SiteRecordMap.Paint, used by the Sites tests) equals keyframe A's Cu
        // slice of the field maps (what the GPU reads), value for value.
        [TestMethod]
        public void TheSiteRecordMapPaintEqualsTheFieldMapsCuSlice()
        {
            FieldMaps m = Field.Maps;
            SiteRecordMap fromMaps = m.SiteRecords(Genus.Cu);
            SiteRecordMap painted = SiteRecordMap.Paint(Stub, Stub.Sheet, Genus.Cu, m.OriginXM, m.OriginYM, m.TexelM, m.Nx, m.Ny, m.ZoneTexels);
            CollectionAssert.AreEqual(fromMaps.Rgba, painted.Rgba);
            Assert.AreEqual(fromMaps.InvTexel, painted.InvTexel);
        }

        [TestMethod]
        public void HalfRoundingMatchesBinary16()
        {
            Assert.AreEqual(1f, HalfPrecision.Round(1f));
            Assert.AreEqual(65504f, HalfPrecision.Round(65504f));
            Assert.IsTrue(float.IsPositiveInfinity(HalfPrecision.Round(70000f)));
            Assert.AreEqual(155.25f, HalfPrecision.Round(155.3f));
            Assert.AreEqual(0x3c00, HalfPrecision.ToBits(1f));
            Assert.AreEqual(0x0001, HalfPrecision.ToBits(5.9604645e-8f));
            Assert.AreEqual(5.9604645e-8f, HalfPrecision.FromBits(1));
            var r = new Random(3);
            for (int i = 0; i < 2000; i++)
            {
                float v = (float)((r.NextDouble() - 0.5) * Math.Pow(2.0, r.Next(-20, 15)));
                float h = HalfPrecision.Round(v);
                Assert.AreEqual(h, HalfPrecision.Round(h), "idempotent");
                Assert.IsTrue(Math.Abs(h - v) <= Math.Abs(v) * 4.9e-4 + 3e-8, "rel error " + v + " -> " + h);
            }
        }

        // ------------------------------------------------------------------ tiles and mips

        [TestMethod]
        public void TileChannelsDecodeToUnitVarianceAndMipsAreBoxMeans()
        {
            WaveletNoiseTile t = Field.Octaves.Coarse;
            for (int c = 0; c < WaveletNoiseTile.Channels; c++)
            {
                double sum = 0.0, sum2 = 0.0;
                int n = TileSize * TileSize * TileSize;
                for (int z = 0; z < TileSize; z++)
                for (int y = 0; y < TileSize; y++)
                for (int x = 0; x < TileSize; x++)
                {
                    double v = t.Texel(0, x, y, z, c);
                    sum += v;
                    sum2 += v * v;
                }
                Assert.AreEqual(0.0, sum / n, 1e-4, "mean c" + c);
                Assert.AreEqual(1.0, sum2 / n - (sum / n) * (sum / n), 1e-3, "variance c" + c);
                Assert.IsTrue(t.MipVariance[c][0] <= 1.02f && t.MipVariance[c][0] > 0.3f, "sampled variance at lod 0 " + t.MipVariance[c][0]);
                for (int k = 1; k < t.Levels; k++)
                    Assert.IsTrue(t.MipVariance[c][k] <= t.MipVariance[c][k - 1] + 1e-4f, "variance falls with the level");
            }
            // level 1 texel = box of 8 level-0 texels (rounded to a byte)
            var rng = new Random(5);
            for (int i = 0; i < 200; i++)
            {
                int x = rng.Next(TileSize / 2), y = rng.Next(TileSize / 2), z = rng.Next(TileSize / 2), c = rng.Next(4);
                double mean = 0.0;
                for (int d = 0; d < 8; d++)
                    mean += t.TexelUnorm(0, 2 * x + (d & 1), 2 * y + ((d >> 1) & 1), 2 * z + (d >> 2), c);
                Assert.AreEqual(mean / 8.0, t.TexelUnorm(1, x, y, z, c), 0.5 / 255.0 + 1e-6);
            }
        }

        // ------------------------------------------------------------------ band limit (spectral)

        // Power of a channel's stored level-0 texels (decoded) by radial frequency shell: fraction of the total power (DC excluded) in
        // [f_top / 4, f_top / 2) (one octave below the band) and in [f_top / 2, f_top) (the band), f_top = the Nyquist of the channel's band
        // grid in cycles per tile cell, 0.5 M / N.
        private static void ShellFractions(WaveletNoiseTile t, int c, out double below, out double band)
        {
            int n = t.Size;
            var re = new double[n * n * n];
            var im = new double[n * n * n];
            for (int z = 0; z < n; z++)
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                        re[(z * n + y) * n + x] = t.Texel(0, x, y, z, c);
            Fft3(re, im, n);
            double fTop = 0.5 * WaveletNoiseTile.BandGrid(n, c) / n;
            double total = 0, b = 0, bb = 0;
            for (int z = 0; z < n; z++)
            {
                for (int y = 0; y < n; y++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        if (x == 0 && y == 0 && z == 0)
                            continue;
                        double fx = (x <= n / 2 ? x : x - n) / (double)n, fy = (y <= n / 2 ? y : y - n) / (double)n, fz = (z <= n / 2 ? z : z - n) / (double)n;
                        double f = Math.Sqrt(fx * fx + fy * fy + fz * fz);
                        int i = (z * n + y) * n + x;
                        double p = re[i] * re[i] + im[i] * im[i];
                        total += p;
                        if (f >= 0.25 * fTop && f < 0.5 * fTop)
                            b += p;
                        else if (f >= 0.5 * fTop && f < fTop)
                            bb += p;
                    }
                }
            }
            below = b / total;
            band = bb / total;
        }

        private static void Fft3(double[] re, double[] im, int n)
        {
            var lr = new double[n];
            var li = new double[n];
            for (int axis = 0; axis < 3; axis++)
            {
                int stride = axis == 0 ? 1 : (axis == 1 ? n : n * n);
                for (int p = 0; p < n; p++)
                {
                    for (int q = 0; q < n; q++)
                    {
                        int start = axis == 0 ? (p * n + q) * n : (axis == 1 ? p * n * n + q : p * n + q);
                        for (int i = 0; i < n; i++)
                        {
                            lr[i] = re[start + i * stride];
                            li[i] = im[start + i * stride];
                        }
                        Fft1(lr, li);
                        for (int i = 0; i < n; i++)
                        {
                            re[start + i * stride] = lr[i];
                            im[start + i * stride] = li[i];
                        }
                    }
                }
            }
        }

        // In-place radix-2 FFT (length a power of two).
        private static void Fft1(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double tr = re[i]; re[i] = re[j]; re[j] = tr;
                    double ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2.0 * Math.PI / len;
                for (int i = 0; i < n; i += len)
                {
                    for (int k = 0; k < len / 2; k++)
                    {
                        double wr = Math.Cos(ang * k), wi = Math.Sin(ang * k);
                        int a = i + k, b = i + k + len / 2;
                        double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                        re[b] = re[a] - xr;
                        im[b] = im[a] - xi;
                        re[a] += xr;
                        im[a] += xi;
                    }
                }
            }
        }

        // Bar (own value, from the P04 check's measurements: published-style 0.009-0.011, the first construction 0.10-0.12, white 0.15): the
        // power one octave below the band <= 0.03 of the channel's power, and the band itself the largest share (>= 0.5). Run on a 64^3 tile
        // for channels 0 and 1 (band grids 32^3 and 16^3; coarser channels have too few frequency bins at 64). White noise must fail.
        internal const double BelowBandBar = 0.03;

        [TestMethod]
        public void ChannelsHoldLittlePowerOneOctaveBelowTheirBand()
        {
            WaveletNoiseTile published = WaveletNoiseTile.Build(64, 0x5045u, NoiseConstruction.Published);
            WaveletNoiseTile white = WaveletNoiseTile.Build(64, 0x5045u, NoiseConstruction.White);
            for (int c = 0; c < 2; c++)
            {
                double below, band, wBelow, wBand;
                ShellFractions(published, c, out below, out band);
                ShellFractions(white, c, out wBelow, out wBand);
                Console.WriteLine("channel " + c + ": published below " + below.ToString("0.0000") + " band " + band.ToString("0.0000") +
                                  "; white below " + wBelow.ToString("0.0000") + " band " + wBand.ToString("0.0000"));
                Assert.IsTrue(below <= BelowBandBar, "published channel " + c + " below-band fraction " + below);
                Assert.IsTrue(band >= 0.5, "published channel " + c + " band fraction " + band);
                Assert.IsTrue(wBelow > BelowBandBar, "white noise must fail the bar, channel " + c + ": " + wBelow);
            }
        }

        [TestMethod]
        public void TheAnalysisFilterKeepsConstantsAndTheOddOffsetIsOdd()
        {
            double sum = 0;
            foreach (float a in WaveletNoiseTile.DownTaps)
                sum += a;
            Assert.AreEqual(1.0, sum, 2e-3, "Down of a constant is the constant");
            Assert.AreEqual(32, WaveletNoiseTile.DownTaps.Length);
            // a constant field has no band: R - Up(Down(R)) ~ 0 for R constant is checked through the coefficients of a white field's mean
            float[] coeff = WaveletNoiseTile.Coefficients(16, 7u, NoiseConstruction.Published);
            double mean = 0;
            foreach (float v in coeff)
                mean += v;
            Assert.AreEqual(0.0, mean / coeff.Length, 0.02, "the band carries (almost) no mean");
            float w0, w1, w2;
            int mid = WaveletNoiseTile.BSpline(3f, out w0, out w1, out w2);
            Assert.AreEqual(3, mid);
            Assert.AreEqual(0.125f, w0, 1e-6f);
            Assert.AreEqual(0.75f, w1, 1e-6f);
            Assert.AreEqual(0.125f, w2, 1e-6f);
            // the odd offset is odd for every band grid the tiles use, and about half the grid
            foreach (int m in new[] { 4, 8, 16, 32, 64 })
            {
                int off = WaveletNoiseTile.OddOffset(m);
                Assert.AreEqual(1, off & 1, "odd at m " + m);
                Assert.IsTrue(off == m / 2 || off == m / 2 + 1, "m/2 made odd at m " + m);
            }
        }

        [TestMethod]
        public void TheMipBlendVarianceMatchesTheSampledBlend()
        {
            // VarianceAt(k + f) against the variance of the trilinear-mip samples at that lod (the GPU's read), at quarter lods.
            WaveletNoiseTile t = Field.Octaves.Fine;
            var s = new float[4];
            var r = new Random(43);
            foreach (float lod in new[] { 0.25f, 0.5f, 1.5f, 2.5f, 3.5f, 4.75f })
            {
                const int n = 20000;
                var sum = new double[4];
                var sum2 = new double[4];
                for (int i = 0; i < n; i++)
                {
                    t.Sample((float)r.NextDouble(), (float)r.NextDouble(), (float)r.NextDouble(), lod, s);
                    for (int c = 0; c < 4; c++)
                    {
                        double v = s[c] * t.Scale[c] + t.Bias[c];
                        sum[c] += v;
                        sum2[c] += v * v;
                    }
                }
                for (int c = 0; c < 4; c++)
                {
                    double mean = sum[c] / n, var = sum2[c] / n - mean * mean;
                    Assert.AreEqual(var, t.VarianceAt(c, lod), 0.02 + 0.03 * var, "channel " + c + " lod " + lod);
                }
            }
        }

        // ------------------------------------------------------------------ knee table

        private static double Phi(double x)
        {
            // Abramowitz and Stegun 7.1.26 erf (|error| < 1.5e-7)
            double t = 1.0 / (1.0 + 0.3275911 * Math.Abs(x) / Math.Sqrt(2.0));
            double y = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t *
                       Math.Exp(-x * x / 2.0);
            return x >= 0 ? 0.5 * (1.0 + y) : 0.5 * (1.0 - y);
        }

        private static double Pdf(double x)
        {
            return Math.Exp(-0.5 * x * x) / Math.Sqrt(2.0 * Math.PI);
        }

        // E[saturate(mu + s Z)] for Gaussian Z (closed form): integral of P(mu + s Z > y) over y in [0, 1].
        private static double GaussianEr(double mu, double s)
        {
            if (s <= 0)
                return Math.Max(0, Math.Min(1, mu));
            Func<double, double> g = y => s * Pdf(y / s) + y * Phi(y / s); // integral of Phi((mu - y')/s) ... via G(a) = int_{-inf}^{a} Phi(t/s) dt
            return g(mu) - g(mu - 1.0);
        }

        [TestMethod]
        public void TheGaussianKneeTableMatchesTheClosedForm()
        {
            KneeTable k = KneeTable.Build(KneeTable.GaussianSamples(20000));
            var r = new Random(11);
            double worstC = 0, worstE = 0;
            for (int i = 0; i < 2000; i++)
            {
                float s = Uniform(r, 0.15f, 8f);
                float mu = Uniform(r, -2f, 3f) * (1f + s);
                float c, er, er2;
                k.Lookup(mu, s, out c, out er, out er2);
                worstC = Math.Max(worstC, Math.Abs(c - Phi(mu / s)));
                worstE = Math.Max(worstE, Math.Abs(er - GaussianEr(mu, s)));
            }
            Assert.IsTrue(worstC < 0.02, "c worst " + worstC);
            Assert.IsTrue(worstE < 0.02, "ER worst " + worstE);
        }

        [TestMethod]
        public void TheKneeTableOnTheTileResidualMatchesItsSamplesAndLimits()
        {
            float[] z = KneeTable.ResidualSamples(Field.Octaves, ProceduralField.KneeLod, ProceduralField.KneeLod, 16384, 0x6b6e6565u ^ 0x50345030u);
            KneeTable k = Field.Knee;
            var r = new Random(13);
            double worst = 0;
            for (int i = 0; i < 400; i++)
            {
                float s = Uniform(r, 0.1f, 6f);
                float mu = Uniform(r, -1.5f, 2.5f) * (1f + s);
                float c, er, er2;
                k.Lookup(mu, s, out c, out er, out er2);
                double ce, ee, ee2;
                KneeTable.Moments(z, mu, s, out ce, out ee, out ee2);
                worst = Math.Max(worst, Math.Max(Math.Abs(c - ce), Math.Max(Math.Abs(er - ee), Math.Abs(er2 - ee2))));
                Assert.IsTrue(er2 <= er + 2e-3f && er <= c + 2e-3f, "ER2 <= ER <= c");
            }
            Assert.IsTrue(worst < 0.03, "table vs its samples worst " + worst);
            // s = 0 row at the nodes: c = step, ER = ER2^(1/2) = saturate(mu)
            for (int i = 0; i < KneeTable.Columns; i++)
            {
                float mu = KneeTable.NodeX(i);
                float c, er, er2;
                k.Lookup(mu, 0f, out c, out er, out er2);
                Assert.AreEqual(mu > 0f ? 1f : 0f, c, 1e-3f);
                Assert.AreEqual(Math.Max(0f, Math.Min(1f, mu)), er, 1e-3f);
            }
            // monotone in mu
            for (int j = 0; j < KneeTable.Rows; j++)
            {
                for (int i = 1; i < KneeTable.Columns; i++)
                {
                    int a = (j * KneeTable.Columns + i - 1) * 4, b = a + 4;
                    Assert.IsTrue(k.Rgba[b] >= k.Rgba[a] - 1e-3f && k.Rgba[b + 1] >= k.Rgba[a + 1] - 1e-3f, "monotone row " + j);
                }
            }
        }

        // ------------------------------------------------------------------ type maps (thresholds)

        [TestMethod]
        public void TheThresholdGivesTheAskedTextureCoverAtFullResolution()
        {
            GenusTexture sc = Field.Genera[(int)Genus.Sc];
            var r = new Random(17);
            const int n = 20000;
            var v = new float[n];
            for (int i = 0; i < n; i++)
                v[i] = (float)Field.Octaves.Value((float)r.NextDouble(), (float)r.NextDouble(), (float)r.NextDouble(), 0f, 0f);
            foreach (float f in new[] { 0.1f, 0.3f, 0.5f, 0.7f, 0.9f })
            {
                float t = sc.Threshold(f);
                int above = 0;
                foreach (float x in v)
                    if (x > t)
                        above++;
                Assert.AreEqual(f, (float)above / n, 0.02, "cover at f " + f);
            }
            Assert.IsTrue(sc.Threshold(1f) < sc.Threshold(0.5f) && sc.Threshold(0.5f) < sc.Threshold(0f));
        }

        [TestMethod]
        public void TheTypeMapCarriesTheThresholdOfEachTexel()
        {
            FieldMaps m = Field.Maps;
            GenusTexture sc = Field.Genera[(int)Genus.Sc], cu = Field.Genera[(int)Genus.Cu];
            int i = (int)((10000f - m.OriginXM) / m.TexelM), j = m.Ny / 2;
            int t = j * m.Nx + i;
            Assert.AreEqual(HalfPrecision.Round(sc.Threshold(1f)), m.Type[(int)Genus.Sc][t * 4], 1e-6f, "deck interior: amount 1");
            int ic = (int)((-10000f - m.OriginXM) / m.TexelM);
            Assert.AreEqual(HalfPrecision.Round(cu.Threshold(cu.Fill)), m.Type[(int)Genus.Cu][(j * m.Nx + ic) * 4], 1e-6f, "Cu: the fill");
            // a dilated texel (no deck, within the zone of the deck): amount 0 -> threshold at the maximum (no texture cover)
            int id = (int)((-0.5f * m.TexelM - m.OriginXM) / m.TexelM);
            Assert.AreEqual(0f, m.KeyA[(int)Genus.Sc][(j * m.Nx + id) * 4]);
            Assert.AreEqual(HalfPrecision.Round(sc.Threshold(0f)), m.Type[(int)Genus.Sc][(j * m.Nx + id) * 4], 1e-6f);
        }

        // ------------------------------------------------------------------ partition and I1 maps

        [TestMethod]
        public void ThePartitionListsAtMostTwoGeneraWithTheirZone()
        {
            FieldMaps m = Field.Maps;
            int id0, id1;
            m.PartitionAt(-10000f, 0f, out id0, out id1);
            Assert.AreEqual((int)Genus.Cu, id0);
            Assert.AreEqual(FieldMaps.NoGenus, id1);
            m.PartitionAt(10000f, 0f, out id0, out id1);
            Assert.AreEqual((int)Genus.Sc, id0);
            Assert.AreEqual(FieldMaps.NoGenus, id1);
            m.PartitionAt(0f, 0f, out id0, out id1);
            Assert.AreEqual((int)Genus.Sc, id0, "the larger amount first at the boundary");
            Assert.AreEqual((int)Genus.Cu, id1);
            m.PartitionAt(-0.5f * m.TexelM, 0f, out id0, out id1);
            Assert.AreEqual((int)Genus.Sc, id0);
            Assert.AreEqual((int)Genus.Cu, id1);
            m.PartitionAt(0f, 11000f, out id0, out id1);
            Assert.AreEqual(FieldMaps.NoGenus, id0, "clear north of the patches");
            Assert.AreEqual(0, m.DroppedTexels);
            // every texel within the zone of a genus lists it; none lists a genus absent from its zone
            for (int y = 0; y < m.Ny; y += 3)
            {
                for (int x = 0; x < m.Nx; x += 3)
                {
                    float cx = m.CentreX(x), cy = m.CentreY(y);
                    float zone = (m.ZoneTexels + 0.5f) * m.TexelM;
                    bool cuNear = false, scNear = false;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        cuNear |= StubI1.InCuPatch(cx + dx * (zone - 1f), cy + dy * (zone - 1f));
                        scNear |= StubI1.InDeckPatch(cx + dx * (zone - 1f), cy + dy * (zone - 1f));
                    }
                    m.PartitionAt(cx, cy, out id0, out id1);
                    Assert.AreEqual(cuNear, id0 == (int)Genus.Cu || id1 == (int)Genus.Cu, "Cu listing at " + cx + "," + cy);
                    Assert.AreEqual(scNear, id0 == (int)Genus.Sc || id1 == (int)Genus.Sc, "Sc listing at " + cx + "," + cy);
                }
            }
        }

        [TestMethod]
        public void TheI1MapsRampTheAmountButKeepTheHeightsAcrossTheZone()
        {
            FieldMaps m = Field.Maps;
            var o = new float[4];
            StubI1 s = Stub;
            m.Bilinear(m.KeyA[(int)Genus.Cu], -10000f, 0f, o);
            Assert.AreEqual(s.Cu.Amount, o[0], 1e-3f);
            Assert.AreEqual(HalfPrecision.Round(s.Cu.BaseM), o[1], 1e-6f);
            float prev = 1f;
            for (float x = -3f * m.TexelM; x <= 2f * m.TexelM; x += 10f)
            {
                int id0, id1;
                m.PartitionAt(x, 0f, out id0, out id1);
                if (id0 != (int)Genus.Cu && id1 != (int)Genus.Cu)
                    continue;
                m.Bilinear(m.KeyA[(int)Genus.Cu], x, 0f, o);
                Assert.IsTrue(o[0] <= prev + 1e-6f, "amount falls toward the deck");
                prev = o[0];
                Assert.AreEqual(HalfPrecision.Round(s.Cu.BaseM), o[1], 1e-3f, "base kept where Cu is listed, x " + x);
                Assert.AreEqual(HalfPrecision.Round(s.Cu.TopM), o[2], 1e-3f, "top kept");
                Assert.IsTrue(o[3] > 0f, "kappa kept");
            }
            float kappaCu = (float)s.Sheet.ExtinctionPerM(s.Cu.TauE / s.Sheet.ReferenceHeightM(s.Cu.DepthM), ExtinctionMedium.CloudMaterial);
            m.Bilinear(m.KeyA[(int)Genus.Cu], -10000f, 0f, o);
            Assert.AreEqual(kappaCu, o[3], kappaCu * 1e-3f, "kappa = tau_E / depth_ref x s_v");
        }

        // ------------------------------------------------------------------ the query

        [TestMethod]
        public void OneGenusSamplesReadNineFetchesTwoGeneraThirteen()
        {
            ProceduralQuery q = Field.Query;
            FieldMotion st = FieldMotion.Static;
            var r = new Random(19);
            for (int i = 0; i < 100; i++)
            {
                float z = Uniform(r, 100f, 400f), w = Uniform(r, 0.1f, 80f);
                Assert.AreEqual(9, q.Sample(Uniform(r, -19000f, -1000f), Uniform(r, -9000f, 9000f), z, w, w, 0f, 0f, -1f, st).Fetches, "Cu");
                Assert.AreEqual(9, q.Sample(Uniform(r, 1000f, 19000f), Uniform(r, -9000f, 9000f), z, w, w, 0f, 0f, -1f, st).Fetches, "Sc");
                Assert.AreEqual(13, q.Sample(Uniform(r, -100f, 100f), Uniform(r, -9000f, 9000f), z, w, w, 0f, 0f, -1f, st).Fetches, "both");
                Assert.AreEqual(1, q.Sample(Uniform(r, -19000f, 19000f), 10900f, z, w, w, 0f, 0f, -1f, st).Fetches, "clear");
            }
        }

        [TestMethod]
        public void TheDeckQueryIsInsideItsLayerOnlyAndClosed()
        {
            ProceduralQuery q = Field.Query;
            StubI1 s = Stub;
            var r = new Random(23);
            float kappa = s.Deck.Kappa;
            double sumC = 0;
            int n = 0;
            for (int i = 0; i < 400; i++)
            {
                float x = Uniform(r, 1000f, 19000f), y = Uniform(r, -9000f, 9000f), w = Uniform(r, 0.2f, 60f);
                QueryResult inside = q.Sample(x, y, 0.5f * (s.Sc.BaseM + s.Sc.TopM), w, w, 0f, 0f, -1f, FieldMotion.Static);
                CoverageSample a = ProceduralQuery.Combine(inside, 0f, 0f);
                sumC += a.CVol;
                n++;
                Assert.IsTrue(a.K > 0f && a.K <= kappa * 1.001f / Math.Max(a.CVol, 1e-3f), "k");
                Assert.IsTrue(a.R >= 0f);
                Assert.AreEqual(Math.Min((s.Sc.TopM - s.Sc.BaseM), 200f), a.LPar, 0.5f, "vertical L_par capped");
                QueryResult above = q.Sample(x, y, s.Sc.TopM + w + 1f, w, w, 0f, 0f, -1f, FieldMotion.Static);
                Assert.AreEqual(0f, ProceduralQuery.Combine(above, 0f, 0f).CVol, "above the deck");
            }
            Assert.IsTrue(sumC / n > 0.97, "closed deck cover " + sumC / n);
        }

        [TestMethod]
        public void TheCumulusTextureMultipliesTheSiteCoverOnly()
        {
            ProceduralQuery q = Field.Query;
            var r = new Random(29);
            for (int i = 0; i < 200; i++)
            {
                float w = Uniform(r, 0.2f, 60f);
                QueryResult res = q.Sample(Uniform(r, -19000f, -1000f), Uniform(r, -9000f, 9000f), Uniform(r, 160f, 340f), w, w, 0f, 0f, -1f, FieldMotion.Static);
                Assert.AreEqual(1, res.Count);
                Assert.AreEqual(GenusKind.Sites, res.P0.Kind);
                float site = Uniform(r, 0f, 1f);
                CoverageSample a = ProceduralQuery.Combine(res, site, 37f);
                Assert.AreEqual(site * res.P0.CTex, a.CVol, 1e-5f);
                if (a.CVol > 0f)
                    Assert.AreEqual(37f, a.LPar, 1e-3f);
                Assert.IsTrue(res.P0.CTex > 0.97f, "fill 1: the texture leaves the site cover " + res.P0.CTex);
            }
        }

        // L-a / A4 (R11): the mean remapped density over an area is the same at every footprint (the variance the box moves into the
        // residual is put back by the knee table), so the far view keeps the near view's mean.
        // On the 32^3 test tile the half-integer lods only: its far footprint (both tiles at their 1-texel top level) measures -8.5 % at
        // cover 0.3 after fix round 2 and is NOT asserted. The test tile is not the production configuration (channels 2 and 3 share a 4^3
        // band grid of 64 coefficients there): with so few coefficients its channels are correlated by chance, so the measured residual
        // variance is ~8 % above the per-channel sum the query assumes (production 128 tile: -0.6 %); a knee table refitted at the far lods
        // still gives -5.6 % (P04-CHECK fix round 2). Before fix round 2 the half-up mip rounding bias (+) hid it.
        // The production tile is asserted at every footprint, far included (next test). Open point in P04-REPORT fix round 2.
        [TestMethod]
        public void TheMeanDensityIsKeptAcrossFootprints()
        {
            MeanDensityAcrossFootprints(Field, "tile 32", false);
        }

        // The production / player tile (128^3): the mip chain has 8 levels there, so a per-level bias accumulates more (fix round 2, R1).
        [TestMethod]
        public void TheMeanDensityIsKeptAcrossFootprintsOnTheProductionTile()
        {
            MeanDensityAcrossFootprints(Field128, "tile 128", true);
        }

        private static ProceduralField field128;

        private static ProceduralField Field128
        {
            get
            {
                if (field128 == null)
                    field128 = ProceduralField.ForStub(Stub, 128, 16384, 20000, 0x50345030u);
                return field128;
            }
        }

        // Bar: 3 % of the near value + 0.005 absolute.
        private static void MeanDensityAcrossFootprints(ProceduralField pf, string label, bool assertFar)
        {
            float cell = pf.Octaves.FineCellM;
            var r = new Random(31);
            foreach (float f in new[] { 0.3f, 0.6f })
            {
                // a sheet at a partial texture cover: a deck texel with amount f through its threshold
                GenusTexture sc = pf.Genera[(int)Genus.Sc];
                float t = sc.Threshold(f);
                // footprints: far (both tiles at their top level: all octaves in the residual) and half-integer lods of each tile (F1)
                var widths = new List<float> { 2f * pf.Octaves.CoarsePeriodM };
                foreach (float l in new[] { 0.5f, 1.5f, 2.5f, 3.5f })
                {
                    widths.Add(cell * (float)Math.Pow(2.0, l));
                    widths.Add(pf.Octaves.CoarseCellM * (float)Math.Pow(2.0, l));
                }
                const int n = 6000;
                double near = 0;
                var other = new double[widths.Count];
                for (int i = 0; i < n; i++)
                {
                    float x = Uniform(r, 0f, 2048f), y = Uniform(r, 0f, 2048f), z = Uniform(r, 0f, 2048f);
                    near += MeanR(pf, sc, t, x, y, z, 0.25f * cell);
                    for (int k = 0; k < widths.Count; k++)
                        other[k] += MeanR(pf, sc, t, x, y, z, widths[k]);
                }
                near /= n;
                for (int k = 0; k < widths.Count; k++)
                {
                    double m = other[k] / n;
                    Console.WriteLine(label + " cover " + f + " w " + widths[k] + " m: near " + near.ToString("0.0000") + " at w " + m.ToString("0.0000") +
                                      " (" + ((m / near - 1.0) * 100.0).ToString("+0.0;-0.0") + " %)");
                    if (k == 0 && !assertFar)
                        continue;
                    Assert.AreEqual(near, m, 0.03 * near + 0.005, label + " mean ER at cover " + f + ", w " + widths[k] + " m: near " + near + " there " + m);
                }
            }
        }

        private static double MeanR(ProceduralField pf, GenusTexture g, float t, float x, float y, float z, float w)
        {
            TextureOctaves o = pf.Octaves;
            float lodC, lodF;
            o.Lods(w, out lodC, out lodF);
            float u = x / o.CoarsePeriodM, v = y / o.CoarsePeriodM, s3 = z / o.CoarsePeriodM;
            double nBox = o.Value(u, v, s3, lodC, lodF);
            float sigma = (float)Math.Sqrt(o.ResidualVariance(g.Amplitudes, lodC, lodF));
            float c, er, er2;
            pf.Knee.Lookup((float)(nBox - t) / g.KneeWidth, sigma / g.KneeWidth, out c, out er, out er2);
            return er;
        }

        // R1 (fix round 2): the mip chain preserves the mean. (a) The stored bytes: every level with >= 64 texels has its decoded mean
        // within +-0.003 (channel sigma units) of level 0's (no systematic rounding bias; the few-texel top levels round the whole tile's
        // mean to one byte and cannot). (b) The decode as the query reads it (texel mean minus MeanOffset): every level, including the
        // top, within +-0.003 of level 0 (the trilinear read of a periodic level has the level's texel mean as its mean over positions).
        // On the production tile.
        [TestMethod]
        public void EveryMipLevelKeepsTheMeanOfLevelZero()
        {
            foreach (WaveletNoiseTile t in new[] { Field128.Octaves.Coarse, Field128.Octaves.Fine })
            {
                for (int c = 0; c < WaveletNoiseTile.Channels; c++)
                {
                    double m0 = LevelMean(t, 0, c);
                    for (int k = 1; k < t.Levels; k++)
                    {
                        double mk = LevelMean(t, k, c);
                        int texels = t.LevelSize(k) * t.LevelSize(k) * t.LevelSize(k);
                        Console.WriteLine("channel " + c + " level " + k + " (" + texels + " texels) stored mean - level 0 " + (mk - m0).ToString("0.00000") +
                                          ", decoded with the offset " + (mk - t.MeanOffset[c][k] - m0).ToString("0.000000"));
                        if (texels >= 64)
                            Assert.AreEqual(m0, mk, 0.003, "stored bytes, channel " + c + " level " + k);
                        Assert.AreEqual(m0, mk - t.MeanOffset[c][k], 0.003, "decoded, channel " + c + " level " + k);
                    }
                }
            }
            Assert.AreEqual(2L, WaveletNoiseTile.RoundHalfEven(20, 8), "2.5 -> 2");
            Assert.AreEqual(4L, WaveletNoiseTile.RoundHalfEven(28, 8), "3.5 -> 4");
            Assert.AreEqual(3L, WaveletNoiseTile.RoundHalfEven(21, 8), "2.625 -> 3");
        }

        private static double LevelMean(WaveletNoiseTile t, int level, int c)
        {
            int n = t.LevelSize(level);
            double sum = 0;
            for (int z = 0; z < n; z++)
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                        sum += t.Texel(level, x, y, z, c);
            return sum / ((double)n * n * n);
        }
    }
}
