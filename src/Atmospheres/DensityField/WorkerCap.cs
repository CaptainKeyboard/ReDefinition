using System;

namespace ReDefinition.Atmospheres
{
    // LOAD PATH (D-GF-105; k20l 221842 vs the host-off baseline k20lb 221550 in the same Space Center window): with the pre-warm the
    // process kept 3.93 cores busy on average (baseline 2.83) and its slow "other" frames 4.71 (baseline 1.33) on a 12-thread machine:
    // our parallel loops and snapshot threads took the cores the game's main and render threads need (below-normal priority did not
    // help: the logical cores are hyper-thread pairs, a worker on the sibling of the main thread's core slows it whatever its priority).
    // THE CAP: the threads our CPU work may use at once while the host pre-warms in a scene the player sees (the Space Center, the
    // editors): the physical cores (logical / 2) less the game's own busy cores there (k20lb: 2.83, rounded up), at least one. In the
    // main menu and in the flight nothing is capped (Unlimited). Read by FieldParallel (the field build's and the terrain chain's loops)
    // and RdfSnapshotWorker (threads past the cap wait).
    internal static class WorkerCap
    {
        // [MEASURED] k20lb 20261221-221550 lp.ksc frames.cores_mean 2.83: the game's own busy cores in the Space Center
        internal const int GameBusyCores = 3;
        internal const int Unlimited = int.MaxValue;

        private static volatile int threads = Unlimited;

        // the threads our CPU work may use now (Unlimited: no cap)
        internal static int Threads { get { return threads; } }

        internal static void Set(int n) { threads = n < 1 ? 1 : n; }

        internal static void Clear() { threads = Unlimited; }

        // the cap for a machine of logicalCores logical cores (two per physical core)
        internal static int For(int logicalCores)
        {
            return Math.Max(1, logicalCores / 2 - GameBusyCores);
        }
    }
}
