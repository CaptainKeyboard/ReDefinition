using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // THE PLANET'S CLOUD PATTERN (AKTUELLER-PLAN E10 (3), B2.2; PRUEFPROTOKOLL 640, 641, 660, 702, 769): band-limited random fields (energy in 3
    // to 14 waves round the body) are born every 43 099 s and live four times that, fading in and out as sin^2 of their age; the picture of
    // a moment reads every living field at the place its air had at the field's birth: a BACKWARD PATH of every texel along the mid-level
    // flow plus slowly turning eddies (synop3.py, the method the values were measured with). The stepwise carrying of 643 was built first
    // and loses three quarters of the fine folds with these start fields (769); the exact path costs one trace per picture, on all cores.
    // Equirectangular w x h, row 0 at the north; the flow's history is kept a quarter day apart, as the generator's maps.
    internal sealed class PlanetPattern
    {
        internal const double BirthSeconds = 43098.85, LifeSeconds = 4 * BirthSeconds, EddyTurnSeconds = 172395.4;
        internal const int StepsPerBirth = 64;          // 673 s, synop3.py's substep on Kerbin
        internal const double EddySpeed = 6.0;          // m/s, the rms of the eddies added to the flow (synop3.py EDDY)
        internal const double BandLow = 3.0, BandHigh = 14.0;
        internal const double HighPass = 30.0;          // texels: the Gaussian whose mean is taken out (641)

        internal readonly int W, H;
        internal readonly double RadiusM, SlotSeconds;
        internal readonly ulong Seed;
        private readonly double[] eaU, eaV, ebU, ebV;   // the two eddy fields (unit rms), u along rows, v along columns (numpy's gradient axes)
        private readonly double[] cosLat;
        private readonly Dictionary<long, float[]> starts = new Dictionary<long, float[]>();
        private readonly Dictionary<long, float[][]> flows = new Dictionary<long, float[][]>();

        internal PlanetPattern(int w, int h, double radiusM, double daySeconds, ulong seed)
        {
            W = w; H = h; RadiusM = radiusM; Seed = seed; SlotSeconds = daySeconds / 4.0;
            cosLat = new double[h];
            for (int r = 0; r < h; r++) cosLat[r] = Math.Max(Math.Cos(Math.PI / 2 - (r + 0.5) / h * Math.PI), 0.15);
            var rng = UnitRandom.For(seed, 0xEDD1);
            Curl(Fbm(4.0, ref rng), out eaU, out eaV);
            Curl(Fbm(4.0, ref rng), out ebU, out ebV);
        }

        internal long SlotAt(double t) => (long)Math.Floor(t / SlotSeconds);

        // The mid-level flow (m/s) at the slot's time (slot x SlotSeconds); slots older than the longest life are dropped.
        internal void PutFlow(long slot, float[] east, float[] north)
        {
            flows[slot] = new[] { (float[])east.Clone(), (float[])north.Clone() };
            long keep = slot - (long)Math.Ceiling(LifeSeconds / SlotSeconds) - 2;
            var old = new List<long>(); foreach (long k in flows.Keys) if (k < keep) old.Add(k);
            foreach (long k in old) flows.Remove(k);
        }

        // Whether the flow's history covers a picture at t (the oldest living field's birth back to t).
        internal bool CanPicture(double t)
        {
            long first = SlotAt(t - LifeSeconds) , last = SlotAt(t) + 1;
            for (long k = first; k <= last; k++) if (!flows.ContainsKey(k)) return false;
            return true;
        }

        // The pattern at the time t: zero mean after the high-pass, unit variance. threads: rows are traced in parallel.
        internal void Picture(double t, double[] output, int threads = 0)
        {
            long newest = (long)Math.Floor(t / BirthSeconds);
            var births = new List<long>();
            for (long k = newest; k > newest - 4; k--) if (t - k * BirthSeconds < LifeSeconds && t - k * BirthSeconds > 0) births.Add(k);
            var startFields = new float[births.Count][]; var weights = new double[births.Count]; double w2 = 0;
            for (int b = 0; b < births.Count; b++)
            {
                startFields[b] = Start(births[b]);
                double age = (t - births[b] * BirthSeconds) / LifeSeconds;
                weights[b] = Math.Pow(Math.Sin(Math.PI * age), 2); w2 += weights[b] * weights[b];
            }
            var trimmed = new List<long>(); foreach (long k in starts.Keys) if (k < newest - 4) trimmed.Add(k);
            foreach (long k in trimmed) starts.Remove(k);
            // the path's steps: back to the newest birth in equal parts of at most a 64th of the birth interval, then 64 a birth interval
            var stepEnds = new List<double>(); var birthAtStep = new List<int>();
            double cur = t; int bi = 0;
            for (int b = 0; b < births.Count; b++)
            {
                double target = births[b] * BirthSeconds;
                int n = Math.Max(1, (int)Math.Ceiling((cur - target) / (BirthSeconds / StepsPerBirth) - 1e-9));
                for (int s = 1; s <= n; s++) { stepEnds.Add(cur - (cur - target) * s / n); birthAtStep.Add(s == n ? b : -1); }
                cur = target; bi++;
            }
            double tex = 2.0 * Math.PI * RadiusM / W;
            var opts = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount };
            System.Threading.Tasks.Parallel.For(0, H, opts, r =>
            {
                for (int c = 0; c < W; c++)
                {
                    double pr = r, pc = c, from = t, acc = 0;
                    for (int s = 0; s < stepEnds.Count; s++)
                    {
                        double to = stepEnds[s], dt = from - to, q = 0.5 * (from + to);
                        FlowAt(q, pr, pc, out double ue, out double un);
                        double ph = 2.0 * Math.PI * q / EddyTurnSeconds, ca = Math.Cos(ph), sa = Math.Sin(ph);
                        ue += EddySpeed * (ca * Read(eaU, pr, pc) + sa * Read(ebU, pr, pc));
                        un += EddySpeed * (ca * Read(eaV, pr, pc) + sa * Read(ebV, pr, pc));
                        double cs = ReadCos(pr);
                        pc -= ue * dt / (tex * cs); pc -= Math.Floor(pc / W) * W;
                        pr = Math.Max(0.0, Math.Min(H - 1.0, pr + un * dt / tex));
                        int b = birthAtStep[s];
                        if (b >= 0) acc += weights[b] * Read(startFields[b], pr, pc);
                        from = to;
                    }
                    output[r * W + c] = acc;
                }
            });
            int nn = W * H;
            if (!(w2 > 0)) { Array.Clear(output, 0, nn); return; }
            double k1 = 1.0 / Math.Sqrt(w2);
            for (int i = 0; i < nn; i++) output[i] *= k1;
            double[] low = KindShares.Gauss(output, H, W, HighPass);
            double sum = 0, sum2 = 0;
            for (int i = 0; i < nn; i++) { output[i] -= low[i]; sum += output[i]; sum2 += output[i] * output[i]; }
            double mean = sum / nn, sd = Math.Sqrt(Math.Max(sum2 / nn - mean * mean, 1e-30));
            for (int i = 0; i < nn; i++) output[i] /= sd;
        }

        // The flow at time q (linear between the two slots round it) at (row, column) (bilinear, both axes wrapped as offline).
        private void FlowAt(double q, double r, double c, out double ue, out double un)
        {
            double f = q / SlotSeconds; long k0 = (long)Math.Floor(f); double a = f - k0;
            float[][] A = Get(k0), B = Get(k0 + 1);
            ue = (1 - a) * ReadWrap(A[0], r, c) + a * ReadWrap(B[0], r, c);
            un = (1 - a) * ReadWrap(A[1], r, c) + a * ReadWrap(B[1], r, c);
        }

        private float[][] Get(long slot)
        {
            if (flows.TryGetValue(slot, out float[][] m)) return m;
            long best = long.MinValue; foreach (long k in flows.Keys) if (Math.Abs(k - slot) < Math.Abs(best - slot)) best = k;
            return flows[best];
        }

        private float[] Start(long k)
        {
            if (starts.TryGetValue(k, out float[] f)) return f;
            var rng = UnitRandom.For(Seed, 0xB1A7, k);
            f = Band(ref rng); starts[k] = f; return f;
        }

        // The cover of the picture at the amount (a cover 0..1 per texel): the soft cut (synop3.py, softness 0.8). The level is set so that
        // the cover's mean over the pattern IS the amount (a unit-variance Gaussian pattern under a soft edge of s: the level x sqrt(1 + s^2));
        // synop3.py's level without the factor gave 0.16 where 0.10 was asked and 0.84 for 0.90 (770): the calibrated cover is kept.
        internal static void SoftCut(double[] pattern, float[] amount, float[] cover, double softness = 0.8)
        {
            double keep = Math.Sqrt(1.0 + softness * softness);
            for (int i = 0; i < pattern.Length; i++)
            {
                double a = Math.Max(0.03, Math.Min(0.97, amount[i]));
                double lvl = keep * Math.Sqrt(2.0) * ErfInv(1.0 - 2.0 * a);
                cover[i] = (float)(0.5 * (1.0 + Erf((pattern[i] - lvl) / (softness * Math.Sqrt(2.0)))));
            }
        }

        // Bilinear, rows clamped (the path is clamped already), columns wrapped.
        private double Read(float[] a, double r, double c)
        {
            int r0 = (int)Math.Floor(r); double fr = r - r0; int r1 = Math.Min(r0 + 1, H - 1);
            int c0 = (int)Math.Floor(c); double fc = c - c0; c0 = ((c0 % W) + W) % W; int c1 = (c0 + 1) % W;
            return (1 - fr) * ((1 - fc) * a[r0 * W + c0] + fc * a[r0 * W + c1]) + fr * ((1 - fc) * a[r1 * W + c0] + fc * a[r1 * W + c1]);
        }

        private double Read(double[] a, double r, double c)
        {
            int r0 = (int)Math.Floor(r); double fr = r - r0; int r1 = Math.Min(r0 + 1, H - 1);
            int c0 = (int)Math.Floor(c); double fc = c - c0; c0 = ((c0 % W) + W) % W; int c1 = (c0 + 1) % W;
            return (1 - fr) * ((1 - fc) * a[r0 * W + c0] + fc * a[r0 * W + c1]) + fr * ((1 - fc) * a[r1 * W + c0] + fc * a[r1 * W + c1]);
        }

        // map_coordinates order 1, mode grid-wrap: the rows wrap too (as the offline reads of the flow did).
        private double ReadWrap(float[] a, double r, double c)
        {
            int r0 = (int)Math.Floor(r); double fr = r - r0; int r1 = (r0 + 1) % H;
            int c0 = (int)Math.Floor(c); double fc = c - c0; c0 = ((c0 % W) + W) % W; int c1 = (c0 + 1) % W;
            return (1 - fr) * ((1 - fc) * a[r0 * W + c0] + fc * a[r0 * W + c1]) + fr * ((1 - fc) * a[r1 * W + c0] + fc * a[r1 * W + c1]);
        }

        private double ReadCos(double r)
        {
            int r0 = (int)Math.Floor(r); double fr = r - r0; int r1 = Math.Min(r0 + 1, H - 1);
            return (1 - fr) * cosLat[r0] + fr * cosLat[r1];
        }

        // synop3.py band(): energy only between BandLow and BandHigh cycles round the body, amplitude 1 / k, random phases.
        private float[] Band(ref UnitRandom rng)
        {
            var re = new double[H * W]; var im = new double[H * W];
            for (int r = 0; r < H; r++)
            {
                double kx = ((r <= (H - 1) / 2) ? r : r - H) * 2.0;
                for (int c = 0; c < W; c++)
                {
                    double ky = (c <= (W - 1) / 2) ? c : c - W;
                    double k = Math.Sqrt(kx * kx + ky * ky);
                    double a = k >= BandLow && k <= BandHigh ? 1.0 / Math.Max(k, 1.0) : 0.0;
                    if (c == 0 || c == W / 2) a *= 0.70710678118654752;     // numpy's irfft2 weighs these columns half
                    double p = 2.0 * Math.PI * rng.Next();
                    re[r * W + c] = a * Math.Cos(p); im[r * W + c] = a * Math.Sin(p);
                }
            }
            return Inverse2(re, im);
        }

        // synop3.py fbm() of the eddies: amplitude k^(-slope / 2) with k in cycles per texel (columns at half weight), all scales.
        private double[] Fbm(double slope, ref UnitRandom rng)
        {
            var re = new double[H * W]; var im = new double[H * W];
            for (int r = 0; r < H; r++)
            {
                double kx = ((r <= (H - 1) / 2) ? r : r - H) / (double)H;
                for (int c = 0; c < W; c++)
                {
                    double ky = ((c <= (W - 1) / 2) ? c : c - W) / (double)W * 0.5;
                    double k = Math.Sqrt(kx * kx + ky * ky); if (r == 0 && c == 0) k = 1.0;
                    double a = Math.Pow(k, -slope / 2.0);
                    if (c == 0 || c == W / 2) a *= 0.70710678118654752;
                    double p = 2.0 * Math.PI * rng.Next();
                    re[r * W + c] = a * Math.Cos(p); im[r * W + c] = a * Math.Sin(p);
                }
            }
            float[] f = Inverse2(re, im);
            var d = new double[f.Length]; for (int i = 0; i < f.Length; i++) d[i] = f[i];
            return d;
        }

        // The real part of the 2D transform, mean 0 and unit variance.
        private float[] Inverse2(double[] re, double[] im)
        {
            var br = new double[Math.Max(W, H)]; var bi = new double[Math.Max(W, H)];
            for (int r = 0; r < H; r++)
            {
                for (int c = 0; c < W; c++) { br[c] = re[r * W + c]; bi[c] = im[r * W + c]; }
                SpectralNoise.Fft(br, bi, W);
                for (int c = 0; c < W; c++) { re[r * W + c] = br[c]; im[r * W + c] = bi[c]; }
            }
            for (int c = 0; c < W; c++)
            {
                for (int r = 0; r < H; r++) { br[r] = re[r * W + c]; bi[r] = im[r * W + c]; }
                SpectralNoise.Fft(br, bi, H);
                for (int r = 0; r < H; r++) re[r * W + c] = br[r];
            }
            double s = 0, s2 = 0; int n = W * H;
            for (int i = 0; i < n; i++) { s += re[i]; s2 += re[i] * re[i]; }
            double m = s / n, sd = Math.Sqrt(Math.Max(s2 / n - m * m, 1e-300));
            var o = new float[n]; for (int i = 0; i < n; i++) o[i] = (float)((re[i] - m) / sd);
            return o;
        }

        // numpy.gradient along rows (u) and columns (v): central inside, one-sided at the rims; scaled to unit rms speed.
        private void Curl(double[] psi, out double[] u, out double[] v)
        {
            int n = W * H; u = new double[n]; v = new double[n];
            for (int r = 0; r < H; r++)
                for (int c = 0; c < W; c++)
                {
                    int i = r * W + c;
                    u[i] = r == 0 ? psi[W + c] - psi[c] : (r == H - 1 ? psi[i] - psi[i - W] : 0.5 * (psi[i + W] - psi[i - W]));
                    v[i] = c == 0 ? psi[i + 1] - psi[i] : (c == W - 1 ? psi[i] - psi[i - 1] : 0.5 * (psi[i + 1] - psi[i - 1]));
                }
            double s = 0; for (int i = 0; i < n; i++) s += u[i] * u[i] + v[i] * v[i];
            double k = 1.0 / Math.Sqrt(s / n);
            for (int i = 0; i < n; i++) { u[i] *= k; v[i] *= k; }
        }

        // Abramowitz and Stegun 7.1.26 (error below 1.5e-7).
        internal static double Erf(double x)
        {
            double s = Math.Sign(x); x = Math.Abs(x);
            double t = 1.0 / (1.0 + 0.3275911 * x);
            double y = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
            return s * y;
        }

        // The inverse error function: Giles' approximation, then two Newton steps on Erf.
        internal static double ErfInv(double x)
        {
            x = Math.Max(-0.999999, Math.Min(0.999999, x));
            double w = -Math.Log((1.0 - x) * (1.0 + x)), p;
            if (w < 5.0)
            {
                w -= 2.5;
                p = 2.81022636e-08; p = 3.43273939e-07 + p * w; p = -3.5233877e-06 + p * w; p = -4.39150654e-06 + p * w; p = 0.00021858087 + p * w;
                p = -0.00125372503 + p * w; p = -0.00417768164 + p * w; p = 0.246640727 + p * w; p = 1.50140941 + p * w;
            }
            else
            {
                w = Math.Sqrt(w) - 3.0;
                p = -0.000200214257; p = 0.000100950558 + p * w; p = 0.00134934322 + p * w; p = -0.00367342844 + p * w; p = 0.00573950773 + p * w;
                p = -0.0076224613 + p * w; p = 0.00943887047 + p * w; p = 1.00167406 + p * w; p = 2.83297682 + p * w;
            }
            double y = p * x;
            for (int k = 0; k < 2; k++) y -= (Erf(y) - x) / (2.0 / Math.Sqrt(Math.PI) * Math.Exp(-y * y));
            return y;
        }
    }
}
