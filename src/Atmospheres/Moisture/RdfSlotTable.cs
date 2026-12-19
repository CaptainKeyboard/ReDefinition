using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GPU SLOT BOOKKEEPING OF THE RDF KEYFRAMES (engine-free; RdfKeyframeGpu holds the buffers, this the state; tested without a GPU).
    // P20 GUARDS (D-P19-3 (c), P19-FINAL-CHECK C3):
    //  (1) OFF-LATTICE GUARD: a key UT not on the 150 s snapshot lattice is refused (ArgumentException), as SkeletonRdfField refuses it, so
    //      the GPU never silently rounds to a lattice index the CPU twin does not read;
    //  (2) OVERFLOW PER SLOT WITH RECOVERY: a slot whose pack did not fit the caps is marked; a keyframe whose window holds a marked slot is
    //      not ready (never dispatched: a truncated slot would differ from the CPU silently); the mark clears when the slot is refilled with
    //      a pack that fits (the keyframes move on past that window), Reset clears all (a cut). Each overflowing lattice index is reported
    //      once (Log) with its counts against the caps, and each refused keyframe once.
    //      WHILE A KEYFRAME IS REFUSED (P20A-CHECK C5c; the contract for P20b's host): the refusal lasts until the window has passed the bad
    //      lattice index (window / 150 s x 600 s: about 37 keyframes, about 6 h UT at 1x). RdfKeyframePlan.TryBracket is false for a bracket
    //      that needs the refused keyframe, so I1 HOLDS THE LAST READY BRACKET (frozen at its last blend weight, flagged "held" in the
    //      host's rows); it never falls back to the painted stub on the acceptance path (S0-PLAN section 3 PAINTED FIELD) and never reads
    //      a partial or truncated keyframe. Kerbin's caps hold over 240 days (P19 TheSlotCapsHoldOver240KerbinDays); this is for other bodies.
    internal sealed class RdfSlotTable
    {
        private readonly int[] offsets;
        private readonly long[] lattice = new long[RdfPackLayout.SlotCount];
        private readonly bool[] overflow = new bool[RdfPackLayout.SlotCount];
        private readonly HashSet<long> logged = new HashSet<long>();
        private long lastRefused = long.MinValue;
        // the log sink (Debug.LogWarning in the game and the player; a list in the tests)
        private readonly Action<string> log;

        // G6: the body's pack lattice (body s per lattice unit; the schedule's)
        private readonly double packSeconds;

        internal RdfSlotTable(RdfSchedule schedule, Action<string> logSink)
        {
            if (!schedule.OnLattice) throw new ArgumentException("the GPU slots hold snapshots on the schedule's lattice", "schedule");
            packSeconds = schedule.Lattice;
            offsets = schedule.Offsets();
            log = logSink ?? (s => { });
            Reset();
        }

        internal int[] Offsets { get { return offsets; } }
        internal int OverflowsLogged { get { return logged.Count; } }

        internal bool AnyOverflow
        {
            get
            {
                for (int i = 0; i < overflow.Length; i++)
                    if (overflow[i]) return true;
                return false;
            }
        }

        internal long CheckedLattice(double keyUt)
        {
            long key = (long)Math.Round(keyUt / packSeconds);
            if (keyUt != key * packSeconds)
                throw new ArgumentException("an RDF keyframe needs a key UT on the " + packSeconds + " s lattice: " + keyUt, "keyUt");
            return key;
        }

        internal void Reset()
        {
            for (int i = 0; i < lattice.Length; i++)
            {
                lattice[i] = long.MinValue;
                overflow[i] = false;
            }
            lastRefused = long.MinValue;
        }

        internal bool Holds(long latticeIndex) { return lattice[RdfPackLayout.SlotOf(latticeIndex)] == latticeIndex; }

        // a pack was uploaded into its slot
        internal void Filled(RdfPackedSnapshot pack)
        {
            int s = RdfPackLayout.SlotOf(pack.Lattice);
            lattice[s] = pack.Lattice;
            overflow[s] = !pack.Fits;
            if (!pack.Fits && logged.Add(pack.Lattice))
                log("[ReDefinition] RDF snapshot at lattice " + pack.Lattice + " (UT " + pack.Lattice * packSeconds
                    + ") exceeds the GPU slot caps: templates " + pack.Templates + "/" + RdfPackLayout.TemplateCap + ", highs " + pack.Highs + "/"
                    + RdfPackLayout.HighCap + ", TCs " + pack.Tcs + "/" + RdfPackLayout.TcCap + ", MCS " + pack.Mcs + "/" + RdfPackLayout.McsCap
                    + "; keyframes whose window holds it are not built until the window moves past it");
        }

        // the lattice indices of the keyframe at keyUt that are not held (into: cleared first)
        internal void Missing(double keyUt, List<long> into)
        {
            into.Clear();
            long key = CheckedLattice(keyUt);
            foreach (int off in offsets)
                if (!Holds(key - off)) into.Add(key - off);
        }

        // true while a held snapshot of the keyframe overflowed
        internal bool KeyframeOverflows(double keyUt)
        {
            long key = CheckedLattice(keyUt);
            foreach (int off in offsets)
            {
                int s = RdfPackLayout.SlotOf(key - off);
                if (lattice[s] == key - off && overflow[s]) return true;
            }
            return false;
        }

        // every snapshot of the keyframe is held and fits the caps (a refusal for an overflow is logged once per keyframe)
        internal bool Ready(double keyUt)
        {
            long key = CheckedLattice(keyUt);
            bool missing = false, over = false;
            foreach (int off in offsets)
            {
                int s = RdfPackLayout.SlotOf(key - off);
                if (lattice[s] != key - off) missing = true;
                else if (overflow[s]) over = true;
            }
            if (over && lastRefused != key)
            {
                lastRefused = key;
                log("[ReDefinition] RDF keyframe at UT " + keyUt + " not dispatched: a snapshot of its window exceeds the GPU slot caps");
            }
            return !missing && !over;
        }
    }
}
