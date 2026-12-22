using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // SAV-1 item 0 (d) THE MOTION TOOL'S METRICS (SAVINGS-DESIGN rev 2 section 6, fixed before the run; DECISIONS D-GF-66 (b)), engine-free
    // over read-back pictures: W x H RGBA floats, row y at 4 W y, premultiplied rgb + a (the accumulation before the composite). R is the
    // reference (the same pose and frame time rendered still with cell 1 and >= 64 accumulated frames), A the moving frame's accumulation.
    // The pixel difference D(p, q) is the mean of the four channels' |p - q|.
    //   EDGES       pixels of R with |grad a| > EdgeGradient (central differences), n the unit normal toward rising a
    //   GHOST       G = sum over edges e of sum_{k=1..16} D(A, R) at e - k m_hat, divided by sum over the same edges of 16 x C(e),
    //               C(e) = D(R(e + 2 n), R(e - 2 n)) the edge contrast; m_hat the edge's unit screen motion (where its content came from is
    //               e - m); samples off the picture are left out of both sums. Bar G <= 2 % at 90 deg/s (P4-v4 3.1 (b) / FT2)
    //   EDGE WIDTH  the 10-90 % rise of a along n (bilinear, t in [-8, 8] px, step 0.25), the median over edges whose profile rises by
    //               >= 0.1; bar width(A) <= width(R) + 1 px (FT2)
    //   WARPED RESIDUAL  A(N - 1) read at the previous-frame position of each pixel of A(N) (our reprojection: the pixel's cloud point at its
    //               d_c, the camera's motion), r = |a_warp - a_N| / C_local over the pixels with a_N > MaskA, C_local the opacity range of A(N)
    //               in a 9 x 9 window (at least MinContrast); median and p95; bars median <= 2 %, p95 <= 6 % (FT2)
    //   SHARPNESS / ERROR (the D-GF-8 metric of the deleted FieldI1Scene.MotionCompare, a4fd0cf4^): err = mean D over the pixels with a > MaskA
    //               in either, sharp = mean opacity gradient (right and upper neighbours) moving / still on that mask
    //   OCCLUDER GHOST  the ghost over the OCCLUDER side of a near opaque object's edge (P4 F4-f depth bar: no cloud trail over the nearer
    //               object): sum of D(A, R) over the object's pixels within 16 px of its boundary, over sum of 16 x C(b) on its boundary pixels
    internal static class ReconMotionMetrics
    {
        internal const float MaskA = 0.02f, EdgeGradient = 0.05f;
        internal const int Band = 16, ContrastStep = 2, LocalWindow = 9;
        internal const double MinContrast = 0.05, WidthReach = 8.0, WidthStep = 0.25, MinRise = 0.1;

        internal struct Edge
        {
            internal int X, Y;
            internal float Nx, Ny;
        }

        // a pixel's screen motion (px per frame, from where its content was in the previous frame to here); false where none is known
        internal delegate bool PixelVector(int x, int y, out double vx, out double vy);

        internal static double Diff(float[] a, float[] b, int i)
        {
            int k = 4 * i;
            return 0.25 * (Math.Abs(a[k] - b[k]) + Math.Abs(a[k + 1] - b[k + 1]) + Math.Abs(a[k + 2] - b[k + 2]) + Math.Abs(a[k + 3] - b[k + 3]));
        }

        private static double DiffAt(float[] a, int ia, float[] b, int ib)
        {
            int p = 4 * ia, q = 4 * ib;
            return 0.25 * (Math.Abs(a[p] - b[q]) + Math.Abs(a[p + 1] - b[q + 1]) + Math.Abs(a[p + 2] - b[q + 2]) + Math.Abs(a[p + 3] - b[q + 3]));
        }

        private static float Alpha(float[] img, int w, int x, int y)
        {
            float a = img[4 * (y * w + x) + 3];
            return a >= 0f ? Math.Min(a, 1f) : 0f;
        }

        // the edges of a picture (every `every`-th pixel per axis; 1 = all)
        internal static List<Edge> Edges(float[] r, int w, int h, int every = 1)
        {
            var list = new List<Edge>();
            int s = Math.Max(1, every);
            for (int y = 1; y + 1 < h; y += s)
                for (int x = 1; x + 1 < w; x += s)
                {
                    double gx = 0.5 * (Alpha(r, w, x + 1, y) - Alpha(r, w, x - 1, y)), gy = 0.5 * (Alpha(r, w, x, y + 1) - Alpha(r, w, x, y - 1));
                    double g = Math.Sqrt(gx * gx + gy * gy);
                    if (!(g > EdgeGradient)) continue;
                    list.Add(new Edge { X = x, Y = y, Nx = (float)(gx / g), Ny = (float)(gy / g) });
                }
            return list;
        }

        private static bool Inside(int x, int y, int w, int h)
        {
            return x >= 0 && y >= 0 && x < w && y < h;
        }

        // C(e) = D(R(e + 2 n), R(e - 2 n)); NaN when a side is off the picture
        internal static double Contrast(float[] r, int w, int h, int x, int y, double nx, double ny)
        {
            int x1 = (int)Math.Round(x + ContrastStep * nx), y1 = (int)Math.Round(y + ContrastStep * ny);
            int x0 = (int)Math.Round(x - ContrastStep * nx), y0 = (int)Math.Round(y - ContrastStep * ny);
            if (!Inside(x0, y0, w, h) || !Inside(x1, y1, w, h)) return double.NaN;
            return DiffAt(r, y1 * w + x1, r, y0 * w + x0);
        }

        // GHOST ENERGY (fractions; NaN without a measurable edge), D-GF-71 (SAV1-METRIC-CHECK F1-F3):
        //   raw  = sum over the trailing band of |A - R| / sum 16 C(e): the rev 2 formula as written (a record: it also counts the
        //          reconstruction's still-state difference from the cell 1 reference, c3 ~.08-.10 with no trail)
        //   own  = max(0, sum over the trailing band of (|A - R| - |S - R|)) / sum 16 C(e), S the variant's OWN converged still at the same
        //          pose and UT, pixel-matched: the still-state difference taken out where it is, not by a side baseline; THE BAR ROW (2 %)
        //   lead = the same band AHEAD of the edge, |A - R| / sum 16 C (a record; D-GF-69's lead baseline is withdrawn: cloud-interior error
        //          ahead of an isolated trailing edge hid most of a real trail)
        // own is NaN without a still (s null).
        internal static double Ghost(float[] a, float[] r, int w, int h, List<Edge> edges, PixelVector motion)
        {
            double own, lead;
            return Ghost(a, r, null, w, h, edges, motion, out own, out lead);
        }

        // returns raw
        internal static double Ghost(float[] a, float[] r, float[] s, int w, int h, List<Edge> edges, PixelVector motion, out double own, out double lead)
        {
            double trail = 0.0, trailOwn = 0.0, ahead = 0.0, den = 0.0, denLead = 0.0;
            foreach (Edge e in edges)
            {
                double mx, my;
                if (!motion(e.X, e.Y, out mx, out my)) continue;
                double m = Math.Sqrt(mx * mx + my * my);
                if (!(m > 1e-3)) continue;
                double c = Contrast(r, w, h, e.X, e.Y, e.Nx, e.Ny);
                if (double.IsNaN(c)) continue;
                mx /= m;
                my /= m;
                int valid = 0, validLead = 0;
                for (int k = 1; k <= Band; k++)
                {
                    int px = (int)Math.Round(e.X - k * mx), py = (int)Math.Round(e.Y - k * my);
                    if (Inside(px, py, w, h))
                    {
                        int i = py * w + px;
                        double d = Diff(a, r, i);
                        trail += d;
                        if (s != null) trailOwn += d - Diff(s, r, i);
                        valid++;
                    }
                    int qx = (int)Math.Round(e.X + k * mx), qy = (int)Math.Round(e.Y + k * my);
                    if (Inside(qx, qy, w, h))
                    {
                        ahead += Diff(a, r, qy * w + qx);
                        validLead++;
                    }
                }
                den += valid * c;
                denLead += validLead * c;
            }
            own = s != null && den > 0.0 ? Math.Max(0.0, trailOwn) / den : double.NaN;
            lead = denLead > 0.0 ? ahead / denLead : double.NaN;
            return den > 0.0 ? trail / den : double.NaN;
        }

        private static double Bilinear(float[] img, int w, int h, double fx, double fy)
        {
            // fx, fy in pixel units, centres at integers
            fx = Math.Max(0.0, Math.Min(w - 1.0, fx));
            fy = Math.Max(0.0, Math.Min(h - 1.0, fy));
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            int x1 = Math.Min(w - 1, x0 + 1), y1 = Math.Min(h - 1, y0 + 1);
            double tx = fx - x0, ty = fy - y0;
            double a = Alpha(img, w, x0, y0) * (1 - tx) + Alpha(img, w, x1, y0) * tx;
            double b = Alpha(img, w, x0, y1) * (1 - tx) + Alpha(img, w, x1, y1) * tx;
            return a * (1 - ty) + b * ty;
        }

        // the 10-90 % rise of a along the edge's normal (px); NaN when the profile rises by less than MinRise. D-GF-69 metric check: the
        // first version took lo / hi over the whole +-8 px profile and the first crossing from its start, so in textured cloud (the profile
        // high again 8 px behind the edge) both crossings fell on t = -8 and the width was 0 (the cell 1 reference: width_r 0.000 median).
        // Now the rise is the MONOTONE segment through the edge: from t = 0 down the profile while it falls (lo) and up while it rises (hi),
        // the 10 % and 90 % crossings inside that segment.
        internal static double EdgeWidth(float[] img, int w, int h, Edge e)
        {
            int n = (int)(2 * WidthReach / WidthStep) + 1;
            var prof = new double[n];
            for (int i = 0; i < n; i++)
            {
                double t = -WidthReach + i * WidthStep;
                prof[i] = Bilinear(img, w, h, e.X + t * e.Nx, e.Y + t * e.Ny);
            }
            // D-GF-71 (SAV1-METRIC-CHECK F4): the walk stops only on a reversal larger than WalkTolerance (at least .02, 10 % of the rise so
            // far), so a noise dip in a shoulder does not end the segment; lo / hi are the extremes reached
            int c = n / 2, iLo = c, iHi = c;
            for (int i = c - 1; i >= 0; i--)
            {
                if (prof[i] > prof[iLo] + WalkTolerance(prof[c] - prof[iLo])) break;
                if (prof[i] <= prof[iLo]) iLo = i;
            }
            for (int i = c + 1; i < n; i++)
            {
                if (prof[i] < prof[iHi] - WalkTolerance(prof[iHi] - prof[c])) break;
                if (prof[i] >= prof[iHi]) iHi = i;
            }
            double lo = prof[iLo], hi = prof[iHi];
            if (!(hi - lo >= MinRise)) return double.NaN;
            double a10 = lo + 0.1 * (hi - lo), a90 = lo + 0.9 * (hi - lo);
            double t10 = Crossing(prof, iLo, iHi, a10), t90 = Crossing(prof, iLo, iHi, a90);
            if (double.IsNaN(t10) || double.IsNaN(t90)) return double.NaN;
            return Math.Abs(t90 - t10);
        }

        // the first t in samples [i0, i1] where the profile reaches level v, interpolated between samples
        private static double Crossing(double[] prof, int i0, int i1, double v)
        {
            if (prof[i0] >= v) return -WidthReach + i0 * WidthStep;
            for (int i = i0 + 1; i <= i1; i++)
                if (prof[i] >= v)
                {
                    double f = (v - prof[i - 1]) / Math.Max(1e-12, prof[i] - prof[i - 1]);
                    return -WidthReach + (i - 1 + f) * WidthStep;
                }
            return double.NaN;
        }

        internal const double WalkToleranceMin = 0.02, WalkToleranceShare = 0.1;

        private static double WalkTolerance(double riseSoFar)
        {
            return Math.Max(WalkToleranceMin, WalkToleranceShare * Math.Max(0.0, riseSoFar));
        }

        // the median edge width over the edges (every `every`-th); NaN without one
        internal static double EdgeWidthMedian(float[] img, int w, int h, List<Edge> edges, int every = 1)
        {
            var v = new List<double>();
            for (int i = 0; i < edges.Count; i += Math.Max(1, every))
            {
                double x = EdgeWidth(img, w, h, edges[i]);
                if (!double.IsNaN(x)) v.Add(x);
            }
            return Percentile(v, 0.5);
        }

        // D-GF-71 (SAV1-METRIC-CHECK F5): the medians of two pictures over the SAME edges (valid in both), so an edge that blurs below
        // MinRise in one picture leaves both populations; pairs = the edges valid in both, validX / validY per picture
        internal static void PairedWidthMedians(float[] x, float[] y, int w, int h, List<Edge> edges, int every, out double medX, out double medY,
            out int pairs, out int validX, out int validY)
        {
            var vx = new List<double>();
            var vy = new List<double>();
            validX = validY = 0;
            for (int i = 0; i < edges.Count; i += Math.Max(1, every))
            {
                double a = EdgeWidth(x, w, h, edges[i]), b = EdgeWidth(y, w, h, edges[i]);
                if (!double.IsNaN(a)) validX++;
                if (!double.IsNaN(b)) validY++;
                if (double.IsNaN(a) || double.IsNaN(b)) continue;
                vx.Add(a);
                vy.Add(b);
            }
            pairs = vx.Count;
            medX = Percentile(vx, 0.5);
            medY = Percentile(vy, 0.5);
        }

        internal static double Percentile(List<double> v, double q)
        {
            if (v.Count == 0) return double.NaN;
            v.Sort();
            int k = Math.Min(v.Count - 1, Math.Max(0, (int)Math.Ceiling(q * v.Count) - 1));
            return v[k];
        }

        // the opacity range of each pixel's LocalWindow x LocalWindow window (separable min / max)
        internal static float[] LocalRange(float[] img, int w, int h)
        {
            int rad = LocalWindow / 2;
            var mn = new float[w * h];
            var mx = new float[w * h];
            var mn2 = new float[w * h];
            var mx2 = new float[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (int d = -rad; d <= rad; d++)
                    {
                        int xx = Math.Max(0, Math.Min(w - 1, x + d));
                        float a = Alpha(img, w, xx, y);
                        if (a < lo) lo = a;
                        if (a > hi) hi = a;
                    }
                    mn[y * w + x] = lo;
                    mx[y * w + x] = hi;
                }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (int d = -rad; d <= rad; d++)
                    {
                        int yy = Math.Max(0, Math.Min(h - 1, y + d));
                        int i = yy * w + x;
                        if (mn[i] < lo) lo = mn[i];
                        if (mx[i] > hi) hi = mx[i];
                    }
                    mn2[y * w + x] = lo;
                    mx2[y * w + x] = hi;
                }
            var range = new float[w * h];
            for (int i = 0; i < range.Length; i++) range[i] = mx2[i] - mn2[i];
            return range;
        }

        // WARPED RESIDUAL: source(x, y) gives the previous-frame pixel position (centres at integers) of the pixel's own cloud point
        internal static void WarpedResidual(float[] cur, float[] prev, int w, int h, PixelVector source, out double median, out double p95, out int pixels)
        {
            float[] range = LocalRange(cur, w, h);
            var r = new List<double>();
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float a = Alpha(cur, w, x, y);
                    if (!(a > MaskA)) continue;
                    double sx, sy;
                    if (!source(x, y, out sx, out sy)) continue;
                    if (sx < 0.0 || sy < 0.0 || sx > w - 1 || sy > h - 1) continue;
                    double c = Math.Max(MinContrast, range[y * w + x]);
                    r.Add(Math.Abs(Bilinear(prev, w, h, sx, sy) - a) / c);
                }
            pixels = r.Count;
            median = Percentile(r, 0.5);
            p95 = Percentile(r, 0.95);
        }

        // SHARPNESS / ERROR (FieldI1Scene.MotionCompare of a4fd0cf4^, unchanged): err = mean D over the pixels with a > MaskA in either; sharp
        // = the moving picture's mean opacity gradient (right and upper neighbours) over the still's on that mask; mask = its screen share
        internal static void SharpnessError(float[] a, float[] b, int w, int h, out double err, out double sharp, out double mask)
        {
            double e = 0.0, ga = 0.0, gb = 0.0;
            int n = 0;
            for (int y = 0; y + 1 < h; y++)
                for (int x = 0; x + 1 < w; x++)
                {
                    int i = 4 * (y * w + x);
                    if (!(a[i + 3] > MaskA) && !(b[i + 3] > MaskA)) continue;
                    n++;
                    for (int c = 0; c < 4; c++) e += Math.Abs(a[i + c] - b[i + c]);
                    int rr = i + 4, u = i + 4 * w;
                    ga += Math.Abs(a[rr + 3] - a[i + 3]) + Math.Abs(a[u + 3] - a[i + 3]);
                    gb += Math.Abs(b[rr + 3] - b[i + 3]) + Math.Abs(b[u + 3] - b[i + 3]);
                }
            err = n > 0 ? e / (4.0 * n) : double.NaN;
            sharp = gb > 0.0 ? ga / gb : double.NaN;
            mask = n / (double)((w - 1) * (h - 1));
        }

        // OCCLUDER GHOST over a near object's pixels (mask true) within Band px of its boundary (4-neighbour steps), normalised by 16 x the
        // cloud contrast across its boundary pixels (C(b) along the mask's outward normal); NaN without contrast
        internal static double OccluderGhost(float[] a, float[] r, int w, int h, bool[] mask)
        {
            var dist = new int[w * h];
            for (int i = 0; i < dist.Length; i++) dist[i] = int.MaxValue;
            var queue = new Queue<int>();
            double den = 0.0;
            for (int y = 1; y + 1 < h; y++)
                for (int x = 1; x + 1 < w; x++)
                {
                    int i = y * w + x;
                    if (!mask[i]) continue;
                    bool boundary = !mask[i - 1] || !mask[i + 1] || !mask[i - w] || !mask[i + w];
                    if (!boundary) continue;
                    dist[i] = 1;
                    queue.Enqueue(i);
                    // outward normal: from the mask toward its outside
                    double nx = (mask[i - 1] ? 1.0 : 0.0) - (mask[i + 1] ? 1.0 : 0.0), ny = (mask[i - w] ? 1.0 : 0.0) - (mask[i + w] ? 1.0 : 0.0);
                    double nl = Math.Sqrt(nx * nx + ny * ny);
                    if (!(nl > 0.0)) continue;
                    double c = Contrast(r, w, h, x, y, nx / nl, ny / nl);
                    if (!double.IsNaN(c)) den += Band * c;
                }
            double num = 0.0;
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                num += Diff(a, r, i);
                if (dist[i] >= Band) continue;
                int x = i % w, y = i / w;
                foreach (int j in new[] { x > 0 ? i - 1 : -1, x + 1 < w ? i + 1 : -1, y > 0 ? i - w : -1, y + 1 < h ? i + w : -1 })
                {
                    if (j < 0 || !mask[j] || dist[j] != int.MaxValue) continue;
                    dist[j] = dist[i] + 1;
                    queue.Enqueue(j);
                }
            }
            return den > 0.0 ? num / den : double.NaN;
        }
    }
}
