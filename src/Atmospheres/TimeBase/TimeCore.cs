using System;

namespace ReDefinition.Atmospheres.TimeBase
{
    // What one frame gives the core: KSP's and Unity's clocks read by TimeServiceModule in Update (the tests give them directly).
    internal struct FrameInput
    {
        internal long Frame;
        // Time.realtimeSinceStartup (real seconds; the hysteresis and the menu clock) and Time.time (the line fit's axis)
        internal double RealTime;
        // Unity's clocks as floats, the way the main mod's StepInterpolator reads them (Alpha)
        internal float UnityTime;
        internal float UnityFixedTime;
        internal float UnityFixedDelta;
        // a game scene with KSP's UT (Planetarium.fetch present, not the main menu); false: loading screen, main menu
        internal bool HasGameClock;
        internal double GameUt;
        // TimeWarp.CurrentRate (ramping) and TimeWarp.fetch.tgt_rate (the target table rate); 1 where there is no TimeWarp
        internal double Rate;
        internal double TargetRate;
        internal WarpMode Mode;
        internal bool Paused;
        // Time.fixedTime moved since the last frame: Unity ran fixed steps (to tell a lost step hook from a jump)
        internal bool StepsRan;
    }

    // THE I12 TIME BASE (S0-PLAN P15; P10-v4 WP1 time service, WP2 cuts; I12 names per C28). Pure: no engine call, so the unit tests run
    // it with recorded or synthetic clocks. TimeServiceModule feeds it from KSP:
    //   StepBegin / StepEnd  at the start and the end of every fixed step (KSP's TimingManager stages ObscenelyEarly and
    //                        BetterLateThanNever; Planetarium.FixedUpdate adds fixedDeltaTime x timeScale to the UT between them, G0 C13
    //                        warp-*.json: utChangeInsideStep = utPerFixedStep at 1x, 4x, 1 000x, 100 000x)
    //   SceneLoadRequested / LevelLoaded / GameStateLoaded / Reverted  KSP's GameEvents (onGameSceneLoadRequested, onLevelWasLoaded,
    //                        onGameStatePostLoad, OnRevertToLaunch/PrelaunchFlightState)
    //   Publish              once per frame: the I12 record.
    //
    // THE CUT RULE (P10-v4 WP2, recheck N8): a legitimate UT change is a fixed step whose increment equals KSP's own per-step delta for
    // that step, read in the same step (no rate factor of ours anywhere). A TIME JUMP is a UT change outside a fixed step (the UT at a step's
    // start or at a frame differs from the last recorded value) or a step increment that differs from the delta by more than 1e-6 relative.
    // Two readings refine the rule, both from the installed KSP (decompiled Assembly-CSharp 1.12):
    //   (a) the delta is Planetarium's fixedDeltaTime x timeScale (0 while Planetarium.pause), read at BOTH ends of the step; the step is
    //       legitimate if its increment matches either reading. TimeWarp.FixedUpdate ramps timeScale once per step and its order against
    //       Planetarium.FixedUpdate is the game's script order, so the value Planetarium used is the start's or the end's reading.
    //   (b) the tolerance adds two ulps of the UT: Planetarium's own addition `time += delta` rounds to the UT's double spacing, which at
    //       UT 1e9 s is 1.2e-7 s, i.e. 6e-6 of a 0.02 s step (a 1e-6 relative tolerance alone would call every step at 1e9 s a jump).
    // CUTS: one per event, the most specific reason wins (Revert > GameLoaded > SceneLoaded > SourceChanged > SeedChanged >
    // DefinitionChanged > OverrideChanged > TimeJump). A scene load is held until KSP says the level was loaded (Phase Ready); a game load
    // or revert waits up to LoadGraceSeconds for the scene load that follows it in every load path of KSP (QuickSaveLoad, the pause menus,
    // MainMenu, FlightDriver.RevertToLaunch / RevertToPrelaunch: onGameStatePostLoad, then LoadScene), so a quickload is ONE GameLoaded
    // cut, not GameLoaded + SceneLoaded + TimeJump. Every jump while the scene loads is part of that one cut. Wherever the UT jumped, the
    // step history restarts at the new UT (RenderUt never interpolates across a jump; cuts that move no UT, such as OverrideChanged, keep
    // it). At a cut DeltaWeatherUt is 0 and the class is taken from the rate at once.
    internal sealed class TimeCore
    {
        internal const double StepTolerance = 1e-6;
        internal const double LoadGraceSeconds = 2.0;
        // The main menu's clock: a fixed epoch + real time since the menu opened, 1x (P10-v4 2.3; the epoch's value is not set by the plan)
        internal const double MenuEpochUt = 0.0;
        // The viewer's speed range (C17, I11: s in [0, 100 000])
        internal const double MaxSpeed = 100000.0;

        // the step history
        private bool haveLast;
        private double lastEndUt, prevStepUt, lastStepUt, stepDelta;
        private bool stepOpen;
        private double stepBeginUt, stepBeginDelta;
        private int stepsSinceFrame;

        // the cuts
        private CutReason pending = CutReason.None;
        private bool awaitingScene;
        private double awaitingSince = double.NaN;
        private bool requestedThisFrame;
        private ScenePhase phase = ScenePhase.Ready;
        private long cutCounter, gameResetCounter;

        // the weather time
        private bool speedOn;
        private double speed = double.NaN;
        private double ut0, renderUt0;
        private bool anchorPending;
        private double lastWeatherUt = double.NaN, lastRenderUt = double.NaN;

        private double menuSince = double.NaN;
        private readonly RateClassTracker classes = new RateClassTracker();

        // G6: the lattice of the body whose weather is bound (its class table; the reference lattice until a body binds). Set by the field
        // host at a bind; the next Update classes the rate on it.
        internal WeatherLattice Lattice
        {
            get { return classes.Lattice; }
            set { classes.Lattice = value ?? WeatherLattice.Reference; }
        }

        // Frames whose fixed steps ran with no step hook called (the hook lost with a scene's TimingManager): the time is taken over from
        // KSP's UT without a cut. Counted for the K5 rows.
        internal int UnhookedFrames { get; private set; }
        internal long CutCounter
        {
            get { return cutCounter; }
        }

        internal ScenePhase Phase
        {
            get { return phase; }
        }

        // --- the fixed steps ---------------------------------------------------------------------------------------------------------------

        // At the start of a fixed step (before Planetarium's): the UT and KSP's delta as they stand.
        internal void StepBegin(double ut, double delta)
        {
            if (double.IsNaN(ut)) return;
            if (haveLast && ut != lastEndUt) Raise(CutReason.TimeJump);
            stepOpen = true;
            stepBeginUt = ut;
            stepBeginDelta = delta;
        }

        // At the end of a fixed step (after Planetarium's): the UT and KSP's delta as they stand.
        internal void StepEnd(double ut, double delta)
        {
            if (double.IsNaN(ut))
            {
                stepOpen = false;
                return;
            }
            bool known = stepOpen || haveLast;
            double from = stepOpen ? stepBeginUt : (haveLast ? lastEndUt : ut);
            double increment = ut - from;
            bool legitimate = !known || Matches(increment, delta, ut) || (stepOpen && Matches(increment, stepBeginDelta, ut));
            if (legitimate)
            {
                prevStepUt = known ? from : ut;
            }
            else
            {
                Raise(CutReason.TimeJump);
                prevStepUt = ut;
            }
            lastStepUt = ut;
            stepDelta = legitimate ? increment : 0.0;
            lastEndUt = ut;
            haveLast = true;
            stepOpen = false;
            stepsSinceFrame++;
        }

        // An increment KSP's own delta explains: within 1e-6 relative plus two ulps of the UT (reading (b) above); a zero delta allows only
        // a zero increment (up to the same rounding).
        internal static bool Matches(double increment, double delta, double ut)
        {
            if (double.IsNaN(increment) || double.IsNaN(delta)) return false;
            double tolerance = StepTolerance * Math.Abs(delta) + 2.0 * Ulp(ut);
            return Math.Abs(increment - delta) <= tolerance;
        }

        // The spacing of doubles at x (the distance to the next larger magnitude).
        internal static double Ulp(double x)
        {
            double a = Math.Abs(x);
            if (double.IsNaN(a) || double.IsInfinity(a)) return double.NaN;
            long bits = BitConverter.DoubleToInt64Bits(a);
            return BitConverter.Int64BitsToDouble(bits + 1) - a;
        }

        // --- the scene and game events -------------------------------------------------------------------------------------------------------

        internal void SceneLoadRequested()
        {
            phase = ScenePhase.Leaving;
            requestedThisFrame = true;
            awaitingScene = false;
            Raise(CutReason.SceneLoaded);
        }

        internal void LevelLoaded()
        {
            phase = ScenePhase.Ready;
        }

        // onGameStatePostLoad: a save, a quicksave or a revert's state was loaded.
        internal void GameStateLoaded(double realTime)
        {
            Raise(CutReason.GameLoaded);
            if (phase == ScenePhase.Ready)
            {
                awaitingScene = true;
                awaitingSince = realTime;
            }
        }

        // OnRevertToLaunchFlightState / OnRevertToPrelaunchFlightState (fired right after onGameStatePostLoad).
        internal void Reverted(double realTime)
        {
            Raise(CutReason.Revert);
            if (phase == ScenePhase.Ready && !awaitingScene)
            {
                awaitingScene = true;
                awaitingSince = realTime;
            }
        }

        // A cut another package owns (SourceChanged, SeedChanged, DefinitionChanged), emitted with the next record.
        internal void RaiseCut(CutReason reason)
        {
            if (reason == CutReason.None) return;
            Raise(reason);
        }

        // THE VIEWER'S SPEED OVERRIDE (P10-v4 2.6, I11): WeatherUt = Ut0 + s x (RenderUt - RenderUt0), s in [0, MaxSpeed]; NaN switches
        // it off. Every toggle or change is an OverrideChanged cut; WeatherUt goes on from the value last shown (Ut0 = the last WeatherUt).
        internal void SetSpeed(double s)
        {
            if (!double.IsNaN(s) && (s < 0.0 || s > MaxSpeed)) throw new ArgumentOutOfRangeException("s", "the viewer's speed is 0..100 000 (C17)");
            bool on = !double.IsNaN(s);
            if (on == speedOn && (!on || s == speed)) return;
            speedOn = on;
            speed = s;
            anchorPending = true;
            Raise(CutReason.OverrideChanged);
        }

        private void Raise(CutReason reason)
        {
            if (Priority(reason) > Priority(pending)) pending = reason;
            // LOAD PATH (check F3): a content change is kept beside the winning reason
            if (reason == CutReason.SeedChanged || reason == CutReason.DefinitionChanged || reason == CutReason.SourceChanged) pendingContent = true;
        }

        private bool pendingContent;

        internal static int Priority(CutReason reason)
        {
            switch (reason)
            {
                case CutReason.Revert: return 8;
                case CutReason.GameLoaded: return 7;
                case CutReason.SceneLoaded: return 6;
                case CutReason.SourceChanged: return 5;
                case CutReason.SeedChanged: return 4;
                case CutReason.DefinitionChanged: return 3;
                case CutReason.OverrideChanged: return 2;
                case CutReason.TimeJump: return 1;
                default: return 0;
            }
        }

        // --- the frame --------------------------------------------------------------------------------------------------------------------

        // Alpha exactly as the main mod's StepInterpolator computes it (float arithmetic, Mathf.Clamp01's clamp).
        internal static float AlphaOf(float time, float fixedTime, float fixedDelta)
        {
            if (!(fixedDelta > 0f)) return 1f;
            float a = (time - fixedTime) / fixedDelta;
            return a < 0f ? 0f : (a > 1f ? 1f : a);
        }

        internal TimeRecord Publish(FrameInput f)
        {
            var r = new TimeRecord
            {
                Frame = f.Frame,
                RealTime = f.RealTime,
                UnityTime = f.UnityTime,
                Rate = f.HasGameClock ? f.Rate : 1.0,
                Mode = f.HasGameClock ? f.Mode : WarpMode.None,
                Paused = f.HasGameClock && f.Paused,
                Steps = stepsSinceFrame,
                Speed = speedOn ? speed : double.NaN,
            };
            r.FilteredRate = f.HasGameClock && f.TargetRate > 0.0 && !double.IsInfinity(f.TargetRate) ? f.TargetRate : 1.0;

            if (phase == ScenePhase.Leaving && !requestedThisFrame) phase = ScenePhase.Loading;
            requestedThisFrame = false;
            r.Phase = phase;

            if (!f.HasGameClock)
            {
                // the main menu or the loading screen: the menu clock, no step history (P10-v4 2.3)
                if (double.IsNaN(menuSince)) menuSince = f.RealTime;
                double menuUt = MenuEpochUt + (f.RealTime - menuSince);
                haveLast = false;
                stepOpen = false;
                prevStepUt = lastStepUt = menuUt;
                stepDelta = 0.0;
                r.MenuClock = true;
                r.GameUt = menuUt;
                r.Alpha = 1f;
            }
            else
            {
                menuSince = double.NaN;
                if (!haveLast)
                {
                    Resync(f.GameUt);
                }
                else if (f.GameUt != lastEndUt)
                {
                    if (pending != CutReason.None)
                    {
                        // a cut is due (a scene load, a game load): it restarts the history at this UT anyway
                    }
                    else if (f.StepsRan && stepsSinceFrame == 0)
                    {
                        // Unity ran steps no hook saw: the hook is lost (a new scene's TimingManager); taken over without a cut
                        UnhookedFrames++;
                    }
                    else
                    {
                        Raise(CutReason.TimeJump);
                    }
                    Resync(f.GameUt);
                }
                r.GameUt = f.GameUt;
                r.Alpha = AlphaOf(f.UnityTime, f.UnityFixedTime, f.UnityFixedDelta);
            }
            stepsSinceFrame = 0;

            // the cut of this frame, if any is due
            bool graceOver = !awaitingScene || f.RealTime - awaitingSince >= LoadGraceSeconds;
            if (pending != CutReason.None && phase == ScenePhase.Ready && graceOver)
            {
                r.Cut = pending;
                r.ContentChanged = pendingContent;
                pending = CutReason.None;
                pendingContent = false;
                awaitingScene = false;
                cutCounter++;
                if (r.Cut == CutReason.GameLoaded || r.Cut == CutReason.Revert) gameResetCounter++;
                classes.Reset();
                anchorPending = true;
            }
            r.CutCounter = cutCounter;
            r.GameResetCounter = gameResetCounter;

            r.UtPrevStep = prevStepUt;
            r.UtLastStep = lastStepUt;
            r.StepDelta = stepDelta;
            r.RenderUt = r.MenuClock ? r.GameUt : prevStepUt + r.Alpha * (lastStepUt - prevStepUt);

            // the weather time
            if (anchorPending)
            {
                anchorPending = false;
                ut0 = r.Cut == CutReason.OverrideChanged && !double.IsNaN(lastWeatherUt) ? lastWeatherUt : r.RenderUt;
                renderUt0 = r.Cut == CutReason.OverrideChanged && !double.IsNaN(lastRenderUt) ? lastRenderUt : r.RenderUt;
            }
            r.WeatherUt = speedOn ? ut0 + speed * (r.RenderUt - renderUt0) : r.RenderUt;
            // 0 at a cut, and also while a cut is pending or the scene is not Ready (DECISIONS D-P15-1 (5)): the frames between an event and
            // its held cut may resync to a new UT, and a consumer filtering DeltaWeatherUt must not see that jump
            bool held = pending != CutReason.None || phase != ScenePhase.Ready;
            r.DeltaWeatherUt = r.Cut != CutReason.None || held || double.IsNaN(lastWeatherUt) ? 0.0 : r.WeatherUt - lastWeatherUt;
            lastWeatherUt = r.WeatherUt;
            lastRenderUt = r.RenderUt;

            // the rate class: from the target rate (x s under the speed override; the class follows s, I11)
            classes.Update(f.RealTime, speedOn ? speed * r.FilteredRate : r.FilteredRate);
            r.RateClass = classes.Current;
            r.PrefetchClass = classes.Prefetch;
            r.ClassChanged = classes.Changed;
            r.ClassChangeNeedsBlend = classes.ChangeNeedsBlend;
            return r;
        }

        // The step history restarts at a UT: no interpolation across it.
        private void Resync(double ut)
        {
            haveLast = true;
            stepOpen = false;
            lastEndUt = ut;
            prevStepUt = ut;
            lastStepUt = ut;
            stepDelta = 0.0;
        }
    }
}
