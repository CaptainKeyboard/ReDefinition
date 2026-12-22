using System;
using System.Threading;
using System.Threading.Tasks;

namespace ReDefinition.Atmospheres.DensityField
{
    // The bakes' parallel loop (FootprintField, BillowVolume). In the game (S0 P07 review N5) the S0 field host builds the field while the
    // game runs: then every pool thread of the loop runs at below-normal priority and the loop leaves one core free, so the bake does not
    // compete with the game's main and render work (R27 / R38). The iterations are independent, so the results are the same bits either way.
    // The switch is a PRIVATE static: FieldTables' key leaves private non-constant fields out, so it never changes the tables' key.
    internal static class FieldParallel
    {
        private static volatile bool background;

        internal static void SetBackground(bool on)
        {
            background = on;
        }

        internal static void For(int from, int to, Action<int> body)
        {
            // LOAD PATH: the pre-warm's cap in a scene the player sees (WorkerCap; the terrain chain's loops run after the build too)
            int cap = WorkerCap.Threads;
            if (!background && cap == WorkerCap.Unlimited)
            {
                Parallel.For(from, to, body);
                return;
            }
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(cap, Environment.ProcessorCount - 1)) };
            Parallel.For(from, to, options,
                () =>
                {
                    ThreadPriority before = Thread.CurrentThread.Priority;
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    return before;
                },
                (i, state, before) =>
                {
                    body(i);
                    return before;
                },
                before => Thread.CurrentThread.Priority = before);
        }
    }
}
