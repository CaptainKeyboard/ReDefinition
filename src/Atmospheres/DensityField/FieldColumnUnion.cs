using System;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.DensityField
{
    // FS4 (2) THE MARCH'S VERTICAL UNION AGAINST THE GEOMETRIC COVER (FS3-CHECK 3; S0-PLAN FS4 (2)).
    // A CPU twin of one vertical (nadir) column of CloudMarchLoop.cginc: the step allocator (opacity bound (a), c_step w (b), h_cell (c),
    // the floor with D3-P05's cap and the FS2 clear-air floor), the capped re-queries, the clear-distance skip, CoverageMarch.Step with the
    // exponential-random overlap alpha = exp(-dz / L_v) and the quiet reset of m; the sample sits at the step's middle (xi = 0.5).
    // MarchAlpha is also the estimator of the dome N's far threshold calibration (DensityFieldSlice.CalibrateThreshold, FS8 (3)) and the
    // field scene's far twin in its cover cell.
    // The geometric REFERENCE (SubColumnCover) is the union of the pixel: 4 x 4 sub-columns over the footprint square, a sub-column covered
    // when c > 0.5 at any of 24 heights of a type's layer at the fine footprint (FieldType.CoverMap; FS3 cover cell).
    // Calibrate fits, per type, map cover level and footprint slice (FS5 (7)), the overlap length UnionLvM[c][k] so that the mean column
    // alpha equals the mean reference.
    internal static class FieldColumnUnion
    {
        // The march settings of the twin (the FS3 scene's: alpha_max 0.25, c_step 4, min step 1.5 m, clear floor 6 m, N_max 256, 1
        // re-query, T_min 0.003).
        internal sealed class Rule
        {
            internal float AlphaMax = 0.25f, CStep = 4f, MinStepM = 1.5f, ClearFloorM = 6f, NMax = 256f, TMin = 0.003f;
            internal int Requeries = 1;
            internal float GlobalLvM = 667f;
            internal float HCellM = 250f;
            // the march's re-query rule (_MarchRequery = (1, OvershootKappa)): the closed-form opacity bound and a re-query only when the
            // step's opacity exceeds OvershootKappa x alpha_max; false = the bisection rule (re-query on any overshoot).
            internal bool ClosedFormRequery = true;
            internal float OvershootKappa = RequeryOvershootKappa;
        }

        // Own value: re-query only when a step would take more than 2 alpha_max = 0.5 of the remaining light in one sample. Up to there the
        // step's error is the sample position inside one step of at most twice the designed opacity (the edge stays within two steps of its
        // place); beyond it one sample stands for most of the transmittance drop and whole thin elements can be skipped or smeared (no
        // re-query at all at flight_3km: max |d alpha| 0.999, 5.1 % of pixels > 0.01).
        internal const float RequeryOvershootKappa = 2f;

        private static float Bound(CoverageSample cs, float lo, float hi, Rule rule)
        {
            return rule.ClosedFormRequery
                ? StepAllocator.OpacityBoundClosed(cs, lo, hi, rule.AlphaMax)
                : StepAllocator.OpacityBound(cs, lo, hi, rule.AlphaMax);
        }

        // 1 - T of the vertical column through all layers at (x, y), footprint w. samples: the field queries used. trace (diagnosis): one
        // line per field query. xi (GF-PKG-3 item 1): the sample's place in its step, the GPU's per-pixel STBN offset (0.5: the step's
        // middle, every caller before)
        internal static float MarchAlpha(DensityFieldSlice f, float x, float y, float w, Rule rule, out int samples, Action<string> trace = null, float xi = 0.5f)
        {
            float top = float.MinValue, bottom = float.MaxValue;
            foreach (FieldType ty in f.Types)
            {
                top = Math.Max(top, ty.TopM);
                bottom = Math.Min(bottom, ty.BaseM);
            }
            float halfW = 0.5f * Math.Min(w, rule.HCellM);
            float zTop = top + halfW, zBot = Math.Max(bottom - halfW, f.GroundM);
            float tEnd = zTop - zBot;
            CoverageMarchState s = CoverageMarchState.Start();
            float m = 0f, quiet = 0f, lStar = float.MaxValue, tLast = 0f, hLast = 0f;
            bool cloudBefore = false;
            float t = 0f, pred = float.MaxValue;
            samples = 0;
            float clear;
            float geo = StepAllocator.GeometricBound(w, 1f, rule.CStep, rule.HCellM);
            while (t < tEnd && samples < rule.NMax)
            {
                float dl0 = Math.Min(Math.Min(geo, pred), tEnd - t);
                float fl = Math.Min(StepAllocator.Floor(w, m, rule.MinStepM, rule.HCellM, 1f), tEnd - t);
                if (pred >= 0.5f * float.MaxValue) fl = Math.Min(Math.Max(fl, rule.ClearFloorM), tEnd - t);
                float dl = Math.Max(dl0, fl);
                float ts = t + xi * dl;
                CoverageSample cs = f.Sample(x, y, zTop - ts, w, dl, 0f, 0f, -1f, 0f, out clear);
                samples++;
                trace?.Invoke("z " + (zTop - ts) + " dl " + dl + " (geo " + geo + ", pred " + pred + ", floor " + fl + ") c " + cs.CVol + " k " + cs.K + " clear " + clear);
                bool any = cs.CVol > 0f;
                float clearHere = any ? 0f : clear;
                float lv = f.LastUnionLvM;
                if (any)
                {
                    for (int k = 0; k < rule.Requeries; k++)
                    {
                        float lo = Math.Min(StepAllocator.Floor(w, m, rule.MinStepM, rule.HCellM, 1f), dl);
                        float bound = Math.Max(Bound(cs, lo, dl, rule), lo);
                        if (bound >= 0.999f * dl || samples >= rule.NMax) break;
                        if (rule.ClosedFormRequery && StepAllocator.KeepStep(cs, dl, rule.AlphaMax, rule.OvershootKappa)) break;
                        dl = bound;
                        ts = t + xi * dl;
                        cs = f.Sample(x, y, zTop - ts, w, dl, 0f, 0f, -1f, 0f, out clear);
                        samples++;
                        trace?.Invoke("  re-query z " + (zTop - ts) + " dl " + dl + " c " + cs.CVol + " k " + cs.K + " clear " + clear);
                        lv = f.LastUnionLvM;
                        any = cs.CVol > 0f;
                        if (!any) break;
                    }
                }
                float h = zTop - ts;
                float mBefore = m;
                if (any)
                {
                    cs.Omega0 = 1f;
                    float alpha = 1f;
                    if (cloudBefore)
                        alpha = CoverageMarch.OverlapAlpha(h - hLast, lv > 0f ? lv : rule.GlobalLvM, 0f, cs.LPar);
                    CoverageStepResult r = CoverageMarch.Step(ref s, cs, dl, alpha, default(MarchRgb), ContinuousMedia.None);
                    m += r.Ci * r.D;
                    if (cs.K > 0f) lStar = 1f / ((1f - 0.85f) * cs.K);   // MARCH_G 0.85
                    tLast = ts;
                    hLast = h;
                    cloudBefore = true;
                }
                float md = m - mBefore;
                if (md < 0.01f)   // MARCH_EXIT_MD
                {
                    quiet += dl;
                    if (quiet >= 0.5f * lStar)
                    {
                        m = 0f;
                        quiet = 0f;
                    }
                }
                else quiet = 0f;
                t = Math.Max(t + dl, ts + clearHere);
                float flNext = StepAllocator.Floor(w, m, rule.MinStepM, rule.HCellM, 1f);
                pred = any ? Math.Max(Bound(cs, Math.Min(flNext, geo), geo, rule), flNext) : float.MaxValue;
                if (CoverageMarch.ExpectedTransmittance(s) < rule.TMin) break;
            }
            return 1f - CoverageMarch.ExpectedTransmittance(s);
        }

        // The geometric union of the pixel square (side w) centred at (x, y): the share of 4 x 4 sub-columns covered at the fine footprint.
        internal static float SubColumnCover(DensityFieldSlice f, float x, float y, float w)
        {
            int hit = 0;
            float clear;
            for (int sj = 0; sj < 4; sj++)
                for (int si = 0; si < 4; si++)
                {
                    float sx = x + ((si + 0.5f) / 4f - 0.5f) * w, sy = y + ((sj + 0.5f) / 4f - 0.5f) * w;
                    bool covered = false;
                    foreach (FieldType ty in f.Types)
                        for (int k = 0; k < DensityFieldSlice.CoverHeights && !covered; k++)
                        {
                            float z = ty.BaseM + (k + 0.5f) / DensityFieldSlice.CoverHeights * (ty.TopM - ty.BaseM);
                            if (f.Sample(sx, sy, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f) covered = true;
                        }
                    if (covered) hit++;
                }
            return hit / 16f;
        }

        // The calibration's columns: hashed points over the heap texture's sample domain.
        private static void Point(DensityFieldSlice f, uint seed, int i, out float x, out float y)
        {
            x = CellularNoise.Hash(seed, i, 0, 0, 1u) * f.SampleDomainM;
            y = CellularNoise.Hash(seed, i, 0, 0, 2u) * f.SampleDomainM;
        }

        // Smallest slice calibrated (w = texel_B 2^7 = 96 m): at 24-48 m the march stays below the reference even at L_v 2 m (the deficit
        // there is not the union; FS4 phase 1 CPU run), so finer slices keep the global L_v.
        internal const int FirstSlice = 14;   // half-octave slices since FS4 phase 1c: slice 14 = 96 m
        internal const float LvMinM = 2f, LvMaxM = 20000f;

        // THE FS5 N's UNION PER SLICE AND PER COVER (one cover per type left cu_high at 0.70 off its sub-ray reference by -0.061). The map
        // cover levels of the fit (own values): 0.15 (the mesoscale-thinned Cu background, 0.30 x
        // M with M down to 0.15), 0.30 (the Cu field), 0.50, 0.70 (the high-cover region), 0.95 (the closed deck); one list for every type
        // (parameters, the same code). FieldType.UnionLvAt interpolates linearly in cover (log L_v) between them and holds the end values
        // outside. GPU twin: _FsUnionLv / _FsUnionCover, FieldUnionLv.
        // FS5 1c: 8 levels (0.40, 0.60, 0.85 added): with 5 the march at Cu 0.60 (interpolated between 0.50 and 0.70) missed the reference by
        // +0.023 at slice 14 (TheMarchUnionMeetsTheGeometricCoverAtFarFootprints). CoverLevels is the GPU's FS_UNION_LEVELS (a multiple of 4).
        internal const int CoverLevels = 8;
        internal static readonly float[] Covers = { 0.15f, 0.30f, 0.40f, 0.50f, 0.60f, 0.70f, 0.85f, 0.95f };
        // Calibrated slices: FirstSlice, FirstSlice + 2, ... and the last one (whole octaves from 96 m, plus 2.2 km); the half-octave slices
        // between take the log-linear mean of their neighbours (the reader interpolates log-linearly in slice anyway). Build-time choice:
        // the FS4 fit of every half-octave slice (Cu 141-144 m from 384 m to 1.5 km, FS4-REPORT 3) shows no structure between octaves.
        // FS5 1c: every half-octave slice (1). With the keyed cover table the march at slice 15 (136 m, the log-linear mean of 14 and 16)
        // came out 0.02-0.05 over the reference at Cu 0.30 / 0.60 / 0.70 while slices 14 and 18 met it
        // (TheMarchUnionMeetsTheGeometricCoverAtFarFootprints), so the octave interpolation no longer holds.
        internal const int SliceStep = 1;
        // Bisection in log L_v over [LvMinM, LvMaxM] (ln 10^4 = 9.2): 9 halvings leave the fit within 1.8 % of L_v.
        internal const int Halvings = 9;

        // Per cover level C of Covers (type t forced to the map cover C, the other types empty): the REFERENCE once per cover, the share of
        // covered sub-columns of the columns at the widest calibrated footprint (16 sub-columns over 2.2 km: nearly independent; its
        // expectation is the projected cover and does not depend on w, the field being stationary over the sample domain), then per
        // calibrated slice k the overlap length whose mean column alpha (the march twin, the same columns) equals it, by bisection in log L_v
        // over the whole range (the column alpha falls monotonically as L_v grows). Writes t.UnionLvM[c][k] and t.UnionCovers. log: one line
        // per cover (reference against C, the g(C) check) and one per calibrated slice.
        internal static void Calibrate(DensityFieldSlice f, FieldType t, float[] covers, Rule rule, int columns, Action<string> log = null)
        {
            float[] forcedBefore = f.ForcedCover;
            f.ForcedCover = new float[f.Types.Length];
            var result = new float[covers.Length][];
            var xs = new float[columns];
            var ys = new float[columns];
            for (int i = 0; i < columns; i++) Point(f, 0x554e494fu + (uint)t.Index, i, out xs[i], out ys[i]);
            t.UnionCovers = covers;
            int last = CoverTable.Slices - 1;
            for (int ci = 0; ci < covers.Length; ci++)
            {
                f.ForcedCover[t.Index] = covers[ci];
                float wRef = CoverTable.SliceFootprintM(last, f.TexelBM);
                double reference = 0;
                for (int i = 0; i < columns; i++) reference += SubColumnCover(f, xs[i], ys[i], wRef);
                reference /= columns;
                log?.Invoke(t.Name + " cover " + covers[ci].ToString("0.00") + ": geometric reference " + reference.ToString("0.0000")
                    + " (g(C) check: map cover " + covers[ci].ToString("0.00") + ", " + (columns * 16) + " sub-columns)");
                var lv = new float[CoverTable.Slices];
                for (int k = FirstSlice; k <= last; k = k == last ? last + 1 : Math.Min(k + SliceStep, last))
                {
                    float w = CoverTable.SliceFootprintM(k, f.TexelBM);
                    Func<float, double> mean = l =>
                    {
                        t.UnionLvM = Fill(covers.Length, l);
                        double a = 0;
                        int n;
                        for (int i = 0; i < columns; i++) a += MarchAlpha(f, xs[i], ys[i], w, rule, out n);
                        return a / columns;
                    };
                    double lo = Math.Log(LvMinM), hi = Math.Log(LvMaxM);
                    for (int it = 0; it < Halvings; it++)
                    {
                        double mid = 0.5 * (lo + hi);
                        if (mean((float)Math.Exp(mid)) > reference) lo = mid;   // too much cover: more overlap (longer L_v)
                        else hi = mid;
                    }
                    float fit = (float)Math.Exp(0.5 * (lo + hi));
                    lv[k] = fit;
                    double aFit = mean(fit);
                    log?.Invoke(t.Name + " cover " + covers[ci].ToString("0.00") + " slice " + k + " w " + w.ToString("0.#") + " m: fitted L_v "
                        + fit.ToString("0.#") + " m -> march " + aFit.ToString("0.0000") + " vs reference " + reference.ToString("0.0000"));
                }
                // the half-octave slices between two calibrated ones: log-linear mean
                for (int k = FirstSlice + 1; k < last; k++)
                    if (!(lv[k] > 0f))
                        lv[k] = (float)Math.Sqrt(lv[k - 1] * lv[Math.Min(k + 1, last)]);
                for (int k = 0; k < FirstSlice; k++) lv[k] = rule.GlobalLvM;
                result[ci] = lv;
            }
            f.ForcedCover = forcedBefore;
            t.UnionLvM = result;
        }

        private static float[][] Fill(int covers, float v)
        {
            var a = new float[covers][];
            for (int c = 0; c < covers; c++)
            {
                a[c] = new float[CoverTable.Slices];
                for (int i = 0; i < CoverTable.Slices; i++) a[c][i] = v;
            }
            return a;
        }
    }
}
