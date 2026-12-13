using System;
using System.Collections.Generic;
using System.Globalization;

namespace ReDefinition.Atmospheres.DensityField.I1Input
{
    // What the field shows (S0FieldHost's row "field input").
    internal enum FieldI1Shown
    {
        Stub = 0,
        Generator = 1,
    }

    // What the feed does this frame.
    internal enum FieldI1Step
    {
        None = 0,
        // build the map from the bracket (FieldI1Reader on a worker)
        BuildGenerator,
        // put the stub's cover back (the fallback)
        RestoreStub,
    }

    // THE FEED'S DECISIONS (engine-free; the game host's FieldI1Feed and the tests drive it). It holds the CPU keyframes read back from the
    // generator (keyed by their lattice UT), and decides per frame:
    //   - BRACKET READY ON THE CPU (both keyframes of the generator's bracket at WeatherUt read back): build the field's input from it when the
    //     field shows the stub, when the bracket's keyframes changed, or when the O3 weight moved by BlendStep and MinRebuildRealS passed
    //     since the last build;
    //   - NO BRACKET (cold start before the first keyframes, a cut, a pace miss, the keyframe still being read back, the generator not
    //     running): THE STUB FALLBACK (task item 3; the plan's own fallback for a missing keyframe is the warp tier, P10-v4 2.2 "Pace misses:
    //     ... the tier is shown for those frames", which S0 has not built (P21); the stub stands in, named in FIELD-I1-REPORT): the stub's
    //     cover comes back, and the status row says so with the reason; never silent.
    // The O3 blend is evaluated for the whole map at a build (FieldI1Reader), so between builds the weight is held: the weight steps by at
    // most BlendStep (plus what passes during one build) [CLAUDE: a deviation from a per-frame blend, named in FIELD-I1-REPORT].
    internal sealed class FieldI1FeedCore
    {
        // [CLAUDE] the O3 weight step that starts a new build (1/32 of the bracket: 18.75 s game time at R0's 600 s keyframes)
        internal const double BlendStep = 1.0 / 32.0;
        // [CLAUDE] the least real time between two builds (a build rewrites 12 MB of textures and a 1024^2 vertical map; at warp the weight
        // moves fast, this caps the uploads at one per 2 s real)
        internal const double MinRebuildRealS = 2.0;
        // CPU keyframes kept: the generator's Held (RdfKeyframePlan.Held = 3: the bracket and the one ahead)
        internal const int MaxKept = 3;

        private readonly List<FieldI1Keyframe> kept = new List<FieldI1Keyframe>();
        private double lastBuildReal = double.NegativeInfinity;

        internal FieldI1Shown Shown { get; private set; }
        internal double ShownAlpha { get; private set; } = double.NaN;
        internal double ShownKeyA { get; private set; } = double.NaN;
        internal double ShownKeyB { get; private set; } = double.NaN;
        internal string Status { get; private set; } = "stub fallback: the feed has not run";
        internal int Builds { get; private set; }
        internal int Fallbacks { get; private set; }

        internal int KeptCount { get { return kept.Count; } }

        internal bool Has(double ut)
        {
            return Find(ut) != null;
        }

        internal FieldI1Keyframe Find(double ut)
        {
            foreach (FieldI1Keyframe k in kept)
                if (k.Ut == ut) return k;
            return null;
        }

        // A keyframe read back (replaces one of the same UT; the oldest goes beyond MaxKept).
        internal void Add(FieldI1Keyframe k)
        {
            if (k == null) throw new ArgumentNullException("k");
            for (int i = kept.Count - 1; i >= 0; i--)
                if (kept[i].Ut == k.Ut) kept.RemoveAt(i);
            kept.Add(k);
            while (kept.Count > MaxKept)
            {
                int oldest = 0;
                for (int i = 1; i < kept.Count; i++)
                    if (kept[i].Ut < kept[oldest].Ut) oldest = i;
                kept.RemoveAt(oldest);
            }
        }

        // Keeps only the keyframes the generator still holds Ready (needed(ut) true); a cut drops them all (needed false for every UT).
        internal void Keep(Func<double, bool> needed)
        {
            for (int i = kept.Count - 1; i >= 0; i--)
                if (!needed(kept[i].Ut)) kept.RemoveAt(i);
        }

        // This frame's step. bracket: the generator's bracket at weatherUt is Ready (utA < utB its keyframes); why: the reason shown when there
        // is none; busy: a build or a restore is still running.
        internal FieldI1Step Decide(bool bracket, double utA, double utB, double weatherUt, double realNow, bool busy, string why,
            out FieldI1Keyframe a, out FieldI1Keyframe b)
        {
            a = b = null;
            if (bracket)
            {
                a = Find(utA);
                b = Find(utB);
                if (a == null || b == null) why = "bracket " + Ut(utA) + " .. " + Ut(utB) + " ready on the GPU, being read back";
            }
            if (a == null || b == null)
            {
                a = b = null;
                Status = "stub fallback: " + why;
                if (busy || Shown == FieldI1Shown.Stub) return FieldI1Step.None;
                return FieldI1Step.RestoreStub;
            }
            double alpha = Math.Max(0.0, Math.Min(1.0, (weatherUt - utA) / (utB - utA)));
            if (busy) return FieldI1Step.None;
            bool fresh = Shown != FieldI1Shown.Generator || utA != ShownKeyA || utB != ShownKeyB;
            bool moved = Math.Abs(alpha - ShownAlpha) >= BlendStep && realNow - lastBuildReal >= MinRebuildRealS;
            if (fresh || moved)
            {
                lastBuildReal = realNow;
                return FieldI1Step.BuildGenerator;
            }
            return FieldI1Step.None;
        }

        // A build was applied to the field (its bracket and weight).
        internal void AppliedGenerator(double utA, double utB, double alpha)
        {
            Shown = FieldI1Shown.Generator;
            ShownKeyA = utA;
            ShownKeyB = utB;
            ShownAlpha = alpha;
            Builds++;
            Status = "generator I1: bracket " + Ut(utA) + " .. " + Ut(utB) + ", O3 weight " + alpha.ToString("0.000", CultureInfo.InvariantCulture);
        }

        // The stub's cover was put back.
        internal void AppliedStub()
        {
            if (Shown == FieldI1Shown.Generator) Fallbacks++;
            Shown = FieldI1Shown.Stub;
            ShownKeyA = ShownKeyB = ShownAlpha = double.NaN;
        }

        internal void SetStatus(string status)
        {
            Status = status;
        }

        private static string Ut(double ut)
        {
            return ut.ToString("0", CultureInfo.InvariantCulture);
        }
    }
}
