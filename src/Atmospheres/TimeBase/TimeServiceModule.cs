using System;
using UnityEngine;

namespace ReDefinition.Atmospheres.TimeBase
{
    // I12 AS THE CONSUMERS READ IT (P10-v4 5 "I12 TIME": published once per frame in Update before all consumers, read-only, main
    // thread). Current is the frame's record (a value: copy it into a worker or GPU request). FrameTap is the test DLL's tap (K5's line
    // fit: every record exactly once). RaiseCut is for the cut reasons other packages own (SourceChanged, SeedChanged, DefinitionChanged);
    // SetSpeed is I11's viewer speed (NaN = off).
    internal static class TimeService
    {
        private static TimeCore core;

        internal static TimeRecord Current { get; private set; }

        internal static bool Running
        {
            get { return core != null; }
        }

        internal static Action<TimeRecord> FrameTap;

        // The step hooks set again (after each scene, and when Unity's steps ran without them).
        internal static int Rehooks { get; set; }

        internal static int UnhookedFrames
        {
            get { return core != null ? core.UnhookedFrames : 0; }
        }

        internal static void RaiseCut(CutReason reason)
        {
            if (core != null) core.RaiseCut(reason);
        }

        internal static void SetSpeed(double s)
        {
            if (core != null) core.SetSpeed(s);
        }

        // G6: the bound body's weather lattice for the rate classes (null: the reference lattice); the weather host alone sets it, with its generator
        internal static void SetLattice(WeatherLattice lattice)
        {
            if (core != null) core.Lattice = lattice;
        }

        internal static void Attach(TimeCore c)
        {
            core = c;
        }

        internal static void Detach(TimeCore c)
        {
            if (core == c) core = null;
        }

        internal static void Publish(TimeRecord r)
        {
            Current = r;
            Action<TimeRecord> tap = FrameTap;
            if (tap == null) return;
            try
            {
                tap(r);
            }
            catch (Exception e)
            {
                FrameTap = null;
                AtmospheresLog.Say("time service: the frame tap threw " + e.GetType().Name + " (" + e.Message + "); removed");
            }
        }
    }

    // THE I12 TIME SERVICE IN THE GAME (S0-PLAN P15; P10-v4 WP1, WP2). Module order 0: the first module the registry ticks in
    // ModuleRunner.Update, so the record stands before every consumer of the frame. It reads (all members checked against the installed
    // KSP 1.12 Assembly-CSharp, decompiled, and G0's census dump tests/data/census/dumps/full-time-members.json):
    //   per fixed step  Planetarium.fetch.time, fixedDeltaTime, timeScale, pause (Planetarium.FixedUpdate: `if (pause) return;
    //                   time += fixedDeltaTime * timeScale;`) at TimingManager's ObscenelyEarly and BetterLateThanNever fixed stages (the
    //                   stages G0 C13 measured the in-step UT change between);
    //   per frame       Planetarium.GetUniversalTime(), TimeWarp.CurrentRate (ramping), TimeWarp.fetch.tgt_rate (the target, set by
    //                   TimeWarp.setRate), TimeWarp.WarpMode (HIGH rails, LOW physics), FlightDriver.Pause, Time.time / fixedTime /
    //                   fixedDeltaTime (Alpha) and Time.realtimeSinceStartup;
    //   events          GameEvents.onGameSceneLoadRequested (HighLogic.SetLoadSceneEventsAndFlags), onLevelWasLoaded, onGameStatePostLoad
    //                   (QuickSaveLoad, the pause menus, MainMenu, FlightDriver.RevertToLaunch / RevertToPrelaunch),
    //                   OnRevertToLaunchFlightState and OnRevertToPrelaunchFlightState.
    // The main menu (and the loading screen) run the menu clock (no KSP UT there). TimingManager is rebuilt with a scene, so the step hooks
    // are set again after every level load, and every 30th frame while Unity's steps run without them.
    [AtmospheresModule(0)]
    internal sealed class TimeServiceModule : IAtmospheresModule
    {
        private TimeCore core;
        private TimingManager.UpdateAction onBegin, onEnd;
        private bool rehook = true;
        private bool hookCalled;
        private int missedTicks;
        private float lastFixedTime = float.NaN;

        public void Init()
        {
            Unsubscribe();
            core = new TimeCore();
            onBegin = OnStepBegin;
            onEnd = OnStepEnd;
            GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
            GameEvents.onLevelWasLoaded.Add(OnLevelWasLoaded);
            GameEvents.onGameStatePostLoad.Add(OnGameStatePostLoad);
            GameEvents.OnRevertToLaunchFlightState.Add(OnRevert);
            GameEvents.OnRevertToPrelaunchFlightState.Add(OnRevert);
            Hook();
            TimeService.Attach(core);
        }

        public void OnBodyChanged(CelestialBody oldBody, CelestialBody newBody)
        {
        }

        public void Tick(float dt)
        {
            float fixedTime = Time.fixedTime;
            bool stepsRan = !float.IsNaN(lastFixedTime) && fixedTime != lastFixedTime;
            lastFixedTime = fixedTime;
            if (rehook)
            {
                Hook();
            }
            else if (stepsRan && !hookCalled)
            {
                missedTicks++;
                if (missedTicks % 30 == 1) Hook();
            }
            hookCalled = false;

            Planetarium p = Planetarium.fetch;
            bool game = p != null && HighLogic.CurrentGame != null && HighLogic.LoadedScene != GameScenes.MAINMENU;
            TimeWarp tw = TimeWarp.fetch;
            double target = tw != null ? tw.tgt_rate : 1.0;
            var f = new FrameInput
            {
                Frame = Time.frameCount,
                RealTime = Time.realtimeSinceStartup,
                UnityTime = Time.time,
                UnityFixedTime = fixedTime,
                UnityFixedDelta = Time.fixedDeltaTime,
                HasGameClock = game,
                GameUt = game ? Planetarium.GetUniversalTime() : double.NaN,
                Rate = tw != null ? TimeWarp.CurrentRate : 1.0,
                TargetRate = target,
                Mode = tw == null || target <= 1.0 ? WarpMode.None : (TimeWarp.WarpMode == TimeWarp.Modes.LOW ? WarpMode.Physics : WarpMode.Rails),
                Paused = FlightDriver.Pause || (p != null && p.pause) || Time.timeScale == 0f,
                StepsRan = stepsRan,
            };
            TimeService.Publish(core.Publish(f));
        }

        public void Shutdown()
        {
            Unsubscribe();
            TimeService.Detach(core);
        }

        // --- the fixed steps -------------------------------------------------------------------------------------------------------------

        private void OnStepBegin()
        {
            hookCalled = true;
            Planetarium p = Planetarium.fetch;
            if (p == null) return;
            core.StepBegin(p.time, Delta(p));
        }

        private void OnStepEnd()
        {
            hookCalled = true;
            Planetarium p = Planetarium.fetch;
            if (p == null) return;
            core.StepEnd(p.time, Delta(p));
        }

        // KSP's own per-step delta: the expression Planetarium.FixedUpdate adds (nothing while paused).
        private static double Delta(Planetarium p)
        {
            return p.pause ? 0.0 : p.fixedDeltaTime * p.timeScale;
        }

        private void Hook()
        {
            rehook = false;
            if (onBegin == null) return;
            try
            {
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, onBegin);
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, onEnd);
                TimingManager.FixedUpdateAdd(TimingManager.TimingStage.ObscenelyEarly, onBegin);
                TimingManager.FixedUpdateAdd(TimingManager.TimingStage.BetterLateThanNever, onEnd);
                TimeService.Rehooks++;
            }
            catch (Exception)
            {
                // no TimingManager in this scene yet: Tick tries again
            }
        }

        private void Unhook()
        {
            if (onBegin == null) return;
            try
            {
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.ObscenelyEarly, onBegin);
                TimingManager.FixedUpdateRemove(TimingManager.TimingStage.BetterLateThanNever, onEnd);
            }
            catch (Exception)
            {
                // the scene's TimingManager is gone already
            }
        }

        // --- the events ------------------------------------------------------------------------------------------------------------------

        private void OnSceneLoadRequested(GameScenes scene)
        {
            if (core != null) core.SceneLoadRequested();
        }

        private void OnLevelWasLoaded(GameScenes scene)
        {
            if (core != null) core.LevelLoaded();
            rehook = true;
        }

        private void OnGameStatePostLoad(ConfigNode node)
        {
            if (core != null) core.GameStateLoaded(Time.realtimeSinceStartup);
        }

        private void OnRevert(FlightState state)
        {
            if (core != null) core.Reverted(Time.realtimeSinceStartup);
        }

        private void Unsubscribe()
        {
            GameEvents.onGameSceneLoadRequested.Remove(OnSceneLoadRequested);
            GameEvents.onLevelWasLoaded.Remove(OnLevelWasLoaded);
            GameEvents.onGameStatePostLoad.Remove(OnGameStatePostLoad);
            GameEvents.OnRevertToLaunchFlightState.Remove(OnRevert);
            GameEvents.OnRevertToPrelaunchFlightState.Remove(OnRevert);
            Unhook();
        }
    }
}
