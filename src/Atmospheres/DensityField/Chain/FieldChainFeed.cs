using System;
using UnityEngine;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 3 (a) THE CHAIN'S REBAKE RULE (DESIGN-GPU-FIELD rev 3 7.2; D-GF-18 (2); D-GF-15 budget): the host hands it every frame the
    // bracket it reads (two packed keyframes: the regime pass's held keyframes, or the warp tier's states with sourceN its grid), the weather
    // UT, the warp rate and the frame's budget; the feed starts a bake ONLY when the inputs changed - the bracket's keyframes, or the front's
    // weather UT lags the shown one by more than RebakeTexelShare of a level-0 texel at the body's largest pattern speed - and spends the
    // budget in bands of rows (FieldChainGpu.Step), each dispatch at most SliceMsCap by the measured cost per texel. The bake's UT is the UT
    // the bake is expected to finish at (weather UT + rate x the bake's real time at this budget, clamped to the bracket), so the swap is
    // not late under warp. Rows: bakes started / finished, dispatches, the last dispatch's estimated ms, the largest lag at a swap.
    internal sealed class FieldChainFeed : IDisposable
    {
        // [CLAUDE] D-GF-18 (2): one dispatch costs at most 0.1 ms
        internal const double SliceMsCap = 0.1;
        // [CLAUDE] the rebake threshold: a quarter of a level-0 texel of displacement at PatternSpeedMaxMs
        internal const double RebakeTexelShare = 0.25;
        // [CLAUDE] the body's largest pattern speed (design 1.1: Kerbin u_max 30 m/s); per body in GPF-5
        internal const double PatternSpeedMaxMs = 30.0;
        // [CLAUDE] the smallest band (rows) a dispatch bakes even when the budget is short, so a bake always completes
        internal const int MinRows = 8;

        internal readonly FieldChainGpu Gpu;
        private readonly double radiusM;
        // [CLAUDE] the measured bake cost (ns per output texel; field-chain-parity fc.bake.face_ms_median 0.559 ms / 102 400 texels at N 256,
        // A4500, after the item-3 kernel optimisation; 0.585 ms before)
        internal double NsPerTexel = 5.5;

        internal int BakesStarted { get; private set; }
        internal int Dispatches { get; private set; }
        internal double LastDispatchMs { get; private set; }
        // the front's weather UT behind the shown UT (s game) when the last bake swapped
        internal double LastSwapLagS { get; private set; } = double.NaN;

        internal FieldChainFeed(ComputeShader compute, int n, double radiusM)
        {
            Gpu = new FieldChainGpu(compute, n);
            this.radiusM = radiusM;
            Gpu.WarmUp();
        }

        // the lag (s game) beyond which the front is rebaked
        internal double RebakeLagS { get { return RebakeTexelShare * (0.5 * Math.PI * radiusM / Gpu.N) / PatternSpeedMaxMs; } }

        // One frame. a / b with UTs ta < tb: the bracket the field reads (null: none, nothing starts); sourceN its face texels; rate the warp
        // rate (game s per real s); frameRealS the frame's real seconds; budgetMs the GPU ms the bake may take this frame.
        internal void Frame(ComputeBuffer a, ComputeBuffer b, int sourceN, double ta, double tb, double weatherUt, double rate, double frameRealS,
            double budgetMs)
        {
            if (a != null && b != null && tb > ta)
            {
                bool sameKeys = Gpu.Baking ? Gpu.BakeKeyA == ta && Gpu.BakeKeyB == tb && ReferenceEquals(Gpu.BakeBufferA, a) && ReferenceEquals(Gpu.BakeBufferB, b)
                    : Gpu.FrontKeyA == ta && Gpu.FrontKeyB == tb;
                bool stale = !Gpu.Ready || !sameKeys || Math.Abs(weatherUt - Gpu.FrontUt) > RebakeLagS;
                if (Gpu.Baking ? !sameKeys : stale)
                {
                    double perFrame = Math.Max(1.0, RowsFor(budgetMs)) * Gpu.Size;
                    double frames = Math.Ceiling(6.0 * Gpu.Size * Gpu.Size / perFrame);
                    double t = weatherUt + Math.Max(0.0, rate) * frames * Math.Max(frameRealS, 0.0);
                    Gpu.Begin(a, b, sourceN, ta, tb, Math.Max(ta, Math.Min(tb, t)), radiusM);
                    BakesStarted++;
                }
            }
            if (!Gpu.Baking) return;
            int rows = RowsFor(budgetMs);
            int before = Gpu.Bakes;
            Gpu.Step(rows);
            Dispatches++;
            LastDispatchMs = Math.Min(rows, Gpu.Size) * (double)Gpu.Size * NsPerTexel * 1e-6;
            if (Gpu.Bakes != before) LastSwapLagS = weatherUt - Gpu.FrontUt;
        }

        // the rows a dispatch bakes in budgetMs (at most SliceMsCap, at least MinRows)
        internal int RowsFor(double budgetMs)
        {
            double ms = Math.Min(SliceMsCap, Math.Max(0.0, budgetMs));
            return Math.Max(MinRows, (int)(ms * 1e6 / Math.Max(NsPerTexel, 1e-3) / Gpu.Size));
        }

        // a cut / rebind: the bake in progress is dropped, the front stays until the next bake swaps
        internal void Reset() { Gpu.Reset(); }

        public void Dispose() { Gpu.Dispose(); }
    }
}
