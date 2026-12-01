using System;

namespace ReDefinition.Atmospheres
{
    // ITEM 3.1 AND 3.3 (konzepte/3.md), THE CPU TWIN: the height of a cumuliform cloud as a function of the living field's Gaussian G alone at a place, and
    // its exact inverse, the interface to item 2. Pure (no Unity type); the shader port (the I1 step with item 2) follows these lines.
    //   d = z_f - G (inside: d > 0); e(d) = sqrt(d^2 + 2 k_c d) (a rounded wall at the rim, d + k_c inside; slope >= 1);
    //   eta = c(a(f) g_C e), c(x) = x / (1 + x^4)^(1/4) (a soft cap at the type's top, never flat);
    //   z_f = Probit(min(f, 0.998)) + 4 max(fField - 0.998, 0) (the surplus deepens d);
    //   a(f) normalises per class: E[eta | inside] = m_c (a table of 32 values over f, the same integral on the CPU);
    //   z*(hv) = z_f - (sqrt(k_c^2 + x^2) - k_c), x = c^-1(hv) / (a g_C), c^-1(y) = y / (1 - y^4)^(1/4): the inside threshold at a height.
    // Units: G, z_f, d, k_c in G units (unit variance); eta and hv shares of the type's height.
    internal static class HeightLaw
    {
        internal const int TableSize = 32;
        // the classes' mean top share m_c (konzepte/3.md: first value today's mean heights; TUNING; the shader's FIELD_MEAN_TOP)
        internal const double MeanTop = 0.6;
        // the surplus's gain (konzepte/3.md: TUNING)
        internal const double SurplusGain = 4.0;

        internal static double E(double d, double kc) { return d <= 0.0 ? 0.0 : Math.Sqrt(d * d + 2.0 * kc * d); }

        internal static double Cap(double x) { return x / Math.Pow(1.0 + x * x * x * x, 0.25); }

        // the cap's inverse for y < 1 (y >= 1 is above every top)
        internal static double CapInv(double y)
        {
            if (y <= 0.0) return 0.0;
            if (y >= 1.0) return double.PositiveInfinity;
            return y / Math.Pow(1.0 - y * y * y * y, 0.25);
        }

        internal static double Zf(double f, double fField)
        {
            return CloudShapeModel.Probit(Math.Min(f, 0.998)) + SurplusGain * Math.Max(fField - 0.998, 0.0);
        }

        // The top's share eta at a place whose field reads G.
        internal static double Eta(double g, double zf, double kc, double a, double gC)
        {
            return Cap(a * gC * E(zf - g, kc));
        }

        // The inside threshold at the height share hv: a point at hv is inside iff G < z*(hv). hv >= 1: nothing (negative infinity).
        internal static double ZStar(double hv, double zf, double kc, double a, double gC)
        {
            if (hv <= 0.0) return zf;
            double ci = CapInv(hv);
            if (double.IsInfinity(ci)) return double.NegativeInfinity;
            double x = ci / (a * gC);
            return zf - (Math.Sqrt(kc * kc + x * x) - kc);
        }

        // dz*/dhv (closed form; negative): the threshold falls as the height rises.
        internal static double ZStarSlope(double hv, double kc, double a, double gC)
        {
            if (hv <= 0.0) hv = 1e-6;
            if (hv >= 1.0) return double.NegativeInfinity;
            double y4 = hv * hv * hv * hv;
            double ci = hv / Math.Pow(1.0 - y4, 0.25);
            double dci = Math.Pow(1.0 - y4, -1.25);   // d/dy [y (1 - y^4)^(-1/4)] = (1 - y^4)^(-5/4)
            double x = ci / (a * gC), dx = dci / (a * gC);
            return -x / Math.Sqrt(kc * kc + x * x) * dx;
        }

        // FieldInsideMean (3.3): the share of a footprint inside at hv, the footprint's G with mean m and residual variance w; the bulges' height spread
        // sigmaB (hv units) widens the residual by (sigmaB dz*/dhv)^2.
        internal static double InsideMean(double hv, double m, double w, double sigmaB, double zf, double kc, double a, double gC)
        {
            double z = ZStar(hv, zf, kc, a, gC);
            if (double.IsNegativeInfinity(z)) return 0.0;
            double s = sigmaB * ZStarSlope(hv, kc, a, gC);
            double var = Math.Max(w + s * s, 1e-12);
            return CloudField.Phi((z - m) / Math.Sqrt(var));
        }

        // The expected transmittance of a layer span crossed at the cosine mu (3.3, R-I1): alpha = InsideMean(0); T_b the mean of the inside columns'
        // exp(-sn H eta(G) / max(mu, muMin)); T_span = 1 - alpha (1 - T_b). sigmaN: the body's extinction (1/m); heightM: the type's height H.
        // DEVIATION FROM konzepte/3.md 3.3 (12-01, PRUEFPROTOKOLL 488): the concept takes ONE representative column, the conditional median inside,
        // G_rep = m + sqrt(w) Probit(alpha / 2); against sampled columns it errs up to 0.046 at middle optical depths (exp is not linear over the inside
        // columns' spread), over the concept's own 0.02. The mean is a one-dimensional integral over the inside share p in (0, alpha): THREE GAUSS-LEGENDRE
        // points p_i = alpha (0.1127, 0.5, 0.8873), weights 5/18, 8/18, 5/18 (two exp more in the shader).
        internal static readonly double[] GaussP = { 0.1127016653792583, 0.5, 0.8872983346207417 };
        internal static readonly double[] GaussW = { 5.0 / 18.0, 8.0 / 18.0, 5.0 / 18.0 };

        internal static double SpanTransmittance(double m, double w, double zf, double kc, double a, double gC, double sigmaN, double heightM, double mu, double muMin,
            out double alpha)
        {
            alpha = InsideMean(0.0, m, w, 0.0, zf, kc, a, gC);
            if (alpha <= 0.0) return 1.0;
            double sw = Math.Sqrt(Math.Max(w, 0.0)), tb = 0.0, inv = 1.0 / Math.Max(mu, muMin);
            for (int i = 0; i < 3; i++)
            {
                double g = m + sw * CloudShapeModel.Probit(Math.Max(alpha * GaussP[i], 1e-6));
                tb += GaussW[i] * Math.Exp(-sigmaN * heightM * Eta(g, zf, kc, a, gC) * inv);
            }
            return 1.0 - alpha * (1.0 - tb);
        }

        // ---- the class's normalisation a(f): E[eta | inside] = mC ----

        // The table's nodes: f from FMin to FMax evenly (z_f grows steeply toward 1, so the last node must stand at the probit's own end, 0.998; nodes at
        // (i + 0.5) / 32 ended at 0.984 and missed the mean top at f = 1 by 24 %). A field at the weather's own share, gC = 1; a by bisection.
        internal const double FMin = 0.002, FMax = 0.998;

        internal static double NodeShare(int i) { return FMin + (FMax - FMin) * i / (TableSize - 1); }

        internal static double[] BuildTable(double kc, double mC)
        {
            var t = new double[TableSize];
            for (int i = 0; i < TableSize; i++) t[i] = SolveA(NodeShare(i), kc, mC);
            return t;
        }

        internal static double A(double[] table, double f)
        {
            double x = (f - FMin) / (FMax - FMin) * (TableSize - 1);
            if (x <= 0.0) return table[0];
            if (x >= TableSize - 1) return table[TableSize - 1];
            int i = (int)Math.Floor(x);
            double r = x - i;
            return table[i] + (table[i + 1] - table[i]) * r;
        }

        // ---- THE SHADER'S TABLE a(f, k_c, m_c) (the I1 port, PLAN-STAND 12-01 09:2x): k_c = |grad G|_rms x aspect x H / 2 follows the TYPE's height H,
        // and a form slot serves types of several heights, so a table per slot cannot hold; one table over the three, a constant array (no sampler, I11),
        // trilinear in (f, ln k_c, m_c). Nodes: f as BuildTable's (16), k_c log-spaced 0.05 to 4 (8), m_c 0.25 to 0.75 (6).
        internal const int TF = 16, TK = 8, TM = 6;
        internal const double KcMin = 0.05, KcMax = 4.0, McMin = 0.25, McMax = 0.75;

        // the f nodes even in z_f (the probit), where the law is smooth (even in f the lookup missed the mean top by 11 % at f 0.986)
        internal static readonly double ZMin = CloudShapeModel.Probit(FMin), ZMax = CloudShapeModel.Probit(FMax);
        internal static double TableZ(int i) { return ZMin + (ZMax - ZMin) * i / (TF - 1); }
        internal static double TableF(int i) { return CloudField.Phi(TableZ(i)); }
        internal static double TableKc(int j) { return KcMin * Math.Pow(KcMax / KcMin, j / (double)(TK - 1)); }
        internal static double TableMc(int k) { return McMin + (McMax - McMin) * k / (TM - 1); }

        // flattened as index (k x TK + j) x TF + i
        internal static float[] BuildTable3()
        {
            var t = new float[TF * TK * TM];
            for (int k = 0; k < TM; k++)
                for (int j = 0; j < TK; j++)
                    for (int i = 0; i < TF; i++)
                        t[(k * TK + j) * TF + i] = (float)SolveA(TableF(i), TableKc(j), TableMc(k));
            return t;
        }

        internal static double A3(float[] t, double f, double kc, double mc)
        {
            return A3Z(t, CloudShapeModel.Probit(Math.Min(Math.Max(f, FMin), FMax)), kc, mc);
        }

        // the cap's derivative (1 + x^4)^(-5/4) (the shader's HlCapD)
        internal static double CapD(double x) { double b = 1.0 + x * x * x * x; return Math.Pow(b, -1.25); }

        // The table of the whole program, built once (the shader's _FieldHA is the same array, CloudFieldGpu).
        private static float[] shared;
        internal static float[] Shared { get { return shared ?? (shared = BuildTable3()); } }

        // the shader's lookup (HlA), line for line: by z_f (the surplus beyond the last node takes the last node's a)
        internal static double A3Z(float[] t, double zf, double kc, double mc)
        {
            double x = Clamp01((zf - ZMin) / (ZMax - ZMin)) * (TF - 1);
            double y = Clamp01(Math.Log(Math.Max(kc, KcMin) / KcMin) / Math.Log(KcMax / KcMin)) * (TK - 1);
            double z = Clamp01((mc - McMin) / (McMax - McMin)) * (TM - 1);
            int i0 = Math.Min((int)x, TF - 2), j0 = Math.Min((int)y, TK - 2), k0 = Math.Min((int)z, TM - 2);
            double fx = x - i0, fy = y - j0, fz = z - k0, r = 0.0;
            for (int dk = 0; dk < 2; dk++)
                for (int dj = 0; dj < 2; dj++)
                    for (int di = 0; di < 2; di++)
                    {
                        double wgt = (di == 0 ? 1 - fx : fx) * (dj == 0 ? 1 - fy : fy) * (dk == 0 ? 1 - fz : fz);
                        r += wgt * t[((k0 + dk) * TK + j0 + dj) * TF + i0 + di];
                    }
            return r;
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : x > 1.0 ? 1.0 : x; }

        // E[eta | G < z_f] by the trapezoid rule over G from z_f - 8 to z_f (the normal's tail beyond is negligible)
        internal static double MeanInside(double f, double kc, double a)
        {
            double zf = Zf(f, f);
            double lo = Math.Max(zf - 8.0, -8.0);
            const int n = 400;
            double h = (zf - lo) / n, num = 0.0, den = 0.0;
            for (int i = 0; i <= n; i++)
            {
                double g = lo + h * i, wgt = (i == 0 || i == n ? 0.5 : 1.0) * CloudField.Density(g);
                num += wgt * Eta(g, zf, kc, a, 1.0);
                den += wgt;
            }
            return den > 0.0 ? num / den : 0.0;
        }

        private static double SolveA(double f, double kc, double mC)
        {
            double lo = 1e-4, hi = 100.0;
            for (int it = 0; it < 80; it++)
            {
                double mid = Math.Sqrt(lo * hi);
                if (MeanInside(f, kc, mid) < mC) lo = mid; else hi = mid;
            }
            return Math.Sqrt(lo * hi);
        }
    }
}
