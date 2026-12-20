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
    // host keeps the field unhooked, so no half-bound frame is drawn).
    internal sealed class StagedStart
    {
        // [MEASURED-derived] the upload rate from k20b 203639 (step 114.7 ms for the bind's ~115 MB: foot 45, light volumes 2 x 25, billow
        // 9.6, map 4, ...). The frame budget comes from the host (GF-BUGS-4 check F6: the view's headroom, BackgroundGpuPot.StartBudgetMs;
        // the fixed 8 ms is gone)
        internal const double MsPerMb = 1.0, StepBaseMs = 0.05;

        private struct Item
        {
            internal string Name;
            internal Action Run;
            internal double EstMs;
        }

        private readonly List<Item> items = new List<Item>();
        private int next;
        // the clock in ms (tests inject one; default the stopwatch)
        internal Func<double> NowMs = DefaultNow;

        private static readonly System.Diagnostics.Stopwatch Watch = System.Diagnostics.Stopwatch.StartNew();
        private static double DefaultNow() { return Watch.Elapsed.TotalMilliseconds; }

        internal int Count { get { return items.Count; } }
        internal int Next { get { return next; } }
        internal bool Done { get { return next >= items.Count; } }
        // the frames that ran at least one step
        internal int Frames { get; private set; }

        internal static double EstimateMs(double mb) { return StepBaseMs + Math.Max(0.0, mb) * MsPerMb; }

        // a step; mb: the bytes it creates or uploads (MB), its estimate
        internal void Add(string name, Action run, double mb = 0.0)
        {
            if (run == null) throw new ArgumentNullException("run");
            items.Add(new Item { Name = name, Run = run, EstMs = EstimateMs(mb) });
        }

        // Runs this frame's steps within budgetMs (the first pending step always when firstAlways: the start always moves on; false - another
        // start already ran a step this tick, GF-BUGS-4 check F8 - a step runs only when its estimate fits). Records each step's ms in log
        // (may be null). Returns the ms spent. A step that throws stops the start there (the exception reaches the caller; the step stays
        // pending).
        internal double RunFrame(double budgetMs, StartLog log, bool firstAlways = true)
        {
            if (Done) return 0.0;
            double t0 = NowMs(), spent = 0.0;
            bool first = firstAlways;
            if (!first && items[next].EstMs > budgetMs) return 0.0;
            while (!Done && (first || spent + items[next].EstMs <= budgetMs))
            {
                Item it = items[next];
                double s0 = NowMs();
                it.Run();
                next++;
                double ms = NowMs() - s0;
                if (log != null) log.Record(it.Name, ms);
                spent = NowMs() - t0;
                first = false;
            }
            Frames++;
            if (log != null) log.Frame(spent);
            return spent;
        }

        // runs every step now (the synchronous path: the player's scenes, tests)
        internal void RunAll()
        {
            while (!Done) RunFrame(double.PositiveInfinity, null);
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
