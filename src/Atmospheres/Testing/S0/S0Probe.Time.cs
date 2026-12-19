using System;
using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // S0 P15's cells of the k5 start (S0-PLAN P15 done "K5 rows: line-fit residual <= 2 % per 1 s window at 1x, 4x, 1 000x, 100 000x";
    // P10-v4 WP1 / T2 and WP2 / T4's ramp part; rows tests/series/rows/S0-P15.json):
    //   time.physics  in the flight with the held pod: physics warp (TimeWarp.Modes.LOW) at 1x and 4x, then 1x again
    //   time.rails    the switch flight -> tracking station (exactly one SceneLoaded cut), then rails warp at 1x, 1 000x and 100 000x, then
    //                 1x again; then the UT put back to its value before the ramp (Planetarium.SetUniversalTime, a forced UT jump: exactly
    //                 one TimeJump cut)
    // Per rate: TimeWarp.SetRate(index, instant), a wait until KSP's rate is its target, a settle, then a window of I12 records taken by
    // TimeService.FrameTap (every record once): RenderUt against Time.time in consecutive 1 s windows of real time (LineFit), the worst
    // residual over the mean per-frame increment, the class, the filtered rate and the mode at the window's end, the cuts and the frames
    // whose steps no hook saw inside the window. Over each whole ramp the cut count (P10 WP2: ZERO cuts over 1x -> 4x -> 1x and
    // 1x -> 100 000x -> 1x). On the way down from 100 000x the class change W -> R0: the prefetch class names R0 before the class changes
    // (P10-v4 2.2), and that change needs the consumer's blend. Rows S0.cell.time.<mode>.x<rate>.*. No field and no weather (Record).
    internal sealed partial class S0Probe
    {
        internal const double TimeRateWaitSeconds = 3.0, TimeSettleSeconds = 1.0, TimeWindowSeconds = 5.0, TimeDownSeconds = 3.0;
        internal static readonly double[] PhysicsRates = { 1.0, 4.0 };
        internal static readonly double[] RailsRates = { 1.0, 1000.0, 100000.0 };

        // The records of one window (TimeService.FrameTap).
        private sealed class TimeSamples
        {
            internal readonly List<double> Real = new List<double>(1024), Unity = new List<double>(1024), Render = new List<double>(1024);
            internal readonly List<CutReason> Cuts = new List<CutReason>();
            // the cuts from the first frame of a scene load on (Phase Leaving or Loading)
            internal readonly List<CutReason> CutsFromLoad = new List<CutReason>();
            internal bool SeenLoad;
            internal TimeRecord Last;
            internal int Steps, RampingFrames;
            internal double FirstPrefetchSlower = double.NaN, FirstChange = double.NaN;
            internal bool ChangeNeedsBlend;
            internal RateClass ClassAtStart;
            internal bool Started;

            internal void Add(TimeRecord r)
            {
                if (!Started)
                {
                    Started = true;
                    ClassAtStart = r.RateClass;
                }
                Real.Add(r.RealTime);
                Unity.Add(r.UnityTime);
                Render.Add(r.RenderUt);
                Steps += r.Steps;
                // KSP's ramping rate between two table rates (TimeWarp.FixedUpdate's Lerp toward tgt_rate)
                if (Math.Abs(r.Rate - r.FilteredRate) > 1e-6 * r.FilteredRate) RampingFrames++;
                if (r.Cut != CutReason.None) Cuts.Add(r.Cut);
                if (r.Phase != ScenePhase.Ready) SeenLoad = true;
                if (SeenLoad && r.Cut != CutReason.None) CutsFromLoad.Add(r.Cut);
                if (double.IsNaN(FirstPrefetchSlower) && r.PrefetchClass != r.RateClass && RateClasses.Slower(r.PrefetchClass, r.RateClass))
                    FirstPrefetchSlower = r.RealTime;
                if (double.IsNaN(FirstChange) && r.ClassChanged)
                {
                    FirstChange = r.RealTime;
                    ChangeNeedsBlend = r.ClassChangeNeedsBlend;
                }
                Last = r;
            }
        }

        // THE FLIGHT ENTRY (k5 only; P15-CHECK section 2 residual, P10 WP2 T4 "exactly one cut per load"): P08's scene.flight cell with a
        // tap: the cuts from the scene load's first frame (Phase Leaving) to the end of the cell, i.e. the load and the 3 s after
        // FlightReady, including FlightDriver.Start's own SetUniversalTime. The noon search before the load (UT steps of 900 s in the Space
        // Center, TimeJump cuts by design) is outside that count.
        private IEnumerable<ProbeWait> CountedFlight(string p)
        {
            var s = new TimeSamples();
            TimeService.FrameTap = s.Add;
            try
            {
                foreach (ProbeWait w in Flight()) yield return w;
            }
            finally
            {
                TimeService.FrameTap = null;
            }
            Emit(p + "load_seen", s.SeenLoad);
            Emit(p + "load_cuts", s.CutsFromLoad.Count);
            Emit(p + "load_scene_loaded_cuts", Count(s.CutsFromLoad, CutReason.SceneLoaded));
            Row(p + "load_reasons", Reasons(s.CutsFromLoad));
        }

        private IEnumerable<ProbeWait> TimePhysicsCell(string p)
        {
            TimeWarp tw = TimeWarp.fetch;
            Emit(p + "service_running", TimeService.Running);
            if (tw == null || !TimeService.Running)
            {
                Row(p + "state", tw == null ? "no TimeWarp in the flight" : "the time service does not run");
                yield break;
            }
            TimeWarp.Modes previousMode = tw.Mode;
            long cuts0 = TimeService.Current.CutCounter;
            try
            {
                tw.Mode = TimeWarp.Modes.LOW;
                foreach (double rate in PhysicsRates)
                {
                    foreach (ProbeWait w in TimeRate(p + "x" + RateLabel(rate) + ".", tw.physicsWarpRates, rate)) yield return w;
                }
                TimeWarp.SetRate(0, true, false);
                yield return ProbeWait.Seconds(TimeDownSeconds);
                Emit(p + "ramp_cuts", TimeService.Current.CutCounter - cuts0);
                // KSP's own ramp (not instant): 1x -> 4x -> 1x through TimeWarp's Lerp
                foreach (ProbeWait w in TimeLerpRamp(p + "lerp.", tw.physicsWarpRates, PhysicsLerpRamp)) yield return w;
            }
            finally
            {
                TimeService.FrameTap = null;
                if (TimeWarp.fetch != null)
                {
                    TimeWarp.SetRate(0, true, false);
                    TimeWarp.fetch.Mode = previousMode;
                }
            }
        }

        private IEnumerable<ProbeWait> TimeRailsCell(string p)
        {
            world.StopHold();
            // the scene switch itself: exactly one SceneLoaded cut (P10-v4 WP2 "exactly one cut per load"), also with FlightDriver's and
            // the tracking station's own UT settings during and after the load
            var sw = new TimeSamples();
            long cutsSwitch = TimeService.Current.CutCounter;
            TimeService.FrameTap = sw.Add;
            // GF-PKG-4 code check F5: the tracking station load is the probe's own work (lead mark, cleared after the load)
            foreach (ProbeWait w in BeginProbeWork()) yield return w;
            foreach (ProbeWait w in scenes.ToScene(GameScenes.TRACKSTATION)) yield return w;
            MarkProbeWork(false);
            TimeService.FrameTap = null;
            Emit(p + "switch.cuts", TimeService.Current.CutCounter - cutsSwitch);
            Emit(p + "switch.scene_loaded_cuts", Count(sw.Cuts, CutReason.SceneLoaded));
            Row(p + "switch.reasons", Reasons(sw.Cuts));
            TimeWarp tw = TimeWarp.fetch;
            Emit(p + "in_tracking_station", HighLogic.LoadedScene == GameScenes.TRACKSTATION);
            Emit(p + "service_running", TimeService.Running);
            if (HighLogic.LoadedScene != GameScenes.TRACKSTATION || tw == null || !TimeService.Running)
            {
                Row(p + "state", "not run: " + (tw == null ? "no TimeWarp" : "the scene or the time service is missing"));
                yield break;
            }
            double utBefore = Planetarium.GetUniversalTime();
            long cuts0 = TimeService.Current.CutCounter;
            try
            {
                foreach (double rate in RailsRates)
                {
                    foreach (ProbeWait w in TimeRate(p + "x" + RateLabel(rate) + ".", tw.warpRates, rate)) yield return w;
                }
                // down from 100 000x to 1x: the class change W -> R0 with its prefetch lead
                var down = new TimeSamples();
                TimeService.FrameTap = down.Add;
                TimeWarp.SetRate(0, true, false);
                yield return ProbeWait.Seconds(TimeDownSeconds);
                TimeService.FrameTap = null;
                Row(p + "down.class_before", down.ClassAtStart.ToString());
                Row(p + "down.class_after", down.Last.RateClass.ToString());
                Emit(p + "down.prefetch_lead_s", down.FirstChange - down.FirstPrefetchSlower);
                Emit(p + "down.change_needs_blend", down.ChangeNeedsBlend);
                Emit(p + "ramp_cuts", TimeService.Current.CutCounter - cuts0);

                // KSP's own ramp (not instant): 1x -> 1 000x -> 100 000x -> 1x through TimeWarp's Lerp
                foreach (ProbeWait w in TimeLerpRamp(p + "lerp.", tw.warpRates, RailsLerpRamp)) yield return w;

                // the UT put back: a forced jump outside a fixed step, exactly one TimeJump cut
                var jump = new TimeSamples();
                long cuts1 = TimeService.Current.CutCounter;
                TimeService.FrameTap = jump.Add;
                Planetarium.SetUniversalTime(utBefore);
                yield return ProbeWait.Seconds(1.0);
                TimeService.FrameTap = null;
                Emit(p + "jump.cuts", TimeService.Current.CutCounter - cuts1);
                Emit(p + "jump.time_jump_cuts", Count(jump.Cuts, CutReason.TimeJump));
                Row(p + "jump.reasons", Reasons(jump.Cuts));
                Emit(p + "jump.render_ut_back_s", jump.Last.RenderUt - utBefore);
            }
            finally
            {
                TimeService.FrameTap = null;
                if (TimeWarp.fetch != null) TimeWarp.SetRate(0, true, false);
            }
        }

        // KSP'S OWN RAMP (P15-CHECK F2, C2): TimeWarp.SetRate(index, instantChange: false) per step of the sequence, so TimeWarp.FixedUpdate
        // lerps curr_rate (and Planetarium's timeScale) toward tgt_rate over its own time, the path a player's warp keys take and the one the
        // both-ends delta reading (DECISIONS D-P15-1 (1)) exists for. Each step waits until KSP's rate is its target (<= TimeLerpWaitSeconds)
        // and LerpSettleSeconds more. Rows: the cuts over the whole ramp (P10 WP2: zero), the frames whose rate was between table rates
        // (> 0: the Lerp ran), every target reached, frames whose steps no hook saw.
        internal const double TimeLerpWaitSeconds = 4.0, LerpSettleSeconds = 0.5;
        internal static readonly double[] PhysicsLerpRamp = { 4.0, 1.0 };
        internal static readonly double[] RailsLerpRamp = { 1000.0, 100000.0, 1.0 };

        private IEnumerable<ProbeWait> TimeLerpRamp(string q, float[] table, double[] sequence)
        {
            var s = new TimeSamples();
            long cuts0 = TimeService.Current.CutCounter;
            int unhooked0 = TimeService.UnhookedFrames;
            bool all = true;
            TimeService.FrameTap = s.Add;
            foreach (double rate in sequence)
            {
                int index = IndexOfRate(table, rate);
                if (index < 0)
                {
                    all = false;
                    Row(q + "error", "no rate " + rate.ToString(CultureInfo.InvariantCulture) + " in the table");
                    break;
                }
                TimeWarp.SetRate(index, false, false);
                double target = rate;
                foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate && Math.Abs(TimeWarp.CurrentRate - target) <= 1e-3 * target,
                             TimeLerpWaitSeconds)) yield return w;
                all &= scenes.Waited;
                yield return ProbeWait.Seconds(LerpSettleSeconds);
            }
            TimeService.FrameTap = null;
            Emit(q + "reached", all);
            Emit(q + "ramp_cuts", TimeService.Current.CutCounter - cuts0);
            Row(q + "reasons", Reasons(s.Cuts));
            Emit(q + "ramping_frames", s.RampingFrames);
            Emit(q + "frames", s.Real.Count);
            Emit(q + "unhooked_frames", TimeService.UnhookedFrames - unhooked0);
        }

        private static int IndexOfRate(float[] table, double rate)
        {
            int index = -1;
            for (int i = 0; i < table.Length; i++)
            {
                if (Math.Abs(table[i] - rate) < 1e-3) index = i;
            }
            return index;
        }

        // One rate: set, wait, settle, one window of records; the rows.
        private IEnumerable<ProbeWait> TimeRate(string q, float[] table, double rate)
        {
            int index = -1;
            for (int i = 0; i < table.Length; i++)
            {
                if (Math.Abs(table[i] - rate) < 1e-3) index = i;
            }
            if (index < 0)
            {
                Row(q + "error", "no rate " + rate.ToString(CultureInfo.InvariantCulture) + " in the table");
                yield break;
            }
            TimeWarp.SetRate(index, true, false);
            foreach (ProbeWait w in scenes.WaitFor(() => TimeWarp.CurrentRateIsTargetRate && Math.Abs(TimeWarp.CurrentRate - rate) <= 1e-3 * rate,
                         TimeRateWaitSeconds)) yield return w;
            Emit(q + "rate_reached", scenes.Waited);
            yield return ProbeWait.Seconds(TimeSettleSeconds);
            var s = new TimeSamples();
            long cuts0 = TimeService.Current.CutCounter;
            int unhooked0 = TimeService.UnhookedFrames;
            TimeService.FrameTap = s.Add;
            yield return ProbeWait.Seconds(TimeWindowSeconds);
            TimeService.FrameTap = null;
            List<WindowFit> fits = LineFit.Windows(s.Real, s.Unity, s.Render, LineFit.WindowSeconds);
            double worstRms = double.NaN, increment = 0.0;
            foreach (WindowFit f in fits)
            {
                if (!double.IsNaN(f.RmsRelative)) worstRms = double.IsNaN(worstRms) ? f.RmsRelative : Math.Max(worstRms, f.RmsRelative);
                increment += f.MeanIncrement;
            }
            int frames = s.Real.Count;
            double span = frames > 1 ? s.Real[frames - 1] - s.Real[0] : double.NaN;
            Emit(q + "windows", fits.Count);
            Emit(q + "residual_max_rel", LineFit.WorstRelative(fits));
            Emit(q + "residual_rms_rel", worstRms);
            Emit(q + "mean_increment_s", fits.Count > 0 ? increment / fits.Count : double.NaN);
            Emit(q + "frames", frames);
            Emit(q + "fps", frames > 1 && span > 0.0 ? (frames - 1) / span : double.NaN);
            Emit(q + "steps", s.Steps);
            Emit(q + "cuts", TimeService.Current.CutCounter - cuts0);
            Emit(q + "unhooked_frames", TimeService.UnhookedFrames - unhooked0);
            Emit(q + "filtered_rate", s.Last.FilteredRate);
            Emit(q + "rate", s.Last.Rate);
            Emit(q + "class", (int)s.Last.RateClass);
            Row(q + "class_name", s.Last.RateClass.ToString());
            Row(q + "mode", s.Last.Mode.ToString());
            Emit(q + "step_delta_s", s.Last.StepDelta);
        }

        private static string RateLabel(double rate)
        {
            return rate.ToString("0", CultureInfo.InvariantCulture);
        }

        private static int Count(List<CutReason> cuts, CutReason reason)
        {
            int n = 0;
            foreach (CutReason c in cuts)
            {
                if (c == reason) n++;
            }
            return n;
        }

        private static string Reasons(List<CutReason> cuts)
        {
            if (cuts.Count == 0) return "none";
            var names = new List<string>();
            foreach (CutReason c in cuts) names.Add(c.ToString());
            return string.Join(", ", names.ToArray());
        }
    }
}
