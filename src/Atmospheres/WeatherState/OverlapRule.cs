using System;
using ReDefinition.Atmospheres.MarchLibrary;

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
                double a = prev < 0 ? 1.0 : Math.Exp(-Math.Max(0.0, baseM[i] - topM[prev]) / Math.Max(lvM, CoverageMarch.TinyLengthM));
                double oMax = Math.Min(c, ci), oRand = c * ci;
                double o = a * oMax + (1.0 - a) * oRand;
                c = Math.Max(0.0, Math.Min(1.0, c + ci - o));
                if (a < CoverageMarch.FoldAlpha)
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
                float ci = CoverageMarch.Clamp01(amount[i]);
                float a = k == 0 ? 1f : CoverageMarch.OverlapAlpha(Math.Max(0f, baseM[i] - topM[order[k - 1]]), lvM, 0f, 1f);
                float oMax = Math.Min(c, ci), oRand = c * ci;
                float o = a * oMax + (1f - a) * oRand;
                c = CoverageMarch.Clamp01(c + ci - o);
                if (a < CoverageMarch.FoldAlpha)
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
