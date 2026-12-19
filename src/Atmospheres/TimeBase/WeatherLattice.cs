using System;

namespace ReDefinition.Atmospheres.TimeBase
{
    // G6 THE WEATHER TIME LATTICE IN REFERENCE-EQUIVALENT TIME (DESIGN-GPU-FIELD rev 2 section 7.1, D-GF-10 (a), audit finding 4; engine-free).
    // Before G6 the snapshot lattice (150 s), the raster and keyframe lattice (600 s) and the classes' steps were fixed BODY seconds, so a
    // body rotating slower than Kerbin needed more snapshot slots than the GPU ring holds (Laythe 1 128, Duna ~1 370, Eve ~1 680 of 512)
    // and was refused. Now every step is a fixed REFERENCE-EQUIVALENT duration divided by the body's s_t, rounded to whole body seconds:
    //   pack lattice P = max(1, round(ReferencePackE / s_t)) body s (the snapshot catalogue, RK2 stage times),
    //   raster and keyframe lattice dk_0 = PacksPerKeyframe x P (rasters, class R0 keyframes), class Rn dk_n = 2^n dk_0.
    // ReferencePackE 600 s [CLAUDE] = Kerbin's 150 s x its s_t (3.998) to 0.04 %: Kerbin keeps P = 150 s, dk_0 = 600 s exactly (every
    // Kerbin result and key UT, e.g. 12 445 200, stays on its lattice); Laythe ~368 / 1 472 s, Duna ~454 / 1 816 s, Eve ~561 / 2 244 s.
    // The window (72 h reference) then spans ~432 pack steps on EVERY body, so one slot ring (RdfPackLayout.SlotCount) fits all bodies.
    // One instance per body (SkeletonBody.Lattice); the time service's classes take the bound body's (TimeCore.Lattice).
    internal sealed class WeatherLattice
    {
        internal const double ReferencePackE = 600.0;
        internal const int PacksPerKeyframe = 4;
        // the slowest full class (R3) and the classes R0..R3
        internal const int FullLevels = 4;

        // body seconds per pack step and per R0 keyframe / raster step
        internal readonly double PackSeconds, KeyframeSeconds;

        internal WeatherLattice(double st)
        {
            if (!(st > 0.0) || double.IsInfinity(st)) throw new ArgumentOutOfRangeException("st");
            PackSeconds = Math.Max(1.0, Math.Round(ReferencePackE / st));
            KeyframeSeconds = PacksPerKeyframe * PackSeconds;
        }

        // the lattice of a body whose s_t puts P at Kerbin's 150 s (the classes before a body binds; tests on the home body)
        internal static readonly WeatherLattice Reference = new WeatherLattice(ReferencePackE / 150.0);

        // dk_n, the body seconds between the keyframes class Rn uses
        internal double KeyframeStep(int n)
        {
            if (n < 0 || n >= FullLevels) throw new ArgumentOutOfRangeException("n", "R0..R3 only");
            return KeyframeSeconds * (1 << n);
        }

        // the pack lattice index of a UT on it (rounded) and the raster / R0 keyframe index
        internal long PackIndexOf(double ut) { return (long)Math.Round(ut / PackSeconds); }

        internal long RasterIndexOf(double ut) { return (long)Math.Round(ut / KeyframeSeconds); }

        // a key UT's raster index; refuses a UT off the keyframe lattice (the twins and the GPU read the same rasters)
        internal long KeyIndex(double keyUt)
        {
            long k = RasterIndexOf(keyUt);
            if (k * KeyframeSeconds != keyUt) throw new ArgumentException("the gridded RDF needs a key UT on the " + KeyframeSeconds + " s lattice: " + keyUt, "keyUt");
            return k;
        }

        // a key UT's pack index; refuses a UT off the pack lattice
        internal long CheckedPackIndex(double keyUt)
        {
            long k = PackIndexOf(keyUt);
            if (k * PackSeconds != keyUt) throw new ArgumentException("an RDF keyframe needs a key UT on the " + PackSeconds + " s lattice: " + keyUt, "keyUt");
            return k;
        }

        // the pack index of raster index i
        internal long PackOfRaster(long rasterIndex) { return rasterIndex * PacksPerKeyframe; }
    }
}
