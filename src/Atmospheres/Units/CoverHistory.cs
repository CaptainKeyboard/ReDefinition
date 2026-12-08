using System;

namespace ReDefinition.Atmospheres
{
    // THE AMOUNT'S TIME MEAN (AKTUELLER-PLAN B2.1; PRUEFPROTOKOLL 702): the mean of the existing generator's calibrated cover over the last
    // twelve days, taken as 49 maps a quarter of a day apart (as offline; an exponential mean of 6 days differs by 0.06 rms, 769). The maps
    // are held as bytes (6.4 MB at 512 x 256) with a running sum; a slot that is missing (a new game, after a load) is left out of the mean
    // until the generator has rendered that past time. Not saved: rebuilt from the generator's own past (seeds + time).
    internal sealed class CoverHistory
    {
        internal const int Slots = 49;
        internal readonly int Width, Height;
        internal readonly double SlotSeconds;
        private readonly byte[][] maps = new byte[Slots][];
        private readonly long[] slotOf = new long[Slots];
        private readonly int[] sum;
        private int filled;

        internal CoverHistory(int width, int height, double daySeconds)
        {
            Width = width; Height = height; SlotSeconds = daySeconds / 4.0;
            sum = new int[width * height];
            for (int i = 0; i < Slots; i++) slotOf[i] = long.MinValue;
        }

        internal long SlotAt(double ut) => (long)Math.Floor(ut / SlotSeconds);

        // The slots the mean at time ut is made of: SlotAt(ut) - 48 .. SlotAt(ut).
        internal bool Has(long slot) => slotOf[Mod(slot)] == slot;

        internal int Filled => filled;

        // Puts the cover (0..1) of one slot in; a newer slot replaces the one 49 slots older in its place.
        internal void Put(long slot, float[] cover)
        {
            int s = Mod(slot);
            byte[] m = maps[s] ?? (maps[s] = new byte[Width * Height]);
            if (slotOf[s] != long.MinValue) { for (int i = 0; i < sum.Length; i++) sum[i] -= m[i]; filled--; }
            for (int i = 0; i < sum.Length; i++)
            {
                float c = cover[i];
                int b = c <= 0f ? 0 : (c >= 1f ? 255 : (int)(c * 255f + 0.5f));
                m[i] = (byte)b; sum[i] += b;
            }
            slotOf[s] = slot; filled++;
        }

        // The mean over the slots held (0 where none is).
        internal void Mean(float[] output)
        {
            float k = filled > 0 ? 1f / (255f * filled) : 0f;
            for (int i = 0; i < sum.Length; i++) output[i] = sum[i] * k;
        }

        private static int Mod(long slot) { long m = slot % Slots; return (int)(m < 0 ? m + Slots : m); }
    }
}
