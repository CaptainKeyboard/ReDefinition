using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P20 D-FPS-3 (DECISIONS D-FPS-3 with its ADDENDUM; FIELD-I1-MERGE-CHECK fix 1) THE RECORD OF EVERY WEATHER APPLY of the field's I1
    // input: one record per applied frame (S0FieldHost: TakeApply + swap after the staging, or a one-frame upload) with its Stopwatch time
    // (seconds, G0Sampler's clock), the weather UT, the applied frame's length and the length of the frame after it (both read one frame
    // later, Time.unscaledDeltaTime), the S0 cell (pose) whose measuring windows hold it and the bar it is judged against. Also the
    // Stopwatch times of the staging frames, so that the pose's ordinary frame-time tail can leave them out (S0FrameTail).
    // THE BAR (D-FPS-3): an apply inside a pose's windows is judged against max(1 000 / 48 ms, that pose's ordinary frame_p99_ms: p99
    // WITHOUT the apply, after and staging frames), set by the probe after the pose's windows (Attribute); an apply outside every pose
    // window keeps the cell "outside" and (D-FPS-9, OWNER 2026-12-19) the bar max(1 000 / 50 ms, p99 of the ordinary frames within +-2 s
    // around it) (Ordinary, ResolveWindows). For every apply both frames count (the 2-frame rule): it is
    // over the bar when the applied frame or the frame after it is longer than the bar. Engine-free.
    // GPF-1: no swap path is left (the field reads the weather chain), so the game host records no applies; the calm-frame holds
    // (UploadHold for a new light re-lay) and the bar (BarOf, S0FrameTail) are still used, the record part only by its tests.
    internal sealed class S0ApplyLog
    {
        // [SRC owner rule D-FPS-8 (2026-12-18, was 48)] the 50 fps floor as a frame time (the bar outside every pose window)
        internal const double FloorMs = 1000.0 / 50.0;
        internal const string Outside = "outside";
        // [CLAUDE] capacity: a k20 applies about 11 changes, one per >= 2 s real; records past the cap are counted (Dropped), not judged
        internal const int MaxRecords = 512;
        // [CLAUDE] staging times kept: 33 per change at the 1 024^2 grid; a ring of 4 096 holds more than any pose's windows
        internal const int StageRing = 4096;

        // GF-PKG-3 item 2 (k20 20261219-032136: the two over-bar applies were 0.74-0.78 ms of field work in frames the game or the test
        // made long: #37 104 ms between a 106 ms and a 101 ms frame at the warp exit's unpack and the next cell's placement, #33 21.1 ms with
        // the probe's picture starting in the same frame) THE SWAP WAITS FOR A CALM FRAME: a staged set that is ready is not swapped in while
        // the frame before was longer than the floor (a game hitch: unpack, placement, scene work), for at most HitchHoldMaxFrames frames in a
        // row (then it goes in anyway), so the field's apply never lands on top of a hitch it did not make. [CLAUDE] 30 frames: 0.6 s at the
        // 50 fps floor, below the staging's own 33 frames
        internal const int HitchHoldMaxFrames = 30;

        internal static bool HitchHold(double previousFrameMs, int heldFrames)
        {
            return previousFrameMs > FloorMs && heldFrames < HitchHoldMaxFrames;
        }

        // gf-pkg-5 (k20 20261219 #59: a swap's frame 20.17 ms after an 18.58 ms frame, field work 0.70 ms, outside every pose window): the
        // swap also waits while the frame before leaves no room for the swap's own work under the floor (bounded as HitchHold). [CLAUDE]
        // 1.5 ms: the measured swap CPU 0.70 ms plus the frame-to-frame jitter seen in the near-floor views (~0.8 ms)
        internal const double SwapHeadroomMs = 1.5;

        internal static bool SwapHold(double previousFrameMs, int heldFrames)
        {
            return previousFrameMs + SwapHeadroomMs > FloorMs && heldFrames < HitchHoldMaxFrames;
        }

        // The test DLL's own work (pictures, placements: S0FieldHost.ProbeActionUntilFrame) holds a ready swap the same way, bounded by
        // ProbeHoldMaxFrames in a row (a marker left set by a failed probe step never stops the field). [CLAUDE] 6 000 frames: above the
        // longest placement (hold wait <= 30 s + 4 s at >= 100 fps)
        internal const int ProbeHoldMaxFrames = 6000;

        internal static bool ProbeHold(int frame, int probeUntilFrame, int heldFrames)
        {
            return frame <= probeUntilFrame && heldFrames < ProbeHoldMaxFrames;
        }

        // GF-PKG-4 item 2 (k20 20261219-055010 #37: the probe's placement began in the frame after a swap, 108 ms): the test DLL sets its
        // work mark this many frames BEFORE its first action (S0Probe.BeginProbeWork, G0Scenes.WorkingLeadFrames): a swap of the frame before
        // the mark has its frame after it free of the action, and a swap or a cube slice that becomes ready meanwhile is held by ProbeHold
        internal const int ProbeLeadFrames = 2;

        // GF-PKG-4 item 2 (k20 20261219-055010 #52: a cube slice uploaded in the frame after a swap, that frame 23.5 ms) THE COARSE UPLOAD'S
        // OWN CALM FRAME: a pending cube slice is not uploaded in a frame with a swap (a staged set swapped in, a one-frame update, a chart
        // move) nor in the frame after it (the swap's two frames of the 2-frame rule stay the swap's), and, as the swap, not while the frame
        // before was over the floor (bounded by HitchHoldMaxFrames in a row) or the test DLL marks its own work (bounded by ProbeHoldMaxFrames)
        internal static bool UploadHold(int frame, int lastSwapFrame, double previousFrameMs, int hitchHeldFrames, int probeUntilFrame, int probeHeldFrames)
        {
            if (frame - lastSwapFrame >= 0 && frame - lastSwapFrame <= 1) return true;
            return HitchHold(previousFrameMs, hitchHeldFrames) || ProbeHold(frame, probeUntilFrame, probeHeldFrames);
        }

        internal sealed class Record
        {
            internal double TimeS, Ut;
            internal double BeforeMs, CpuMs;
            internal int Frame;
            internal double Ms = double.NaN, AfterMs = double.NaN;
            internal string Cell = Outside;
            internal double BarMs = FloorMs;
            // D-FPS-9: where the bar comes from ("pose": the pose's ordinary p99 or the floor inside a pose window; "window": the ordinary
            // p99 within +-WindowS around an apply outside every pose window, above the floor; "floor": that p99 at or below the floor, or
            // not yet resolved) and the window's ordinary p99 and frame count (NaN / 0 until resolved)
            internal string BarSource = BarFloor;
            internal double WindowP99Ms = double.NaN;
            internal int WindowFrames;
            internal bool WindowResolved;
            // GF-PKG-2 item 2 (k20 20261219-015237: one apply frame 23.1 ms with its main-thread parts < 1 ms): what else ran in the applied
            // frame and in the frame after it (S0FieldHost.FrameFlags: swap, move, fade, blend, relay, coarse upload, picture, warp)
            internal string Flags = "", AfterFlags = "";

            // both frames measured
            internal bool Judged { get { return !double.IsNaN(Ms) && !double.IsNaN(AfterMs); } }

            // the applied frame or the frame after it longer than the bar (a frame not yet measured is not over)
            internal bool Over { get { return Ms > BarMs || AfterMs > BarMs; } }
        }

        // D-FPS-9 (OWNER 2026-12-19) THE BAR OUTSIDE EVERY POSE WINDOW: max(1 000 / 50 ms, the p99 (nearest rank, as the pose's) of the
        // ORDINARY frames within +-WindowS around the apply), ordinary as in the pose's p99 (S0FrameTail): neither an applied frame, nor
        // the frame after one, nor a staging frame. The host passes every ordinary frame's length with its Stopwatch time (Ordinary); a
        // record's window bar is set once WindowS has passed after it (ResolveWindows), the last ones at the end of the run (final).
        internal const string BarPose = "pose", BarWindow = "window", BarFloor = "floor";
        // [SRC owner D-FPS-9] +-2 s
        internal const double WindowS = 2.0;
        // [CLAUDE] ordinary frames kept: 8 192 hold the 4 s window up to 2 000 fps
        internal const int OrdinaryRing = 8192;

        private readonly List<Record> records = new List<Record>();
        private readonly double[] stageTimes = new double[StageRing];
        private int stages;
        private Record awaitingMs, awaitingAfter;
        private readonly double[] ordinaryTimes = new double[OrdinaryRing], ordinaryMs = new double[OrdinaryRing];
        private int ordinaries, resolvedUpTo;
        private readonly List<double> windowScratch = new List<double>(1024);

        internal IList<Record> Records { get { return records.AsReadOnly(); } }
        internal int Applies { get; private set; }
        internal int Dropped { get; private set; }
        internal int Stages { get { return stages; } }
        internal int OrdinaryFrames { get { return ordinaries; } }

        // code check F1: frames of the test DLL's own work left out of the window (count only)
        internal int ProbeFramesExcluded { get; private set; }

        internal void ProbeFrameExcluded()
        {
            ProbeFramesExcluded++;
        }

        // code check F3: a window with fewer ordinary frames than this makes its p99 the longest single frame; such a record keeps the
        // floor bar (source "floor"). [CLAUDE] 100: the 4 s window holds >= 200 frames at the 50 fps floor
        internal const int WindowMinFrames = 100;

        // An ordinary frame (not applied, not after an applied one, not staging) of length ms ended at Stopwatch time timeS.
        internal void Ordinary(double timeS, double ms)
        {
            if (double.IsNaN(ms)) return;
            ordinaryTimes[ordinaries % OrdinaryRing] = timeS;
            ordinaryMs[ordinaries % OrdinaryRing] = ms;
            ordinaries++;
        }

        // D-FPS-9: the records whose window has passed (nowS >= TimeS + WindowS; final: all) get their window p99; an apply outside every
        // pose window (Cell Outside) takes max(floor, that p99) as its bar. A record attributed to a pose keeps the pose's bar (Attribute
        // runs before or after this).
        internal void ResolveWindows(double nowS, bool final = false)
        {
            for (; resolvedUpTo < records.Count; resolvedUpTo++)
            {
                Record r = records[resolvedUpTo];
                if (!final && nowS < r.TimeS + WindowS) break;
                if (!r.WindowResolved) ResolveWindow(r);
            }
        }

        private void ResolveWindow(Record r)
        {
            windowScratch.Clear();
            int n = Math.Min(ordinaries, OrdinaryRing);
            for (int k = ordinaries - n; k < ordinaries; k++)
            {
                double t = ordinaryTimes[k % OrdinaryRing];
                if (t >= r.TimeS - WindowS && t <= r.TimeS + WindowS) windowScratch.Add(ordinaryMs[k % OrdinaryRing]);
            }
            r.WindowFrames = windowScratch.Count;
            r.WindowP99Ms = P99(windowScratch);
            r.WindowResolved = true;
            if (r.Cell != Outside) return;
            bool enough = r.WindowFrames >= WindowMinFrames;
            r.BarMs = enough ? BarOf(r.WindowP99Ms) : FloorMs;
            r.BarSource = enough && r.WindowP99Ms > FloorMs ? BarWindow : BarFloor;
        }

        // p99 by nearest rank (G0UnitTable.Quantile: sorted[floor(0.99 n)]); NaN for no frames. Sorts the list.
        internal static double P99(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            v.Sort();
            int i = (int)Math.Floor(0.99 * v.Count);
            return v[Math.Max(0, Math.Min(v.Count - 1, i))];
        }

        internal void Reset()
        {
            records.Clear();
            stages = 0;
            ordinaries = 0;
            resolvedUpTo = 0;
            ProbeFramesExcluded = 0;
            awaitingMs = null;
            awaitingAfter = null;
            Applies = 0;
            Dropped = 0;
        }

        // A frame applied a change at Stopwatch time timeS (weather UT ut); its length comes with the next FrameLength.
        internal void Applied(double timeS, double ut, double beforeMs = double.NaN, double cpuMs = double.NaN, int frame = -1, string flags = "")
        {
            Applies++;
            if (records.Count >= MaxRecords)
            {
                Dropped++;
                awaitingMs = null;
                return;
            }
            var r = new Record { TimeS = timeS, Ut = ut, BeforeMs = beforeMs, CpuMs = cpuMs, Frame = frame, Flags = flags ?? "" };
            records.Add(r);
            awaitingMs = r;
        }

        // A frame ran a staging step at Stopwatch time timeS.
        internal void Staged(double timeS)
        {
            stageTimes[stages % StageRing] = timeS;
            stages++;
        }

        // The previous frame's length (ms), called once per frame before this frame's apply step: the applied frame's length, then, one
        // frame later, the length of the frame after it.
        // GF-PKG-2 item 2: flags of the frame whose length this is (the frame after an apply keeps them as AfterFlags)
        // GF-PKG-3 item 2: probe = the test DLL marked that frame as its own work; the applied frame's flags were taken at the apply, before
        // the probe could act later in the same frame (k20 #33: "probe" only in the frame after), so the mark is added to them here
        internal void FrameLength(double ms, string flags = "", bool probe = false)
        {
            if (awaitingAfter != null)
            {
                awaitingAfter.AfterMs = ms;
                awaitingAfter.AfterFlags = WithProbe(flags ?? "", probe);
                awaitingAfter = null;
            }
            if (awaitingMs != null)
            {
                awaitingMs.Ms = ms;
                awaitingMs.Flags = WithProbe(awaitingMs.Flags, probe);
                awaitingAfter = awaitingMs;
                awaitingMs = null;
            }
        }

        private static string WithProbe(string flags, bool probe)
        {
            return probe && (" " + flags + " ").IndexOf(" probe ", StringComparison.Ordinal) < 0 ? flags + " probe" : flags;
        }

        // The apply times within [from, to] (Stopwatch seconds), into the list (oldest first).
        internal void TimesBetween(double from, double to, List<double> into)
        {
            foreach (Record r in records)
                if (r.TimeS >= from && r.TimeS <= to) into.Add(r.TimeS);
        }

        // The staging times within [from, to] (Stopwatch seconds), into the list (oldest first; at most the last StageRing).
        internal void StageTimesBetween(double from, double to, List<double> into)
        {
            int n = Math.Min(stages, StageRing);
            for (int k = stages - n; k < stages; k++)
            {
                double t = stageTimes[k % StageRing];
                if (t >= from && t <= to) into.Add(t);
            }
        }

        // The applies within [from, to] (a pose's measuring window) belong to cell, judged against max(FloorMs, ordinaryP99Ms) (NaN: the
        // floor). An apply already attributed keeps its cell. Returns how many were attributed.
        internal int Attribute(double from, double to, string cell, double ordinaryP99Ms)
        {
            double bar = BarOf(ordinaryP99Ms);
            int n = 0;
            foreach (Record r in records)
            {
                if (r.TimeS < from || r.TimeS > to || r.Cell != Outside) continue;
                r.Cell = cell;
                r.BarMs = bar;
                r.BarSource = BarPose;
                n++;
            }
            return n;
        }

        // D-FPS-3: max(1 000 / 48 ms, the pose's ordinary p99); without a p99 the floor
        internal static double BarOf(double ordinaryP99Ms)
        {
            return double.IsNaN(ordinaryP99Ms) ? FloorMs : Math.Max(FloorMs, ordinaryP99Ms);
        }

        internal int OverBar
        {
            get
            {
                int n = 0;
                foreach (Record r in records) if (r.Over) n++;
                return n;
            }
        }

        internal int OutsideCount
        {
            get
            {
                int n = 0;
                foreach (Record r in records) if (r.Cell == Outside) n++;
                return n;
            }
        }

        internal int Unjudged
        {
            get
            {
                int n = 0;
                foreach (Record r in records) if (!r.Judged) n++;
                return n;
            }
        }
    }
}
