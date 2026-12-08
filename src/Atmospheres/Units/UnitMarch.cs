using System;
using System.Threading.Tasks;

namespace ReDefinition.Atmospheres
{
    // THE MARCH THROUGH A BLOCK, ON THE CPU (AKTUELLER-PLAN B4.2c): the twin the GPU's march is checked against. A camera at Cam (metres, the
    // block from 0 to N x D sideways and up), a ray per pixel; the block is entered and left at its faces and walked in steps of one cell
    // from the entry, at most MaxSteps; every value read linearly between the eight cells round the sample (positions clamped to the block).
    // Per sample: the first scattering K x extinction x phase / mu0 x the sun's light; the later scatterings by the network (its inputs as
    // LightTwin's, with the optical depth from the sample to the camera accumulated along the ray, the boxes moved toward the camera along
    // the ray's reverse); accumulated as source x (1 - exp(-extinction x step)) / (extinction x step) x the transmittance before the step
    // (the existing loop's step form, B1). The picture is in the trace's units divided by K (so the first scattering's part is an
    // optical-depth-weighted phase x light).
    internal sealed class UnitMarch
    {
        internal int Nx, Ny, Nz, MaxSteps = 128;
        internal double D, Mu0;
        internal double[] Beta, Light, Up;
        internal double[][] Means;

        internal UnitMarch(double[] beta, int nx, int ny, int nz, double d, double mu0, double[] light, double[][] means)
        {
            Beta = beta; Nx = nx; Ny = ny; Nz = nz; D = d; Mu0 = mu0; Light = light; Means = means;
            Up = LightTwin.ToViewer(beta, nx, ny, nz, d, 0);
        }

        // The ray of pixel (px, py) of a w x h picture: the camera at cam looking along fwd, right and up its sides, tanHalf the half
        // height's tangent (the same arithmetic as the shader's).
        internal static void Ray(int px, int py, int w, int h, double[] fwd, double[] right, double[] up, double tanHalf, double[] dir)
        {
            double sx = ((px + 0.5) / w * 2 - 1) * tanHalf * w / h, sy = (1 - (py + 0.5) / h * 2) * tanHalf;
            double x = fwd[0] + sx * right[0] + sy * up[0], y = fwd[1] + sx * right[1] + sy * up[1], z = fwd[2] + sx * right[2] + sy * up[2];
            double l = Math.Sqrt(x * x + y * y + z * z); dir[0] = x / l; dir[1] = y / l; dir[2] = z / l;
        }

        internal double Pixel(double[] cam, double[] dir)
        {
            double lx = Nx * D, ly = Ny * D, lz = Nz * D, t0 = 0, t1 = double.MaxValue;
            if (!Slab(cam[0], dir[0], 0, lx, ref t0, ref t1) || !Slab(cam[1], dir[1], 0, ly, ref t0, ref t1) || !Slab(cam[2], dir[2], 0, lz, ref t0, ref t1)) return 0.0;
            double[] sun = { Math.Sqrt(1 - Mu0 * Mu0), 0.0, -Mu0 }, d = { -dir[0], -dir[1], -dir[2] };
            double cosSv = sun[0] * d[0] + sun[1] * d[1] + sun[2] * d[2], phase = LightTwin.Hg(cosSv);
            var x = new double[LightNetWeights.Inputs]; var h1 = new double[LightNetWeights.Hidden]; var h2 = new double[LightNetWeights.Hidden];
            double trans = 1.0, tau = 0.0, sum = 0.0;
            for (int s = 0; s < MaxSteps; s++)
            {
                double t = t0 + (s + 0.5) * D;
                if (t > t1) break;
                double cx = (cam[0] + t * dir[0]) / D - 0.5, cy = (cam[1] + t * dir[1]) / D - 0.5, cz = (cam[2] + t * dir[2]) / D - 0.5;
                double beta = LightTwin.At(Beta, Nx, Ny, Nz, cx, cy, cz);
                double bd = beta * D;
                if (beta > 1e-4)
                {
                    double light = LightTwin.At(Light, Nx, Ny, Nz, cx, cy, cz);
                    double tv = tau + 0.5 * bd;
                    int n = 0;
                    for (int b = 0; b < 6; b++) x[n++] = Lg(LightTwin.At(Means[b], Nx, Ny, Nz, cx, cy, cz));
                    for (int b = 1; b < 6; b++) { double k = LightTwin.Box[b] / D; x[n++] = Lg(LightTwin.At(Means[b], Nx, Ny, Nz, cx - k * sun[0], cy - k * sun[1], cz - k * sun[2])); }
                    double ts = -Math.Log(Math.Max(light, 1e-30)), tu = LightTwin.At(Up, Nx, Ny, Nz, cx, cy, cz);
                    x[n++] = Math.Exp(-ts); x[n++] = Math.Exp(-0.3 * ts); x[n++] = Math.Exp(-0.1 * ts);
                    x[n++] = Math.Exp(-tu); x[n++] = Math.Exp(-0.3 * tu); x[n++] = Math.Exp(-0.1 * tu);
                    for (int b = 1; b < 6; b++) { double k = LightTwin.Box[b] / D; x[n++] = Lg(LightTwin.At(Means[b], Nx, Ny, Nz, cx + k * d[0], cy + k * d[1], cz + k * d[2])); }
                    x[n++] = Math.Exp(-tv); x[n++] = Math.Exp(-0.3 * tv); x[n++] = Math.Exp(-0.1 * tv);
                    x[n++] = cosSv; x[n++] = Mu0; x[n++] = d[2];
                    double later = Math.Max(LightTwin.Net(x, h1, h2), 0.0) * LightNetWeights.Ys * beta / Mu0;
                    double K = Kfactor();
                    double source = beta * phase / Mu0 * light + later / K;
                    sum += source * trans * (1 - Math.Exp(-bd)) / bd;
                }
                trans *= Math.Exp(-bd); tau += bd;
                if (trans < 1e-4) break;
            }
            return sum;
        }

        // the trace's photons per horizontal area x a cell's volume for this block (light_first_exact.py's K)
        internal double Kfactor() => 6e6 / Math.Pow(Nx * D, 2) * D * D * D;

        private static double Lg(double a) => Math.Log10(a + 1e-5) + 5.0;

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
                for (int px = 0; px < w; px++) { Ray(px, py, w, h, fwd, right, up, tanHalf, dir); img[py * w + px] = (float)Pixel(cam, dir); }
            });
            return img;
        }
    }
}
