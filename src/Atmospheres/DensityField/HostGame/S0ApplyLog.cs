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
    // window keeps the cell "outside" and the strictest bar, 1 000 / 48 ms. For every apply both frames count (the 2-frame rule): it is
    // over the bar when the applied frame or the frame after it is longer than the bar. Engine-free.
    internal sealed class S0ApplyLog
    {
        // [SRC owner rule D-FPS-8 (2026-12-18, was 48)] the 50 fps floor as a frame time (the bar outside every pose window)
        internal const double FloorMs = 1000.0 / 50.0;
        internal const string Outside = "outside";
        // [CLAUDE] capacity: a k20 applies about 11 changes, one per >= 2 s real; records past the cap are counted (Dropped), not judged
        internal const int MaxRecords = 512;
        // [CLAUDE] staging times kept: 33 per change at the 1 024^2 grid; a ring of 4 096 holds more than any pose's windows
        internal const int StageRing = 4096;

        internal sealed class Record
        {
            internal double TimeS, Ut;
            internal double BeforeMs, CpuMs;
            internal int Frame;
            internal double Ms = double.NaN, AfterMs = double.NaN;
            internal string Cell = Outside;
            internal double BarMs = FloorMs;
            // GF-PKG-2 item 2 (k20 20261219-015237: one apply frame 23.1 ms with its main-thread parts < 1 ms): what else ran in the applied
            // frame and in the frame after it (S0FieldHost.FrameFlags: swap, move, fade, blend, relay, coarse upload, picture, warp)
            internal string Flags = "", AfterFlags = "";

            // both frames measured
            internal bool Judged { get { return !double.IsNaN(Ms) && !double.IsNaN(AfterMs); } }

            // the applied frame or the frame after it longer than the bar (a frame not yet measured is not over)
            internal bool Over { get { return Ms > BarMs || AfterMs > BarMs; } }
        }

        private readonly List<Record> records = new List<Record>();
        private readonly double[] stageTimes = new double[StageRing];
        private int stages;
        private Record awaitingMs, awaitingAfter;

        internal IList<Record> Records { get { return records.AsReadOnly(); } }
        internal int Applies { get; private set; }
        internal int Dropped { get; private set; }
        internal int Stages { get { return stages; } }

        internal void Reset()
        {
            records.Clear();
            stages = 0;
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
        internal void FrameLength(double ms, string flags = "")
        {
            if (awaitingAfter != null)
            {
                awaitingAfter.AfterMs = ms;
                awaitingAfter.AfterFlags = flags ?? "";
                awaitingAfter = null;
            }
            if (awaitingMs != null)
            {
                awaitingMs.Ms = ms;
                awaitingAfter = awaitingMs;
                awaitingMs = null;
            }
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
