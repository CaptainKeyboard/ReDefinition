using System;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // The knee table of L-a (P3-v4 2.1 Prop A3/A4): where a footprint straddles the knee of the remap R, the box filter of R(N) is not R of
    // the box filter. With N = N_box + U (N_box the realised mip value, U the unresolved residual of spread sigma), the table gives over U's
    // distribution, in knee units (mu = (N_box - t) / w_e, s = sigma / w_e, R(y) = saturate(y)):
    //   c   = P(mu + s Z > 0)              realised cover of the texture's excursion set inside the footprint,
    //   ER  = E[saturate(mu + s Z)]       mean remapped density (fraction of kappa),
    //   ER2 = E[saturate(mu + s Z)^2]     its second moment (gives r, the relative variance Step() reads),
    // Z the residual normalised to unit variance. "Tables are fitted on the production generator, and their error is measured" (A3): Z is
    // taken from the tile's own residuals (ResidualSamples), not assumed Gaussian; a Gaussian table exists for the tests.
    //
    // Layout (RGBAHalf 2D, bilinear, clamp; one fetch): column i <-> x = mu / (1 + s) in [-XRange, XRange], row j <-> u = s / (1 + s) in
    // [0, UMax]. The coordinates keep both the sharp-knee rows (s -> 0) and the expectation rows (s >> 1, where mu scales with s) inside the
    // table. Outside the range the clamp holds the edge values (x beyond +-4 is c = 0 or 1 to the table's precision; u beyond UMax is s > 32,
    // the expectation band).
    internal sealed class KneeTable
    {
        internal const int Columns = 64;
        internal const int Rows = 32;
        internal const float XRange = 4f;
        internal const float UMax = 0.97f;

        // RGBA per node, row-major (row = u), half-rounded as uploaded.
        internal readonly float[] Rgba;

        private KneeTable(float[] rgba)
        {
            Rgba = rgba;
        }

        internal static float NodeX(int i)
        {
            return -XRange + 2f * XRange * i / (Columns - 1);
        }

        internal static float NodeU(int j)
        {
            return UMax * j / (Rows - 1);
        }

        // Texture coordinates of (mu, s) (texel centres at (i + 1/2) / n).
        internal static void Coordinates(float mu, float s, out float tu, out float tv)
        {
            float sp = Math.Max(s, 0f);
            float x = mu / (1f + sp);
            float u = sp / (1f + sp);
            tu = ((x + XRange) / (2f * XRange) * (Columns - 1) + 0.5f) / Columns;
            tv = (u / UMax * (Rows - 1) + 0.5f) / Rows;
        }

        // Builds the table over the given unit-variance residual samples.
        internal static KneeTable Build(float[] z)
        {
            var rgba = new float[Columns * Rows * 4];
            for (int j = 0; j < Rows; j++)
            {
                float u = NodeU(j);
                float s = u / (1f - u);
                for (int i = 0; i < Columns; i++)
                {
                    float mu = NodeX(i) * (1f + s);
                    double c, er, er2;
                    Moments(z, mu, s, out c, out er, out er2);
                    int k = (j * Columns + i) * 4;
                    rgba[k] = HalfPrecision.Round((float)c);
                    rgba[k + 1] = HalfPrecision.Round((float)er);
                    rgba[k + 2] = HalfPrecision.Round((float)er2);
                    rgba[k + 3] = 0f;
                }
            }
            return new KneeTable(rgba);
        }

        // Exact moments over the sample set (the reference the table is checked against).
        internal static void Moments(float[] z, float mu, float s, out double c, out double er, out double er2)
        {
            double sc = 0.0, se = 0.0, se2 = 0.0;
            for (int n = 0; n < z.Length; n++)
            {
                double y = mu + s * z[n];
                if (y > 0.0)
                {
                    sc += 1.0;
                    double r = y < 1.0 ? y : 1.0;
                    se += r;
                    se2 += r * r;
                }
            }
            c = sc / z.Length;
            er = se / z.Length;
            er2 = se2 / z.Length;
        }

        // Stratified standard-normal samples (inverse CDF at (n + 1/2) / count): the Gaussian reference table of the tests.
        internal static float[] GaussianSamples(int count)
        {
            var z = new float[count];
            for (int n = 0; n < count; n++)
                z[n] = (float)InverseNormal((n + 0.5) / count);
            return z;
        }

        // Residual samples of a texture: z = (N_full - N_box(lod)) at hashed points in the tile, normalised to unit variance, with the
        // texture's own octave weights (the production field's residual distribution, A3).
        internal static float[] ResidualSamples(TextureOctaves octaves, float lodCoarse, float lodFine, int count, uint seed)
        {
            var z = new double[count];
            double sum = 0.0, sum2 = 0.0;
            for (int n = 0; n < count; n++)
            {
                float u = Uniform(seed, (uint)(3 * n)), v = Uniform(seed, (uint)(3 * n + 1)), w = Uniform(seed, (uint)(3 * n + 2));
                double full = octaves.Value(u, v, w, 0f, 0f);
                double box = octaves.Value(u, v, w, lodCoarse, lodFine);
                z[n] = full - box;
                sum += z[n];
                sum2 += z[n] * z[n];
            }
            double mean = sum / count;
            double sd = Math.Sqrt(Math.Max(sum2 / count - mean * mean, 1e-20));
            var r = new float[count];
            for (int n = 0; n < count; n++)
                r[n] = (float)((z[n] - mean) / sd);
            return r;
        }

        private static float Uniform(uint seed, uint i)
        {
            uint x = seed * 0x9e3779b9u ^ (i * 0x85ebca6bu + 0x27d4eb2fu);
            x ^= x >> 16;
            x *= 0x7feb352du;
            x ^= x >> 15;
            x *= 0x846ca68bu;
            x ^= x >> 16;
            return (x >> 8) / 16777216f;
        }

        // Acklam's rational approximation of the standard normal quantile (P. J. Acklam, "An algorithm for computing the inverse normal
        // cumulative distribution function"; stated relative error < 1.15e-9). Acklam's page is offline; all 21 coefficients and the
        // 0.02425 breakpoint were checked against two independent listings (stackedboxes.org 2017; Debian imms ltqnorm.h, author line
        // P. J. Acklam) and numerically against scipy norm.ppf over [1e-9, 1 - 1e-9]: max relative error 1.13e-9 (P04-CHECK fix round 2).
        // TheGaussianKneeTableMatchesTheClosedForm compares the table built from them with the closed form.
        // LOAD PATH (k20l 222945: the field build allocated ~3.7 GB, the KSC's collections): the coefficients once, not four arrays per call
        // (FootprintField.NormalScores calls this 4.2 M times per channel: 1.14 GB each); the same constants in the same order, the same bits
        private static readonly double[] InvA = { -3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00 };
        private static readonly double[] InvB = { -5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01 };
        private static readonly double[] InvC = { -7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00 };
        private static readonly double[] InvD = { 7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00 };

        internal static double InverseNormal(double p)
        {
            double[] a = InvA, b = InvB, c = InvC, d = InvD;
            const double pl = 0.02425;
            double q, r;
            if (p < pl)
            {
                q = Math.Sqrt(-2.0 * Math.Log(p));
                return (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1.0);
            }
            if (p > 1.0 - pl)
            {
                q = Math.Sqrt(-2.0 * Math.Log(1.0 - p));
                return -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1.0);
            }
            q = p - 0.5;
            r = q * q;
            return (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * q /
                   (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1.0);
        }

        // Bilinear clamp lookup of the table (the twin of the GPU's one fetch): out c, ER, ER2.
        internal void Lookup(float mu, float s, out float c, out float er, out float er2)
        {
            float tu, tv;
            Coordinates(mu, s, out tu, out tv);
            float gx = tu * Columns - 0.5f, gy = tv * Rows - 0.5f;
            int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
            float fx = gx - x0, fy = gy - y0;
            c = er = er2 = 0f;
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
            {
                int x = Clamp(x0 + dx, Columns - 1), y = Clamp(y0 + dy, Rows - 1);
                float w = (dx == 0 ? 1f - fx : fx) * (dy == 0 ? 1f - fy : fy);
                int k = (y * Columns + x) * 4;
                c += w * Rgba[k];
                er += w * Rgba[k + 1];
                er2 += w * Rgba[k + 2];
            }
        }

        private static int Clamp(int i, int hi)
        {
            return i < 0 ? 0 : (i > hi ? hi : i);
        }
    }
}
