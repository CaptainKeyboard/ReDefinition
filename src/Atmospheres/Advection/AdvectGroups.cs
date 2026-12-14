using System;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Atmospheres.Advection
{
    // THE GROUPS OF ADVECT() BUILT IN S0 (S0-PLAN P16 "groups G-OBJ, G-CU 3 600 s, G-F8 120 s"; P10-v4 2.5 GROUP TABLE; INTEGRATION C5 and
    // its 12-04 amendment). G-BAND (sheet bands) and the tilt formula are F12 stubs in S0 (S0-PLAN section 1 "STUBBED": "Advect groups
    // G-BAND/tilt (P10 WP8)"); G-SHAFT has no phases of its own (it takes its height band's group).
    // D-FIELD-1: nothing here is a cloud. G-CU moves the noise of the ONE field's convective height bands (a map of displacement, no cloud
    // list); G-OBJ moves listed WEATHER entities (deep-convective cells, system centres) that steer the weather state and are never drawn.
    internal enum AdvectGroup
    {
        // G-CU: convective height bands of the field (heap-scale and cellular noise of Cu, Sc cells, Ac/Cc cells); map mode; T 3 600 s
        Cu = 0,
        // G-F8: near precipitation (F8); camera-point mode; T 120 s; used by F8 only at rates <= 10x (P7)
        F8 = 1,
        // G-OBJ: point weather entities; object (track) mode; no phases
        Obj = 2,
    }

    internal enum AdvectMode
    {
        // Lagrangian displacement map of the coarse lattice (G-CU; G-BAND later)
        Map = 0,
        // the displacement at the camera's material point (G-F8; also D_cam of a map group, P10-v4 2.5 precision split)
        CameraPoint = 1,
        // one anchor at birth, fixed 300 s steps from birth, memoised (G-OBJ)
        Track = 2,
    }

    internal static class AdvectGroups
    {
        // G-CU: >= 2 x the convective evolution time 1 800 s of the field's heap-scale structure (C5; D9 amendment, s_tc default 1)
        internal const double CuPhaseSeconds = 3600.0;
        // G-F8: 120 s at camera height (P7)
        internal const double F8PhaseSeconds = 120.0;
        // G-OBJ object (track) mode: fixed steps aligned to the birth UT (P10-v4 2.5)
        internal const double TrackStepSeconds = 300.0;
        // the realisation life under W: each phase lives >= 0.5 s real (P10-v4 2.2, <= 2 Hz change, D7)
        internal const double MinRealPhaseSeconds = 0.5;
        // the largest warp stretch exponent (T x 2^40 covers any finite rate a game can set)
        internal const int MaxStretch = 40;

        internal static AdvectMode Mode(AdvectGroup g)
        {
            switch (g)
            {
                case AdvectGroup.Cu: return AdvectMode.Map;
                case AdvectGroup.F8: return AdvectMode.CameraPoint;
                case AdvectGroup.Obj: return AdvectMode.Track;
                default: throw new ArgumentOutOfRangeException("g");
            }
        }

        // the phase length T at 1x (s); G-OBJ has none
        internal static double PhaseSeconds(AdvectGroup g)
        {
            switch (g)
            {
                case AdvectGroup.Cu: return CuPhaseSeconds;
                case AdvectGroup.F8: return F8PhaseSeconds;
                default: throw new ArgumentException("group " + g + " has no phases (object (track) mode, C5 amendment)", "g");
            }
        }

        // The warp stretch m (P10-v4 2.2 "Fine detail under W"): in class W the phase length is T_eff = T x 2^m with m the smallest integer
        // >= 0 such that T_eff >= 0.5 s real x rate; in R0..R3, m = 0. rate: I12's FilteredRate (the target rate the class follows; under
        // the viewer's speed control s x that rate).
        internal static int Stretch(double t, RateClass cls, double rate)
        {
            if (cls != RateClass.W) return 0;
            if (double.IsNaN(rate) || rate <= 0.0) return 0;
            double need = MinRealPhaseSeconds * rate;
            int m = 0;
            double te = t;
            while (te < need && m < MaxStretch)
            {
                m++;
                te = t * Math.Pow(2.0, m);
            }
            return m;
        }
    }

    // ONE PHASE OF A FIELD GROUP at a UT (P10-v4 2.5 PHASES): two phases staggered by T_eff / 2;
    // t_p = floor((UT - p T_eff / 2) / T_eff) T_eff + p T_eff / 2; raw triangular weight w_p = 1 - |2 (UT - t_p) / T_eff - 1|; w_0 + w_1 = 1.
    // The weights are RAW: the blend is the consumer's (C5; P3 variance-preserving).
    internal struct AdvectPhase
    {
        internal AdvectGroup Group;
        // p in {0, 1}
        internal int Index;
        // the phase number k (t_p = k T_eff + p T_eff / 2)
        internal long Number;
        // the warp stretch m and the phase length T_eff = T x 2^m (s)
        internal int Stretch;
        internal double Length;
        // t_p (s) and the raw weight w_p
        internal double Start;
        internal double Weight;
        // the phase was taken in the warp tier W (P21; P10-v4 2.5 "F12 builds it from F2's skeleton steering wind (I1 time-interpolated winds
        // in R0-R3, the skeleton in W)"): a map group's phase in W integrates the skeleton steering wind, so it is another map than the
        // same phase in R0-R3 (Advect.Map keys on it)
        internal bool Warp;

        // UT - t_p (s): the age of the phase (the tilt formula's "age", P10-v4 2.5)
        internal double Age(double ut)
        {
            return ut - Start;
        }

        internal static AdvectPhase At(AdvectGroup g, int p, double ut, int stretch, bool warp = false)
        {
            if (p != 0 && p != 1) throw new ArgumentOutOfRangeException("p");
            double te = AdvectGroups.PhaseSeconds(g) * Math.Pow(2.0, stretch);
            double half = 0.5 * te;
            double k = Math.Floor((ut - p * half) / te);
            double tp = k * te + p * half;
            // the division can round across a phase border by one ulp: keep t_p <= UT < t_p + T_eff exactly
            if (tp > ut)
            {
                k -= 1.0;
                tp = k * te + p * half;
            }
            else if (ut - tp >= te)
            {
                k += 1.0;
                tp = k * te + p * half;
            }
            double w = 1.0 - Math.Abs(2.0 * (ut - tp) / te - 1.0);
            return new AdvectPhase
            {
                Group = g,
                Index = p,
                Number = (long)k,
                Stretch = stretch,
                Length = te,
                Start = tp,
                Weight = w,
                Warp = warp,
            };
        }
    }
}
