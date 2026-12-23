using System;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.WeatherState
{
    // THE VERTICAL COVER-OVERLAP RULE as a shared twin (P2-v4 6 I1 "total projected cover UNorm8 (shared overlap rule: exponential-random,
    // one decorrelation length L_v in reference-equivalent; F3 uses the same twin and the same L_v)"; "Shared functions (CPU and HLSL
    // twins, parity-tested): ... the overlap rule"; S0-PLAN P17). The rule is Sites.CoverUnion.ExponentialRandom's (the stub's I1 total
    // cover, the march library's O and fold): layers sorted by base, O = alpha min(C, c) + (1 - alpha) C c, alpha = exp(-gap / L_v), gap the
    // vertical distance between a layer's base and the previous layer's top (0 when they touch), fold when alpha < FoldAlpha. Engine-free.
    // HLSL twin: I1Shared.cginc I1TotalCover. The float twin orders by base through ranks (the shader's form), ties by genus index (CoverUnion sorts with
    // List.Sort, unstable for equal bases: the twin fixes that order so the CPU and the GPU agree on ties).
    internal static class OverlapRule
    {
        internal const int MaxLayers = 10;

        // The numbers and steps the rule shares with the dome field's march library (MarchLibrary.CoverageMarch reads them from here; HLSL
        // twin OverlapRule.cginc): a segment is folded when the overlap parameter falls below FoldAlpha (P3-v4 2.2), TinyLengthM is the
        // lower bound of a length used as a divisor (m).
        internal const float FoldAlpha = 0.05f, TinyLengthM = 1e-6f;

        internal static float Clamp01(float x)
        {
            return x < 0f ? 0f : (x > 1f ? 1f : x);
        }

        // Exponential-random overlap (Hogan and Illingworth 2000): alpha = exp(-dz / L_v - dx_perp / L_h(phi)) between a layer (or step) and
        // the previous one.
        internal static float OverlapAlpha(float dz, float lv, float dxPerp, float lh)
        {
            return (float)Math.Exp(-Math.Abs(dz) / Math.Max(lv, TinyLengthM) - Math.Abs(dxPerp) / Math.Max(lh, TinyLengthM));
        }

        // L_v reference-equivalent: Hogan and Illingworth 2000 (QJRMS 126, 2903), 2 km; P3-v4 2.2 marks the length "disputed 2 vs 1.6 km,
        // verify". Body metres: / s_v (heights are H-geo, D9-WP2 P-2). Sites.CoverUnion takes both from here.
        internal const double DecorrelationLengthRefM = 2000.0;

        internal static float DecorrelationLengthM(ScaleSheet sheet)
        {
            return (float)sheet.BodyHeightM(DecorrelationLengthRefM);
        }

        // ---------------------------------------------------------------- the column of the ten genera (P20a R2, P20A-CHECK D2)

        // THE TOTAL COVER OF AN I1 TEXEL from its ten genus amounts (genus order Ci Cc Cs Ac As Ns Sc St Cu Cb; I1Layout). The genus amounts
        // are NOT ten independent layers: the regime diagnosis splits each level's fraction into DISJOINT shares (low St + Sc, mid Ac + As,
        // high Ci + Cc + Cs), Ns is the part where the low and mid fractions coincide (the deep layer), and Cu / Cb come from their own
        // convective drives. Treating the shares as stacked layers maximum-overlaps them (gap <= 0) and lets Ns / Cb chain through every
        // later layer (round 1: 0.531 instead of 0.686 on the check's example texel). THE RULE [CLAUDE, one rule for the CPU, the GPU pass
        // and the field]:
        //   level layers: low = St + Sc, mid = Ac + As, high = Ci + Cc + Cs (sums of disjoint shares, at most 1), each spanning from the
        //     lowest base to the highest top of its covered shares;
        //   the stratiform column S = Ns + (1 - Ns) E(low / (1 - Ns), mid / (1 - Ns), high), E = the exponential-random rule above
        //     (TotalCover) over the three level layers: low and mid lie outside the Ns area by construction, high is independent of it;
        //   the convective drives are independent of the stratiform cloud: total = 1 - (1 - Cb)(1 - Cu)(1 - S).
        // HLSL twin: I1Shared.cginc I1ColumnCover (float, the float twin below in the shader's order).
        internal const int GCi = 0, GCc = 1, GCs = 2, GAc = 3, GAs = 4, GNs = 5, GSc = 6, GSt = 7, GCu = 8, GCb = 9;

        internal static double ColumnCoverRef(double[] amount, double[] baseM, double[] topM, double lvM)
        {
            var la = new double[3];
            var lb = new double[3];
            var lt = new double[3];
            LevelRef(amount, baseM, topM, GSt, GSc, -1, out la[0], out lb[0], out lt[0]);
            LevelRef(amount, baseM, topM, GAc, GAs, -1, out la[1], out lb[1], out lt[1]);
            LevelRef(amount, baseM, topM, GCi, GCc, GCs, out la[2], out lb[2], out lt[2]);
            double ns = Math.Max(0.0, Math.Min(1.0, amount[GNs]));
            double outside = 1.0 - ns;
            la[0] = outside > 1e-9 ? Math.Min(1.0, la[0] / outside) : 0.0;
            la[1] = outside > 1e-9 ? Math.Min(1.0, la[1] / outside) : 0.0;
            double s = ns + outside * TotalCoverRef(la, lb, lt, lvM);
            double cu = Math.Max(0.0, Math.Min(1.0, amount[GCu])), cb = Math.Max(0.0, Math.Min(1.0, amount[GCb]));
            return 1.0 - (1.0 - cb) * (1.0 - cu) * (1.0 - s);
        }

        private static void LevelRef(double[] amount, double[] baseM, double[] topM, int g0, int g1, int g2, out double a, out double b, out double t)
        {
            a = 0.0;
            b = double.MaxValue;
            t = double.MinValue;
            foreach (int g in new[] { g0, g1, g2 })
            {
                if (g < 0 || !(amount[g] > 0.0)) continue;
                a += amount[g];
                b = Math.Min(b, baseM[g]);
                t = Math.Max(t, topM[g]);
            }
            a = Math.Min(1.0, a);
            if (!(a > 0.0))
            {
                b = 0.0;
                t = 0.0;
            }
        }

        // float twin (the shader's operations and order)
        internal static float ColumnCover(float[] amount, float[] baseM, float[] topM, float lvM)
        {
            var la = new float[3];
            var lb = new float[3];
            var lt = new float[3];
            Level(amount, baseM, topM, GSt, GSc, GSc, out la[0], out lb[0], out lt[0]);
            Level(amount, baseM, topM, GAc, GAs, GAs, out la[1], out lb[1], out lt[1]);
            Level(amount, baseM, topM, GCi, GCc, GCs, out la[2], out lb[2], out lt[2]);
            float ns = Clamp01(amount[GNs]);
            float outside = 1f - ns;
            la[0] = outside > 1e-6f ? Math.Min(1f, la[0] / outside) : 0f;
            la[1] = outside > 1e-6f ? Math.Min(1f, la[1] / outside) : 0f;
            float s = ns + outside * TotalCover(la, lb, lt, lvM);
            return 1f - (1f - Clamp01(amount[GCb])) * (1f - Clamp01(amount[GCu])) * (1f - s);
        }

        // a level layer of up to three genera (g2 == g1: two genera; the shader's form)
        private static void Level(float[] amount, float[] baseM, float[] topM, int g0, int g1, int g2, out float a, out float b, out float t)
        {
            a = 0f;
            b = 3.0e38f;
            t = -3.0e38f;
            int[] g = { g0, g1, g2 };
            for (int k = 0; k < 3; k++)
            {
                if (k == 2 && g2 == g1) continue;
                int i = g[k];
                if (!(amount[i] > 0f)) continue;
                a += amount[i];
                b = Math.Min(b, baseM[i]);
                t = Math.Max(t, topM[i]);
            }
            a = Math.Min(1f, a);
            if (!(a > 0f))
            {
                b = 0f;
                t = 0f;
            }
        }

        // ---------------------------------------------------------------- double reference

        internal static double TotalCoverRef(double[] amount, double[] baseM, double[] topM, double lvM)
        {
            int n = amount.Length;
            var order = Order(n, i => baseM[i]);
            double clearFolded = 1.0, c = 0.0;
            int prev = -1;
            foreach (int i in order)
            {
                double ci = Math.Max(0.0, Math.Min(1.0, amount[i]));
                if (!(ci > 0.0)) continue;
                double a = prev < 0 ? 1.0 : Math.Exp(-Math.Max(0.0, baseM[i] - topM[prev]) / Math.Max(lvM, TinyLengthM));
                double oMax = Math.Min(c, ci), oRand = c * ci;
                double o = a * oMax + (1.0 - a) * oRand;
                c = Math.Max(0.0, Math.Min(1.0, c + ci - o));
                if (a < FoldAlpha)
                {
                    clearFolded *= 1.0 - c;
                    c = 0.0;
                }
                prev = i;
            }
            return 1.0 - clearFolded * (1.0 - c);
        }

        // ---------------------------------------------------------------- float twin (HLSL I1Shared.cginc I1TotalCover)

        internal static float TotalCover(float[] amount, float[] baseM, float[] topM, float lvM)
        {
            int n = Math.Min(amount.Length, MaxLayers);
            var order = new int[MaxLayers];
            int m = 0;
            // the order by (base, index) of the layers with cover as ranks (the shader's form: no data-dependent loop)
            for (int i = 0; i < n; i++)
            {
                if (!(amount[i] > 0f)) continue;
                int r = 0;
                for (int j = 0; j < n; j++)
                    r += amount[j] > 0f && (baseM[j] < baseM[i] || (baseM[j] == baseM[i] && j < i)) ? 1 : 0;
                order[r] = i;
                m++;
            }
            float clearFolded = 1f, c = 0f;
            for (int k = 0; k < m; k++)
            {
                int i = order[k];
                float ci = Clamp01(amount[i]);
                float a = k == 0 ? 1f : OverlapAlpha(Math.Max(0f, baseM[i] - topM[order[k - 1]]), lvM, 0f, 1f);
                float oMax = Math.Min(c, ci), oRand = c * ci;
                float o = a * oMax + (1f - a) * oRand;
                c = Clamp01(c + ci - o);
                if (a < FoldAlpha)
                {
                    clearFolded *= 1f - c;
                    c = 0f;
                }
            }
            return 1f - clearFolded * (1f - c);
        }

        private static int[] Order(int n, Func<int, double> key)
        {
            var o = new int[n];
            for (int i = 0; i < n; i++) o[i] = i;
            // stable: ties keep the genus order
            for (int i = 1; i < n; i++)
            {
                int v = o[i], j = i;
                while (j > 0 && key(o[j - 1]) > key(v))
                {
                    o[j] = o[j - 1];
                    j--;
                }
                o[j] = v;
            }
            return o;
        }
    }
}
