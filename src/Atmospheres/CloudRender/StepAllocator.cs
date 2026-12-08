using System;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.CloudRender
{
    // CPU twin of CloudMarch.cginc's step rule (S0 P05; P4-v4 "Step allocator and the entry regime"): Delta = min of (a) the opacity bound
    // (expected relative opacity of the step <= alpha_max, predicted with Step()'s own forms c_i and g_d), (b) c_step w(t), (c) h_cell /
    // |cos zenith|; floor max(0.25 m, w / 4) except while m < 1 (entry regime: the floor yields to (a) down to 0.25 m). Same operations in
    // the same order as the shader, in float.
    internal static class StepAllocator
    {
        internal const int Halvings = 6;

        // MarchStepOpacity: c_i (1 - g_d) (media none in S0).
        internal static float Opacity(CoverageSample x, float delta)
        {
            float ci = CoverageMarch.ProjectedCover(x.CVol, delta, x.LPar);
            float d = CoverageMarch.StepDepth(x.CVol, ci, x.K, delta, x.LPar);
            return ci * (1f - CoverageMarch.StepFactor(d, x.R));
        }

        // MarchOpacityBound: the largest delta in [lo, hi] with opacity <= alphaMax, by Halvings bisections in log delta keeping the lower
        // end; hi when hi satisfies it.
        internal static float OpacityBound(CoverageSample x, float lo, float hi, float alphaMax)
        {
            float r = hi;
            if (Opacity(x, hi) > alphaMax)
            {
                float a = (float)Math.Log(Math.Max(lo, 1e-6f));
                float b = (float)Math.Log(Math.Max(hi, 1e-6f));
                for (int i = 0; i < Halvings; i++)
                {
                    float mid = 0.5f * (a + b);
                    if (Opacity(x, (float)Math.Exp(mid)) > alphaMax) b = mid;
                    else a = mid;
                }
                r = (float)Math.Exp(a);
            }
            return r;
        }

        // FS5 (6) MarchOpacityBound under _MarchRequery.x = 1 (or the FS2 _MarchMeasure.z cell): the closed form with c_i held at c_vol and
        // d = k delta, c (1 - g_d) = alphaMax solved for delta, clamped to [lo, hi]; hi where c <= alphaMax or k <= 0. It is >= the exact
        // bound (the true opacity is >= the closed form's: c_i >= c and 1 - g is concave), so a step at it may overshoot alphaMax.
        internal static float OpacityBoundClosed(CoverageSample x, float lo, float hi, float alphaMax)
        {
            float c = Math.Max(0f, Math.Min(1f, x.CVol));
            if (c <= alphaMax || x.K <= 0f) return hi;
            float e = 1f - alphaMax / c;
            float d = x.R > 1e-4f ? ((float)Math.Pow(e, -x.R) - 1f) / x.R : -(float)Math.Log(e);
            return Math.Max(lo, Math.Min(hi, d / x.K));
        }

        // FS5 (6): the closed-form rule keeps a step of length delta (no re-query) unless its own opacity exceeds kappa alphaMax.
        internal static bool KeepStep(CoverageSample x, float delta, float alphaMax, float kappa)
        {
            return Opacity(x, delta) <= kappa * alphaMax;
        }

        // MarchGeometricBound: min(c_step w, h_cell / |cos zenith|), h_cell = the shell's vertical cell (shell / 4), never grown with w
        // (DECISIONS D3-P05).
        internal static float GeometricBound(float w, float cosZenith, float cStep, float hCell)
        {
            return Math.Min(cStep * w, hCell / Math.Max(Math.Abs(cosZenith), 1e-3f));
        }

        // The floor before DECISIONS D3-P05's cap (P05 as committed; kept for the P05 explore emulations).
        internal static float Floor(float w, float m, float minStep)
        {
            return m < 1f ? minStep : Math.Max(minStep, 0.25f * w);
        }

        // MarchFloor (CloudMarchCore.cginc) with D3-P05's cap: the floor never exceeds max(h_cell / |cos zenith|, minStep).
        internal static float Floor(float w, float m, float minStep, float hCell, float cosZenith)
        {
            float cap = Math.Max(hCell / Math.Max(Math.Abs(cosZenith), 1e-3f), minStep);
            return m < 1f ? minStep : Math.Min(Math.Max(minStep, 0.25f * w), cap);
        }
    }

    // CPU twin of the composite shader's pass 3 (D12; P4-v4 R28 "MV by contribution"): the per-pixel choice between the cloud's and the
    // background's motion vector, and the mask term (iii). Never a blend of vectors.
    internal static class MotionVectorRule
    {
        internal const float AMin = 0.05f;
        internal const float DifferPx = 0.5f;
        // (own value) "background luminance gradient below a threshold": 0.01 of display luminance per internal pixel.
        internal const float FeaturelessGradient = 0.01f;

        internal static bool UseCloud(float a, float sc, bool noGeometry, float backgroundGradient)
        {
            bool featureless = noGeometry || backgroundGradient < FeaturelessGradient;
            return featureless ? a >= AMin : sc >= 0.5f;
        }

        internal static float Mask(float sc, float differPx)
        {
            return differPx > DifferPx && sc >= 0.05f && sc <= 0.95f ? 2f * Math.Min(sc, 1f - sc) : 0f;
        }

        // The shader's Motion() in float: uv now - uv before of the camera-relative point x (moved back by v dt), with the previous camera's
        // axes and o - o_prev; uv in [0, 1] of the internal image.
        internal static void Motion(MarchConstants now, float[] prevFwd, float[] prevRight, float[] prevUp, float[] prevDelta, float x, float y,
            float z, out float mu, out float mv)
        {
            float un, vn, up, vp;
            Project(x, y, z, now.CamFwd, now.CamRight, now.CamUp, out un, out vn);
            Project(x + prevDelta[0], y + prevDelta[1], z + prevDelta[2], prevFwd, prevRight, prevUp, out up, out vp);
            mu = un - up;
            mv = vn - vp;
        }

        internal static void Project(float x, float y, float z, float[] fwd, float[] right, float[] up, out float u, out float v)
        {
            float d = x * fwd[0] + y * fwd[1] + z * fwd[2];
            u = (x * right[0] + y * right[1] + z * right[2]) / (d * right[3]) * 0.5f + 0.5f;
            v = (x * up[0] + y * up[1] + z * up[2]) / (d * up[3]) * 0.5f + 0.5f;
        }
    }
}
