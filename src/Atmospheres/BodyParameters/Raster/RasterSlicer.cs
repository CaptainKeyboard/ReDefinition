using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE TIME-BOXED QUERY LOOP of the raster build and the fingerprint (D9-WP2 P-3: "main thread, main menu in 4 ms slices"; the 1 ms slices
    // of a build that continues in the next scene; WP2-REST 4 step 2 "a time-boxed loop per frame, Stopwatch checked every 16 calls").
    // Engine-free: the caller gives the query of item k (the game: the PQS height at the texel centre) and a clock in milliseconds.
    // A SLICE NEVER PLANS PAST ITS BUDGET: before each block it asks how many calls still fit at the mean cost per call measured so far
    // (all calls of this loop); a block has at most BlockCalls calls, and a slice makes at least one call (so a call costlier than the
    // budget still progresses, one call per frame). With a steady cost per call the work of a slice stays within the budget (counted by
    // calls x cost, RasterSlicerTests); a single slow call can overrun it by that call.
    internal sealed class RasterSlicer
    {
        internal const int BlockCalls = 16;

        private readonly int total;
        private readonly Func<int, double> query;
        private readonly Action<int, double> store;
        private readonly Func<double> clockMs;
        private int next;

        // Totals over every slice so far.
        internal int Done { get { return next; } }
        internal int Total { get { return total; } }
        internal bool Complete { get { return next >= total; } }
        internal int Slices { get; private set; }
        internal double WorkMs { get; private set; }
        internal double MaxSliceMs { get; private set; }

        internal RasterSlicer(int total, Func<int, double> query, Action<int, double> store, Func<double> clockMs)
        {
            if (total < 0) throw new ArgumentOutOfRangeException("total");
            if (query == null) throw new ArgumentNullException("query");
            if (store == null) throw new ArgumentNullException("store");
            if (clockMs == null) throw new ArgumentNullException("clockMs");
            this.total = total;
            this.query = query;
            this.store = store;
            this.clockMs = clockMs;
        }

        // The mean cost of one call so far (ms; 0 before the first call).
        internal double MeanCallMs
        {
            get { return next > 0 ? WorkMs / next : 0.0; }
        }

        // One slice of at most budgetMs: returns the calls it made.
        internal int Run(double budgetMs)
        {
            if (Complete) return 0;
            double start = clockMs();
            int calls = 0;
            while (next < total)
            {
                double elapsed = clockMs() - start;
                // the mean over the earlier slices and this one's calls so far
                double mean = next > 0 || calls > 0 ? (WorkMs + elapsed) / next : 0.0;
                // before the first call the cost is unknown: one call measures it
                int block = 1;
                if (mean > 0.0)
                {
                    double fit = Math.Floor((budgetMs - elapsed) / mean);
                    block = fit >= BlockCalls ? BlockCalls : (int)Math.Max(0.0, fit);
                }
                else if (next > 0)
                {
                    // calls that cost nothing on the clock
                    block = BlockCalls;
                }
                if (block < 1)
                {
                    if (calls > 0) break;
                    block = 1;
                }
                int end = Math.Min(total, next + block);
                for (; next < end; next++, calls++)
                    store(next, query(next));
            }
            double ms = clockMs() - start;
            WorkMs += ms;
            Slices++;
            if (ms > MaxSliceMs) MaxSliceMs = ms;
            return calls;
        }
    }
}
