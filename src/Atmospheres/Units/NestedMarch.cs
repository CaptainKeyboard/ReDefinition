using System;
using System.Threading.Tasks;

namespace ReDefinition.Atmospheres
{
    // THE MARCH THROUGH TWO NESTED VOLUMES, ON THE CPU (AKTUELLER-PLAN B4.3b): the twin of the GPU's nested march. The fine volume (cells of
    // D0, its corner at (X0, Y0, 0)) inside the coarse one (cells of D1, its corner at (0, 0, 0)); a sample is taken from the finest
    // volume that holds it, the step is that volume's cell. Fine samples: as UnitMarch (the first scattering exact, the later ones by netg).
    // Coarse samples: the coarse twin's own source (the first scattering by the coarse sun's light, the later ones by netg on the coarse
    // inputs) x exp(the coarse network's factor) (B4.4). Sources are normalised per the trace's flux and a cell's volume, so both volumes
    // speak the same units: the first scattering's part is extinction x phase / mu0 x light, the later one netg x Ys x extinction /
    // (mu0 x F0 x 40^3), F0 = 6e6 photons over (10.24 km)^2 (the training blocks').
    internal sealed class NestedMarch
    {
        internal const double F0 = 6e6 / (10240.0 * 10240.0);
        internal int MaxSteps = 256;

        // fine
        internal int N0, Nz0; internal double D0, X0, Y0;
        internal double[] Beta0, Light0, Up0; internal double[][] Means0;
        // coarse
        internal int N1, Nz1; internal double D1;
        internal CoarseBlock C1; internal double[] Light1, Up1; internal double[][] Box1; internal CoarseLightNet Net1;
        internal double Mu0;

        private static double Lg(double a) => Math.Log10(a + 1e-5) + 5.0;


        // B4.5 (c): the sample's place inside its step, per pixel and frame (an integer hash, bit-equal on the GPU): against the stripes of
        // steps that begin at the same place on neighbouring rays; 0.5 = the middle (no offset). Frame < 0: no offset.
        internal int Frame = -1;

        internal static double Offset(int px, int py, int frame)
        {
            unchecked
            {
                uint h = (uint)px * 1973u + (uint)py * 9277u + (uint)frame * 26699u | 1u;
                h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16;
                return (h & 0xFFFFFFu) / 16777216.0;
            }
        }

        internal double Pixel(double[] cam, double[] dir) => Pixel(cam, dir, 0.5);

        internal double Pixel(double[] cam, double[] dir, double u)
        {
            double t0 = 0, t1 = double.MaxValue;
            double lx = N1 * D1, lz = Nz1 * D1;
            if (!Slab(cam[0], dir[0], 0, lx, ref t0, ref t1) || !Slab(cam[1], dir[1], 0, lx, ref t0, ref t1) || !Slab(cam[2], dir[2], 0, lz, ref t0, ref t1)) return 0.0;
            double[] sun = { Math.Sqrt(1 - Mu0 * Mu0), 0.0, -Mu0 }, d = { -dir[0], -dir[1], -dir[2] };
            double cosSv = sun[0] * d[0] + sun[1] * d[1] + sun[2] * d[2], phase = LightTwin.Hg(cosSv);
            var x = new double[LightNetWeights.Inputs]; var h1 = new double[LightNetWeights.Hidden]; var h2 = new double[LightNetWeights.Hidden];
            var xc = new float[CoarseLight.Inputs]; var g1 = new double[Net1.Hidden]; var g2 = new double[Net1.Hidden];
            double trans = 1.0, tau = 0.0, sum = 0.0, t = t0;
            for (int s = 0; s < MaxSteps && t < t1; s++)
            {
                double px = cam[0] + t * dir[0], py = cam[1] + t * dir[1], pz = cam[2] + t * dir[2];
                bool fine = px >= X0 && px < X0 + N0 * D0 && py >= Y0 && py < Y0 + N0 * D0 && pz >= 0 && pz < Nz0 * D0;
                double step = fine ? D0 : D1, beta, source = 0.0;
                // the sample in the middle of the step
                double tm = t + u * step;
                px = cam[0] + tm * dir[0]; py = cam[1] + tm * dir[1]; pz = cam[2] + tm * dir[2];
                if (fine)
                {
                    double cx = (px - X0) / D0 - 0.5, cy = (py - Y0) / D0 - 0.5, cz = pz / D0 - 0.5;
                    beta = LightTwin.At(Beta0, N0, N0, Nz0, cx, cy, cz);
                    if (beta > 1e-4)
                    {
                        double light = LightTwin.At(Light0, N0, N0, Nz0, cx, cy, cz), tv = tau + 0.5 * beta * step;
                        int n = 0;
                        for (int b = 0; b < 6; b++) x[n++] = Lg(LightTwin.At(Means0[b], N0, N0, Nz0, cx, cy, cz));
                        for (int b = 1; b < 6; b++) { double k = LightTwin.Box[b] / D0; x[n++] = Lg(LightTwin.At(Means0[b], N0, N0, Nz0, cx - k * sun[0], cy - k * sun[1], cz - k * sun[2])); }
                        Tail(x, ref n, light, LightTwin.At(Up0, N0, N0, Nz0, cx, cy, cz), tv, cosSv, d);
                        for (int b = 1; b < 6; b++) { double k = LightTwin.Box[b] / D0; x[16 + b] = Lg(LightTwin.At(Means0[b], N0, N0, Nz0, cx + k * d[0], cy + k * d[1], cz + k * d[2])); }
                        source = beta * phase / Mu0 * light + Math.Max(LightTwin.Net(x, h1, h2), 0.0) * LightNetWeights.Ys * beta / (Mu0 * F0 * 64000.0);
                    }
                }
                else
                {
                    double cx = px / D1 - 0.5, cy = py / D1 - 0.5, cz = pz / D1 - 0.5;
                    beta = LightTwin.At(C1.Mean, N1, N1, Nz1, cx, cy, cz);
                    if (beta > 1e-5)
                    {
                        double light = LightTwin.At(Light1, N1, N1, Nz1, cx, cy, cz), up = LightTwin.At(Up1, N1, N1, Nz1, cx, cy, cz), tv = tau + 0.5 * beta * step;
                        // the coarse twin's own source: netg on the coarse inputs (boxes below a cell = the cell: 1, 1, 1, 3, 5, 9 cells)
                        double later = 0.0;
                        if (beta > 1e-4)
                        {
                            int n = 0;
                            for (int b = 0; b < 6; b++) x[n++] = Lg(CoarseBox(b, cx, cy, cz));
                            for (int b = 1; b < 6; b++) { double k = LightTwin.Box[b] / D1; x[n++] = Lg(CoarseBox(b, cx - k * sun[0], cy - k * sun[1], cz - k * sun[2])); }
                            Tail(x, ref n, light, up, tv, cosSv, d);
                            for (int b = 1; b < 6; b++) { double k = LightTwin.Box[b] / D1; x[16 + b] = Lg(CoarseBox(b, cx + k * d[0], cy + k * d[1], cz + k * d[2])); }
                            later = Math.Max(LightTwin.Net(x, h1, h2), 0.0) * LightNetWeights.Ys * beta / (Mu0 * F0 * 64000.0);
                        }
                        double own = beta * phase / Mu0 * light + later;
                        // the coarse factor's 25 inputs at the sample
                        int q = 0;
                        xc[q++] = (float)Lg(beta); xc[q++] = (float)LightTwin.At(C1.Fraction, N1, N1, Nz1, cx, cy, cz); xc[q++] = (float)LightTwin.At(C1.Clump, N1, N1, Nz1, cx, cy, cz);
                        for (int b = 0; b < 3; b++) xc[q++] = (float)Lg(LightTwin.At(Box1[b], N1, N1, Nz1, cx, cy, cz));
                        for (int b = 0; b < 3; b++) { int k = CoarseLight.Boxes[b]; xc[q++] = (float)Lg(LightTwin.At(Box1[b], N1, N1, Nz1, cx - k * sun[0], cy - k * sun[1], cz - k * sun[2])); }
                        for (int b = 0; b < 3; b++) { int k = CoarseLight.Boxes[b]; xc[q++] = (float)Lg(LightTwin.At(Box1[b], N1, N1, Nz1, cx + k * d[0], cy + k * d[1], cz + k * d[2])); }
                        double ts = -Math.Log(Math.Max(light, 1e-30));
                        xc[q++] = (float)Math.Exp(-ts); xc[q++] = (float)Math.Exp(-0.3 * ts); xc[q++] = (float)Math.Exp(-0.1 * ts);
                        xc[q++] = (float)Math.Exp(-up); xc[q++] = (float)Math.Exp(-0.3 * up); xc[q++] = (float)Math.Exp(-0.1 * up);
                        xc[q++] = (float)Math.Exp(-tv); xc[q++] = (float)Math.Exp(-0.3 * tv); xc[q++] = (float)Math.Exp(-0.1 * tv);
                        xc[q++] = (float)cosSv; xc[q++] = (float)Mu0; xc[q++] = (float)d[2]; xc[q++] = (float)Math.Log(D1 / 40.0, 2);
                        source = own * Math.Exp(Net1.LogFactor(xc, 0, g1, g2));
                    }
                }
                double bd = beta * step;
                if (beta > 1e-5) sum += source * trans * (1 - Math.Exp(-bd)) / bd;
                trans *= Math.Exp(-bd); tau += bd;
                if (trans < 1e-4) break;
                t += step;
            }
            return sum;
        }

        private void Tail(double[] x, ref int n, double light, double up, double tv, double cos, double[] d)
        {
            double ts = -Math.Log(Math.Max(light, 1e-30));
            x[n++] = Math.Exp(-ts); x[n++] = Math.Exp(-0.3 * ts); x[n++] = Math.Exp(-0.1 * ts);
            x[n++] = Math.Exp(-up); x[n++] = Math.Exp(-0.3 * up); x[n++] = Math.Exp(-0.1 * up);
            n += 5;                                                                  // the five boxes toward the viewer go at 16 + b (17 .. 21)
            x[n++] = Math.Exp(-tv); x[n++] = Math.Exp(-0.3 * tv); x[n++] = Math.Exp(-0.1 * tv);
            x[n++] = cos; x[n++] = Mu0; x[n++] = d[2];
        }

        // netg's box b at the coarse scale: 40 / 120 / 200 m are the cell itself, 360 / 680 / 1320 m the boxes of 3 / 5 / 9 cells
        private double CoarseBox(int b, double cx, double cy, double cz)
        {
            double[] m = b < 3 ? C1.Mean : Box1[b - 3];
            return LightTwin.At(m, N1, N1, Nz1, cx, cy, cz);
        }

        private static bool Slab(double o, double d, double lo, double hi, ref double t0, ref double t1)
        {
            if (Math.Abs(d) < 1e-12) return o >= lo && o <= hi;
            double a = (lo - o) / d, b = (hi - o) / d;
            if (a > b) { double c = a; a = b; b = c; }
            t0 = Math.Max(t0, a); t1 = Math.Min(t1, b);
            return t0 <= t1;
        }

        internal float[] Picture(int w, int h, double[] cam, double[] fwd, double[] right, double[] up, double tanHalf)
        {
            var img = new float[w * h];
            Parallel.For(0, h, py =>
            {
                var dir = new double[3];
                for (int px = 0; px < w; px++) { UnitMarch.Ray(px, py, w, h, fwd, right, up, tanHalf, dir); img[py * w + px] = (float)Pixel(cam, dir, Frame < 0 ? 0.5 : Offset(px, py, Frame)); }
            });
            return img;
        }
    }
}
