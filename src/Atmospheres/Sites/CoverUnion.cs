using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.Sites
{
    // A cloud layer for the projected-cover union: cover and vertical extent (body metres).
    internal struct CoverLayer
    {
        internal float Cover, BaseM, TopM;

        internal CoverLayer(float cover, float baseM, float topM)
        {
            Cover = cover;
            BaseM = baseM;
            TopM = topM;
        }
    }

    // The union rules (P3-v4 2.3 and 2.4):
    // - sites inside one footprint: random-overlap union c = 1 - prod(1 - c_s) (enumeration; "exact" only for non-overlapping sites);
    // - genera at different heights: exponential-random union with the decorrelation length L_v (P2-v4 6 I1 "total projected cover
    //   (shared overlap rule: exponential-random, one decorrelation length L_v in reference-equivalent; F3 uses the same twin and the same
    //   L_v)"), written with the same overlap O and fold rule as the march library's Step() (CoverageMarch), so the I1 total cover and a
    //   vertical march through opaque layers agree.
    internal static class CoverUnion
    {
        // L_v reference-equivalent: Hogan and Illingworth 2000 (QJRMS 126, 2903), 2 km; P3-v4 2.2 marks the length "disputed 2 vs 1.6 km,
        // verify". Body metres: / s_v (heights are H-geo, D9-WP2 P-2).
        internal const double DecorrelationLengthRefM = 2000.0;

        internal static float DecorrelationLengthM(ScaleSheet sheet)
        {
            return (float)sheet.BodyHeightM(DecorrelationLengthRefM);
        }

        internal static float RandomOverlap(float cA, float cB)
        {
            return 1f - (1f - cA) * (1f - cB);
        }

        // Overlap parameter between two layers: alpha = exp(-gap / L_v), gap = vertical distance between them (0 when they touch or
        // intersect: contiguous cloud is maximally overlapped). The distance measure is Claude's reading: neither P3-v4 nor P2-v4 states
        // whether alpha uses the gap between the layers or the separation of their centres.
        internal static float Alpha(CoverLayer lower, CoverLayer upper, float lvM)
        {
            float gap = Math.Max(0f, upper.BaseM - lower.TopM);
            return CoverageMarch.OverlapAlpha(gap, lvM, 0f, 1f);
        }

        // Exponential-random union of layers (any order; sorted by base inside). Running cover C of the current correlated segment:
        // O = alpha min(C, c) + (1 - alpha) C c, C' = C + c - O; fold (clear fraction kept, C = 0) when alpha < CoverageMarch.FoldAlpha.
        internal static float ExponentialRandom(IList<CoverLayer> layers, float lvM)
        {
            var sorted = new List<CoverLayer>();
            foreach (CoverLayer l in layers)
            {
                if (l.Cover > 0f)
                    sorted.Add(l);
            }
            sorted.Sort((p, q) => p.BaseM.CompareTo(q.BaseM));
            float clearFolded = 1f, c = 0f;
            for (int i = 0; i < sorted.Count; i++)
            {
                float ci = CoverageMarch.Clamp01(sorted[i].Cover);
                float a = i == 0 ? 1f : Alpha(sorted[i - 1], sorted[i], lvM);
                float oMax = Math.Min(c, ci), oRand = c * ci;
                float o = oMax == oRand ? oMax : a * oMax + (1f - a) * oRand;
                c = CoverageMarch.Clamp01(c + ci - o);
                if (a < CoverageMarch.FoldAlpha)
                {
                    clearFolded *= 1f - c;
                    c = 0f;
                }
            }
            return 1f - clearFolded * (1f - c);
        }
    }
}
