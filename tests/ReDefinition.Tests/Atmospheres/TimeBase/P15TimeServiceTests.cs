using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Tests.Atmospheres.TimeBaseTests
{
    // S0 P15 (I12 TIME SERVICE AND RATE CLASSES; P10-v4 WP1, WP2, 2.2, 5 I12): the cut rules for scene load, game load (quickload),
    // revert and time jump; no cut at any rate change; RenderUt, WeatherUt, DeltaWeatherUt in double; the class table and its
    // transitions; the line fit the K5 rows use. The clocks come from KspClock, a small model of Unity's fixed-step loop and KSP's
    // Planetarium.FixedUpdate (time += fixedDeltaTime x timeScale between TimingManager's ObscenelyEarly and BetterLateThanNever stages, as
    // G0 C13 measured). Each test names what it decides.
    [TestClass]
    public class P15TimeServiceTests
    {
        // Unity's loop and KSP's clock: frames of real dt; fixed steps while fixedTime + fixedDelta <= time (Unity's rule); per step the
        // core's StepBegin, KSP's increment, StepEnd. TimeWarp's ramp of timeScale happens inside a step, before or after Planetarium's
        // addition (the game's script order is unknown to us: both are tested).
        private sealed class KspClock
        {
            internal readonly TimeCore Core = new TimeCore();
            internal double Ut;
            internal float Time = 100f, FixedTime = 100f, FixedDelta = 0.02f, UnityScale = 1f;
            internal double PlanetariumDelta = 0.02, TimeScale = 1.0, TargetRate = 1.0, Rate = 1.0;
            internal bool Paused, GameClock = true, Hooked = true, TimeWarpAfterPlanetarium = true;
            internal double Real = 50.0;
            internal long Frame;
            // a timeScale TimeWarp sets inside the next steps (its Lerp), NaN = none
            internal Func<double> RampNext;
            internal readonly List<TimeRecord> Records = new List<TimeRecord>();

            internal KspClock(double ut)
            {
                Ut = ut;
            }

            internal double Delta()
            {
                return Paused ? 0.0 : PlanetariumDelta * TimeScale;
            }

            internal TimeRecord Frame1(double dtReal = 1.0 / 48.0)
            {
                Real += dtReal;
                float before = FixedTime;
                Time += (float)(dtReal * UnityScale);
                while (FixedTime + FixedDelta <= Time)
                {
                    FixedTime += FixedDelta;
                    if (Hooked) Core.StepBegin(Ut, Delta());
                    if (!TimeWarpAfterPlanetarium) Ramp();
                    Ut += Delta();
                    if (TimeWarpAfterPlanetarium) Ramp();
                    if (Hooked) Core.StepEnd(Ut, Delta());
                }
                var f = new FrameInput
                {
                    Frame = ++Frame,
                    RealTime = Real,
                    UnityTime = Time,
                    UnityFixedTime = FixedTime,
                    UnityFixedDelta = FixedDelta,
                    HasGameClock = GameClock,
                    GameUt = GameClock ? Ut : double.NaN,
                    Rate = Rate,
                    TargetRate = TargetRate,
                    Mode = TargetRate > 1.0 ? WarpMode.Rails : WarpMode.None,
                    Paused = Paused,
                    StepsRan = FixedTime != before,
                };
                TimeRecord r = Core.Publish(f);
                Records.Add(r);
                return r;
            }

            private void Ramp()
            {
                if (RampNext == null) return;
                double next = RampNext();
                if (!double.IsNaN(next))
                {
                    TimeScale = next;
                    Rate = next;
                }
            }

            internal void Frames(int n, double dtReal = 1.0 / 48.0)
            {
                for (int i = 0; i < n; i++) Frame1(dtReal);
            }

            internal int Cuts(int from = 0)
            {
                int c = 0;
                for (int i = from; i < Records.Count; i++)
                {
                    if (Records[i].Cut != CutReason.None) c++;
                }
                return c;
            }

            // A rails rate set at once (TimeWarp.SetRate instant): target, current and Planetarium's timeScale.
            internal void Rails(double rate)
            {
                TargetRate = rate;
                Rate = rate;
                TimeScale = rate;
            }
        }

        // a clock past its first frame (the history started) with the start-up cut taken
        private static KspClock Running(double ut = 1.0e5)
        {
            var k = new KspClock(ut);
            k.Frames(5);
            return k;
        }

        // --- RenderUt, the step rule, time in double ----------------------------------------------------------------------------------------

        [TestMethod]
        public void RenderUtIsThePreviousStepPlusAlphaOfTheLastStepAndLiesOnALine()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Frames(240);
            var real = new List<double>();
            var x = new List<double>();
            var y = new List<double>();
            for (int i = from; i < k.Records.Count; i++)
            {
                TimeRecord r = k.Records[i];
                Assert.AreEqual(CutReason.None, r.Cut, "steady 1x: no cut");
                Assert.AreEqual(r.UtPrevStep + r.Alpha * (r.UtLastStep - r.UtPrevStep), r.RenderUt, 0.0, "RenderUt = UtPrevStep + Alpha x (UtLastStep - UtPrevStep)");
                Assert.AreEqual(r.RenderUt, r.WeatherUt, 0.0, "WeatherUt = RenderUt without an override");
                real.Add(r.RealTime);
                x.Add(r.UnityTime);
                y.Add(r.RenderUt);
            }
            List<WindowFit> fits = LineFit.Windows(real, x, y, 1.0);
            Assert.IsTrue(fits.Count >= 4, "4 full windows in 5 s");
            Assert.IsTrue(LineFit.WorstRelative(fits) < 0.002, "interpolated RenderUt is a line in Time.time to float precision, " + LineFit.WorstRelative(fits));
        }

        [TestMethod]
        public void AlphaIsTheMainModsStepInterpolatorAlpha()
        {
            Assert.AreEqual(0.5f, TimeCore.AlphaOf(0.01f, 0f, 0.02f), 1e-6f);
            Assert.AreEqual(((100.01f - 100.0f) / 0.02f), TimeCore.AlphaOf(100.01f, 100.0f, 0.02f), "the float arithmetic of StepInterpolator, bit for bit");
            Assert.AreEqual(0f, TimeCore.AlphaOf(99.9f, 100.0f, 0.02f), "clamped at 0 (Mathf.Clamp01)");
            Assert.AreEqual(1f, TimeCore.AlphaOf(100.5f, 100.0f, 0.02f), "clamped at 1");
            Assert.AreEqual(1f, TimeCore.AlphaOf(100.5f, 100.0f, 0f), "no fixed delta: 1 (StepInterpolator)");
        }

        [TestMethod]
        public void SteppedUtWithoutInterpolationFailsTheLineFitBar()
        {
            // the bar can tell: KSP's raw UT per frame (50 Hz steps at 48 fps) is far off the line, RenderUt is on it
            KspClock k = Running();
            int from = k.Records.Count;
            k.Frames(240);
            var real = new List<double>();
            var x = new List<double>();
            var stepped = new List<double>();
            for (int i = from; i < k.Records.Count; i++)
            {
                real.Add(k.Records[i].RealTime);
                x.Add(k.Records[i].UnityTime);
                stepped.Add(k.Records[i].GameUt);
            }
            Assert.IsTrue(LineFit.WorstRelative(LineFit.Windows(real, x, stepped, 1.0)) > 0.2, "the stepped UT misses the 2 % bar by far");
        }

        [TestMethod]
        public void AtUt1e9TheStepsAreNoJumpsAndTheTimeStaysInDouble()
        {
            KspClock k = Running(1.0e9);
            int from = k.Records.Count;
            k.Frames(240);
            Assert.AreEqual(0, k.Cuts(from), "KSP's own rounding of time += 0.02 at 1e9 s (ulp 1.2e-7 s) is no jump");
            TimeRecord a = k.Records[from], b = k.Records[k.Records.Count - 1];
            Assert.AreEqual(1.0e9, a.RenderUt, 10.0);
            Assert.IsTrue(b.RenderUt - a.RenderUt > 4.9 && b.RenderUt - a.RenderUt < 5.1, "5 s of 1x resolved at 1e9 s");
            Assert.IsTrue(b.StepDelta > 0.0199 && b.StepDelta < 0.0201, "the step increment in double at 1e9 s");
        }

        [TestMethod]
        public void TheStepToleranceIsRelativePlusTwoUlps()
        {
            Assert.IsTrue(TimeCore.Matches(0.02 + 1e-9, 0.02, 1.0), "within 1e-6 relative");
            Assert.IsFalse(TimeCore.Matches(0.02 + 1e-6, 0.02, 1.0), "5e-5 relative at UT 1 s is a jump");
            Assert.IsTrue(TimeCore.Matches(0.02 + 2e-7, 0.02, 1.0e9), "two ulps of 1e9 s (2.4e-7 s)");
            Assert.IsFalse(TimeCore.Matches(0.021, 0.02, 1.0e9), "a millisecond at 1e9 s is a jump");
            Assert.IsTrue(TimeCore.Matches(0.0, 0.0, 1.0e5), "paused: no increment");
            Assert.IsFalse(TimeCore.Matches(0.02, 0.0, 1.0e5), "an increment while paused is a jump");
            Assert.AreEqual(1.1920928955078125e-7, TimeCore.Ulp(1.0e9), 0.0);
        }

        // --- no cut at rate changes (P10-v4 WP2 T4: ZERO cuts over a ramp 1x -> 100 000x -> 1x and physics 1x -> 4x -> 1x) ------------------

        [TestMethod]
        public void ARailsRampWithKspsLerpIsNoCutInEitherScriptOrder()
        {
            foreach (bool after in new[] { true, false })
            {
                KspClock k = Running();
                k.TimeWarpAfterPlanetarium = after;
                int from = k.Records.Count;
                foreach (double target in new[] { 1000.0, 100000.0, 1.0 })
                {
                    // TimeWarp.FixedUpdate: curr_rate = Lerp(last_rate, tgt_rate, Time.time - LerpStartTime), one value per step
                    double start = k.TimeScale;
                    k.TargetRate = target;
                    int step = 0;
                    k.RampNext = () =>
                    {
                        step++;
                        double t = Math.Min(1.0, step * 0.02);
                        return start + (target - start) * t;
                    };
                    k.Frames(96);
                    k.RampNext = null;
                    k.Frames(48);
                }
                Assert.AreEqual(0, k.Cuts(from), "no cut over 1x -> 1 000x -> 100 000x -> 1x (TimeWarp " + (after ? "after" : "before") + " Planetarium)");
                Assert.AreEqual(1.0, k.Records[k.Records.Count - 1].FilteredRate);
            }
        }

        [TestMethod]
        public void PhysicsWarpFourIsNoCut()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            // TimeWarp.updateRate in LOW mode: Planetarium.TimeScale 4, Time.timeScale 4, Time.fixedDeltaTime 0.08
            k.UnityScale = 4f;
            k.FixedDelta = 0.08f;
            k.TimeScale = 4.0;
            k.TargetRate = 4.0;
            k.Rate = 4.0;
            k.Frames(240);
            k.UnityScale = 1f;
            k.FixedDelta = 0.02f;
            k.TimeScale = 1.0;
            k.TargetRate = 1.0;
            k.Rate = 1.0;
            k.Frames(240);
            Assert.AreEqual(0, k.Cuts(from), "1x -> 4x -> 1x physics warp");
            TimeRecord r = k.Records[from + 200];
            Assert.AreEqual(0.08, r.StepDelta, 1e-9, "4x: 0.08 s UT per step (G0 C13)");
            Assert.AreEqual(RateClass.R0, r.RateClass);
        }

        [TestMethod]
        public void PausedStepsAreNoJump()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Paused = true;
            k.Frames(48);
            k.Paused = false;
            k.Frames(48);
            Assert.AreEqual(0, k.Cuts(from), "Planetarium.pause: no increment, no cut");
        }

        // --- the cuts -----------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void AUtChangeOutsideAStepIsExactlyOneTimeJumpCut()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Ut -= 3600.0;                   // e.g. Planetarium.SetUniversalTime between frames
            k.Frames(48);
            Assert.AreEqual(1, k.Cuts(from));
            TimeRecord cut = k.Records.Find(r => r.Cut != CutReason.None);
            Assert.AreEqual(CutReason.TimeJump, cut.Cut);
            Assert.IsTrue(cut.ResetsState, "I13c OnStateReset on a TimeJump");
            Assert.AreEqual(0.0, cut.DeltaWeatherUt, "DeltaWeatherUt is 0 at a cut");
            Assert.IsTrue(cut.RenderUt >= cut.GameUt - cut.StepDelta - 1e-9 && cut.RenderUt <= cut.GameUt, "no interpolation across the jump: RenderUt within the last step after it");
        }

        [TestMethod]
        public void AStepWhoseIncrementIsNotKspsDeltaIsATimeJump()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Core.StepBegin(k.Ut, 0.02);
            k.Ut += 0.5;                      // the step moved the UT by more than its own delta (a mod setting UT inside a step)
            k.Core.StepEnd(k.Ut, 0.02);
            k.Frames(10);
            Assert.AreEqual(1, k.Cuts(from));
            Assert.AreEqual(CutReason.TimeJump, k.Records[from].Cut);
        }

        [TestMethod]
        public void ASceneSwitchIsOneSceneLoadedCutWhenTheLevelIsLoaded()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Core.SceneLoadRequested();
            TimeRecord leaving = k.Frame1();
            Assert.AreEqual(ScenePhase.Leaving, leaving.Phase);
            Assert.AreEqual(CutReason.None, leaving.Cut, "held until the level is loaded");
            k.Frames(20);
            Assert.AreEqual(ScenePhase.Loading, k.Records[k.Records.Count - 1].Phase);
            k.Core.LevelLoaded();
            k.Frames(48);
            Assert.AreEqual(1, k.Cuts(from));
            TimeRecord cut = k.Records.Find(r => r.Cut != CutReason.None);
            Assert.AreEqual(CutReason.SceneLoaded, cut.Cut);
            Assert.AreEqual(ScenePhase.Ready, cut.Phase);
            Assert.IsFalse(cut.ResetsState, "a scene switch keeps the weather state (P10-v4 2.3)");
        }

        [TestMethod]
        public void AQuickloadIsExactlyOneGameLoadedCut()
        {
            KspClock k = Running(2.0e6);
            int from = k.Records.Count;
            // QuickSaveLoad: onGameStatePostLoad, then FlightDriver.StartAndFocusVessel -> HighLogic.LoadScene(FLIGHT)
            k.Core.GameStateLoaded(k.Real);
            k.Core.SceneLoadRequested();
            k.Frames(5);
            k.Ut = 1.5e6;                     // the saved UT (FlightState.Load -> Planetarium.SetUniversalTime) while the scene loads
            k.Frames(30);
            k.Core.LevelLoaded();
            k.Frames(96);
            Assert.AreEqual(1, k.Cuts(from), "one cut, not GameLoaded + SceneLoaded + TimeJump");
            TimeRecord cut = k.Records.Find(r => r.Cut != CutReason.None);
            Assert.AreEqual(CutReason.GameLoaded, cut.Cut);
            Assert.IsTrue(cut.ResetsState);
            Assert.AreEqual(1.5e6, cut.RenderUt, 1.0, "the sky after the cut is the state of the loaded UT");
        }

        [TestMethod]
        public void ARevertIsExactlyOneRevertCut()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            // FlightDriver.RevertToLaunch: onGameStatePostLoad, OnRevertToLaunchFlightState, HighLogic.LoadScene(FLIGHT)
            k.Core.GameStateLoaded(k.Real);
            k.Core.Reverted(k.Real);
            k.Core.SceneLoadRequested();
            k.Frames(10);
            k.Ut -= 120.0;
            k.Frames(10);
            k.Core.LevelLoaded();
            k.Frames(48);
            Assert.AreEqual(1, k.Cuts(from));
            Assert.AreEqual(CutReason.Revert, k.Records.Find(r => r.Cut != CutReason.None).Cut);
        }

        // AUDIT 2026-12-21 H4: the field host takes game-state resets (rev 4 C.1 initial events) by TimeRecord.GameResetCounter, so a
        // frame it misses does not lose one. Counted: GameLoaded and Revert cuts; not: a scene switch, a time jump
        [TestMethod]
        public void GameLoadsAndRevertsAreCountedScenesAndJumpsAreNot()
        {
            KspClock k = Running();
            Assert.AreEqual(0, k.Records[k.Records.Count - 1].GameResetCounter);
            // a scene switch (flight -> KSC)
            k.Core.SceneLoadRequested();
            k.Frames(5);
            k.Core.LevelLoaded();
            k.Frames(5);
            // a time jump
            k.Ut += 1000.0;
            k.Frames(5);
            Assert.AreEqual(0, k.Records[k.Records.Count - 1].GameResetCounter, "scene switch and jump are no game-state reset");
            // a revert
            k.Core.GameStateLoaded(k.Real);
            k.Core.Reverted(k.Real);
            k.Core.SceneLoadRequested();
            k.Frames(10);
            k.Ut -= 120.0;
            k.Core.LevelLoaded();
            k.Frames(10);
            TimeRecord revert = k.Records.FindLast(r => r.Cut != CutReason.None);
            Assert.AreEqual(CutReason.Revert, revert.Cut);
            Assert.AreEqual(1, revert.GameResetCounter, "counted in the cut's own frame");
            // a quickload
            k.Core.GameStateLoaded(k.Real);
            k.Core.SceneLoadRequested();
            k.Frames(5);
            k.Core.LevelLoaded();
            k.Frames(10);
            Assert.AreEqual(CutReason.GameLoaded, k.Records.FindLast(r => r.Cut != CutReason.None).Cut);
            Assert.AreEqual(2, k.Records[k.Records.Count - 1].GameResetCounter, "and kept in every later record");
        }

        [TestMethod]
        public void AGameLoadWaitsForItsSceneLoadAndIsEmittedAloneAfterTheGrace()
        {
            // the load paths fire onGameStatePostLoad and then LoadScene; a frame between them must not make two cuts
            KspClock k = Running();
            int from = k.Records.Count;
            k.Core.GameStateLoaded(k.Real);
            k.Frames(3);
            Assert.AreEqual(0, k.Cuts(from), "held while the scene load may still follow");
            k.Core.SceneLoadRequested();
            k.Frames(5);
            k.Core.LevelLoaded();
            k.Frames(10);
            Assert.AreEqual(1, k.Cuts(from), "one cut for the load and its scene load");
            Assert.AreEqual(CutReason.GameLoaded, k.Records.Find(r => r.Cut != CutReason.None).Cut);

            // a load with no scene load after it: emitted alone once the grace is over
            int from2 = k.Records.Count;
            k.Core.GameStateLoaded(k.Real);
            k.Frames((int)(TimeCore.LoadGraceSeconds * 48) + 10);
            Assert.AreEqual(1, k.Cuts(from2));
            TimeRecord alone = k.Records.FindLast(r => r.Cut != CutReason.None);
            Assert.AreEqual(CutReason.GameLoaded, alone.Cut);
            Assert.IsTrue(alone.RealTime - k.Records[from2].RealTime >= TimeCore.LoadGraceSeconds - 1.0 / 48.0, "not before the grace");
        }

        [TestMethod]
        public void LostStepHooksAreTakenOverWithoutACut()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Hooked = false;
            k.Frames(20);
            k.Hooked = true;
            k.Frames(20);
            Assert.AreEqual(0, k.Cuts(from), "steps no hook saw are no jump");
            Assert.IsTrue(k.Core.UnhookedFrames > 0, "counted for the K5 rows");
        }

        [TestMethod]
        public void TheMainMenuRunsTheMenuClockAndLeavingItIsACut()
        {
            var k = new KspClock(0.0) { GameClock = false };
            k.Frames(48);
            TimeRecord menu = k.Records[k.Records.Count - 1];
            Assert.IsTrue(menu.MenuClock);
            Assert.AreEqual(TimeCore.MenuEpochUt + (48 - 1) / 48.0, menu.RenderUt, 1e-9, "fixed epoch + real time since the menu opened, 1x");
            Assert.AreEqual(1.0, menu.FilteredRate);
            int from = k.Records.Count;
            k.Core.SceneLoadRequested();
            k.Frames(3);
            k.GameClock = true;
            k.Ut = 5.0e5;
            k.Core.LevelLoaded();
            k.Frames(48);
            Assert.AreEqual(1, k.Cuts(from), "leaving the menu into a game is one cut");
            Assert.AreEqual(5.0e5, k.Records[k.Records.Count - 1].RenderUt, 2.0);
        }

        [TestMethod]
        public void CutsOfOneEventCollapseToTheMostSpecificReason()
        {
            Assert.IsTrue(TimeCore.Priority(CutReason.Revert) > TimeCore.Priority(CutReason.GameLoaded));
            Assert.IsTrue(TimeCore.Priority(CutReason.GameLoaded) > TimeCore.Priority(CutReason.SceneLoaded));
            Assert.IsTrue(TimeCore.Priority(CutReason.SceneLoaded) > TimeCore.Priority(CutReason.TimeJump));
            KspClock k = Running();
            int from = k.Records.Count;
            k.Core.RaiseCut(CutReason.SourceChanged);
            k.Ut += 50.0;
            k.Frames(5);
            Assert.AreEqual(1, k.Cuts(from), "a source switch and a jump in the same frame: one cut");
            Assert.AreEqual(CutReason.SourceChanged, k.Records[from].Cut);
            Assert.AreEqual(k.Records[from].CutCounter, k.Records[from - 1].CutCounter + 1, "CutCounter counts cuts");
            Assert.IsTrue(k.Records[from].ContentChanged, "a source switch changes the content");
        }

        // LOAD PATH check F3: a load that also changes the seed is ONE GameLoaded cut (the more specific reason wins) that still says its
        // content changed, so the generator's keep rule (RdfKeyframePlan.KeepsAcrossCut) cannot keep old-content keyframes behind it
        [TestMethod]
        public void AContentChangeRaisedWithAGameLoadIsKeptBesideTheWinningReason()
        {
            KspClock k = Running();
            int from = k.Records.Count;
            k.Core.GameStateLoaded(k.Real);
            k.Core.RaiseCut(CutReason.SeedChanged);
            k.Frames(150);
            Assert.AreEqual(1, k.Cuts(from), "one cut");
            TimeRecord cut = default(TimeRecord);
            for (int i = from; i < k.Records.Count; i++)
                if (k.Records[i].Cut != CutReason.None) cut = k.Records[i];
            Assert.AreEqual(CutReason.GameLoaded, cut.Cut);
            Assert.IsTrue(cut.ContentChanged);
            // a plain load: no content change, and the flag does not stay for the next cut
            from = k.Records.Count;
            k.Core.GameStateLoaded(k.Real);
            k.Frames(150);
            for (int i = from; i < k.Records.Count; i++)
                if (k.Records[i].Cut != CutReason.None) Assert.IsFalse(k.Records[i].ContentChanged);
        }

        [TestMethod]
        public void DeltaWeatherUtIsZeroWhileACutIsPendingOrTheSceneIsNotReady()
        {
            // D-P15-1 (5), P15-CHECK C4: the quickload sequence; the UT set back during Loading must not reach DeltaWeatherUt
            KspClock k = Running(2.0e6);
            int from = k.Records.Count;
            k.Core.GameStateLoaded(k.Real);
            k.Core.SceneLoadRequested();
            k.Frames(5);
            k.Ut = 1.0e6;
            k.Frames(30);
            k.Core.LevelLoaded();
            k.Frames(48);
            bool cutSeen = false;
            for (int i = from; i < k.Records.Count; i++)
            {
                TimeRecord r = k.Records[i];
                if (r.Cut != CutReason.None) cutSeen = true;
                if (!cutSeen)
                {
                    Assert.AreEqual(0.0, r.DeltaWeatherUt, 0.0, "frame " + i + " (" + r.Phase + "): 0 while the cut is held");
                }
                else if (r.Cut == CutReason.None)
                {
                    Assert.AreEqual(r.WeatherUt - k.Records[i - 1].WeatherUt, r.DeltaWeatherUt, 1e-9, "after the cut: the frame's change");
                    Assert.IsTrue(r.DeltaWeatherUt > 0.0 && r.DeltaWeatherUt < 0.05, "1x after the cut");
                }
            }
            Assert.IsTrue(cutSeen);

            // the grace path: a game load whose scene load has not come yet
            int from2 = k.Records.Count;
            k.Core.GameStateLoaded(k.Real);
            k.Frames(10);
            for (int i = from2; i < k.Records.Count; i++) Assert.AreEqual(0.0, k.Records[i].DeltaWeatherUt, 0.0, "pending in the grace");
        }

        [TestMethod]
        public void TheLoadingFramesFollowKspsUtWithoutACutAndWithoutADelta()
        {
            // P15-CHECK gap (a): the frames between the request and Ready
            KspClock k = Running();
            int from = k.Records.Count;
            k.Core.SceneLoadRequested();
            k.Frames(10);
            k.Ut += 7200.0;                   // a scene's own UT setting while it loads
            k.Frames(10);
            for (int i = from; i < k.Records.Count; i++)
            {
                TimeRecord r = k.Records[i];
                Assert.AreNotEqual(ScenePhase.Ready, r.Phase);
                Assert.AreEqual(CutReason.None, r.Cut, "held");
                Assert.AreEqual(0.0, r.DeltaWeatherUt, 0.0);
                Assert.IsTrue(Math.Abs(r.RenderUt - r.GameUt) <= 0.021, "RenderUt follows KSP's UT, no interpolation across the set");
            }
            k.Core.LevelLoaded();
            k.Frames(5);
            Assert.AreEqual(1, k.Cuts(from), "one SceneLoaded cut, the UT set included");
        }

        [TestMethod]
        public void CutsThatMoveNoUtKeepRenderUtSmooth()
        {
            // P15-CHECK gap (b): SourceChanged and DefinitionChanged keep the step history
            foreach (CutReason reason in new[] { CutReason.SourceChanged, CutReason.DefinitionChanged, CutReason.SeedChanged })
            {
                KspClock k = Running();
                k.Frames(10);
                int from = k.Records.Count;
                k.Core.RaiseCut(reason);
                k.Frames(10);
                Assert.AreEqual(1, k.Cuts(from));
                Assert.AreEqual(reason, k.Records[from].Cut);
                for (int i = from; i < k.Records.Count; i++)
                {
                    double d = k.Records[i].RenderUt - k.Records[i - 1].RenderUt;
                    Assert.IsTrue(d > 0.0 && d < 0.03, reason + ": RenderUt moves one frame (" + d + " s), no jump to the stepped UT");
                }
                Assert.IsFalse(k.Records[from].ResetsState, "only GameLoaded, Revert, TimeJump reset the state (I13c)");
            }
        }

        [TestMethod]
        public void TheRecordCarriesThePrefetchAndTheClassChangeOnARateDrop()
        {
            // P15-CHECK gap (c): through TimeCore.Publish, not only the bare tracker
            KspClock k = Running();
            k.Rails(100000.0);
            k.Frames(48);
            Assert.AreEqual(RateClass.W, k.Records[k.Records.Count - 1].RateClass);
            int from = k.Records.Count;
            k.Rails(1.0);
            k.Frames(48);
            TimeRecord first = k.Records[from];
            Assert.AreEqual(RateClass.W, first.RateClass, "held 0.5 s");
            Assert.AreEqual(RateClass.R0, first.PrefetchClass, "the slower class prefetched at once");
            int changes = 0;
            double changeAt = double.NaN;
            for (int i = from; i < k.Records.Count; i++)
            {
                if (!k.Records[i].ClassChanged) continue;
                changes++;
                changeAt = k.Records[i].RealTime;
                Assert.IsTrue(k.Records[i].ClassChangeNeedsBlend, "W -> R0: blend");
                Assert.AreEqual(RateClass.R0, k.Records[i].RateClass);
            }
            Assert.AreEqual(1, changes);
            double lead = changeAt - first.RealTime;
            Assert.IsTrue(lead >= RateClassTracker.HoldSeconds && lead < RateClassTracker.HoldSeconds + 1.0 / 48.0 + 1e-9, "the K5 row's lead " + lead);
            Assert.AreEqual(0, k.Cuts(from), "a rate change is never a cut");
        }

        [TestMethod]
        public void TwoJumpsInSeparateFramesAreTwoCuts()
        {
            // P15-CHECK gap (d)
            KspClock k = Running();
            int from = k.Records.Count;
            k.Ut += 600.0;
            k.Frames(10);
            k.Ut -= 300.0;
            k.Frames(10);
            Assert.AreEqual(2, k.Cuts(from));
            foreach (TimeRecord r in k.Records.FindAll(x => x.Cut != CutReason.None)) Assert.AreEqual(CutReason.TimeJump, r.Cut);
        }

        [TestMethod]
        public void AStepInWhichTimeScaleChangesTwiceIsTheReadingsLimit()
        {
            // P15-CHECK gap (e): the both-ends reading (D-P15-1 (1)) covers ONE change of timeScale inside a step (TimeWarp.FixedUpdate calls
            // updateRate once per step). If it changed twice, Planetarium's value would be neither reading: that step is a TimeJump.
            KspClock k = Running();
            int from = k.Records.Count;
            double dt = 0.02;
            k.Core.StepBegin(k.Ut, dt * 10.0);   // timeScale 10 at the start
            k.Ut += dt * 20.0;                   // changed once: Planetarium adds with 20
            k.Core.StepEnd(k.Ut, dt * 40.0);     // changed again: 40 at the end
            k.TimeScale = 40.0;
            k.TargetRate = 40.0;
            k.Rate = 40.0;
            k.Frames(10);
            Assert.AreEqual(1, k.Cuts(from));
            Assert.AreEqual(CutReason.TimeJump, k.Records[from].Cut);

            // one change inside the step (either side of Planetarium's addition) is no cut
            KspClock k2 = Running();
            int from2 = k2.Records.Count;
            k2.Core.StepBegin(k2.Ut, dt * 10.0);
            k2.Ut += dt * 10.0;
            k2.Core.StepEnd(k2.Ut, dt * 20.0);
            k2.Core.StepBegin(k2.Ut, dt * 20.0);
            k2.Ut += dt * 30.0;
            k2.Core.StepEnd(k2.Ut, dt * 30.0);
            k2.TimeScale = 30.0;
            k2.TargetRate = 30.0;
            k2.Rate = 30.0;
            k2.Frames(10);
            Assert.AreEqual(0, k2.Cuts(from2));
        }

        // --- WeatherUt and the viewer's speed (P10-v4 2.6) ----------------------------------------------------------------------------------

        [TestMethod]
        public void TheSpeedOverrideIsACutKeepsWeatherUtContinuousAndDrivesTheClass()
        {
            KspClock k = Running();
            k.Frames(24);
            TimeRecord before = k.Records[k.Records.Count - 1];
            int from = k.Records.Count;
            k.Core.SetSpeed(100000.0);
            k.Frames(96);
            Assert.AreEqual(1, k.Cuts(from), "toggling is a cut");
            TimeRecord on = k.Records[from];
            Assert.AreEqual(CutReason.OverrideChanged, on.Cut);
            Assert.AreEqual(before.WeatherUt, on.WeatherUt, 1.2 * 100000.0 / 48.0, "WeatherUt goes on from the value shown (one frame at s = 100 000 later)");
            TimeRecord late = k.Records[k.Records.Count - 1];
            Assert.AreEqual(100000.0, (late.WeatherUt - k.Records[k.Records.Count - 49].WeatherUt) / (late.RenderUt - k.Records[k.Records.Count - 49].RenderUt), 1e-3, "s x RenderUt's rate");
            Assert.AreEqual(late.WeatherUt - k.Records[k.Records.Count - 2].WeatherUt, late.DeltaWeatherUt, 1e-6);
            Assert.AreEqual(RateClass.W, late.RateClass, "the class follows s (I11): s = 100 000 exercises W with the sun still");
            Assert.AreEqual(100000.0, late.Speed);
            int from2 = k.Records.Count;
            k.Core.SetSpeed(double.NaN);
            k.Frames(48);
            Assert.AreEqual(1, k.Cuts(from2), "switching it off is a cut");
            TimeRecord off = k.Records[k.Records.Count - 1];
            Assert.AreEqual(off.RenderUt, off.WeatherUt, 0.0);
            Assert.AreEqual(RateClass.R0, off.RateClass);
            Assert.IsTrue(double.IsNaN(off.Speed));
            k.Core.SetSpeed(double.NaN);
            k.Frames(5);
            Assert.AreEqual(1, k.Cuts(from2), "setting the same state again is no cut");
        }

        [TestMethod]
        public void TheSpeedIsLimitedToTheViewersRange()
        {
            var core = new TimeCore();
            core.SetSpeed(0.0);
            core.SetSpeed(TimeCore.MaxSpeed);
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => core.SetSpeed(-1.0));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => core.SetSpeed(TimeCore.MaxSpeed * 2.0));
        }

        // --- the rate classes (P10-v4 2.2) ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheClassTableIsP10sComputedFromTheKeyframeBound()
        {
            // GPF-1 item 1 (D-GF-33, DESIGN-GPU-FIELD 7.3): C = 160.727 ms, raster 1.917 ms measured at raster 128 / nodes 170 / grid L0 512
            // (gpf1-512-rdfcost3); C_n = C + (2^n - 1) raster; GPU bound 600 2^n 25 / C_n; step bound (GPF-1-ITEM1-CHECK F1) 600 2^n 50 /
            // (649 + (2^n - 1) 6); margin = the smaller / 1.25 - the step bound decides every class at 512
            double[] expected = { 36.98, 73.28, 143.93, 277.86 };
            for (int n = 0; n < 4; n++)
            {
                Assert.AreEqual(600.0 * (1 << n), WeatherLattice.Reference.KeyframeStep(n));
                Assert.AreEqual(160.727 + ((1 << n) - 1) * 1.917, RateClasses.ClassKeyframeGpuMs(n), 1e-9, "C_" + n);
                Assert.AreEqual(expected[n], RateClasses.MarginRate(n, WeatherLattice.Reference), 0.05, "R" + n + " margin rate");
            }
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => WeatherLattice.Reference.KeyframeStep(4), "no R4 (fails O3)");
        }

        [TestMethod]
        public void RatesMapToP10sClasses()
        {
            // P10-v4 2.2 on the GPF-1 costs (D-GF-33, step bound GPF-1-ITEM1-CHECK F1): stock 1-10x R0 (R0's margin 37x), 50x R1 (73x),
            // 100x R2 (144x), 1 000x W (R3's 278x is below it)
            WeatherLattice k = WeatherLattice.Reference;
            foreach (double r in new[] { 1.0, 4.0, 5.0, 10.0, 30.0 }) Assert.AreEqual(RateClass.R0, RateClasses.ClassFor(r, k), r + "x");
            Assert.AreEqual(RateClass.R1, RateClasses.ClassFor(50.0, k), "stock 50x: above R0's 37x");
            Assert.AreEqual(RateClass.R2, RateClasses.ClassFor(100.0, k), "stock 100x: above R1's 73x");
            Assert.AreEqual(RateClass.R3, RateClasses.ClassFor(150.0, k), "modded 150x: above R2's 144x");
            Assert.AreEqual(RateClass.R3, RateClasses.ClassFor(250.0, k), "modded 250x");
            foreach (double r in new[] { 300.0, 500.0, 1000.0, 10000.0, 100000.0, 1000000.0 }) Assert.AreEqual(RateClass.W, RateClasses.ClassFor(r, k), r + "x");
            Assert.AreEqual(RateClass.R0, RateClasses.ClassFor(0.0, k), "paused");
            Assert.AreEqual(RateClass.R0, RateClasses.ClassFor(double.NaN, k));
        }

        // G6 (DESIGN-GPU-FIELD 7.1): the lattice is reference-equivalent: Kerbin keeps 150 / 600 s; a slow rotator's steps are longer in
        // body seconds by its 1 / s_t (rounded to whole seconds), so its keyframes cover the same reference time and its classes keep pace
        // to proportionally higher rates
        [TestMethod]
        public void TheLatticeIsReferenceEquivalentPerBody()
        {
            var kerbin = new WeatherLattice(3.9984);
            Assert.AreEqual(150.0, kerbin.PackSeconds);
            Assert.AreEqual(600.0, kerbin.KeyframeSeconds);
            Assert.AreEqual(0.0, Math.IEEERemainder(12445200.0, kerbin.KeyframeSeconds), "the k20 key UT stays on Kerbin's lattice");
            var slow = new WeatherLattice(1.63);
            Assert.AreEqual(368.0, slow.PackSeconds, "Laythe-like s_t 1.63: 600 / 1.63 = 368.1 -> 368 s");
            Assert.AreEqual(1472.0, slow.KeyframeSeconds);
            Assert.AreEqual(RateClasses.MarginRate(0, WeatherLattice.Reference) * 1472.0 / 600.0, RateClasses.MarginRate(0, slow), 1e-9);
            Assert.AreEqual(RateClass.R0, RateClasses.ClassFor(80.0, slow), "80x is R0 on the slow body (R0 margin ~91x; Kerbin's 37x)");
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => new WeatherLattice(0.0));
        }

        [TestMethod]
        public void TheClassFollowsAfterHalfASecondAndPrefetchesASlowerClassAtOnce()
        {
            var t = new RateClassTracker();
            t.Update(0.0, 100000.0);
            Assert.AreEqual(RateClass.W, t.Current, "the first update takes the class at once");
            t.Update(1.0, 1.0);
            Assert.AreEqual(RateClass.W, t.Current, "held");
            Assert.AreEqual(RateClass.R0, t.Prefetch, "an exit toward a slower class prefetches at once");
            t.Update(1.49, 1.0);
            Assert.AreEqual(RateClass.W, t.Current);
            t.Update(1.5, 1.0);
            Assert.AreEqual(RateClass.R0, t.Current, "after 0.5 s real in the new class");
            Assert.IsTrue(t.Changed);
            Assert.IsTrue(t.ChangeNeedsBlend, "W -> R0 crosses the tier border: blend");
            t.Update(1.6, 1.0);
            Assert.IsFalse(t.Changed);

            // modded 120x is R2 in the GPF-1 table (R1 margin 73x, R2 144x; 1 000x is W)
            t.Update(2.0, 120.0);
            Assert.AreEqual(RateClass.R0, t.Prefetch, "toward a faster class nothing is prefetched early");
            t.Update(2.5, 120.0);
            Assert.AreEqual(RateClass.R2, t.Current);
            Assert.IsFalse(t.ChangeNeedsBlend, "R0 -> R2 stays inside R0..R3: no blend (class-n keyframes are level 0's)");

            t.Update(3.0, 100000.0);
            t.Update(3.3, 120.0);
            t.Update(3.4, 100000.0);
            t.Update(3.8, 100000.0);
            Assert.AreEqual(RateClass.R2, t.Current, "a target that flapped restarts its 0.5 s");
            t.Update(3.9, 100000.0);
            Assert.AreEqual(RateClass.W, t.Current);
            Assert.IsTrue(t.ChangeNeedsBlend);

            t.Reset();
            t.Update(4.0, 1.0);
            Assert.AreEqual(RateClass.R0, t.Current, "after a cut the class is the rate's at once");
        }

        [TestMethod]
        public void TheRecordsClassFollowsTheTargetRateNotTheRampingRate()
        {
            KspClock k = Running();
            k.TargetRate = 100000.0;
            k.Rate = 2.0;                     // KSP's curr_rate still ramping
            k.TimeScale = 2.0;
            k.Frames(48);
            TimeRecord r = k.Records[k.Records.Count - 1];
            Assert.AreEqual(100000.0, r.FilteredRate);
            Assert.AreEqual(2.0, r.Rate);
            Assert.AreEqual(RateClass.W, r.RateClass);
        }

        // --- the line fit ---------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheLineFitMeasuresTheLargestResidualPerRealSecond()
        {
            var real = new List<double>();
            var x = new List<double>();
            var y = new List<double>();
            for (int i = 0; i < 300; i++)
            {
                real.Add(i / 60.0);
                x.Add(i / 60.0);
                y.Add(1.0e9 + 1000.0 * i / 60.0 + (i == 100 ? 0.5 : 0.0));
            }
            List<WindowFit> fits = LineFit.Windows(real, x, y, 1.0);
            Assert.AreEqual(4, fits.Count, "4 closed windows in 5 s at 60 fps (the rest is partial)");
            Assert.AreEqual(60, fits[0].Frames);
            Assert.AreEqual(1000.0 / 60.0, fits[0].MeanIncrement, 1e-6);
            Assert.AreEqual(0.0, fits[0].MaxRelative, 1e-6, "a line at 1e9 s fits exactly in double");
            Assert.IsTrue(fits[1].MaxRelative > 0.02, "0.5 s off the line in 16.7 s per frame = 3 %, " + fits[1].MaxRelative);
            Assert.AreEqual(fits[1].MaxRelative, LineFit.WorstRelative(fits));
        }

        // --- the K5 hooks ---------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheK5StartRunsP15sCellsWithTheTrackingStationLast()
        {
            List<S0Cell> k5 = S0Cells.ForStart("k5");
            Assert.AreEqual("time.rails", k5[k5.Count - 1].Id, "tracking-station cell last (S0-PLAN 3)");
            Assert.IsTrue(k5.Exists(c => c.Id == "time.physics" && c.Kind == S0CellKind.TimePhysics && c.Owner == "P15"));
            Assert.IsTrue(k5.Exists(c => c.Id == "scene.flight"));
            Assert.AreEqual(S0Cells.K1().Count, S0Cells.ForStart("k1").Count, "k1 unchanged");
            CollectionAssert.AreEqual(new[] { 1.0, 4.0 }, global::ReDefinition.Atmospheres.S0Probe.PhysicsRates);
            CollectionAssert.AreEqual(new[] { 1.0, 1000.0, 100000.0 }, global::ReDefinition.Atmospheres.S0Probe.RailsRates);
        }

        [TestMethod]
        public void EveryP15RowNamesAMetricTheProbeEmits()
        {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir);
            string rows = File.ReadAllText(Path.Combine(dir, "tests", "series", "rows", "S0-P15.json"));
            string probe = File.ReadAllText(Path.Combine(dir, "src", "Atmospheres", "Testing", "S0", "S0Probe.Time.cs"));
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(rows, "\"metric\": \"S0\\.cell\\.time\\.(physics|rails)\\.([^\"]+)\""))
            {
                string tail = m.Groups[2].Value;
                string last = tail.Substring(tail.LastIndexOf('.') + 1);
                if (tail.StartsWith("x", StringComparison.Ordinal)) Assert.IsTrue(probe.Contains("q + \"" + last + "\""), "per-rate row " + tail);
                else if (tail.StartsWith("lerp.", StringComparison.Ordinal))
                    Assert.IsTrue(probe.Contains("q + \"" + last + "\"") && probe.Contains("p + \"lerp.\""), "Lerp-ramp row " + tail);
                else Assert.IsTrue(probe.Contains("p + \"" + tail + "\""), "cell row " + tail);
            }
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(rows, "\"metric\": \"S0\\.cell\\.scene\\.flight\\.([^\"]+)\""))
                Assert.IsTrue(probe.Contains("p + \"" + m.Groups[1].Value + "\""), "flight-entry row " + m.Groups[1].Value);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(rows, "\\{[^\\n]*\"metric\"[^\\n]*\\}"))
                Assert.IsTrue(m.Value.Contains("\"start\": \"k5\""), "every P15 row is a k5 row: " + m.Value);
        }

        [TestMethod]
        public void EveryK1RowIsBoundToTheK1Start()
        {
            // P15-CHECK C1: a k5 start must not demand k1's rows (atmo_series: a row without a start key matches any start)
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "ReDefinition.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.IsNotNull(dir);
            foreach (string name in new[] { "S0.json", "S0-P09.json", "S0-P10.json", "S0-P11.json" })
            {
                string rows = File.ReadAllText(Path.Combine(dir, "tests", "series", "rows", name));
                int n = 0;
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(rows, "\\{[^\\n]*\"metric\"[^\\n]*\\}"))
                {
                    n++;
                    Assert.IsTrue(m.Value.Contains("\"start\": \"k1\""), name + ": " + m.Value);
                }
                Assert.IsTrue(n > 0, name + " has rows");
            }
        }
    }
}
