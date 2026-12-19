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
        // M1: the last keyframe dropped from kept, whose arrays the next decode overwrites (FieldI1Keyframe.FromBytes reuse). The feed
        // decodes only while no build runs, so a dropped keyframe a finished build read is free by then.
        private FieldI1Keyframe spare;
        // M3: a build failed; the next build waits for MinRebuildRealS (FIELD-I1-CHECK A3: an error path rebuilt every frame)
        private bool buildFailed;

        internal FieldI1Shown Shown { get; private set; }
        internal double ShownAlpha { get; private set; } = double.NaN;
        internal double ShownKeyA { get; private set; } = double.NaN;
        internal double ShownKeyB { get; private set; } = double.NaN;
        internal string Status { get; private set; } = "stub fallback: the feed has not run";
        internal int Builds { get; private set; }
        internal int Fallbacks { get; private set; }
        internal int DecodeErrors { get; private set; }
        internal int BuildErrors { get; private set; }

        internal int KeptCount { get { return kept.Count; } }

        // M3 (FIELD-I1-CHECK A2 (b)): THE REASON WITHOUT A BRACKET, from the generator's counters: before the first Ready keyframe a refused
        // regime pass for an overflowed key snapshot is named (that keyframe is never made Ready), not "cold start"; with Ready keyframes the
        // overflows are added to the cut / pace-miss reason.
        internal static string NoBracketReason(int keyframesReady, int keyPackOverflows)
        {
            string overflow = keyPackOverflows > 0
                ? keyPackOverflows.ToString(CultureInfo.InvariantCulture) + " regime frame(s) refused for an overflowed key snapshot (such a keyframe is never made Ready)"
                : null;
            if (keyframesReady == 0) return overflow != null ? "no I1 keyframe ready: " + overflow : "no I1 keyframe ready yet (cold start)";
            return "no bracket at WeatherUt (a cut or a pace miss)" + (overflow != null ? "; " + overflow : "");
        }

        // M1: the spare keyframe for the next decode (null: none); the caller decodes into it only while no build runs.
        internal FieldI1Keyframe TakeSpare()
        {
            FieldI1Keyframe s = spare;
            spare = null;
            return s;
        }

        // M3 (FIELD-I1-CHECK A2 (a)): a keyframe read back failed to decode. The drawn bracket stays (the failed keyframe was never added;
        // the read-back picks it again while the generator holds it Ready); the status says so, never silent.
        internal void DecodeFailed(double ut, string error)
        {
            DecodeErrors++;
            string note = "; the keyframe " + Ut(ut) + " read back failed to decode (" + error + "), read again";
            if (Status.IndexOf("failed to decode", StringComparison.Ordinal) < 0) Status += note;
        }

        // A build failed (the caller puts the stub back if the generator was shown); the next build waits MinRebuildRealS after the failed one.
        internal void BuildFailed(string error)
        {
            BuildErrors++;
            buildFailed = true;
            Status = "stub fallback: the field input failed (" + error + ")";
        }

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
                if (kept[i].Ut == k.Ut) Drop(i);
            kept.Add(k);
            while (kept.Count > MaxKept)
            {
                int oldest = 0;
                for (int i = 1; i < kept.Count; i++)
                    if (kept[i].Ut < kept[oldest].Ut) oldest = i;
                Drop(oldest);
            }
        }

        // Keeps only the keyframes the generator still holds Ready (needed(ut) true); a cut drops them all (needed false for every UT).
        internal void Keep(Func<double, bool> needed)
        {
            for (int i = kept.Count - 1; i >= 0; i--)
                if (!needed(kept[i].Ut)) Drop(i);
        }

        private void Drop(int i)
        {
            spare = kept[i];
            kept.RemoveAt(i);
        }

        // This frame's step. bracket: the generator's bracket at weatherUt is Ready (utA < utB its keyframes); why: the reason shown when there
        // is none; busy: a build or a restore is still running.
        internal FieldI1Step Decide(bool bracket, double utA, double utB, double weatherUt, double realNow, bool busy, string why,
            out FieldI1Keyframe a, out FieldI1Keyframe b)
        {
            return Decide(bracket, utA, utB, weatherUt, realNow, busy, why, false, out a, out b);
        }

        // GF1 (D-GF-1 F10): move: the field's chart must follow the camera (FieldChart.Next differs from the chart shown). A move build takes
        // priority over the O3 weight's: it starts as soon as nothing runs, without MinRebuildRealS (the worker's one job at a time and the
        // apply's staging bound it), and only over a bracket (never on the stub fallback, R9).
        internal int MoveBuilds { get; private set; }

        internal FieldI1Step Decide(bool bracket, double utA, double utB, double weatherUt, double realNow, bool busy, string why, bool move,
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
                // the source switch's hold (SourceChanged): the last build stays drawn
                if (Shown == FieldI1Shown.Generator && realNow < holdUntil)
                {
                    Status = "holding the last build after a source switch: " + why;
                    return FieldI1Step.None;
                }
                // GF-BUGS-1 check F2: a new bracket ready on the GPU and still being read back keeps the last build drawn (the warp tier's
                // states change every few real seconds), at most SwitchHoldRealS from the first such frame, then the stub fallback
                if (bracket && Shown == FieldI1Shown.Generator)
                {
                    if (double.IsNaN(readWaitSince)) readWaitSince = realNow;
                    if (realNow - readWaitSince < SwitchHoldRealS)
                    {
                        Status = "holding the last build while the " + why;
                        return FieldI1Step.None;
                    }
                }
                else readWaitSince = double.NaN;
                Status = "stub fallback: " + why;
                if (busy || Shown == FieldI1Shown.Stub) return FieldI1Step.None;
                return FieldI1Step.RestoreStub;
            }
            readWaitSince = double.NaN;
            double alpha = Math.Max(0.0, Math.Min(1.0, (weatherUt - utA) / (utB - utA)));
            if (busy) return FieldI1Step.None;
            // after a failed build the next waits for the real-time floor (also a fresh bracket)
            if (buildFailed && realNow - lastBuildReal < MinRebuildRealS) return FieldI1Step.None;
            bool fresh = Shown != FieldI1Shown.Generator || utA != ShownKeyA || utB != ShownKeyB;
            bool moved = Math.Abs(alpha - ShownAlpha) >= BlendStep && realNow - lastBuildReal >= MinRebuildRealS;
            if (fresh || moved || move)
            {
                if (move && !fresh && !moved) MoveBuilds++;
                lastBuildReal = realNow;
                buildFailed = false;
                return FieldI1Step.BuildGenerator;
            }
            return FieldI1Step.None;
        }

        // A build was applied to the field (its bracket and weight). current false (GF-BUGS-1 check F1): the build was started from the
        // source before the last switch (it was running at SourceChanged): it is drawn, but it neither ends the switch's hold nor stands for
        // the new source's bracket (its keyframes stay "not shown", so the new source's same UTs build anew)
        internal void AppliedGenerator(double utA, double utB, double alpha, bool current = true)
        {
            Shown = FieldI1Shown.Generator;
            ShownAlpha = alpha;
            Builds++;
            if (!current)
            {
                ShownKeyA = ShownKeyB = double.NaN;
                Status = "holding a build of the previous source (bracket " + Ut(utA) + " .. " + Ut(utB) + ") after a source switch";
                return;
            }
            ShownKeyA = utA;
            ShownKeyB = utB;
            holdUntil = double.NegativeInfinity;
            Status = "generator I1: bracket " + Ut(utA) + " .. " + Ut(utB) + ", O3 weight " + alpha.ToString("0.000", CultureInfo.InvariantCulture);
        }

        private double readWaitSince = double.NaN;

        // The stub's cover was put back.
        internal void AppliedStub()
        {
            if (Shown == FieldI1Shown.Generator) Fallbacks++;
            Shown = FieldI1Shown.Stub;
            ShownKeyA = ShownKeyB = ShownAlpha = double.NaN;
        }

        // GF-BUGS-1 item 1 THE SOURCE SWITCH (full classes <-> warp tier, D-P21-3): the two sources' I1 at the same UT differ, so every kept
        // keyframe goes and the next bracket counts as fresh; the field holds its last generator build meanwhile (no stub pop while the new
        // source's bracket is read back), at most SwitchHoldRealS of real time, then the stub fallback as before.
        // [CLAUDE] 10 s: a readback is 24 frames, a decode and a build ~2-3 s; a cold full-class keyframe after a long warp took ~16 s
        // (k20b 20261219-005257: 01:00:24 -> 01:00:40), so that case still falls back to the stub and says so
        internal const double SwitchHoldRealS = 10.0;
        private double holdUntil = double.NegativeInfinity;
        internal int SourceSwitches { get; private set; }

        internal void SourceChanged(double realNow)
        {
            for (int i = kept.Count - 1; i >= 0; i--) Drop(i);
            ShownKeyA = ShownKeyB = double.NaN;
            holdUntil = Shown == FieldI1Shown.Generator ? realNow + SwitchHoldRealS : double.NegativeInfinity;
            SourceSwitches++;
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
