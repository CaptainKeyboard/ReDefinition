using System;

namespace ReDefinition.Atmospheres.TimeBase
{
    // D-GF-49 THE ONE BACKGROUND GPU POT PER FRAME (engine-free; DESIGN-GPU-FIELD rev 4 draft B1-B4, check R1/R13; D-GF-35 / D-GF-15 before).
    // Every background GPU producer (the generator's raster / init / trace / upsample / regime steps, urgent or not, the warp tier's slices,
    // the chain's bake bands and its mix) is charged here. Per frame:
    //   B = min(cap, h) [ms], h = 20 ms - m - p95 of the view's own frame time, m = MarginMs;
    //   the view's own frame time = each of the last Window frames' real time LESS the pot's estimated GPU ms of the frame before. Taken with
    //           the pot's work in it, B would halve itself and, with the p95's slow release (4 frames up, 60 down), duty-cycle far below the
    //           headroom. Where the real cost is k x the estimates the subtraction leaves (k - 1) x the spend in the frame time, so in a
    //           steady state B = h_true / k and the frame lands at 20 ms - m: the estimates' error moves B, not the 50 fps bar;
    //   cap = clamp(h / 2, 0.5, 1.0): 0.5 ms normally, up to 1.0 ms where the view's own headroom is at least twice that (half of the
    //           headroom stays free); no list of views, the frame time decides (owner D-GF-49: the size and split are Claude's, 50 fps the bar).
    //   INITIAL BUILD (I3 events only, StartInitial): for at most InitialRealS real seconds B = max(B, min(InitialCapMs, 1000 / 45 - m -
    //           p95 base)) (owner D-GF-49 Q3 "only the first load of a body may dip to ~45 fps for <= 3 s"; draft B3 / check R3 2.31 ms).
    // Spending: a NORMAL step is dispatched only when its estimate fits what is left of this frame's pot (never over budget; the producer
    // splits its steps to <= B / 4 where it can, StepCapMs, or defers them). An URGENT step (the bracket would end, the warp tier's state,
    // the chain's mix) may borrow at most ONE frame's B ahead: the debt is paid from the next frames' B first. Charge records work the
    // caller had to do anyway (the chain's MinRows band, the first mix after a swap: named exceptions); work beyond the borrow limit counts
    // in OverFrames (a row, never silent). A reserve (SetReserve) keeps a share of the pot for the shown weather's chain (priority 1, B5).
    internal sealed class BackgroundGpuPot
    {
        // [OWNER D-FPS-8] 50 fps; [CLAUDE] the margin (draft B1, check R14), the caps (D-GF-49), the window (frames), the step share (B4)
        internal const double FrameTargetMs = 20.0, MarginMs = 0.05, BaseCapMs = 0.5, HighCapMs = 1.0, StepShare = 0.25;
        internal const int Window = 60;
        // [OWNER D-GF-49 Q3] the first load of a body: ~45 fps for <= 3 s; [CLAUDE] 2.31 ms from 313.7 ms of cold work in 3 s at a 19.82 ms
        // frame (draft B3, check R3)
        internal const double InitialCapMs = 2.31, InitialFrameMs = 1000.0 / 45.0, InitialRealS = 3.0;
        // [CLAUDE] the record of B and the realised ms per frame for the probe's windows (2^15 frames: ~11 min at 50 fps)
        internal const int RecordFrames = 1 << 15;

        private readonly double[] frameMs = new double[Window], baseMs = new double[Window], sort = new double[Window];
        private int count, at;
        private double initialUntil = double.NegativeInfinity, ramp;
        // [CLAUDE] the most B rises per frame (0 -> 0.5 ms in 50 frames, ~1 s at 50 fps)
        internal const double RiseMsPerFrame = 0.01;

        private readonly double[] recT = new double[RecordFrames], recB = new double[RecordFrames], recSpent = new double[RecordFrames];
        private readonly byte[] recFlags = new byte[RecordFrames];
        private long recorded;
        private bool frameOpen;

        // this frame: the pot B, what is available after the carried debt, the debt carried in, the reserve, the ms spent so far
        internal double B { get; private set; }
        internal double Available { get; private set; }
        internal double Debt { get; private set; }
        internal double Reserve { get; private set; }
        internal double Spent { get; private set; }
        internal bool Initial { get; private set; }
        // the parts of the last B: headroom from the base and raw p95, the cap
        internal double HeadroomBase { get; private set; } = double.NaN;
        internal double HeadroomRaw { get; private set; } = double.NaN;
        internal double Cap { get; private set; } = double.NaN;

        // rows: frames whose spend borrowed ahead (urgent), frames whose spend went beyond the borrow limit (named exceptions), the frames
        internal long BorrowFrames { get; private set; }
        internal long OverFrames { get; private set; }
        internal long Frames { get; private set; }

        // I3: an initial build starts now (nowS real seconds); EndInitial ends it early
        internal void StartInitial(double nowS) { initialUntil = nowS + InitialRealS; }
        internal void EndInitial() { initialUntil = double.NegativeInfinity; }

        // A NEW FRAME: lastFrameMs the frame that just ended (real ms), nowS the real clock (s). Closes the last frame's books (its spend is
        // the base's correction of the frame just measured and the debt's growth), then sets this frame's B.
        internal void BeginFrame(double lastFrameMs, double nowS)
        {
            double lastSpent = 0.0;
            if (frameOpen)
            {
                lastSpent = Spent;
                double beyond = Spent - Available;
                if (beyond > 1e-9)
                {
                    BorrowFrames++;
                    // the borrow limit: one frame's B ahead in total debt
                    if (Debt + beyond > B + 1e-9) OverFrames++;
                    Debt += beyond;
                }
                Record(nowS);
            }
            frameOpen = true;
            Frames++;
            if (!(lastFrameMs >= 0.0) || double.IsInfinity(lastFrameMs)) lastFrameMs = 0.0;
            frameMs[at] = lastFrameMs;
            baseMs[at] = Math.Max(0.0, lastFrameMs - lastSpent);
            at = (at + 1) % Window;
            if (count < Window) count++;
            double pBase = P95(baseMs), pRaw = P95(frameMs);
            HeadroomBase = FrameTargetMs - MarginMs - pBase;
            HeadroomRaw = FrameTargetMs - MarginMs - pRaw;
            Cap = Math.Max(BaseCapMs, Math.Min(HighCapMs, 0.5 * HeadroomBase));
            // B falls at once and rises by at most RiseMsPerFrame: the p95 sees a rise within ~4 frames, so where the real cost is above the
            // estimates (k > 1) the overshoot stays ~(k - 1) x 4 x the rise, inside the margin (a step to the full headroom would put
            // k x h on the frame for those frames, then idle for the window's 60)
            ramp = Math.Max(0.0, Math.Min(Math.Min(Cap, HeadroomBase), ramp + RiseMsPerFrame));
            double b = ramp;
            Initial = nowS < initialUntil;
            if (Initial) b = Math.Max(b, Math.Min(InitialCapMs, InitialFrameMs - MarginMs - pBase));
            B = b;
            // the debt is paid first; what B cannot pay is carried on
            double avail = B - Debt;
            if (avail < 0.0)
            {
                Debt = -avail;
                Available = 0.0;
            }
            else
            {
                Debt = 0.0;
                Available = avail;
            }
            Spent = 0.0;
            Reserve = 0.0;
        }

        private double P95(double[] ring)
        {
            Array.Copy(ring, sort, count);
            Array.Sort(sort, 0, count);
            return sort[Math.Min(count - 1, Math.Max(0, (int)Math.Ceiling(0.95 * count) - 1))];
        }

        // the share of this frame's pot kept for the shown weather's chain (priority 1); lower-priority spenders see it taken off
        internal void SetReserve(double ms) { Reserve = Math.Max(0.0, Math.Min(ms, Available)); }

        // what a step may still take this frame: normal = the available rest; urgent = plus one frame's B ahead less the carried debt.
        // owner: the reserve's owner (the chain) may use the reserve, everyone else sees it taken off
        internal double Left(bool urgent, bool owner = false)
        {
            double left = Available - Spent + (urgent ? Math.Max(0.0, B - Debt) : 0.0) - (owner ? 0.0 : Reserve);
            return Math.Max(0.0, left);
        }

        // the size a producer cuts its next step to (<= B / 4: >= 4 steps fill a frame, draft B4), never above what is left
        internal double StepCapMs(bool urgent, bool owner = false) { return Math.Min(Left(urgent, owner), StepShare * B); }

        // a step of estimated ms: spent and true when it fits, else nothing (the producer defers or splits it)
        internal bool TrySpend(double ms, bool urgent, bool owner = false)
        {
            if (!(ms >= 0.0)) return false;
            if (ms > Left(urgent, owner) + 1e-9) return false;
            Spent += ms;
            return true;
        }

        // work done anyway (estimated ms): always booked; beyond the borrow limit it counts in OverFrames at the frame's end
        internal void Charge(double ms)
        {
            if (ms > 0.0) Spent += ms;
        }

        private void Record(double nowS)
        {
            int k = (int)(recorded % RecordFrames);
            recT[k] = nowS;
            recB[k] = B;
            recSpent[k] = Spent;
            byte f = 0;
            if (Spent > Available + 1e-9) f |= 1;
            if (Initial) f |= 2;
            recFlags[k] = f;
            recorded++;
        }

        // THE PROBE'S WINDOW ROWS over the frames closed in [startS, endS] (real seconds of the BeginFrame clock): frames, B mean / min / p95,
        // the realised (estimated) background ms per frame p95 / max, the frames that borrowed, the initial-build frames
        internal PotWindow WindowOf(double startS, double endS)
        {
            var w = new PotWindow { BMean = double.NaN, BMin = double.NaN, BP95 = double.NaN, SpentP95 = double.NaN, SpentMax = double.NaN, SpentMean = double.NaN };
            long first = Math.Max(0, recorded - RecordFrames);
            int n = 0;
            for (long i = first; i < recorded; i++)
                if (recT[(int)(i % RecordFrames)] >= startS && recT[(int)(i % RecordFrames)] <= endS) n++;
            if (n == 0) return w;
            var b = new double[n];
            var s = new double[n];
            int j = 0;
            for (long i = first; i < recorded; i++)
            {
                int k = (int)(i % RecordFrames);
                if (!(recT[k] >= startS && recT[k] <= endS)) continue;
                b[j] = recB[k];
                s[j] = recSpent[k];
                if ((recFlags[k] & 1) != 0) w.BorrowFrames++;
                if ((recFlags[k] & 2) != 0) w.InitialFrames++;
                j++;
            }
            w.Frames = n;
            double bs = 0.0, ss = 0.0;
            for (int i = 0; i < n; i++)
            {
                bs += b[i];
                ss += s[i];
            }
            w.BMean = bs / n;
            w.SpentMean = ss / n;
            Array.Sort(b);
            Array.Sort(s);
            int p = Math.Min(n - 1, Math.Max(0, (int)Math.Ceiling(0.95 * n) - 1));
            w.BMin = b[0];
            w.BP95 = b[p];
            w.SpentP95 = s[p];
            w.SpentMax = s[n - 1];
            return w;
        }
    }

    internal struct PotWindow
    {
        internal int Frames, BorrowFrames, InitialFrames;
        internal double BMean, BMin, BP95, SpentMean, SpentP95, SpentMax;
    }
}
