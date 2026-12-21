using System;

namespace ReDefinition.Atmospheres.TimeBase
{
    // D-GF-49 THE ONE BACKGROUND GPU POT PER FRAME (engine-free; DESIGN-GPU-FIELD rev 4 B1-B7; D-GF-53 the GF-BUGS-4 check fixes).
    // Every background GPU producer (the generator's raster / init / trace / upsample / regime steps, urgent or not, the warp tier's slices,
    // the chain's bake bands and its mix) is charged here. Per frame:
    //   B = min(cap, h) [ms], h = 20 ms - m - F(the view's own frame time), m = MarginMs;
    //   F = max(the mean of the last Window frames, the median of the last FallFrames frames) (LOAD-PATH item 4, D-GF-105; before: the
    //           p95 of Window frames). The gate is the window's MEAN fps (k20 fps >= 50): the mean sets the level, so a view whose own frame
    //           times have a tail (k20 132021 flight_20km clear: mean 16.25 ms, p99 21.1, the 60-frame p95 above 20 ms in most windows ->
    //           h <= 0 and the guard on 940 of 1 000 frames, B 0.0015 ms, a stalled catch-up) keeps the headroom its mean leaves; the median
    //           of FallFrames reacts to a step after the same 4 frames as the p95 of 60 did (B falls at once) and is not moved by a minority
    //           of slow frames;
    //   the view's own frame time = each of the last Window frames' real time LESS the pot's estimated GPU ms of the frame before (and less
    //           the host's staged-start ms of that frame, NoteStart: check F7). Taken with the pot's work in it, B would halve itself; where the real cost is k x the estimates the subtraction leaves (k - 1) x the spend in the frame time, so
    //           in a steady state B = h_true / k and the frame lands at 20 ms - m: the estimates' error moves B, not the 50 fps bar;
    //   cap = clamp(h / 2, 0.5, 4.0) (rev 4 B1: half of a large headroom stays free for scene changes inside the window; check F2);
    //   B rises by at most RiseMsPerFrame per frame and falls at once (builder's addition, fps-safe: D-GF-53);
    //   GUARD (rev 4 B1, check F3): F of the REAL frames (producers included) above 20.0 ms -> B = 0 for the next Window frames; only the chain's
    //           named exceptions (MinRows band, the first mix after a swap: Charge) run. Not evaluated while an initial-build or open
    //           first-load frame is in the window (those frames aim at 45 fps by the owner's allowance; first load: AUDIT 2026-12-21 H2);
    //   INITIAL BUILD (I3 events only, StartInitial): for at most InitialRealS real seconds B = max(B, min(InitialCapMs, 1000 / 45 - m -
    //           p95 base)) (owner D-GF-49 Q3 "only the first load of a body may dip to ~45 fps for <= 3 s"; rev 4 B3).
    // Spending (rev 4 B4 / B7, check F4): NO step goes beyond B - there is no borrowing ahead. Urgency is priority, not extra time. The
    // RESERVE (SetReserve, rev 4 B5 priority 1, check F1) is booked off B FIRST for its owner, the weather chain: every other spender sees
    // it taken off, it is not clamped to what a carried debt left, and the owner may also use whatever the others left. Charge records the
    // owner's work done anyway (the MinRows band, the first mix after a swap); work beyond what the frame had becomes a debt paid from the
    // next frames' B first (OverFrames counts frames whose booked spend went beyond B: a row, never silent).
    // STAGED STARTS (check F6): the host's starts take the frame's headroom first (NoteStart, StartBudgetMs) and the producers get what is
    // left, so start + producers stay within h (the 45 fps frame only in a body's first load, StartFirstLoad, <= 3 s). A REBIND's starts
    // may take a floor of F ms per frame regardless of h (D-GF-64 (4) "Kurzer Einbruch ok", StartBudgetMs(floorMs), RebindStartFloor):
    // the producers get nothing in such a frame and its sample stays out of the p95 rings.
    internal sealed class BackgroundGpuPot
    {
        // [OWNER D-FPS-8] 50 fps; [CLAUDE] the margin (rev 4 B1), the caps (rev 4 B1), the window (frames), the step share (rev 4 B4)
        internal const double FrameTargetMs = 20.0, MarginMs = 0.05, BaseCapMs = 0.5, HighCapMs = 4.0, StepShare = 0.25;
        internal const int Window = 60;
        // the frames of the fall's median: 2 x 4 - 1, so that it moves after 4 frames of a step, as the p95 of Window frames did (the 57th
        // of 60: the 4th slow frame); fewer than 4 slow frames of 7 leave it where it was
        internal const int FallFrames = 2 * (Window - 57 + 1) - 1;
        // [OWNER D-GF-49 Q3] the first load of a body: ~45 fps for <= 3 s; [CLAUDE] 2.31 ms from 313.7 ms of cold work in 3 s at a 19.82 ms
        // frame (rev 4 B3)
        internal const double InitialCapMs = 2.31, InitialFrameMs = 1000.0 / 45.0, InitialRealS = 3.0;
        // [CLAUDE] the reserve's largest share of B (D-GF-53): at B 0.5 it holds the chain's mix at N 512 (0.26 ms) plus one 0.1 ms band;
        // the others keep >= B / 4 (one step), and a carried debt is paid by >= B / 4 per frame
        internal const double MaxReserveShare = 0.75;
        // [CLAUDE] the record of B and the realised ms per frame for the probe's windows (2^15 frames: ~11 min at 50 fps)
        internal const int RecordFrames = 1 << 15;

        private readonly double[] frameMs = new double[Window], baseMs = new double[Window], sort = new double[Window];
        private int count, at;
        private double initialUntil = double.NegativeInfinity, firstLoadUntil = double.NegativeInfinity, ramp;
        private int guardLeft;
        private long lastInitialFrame = long.MinValue / 2;
        // [CLAUDE] the most B rises per frame (0 -> 0.5 ms in 50 frames, ~1 s at 50 fps)
        internal const double RiseMsPerFrame = 0.01;

        private readonly double[] recT = new double[RecordFrames], recB = new double[RecordFrames], recSpent = new double[RecordFrames];
        private readonly byte[] recFlags = new byte[RecordFrames];
        private long recorded;
        private bool frameOpen;
        private double othersSpent, ownerSpent;

        // this frame: the pot B, what is available after the carried debt, the debt carried in, the reserve, the ms spent so far
        internal double B { get; private set; }
        internal double Available { get; private set; }
        internal double Debt { get; private set; }
        internal double Reserve { get; private set; }
        internal double Spent { get { return othersSpent + ownerSpent; } }
        internal bool Initial { get; private set; }
        internal bool Guard { get; private set; }
        // the parts of the last B: headroom from the base and raw p95, the cap
        internal double HeadroomBase { get; private set; } = double.NaN;
        internal double HeadroomRaw { get; private set; } = double.NaN;
        internal double Cap { get; private set; } = double.NaN;

        // rows: frames whose spend went beyond what the frame had (a Charge or the reserve over a carried debt), frames whose spend went
        // beyond B itself (the named exceptions), the frames, the guard's triggers
        internal long BorrowFrames { get; private set; }
        internal long OverFrames { get; private set; }
        internal long Frames { get; private set; }
        internal long GuardTriggers { get; private set; }

        // I3: an initial build starts now (nowS real seconds); EndInitial ends it early. It takes over from an open first load (the guard
        // stays off without a gap, AUDIT 2026-12-21 H2) and drops a guard left running from before the event
        internal void StartInitial(double nowS)
        {
            initialUntil = nowS + InitialRealS;
            FirstLoadOpen = false;
            ClearGuard();
        }
        internal void EndInitial() { initialUntil = double.NegativeInfinity; }

        // the first load of a body starts its staged starts now (check F6: only then may a start frame use the 45 fps frame, <= 3 s).
        // AUDIT 2026-12-21 H2: the first load is an I3 event from its first start frame on, not only from the generator's initial build: its
        // start frames aim at the 45 fps frame and their render-thread / GPU share stays in the frame time (NoteStart takes only the main
        // thread's ms off), so the guard is not evaluated from here until the initial build it leads to (StartInitial) or EndFirstLoad,
        // and not for Window frames after (the same rule as an initial build). A guard left running from before (the scene's own load)
        // is dropped: it would zero the first load's budgets for up to Window frames
        internal void StartFirstLoad(double nowS)
        {
            firstLoadUntil = nowS + InitialRealS;
            FirstLoad = true;
            FirstLoadOpen = true;
            ClearGuard();
            SetFrameHeadroom();
        }
        // the start's 45 fps allowance (<= InitialRealS real seconds from StartFirstLoad)
        internal bool FirstLoad { get; private set; }
        // the first load runs and no initial build has taken over yet: the guard stays off (H2)
        internal bool FirstLoadOpen { get; private set; }

        // the host: this first load leads to no initial build (the generator refused or failed, the host off, failed or rebinding)
        internal void EndFirstLoad() { FirstLoadOpen = false; }

        private void ClearGuard()
        {
            guardLeft = 0;
            Guard = false;
            lastInitialFrame = Frames;
        }

        // A NEW FRAME: lastFrameMs the frame that just ended (real ms), nowS the real clock (s). Closes the last frame's books (its spend is
        // the base's correction of the frame just measured and the debt's growth; its staged-start ms, NoteStart, come off the base AND the
        // raw frame: check F7), then sets this frame's B.
        internal void BeginFrame(double lastFrameMs, double nowS)
        {
            double lastSpent = 0.0, lastStart = startSpent;
            // D-GF-64 (4): the last frame's starts went beyond its headroom on the rebind's floor (StartBudgetMs(floorMs))
            bool lastFloor = frameOpen && floorFrame && lastStart > FrameHeadroomMs + 1e-9;
            floorFrame = false;
            if (frameOpen)
            {
                lastSpent = Spent;
                double beyond = Spent - Available;
                if (beyond > 1e-9)
                {
                    BorrowFrames++;
                    Debt += beyond;
                }
                if (Spent > B + 1e-9) OverFrames++;
                Record(nowS);
            }
            frameOpen = true;
            Frames++;
            if (!(lastFrameMs >= 0.0) || double.IsInfinity(lastFrameMs)) lastFrameMs = 0.0;
            if (lastFloor)
            {
                // a floor frame's sample stays out of the rings (the uploads' render-thread and GPU share is not in lastStart)
                FloorFrames++;
            }
            else
            {
                frameMs[at] = Math.Max(0.0, lastFrameMs - lastStart);
                baseMs[at] = Math.Max(0.0, lastFrameMs - lastStart - lastSpent);
                at = (at + 1) % Window;
                if (count < Window) count++;
            }
            double pBase = Level(baseMs), pRaw = Level(frameMs);
            HeadroomBase = FrameTargetMs - MarginMs - pBase;
            HeadroomRaw = FrameTargetMs - MarginMs - pRaw;
            Cap = Math.Max(BaseCapMs, Math.Min(HighCapMs, 0.5 * HeadroomBase));
            Initial = nowS < initialUntil;
            FirstLoad = nowS < firstLoadUntil;
            // an initial build or an open first load (H2) is an I3 window: no guard in it nor for Window frames after it
            bool i3 = Initial || FirstLoadOpen;
            if (i3) lastInitialFrame = Frames;
            // the guard (rev 4 B1; LOAD-PATH item 4: F of the real frames) over 20 ms outside initial windows -> B = 0 for Window frames
            Guard = false;
            if (!i3)
            {
                if (guardLeft > 0)
                {
                    guardLeft--;
                    Guard = true;
                }
                else if (Frames - lastInitialFrame >= Window && pRaw > FrameTargetMs)
                {
                    GuardTriggers++;
                    guardLeft = Window - 1;
                    Guard = true;
                }
            }
            // B falls at once and rises by at most RiseMsPerFrame: the fall's median sees a rise within 4 frames, so where the real cost is above the
            // estimates (k > 1) the overshoot stays ~(k - 1) x 4 x the rise, inside the margin
            ramp = Guard ? 0.0 : Math.Max(0.0, Math.Min(Math.Min(Cap, HeadroomBase), ramp + RiseMsPerFrame));
            double b = ramp;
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
            othersSpent = ownerSpent = startSpent = 0.0;
            Reserve = 0.0;
            SetFrameHeadroom();
        }

        // the frame's whole headroom for producers AND starts (check F6): the view's h (the 45 fps frame 1000 / 45 - m - p95 base = 1000 / 45
        // - 20 + h in a first load), never below B (the initial build's B_init), 0 under the guard
        private void SetFrameHeadroom()
        {
            if (double.IsNaN(HeadroomBase)) return;
            FrameHeadroomMs = Guard ? 0.0 : Math.Max(0.0, Math.Max(B, FirstLoad ? InitialFrameMs - FrameTargetMs + HeadroomBase : HeadroomBase));
        }

        // this frame's headroom (ms) for the producers and the staged starts together
        internal double FrameHeadroomMs { get; private set; }
        // the staged-start main-thread ms booked this frame (NoteStart)
        internal double StartSpent { get { return startSpent; } }
        private double startSpent;

        // what is left of the frame's headroom after the starts and the producers' spend (a producer's Left never exceeds it)
        private double Room() { return FrameHeadroomMs - startSpent - Spent; }

        // a staged start's main-thread ms of this frame (the host runs its starts BEFORE the producers, so a start takes the headroom first
        // and the producers get what is left; check F6 / F7)
        internal void NoteStart(double ms)
        {
            if (ms > 0.0) startSpent += ms;
        }

        // F of a ring (the class comment): max(the mean of its count frames, the median of its newest FallFrames)
        private double Level(double[] ring)
        {
            double sum = 0.0;
            for (int i = 0; i < count; i++) sum += ring[i];
            int n = Math.Min(count, FallFrames);
            for (int i = 0; i < n; i++) sort[i] = ring[((at - 1 - i) % Window + Window) % Window];
            Array.Sort(sort, 0, n);
            return Math.Max(sum / Math.Max(1, count), sort[(n - 1) / 2]);
        }

        // the share of this frame's B booked first for the shown weather's chain (priority 1, rev 4 B5): at most MaxReserveShare x B, NOT
        // clamped to what a carried debt left (check F1: a debt must not starve priority 1)
        internal void SetReserve(double ms) { Reserve = Math.Max(0.0, Math.Min(ms, MaxReserveShare * B)); }

        // THE CHAIN'S RESERVE (check F1): what it NEEDS, not only what it got last frame (a starved chain would shrink its own reserve): one
        // band while it bakes, plus its mix while the shown pair moves (mixed or held last frame) when the mix fits the reserve at all (at
        // a smaller B only MinRows and the first mix after a swap run, rev 4 E5); at least its last frame's spend; at most MaxReserveShare x B
        internal static double ChainReserveMs(double b, bool baking, bool mixWanted, double mixMs, double bandMs, double spentLastMs)
        {
            double cap = MaxReserveShare * Math.Max(0.0, b);
            double need = (baking ? bandMs : 0.0) + (mixWanted && mixMs <= cap ? mixMs : 0.0);
            return Math.Min(cap, Math.Max(need, Math.Max(0.0, spentLastMs)));
        }

        // SAV-1 item 0 (a) THE POT-IDLE PROBE SWITCH (SAVINGS-DESIGN rev 2 5 item 0 (a), re-check R3; test DLL only, off by default): while
        // on, no producer but the reserve's owner gets any of B (Left / ShareMs / StepCapMs 0 for the others) and the owner only its reserve
        // (not what the others leave), so a view's headroom row is taken without the background work a catch-up would put into it; priority 1
        // (rev 4 B5: the shown weather chain's reserve and its named exceptions, Charge) runs as always. The frames are flagged in the record
        // (PotWindow.IdleFrames)
        internal bool Idle { get; set; }

        // what a step may still take this frame. Others: the available rest less the reserve (or what the owner already took beyond it).
        // The owner: its reserve, or what the others left if more. Both never beyond what a staged start left of the frame's headroom
        internal double Left(bool owner = false)
        {
            if (Idle) return owner ? Math.Max(0.0, Math.Min(Reserve - ownerSpent, Room())) : 0.0;
            double left = owner
                ? Math.Max(Reserve, Available - othersSpent) - ownerSpent
                : Available - Math.Max(Reserve, ownerSpent) - othersSpent;
            return Math.Max(0.0, Math.Min(left, Room()));
        }

        // a spender's whole share of a frame free of debt (others: B less the reserve; the owner: B): the trace floor never exceeds it (F5)
        internal double ShareMs(bool owner = false) { return Idle ? (owner ? Reserve : 0.0) : Math.Max(0.0, owner ? B : B - Reserve); }

        // the size a producer cuts its next step to (<= B / 4: >= 4 steps fill a frame, rev 4 B4), never above what is left
        internal double StepCapMs(bool owner = false) { return Math.Min(Left(owner), StepShare * B); }

        // a step of estimated ms: spent and true when it fits, else nothing (the producer defers or splits it)
        internal bool TrySpend(double ms, bool owner = false)
        {
            if (!(ms >= 0.0)) return false;
            if (ms > Left(owner) + 1e-9) return false;
            if (owner) ownerSpent += ms;
            else othersSpent += ms;
            return true;
        }

        // the owner's work done anyway (estimated ms: the chain's bands and mix after Run): always booked; beyond what the frame had it
        // becomes a debt, beyond B it counts in OverFrames at the frame's end
        internal void Charge(double ms)
        {
            if (ms > 0.0) ownerSpent += ms;
        }

        // CHECK F6: the main-thread ms the staged starts may still take this frame: what is left of the frame's headroom (h = 20 ms - m -
        // p95 base outside a first load, so start + producers keep the frame at 20 ms - m by the estimates; in a first load, StartFirstLoad
        // <= 3 s, the 45 fps frame 1000 / 45 - m - p95 base; 0 under the guard). The tick's first start step runs regardless (StagedStart
        // firstAlways), so 0 means one step.
        internal double StartBudgetMs() { return Math.Max(0.0, Room()); }

        // D-GF-64 (4) THE REBIND'S START FLOOR: the starts of a rebind (RebindStartFloor) may take at least floorMs this frame, whatever
        // the headroom or the guard says. A frame whose starts went beyond its headroom on the floor is a FLOOR FRAME: the producers get
        // nothing in it (Room is then below 0, Left 0), and at the next BeginFrame its sample stays out of the p95 rings and the guard
        // (check F7 extended: the start's dip is the owner's allowance, not the view's frame time). floorMs 0: StartBudgetMs()
        internal double StartBudgetMs(double floorMs)
        {
            double room = Math.Max(0.0, Room());
            if (!(floorMs > 0.0)) return room;
            double floor = floorMs - startSpent;
            if (floor > room)
            {
                floorFrame = true;
                return floor;
            }
            return room;
        }

        // this frame took the rebind's floor (StartBudgetMs(floorMs) gave more than the headroom); the floor frames so far
        private bool floorFrame;
        internal bool FloorFrame { get { return floorFrame; } }
        internal long FloorFrames { get; private set; }

        private void Record(double nowS)
        {
            int k = (int)(recorded % RecordFrames);
            recT[k] = nowS;
            recB[k] = B;
            recSpent[k] = Spent;
            byte f = 0;
            if (Spent > Available + 1e-9) f |= 1;
            if (Initial) f |= 2;
            if (Guard) f |= 4;
            if (Idle) f |= 8;
            if (FirstLoadOpen) f |= 16;
            recFlags[k] = f;
            recorded++;
        }

        // THE PROBE'S WINDOW ROWS over the frames closed in [startS, endS] (real seconds of the BeginFrame clock): frames, B mean / min / p95,
        // the realised (estimated) background ms per frame p95 / max, the frames beyond what they had, the initial-build and guard frames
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
                if ((recFlags[k] & 4) != 0) w.GuardFrames++;
                if ((recFlags[k] & 8) != 0) w.IdleFrames++;
                if ((recFlags[k] & 16) != 0) w.FirstLoadFrames++;
                if ((recFlags[k] & 20) == 20) w.FirstLoadGuardFrames++;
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

    // A3 H1 THE WORST FRAME OF A WARP-CLASS CHANGE (engine-free; rev 4 B8 rows "fps p99 and min in every window after ... class change";
    // field-host audit 2026-12-21 #1: the warp tier's start at the first class W had no row). Per running host frame: the I12 class, the
    // real ms of the frame that just ended and the host tick's ms. A class change opens a window: the change's tick and the Window - 1
    // ticks after it (tick ms), and the Window frames that end after the change (frame ms; the change tick's own frame is read one tick
    // later). Rows since ResetRows (the probe's warp pass, per rate): changes, changes into W, the worst frame / tick ms in any window, the
    // worst frame of windows into W; FrameMaxMsAll over the host's life; Last the last change ("R0 -> W").
    internal sealed class ClassChangeWatch
    {
        internal const int Window = BackgroundGpuPot.Window;

        private bool have, toW;
        private RateClass last;
        private int frameLeft, tickLeft;

        internal int Changes { get; private set; }
        internal int ChangesToW { get; private set; }
        internal double FrameMaxMs { get; private set; } = double.NaN;
        internal double TickMaxMs { get; private set; } = double.NaN;
        internal double ToWFrameMaxMs { get; private set; } = double.NaN;
        internal double FrameMaxMsAll { get; private set; } = double.NaN;
        internal string Last { get; private set; } = "";

        internal void ResetRows()
        {
            Changes = ChangesToW = 0;
            FrameMaxMs = TickMaxMs = ToWFrameMaxMs = double.NaN;
        }

        private static double Max(double a, double b) { return double.IsNaN(a) ? b : Math.Max(a, b); }

        internal void Frame(RateClass cls, double lastFrameMs, double tickMs)
        {
            // the frame that just ended (it ran the tick before this one)
            if (frameLeft > 0)
            {
                frameLeft--;
                if (lastFrameMs >= 0.0 && !double.IsInfinity(lastFrameMs))
                {
                    FrameMaxMs = Max(FrameMaxMs, lastFrameMs);
                    FrameMaxMsAll = Max(FrameMaxMsAll, lastFrameMs);
                    if (toW) ToWFrameMaxMs = Max(ToWFrameMaxMs, lastFrameMs);
                }
            }
            if (have && cls != last)
            {
                Changes++;
                toW = cls == RateClass.W;
                if (toW) ChangesToW++;
                Last = last + " -> " + cls;
                frameLeft = Window;
                tickLeft = Window;
            }
            have = true;
            last = cls;
            if (tickLeft > 0)
            {
                tickLeft--;
                if (tickMs >= 0.0) TickMaxMs = Max(TickMaxMs, tickMs);
            }
        }
    }

    internal struct PotWindow
    {
        // FirstLoadFrames: frames of an open first load (H2); FirstLoadGuardFrames: of them under the guard (0 by construction)
        internal int Frames, BorrowFrames, InitialFrames, GuardFrames, IdleFrames, FirstLoadFrames, FirstLoadGuardFrames;
        internal double BMean, BMin, BP95, SpentMean, SpentP95, SpentMax;
    }
}
