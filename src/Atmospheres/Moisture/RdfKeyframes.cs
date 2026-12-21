using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Atmospheres.Moisture
{
    internal enum RdfKeyState
    {
        Empty = 0,
        Building,
        Ready,
    }

    // ONE SLICE OF KEYFRAME WORK for the host this frame: keyframe buffer Buffer, its lattice UT, texels [First, First + Count).
    internal struct RdfSliceWork
    {
        internal bool Any;
        internal int Buffer;
        internal double KeyUt;
        internal int Slice, First, Count;
    }

    // THE KEYFRAME PLAN (engine-free; S0-PLAN P19 "keyframes on the 600 s lattice split over frames"; P2-v4 I1 time contract; P10-v4 O1-O3).
    // - Keyframes ONLY at t_k = k x dk_0 game time (G6: the body's WeatherLattice, Kerbin 600 s); class Rn holds the bracket of level n
    //   (dk_n = dk_0 x 2^n)
    //   around I12's WeatherUt: t_a = floor(WeatherUt / dk_n) dk_n and t_a + dk_n, and builds t_a + 2 dk_n ahead. A keyframe is keyed by its
    //   UT only, so a class-Rn keyframe IS the base keyframe at that lattice UT (P10 O1) and a change among R0..R3 keeps what is built.
    // - A keyframe is built in Slices slices of contiguous texels, one slice per frame (P2 4.1 / T2: ~4 ms split over >= 10 frames, <= 0.5 ms
    //   any frame; Slices 16 [CLAUDE], lever L-F2-5 raises it); it is READY only when every slice is done; no partial keyframe is ever read.
    // - W (warp tier, P21) builds nothing here unless I12 names a slower PrefetchClass (P10 2.2 "W -> Rn: the bracketing keyframes are
    //   built as soon as FilteredRate's target drops"). A cut (I12 Cut != None) drops everything in Update(t); the generator keeps its
    //   keyframes across a cut that changes no content and leaves the bracket local (KeepsAcrossCut, Update(t, true): LOAD PATH, D-GF-105).
    // - Buffers: Held = 3 (the bracket plus one ahead); a buffer is reused for a needed UT once its keyframe is outside the needed set.
    internal sealed class RdfKeyframePlan
    {
        internal const int Held = 3;
        internal const int DefaultSlices = 16;
        internal readonly int Slices, Texels;
        private readonly double[] ut = new double[Held];
        private readonly RdfKeyState[] state = new RdfKeyState[Held];
        private readonly int[] done = new int[Held];
        // the three needed UTs (P20 / P19-FINAL-CHECK 4d: a field, not a per-call allocation; the plan runs per frame once wired)
        private readonly double[] need = new double[3];
        private int level = -1;

        // G6: the body's lattice (keyframe steps per class, the pack index of a key UT)
        internal readonly WeatherLattice Lattice;

        internal RdfKeyframePlan(WeatherLattice lattice, int texels = L0Cube.Count, int slices = DefaultSlices)
        {
            if (lattice == null) throw new ArgumentNullException("lattice");
            Lattice = lattice;
            if (slices < 1 || texels < slices) throw new ArgumentOutOfRangeException("slices");
            Slices = slices;
            Texels = texels;
            Reset();
        }

        internal void Reset()
        {
            for (int b = 0; b < Held; b++)
            {
                ut[b] = double.NaN;
                state[b] = RdfKeyState.Empty;
                done[b] = 0;
            }
            if (lastNeed != null) lastNeed[0] = lastNeed[1] = lastNeed[2] = double.NaN;
        }

        // the snapshot-lattice index of a keyframe UT (the body's pack steps)
        internal long LatticeOf(double keyUt) { return Lattice.PackIndexOf(keyUt); }

        internal RdfKeyState State(int buffer) { return state[buffer]; }
        internal double KeyUt(int buffer) { return ut[buffer]; }
        internal int Level { get { return level; } }

        // the slice's texel range
        internal void SliceRange(int slice, out int first, out int count)
        {
            first = (int)((long)Texels * slice / Slices);
            int end = (int)((long)Texels * (slice + 1) / Slices);
            count = end - first;
        }

        // the lattice level a time record asks for (-1: none, the warp tier)
        internal static int LevelOf(TimeRecord t)
        {
            if (t.RateClass != RateClass.W) return (int)t.RateClass;
            return t.PrefetchClass != RateClass.W ? (int)t.PrefetchClass : -1;
        }

        // the three UTs level n needs at weatherUt, in build order
        internal void Needed(double weatherUt, int n, double[] into)
        {
            double dk = Lattice.KeyframeStep(n);
            double a = Math.Floor(weatherUt / dk) * dk;
            into[0] = a;
            into[1] = a + dk;
            into[2] = a + 2.0 * dk;
        }

        private int Find(double u)
        {
            for (int b = 0; b < Held; b++)
                if (state[b] != RdfKeyState.Empty && ut[b] == u) return b;
            return -1;
        }

        // LOAD PATH (D-GF-105; LOAD-PATH-DESIGN 1, deviation V3 from "a cut drops everything"): a keyframe is a pure function of its lattice UT
        // and the body's content (seed, definition, source), so a cut that keeps the content keeps what is built when the new UT's bracket
        // starts at a UT the plan already needed before the cut (the same window or a forward slide inside it, as between ordinary frames:
        // nothing in progress is orphaned). A content cut, a level change (W included) or a bracket elsewhere drops everything as before.
        // The scene switch KSC -> flight (a SceneLoaded cut, UT continuous) therefore keeps the keyframes the KSC pre-warm built.
        internal bool KeepsAcrossCut(TimeRecord t)
        {
            if (t.Cut == CutReason.None) return true;
            // check F3: a content change raised with a more specific reason (a load that also changes the seed) is its own flag
            if (t.ContentChanged || ChangesContent(t.Cut)) return false;
            int n = LevelOf(t);
            if (n < 0 || n != level || double.IsNaN(lastNeed[0])) return false;
            double dk = Lattice.KeyframeStep(n);
            double a = Math.Floor(t.WeatherUt / dk) * dk;
            return a == lastNeed[0] || a == lastNeed[1] || a == lastNeed[2];
        }

        // the cuts whose reason changes the keyframes' content (the rest move the UT only)
        internal static bool ChangesContent(CutReason r)
        {
            return r == CutReason.SeedChanged || r == CutReason.DefinitionChanged || r == CutReason.SourceChanged;
        }

        // the needed UTs of the last Update (NaN before; KeepsAcrossCut's reference)
        private readonly double[] lastNeed = { double.NaN, double.NaN, double.NaN };

        // Per frame: takes I12 and returns at most one slice of work (Any false: nothing to do).
        internal RdfSliceWork Update(TimeRecord t)
        {
            return Update(t, false);
        }

        // keepAcrossCut: the caller found KeepsAcrossCut true (the plan is not reset at the record's cut)
        internal RdfSliceWork Update(TimeRecord t, bool keepAcrossCut)
        {
            var w = new RdfSliceWork();
            if (t.Cut != CutReason.None && !keepAcrossCut) Reset();
            int n = LevelOf(t);
            level = n;
            if (n < 0)
            {
                lastNeed[0] = lastNeed[1] = lastNeed[2] = double.NaN;
                return w;
            }
            Needed(t.WeatherUt, n, need);
            lastNeed[0] = need[0];
            lastNeed[1] = need[1];
            lastNeed[2] = need[2];
            // free every buffer whose keyframe is not needed
            for (int b = 0; b < Held; b++)
            {
                if (state[b] == RdfKeyState.Empty) continue;
                if (ut[b] != need[0] && ut[b] != need[1] && ut[b] != need[2])
                {
                    state[b] = RdfKeyState.Empty;
                    ut[b] = double.NaN;
                    done[b] = 0;
                }
            }
            for (int k = 0; k < 3; k++)
            {
                int b = Find(need[k]);
                if (b >= 0 && state[b] == RdfKeyState.Ready) continue;
                if (b < 0)
                {
                    for (int c = 0; c < Held; c++)
                        if (state[c] == RdfKeyState.Empty) { b = c; break; }
                    if (b < 0) return w;
                    ut[b] = need[k];
                    state[b] = RdfKeyState.Building;
                    done[b] = 0;
                }
                w.Any = true;
                w.Buffer = b;
                w.KeyUt = ut[b];
                w.Slice = done[b];
                SliceRange(done[b], out w.First, out w.Count);
                return w;
            }
            return w;
        }

        // The host reports a dispatched slice (in order); the keyframe turns Ready after its last slice.
        internal void Completed(RdfSliceWork w)
        {
            if (!w.Any || state[w.Buffer] != RdfKeyState.Building || ut[w.Buffer] != w.KeyUt || done[w.Buffer] != w.Slice) return;
            done[w.Buffer]++;
            if (done[w.Buffer] >= Slices) state[w.Buffer] = RdfKeyState.Ready;
        }

        // THE CONSUMER'S BRACKET at weatherUt (level n): both keyframes Ready, or false (never a partial keyframe). alpha = (t - t_a) / dk_n.
        internal bool TryBracket(double weatherUt, out int bufA, out int bufB, out double alpha)
        {
            bufA = bufB = -1;
            alpha = 0.0;
            if (level < 0) return false;
            Needed(weatherUt, level, need);
            bufA = Find(need[0]);
            bufB = Find(need[1]);
            if (bufA < 0 || bufB < 0 || state[bufA] != RdfKeyState.Ready || state[bufB] != RdfKeyState.Ready) return false;
            alpha = (weatherUt - need[0]) / Lattice.KeyframeStep(level);
            return true;
        }
    }
}
