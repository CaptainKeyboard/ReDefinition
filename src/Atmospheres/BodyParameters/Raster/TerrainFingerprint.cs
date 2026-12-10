using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE PQS FINGERPRINT (D9-WP2 P-3; WP2-REST 4 step 3: "PQS fingerprint: 1 024 fixed points queried on the main thread"). The terrain
    // heights at 1 024 fixed points of a body; their bits decide whether the disk cache of the body's raster is still the game's terrain
    // (a terrain mod, a game update or a changed PQS gives other bits). Engine-free; the game asks the PQS at Point(k).
    // The points: a Fibonacci lattice (equal-area spiral), latitude asin(1 - 2 (k + 0.5) / 1024), longitude k x the golden angle
    // wrapped to [-180, 180).
    internal static class TerrainFingerprint
    {
        internal const int Count = 1024;
        // Bumped when the points or the hash change (enters the cache key through Hash).
        internal const int Version = 1;

        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        // The golden angle in degrees, 180 (3 - sqrt 5).
        private static readonly double GoldenAngleDeg = 180.0 * (3.0 - Math.Sqrt(5.0));

        internal static void Point(int k, out double latDeg, out double lonDeg)
        {
            if (k < 0 || k >= Count)
                throw new ArgumentOutOfRangeException("k");
            latDeg = Math.Asin(1.0 - 2.0 * (k + 0.5) / Count) * 180.0 / Math.PI;
            double lon = (k * GoldenAngleDeg) % 360.0;
            lonDeg = lon >= 180.0 ? lon - 360.0 : lon;
        }

        // FNV-1a 64 over the version and the heights' IEEE bits (little-endian): bit-exact, no tolerance.
        internal static ulong Hash(double[] heights)
        {
            if (heights == null || heights.Length != Count)
                throw new ArgumentException("a fingerprint has " + Count + " heights", "heights");
            ulong h = FnvOffset;
            h = Bytes(h, Version, 4);
            foreach (double v in heights)
                h = Bytes(h, (ulong)BitConverter.DoubleToInt64Bits(v), 8);
            return h;
        }

        // How many of the heights differ in their bits (the "0 mismatches" of S0-PLAN P11's done-criterion); Count when either is missing.
        internal static int Mismatches(double[] a, double[] b)
        {
            if (a == null || b == null || a.Length != Count || b.Length != Count)
                return Count;
            int n = 0;
            for (int i = 0; i < Count; i++)
                if (BitConverter.DoubleToInt64Bits(a[i]) != BitConverter.DoubleToInt64Bits(b[i]))
                    n++;
            return n;
        }

        private static ulong Bytes(ulong h, ulong value, int count)
        {
            for (int i = 0; i < count; i++)
                h = (h ^ (byte)(value >> (8 * i))) * FnvPrime;
            return h;
        }
    }
}
