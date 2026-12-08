using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS9 (0a) C1 EXPLORE (S0-PLAN FS9 (0a), FS9-CAUSE-FAR C1; no bar, numbers for the content decision): is the static far speckle at orbit
    // the field's own resolved content? Over a 20 x 20 km patch of the Cu 0.3 field (cover forced to 0.30, Sc 0; the FS8 product constants;
    // the shared test field), on the orbit pixel grid (95 m = 9.70e-4 rad x 98.5 km, FS9-CAUSE-FAR section 0):
    //   FAR: per pixel the march twin's optical alpha at the pixel footprint, nadir (FieldColumnUnion.MarchAlpha, w = 95 m; what the far
    //     march renders), and the far share's column maximum over 24 heights (the field's far rule alone);
    //   FINE: the near image's geometric cover (a column covered where c > 0.5 at one of 24 heights over [BaseM, TopM] at the 0.5 m
    //     footprint: the threshold table's level 0) on a 4 x 4 sub-grid per pixel (23.75 m spacing), box-filtered to the 95 m pixel.
    // Reported: mean, sd, the correlations, the rms difference, the near-binary share (< 0.05 or > 0.95), and the variance spectrum by
    // wavelength band in far pixels (< 2 px only in the fine image: what a 95 m pixel cannot hold). C1 holds when the far image follows the
    // box-filtered fine cover (high correlation, similar sd) and the fine image's variance lies mostly at wavelengths >= 2 px.
    [TestClass]
    public class Fs9FarContentExplore
    {
        private const float PixelM = 95f, SideM = 20000f, X0 = -80000f, Y0 = -80000f;
        private const int Sub = 4;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreFarShareAgainstTheBoxFilteredFineCover()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242,
                    VerticalScaleVariant.WidthHorizontalSv30)),
                HCellM = (Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM)) / 4f,
            };
            int n = (int)(SideM / PixelM), nf = n * Sub;
            float fineM = PixelM / Sub;
            FieldType cu = f.Types[0];
            float[] before = f.ForcedCover;
            var far = new double[n * n];
            var farShare = new double[n * n];
            var fine = new double[nf * nf];
            var watch = Stopwatch.StartNew();
            try
            {
                f.ForcedCover = new[] { 0.30f, 0f };
                float clear;
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float x = X0 + (i + 0.5f) * PixelM, y = Y0 + (j + 0.5f) * PixelM;
                        int used;
                        far[j * n + i] = FieldColumnUnion.MarchAlpha(f, x, y, PixelM, rule, out used);
                        float mx = 0f;
                        for (int k = 0; k < DensityFieldSlice.CoverHeights; k++)
                        {
                            float z = cu.BaseM + (k + 0.5f) / DensityFieldSlice.CoverHeights * (cu.TopM - cu.BaseM);
                            mx = Math.Max(mx, f.Sample(x, y, z, PixelM, 0f, 0f, 0f, -1f, 0f, out clear).CVol);
                        }
                        farShare[j * n + i] = mx;
                    }
                Console.WriteLine("far image " + n + " x " + n + " in " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
                watch.Restart();
                for (int j = 0; j < nf; j++)
                    for (int i = 0; i < nf; i++)
                    {
                        float x = X0 + (i + 0.5f) * fineM, y = Y0 + (j + 0.5f) * fineM;
                        bool covered = false;
                        for (int k = 0; k < DensityFieldSlice.CoverHeights && !covered; k++)
                        {
                            float z = cu.BaseM + (k + 0.5f) / DensityFieldSlice.CoverHeights * (cu.TopM - cu.BaseM);
                            if (f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f) covered = true;
                        }
                        fine[j * nf + i] = covered ? 1.0 : 0.0;
                    }
                Console.WriteLine("fine image " + nf + " x " + nf + " (" + fineM + " m) in " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
                // FS9 phase B: the "any cloud" cover ratio against Dey et al. 2008 (15 m -> ~1 km Earth pixels: the mean cover rises > 4-fold):
                // in AnyPixels random 95 m pixels (~1 km Earth) the share holding at least one covered sub-column of a 16 x 16 grid (5.9 m
                // body = 63 m Earth; the field holds no wavelength below 400 m Earth = 37.7 m body) over the mean sub-column cover
                // (at cover 0.30 the ratio cannot exceed 1 / 0.30 = 3.3; Dey's field had cover 0.086, so also at 0.086)
                foreach (float anyCover in new[] { 0.30f, 0.086f })
                {
                f.ForcedCover = new[] { anyCover, 0f };
                var ra = new Random(17);
                int any = 0;
                double sub = 0;
                const int AnyPixels = 2000, AnyGrid = 16;
                for (int p = 0; p < AnyPixels; p++)
                {
                    float x0 = X0 + (float)ra.NextDouble() * (SideM - PixelM), y0 = Y0 + (float)ra.NextDouble() * (SideM - PixelM);
                    int hit = 0;
                    for (int b = 0; b < AnyGrid; b++)
                        for (int a = 0; a < AnyGrid; a++)
                        {
                            float x = x0 + (a + 0.5f) * PixelM / AnyGrid, y = y0 + (b + 0.5f) * PixelM / AnyGrid;
                            for (int k = 0; k < DensityFieldSlice.CoverHeights; k++)
                            {
                                float z = cu.BaseM + (k + 0.5f) / DensityFieldSlice.CoverHeights * (cu.TopM - cu.BaseM);
                                if (f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                                {
                                    hit++;
                                    break;
                                }
                            }
                        }
                    if (hit > 0) any++;
                    sub += hit / (double)(AnyGrid * AnyGrid);
                }
                double anyShare = any / (double)AnyPixels, meanSub = sub / AnyPixels;
                Console.WriteLine("map cover " + anyCover + ": any-cloud cover at 95 m pixels (" + AnyPixels + " pixels, 16 x 16 sub-columns): " + F(anyShare) +
                                  ", sub-column cover " + F(meanSub) + ", ratio " + F(anyShare / Math.Max(meanSub, 1e-9)) +
                                  " (Dey et al. 2008: > 4 for trade Cu at cover 0.086, 15 m -> ~1 km)");
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
            var box = new double[n * n];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    double s = 0;
                    for (int b = 0; b < Sub; b++)
                        for (int a = 0; a < Sub; a++)
                            s += fine[(j * Sub + b) * nf + i * Sub + a];
                    box[j * n + i] = s / (Sub * Sub);
                }
            Report("far march alpha (95 m)", far);
            Report("far share column max (95 m)", farShare);
            Report("fine geometric cover (0.5 m, 23.75 m grid)", fine);
            Report("fine cover box-filtered to 95 m", box);
            Console.WriteLine("correlation far alpha vs box " + F(Corr(far, box)) + ", far share vs box " + F(Corr(farShare, box)) + ", far alpha vs far share " +
                              F(Corr(far, farShare)));
            Console.WriteLine("rms difference far alpha - box " + F(RmsDiff(far, box)) + ", far share - box " + F(RmsDiff(farShare, box)));
            // the same after a 2 x 2 px box (190 m): the part the eye sees as blobs of 2 px and more
            double[] far2 = Box2(far, n), box2 = Box2(box, n);
            Console.WriteLine("after a 2 x 2 px box: correlation far alpha vs box " + F(Corr(far2, box2)) + "; sd far " + F(Sd(far2)) + ", box " + F(Sd(box2)));
            Console.WriteLine("variance by wavelength band (far px; < 2 px only in the fine image):");
            Bands("far march alpha", far, n, 1);
            Bands("far share column max", farShare, n, 1);
            Bands("box-filtered fine cover", box, n, 1);
            Bands("fine cover (sub-pixel grid)", fine, nf, Sub);
        }

        private static void Report(string name, double[] v)
        {
            double m = Mean(v), s = Sd(v);
            int bin = 0;
            foreach (double x in v)
                if (x < 0.05 || x > 0.95) bin++;
            Console.WriteLine(name + ": mean " + F(m) + ", sd " + F(s) + ", near-binary share (< 0.05 or > 0.95) " + F(bin / (double)v.Length));
        }

        private static double Mean(double[] v)
        {
            double s = 0;
            foreach (double x in v) s += x;
            return s / v.Length;
        }

        private static double Sd(double[] v)
        {
            double m = Mean(v), s = 0;
            foreach (double x in v) s += (x - m) * (x - m);
            return Math.Sqrt(s / v.Length);
        }

        private static double Corr(double[] a, double[] b)
        {
            double ma = Mean(a), mb = Mean(b), sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                sab += (a[i] - ma) * (b[i] - mb);
                saa += (a[i] - ma) * (a[i] - ma);
                sbb += (b[i] - mb) * (b[i] - mb);
            }
            return sab / Math.Sqrt(Math.Max(saa * sbb, 1e-30));
        }

        private static double RmsDiff(double[] a, double[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length; i++) s += (a[i] - b[i]) * (a[i] - b[i]);
            return Math.Sqrt(s / a.Length);
        }

        private static double[] Box2(double[] v, int n)
        {
            int m = n / 2;
            var o = new double[m * m];
            for (int j = 0; j < m; j++)
                for (int i = 0; i < m; i++)
                    o[j * m + i] = 0.25 * (v[2 * j * n + 2 * i] + v[2 * j * n + 2 * i + 1] + v[(2 * j + 1) * n + 2 * i] + v[(2 * j + 1) * n + 2 * i + 1]);
            return o;
        }

        // The variance of the mean-removed image by radial wavelength band (in far pixels; perFar image pixels per far pixel), from the
        // periodogram of a separable DFT (no window: the patch is a section of a stationary field; the bands are wide).
        private static void Bands(string name, double[] v, int n, int perFar)
        {
            double m = Mean(v);
            var cos = new double[n * n];
            var sin = new double[n * n];
            for (int k = 0; k < n; k++)
                for (int x = 0; x < n; x++)
                {
                    double a = -2.0 * Math.PI * ((long)k * x % n) / n;
                    cos[k * n + x] = Math.Cos(a);
                    sin[k * n + x] = Math.Sin(a);
                }
            // rows
            var re = new double[n * n];
            var im = new double[n * n];
            for (int y = 0; y < n; y++)
                for (int k = 0; k < n; k++)
                {
                    double sr = 0, si = 0;
                    for (int x = 0; x < n; x++)
                    {
                        double val = v[y * n + x] - m;
                        sr += val * cos[k * n + x];
                        si += val * sin[k * n + x];
                    }
                    re[y * n + k] = sr;
                    im[y * n + k] = si;
                }
            // columns
            double[] edges = { 2.0, 4.0, 10.0, 40.0 };
            var band = new double[edges.Length + 1];
            double total = 0;
            for (int kx = 0; kx < n; kx++)
                for (int ky = 0; ky < n; ky++)
                {
                    double sr = 0, si = 0;
                    for (int y = 0; y < n; y++)
                    {
                        double c = cos[ky * n + y], s = sin[ky * n + y];
                        sr += re[y * n + kx] * c - im[y * n + kx] * s;
                        si += re[y * n + kx] * s + im[y * n + kx] * c;
                    }
                    double p = sr * sr + si * si;
                    if (kx == 0 && ky == 0) continue;
                    int fx = kx <= n / 2 ? kx : kx - n, fy = ky <= n / 2 ? ky : ky - n;
                    double kr = Math.Sqrt(fx * (double)fx + fy * (double)fy);
                    double lambdaFar = n / kr / perFar;
                    int bi = 0;
                    while (bi < edges.Length && lambdaFar >= edges[bi]) bi++;
                    band[bi] += p;
                    total += p;
                }
            var sb = new StringBuilder(name + ": ");
            string[] labels = { "< 2 px", "2-4 px", "4-10 px", "10-40 px", ">= 40 px" };
            for (int b = 0; b < band.Length; b++) sb.Append(labels[b] + " " + F(band[b] / Math.Max(total, 1e-30)) + "  ");
            sb.Append("(total variance " + F(total / ((double)n * n * n * n)) + ")");
            Console.WriteLine(sb.ToString());
        }
    }
}
