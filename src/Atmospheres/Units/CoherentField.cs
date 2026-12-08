using System;

namespace ReDefinition.Atmospheres
{
    // A 2D RANDOM FIELD WITHOUT SEAMS (AKTUELLER-PLAN H2, L4): the value at a place in metres is the same whichever region asks for it, and it
    // does not repeat. A sum of octaves of gradient noise on hashed lattices, the octaves' amplitudes set so that the variance per octave
    // follows the amplitude spectrum k^(-slope / 2) of the FFT fields it replaces (SpectralNoise.Make2: per octave a factor 2^((2 - slope) / 2)
    // in amplitude), from the longest wave to two cells; x is stretched by Stretch (drawn out along the wind); the sum is scaled to unit
    // variance by the octaves' known variances (gradient noise of unit amplitude: 0.0466, measured by CoherentFieldTests).
    internal sealed class CoherentField
    {
        internal readonly ulong Seed;
        internal readonly double Slope, Longest, Shortest, Stretch;
        private readonly double[] amp, wave;
        internal const double NoiseVariance = 0.0466;   // var of one octave of Gradient() over the plane (CoherentFieldTests measures it: 0.0466)

        internal CoherentField(ulong seed, double slope, double longestM, double shortestM, double stretch = 1.0)
        {
            Seed = seed; Slope = slope; Longest = longestM; Shortest = shortestM; Stretch = stretch;
            int n = Math.Max(1, (int)Math.Floor(Math.Log(longestM / shortestM, 2)) + 1);
            amp = new double[n]; wave = new double[n];
            double f = Math.Pow(2.0, (2.0 - slope) / 2.0), a = 1.0, v = 0.0;
            for (int o = 0; o < n; o++) { wave[o] = longestM / Math.Pow(2, o); amp[o] = a; v += a * a * NoiseVariance; a *= f; }
            double k = 1.0 / Math.Sqrt(v);
            for (int o = 0; o < n; o++) amp[o] *= k;
        }

        internal double At(double x, double y)
        {
            double s = 0;
            for (int o = 0; o < amp.Length; o++) s += amp[o] * Gradient(x / (wave[o] * Stretch), y / wave[o], UnitRandom.Hash(Seed, 0x60D, o));
            return s;
        }

        // Perlin's gradient noise on the unit lattice, the gradients drawn by a hash of the lattice point.
        internal static double Gradient(double x, double y, ulong seed)
        {
            long xi = (long)Math.Floor(x), yi = (long)Math.Floor(y);
            double fx = x - xi, fy = y - yi;
            double u = fx * fx * fx * (fx * (fx * 6 - 15) + 10), v = fy * fy * fy * (fy * (fy * 6 - 15) + 10);
            double n00 = Dot(seed, xi, yi, fx, fy), n10 = Dot(seed, xi + 1, yi, fx - 1, fy);
            double n01 = Dot(seed, xi, yi + 1, fx, fy - 1), n11 = Dot(seed, xi + 1, yi + 1, fx - 1, fy - 1);
            return (n00 + u * (n10 - n00)) + v * ((n01 + u * (n11 - n01)) - (n00 + u * (n10 - n00)));
        }

        private static double Dot(ulong seed, long i, long j, double dx, double dy)
        {
            double a = (UnitRandom.Hash(seed, i, j) >> 11) * (2.0 * Math.PI / 9007199254740992.0);
            return Math.Cos(a) * dx + Math.Sin(a) * dy;
        }
    }
}
