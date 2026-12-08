using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ReDefinition.Atmospheres.DensityField
{
    // Pattern metrics of a cloud mask (test metrics of the Cu cell pattern; test code, not part of the mod):
    // - heaps = 8-connected components of the mask; equivalent diameter D = 2 sqrt(A / pi);
    // - Clark-Evans R = mean nearest-neighbour distance of the heap centroids / (0.5 / sqrt(density)) (Clark and Evans 1954, Ecology 35:
    //   1 regular > 1, Poisson 1, clustered < 1; edge correction: only centroids farther than the mean NN distance from the window edge
    //   serve as reference points);
    // - share of lattice cells (cellM) holding at least one centroid;
    // - size spread: power-law slope of the number density n(D) by least squares over factor-sqrt2 bins with >= 5 heaps, between dMin and
    //   dMax; p95 / median area;
    // - radial power spectrum of the mean-removed mask (2D FFT, n a power of two) in factor-sqrt2 wavelength bins; "peak ratio" = the
    //   largest P(bin) / sqrt(P(bin - 1) P(bin + 1)) between lambda 3 px and about n / 4 px (a fixed spacing shows as a peak > 1.5).
    internal static class FieldPatternStats
    {
        internal sealed class Result
        {
            internal int Heaps;
            internal double ClarkEvansR, CellShare, Slope, P95OverMedianArea, MeanDiameterM, MedianDiameterM, PeakRatio, PeakWavelengthM, Cover;
            internal string Spectrum = "", SizeHistogram = "";

            public override string ToString()
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "cover {0:0.000}, heaps {1}, Clark-Evans R {2:0.00}, cells with a heap {3:0.00}, n(D) slope {4:0.00}, p95/median area {5:0.0}, " +
                    "median D {6:0.0} m, mean D {7:0.0} m, spectral peak ratio {8:0.00} at {9:0} m", Cover, Heaps, ClarkEvansR, CellShare, Slope,
                    P95OverMedianArea, MedianDiameterM, MeanDiameterM, PeakRatio, PeakWavelengthM);
            }
        }

        internal static Result Measure(bool[] mask, int n, double pixelM, double cellM, double dMinM, double dMaxM)
        {
            var r = new Result();
            int on = 0;
            foreach (bool b in mask) if (b) on++;
            r.Cover = on / (double)mask.Length;
            // components
            var label = new int[mask.Length];
            var cx = new List<double>();
            var cy = new List<double>();
            var area = new List<double>();
            var stack = new Stack<int>();
            for (int i = 0; i < mask.Length; i++)
            {
                if (!mask[i] || label[i] != 0) continue;
                int id = cx.Count + 1;
                double sx = 0, sy = 0, a = 0;
                stack.Push(i);
                label[i] = id;
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    int x = p % n, y = p / n;
                    sx += x;
                    sy += y;
                    a++;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx, yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= n || yy >= n) continue;
                        int q = yy * n + xx;
                        if (mask[q] && label[q] == 0)
                        {
                            label[q] = id;
                            stack.Push(q);
                        }
                    }
                }
                cx.Add(sx / a);
                cy.Add(sy / a);
                area.Add(a);
            }
            r.Heaps = cx.Count;
            if (cx.Count < 3) return r;
            // Clark-Evans
            int m = cx.Count;
            var nn = new double[m];
            double meanNn = 0;
            for (int i = 0; i < m; i++)
            {
                double best = double.MaxValue;
                for (int j = 0; j < m; j++)
                {
                    if (i == j) continue;
                    double d = (cx[i] - cx[j]) * (cx[i] - cx[j]) + (cy[i] - cy[j]) * (cy[i] - cy[j]);
                    if (d < best) best = d;
                }
                nn[i] = Math.Sqrt(best);
                meanNn += nn[i];
            }
            meanNn /= m;
            double sum = 0;
            int cnt = 0;
            for (int i = 0; i < m; i++)
            {
                if (cx[i] < meanNn || cy[i] < meanNn || cx[i] > n - meanNn || cy[i] > n - meanNn) continue;
                sum += nn[i];
                cnt++;
            }
            double density = m / (double)(n * n);
            r.ClarkEvansR = cnt > 0 ? sum / cnt / (0.5 / Math.Sqrt(density)) : double.NaN;
            // cells with a heap
            int cells = Math.Max(1, (int)(n * pixelM / cellM));
            var hit = new bool[cells * cells];
            for (int i = 0; i < m; i++)
            {
                int ix = Math.Min(cells - 1, (int)(cx[i] * pixelM / cellM)), iy = Math.Min(cells - 1, (int)(cy[i] * pixelM / cellM));
                hit[iy * cells + ix] = true;
            }
            int h = 0;
            foreach (bool b in hit) if (b) h++;
            r.CellShare = h / (double)hit.Length;
            // sizes
            var d2 = new double[m];
            for (int i = 0; i < m; i++)
                d2[i] = 2.0 * Math.Sqrt(area[i] / Math.PI) * pixelM;
            var sortedA = area.ToArray();
            Array.Sort(sortedA);
            r.P95OverMedianArea = sortedA[(int)(0.95 * (m - 1))] / sortedA[m / 2];
            var sortedD = (double[])d2.Clone();
            Array.Sort(sortedD);
            r.MedianDiameterM = sortedD[m / 2];
            double dm = 0;
            foreach (double d in d2) dm += d;
            r.MeanDiameterM = dm / m;
            var lx = new List<double>();
            var ly = new List<double>();
            var hist = new StringBuilder();
            for (double lo = dMinM; lo < dMaxM; lo *= Math.Sqrt(2.0))
            {
                double hi = lo * Math.Sqrt(2.0);
                int c = 0;
                foreach (double d in d2) if (d >= lo && d < hi) c++;
                hist.AppendFormat(CultureInfo.InvariantCulture, "{0:0}-{1:0} m: {2}; ", lo, hi, c);
                if (c >= 5)
                {
                    lx.Add(Math.Log(Math.Sqrt(lo * hi)));
                    ly.Add(Math.Log(c / (hi - lo)));
                }
            }
            r.SizeHistogram = hist.ToString();
            r.Slope = Fit(lx, ly);
            // spectrum
            int nf = 1;
            while (nf * 2 <= n) nf *= 2;
            var re = new double[nf * nf];
            var im = new double[nf * nf];
            for (int y = 0; y < nf; y++)
                for (int x = 0; x < nf; x++)
                    re[y * nf + x] = (mask[y * n + x] ? 1.0 : 0.0) - r.Cover;
            Fft2(re, im, nf);
            var bins = new List<double>();
            var lam = new List<double>();
            for (double l0 = 3.0; l0 < nf / 2.0; l0 *= Math.Sqrt(2.0))
            {
                double l1 = l0 * Math.Sqrt(2.0);
                double p = 0;
                int c = 0;
                for (int ky = -nf / 2; ky < nf / 2; ky++)
                for (int kx = -nf / 2; kx < nf / 2; kx++)
                {
                    double k = Math.Sqrt(kx * kx + ky * ky);
                    if (k < 1e-9) continue;
                    double l = nf / k;
                    if (l < l0 || l >= l1) continue;
                    int idx = ((ky + nf) % nf) * nf + (kx + nf) % nf;
                    p += re[idx] * re[idx] + im[idx] * im[idx];
                    c++;
                }
                bins.Add(c > 0 ? p / c : 0);
                lam.Add(Math.Sqrt(l0 * l1) * pixelM);
            }
            var sp = new StringBuilder();
            for (int i = 0; i < bins.Count; i++)
                sp.AppendFormat(CultureInfo.InvariantCulture, "{0:0} m: {1:0.##E+0}; ", lam[i], bins[i]);
            r.Spectrum = sp.ToString();
            r.PeakRatio = 0;
            for (int i = 1; i + 1 < bins.Count; i++)
            {
                // the window's largest scales hold only a few modes (and the mean is removed): searched up to n / 4 px
                if (lam[i + 1] > nf / 4.0 * pixelM * Math.Sqrt(2.0)) break;
                double ratio = bins[i] / Math.Sqrt(Math.Max(bins[i - 1] * bins[i + 1], 1e-30));
                if (ratio > r.PeakRatio)
                {
                    r.PeakRatio = ratio;
                    r.PeakWavelengthM = lam[i];
                }
            }
            return r;
        }

        private static double Fit(List<double> x, List<double> y)
        {
            if (x.Count < 2) return double.NaN;
            double mx = 0, my = 0;
            for (int i = 0; i < x.Count; i++)
            {
                mx += x[i];
                my += y[i];
            }
            mx /= x.Count;
            my /= x.Count;
            double sxy = 0, sxx = 0;
            for (int i = 0; i < x.Count; i++)
            {
                sxy += (x[i] - mx) * (y[i] - my);
                sxx += (x[i] - mx) * (x[i] - mx);
            }
            return sxy / sxx;
        }

        // ROTATION-AGNOSTIC REPETITION METRIC (own metric): the normalised autocorrelation of an n x n image (n a power of
        // two) at every lag, by FFT with zero padding to 2n (no wrap-around), each lag divided by its overlap count and by the variance.
        //   peak     = the largest correlation over lags with |lag| in [0.7, 1.3] x periodPx at ALL angles (a periodic pattern rotated by any
        //              angle, and displaced by up to 0.3 P, puts its lattice vector there);
        //   baseline = the 95th percentile over the rings |lag| in [0.35, 0.6] P and [1.45, 1.8] P (the image's own correlation at the
        //              same distances without the period);
        // lags with an overlap below n^2 / 16 are skipped. A repetition shows as peak well above baseline (the gate: peak < baseline + 0.1).
        // The box search around (P, 0), (0, P), (P, P) used in FS2 phase 1 was blind to rotated lattices (FS2-PLAUSIBILITY section 4).
        internal static void AnnulusPeak(double[] img, int n, double periodPx, out double peak, out double baseline, out double peakAngleDeg,
            out double peakLagPx)
        {
            int nf = 2 * n;
            double mean = 0;
            foreach (double v in img) mean += v;
            mean /= img.Length;
            var re = new double[nf * nf];
            var im = new double[nf * nf];
            var mr = new double[nf * nf];
            var mi = new double[nf * nf];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    re[y * nf + x] = img[y * n + x] - mean;
                    mr[y * nf + x] = 1.0;
                }
            Fft2(re, im, nf);
            Fft2(mr, mi, nf);
            // power spectra, then the inverse transform (conjugate, forward, conjugate, / N): the correlation sums and the overlap counts
            for (int i = 0; i < re.Length; i++)
            {
                re[i] = re[i] * re[i] + im[i] * im[i];
                im[i] = 0;
                mr[i] = mr[i] * mr[i] + mi[i] * mi[i];
                mi[i] = 0;
            }
            Fft2(re, im, nf);
            Fft2(mr, mi, nf);
            double n2 = (double)nf * nf;
            double var0 = re[0] / n2 / Math.Max(mr[0] / n2, 1.0);
            peak = 0;
            peakAngleDeg = 0;
            peakLagPx = 0;
            var ring = new System.Collections.Generic.List<double>();
            double minCount = (double)n * n / 16.0;
            int lmax = (int)Math.Ceiling(1.8 * periodPx);
            for (int ly = -lmax; ly <= lmax; ly++)
                for (int lx = 0; lx <= lmax; lx++)
                {
                    if (lx == 0 && ly < 0) continue;   // the other half-plane is the same correlation
                    if (Math.Abs(lx) >= n || Math.Abs(ly) >= n) continue;
                    double r = Math.Sqrt(lx * lx + (double)ly * ly) / periodPx;
                    bool inPeak = r >= 0.7 && r <= 1.3, inBase = (r >= 0.35 && r <= 0.6) || (r >= 1.45 && r <= 1.8);
                    if (!inPeak && !inBase) continue;
                    int idx = ((ly + nf) % nf) * nf + lx;
                    double cnt = mr[idx] / n2;
                    if (cnt < minCount) continue;
                    double c = re[idx] / n2 / cnt / Math.Max(var0, 1e-30);
                    if (inPeak && c > peak)
                    {
                        peak = c;
                        peakAngleDeg = Math.Atan2(ly, lx) * 180.0 / Math.PI;
                        peakLagPx = r * periodPx;
                    }
                    if (inBase) ring.Add(c);
                }
            ring.Sort();
            baseline = ring.Count > 0 ? ring[(int)(0.95 * (ring.Count - 1))] : 0;
        }

        // In-place 2D FFT (radix 2, rows then columns).
        private static void Fft2(double[] re, double[] im, int n)
        {
            var r1 = new double[n];
            var i1 = new double[n];
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    r1[x] = re[y * n + x];
                    i1[x] = im[y * n + x];
                }
                Fft(r1, i1);
                for (int x = 0; x < n; x++)
                {
                    re[y * n + x] = r1[x];
                    im[y * n + x] = i1[x];
                }
            }
            for (int x = 0; x < n; x++)
            {
                for (int y = 0; y < n; y++)
                {
                    r1[y] = re[y * n + x];
                    i1[y] = im[y * n + x];
                }
                Fft(r1, i1);
                for (int y = 0; y < n; y++)
                {
                    re[y * n + x] = r1[y];
                    im[y * n + x] = i1[y];
                }
            }
        }

        private static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i];
                    re[i] = re[j];
                    re[j] = t;
                    t = im[i];
                    im[i] = im[j];
                    im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2;
                        double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr;
                        im[b] = im[a] - ti;
                        re[a] += tr;
                        im[a] += ti;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }

        // The Cu mask of a field at height z_rel over an n x n window at pixelM (fine footprint).
        internal static bool[] CuMask(DensityFieldSlice f, float x0, float y0, int n, float pixelM, float zRel)
        {
            FieldType cu = f.Types[0];
            float z = cu.BaseM + zRel * (cu.TopM - cu.BaseM);
            var m = new bool[n * n];
            float clear;
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                    m[j * n + i] = f.Sample(x0 + (i + 0.5f) * pixelM, y0 + (j + 0.5f) * pixelM, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f;
            return m;
        }
    }
}
