using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // GF-BIND THE START SPREAD OVER FRAMES (k20b 20261220-203639: host_tick_part_ms_max step 114.7 ms "Binding -> Running", generator
    // 125.4 ms, chain 49.0 ms - the renderer's bind, the generator's GPU start and the weather chain's targets each in ONE frame).
    // Engine-free: a start is a list of named main-thread steps (a texture upload, a buffer's creation, one chunk of a large upload), run
    // in order over as many frames as the frame budget asks. Each frame runs the first pending step, then a further one while the ms
    // spent in the frame plus that step's estimate stay within the budget. The estimate comes from the step's bytes at MsPerMb (the k20b
    // bind: ~115 MB of textures in 114.7 ms, ~1 ms per MB) plus StepBaseMs. The caller uses the object it starts only once Done (the field
    // host keeps the field unhooked, so no half-bound frame is drawn). GF-BUGS-4 rebind fix: an upload is a divisible step (AddUnits, the
    // texture pieces of StagedUpload): a frame takes as many of its units as fit, so no upload stands above a heavy view's headroom.
    internal sealed class StagedStart
    {
        // [MEASURED-derived] the upload rate from k20b 203639 (step 114.7 ms for the bind's ~115 MB: foot 45, light volumes 2 x 25, billow
        // 9.6, map 4, ...). The frame budget comes from the host (GF-BUGS-4 check F6: the view's headroom, BackgroundGpuPot.StartBudgetMs;
        // the fixed 8 ms is gone)
        internal const double MsPerMb = 1.0, StepBaseMs = 0.05;

        // a step (Run) or a divisible step (RunUnits: Units equal units of UnitMs each, run as a range [first, first + count) per frame; the
        // frame takes as many units as fit its budget, at least one when the step must move on)
        private sealed class Item
        {
            internal string Name, Group;
            internal Action Run;
            internal double EstMs;
            internal Action<int, int> RunUnits;
            internal int Units, UnitsDone;
            internal double UnitMs;
            // GF-BUGS-4 split check F3: true when the step's units have nothing left to do (the target fell back to the one-step texture, or
            // the texture came from the session cache): the step ends at once, no frame waits on no-op units
            internal Func<bool> Skip;
        }

        private readonly List<Item> items = new List<Item>();
        private int next;
        // the clock in ms (tests inject one; default the stopwatch)
        internal Func<double> NowMs = DefaultNow;
        // GF-BUGS-4 split check F5: the divisible steps' cost model, learned from their measured ms (tests inject their own)
        internal UploadCostModel Costs = UploadCostModel.Shared;

        private static readonly System.Diagnostics.Stopwatch Watch = System.Diagnostics.Stopwatch.StartNew();
        private static double DefaultNow() { return Watch.Elapsed.TotalMilliseconds; }

        internal int Count { get { return items.Count; } }
        internal int Next { get { return next; } }
        internal bool Done { get { return next >= items.Count; } }
        // the frames that ran at least one step
        internal int Frames { get; private set; }
        // GF-BUGS-4 split check F1: every run (a whole step, a range of units, a skipped step) counts once; unlike Next it moves inside a
        // divisible step, so the host sees that a start ran this tick while an upload is still part done
        internal long Progress { get; private set; }

        internal static double EstimateMs(double mb) { return StepBaseMs + Math.Max(0.0, mb) * MsPerMb; }

        // a step; mb: the bytes it creates or uploads (MB), its estimate
        internal void Add(string name, Action run, double mb = 0.0)
        {
            if (run == null) throw new ArgumentNullException("run");
            items.Add(new Item { Name = name, Run = run, EstMs = EstimateMs(mb) });
        }

        // GF-BUGS-4 rebind fix: a divisible step of `units` units of unitMb each (an upload in pieces: StagedUpload); run(first, count) does
        // units [first, first + count). A frame runs as many units as its budget holds (Costs: fixed + count x per unit, at first StepBaseMs +
        // count x unitMb x MsPerMb, then learned from the measured runs), at least one
        // when the start must move on; each frame's range is one row of the step's group. No units: nothing is added.
        // skip (may be null): asked when the step comes up and before each further range; true ends the step at once (split check F3)
        internal void AddUnits(string name, int units, double unitMb, Action<int, int> run, Func<bool> skip = null)
        {
            if (run == null) throw new ArgumentNullException("run");
            if (units <= 0) return;
            items.Add(new Item
            {
                Name = name, Group = StartLog.GroupOf(name), RunUnits = run, Units = units, UnitMs = Math.Max(0.0, unitMb) * MsPerMb,
                EstMs = EstimateMs(units * Math.Max(0.0, unitMb)), Skip = skip,
            });
        }

        // the units of a divisible step that fit `room` ms (StepBaseMs once, then UnitMs each), at most left
        internal static int UnitsThatFit(double room, double unitMs, int left)
        {
            return UnitsThatFit(room, StepBaseMs, unitMs, left);
        }

        // the units that fit `room` ms at fixedMs once per run plus unitMs each, at most left
        internal static int UnitsThatFit(double room, double fixedMs, double unitMs, int left)
        {
            double r = room - fixedMs;
            if (r <= 0.0) return 0;
            if (unitMs <= 0.0 || double.IsInfinity(r) || r / unitMs >= left) return left;
            return Math.Min(left, (int)Math.Floor(r / unitMs + 1e-9));
        }

        // Runs this frame's steps within budgetMs (the first pending step always when firstAlways: the start always moves on; false - another
        // start already ran a step this tick, GF-BUGS-4 check F8 - a step runs only when its estimate fits). Records each step's ms in log
        // (may be null). Returns the ms spent (0 when nothing ran). A step that throws stops the start there (the exception reaches the
        // caller; the step stays pending). A divisible step's runs feed Costs (fixed + per unit, split check F5) when observe is set (split
        // check rev 2 R5: RunAll's whole-level runs - the player, the capture replay - are no evidence for the game's frame runs).
        internal double RunFrame(double budgetMs, StartLog log, bool firstAlways = true, bool observe = true)
        {
            if (Done) return 0.0;
            double t0 = NowMs(), spent = 0.0;
            bool first = firstAlways, ran = false;
            while (!Done)
            {
                Item it = items[next];
                int count = 0;
                if (it.RunUnits != null)
                {
                    if (it.Skip != null && it.Skip())
                    {
                        // split check F3: nothing left to upload; the step ends without a run (no ms, the frame's first run stays owed)
                        next++;
                        Progress++;
                        continue;
                    }
                    double f, u;
                    Costs.Estimate(it.Group, it.UnitMs, out f, out u);
                    count = UnitsThatFit(budgetMs - spent, f, u, it.Units - it.UnitsDone);
                    if (count < 1)
                    {
                        if (!first) break;
                        count = 1;
                    }
                }
                else if (!first && spent + it.EstMs > budgetMs) break;
                double s0 = NowMs();
                if (it.RunUnits != null)
                {
                    it.RunUnits(it.UnitsDone, count);
                    it.UnitsDone += count;
                    if (it.UnitsDone >= it.Units) next++;
                }
                else
                {
                    it.Run();
                    next++;
                }
                double ms = NowMs() - s0;
                if (it.RunUnits != null && observe) Costs.Observe(it.Group, it.UnitMs, count, ms);
                Progress++;
                ran = true;
                if (log != null) log.Record(it.Name, ms);
                spent = NowMs() - t0;
                first = false;
            }
            if (!ran) return 0.0;
            Frames++;
            if (log != null) log.Frame(spent);
            return spent;
        }

        // One start's frame inside a host tick shared by several starts (S0FieldHost.RunStart): the tick's first start always moves on, a
        // further one runs only within the budget (GF-BUGS-4 check F8). GF-BUGS-4 split check F1: whether this start ran is judged by
        // Progress, which moves inside a divisible step too (Next did not, so a further start took its first step regardless of the budget).
        internal static double RunInTick(StagedStart s, double budgetMs, StartLog log, ref bool startRanThisTick)
        {
            if (startRanThisTick && budgetMs <= 0.0) return 0.0;
            long before = s.Progress;
            double spent = s.RunFrame(budgetMs, log, !startRanThisTick);
            if (s.Progress != before) startRanThisTick = true;
            return spent;
        }

        // runs every step now (the synchronous path: the player's scenes, the capture replay, tests); its runs do not feed Costs (R5)
        internal void RunAll()
        {
            while (!Done) RunFrame(double.PositiveInfinity, null, true, false);
        }
    }

    // GF-BUGS-4 SPLIT CHECK F5 - THE MEASURED COST OF AN UPLOAD RUN (engine-free). A divisible step's frame run costs a fixed part (the
    // staging copy's set-up: CopyTexture call, Apply, before L3 also the native texture's create and release) plus a part per 64 KiB unit;
    // the static estimate (StepBaseMs + MsPerMb x MB) knew neither. Per step group a decaying least-squares fit of the measured run ms on the
    // unit count gives fixed and per-unit ms; with too few runs (MinRuns) or too little spread in the counts the per-unit ms stays at its
    // static value and the fixed part takes the measured rest. Bounded: per unit within [UnitFactorMin, UnitFactorMax] x the static value,
    // fixed within [0, FixedMsMax]; a single run counts at most OutlierFactor x its estimate (a GC pause or a hitch does not move the model).
    // Main-thread ms only (the GPU's copy time is not seen here).
    internal sealed class UploadCostModel
    {
        // [CLAUDE] bounds and memory of the fit: per unit 1 to 4 x the k20b rate (1 ms per MB), at most 1 ms fixed per run, a run's weight
        // halves after ~35 runs, at least 8 runs before the fit is used, a run above 4 x its estimate is cut there. Split check rev 2 R4: the
        // floor is 1.0 x static (learn upward only) - the model sees main-thread ms only, not the render thread's driver upload or the GPU
        // copy; lowering it is a lever to measure first (k20b frame-ms rows at the heaviest pose staying within h with the learned rate).
        internal const double UnitFactorMin = 1.0, UnitFactorMax = 4.0, FixedMsMax = 1.0, Decay = 0.98, OutlierFactor = 4.0;
        internal const int MinRuns = 8;

        // the game's model (StagedStart's default); tests make their own
        internal static readonly UploadCostModel Shared = new UploadCostModel();

        private sealed class Fit
        {
            internal double W, Sn, Sm, Snn, Snm;
            internal int Runs;
        }

        private readonly Dictionary<string, Fit> fits = new Dictionary<string, Fit>();

        // the fixed and per-unit ms of a run of the group (unitMs0: the step's static per-unit ms)
        internal void Estimate(string group, double unitMs0, out double fixedMs, out double unitMs)
        {
            fixedMs = StagedStart.StepBaseMs;
            unitMs = unitMs0;
            Fit q;
            if (group == null || !fits.TryGetValue(group, out q) || q.Runs < MinRuns || q.W <= 0.0) return;
            double nBar = q.Sn / q.W, mBar = q.Sm / q.W;
            double var = q.Snn / q.W - nBar * nBar;
            double u = unitMs0;
            // counts spread over at least ~1 unit: the slope is the per-unit ms
            if (var > 0.25) u = (q.Snm / q.W - nBar * mBar) / var;
            double lo = UnitFactorMin * unitMs0, hi = UnitFactorMax * unitMs0;
            unitMs = Math.Min(hi, Math.Max(lo, u));
            fixedMs = Math.Min(FixedMsMax, Math.Max(0.0, mBar - unitMs * nBar));
        }

        // a measured run of n units in ms
        internal void Observe(string group, double unitMs0, int n, double ms)
        {
            if (group == null || n < 1 || double.IsNaN(ms) || ms < 0.0) return;
            double f, u;
            Estimate(group, unitMs0, out f, out u);
            double est = f + u * n;
            ms = Math.Min(ms, OutlierFactor * Math.Max(est, StagedStart.StepBaseMs));
            Fit q;
            if (!fits.TryGetValue(group, out q))
            {
                q = new Fit();
                fits.Add(group, q);
            }
            q.W = q.W * Decay + 1.0;
            q.Sn = q.Sn * Decay + n;
            q.Sm = q.Sm * Decay + ms;
            q.Snn = q.Snn * Decay + (double)n * n;
            q.Snm = q.Snm * Decay + n * ms;
            q.Runs++;
        }

        internal int Runs(string group)
        {
            Fit q;
            return fits.TryGetValue(group, out q) ? q.Runs : 0;
        }
    }

    // The steps' ms by group (the step name up to '#': "renderer.foot#3" counts in "renderer.foot"): the longest step, the sum and the
    // steps; and the longest start frame (all of a frame's steps) and the start frames. The host's probe rows (S0Probe host_tick_start_*).
    internal sealed class StartLog
    {
        internal sealed class Group
        {
            internal double MaxMs, SumMs;
            internal int Steps;
        }

        private readonly Dictionary<string, Group> groups = new Dictionary<string, Group>();
        private readonly List<string> order = new List<string>();
        internal double FrameMaxMs { get; private set; }
        internal int Frames { get; private set; }
        // the start frame of the frame being recorded (summed over several starts in one host tick: FrameSpanMs)
        private double frameAcc;
        internal double FrameSpanMaxMs { get; private set; }

        internal static string GroupOf(string name)
        {
            int i = name.IndexOf('#');
            return i < 0 ? name : name.Substring(0, i);
        }

        internal void Record(string name, double ms)
        {
            string g = GroupOf(name);
            Group r;
            if (!groups.TryGetValue(g, out r))
            {
                r = new Group();
                groups.Add(g, r);
                order.Add(g);
            }
            r.MaxMs = Math.Max(r.MaxMs, ms);
            r.SumMs += ms;
            r.Steps++;
        }

        internal void Frame(double ms)
        {
            FrameMaxMs = Math.Max(FrameMaxMs, ms);
            Frames++;
            frameAcc += ms;
        }

        // the host tick ends: the start ms of all starts in it
        internal void EndTick()
        {
            FrameSpanMaxMs = Math.Max(FrameSpanMaxMs, frameAcc);
            frameAcc = 0.0;
        }

        internal IList<string> Groups { get { return order; } }
        internal Group Of(string group) { return groups[group]; }
    }
}
