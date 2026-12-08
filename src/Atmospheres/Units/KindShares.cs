using System;

namespace ReDefinition.Atmospheres
{
    // The five kinds the weather hands down (AKTUELLER-PLAN E10, G2, G4): cumulus (fair, under a sheet), sheets (stratocumulus and stratus),
    // layers by lifting (altocumulus, altostratus, nimbostratus), deep convection, trails (cirrus, cirrostratus).
    internal enum CloudKind { Cumulus = 0, Sheets = 1, Layers = 2, Deep = 3, Trails = 4 }

    // THE KINDS' SHARES PER PLACE (row 757; kinds_clim.py, its third form, with the factors 1.6 / 1.6 / 0.9 / 1.0 / 0.75): each kind's weight
    // from the existing generator's smooth fields; the total cover (the running mean of the calibrated cover) split among the kinds in
    // proportion to their weights. Equirectangular maps, row 0 at the north pole, as the generator's WeatherMap holds them; smoothing in
    // texels, wrapped on both axes exactly as the offline script did (scipy's gaussian_filter, mode 'wrap', truncate 4).
    internal static class KindShares
    {
        internal const int Count = 5;
        internal static readonly double[] Factors = { 1.6, 1.6, 0.9, 1.0, 0.75 };

        // Inputs h x w: humidity low and high, descent, uplift, instability, the convective cell reach, and the total cover (already
        // the running mean). Output: shares[kind][texel], each kind's cover share, summing to the total (less a small reserve).
        internal static double[][] Compute(int h, int w, float[] humidityLow, float[] humidityHigh, float[] descent, float[] uplift,
                                           float[] instability, float[] cellReach, float[] totalCover)
        {
            int n = h * w;
            double[] hl = Gauss(ToDouble(humidityLow), h, w, 4.0), hh = Gauss(ToDouble(humidityHigh), h, w, 4.0);
            var upRaw = new double[n]; for (int i = 0; i < n; i++) upRaw[i] = Math.Min(uplift[i], 1.0f);
            double[] up = Gauss(upRaw, h, w, 2.0);
            // cold-air cumulus behind the lows: the uplift moved 14 texels east, smoothed, outside 30 degrees of the equator
            var rolled = new double[n];
            for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) rolled[r * w + c] = up[r * w + ((c - 14) % w + w) % w];
            double[] coldS = Gauss(rolled, h, w, 6.0);
            double[] cr = Gauss(ToDouble(cellReach), h, w, 3.0);
            var cold = new double[n]; var dp = new double[n];
            for (int r = 0; r < h; r++)
            {
                double lat = 90.0 + r * (-180.0 / (h - 1));   // numpy.linspace's arithmetic: the row at 30 degrees south lands just beyond 30, as offline
                for (int c = 0; c < w; c++)
                {
                    int i = r * w + c;
                    cold[i] = Math.Abs(lat) > 30.0 ? C(coldS[i] * 2.0) : 0.0;
                    dp[i] = C(C(instability[i] * 1.5) * (0.3 + up[i]) + cr[i] * 3.0) * hl[i] * 0.6 + 0.25 * cold[i] * hl[i];
                }
            }
            double[] dpS = Gauss(dp, h, w, 6.0);
            var shares = new double[Count][];
            for (int k = 0; k < Count; k++) shares[k] = new double[n];
            var a = new double[Count];
            for (int i = 0; i < n; i++)
            {
                double de = descent[i], ins = instability[i], hlv = hl[i], hhv = hh[i], upv = up[i];
                a[0] = C(hlv * C(ins * 2.5) * (1 - 0.6 * de) * (1 - upv) * 0.6 + 1.6 * cold[i] * hlv);
                a[1] = C(hlv * C(de * 1.6) * (1 - C(ins * 2.5) * 0.7) * (1 - C(1.5 * upv)) * (1 - 0.8 * C(hhv * 1.5)));
                a[2] = C(C(upv * 1.3) * (0.4 + 0.6 * hlv) + 0.6 * hlv * C(hhv * 1.5) * (1 - de));
                a[3] = dp[i];
                a[4] = C(hhv * (0.3 + 0.7 * C(upv + ins)) + 2.5 * dpS[i]);
                double sum = 1e-3;
                for (int k = 0; k < Count; k++) { a[k] *= Factors[k]; sum += a[k]; }
                double tot = Math.Max(0.02, Math.Min(0.98, totalCover[i]));
                for (int k = 0; k < Count; k++) shares[k][i] = tot * a[k] / sum;
            }
            return shares;
        }

        private static double C(double x) => x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x);

        private static double[] ToDouble(float[] a) { var d = new double[a.Length]; for (int i = 0; i < a.Length; i++) d[i] = a[i]; return d; }

        // scipy.ndimage.gaussian_filter(a, sigma, mode='wrap') on an h x w map (truncate 4).
        internal static double[] Gauss(double[] a, int h, int w, double sigma)
        {
            int rad = (int)(4.0 * sigma + 0.5);
            var k = new double[2 * rad + 1]; double s = 0;
            for (int i = -rad; i <= rad; i++) { k[i + rad] = Math.Exp(-0.5 * i * i / (sigma * sigma)); s += k[i + rad]; }
            for (int i = 0; i < k.Length; i++) k[i] /= s;
            var t = new double[a.Length]; var o = new double[a.Length];
            for (int r = 0; r < h; r++)
                for (int c = 0; c < w; c++)
                {
                    double acc = 0; for (int q = -rad; q <= rad; q++) acc += k[q + rad] * a[r * w + ((c + q) % w + w) % w]; t[r * w + c] = acc;
                }
            for (int r = 0; r < h; r++)
                for (int c = 0; c < w; c++)
                {
                    double acc = 0; for (int q = -rad; q <= rad; q++) acc += k[q + rad] * t[(((r + q) % h + h) % h) * w + c]; o[r * w + c] = acc;
                }
            return o;
        }
    }
}
