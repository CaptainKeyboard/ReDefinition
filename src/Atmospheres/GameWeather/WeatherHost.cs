using System;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;

namespace ReDefinition.Atmospheres.GameWeather
{
    // WHAT A READER OF THE WEATHER ANNOUNCES (the host of a cloud renderer; WeatherHost.Attach). A reader never starts, steps, stops or
    // releases the weather: it reads the keyframes (WeatherHost.TryBracket / Holds), makes its picture of them and says here what it needs.
    // A reader that throws in one of these calls is detached (Detached, a line in the log); the weather and the other readers go on.
    internal interface IWeatherReader
    {
        // false: switched off or failed. It then asks for nothing: no start reserve, no hold, no stand-in
        bool Reads { get; }

        // THE START RESERVE: the reader still builds or binds for the body, and its starts take the frame's headroom alone: the generator
        // waits. StartsDone: none of its starts is pending any more (the rebind's floor ends then)
        bool HoldsWeather { get; }
        bool StartsDone { get; }

        // the weather wants to go to another body: true: the reader lets the bound one go; false: it still needs it (asked again every tick)
        bool LeavesBody(CelestialBody next);

        // the reader's part of a tick before the keyframes are stepped: Prepare in every tick, RunStarts (its starts, WeatherHost.RunStart)
        // only in a tick whose producers run, after ReserveMs (the ms of the frame's pot it needs, booked before the producers')
        void Prepare();
        double ReserveMs(BackgroundGpuPot pot);
        void RunStarts();

        // a finished picture of the weather is shown; the next one is wanted at once (none yet, a cut or a force is pending); the shown one
        // was made from the warp tier's states (LoadPath.StandIn)
        bool HasFront { get; }
        bool WantsNextAtOnce { get; }
        bool ShowsWarpTier { get; }

        // the keyframes are being rebuilt under the same UTs (forced: the test DLL's overcast force was set or removed)
        void KeyframesRebuilt(bool forced);

        // the generator was released: nothing of its buffers may be read any more (nothing is drawn between the release and this call). why:
        // WeatherHost.Failure when an exception ended it (the second try: WeatherHost.TryAgain), else "" (another body, the weather
        // switched off)
        void SourceEnds(string why);

        // the weather does not know this reader any more: it threw, or the weather's module has ended for this session (why). Nothing of this
        // interface is called again; the reader ends its picture
        void Detached(string why);

        // the force of the test DLL's overcast request over what the reader draws (not yet solved); null: not known yet, ask again
        I11Force OvercastDeck();
    }

    // THE GAME AS A TICK OF THE WEATHER SEES IT (WeatherModule.Look; the tests hand in their own). Active: the body the scene is about (in
    // flight the active one, in the tracking station the home body, else null). Thermal: the game's thermal code can be asked.
    internal struct WeatherScene
    {
        internal GameScenes Scene;
        internal LoadPath.HostScene Role;
        internal bool Present, InFlight, MainMenu, Thermal;
        internal CelestialBody Active, HomeBody;
    }

    // The two keyframes around a UT: their packed I1 buffers on a cube of side N, the slots they stand in and their UTs. WarpTier: the warp
    // tier's coarse states, else the full classes' keyframes.
    internal struct WeatherBracket
    {
        internal ComputeBuffer A, B;
        internal int N, SlotA, SlotB;
        internal double UtA, UtB;
        internal bool WarpTier;
    }

    // THE WEATHER HOST: the game's weather without any cloud. There is ONE (WeatherModule.Host), driven by WeatherModule alone; the clouds,
    // old and new, attach as readers (IWeatherReader). It holds
    //   the body      which body has weather (S0BodyBinding: the first one, a rebind, the wait for a reader's build), then the game's thermal
    //                 code (daily-mean sea-level temperature per latitude), whether the generator accepts the body, the terrain raster's
    //                 gate; State Ready gives Body, Surface, Raster and RasterHash;
    //   the generator its CPU part on a pool thread with the systems' mean from the store, its staged start, a step every tick (trace,
    //                 diagnosis) and the warp tier (WarpTierHost) for class W and for the coarse stand-in;
    //   the budget    the one background pot per frame, the start budget with the rebind's floor and a body's first load, the initial builds;
    //   the reads     TryBracket (the keyframes around a UT) and Holds (whether they still stand).
    // The order of a tick (Tick): the last tick's books closed (the readers' own module ticks ran after it), a game-state reset seen, the
    // pot's frame opened, the body's rules, the readers' Prepare; then, while a body is ready, no reader holds the weather and the game's
    // clock runs: the readers' reserve, their starts, the generator and the warp tier. A reader's own work after that (its module's tick) is
    // booked in Budget. The static members are the probe's rows and its test switches.
    internal sealed class WeatherHost
    {
        // ---------------------------------------------------------------- the readers

        private readonly List<GuardedReader> readers = new List<GuardedReader>();

        internal void Attach(IWeatherReader reader)
        {
            if (reader == null) throw new ArgumentNullException("reader");
            foreach (GuardedReader r in readers)
                if (!r.Dead && ReferenceEquals(r.Reader, reader)) return;
            readers.Add(new GuardedReader(reader));
        }

        // the reader is gone; the weather runs on
        internal void Detach(IWeatherReader reader)
        {
            foreach (GuardedReader r in readers)
                if (ReferenceEquals(r.Reader, reader)) r.Forget();
        }

        // the readers that threw or left go from the list (at a tick's begin, so never inside a loop over it)
        private void DropDeadReaders()
        {
            for (int i = readers.Count - 1; i >= 0; i--)
                if (readers[i].Dead) readers.RemoveAt(i);
        }

        // One reader behind its own guard: the first call that throws detaches it (a line in the log, Detached with the reason), and from then on it
        // answers as one that reads nothing. No throw of a reader reaches the weather.
        private sealed class GuardedReader
        {
            internal readonly IWeatherReader Reader;
            internal bool Dead { get; private set; }

            internal GuardedReader(IWeatherReader reader) { Reader = reader; }

            private void Drop(string call, Exception e)
            {
                Dead = true;
                string why = "a call of the weather failed in " + Reader.GetType().Name + "." + call + ": " + e.GetType().Name + ": " + e.Message;
                AtmospheresLog.Say("weather host: reader detached, " + why);
                End(why);
            }

            // it left by itself
            internal void Forget() { Dead = true; }

            // the last call a reader gets
            internal void End(string why)
            {
                Dead = true;
                try
                {
                    Reader.Detached(why);
                }
                catch (Exception e)
                {
                    AtmospheresLog.Say("weather host: " + Reader.GetType().Name + " failed in Detached too: " + e.GetType().Name + ": " + e.Message);
                }
            }

            private bool Ask(string call, Func<IWeatherReader, bool> question, bool ifDead)
            {
                if (Dead) return ifDead;
                try
                {
                    return question(Reader);
                }
                catch (Exception e)
                {
                    Drop(call, e);
                    return ifDead;
                }
            }

            private void Tell(string call, Action<IWeatherReader> told)
            {
                if (Dead) return;
                try
                {
                    told(Reader);
                }
                catch (Exception e)
                {
                    Drop(call, e);
                }
            }

            // the questions of every tick without a capture (no allocation per frame)
            internal bool Reads { get { return Ask("Reads", r => r.Reads, false); } }
            internal bool HoldsWeather { get { return Ask("HoldsWeather", r => r.HoldsWeather, false); } }
            internal bool StartsDone { get { return Ask("StartsDone", r => r.StartsDone, true); } }
            internal bool HasFront { get { return Ask("HasFront", r => r.HasFront, true); } }
            internal bool WantsNextAtOnce { get { return Ask("WantsNextAtOnce", r => r.WantsNextAtOnce, false); } }
            internal bool ShowsWarpTier { get { return Ask("ShowsWarpTier", r => r.ShowsWarpTier, false); } }
            internal void Prepare() { Tell("Prepare", r => r.Prepare()); }
            internal void RunStarts() { Tell("RunStarts", r => r.RunStarts()); }

            internal double ReserveMs(BackgroundGpuPot pot)
            {
                if (Dead) return 0.0;
                try
                {
                    return Reader.ReserveMs(pot);
                }
                catch (Exception e)
                {
                    Drop("ReserveMs", e);
                    return 0.0;
                }
            }

            internal bool LeavesBody(CelestialBody next) { return Ask("LeavesBody", r => r.LeavesBody(next), true); }
            internal void KeyframesRebuilt(bool forced) { Tell("KeyframesRebuilt", r => r.KeyframesRebuilt(forced)); }
            internal void SourceEnds(string why) { Tell("SourceEnds", r => r.SourceEnds(why)); }

            internal I11Force OvercastDeck()
            {
                I11Force force = null;
                Tell("OvercastDeck", r => force = r.OvercastDeck());
                return force;
            }
        }

        // a reader's own starts still take the headroom alone (IWeatherReader.HoldsWeather)
        private bool Held()
        {
            foreach (GuardedReader r in readers)
                if (r.Reads && r.HoldsWeather) return true;
            return false;
        }

        // ---------------------------------------------------------------- the tick

        private bool on, frameOpen;
        private GameScenes lastScene = GameScenes.LOADING;
        // the main-thread ms of the last tick's own part (the body's rules, the generator, the warp tier; not the readers')
        internal double OwnMsLast { get; private set; }
        internal double StepMsLast { get; private set; }

        // One frame of the weather (WeatherModule.Tick). wanted: the weather is on (false only by the test DLL's switch); lastFrameMs: the
        // frame that just ended, asked only while it is on
        internal void Tick(WeatherScene scene, bool wanted, Func<double> lastFrameMs)
        {
            DropDeadReaders();
            CloseFrame();
            startRanThisTick = false;
            OwnMsLast = StepMsLast = 0.0;
            // H4: a game-state reset is seen before the pot's frame opens, so this frame's B is already the initial build's
            if (TimeService.Running) ObserveGameReset();
            if (!wanted)
            {
                if (on) SwitchOff();
                for (int i = 0; i < readers.Count; i++) readers[i].Prepare();
                return;
            }
            on = true;
            frameOpen = true;
            // D-GF-49 / GF-BUGS-4 check F6 / F7: the pot's frame opens before any start, every tick the weather is on: the starts (the
            // readers' and the generator's) take the view's headroom first (BackgroundGpuPot.StartBudgetMs / NoteStart), the producers get
            // the rest; the pot takes the last tick's start ms off the frame time it reads
            pot.BeginFrame(lastFrameMs(), PotClockS());
            double t0 = PotClockS();
            StepScene(scene);
            OwnMsLast = (PotClockS() - t0) * 1000.0;
            for (int i = 0; i < readers.Count; i++) readers[i].Prepare();
            // H6 (c): no producer work on the main menu's clock (its keyframes are dropped by the next load's cut). In every other scene the
            // weather runs on while the game's UT runs (DESIGN-GPU-FIELD-REV4 C.1 / C.4: resident and current, the return is warm; the pot
            // sizes that work from the scene's own frame time)
            if (State != BodyState.Ready || Held() || (TimeService.Running && TimeService.Current.MenuClock)) return;
            // D-GF-49 (rev 4 B5 priority 1): what the readers need is booked off B before the generator and the tier see it
            double reserve = 0.0;
            foreach (GuardedReader r in readers)
                if (r.Reads) reserve += r.ReserveMs(pot);
            if (reserve > 0.0) pot.SetReserve(reserve);
            Pot = pot;
            PotBMsLast = pot.B;
            // GF-BUGS-4 check F6: the readers' pending starts before the producers
            for (int i = 0; i < readers.Count; i++)
                if (readers[i].Reads) readers[i].RunStarts();
            double t1 = PotClockS();
            Step();
            NoteVram();
            StepMsLast = (PotClockS() - t1) * 1000.0;
            OwnMsLast += StepMsLast;
        }

        // the last tick's books: the rebind's start frame, the end of its floor and of a first load, the start log's tick
        private void CloseFrame()
        {
            if (frameOpen && RebindFloor.Open)
            {
                double now = PotClockS();
                RebindFloor.Tick(pot.StartSpent, pot.FrameHeadroomMs, RebindFloor.FloorFor(now, pot.FirstLoad), now);
                if (AllStartsDone()) RebindFloor.End(now);
            }
            // H2: an open first load keeps the pot's guard off until the initial build it leads to (StartInitial at the generator's start) or
            // until no initial build can follow it: the weather off, no body ready, or the generator refused / failed
            if (pot.FirstLoadOpen)
            {
                bool generatorGone = generator == null && generatorStart == null && generatorPrep == null && generatorTried;
                if (!frameOpen || State != BodyState.Ready || generatorGone) pot.EndFirstLoad();
            }
            StartSteps.EndTick();
            frameOpen = false;
        }

        // every start of a rebind has ended: the generator's and each reader's own (or each one's refusal or failure)
        private bool AllStartsDone()
        {
            if (State != BodyState.Ready || Starting || !(Runs || generatorTried)) return false;
            foreach (GuardedReader r in readers)
                if (r.Reads && !r.StartsDone) return false;
            return true;
        }

        // the weather off (the test DLL's switch): everything of it released, the body's inputs and a failure's reason kept
        private void SwitchOff()
        {
            on = false;
            CapWorkers(false);
            // D-GF-64 (4): switched on again the start is no rebind (no floor)
            RebindFloor.Abandon();
            Release("off");
        }

        // The module's end (WeatherModule.Shutdown): off, and every reader is let go with the reason. why: the exception the registry switched the
        // module off for, "" at the game's end. A module the registry switched off stays off for the session
        internal void End(string why)
        {
            if (why.Length > 0) Fail(why);
            SwitchOff();
            string reason = Failure.Length > 0 ? Failure : "the weather ended";
            foreach (GuardedReader r in readers)
                if (!r.Dead) r.End(reason);
            readers.Clear();
        }

        // ---------------------------------------------------------------- the body

        private CelestialBody nextBody;
        // the rebinds since the game started
        internal static int BodyRebinds { get; private set; }

        // the body whose weather runs or is prepared (null: none taken yet, or a rebind is between two)
        internal CelestialBody Body { get { return home; } }

        // The scene's rules (LoadPath, S0BodyBinding): the worker cap, which body, the rebind; then one step of the body's inputs. In a scene
        // without the game's bodies and in a scene's first frame nothing changes.
        private void StepScene(WeatherScene s)
        {
            CapWorkers(s.Role == LoadPath.HostScene.Prewarm && !s.MainMenu);
            bool entered = s.Scene != lastScene;
            lastScene = s.Scene;
            if (s.Role == LoadPath.HostScene.None || !s.Present || entered) return;
            bool air = s.Active != null && s.Active.atmosphere;
            if (home != null && S0BodyBinding.Next(s.Active != null, home, s.Active, air, false) == S0BodyBinding.Step.Rebind)
            {
                bool leaves = true;
                foreach (GuardedReader r in readers) leaves &= r.LeavesBody(s.Active);
                if (S0BodyBinding.Next(true, home, s.Active, air, !leaves) == S0BodyBinding.Step.Wait)
                {
                    Note = "going to " + s.Active.bodyName + " once a reader's running build of " + home.bodyName + " ends";
                    return;
                }
                Rebind(s.Active);
                return;
            }
            if (home == null)
            {
                // LOAD PATH: the thermal probe needs the scene's Planetarium and its Sun (the main menu may have neither: wait, the body a
                // rebind named kept)
                if (!s.Thermal)
                {
                    Note = "waiting for the scene's Planetarium (thermal probe; " + s.Scene + ")";
                    return;
                }
                // GF5: the body a rebind named, else the active body with an atmosphere, else the home body
                CelestialBody b = nextBody ?? (CelestialBody)S0BodyBinding.FirstBody(s.InFlight, s.Active, air, s.HomeBody);
                nextBody = null;
                if (b == null)
                {
                    Note = "no body to bind";
                    return;
                }
                TakeBody(b);
                return;
            }
            StepBody();
        }

        // GF5 THE REBIND: the generator, the warp tier and the body's inputs released (the readers are told, SourceEnds, and see Body change),
        // the next body taken from the next tick on (its thermal probe, its raster gate, its own generator)
        private void Rebind(CelestialBody next)
        {
            AtmospheresLog.Say("weather host: the active body is " + next.bodyName + " (bound: " + home.bodyName + "): rebinding (GF5)");
            // the readers are told of another body, not of an old failure on this one
            Failure = "";
            Release("off (rebinding to " + next.bodyName + ")");
            DropBody();
            nextBody = next;
            Note = "rebinding to " + next.bodyName;
            BodyRebinds++;
            // D-GF-64 (4): the rebind's starts may take the floor until the last of them ends (RebindStartFloor)
            RebindFloor.Begin(PotClockS());
        }

        internal enum BodyState { None, Thermal, Terrain, Ready, Refused, Failed }

        internal BodyState State { get; private set; } = BodyState.None;
        // why the body is waited for, refused or failed; "" while there is nothing to say
        internal string Note { get; private set; } = "";
        internal SurfaceTemperatureProfile Surface { get; private set; }
        internal ulong RasterHash { get; private set; }

        // the body's raster as TerrainRasterModule holds it (null: a body without a surface); not kept here
        internal TerrainRaster Raster
        {
            get
            {
                TerrainRasterModule.BodyRaster listed = home != null ? TerrainRasterModule.StateOf(home) : null;
                return listed != null ? listed.Raster : null;
            }
        }

        private CelestialBody home;
        private ThermalProbe.Session thermal;

        // the body whose weather is wanted: its thermal probe starts (a few ms per tick, StepBody)
        private void TakeBody(CelestialBody body)
        {
            home = body;
            thermal = new ThermalProbe.Session(home, SurfaceTemperatureFill.DailyMeanLayout());
            State = BodyState.Thermal;
            firstStartSeen = false;
            Failure = "";
            Note = "asking the game's thermal code (" + home.bodyName + ")";
        }

        // forgets the body and its inputs (a rebind, a second try; the next TakeBody names the next one)
        private void DropBody()
        {
            home = null;
            thermal = null;
            Surface = null;
            State = BodyState.None;
            Note = "";
        }

        private void FailBody(string why)
        {
            State = BodyState.Failed;
            Note = why;
            RebindFloor.Abandon();
            Fail(why);
        }

        // one tick of the body's inputs, until Ready, Refused or Failed
        private void StepBody()
        {
            if (State == BodyState.Thermal)
            {
                Note = "";
                if (!thermal.Run(2.0)) return;
                if (thermal.Result == null)
                {
                    FailBody("the thermal probe failed: " + thermal.Note);
                    return;
                }
                Surface = SurfaceTemperatureFill.FromSamples(thermal.Result);
                // GF5: a body other than the home body whose weather the generator refuses draws nothing (never the painted stub)
                if (home != GameGlobals.HomeBody)
                {
                    string refused = WeatherRefusal();
                    if (refused != null)
                    {
                        State = BodyState.Refused;
                        Note = "no weather on " + home.bodyName + ": " + refused;
                        return;
                    }
                }
                State = BodyState.Terrain;
                return;
            }
            if (State != BodyState.Terrain) return;
            Note = "";
            // S0 P11, D10 gate: no weather of the home body before its terrain raster (and h_eff) exists; its raster hash enters the
            // definition hash and through it the tables' key (D-TABLES-1)
            // D-MOD-1 G5: a body WITHOUT a surface has no raster and never gets one; "absent is valid" (P2-v4 C9), so the gate passes it
            // without a raster (TerrainGate) instead of waiting forever (audit K13)
            // GF5: the bound body's raster (TerrainRasterModule lists the home body and every body with a PQS and an atmosphere)
            TerrainRasterModule.BodyRaster t = TerrainRasterModule.StateOf(home);
            TerrainGateState gate = TerrainGate.Decide(SurfaceModels.For(home.hasSolidSurface, home.ocean), TerrainRasterModule.ReadyOf(home),
                t != null && t.Stage == TerrainRasterModule.Stage.Failed);
            if (gate == TerrainGateState.Fail)
            {
                FailBody(home.bodyName + "'s terrain raster failed (" + t.Note + "): no weather there until the game restarts (D10 gate)");
                return;
            }
            if (gate == TerrainGateState.Wait)
            {
                Note = "waiting for " + home.bodyName + "'s terrain raster (D10 gate; " + (t == null ? "not listed yet" : t.Stage + (t.Note.Length > 0 ? ": " + t.Note : "")) + ")";
                return;
            }
            RasterHash = gate == TerrainGateState.GoWithoutSurface ? 0UL : t.RasterHash;
            State = BodyState.Ready;
            PrewarmTables();
            Prewarm(Raster);
        }

        // ---------------------------------------------------------------- after an exception

        // C4 WHY NO WEATHER RUNS after an exception ("" while nothing failed): the body's inputs, the generator's start or one of its steps. A
        // reader gets it with SourceEnds and may read it at any time. THE SECOND TRY is defined: the next body taken (a rebind) starts anew
        // as ever, and on the same body the next game-state reset (a save loaded, a quickload, a revert) tries once more (TryAgain). Nothing
        // is tried in between: a fault that repeats would cost a start's work every frame. A failed terrain raster is the exception: its module does
        // not sample it again before the game restarts (TerrainRasterModule), so the second try of that body ends at the same line.
        // The reason stands until a start succeeds or another try begins; a release alone does not clear it.
        internal string Failure { get; private set; } = "";
        // the second tries since the game started
        internal static int SecondTries { get; private set; }

        private const string TryAgainNote = " (tried once more at the next load or on the next body)";

        private void Fail(string why)
        {
            Failure = why;
        }

        private void TryAgain()
        {
            if (Failure.Length == 0 && !warpTierFailed) return;
            AtmospheresLog.Say("weather host: a second try after the load (" + (Failure.Length > 0 ? Failure : "the warp tier: " + WarpTierStatus) + ")");
            SecondTries++;
            warpTierFailed = false;
            if (Failure.Length == 0) return;
            Failure = "";
            generatorTried = false;
            if (State != BodyState.Failed) return;
            // the body's inputs failed: asked again from the thermal probe on
            CelestialBody again = home;
            DropBody();
            nextBody = again;
        }

        // the bound body's generator facts (D-MOD-1 G2; GF5: whichever body is bound)
        private GeneratorFacts Facts()
        {
            return new GeneratorFacts
            {
                RadiusM = home.Radius, SiderealDayS = home.rotationPeriod, SurfacePressureKpa = home.atmospherePressureSeaLevel,
                HasSolidSurface = home.hasSolidSurface, HasOcean = home.ocean, Surface = Surface,
            };
        }

        // GF5: why the generator refuses the bound body's weather (BodyWeather's refusal or its GPU refusal), null when it accepts it
        private string WeatherRefusal()
        {
            BodyWeather w = BodyWeather.Resolve(Facts());
            return w.Refusal ?? w.GpuRefusal;
        }

        // ---------------------------------------------------------------- the generator (GeneratorI1Host)

        // S0 P20b THE GENERATOR'S I1 ON THE GAME PATH (D-P20-1; GeneratorI1Host: keyframe plan + gridded RDF with the snapshot worker + the
        // regime pass): started by the first Step, stepped every Step from I12 (TimeService), released by Stop. Its compute shaders come from
        // the bundle; without them it logs why and stays off.
        private GeneratorI1Host generator;
        private bool generatorTried;
        private SkeletonBody generatorBody;
        private float generatorLv;
        // [S0 stand-in] the generator's seed until I12 carries Seed (P10-v4 WP3); the player's scenes use the same
        internal const ulong GeneratorSeed = 0x5EEDUL;
        internal static string GeneratorStatus { get; private set; } = "off";
        // the generators started since the game started (a rebind or a switch off and on starts another)
        internal static int GeneratorStarts { get; private set; }
        internal static int GeneratorKeyframesReady { get; private set; }
        internal static int GeneratorSnapshots { get; private set; }
        internal static int GeneratorPackOverflows { get; private set; }
        internal static int GeneratorDispatches { get; private set; }
        // D-OPT-1: the generator's worker CPU since its start (ms; snapshot packs + key cell lists), the warp pass's per-frame row
        internal static double GeneratorWorkerMsTotal { get; private set; }
        // the generator's cuts kept / dropped (RdfKeyframePlan.KeepsAcrossCut)
        internal static int GeneratorCutsKept { get; private set; }
        internal static int GeneratorCutsDropped { get; private set; }
        internal static long GeneratorStepsDeferred { get; private set; }
        internal static long GeneratorUrgentDispatches { get; private set; }
        internal static long GeneratorDeferredFrames { get; private set; }
        // GPF-1-ITEM1-CHECK F1: the generator's GPU steps (several per frame inside the budget)
        internal static long GeneratorSteps { get; private set; }
        // GPF-1 Done VRAM row: the weather's GPU memory by owner (MB; NoteVram)
        internal static double GeneratorVramMb { get; private set; }
        internal static double WarpTierVramMb { get; private set; }

        // the generator runs; its start is on its way
        internal bool Runs { get { return generator != null; } }
        internal bool Starting { get { return generatorStart != null || generatorPrep != null; } }

        // GF-BIND: the generator being started (its GPU objects and uploads staged; the host uses it once its start is done)
        private GeneratorI1Host pendingGenerator;
        private StagedStart generatorStart;
        private SkeletonBody pendingGenBody;
        private float pendingLv;
        private ComputeShader pendingRegime;

        // one tick of the weather: the warp tier's start, then the generator's start or its step and the warp tier's
        private void Step()
        {
            // A3 H1: the warp tier's staged start, a start like the others (before the producers)
            RunWarpTierStart();
            RunGenerator();
        }

        // one frame of the staged generator start; at its end the host takes the generator (or drops it on a failed step)
        private void RunGeneratorStart()
        {
            try
            {
                RunStart(generatorStart);
            }
            catch (Exception e)
            {
                DropPendingGenerator();
                Fail("the generator failed to start: " + e.GetType().Name + ": " + e.Message);
                SayGenerator("failed to start: " + e.GetType().Name + ": " + e.Message + TryAgainNote);
                return;
            }
            if (!generatorStart.Done) return;
            generator = pendingGenerator;
            regimeCompute = pendingRegime;
            generatorBody = pendingGenBody;
            generatorLv = pendingLv;
            pendingGenerator = null;
            generatorStart = null;
            pendingGenBody = null;
            pendingRegime = null;
            // D-GF-49 / draft B3: the first build of a body this session is the initial build (the pot's B_init for <= 3 s real), counted
            // from the frame the staged start completes; a body built before (SOI return, host off / on) builds at the ordinary B
            if (Initials.TakeInitial(home.bodyName))
            {
                pot.StartInitial(PotClockS());
                InitialBuilds++;
            }
            // G6: the rate classes on this body's lattice
            TimeService.SetLattice(generatorBody.Lattice);
            GeneratorStarts++;
            Failure = "";
            SayGenerator("started (VRAM " + generator.VramMb.ToString("0") + " MB)");
        }

        private void DropPendingGenerator()
        {
            if (pendingGenerator != null)
            {
                try
                {
                    pendingGenerator.Dispose();
                }
                catch (Exception)
                {
                    // a half-made host's release failed; nothing of it is used
                }
            }
            pendingGenerator = null;
            generatorStart = null;
            pendingGenBody = null;
            pendingRegime = null;
        }

        private void RunGenerator()
        {
            if (generator == null)
            {
                if (generatorStart != null)
                {
                    RunGeneratorStart();
                    return;
                }
                if (generatorTried) return;
                string e1, e2;
                ComputeShader rdf = AtmosphereShaders.GetCompute(RdfGridGpu.ComputeName, out e1);
                ComputeShader reg = AtmosphereShaders.GetCompute(RegimeI1Gpu.ComputeName, out e2);
                if (rdf == null || reg == null)
                {
                    generatorTried = true;
                    Fail("the generator was not started: " + (rdf == null ? e1 : e2));
                    SayGenerator("not started: " + (rdf == null ? e1 : e2));
                    return;
                }
                // D-GF-41: the CPU part (the body's record, its SkeletonBody, the host's six skeletons) on a pool thread; this frame and the
                // next ones only ask whether it is done (k20b 173748: the generator's start held a 234 ms main-thread frame)
                if (generatorPrep == null)
                {
                    StartPrep(Raster);
                    return;
                }
                if (!generatorPrep.IsCompleted) return;
                // GF-BUGS-4 check F8: the constructor is start work too; not in a tick whose start budget another start already spent
                if (startRanThisTick && pot.StartBudgetMs(StartFloorMs()) <= 0.0) return;
                OpenFirstLoad();
                generatorTried = true;
                System.Threading.Tasks.Task<GeneratorPrep> prepTask = generatorPrep;
                generatorPrep = null;
                try
                {
                    GeneratorPrep prep = prepTask.Result;
                    BodyWeather weather = prep.Weather;
                    // G3 (composition / dynamics) and D-MOD-2 (the GPU slot ring): refused by name, the status row says why
                    if (prep.Body == null)
                    {
                        SayGenerator(weather.StatusRow);
                        return;
                    }
                    SkeletonBody body = prep.Body;
                    AtmospheresLog.Say("weather host: " + prep.MeanNote);
                    // the game reads only the packed state: no 120 B I1 records (D-GF-33); GF-BIND: its GPU objects and uploads staged
                    // (RunGeneratorStart from the next frame on)
                    var start = new StagedStart();
                    long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    pendingGenerator = new GeneratorI1Host(rdf, reg, body, OverlapRule.DecorrelationLengthM(weather.Sheet), false, prep.Skeletons,
                        (n, a, mb) => start.Add("generator." + n, a, mb));
                    // the constructor's own part (kernels, schedule, plan, the snapshot worker's threads, the body's small tables)
                    double constructMs = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    StartSteps.Record("generator.construct", constructMs);
                    NoteStart(constructMs);
                    startRanThisTick = true;
                    generatorStart = start;
                    pendingRegime = reg;
                    pendingGenBody = body;
                    pendingLv = OverlapRule.DecorrelationLengthM(weather.Sheet);
                    SayGenerator("starting (" + start.Count + " staged steps)");
                }
                catch (Exception e)
                {
                    DropPendingGenerator();
                    generator = null;
                    Exception inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                    Fail("the generator failed to start: " + inner.GetType().Name + ": " + inner.Message);
                    SayGenerator("failed to start: " + inner.GetType().Name + ": " + inner.Message + TryAgainNote);
                }
                return;
            }
            if (!TimeService.Running) return;
            try
            {
                StepOvercast();
                TimeRecord t = TimeService.Current;
                if (ColdRestartWanted) ColdRestart();
                // LOAD PATH: the coarse stand-in (LoadPath.StandIn): the warp tier's slices before the generator's (rev 4 C.4 "drawn first")
                bool standIn = StandIn(t);
                StandInWanted = standIn;
                if (standIn) StandInFrames++;
                if (standIn) RunWarpTier(t, true);
                // D-GF-49 (replaces D-GF-35's urgent b_gen outside the budget): the generator's steps are booked in the frame's ONE pot
                // (BackgroundGpuPot) by their estimates before dispatch, inside B less the reader's reserve (GF-BUGS-4 check F1 / F4: no
                // borrowing ahead, rev 4 B4 / B7); urgent - the bracket would end within GeneratorLeadRealS real seconds (cold start, cut,
                // overcast force, warp) - is a row (B5 priority 2 runs before the tier); steps are cut to <= B / 4 (trace), to what is left
                // (raster, by its cost model, D-GF-97) or sliced finer (init / regime) so they fit; a step that does not fit waits for the next frame
                double lead = Math.Max(1.0, t.Rate) * GeneratorLeadRealS;
                int la, lb;
                double lal;
                bool urgent = !generator.TryBracket(t.WeatherUt + lead, out la, out lb, out lal);
                long held0 = generator.StepsDeferred;
                generator.FrameWithin(t, pot);
                if (generator.StepsLastFrame > 0)
                {
                    GeneratorDispatches++;
                    GeneratorSteps += generator.StepsLastFrame;
                    if (urgent) GeneratorUrgentDispatches++;
                }
                else if (generator.StepsDeferred != held0) GeneratorDeferredFrames++;
                GeneratorStepsDeferred = generator.StepsDeferred;
                GeneratorCutsKept = generator.CutsKept;
                GeneratorCutsDropped = generator.CutsDropped;
                if (!standIn) RunWarpTier(t, false);
                if (generator.KeyframesReady != GeneratorKeyframesReady && GeneratorKeyframesReady == 0)
                    SayGenerator("first I1 keyframe ready (" + generator.SnapshotsBuilt + " snapshots on the worker, " + generator.PackOverflows + " overflowed)");
                GeneratorKeyframesReady = generator.KeyframesReady;
                GeneratorSnapshots = generator.SnapshotsBuilt;
                GeneratorPackOverflows = generator.PackOverflows;
                GeneratorWorkerMsTotal = generator.WorkerMsTotal + (warpTier != null ? warpTier.WorkerMsTotal : 0.0);
            }
            catch (Exception e)
            {
                Fail("the generator stopped: " + e.GetType().Name + ": " + e.Message);
                SayGenerator("stopped: " + e.GetType().Name + ": " + e.Message + TryAgainNote);
                Stop();
            }
        }

        // D-GF-41: the generator's CPU part, made on a pool thread (no KSP or Unity call inside)
        private sealed class GeneratorPrep
        {
            internal BodyWeather Weather;
            internal SkeletonBody Body;
            // the systems' mean's store note and the body's construction time (logged on the main thread)
            internal string MeanNote;
            internal ReDefinition.Atmospheres.Skeleton.Skeleton[] Skeletons;
        }

        private System.Threading.Tasks.Task<GeneratorPrep> generatorPrep;

        // starts the CPU part; the KSP reads here on the main thread
        private void StartPrep(TerrainRaster raster)
        {
            double year = home.orbit != null ? home.orbit.period : 0.0, radius = home.Radius;
            GeneratorFacts facts = Facts();
            string meanDir = StoreDir;
            generatorPrep = System.Threading.Tasks.Task.Run(() => PrepareGenerator(facts, raster, year, radius, meanDir));
        }

        private static GeneratorPrep PrepareGenerator(GeneratorFacts facts, TerrainRaster raster, double year, double radius, string dir)
        {
            // D-MOD-1: the home body's I6 generator record from its facts (column G2; composition and refusal G3)
            var p = new GeneratorPrep { Weather = BodyWeather.Resolve(facts) };
            if (p.Weather.Refusal != null || p.Weather.GpuRefusal != null) return p;
            // G4: the body's own sheet (its s_v from I6; on the home body equal to the field's)
            // D-GF-134: the systems' mean beside the field tables (SystemMeanStore, dir = StoreDir read on the main thread): a later start of
            // the same body reads it
            ulong meanKey = SystemMeanStore.Key(p.Weather.Sheet, radius, 0.0, year, GeneratorSeed, raster, true, facts.Surface);
            string meanNote;
            SystemMean stored = SystemMeanStore.TryLoad(dir, meanKey, out meanNote);
            var meanWatch = System.Diagnostics.Stopwatch.StartNew();
            p.Body = new SkeletonBody(p.Weather.Sheet, radius, 0.0, year, GeneratorSeed, raster, true, p.Weather, stored);
            if (stored == null && dir != null)
            {
                try
                {
                    SystemMeanStore.Save(dir, meanKey, p.Body.SystemsMean);
                    meanNote += "; computed and written";
                }
                catch (Exception e)
                {
                    meanNote += "; write failed (" + e.GetType().Name + ")";
                }
            }
            p.MeanNote = "systems' mean " + meanNote + ", body " + meanWatch.Elapsed.TotalMilliseconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms";
            p.Skeletons = GeneratorI1Host.PrepareSkeletons(p.Body);
            // GF-REBIND check F6: the cell steering's static tables here on the pool thread, not in the main thread's regime.cells step
            CellSteering.WarmUp();
            return p;
        }

        // The store of what a start of a body computed (the systems' mean; the dome field's threshold tables beside it) in the mod's PluginData.
        internal static string StoreDir
        {
            get
            {
                return Path.Combine(KSPUtil.ApplicationRootPath, Path.Combine("GameData", Path.Combine("ReDefinition",
                    Path.Combine("Atmospheres", Path.Combine("PluginData", "field-tables")))));
            }
        }

        // D-GF-41: the generator's and the warp tier's lat/lon tables on pool threads, off the main thread's generator start
        private static void PrewarmTables()
        {
            WarpTierGrid.Prewarm(L0Cube.N);
            WarpTierGrid.Prewarm(WarpTierGrid.DefaultN);
            RdfGrid.PrewarmNodeArrivalTable();
        }

        // LOAD PATH (k20l 221842: 24 GC frames in the Space Center against 8 without the host, up to 155.9 ms): the one-off CPU work of the
        // generator's start (its record, SkeletonBody, the 5 skeletons, the cell steering tables: GeneratorPrep) starts as soon as the body's
        // inputs are ready - in the main menu when that is there - instead of after a reader's bind in the Space Center. It depends only on the body's
        // facts and raster, not on the game's UT or the GPU; RunGenerator takes the finished task
        private void Prewarm(TerrainRaster raster)
        {
            if (generator == null && generatorStart == null && generatorPrep == null && !generatorTried) StartPrep(raster);
        }

        // the stand-in rule this frame (LoadPath.StandIn)
        private bool StandIn(TimeRecord t)
        {
            if (generator == null) return false;
            bool brackets = BracketsAt(t.WeatherUt);
            foreach (GuardedReader r in readers)
                if (r.Reads && LoadPath.StandIn(brackets, r.HasFront, r.WantsNextAtOnce, r.ShowsWarpTier)) return true;
            return false;
        }

        // the coarse stand-in: wanted this frame, frames it was wanted
        internal static bool StandInWanted { get; private set; }
        internal static long StandInFrames { get; private set; }

        private static void SayGenerator(string status)
        {
            if (status == GeneratorStatus) return;
            GeneratorStatus = status;
            AtmospheresLog.Say("weather host: generator I1 " + status);
        }

        // ---------------------------------------------------------------- the warp tier (WarpTierHost)

        // GF-BUGS-1 item 1 THE WARP TIER ON THE GAME PATH (S0-PLAN P21 "W ... feeding" the field; D-P21-3 the clouds move under warp; D-P21-4
        // / D-P21-5 the strided W states): k20b 20261219-005257 showed the field on the stub through the whole warp pass (1 000x and above
        // are class W, RateClasses: R3's margin rate 529x; the full classes' plan builds nothing in W and the host had no tier). The tier
        // (WarpTierHost: its own worker and skeleton, the RDF host's tables, three I1 states on grid L0, 7 GPU slices per state) is made at
        // the first frame I12 names class W (its 3 x 47 MB of I1 only for a game that warps that fast) and stepped every frame from then
        // on (a cut resets it; outside W it builds nothing); TryBracket reads its complete states while the full classes have no
        // bracket. Released with the generator. Rows: states built, the stride.
        private WarpTierHost warpTier;
        private ComputeShader regimeCompute;
        internal static int WarpTierStates { get; private set; }
        internal static double WarpTierStrideS { get; private set; } = double.NaN;
        internal static long WarpTierSlicesHeld { get; private set; }

        // GF-BUGS-1 check F5: the tier's own failure path: a tier that throws is released and stays off (WarpTierStatus says why); the
        // generator and the full classes run on (the field then has no bracket under W as before the tier)
        internal static string WarpTierStatus { get; private set; } = "off";
        private bool warpTierFailed;
        // GF-BUGS-1 check F2: the least real seconds between two tier states the field reads (GPF-1: the CPU build's share is gone with the
        // feed; the chain's bake is far below it)
        internal const double WarpStateMinRealS = 3.0;
        // GF-BUGS-1: the tier's bracket is read only while its lag is at most this many strides (the feed's rule before GPF-1)
        internal const double MaxWarpLagStrides = 2.0;

        // standIn: LOAD PATH's coarse stand-in (the tier builds its bracket in any class, WarpTierHost.Frame)
        private void RunWarpTier(TimeRecord t, bool standIn)
        {
            if (warpTierFailed || warpTier == null) return;
            try
            {
                warpTier.MinStateRealS = WarpStateMinRealS;
                // D-GF-49: the tier's slice is the W weather's source: booked in the pot inside B less the reader's reserve (check F4: no
                // borrowing ahead); A3 H5: a state's upload (slot, heads, cell list) booked the same way, by its bytes
                warpTier.Frame(t, pot.Left() >= warpTier.SliceMs, pot.Left(), standIn);
                if (warpTier.DispatchedSlice) pot.TrySpend(warpTier.SliceMs);
                if (warpTier.UploadedState) pot.TrySpend(warpTier.UploadMsLast);
                if (warpTier.HeldSlice) WarpTierSlicesHeld++;
                if (warpTier.HeldUpload) WarpTierUploadsHeld++;
                WarpTierStates = warpTier.Frames;
                WarpTierStrideS = warpTier.Plan.StrideS;
            }
            catch (Exception e)
            {
                FailWarpTier(e);
            }
        }

        private void FailWarpTier(Exception e)
        {
            warpTierFailed = true;
            try
            {
                if (warpTier != null) warpTier.Dispose();
            }
            catch (Exception)
            {
                // the tier's release failed as well; the status below names the first failure
            }
            warpTier = null;
            DropPendingWarpTier();
            Exception inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
            SayWarpTier("FAILED (off until the next load or the next body): " + inner.GetType().Name + ": " + inner.Message);
        }

        // A3 H1 THE WARP TIER'S STAGED START (D-GF-54 / GF-BIND, rev 4 B8; field-host audit 2026-12-21 #1: the tier was built in ONE main-
        // thread frame the first time I12 named class W - the worker's Skeleton, its threads, the slot / heads / 3 MB lat/lon upload, the
        // held states' buffers - neither staged nor booked). Now as the generator's start: at the first frame I12 names W the CPU part (the
        // worker's Skeleton, the tier grid's lat/lon table) on a pool thread; then the constructor (no GPU object, no upload; StartSteps
        // "warp_tier.construct", off the frame's headroom like the generator's) and its staged steps (StartSteps "warp_tier.*") within the
        // frame's start budget, called before the producers like the other starts; the tier is used once its start is done
        // (until then the field reads no tier bracket, as before the tier existed). Row: WarpTierStartS (from W named to the tier done)
        private System.Threading.Tasks.Task<WarpTierBuilder> warpTierPrep;
        private WarpTierHost pendingWarpTier;
        private StagedStart warpTierStart;
        private double warpTierStartS0 = double.NaN;
        internal static double WarpTierStartS { get; private set; } = double.NaN;
        internal static long WarpTierUploadsHeld { get; private set; }

        private void RunWarpTierStart()
        {
            if (warpTier != null || warpTierFailed || generator == null || !TimeService.Running) return;
            try
            {
                if (warpTierStart != null)
                {
                    RunStart(warpTierStart);
                    if (!warpTierStart.Done) return;
                    warpTier = pendingWarpTier;
                    pendingWarpTier = null;
                    warpTierStart = null;
                    warpTier.Gpu.Forces = generator.Forces;
                    WarpTierStartS = PotClockS() - warpTierStartS0;
                    SayWarpTier("started (VRAM " + warpTier.Gpu.VramMb.ToString("0") + " MB)");
                    return;
                }
                if (warpTierPrep == null)
                {
                    // LOAD PATH: also for the coarse stand-in (StandInWanted, last tick's rule) in any class
                    if ((TimeService.Current.RateClass != RateClass.W && !StandInWanted) || regimeCompute == null || generatorBody == null) return;
                    SkeletonBody body = generatorBody;
                    const int n = WarpTierGrid.DefaultN;
                    warpTierStartS0 = PotClockS();
                    // LOAD PATH (k20l 215558: warp_tier.worker 20.1 ms on the main thread): the worker's builder (cell list, tracks) here too
                    warpTierPrep = System.Threading.Tasks.Task.Run(() =>
                    {
                        WarpTierGrid.LatLonTable(n);
                        return new WarpTierBuilder(new ReDefinition.Atmospheres.Skeleton.Skeleton(body), n);
                    });
                    SayWarpTier("starting (its CPU part on a pool thread)");
                    return;
                }
                if (!warpTierPrep.IsCompleted) return;
                // GF-BUGS-4 check F8: the constructor is start work too; not in a tick whose start budget another start already spent
                if (startRanThisTick && pot.StartBudgetMs(StartFloorMs()) <= 0.0) return;
                System.Threading.Tasks.Task<WarpTierBuilder> prep = warpTierPrep;
                warpTierPrep = null;
                WarpTierBuilder builder = prep.Result;
                var start = new StagedStart();
                long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                pendingWarpTier = new WarpTierHost(regimeCompute, generatorBody, generatorLv, WarpTierGrid.DefaultN, WarpTierHost.DefaultSlices, generator, false,
                    builder.Skeleton, (nm, a, mb) => start.Add(nm, a, mb), builder);
                double constructMs = (System.Diagnostics.Stopwatch.GetTimestamp() - c0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                StartSteps.Record("warp_tier.construct", constructMs);
                NoteStart(constructMs);
                startRanThisTick = true;
                warpTierStart = start;
                SayWarpTier("starting (" + start.Count + " staged steps)");
            }
            catch (Exception e)
            {
                FailWarpTier(e);
            }
        }

        // a warp tier start in progress released with what its steps made
        private void DropPendingWarpTier()
        {
            if (pendingWarpTier != null)
            {
                try
                {
                    pendingWarpTier.Dispose();
                }
                catch (Exception)
                {
                    // a half-made tier's release failed; nothing of it is used
                }
            }
            pendingWarpTier = null;
            warpTierStart = null;
            warpTierPrep = null;
            warpTierStartS0 = double.NaN;
        }

        private static void SayWarpTier(string status)
        {
            if (status == WarpTierStatus) return;
            WarpTierStatus = status;
            AtmospheresLog.Say("weather host: warp tier " + status);
        }

        // ---------------------------------------------------------------- the reads

        // whether the full classes' keyframes stand around the UT
        internal bool BracketsAt(double ut)
        {
            int a, b;
            double alpha;
            return generator != null && generator.TryBracket(ut, out a, out b, out alpha);
        }

        // the bracket of a weather UT: the full classes' packed keyframes, else the warp tier's states while its lag is at most
        // MaxWarpLagStrides strides. The generator must run (Runs)
        internal bool TryBracket(double ut, out WeatherBracket w)
        {
            w = new WeatherBracket { N = L0Cube.N };
            double alpha, lag;
            if (generator.TryBracket(ut, out w.SlotA, out w.SlotB, out alpha))
            {
                w.A = generator.Regime.Packed(w.SlotA);
                w.B = generator.Regime.Packed(w.SlotB);
                w.UtA = generator.KeyUtOf(w.SlotA);
                w.UtB = generator.KeyUtOf(w.SlotB);
                return w.A != null && w.B != null && w.UtB > w.UtA;
            }
            if (warpTier != null && warpTier.TryBracket(ut, out w.SlotA, out w.SlotB, out alpha, out lag) && lag <= MaxWarpLagStrides * warpTier.Plan.StrideS)
            {
                w.A = warpTier.Gpu.PackedOf(w.SlotA);
                w.B = warpTier.Gpu.PackedOf(w.SlotB);
                w.N = warpTier.Gpu.GridN;
                w.UtA = warpTier.KeyUtOf(w.SlotA);
                w.UtB = warpTier.KeyUtOf(w.SlotB);
                w.WarpTier = true;
                return w.A != null && w.B != null && w.UtB > w.UtA;
            }
            return false;
        }

        // the two slots still hold those keyframes (same buffers, same UTs, ready)
        internal bool Holds(bool tier, int ia, int ib, double ta, double tb, ComputeBuffer a, ComputeBuffer b)
        {
            if (ia < 0 || ib < 0 || a == null || b == null) return false;
            if (tier)
                return warpTier != null && warpTier.KeyReady(ia) && warpTier.KeyReady(ib) && warpTier.KeyUtOf(ia) == ta && warpTier.KeyUtOf(ib) == tb
                       && ReferenceEquals(warpTier.Gpu.PackedOf(ia), a) && ReferenceEquals(warpTier.Gpu.PackedOf(ib), b);
            return generator != null && generator.KeyReady(ia) && generator.KeyReady(ib) && generator.KeyUtOf(ia) == ta && generator.KeyUtOf(ib) == tb
                   && ReferenceEquals(generator.Regime.Packed(ia), a) && ReferenceEquals(generator.Regime.Packed(ib), b);
        }

        // GPF-1 Done VRAM row (D-VRAM-1): counted from the buffers' sizes
        private void NoteVram()
        {
            GeneratorVramMb = generator != null ? generator.VramMb : 0.0;
            WarpTierVramMb = warpTier != null ? warpTier.Gpu.VramMb : 0.0;
        }

        // ---------------------------------------------------------------- the end

        // The generator and the warp tier released with their starts, the rate classes back on the reference lattice; the readers are told after it,
        // in the same call (no frame is drawn between), so that nothing a reader or a release does wrong keeps the rest from being released
        private void Stop()
        {
            WarpTierHost tier = warpTier;
            GeneratorI1Host gen = generator;
            warpTier = null;
            generator = null;
            generatorBody = null;
            warpTierFailed = false;
            StandInWanted = false;
            TimeService.SetLattice(null);
            // the forced deck goes with the generator (a solve still running is dropped; the request stays the probe's)
            overcastSolve = null;
            overcastFailed = false;
            // GF-BIND / A3 H1: a start in progress is released with what its steps made
            DropPendingGenerator();
            DropPendingWarpTier();
            if (tier != null)
            {
                LetGo("the warp tier", tier.Dispose);
                SayWarpTier("off");
            }
            if (gen != null) LetGo("the generator", gen.Dispose);
            if (OvercastApplied) SayOvercast("off (the generator was released)");
            OvercastApplied = false;
            for (int i = 0; i < readers.Count; i++) readers[i].SourceEnds(Failure);
        }

        private static void LetGo(string what, Action release)
        {
            try
            {
                release();
            }
            catch (Exception e)
            {
                AtmospheresLog.Say("weather host: " + what + "'s release failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // Stop, and the next Step starts the generator anew (the weather off, a rebind); why: the status line of a running generator
        private void Release(string why)
        {
            if (generator != null) SayGenerator(why);
            Stop();
            generatorTried = false;
            generatorPrep = null;
        }

        // ---------------------------------------------------------------- forced weather (test switches)

        // K20 FIXED-OVERCAST (DECISIONS D-INTEGRATION-1 (1)): the test DLL's request (S0Probe's field.overcast cell) for a full overcast deck
        // over what is drawn, so that the fps gate also sees heavy cloud: the generator's I11-Force (I11Force, the WeatherPlayer scenes' NsSc
        // regime, P20bI1ParityScene), its place, reach and cover from the reader (IWeatherReader.OvercastDeck; beyond the regime's reach the
        // force holds x = 1 and reports the cover it reaches). OFF BY DEFAULT, no player setting; the host never sets it itself. Applied: the
        // generator's forces are set and its plan is reset, so every keyframe is rebuilt forced at the same UTs (IWeatherReader.KeyframesRebuilt).
        // Removed: the request off does the same with no force; Stop releases the generator and with it the force.
        internal static volatile bool ForceOvercast;
        internal static string OvercastStatus { get; private set; } = "off";
        internal static bool OvercastApplied { get; private set; }
        internal static bool OvercastReachable { get; private set; }
        internal static double OvercastReachedCover { get; private set; } = double.NaN;
        internal static double OvercastX { get; private set; } = double.NaN;
        internal static double OvercastRadiusM { get; private set; } = double.NaN;
        private System.Threading.Tasks.Task<I11Force> overcastSolve;
        private bool overcastFailed;
        // GF1 (CODE-CHECK fix 6): the force's solve on the pool thread, seconds of real time (NaN before)
        internal static double OvercastSolveSeconds { get; private set; } = double.NaN;
        private double overcastSolveStart;

        // One frame of the request (main thread, generator running): the solve runs on a pool thread with its own Skeleton of the
        // generator's body (the sole-owner rule: the generator's skeletons are never touched here), then the force is applied.
        private void StepOvercast()
        {
            bool want = ForceOvercast;
            if (overcastSolve != null)
            {
                if (!overcastSolve.IsCompleted) return;
                System.Threading.Tasks.Task<I11Force> t = overcastSolve;
                overcastSolve = null;
                OvercastSolveSeconds = PotClockS() - overcastSolveStart;
                if (t.IsFaulted || t.IsCanceled || t.Result == null)
                {
                    Exception e = t.Exception != null ? t.Exception.GetBaseException() : null;
                    overcastFailed = true;
                    SayOvercast("FAILED: the solve " + (e != null ? e.GetType().Name + ": " + e.Message : "gave nothing"));
                    return;
                }
                if (!want)
                {
                    SayOvercast("off (solved, not applied)");
                    return;
                }
                I11Force f = t.Result;
                OvercastReachable = f.Reachable;
                OvercastReachedCover = f.ReachedCover;
                OvercastX = f.X;
                OvercastRadiusM = f.RadiusM;
                ApplyForces(new[] { f });
                OvercastApplied = true;
                SayOvercast("applied: NsSc over the field, radius " + f.RadiusM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m, cover "
                            + f.Cover.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " requested, "
                            + f.ReachedCover.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " reached at the centre (x "
                            + f.X.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + (f.Reachable ? "" : ", beyond the regime's reach") + ")");
                return;
            }
            if (!want) overcastFailed = false;
            if (want == OvercastApplied) return;
            if (!want)
            {
                ApplyForces(null);
                OvercastApplied = false;
                SayOvercast("off (removed)");
                return;
            }
            if (overcastFailed || generatorBody == null) return;
            I11Force force = null;
            foreach (GuardedReader r in readers)
                if (r.Reads && (force = r.OvercastDeck()) != null) break;
            if (force == null) return;
            SkeletonBody body = generatorBody;
            float lv = generatorLv;
            double ut = TimeService.Current.WeatherUt;
            overcastSolveStart = PotClockS();
            overcastSolve = System.Threading.Tasks.Task.Run(() =>
            {
                var sk = new ReDefinition.Atmospheres.Skeleton.Skeleton(body);
                force.Solve(sk, sk.At(ut), lv);
                return force;
            });
            SayOvercast("solving");
        }

        // The generator's forces set (null: the natural weather) and every keyframe rebuilt; the reader follows the new keyframes.
        private void ApplyForces(I11Force[] forces)
        {
            generator.Forces = forces;
            generator.Reset();
            if (warpTier != null)
            {
                warpTier.Gpu.Forces = forces;
                warpTier.Reset();
            }
            foreach (GuardedReader r in readers) r.KeyframesRebuilt(true);
        }

        private static void SayOvercast(string status)
        {
            if (status == OvercastStatus) return;
            OvercastStatus = status;
            AtmospheresLog.Say("weather host: overcast force " + status);
        }

        // TEST SWITCH (the k20l start's lp.standin cell; off by default, never set by the host): the next running tick drops the generator's
        // keyframes and the tier's states, and the reader's next front is forced (a cold catch-up as after a cut that kept nothing)
        internal static volatile bool ColdRestartWanted;
        internal static int ColdRestarts { get; private set; }

        private void ColdRestart()
        {
            ColdRestartWanted = false;
            generator.Reset();
            if (warpTier != null) warpTier.Reset();
            foreach (GuardedReader r in readers) r.KeyframesRebuilt(false);
            ColdRestarts++;
            AtmospheresLog.Say("weather host: cold restart (test switch): the generator's keyframes and the tier's states dropped");
        }

        // ---------------------------------------------------------------- the budget of a frame

        // D-GF-49 THE ONE BACKGROUND POT PER FRAME (BackgroundGpuPot: B = min(cap, headroom to 20 ms - 0.05 ms), cap clamp(h / 2, 0.5, 4.0)
        // ms, the guard, the initial build's B_init for <= 3 s; D-GF-53): the generator (urgent or not), the warp tier and the reader's own
        // work are booked in it (replaces D-GF-35's producer budget, whose urgent generator ran at b_gen outside it); the reader's reserve
        // is booked first. The bracket's lead that makes the generator urgent (real s)
        internal const double GeneratorLeadRealS = 40.0;
        private readonly BackgroundGpuPot pot = new BackgroundGpuPot();
        internal BackgroundGpuPot Budget { get { return pot; } }
        // the pot of the running host (the probe's window rows; null while off)
        internal static BackgroundGpuPot Pot { get; private set; }
        internal static double PotBMsLast { get; private set; } = double.NaN;
        internal static double PotClockS() { return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency; }

        // the I3 initial events (rev 4 C.1: a body's first entry this session, and game / save load and revert - AUDIT 2026-12-21 H4): the
        // bodies whose first load and initial build ran since the last game-state reset (InitialEvents)
        internal static readonly InitialEvents Initials = new InitialEvents();
        internal static int InitialBuilds { get; private set; }
        // the initial builds a game-state reset started for the running generator (a row; H4)
        internal static int ResetInitialBuilds { get; private set; }
        // the pot clock (PotClockS) of the last game-state reset the host took (NaN: none; the probe's window start)
        internal static double ResetSeenAtS { get; private set; } = double.NaN;

        // H4: a game-state reset (TimeService GameLoaded / Revert cut) makes the next entries initial again; the running generator's cold
        // catch-up after the cut is the initial build (B_init for <= 3 s, rev 4 B3 / C.1). A weather that failed tries once more (TryAgain).
        // Seen by the weather's tick alone, once
        private void ObserveGameReset()
        {
            string running = generator != null && home != null ? home.bodyName : null;
            int resets = Initials.Resets;
            bool initial = Initials.ObserveReset(TimeService.Current.GameResetCounter, running);
            if (Initials.Resets != resets)
            {
                ResetSeenAtS = PotClockS();
                TryAgain();
            }
            if (!initial) return;
            pot.StartInitial(PotClockS());
            InitialBuilds++;
            ResetInitialBuilds++;
            AtmospheresLog.Say("weather host: game-state reset (" + TimeService.Current.Cut + "): the catch-up of " + running
                               + " is an initial build (H4)");
        }

        // GF-BIND THE STAGED START (k20b 20261220-203639: the bind 114.7 ms, the generator's start 125.4 ms, the chain's targets 49.0 ms in
        // one frame each): the reader's own starts, the generator's GPU objects and uploads (in chunks) and the warp tier's run as StagedStart
        // steps within the start budget per host tick (shared by the starts of a tick). Rows: StartSteps (per step group: the longest step,
        // sum, steps), the longest start frame and the start frames (S0Probe host_tick_start_*).
        // GF-BUGS-4 check F6: the budget per tick comes from the view's headroom (BackgroundGpuPot.StartBudgetMs: h - B, the 45 fps frame in
        // a body's first load), no longer a fixed 8 ms; a step above it still runs alone in its frame (the start always moves on)
        internal static readonly StartLog StartSteps = new StartLog();
        // check F8: a start step already ran this tick (a further start's first step then needs the budget too)
        private bool startRanThisTick;

        internal double RunStart(StagedStart s)
        {
            // GF-BUGS-4 split check F1: StagedStart.RunInTick judges "a start ran this tick" by Progress (Next stands still while a divisible
            // upload is part done)
            // D-GF-64 (4): under the rebind's floor the plain steps are estimated at their measured runs (StagedStart.RunFrame measured)
            OpenFirstLoad();
            double floor = StartFloorMs();
            double spent = StagedStart.RunInTick(s, pot.StartBudgetMs(floor), StartSteps, ref startRanThisTick, floor > 0.0);
            pot.NoteStart(spent);
            return spent;
        }

        // start work outside a StagedStart's steps (the generator's constructor, the reader's finish of a bind): off the frame's headroom and
        // out of the pot's frame time like the staged steps (check F7 / F8)
        internal void NoteStart(double ms)
        {
            pot.NoteStart(ms);
        }

        // D-GF-64 (4) THE REBIND'S START FLOOR (RebindStartFloor): from a rebind until its last start ends, the starts may take FloorMs per
        // frame regardless of the view's headroom (not in a body's first load: its 45 fps allowance stays). Rows S0Probe host_rebind_*
        internal static readonly RebindStartFloor RebindFloor = new RebindStartFloor();

        private double StartFloorMs() { return RebindFloor.FloorFor(PotClockS(), pot.FirstLoad); }

        // check F6: a body's first load this session opens the start's 45 fps allowance (<= 3 s) at the first start on it, a reader's or the
        // generator's; a rebind to a body loaded before does not
        private bool firstStartSeen;

        private void OpenFirstLoad()
        {
            if (firstStartSeen || home == null) return;
            firstStartSeen = true;
            if (Initials.OpenFirstLoad(home.bodyName)) pot.StartFirstLoad(PotClockS());
        }

        // the worker cap in force (0: none; WorkerCap)
        internal static int CapThreads { get; private set; }

        // LOAD PATH (k20l 221842 vs k20lb 221550): our CPU work is capped while the host pre-warms in a scene the player sees (the Space
        // Center, the editors: WorkerCap.For), uncapped in the main menu and in the flight
        private static void CapWorkers(bool cap)
        {
            if (cap) WorkerCap.Set(WorkerCap.For(Environment.ProcessorCount));
            else WorkerCap.Clear();
            CapThreads = WorkerCap.Threads == WorkerCap.Unlimited ? 0 : WorkerCap.Threads;
        }
    }
}
