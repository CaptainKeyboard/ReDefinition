using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE STEP RULE OF ONE BACK TRAJECTORY (P2-v4 4.1): window W and steps dt = dt0 (1 + s / 12 h) by the age s of the step's start, in
    // body time (reference / s_t). P19 CHOICE C1 (Claude): each step is rounded to the nearest multiple of 2 x LatticeSeconds (at least one),
    // so the step's start, its RK2 midpoint and its end all lie on the snapshot lattice; the window ends at the first step end >= W. On
    // Kerbin (s_t 3.9984) dt0 = 300.1 s rounds to 300 s; 74 steps (the plan's formula iterated: 72; 36 ln 7 = 70) cover 66 900 s (W0 =
    // 64 825 s); 149 distinct lattice UTs. The ages are
    // integers of the lattice, so a keyframe at lattice index K needs the catalogue at K - offset for each stage offset.
    // Halved(): every step split into two equal halves (off the lattice): the step-doubling reference of the T2 criterion (CPU only).
    internal sealed class RdfSchedule
    {
        // body seconds per lattice unit
        internal readonly double Lattice;
        // per step: length (body s), the age of its start (body s; 0 = the arrival)
        internal readonly double[] Dt, Age;
        // per step: the lattice offsets (ages / Lattice) of its start, midpoint and end; -1 where off the lattice (Halved)
        internal readonly int[] StartOffset, MidOffset, EndOffset;
        internal readonly double Window;
        internal readonly bool OnLattice;

        private RdfSchedule(double lattice, List<double> dt, bool onLattice)
        {
            Lattice = lattice;
            OnLattice = onLattice;
            int n = dt.Count;
            Dt = dt.ToArray();
            Age = new double[n];
            StartOffset = new int[n];
            MidOffset = new int[n];
            EndOffset = new int[n];
            double s = 0.0;
            for (int j = 0; j < n; j++)
            {
                Age[j] = s;
                StartOffset[j] = onLattice ? (int)Math.Round(s / lattice) : -1;
                MidOffset[j] = onLattice ? (int)Math.Round((s + 0.5 * Dt[j]) / lattice) : -1;
                EndOffset[j] = onLattice ? (int)Math.Round((s + Dt[j]) / lattice) : -1;
                s += Dt[j];
            }
            Window = s;
        }

        internal int Steps { get { return Dt.Length; } }

        // the lattice offset of the origin (the window's end)
        internal int OriginOffset { get { return EndOffset[Dt.Length - 1]; } }

        // THE SLOT NEED of a body's keyframe on the GPU (D-MOD-2 2): the grid-L0 window in lattice units plus two class-3 keyframe steps
        // (P19-CHECK F4), held in RdfPackLayout.SlotCount slots. G6: the lattice is in reference-equivalent time (WeatherLattice), so the
        // window spans ~432 pack steps and the need is ~498 on every body.
        internal static int SlotNeed(double st)
        {
            int dk3 = (1 << (TimeBase.WeatherLattice.FullLevels - 1)) * TimeBase.WeatherLattice.PacksPerKeyframe;
            return GridL0(st).OriginOffset + 2 * dk3;
        }

        internal static bool FitsSlotRing(double st) { return SlotNeed(st) < RdfPackLayout.SlotCount; }

        // The grid-L0 schedule of a body with time factor s_t (P2-v4 4.1: W0 72 h, dt0 20 min, growth 12 h, all Earth-eq) on its G6 pack
        // lattice.
        internal static RdfSchedule GridL0(double st)
        {
            return Build(st, RdfReference.WindowL0E, new TimeBase.WeatherLattice(st).PackSeconds);
        }

        internal static RdfSchedule Build(double st, double windowE, double lattice)
        {
            if (!(st > 0.0)) throw new ArgumentOutOfRangeException("st");
            double w = windowE / st, dt0 = RdfReference.Dt0E / st, tau = RdfReference.StepGrowthE / st, unit = 2.0 * lattice;
            var dt = new List<double>();
            double s = 0.0;
            while (s < w)
            {
                double raw = dt0 * (1.0 + s / tau);
                double k = Math.Round(raw / unit);
                if (k < 1.0) k = 1.0;
                dt.Add(k * unit);
                s += k * unit;
            }
            return new RdfSchedule(lattice, dt, true);
        }

        // The plan's formula without lattice rounding (for the report's comparison of step counts).
        internal static int PlanStepCount(double st, double windowE)
        {
            double w = windowE / st, dt0 = RdfReference.Dt0E / st, tau = RdfReference.StepGrowthE / st;
            int n = 0;
            for (double s = 0.0; s < w; n++) s += dt0 * (1.0 + s / tau);
            return n;
        }

        internal RdfSchedule Halved()
        {
            var dt = new List<double>();
            foreach (double d in Dt)
            {
                dt.Add(0.5 * d);
                dt.Add(0.5 * d);
            }
            return new RdfSchedule(Lattice, dt, false);
        }

        // Every lattice offset this schedule reads (sorted, distinct).
        internal int[] Offsets()
        {
            var set = new SortedSet<int>();
            for (int j = 0; j < Steps; j++)
            {
                set.Add(StartOffset[j]);
                set.Add(MidOffset[j]);
                set.Add(EndOffset[j]);
            }
            var a = new int[set.Count];
            set.CopyTo(a);
            return a;
        }
    }
}
