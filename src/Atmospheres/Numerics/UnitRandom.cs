using System;

namespace ReDefinition.Atmospheres
{
    // The random numbers of the cloud units (AKTUELLER-PLAN G0 b): a SplitMix64 stream started from a hash of integers, so that a unit,
    // a tile or a region draws the same numbers on every machine and on the CPU and the GPU alike (requirement 18).
    internal struct UnitRandom
    {
        private ulong state;

        internal UnitRandom(ulong seed) { state = seed; }

        // A stream for a key of up to four integers under a seed (a tile's indices, a kind, a unit's number).
        internal static UnitRandom For(ulong seed, long a, long b = 0, long c = 0, long d = 0) => new UnitRandom(Hash(seed, a, b, c, d));

        internal static ulong Hash(ulong seed, long a, long b = 0, long c = 0, long d = 0)
        {
            unchecked
            {
                ulong h = seed ^ 0x9E3779B97F4A7C15UL;
                h = Mix(h ^ (ulong)a);
                h = Mix(h ^ (ulong)b);
                h = Mix(h ^ (ulong)c);
                h = Mix(h ^ (ulong)d);
                return h;
            }
        }

        private static ulong Mix(ulong z)
        {
            unchecked
            {
                z += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        // Uniform in [0, 1).
        internal double Next()
        {
            unchecked
            {
                state += 0x9E3779B97F4A7C15UL;
                ulong z = state;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
                return (z >> 11) * (1.0 / 9007199254740992.0);
            }
        }

        internal double Uniform(double lo, double hi) => lo + (hi - lo) * Next();

        // An integer in [lo, hiExclusive).
        internal int Integer(int lo, int hiExclusive) => lo + (int)(Next() * (hiExclusive - lo));

        // A standard normal draw (Box-Muller, one of the pair).
        internal double Normal()
        {
            double u = 1.0 - Next();
            return Math.Sqrt(-2.0 * Math.Log(u)) * Math.Cos(2.0 * Math.PI * Next());
        }

        internal double Normal(double mean, double sd) => mean + sd * Normal();

        // A Poisson count (inversion for small means, a rounded normal for large ones).
        internal int Poisson(double mean)
        {
            if (!(mean > 0.0)) return 0;
            if (mean > 60.0) return Math.Max(0, (int)Math.Round(mean + Math.Sqrt(mean) * Normal()));
            double l = Math.Exp(-mean), p = 1.0; int k = 0;
            do { k++; p *= Next(); } while (p > l);
            return k - 1;
        }
    }
}
