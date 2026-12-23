using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.GameWeather
{
    // THE WEATHER HOST AND ITS MODULE. The game path is not run here (no body, no GPU); checked is what holds without the engine: there is one
    // host and one owner, the clouds switched off leave its state alone, the readers' rules, and the second try after an exception.
    [TestClass]
    public class WeatherHostTests
    {
        private sealed class Reader : IWeatherReader
        {
            internal bool On = true, Holds;
            internal int Prepared, Started;
            internal readonly List<string> Ends = new List<string>();
            internal Action OnPrepare;
            public bool Reads { get { return On; } }
            public bool HoldsWeather { get { return Holds; } }
            public bool StartsDone { get { return true; } }
            public bool LeavesBody(CelestialBody next) { return true; }
            public void Prepare() { Prepared++; if (OnPrepare != null) OnPrepare(); }
            public double ReserveMs(BackgroundGpuPot pot) { return 0.0; }
            public void RunStarts() { Started++; }
            public bool HasFront { get { return false; } }
            public bool WantsNextAtOnce { get { return true; } }
            public bool ShowsWarpTier { get { return false; } }
            public void KeyframesRebuilt(bool forced) { }
            public void SourceEnds(string why) { Ends.Add(why); }
            internal string LetGo;
            public void Detached(string why) { LetGo = why; }
            public I11Force OvercastDeck() { return null; }
        }

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        private static void Set(object o, Type t, string property, object value)
        {
            t.GetProperty(property, Any).GetSetMethod(true).Invoke(o, new[] { value });
        }

        // a scene without the game's bodies: nothing is bound or started, everything else of a tick runs
        private static WeatherScene Ksc()
        {
            return new WeatherScene { Scene = GameScenes.SPACECENTER,Role = LoadPath.HostScene.Prewarm };
        }

        private Action<string> say;
        private readonly List<string> lines = new List<string>();
        private TimeCore core;
        private bool cloudsWere;
        private S0FieldHost clouds;
        private WeatherModule module;

        [TestInitialize]
        public void Begin()
        {
            say = AtmospheresLog.SayLine;
            lines.Clear();
            AtmospheresLog.SayLine = lines.Add;
            core = new TimeCore();
            TimeService.Attach(core);
            cloudsWere = S0FieldHost.Enabled;
            clouds = new S0FieldHost();
            clouds.Init();
            module = new WeatherModule(Ksc, () => 16.0);
        }

        [TestCleanup]
        public void End()
        {
            WeatherModule.Host.Detach(clouds);
            S0FieldHost.Enabled = cloudsWere;
            module.Shutdown();
            Set(null, typeof(WeatherHost), "StandInWanted", false);
            TimeService.Detach(core);
            TimeService.Publish(default(TimeRecord));
            AtmospheresLog.SayLine = say;
        }

        // the frame of the two modules in their order, the clouds switched off
        private void TicksWithTheCloudsOff(int n)
        {
            S0FieldHost.Enabled = false;
            for (int i = 0; i < n; i++)
            {
                module.Tick(0.016f);
                clouds.Tick(0.016f);
            }
        }

        // --- the five traps of a second owner (the check of d626ce92, B1) ---------------------------------------------------------------------

        [TestMethod]
        public void TheCloudsOffLeaveTheLatticeOfTheRateClasses()
        {
            var lattice = new WeatherLattice(0.5 * WeatherLattice.Reference.KeyframeSeconds);
            TimeService.SetLattice(lattice);
            TicksWithTheCloudsOff(3);
            Assert.AreSame(lattice, core.Lattice, "a cloud host that is off must not put the reference lattice back");
        }

        [TestMethod]
        public void TheCloudsOffLeaveTheStandInRule()
        {
            Set(null, typeof(WeatherHost), "StandInWanted", true);
            TicksWithTheCloudsOff(3);
            Assert.IsTrue(WeatherHost.StandInWanted, "the warp tier's start reads it (another reader may still want the stand-in)");
        }

        [TestMethod]
        public void TheCloudsOffLeaveTheRebindsFloorAndTheWorkerCap()
        {
            WeatherHost.RebindFloor.Begin(WeatherHost.PotClockS());
            TicksWithTheCloudsOff(3);
            Assert.IsTrue(WeatherHost.RebindFloor.Open, "the floor of a running rebind stays open");
            Assert.AreEqual(WorkerCap.For(Environment.ProcessorCount), WorkerCap.Threads, "the Space Center's cap stays in force");
            module.Shutdown();
            Assert.IsFalse(WeatherHost.RebindFloor.Open);
            Assert.AreEqual(WorkerCap.Unlimited, WorkerCap.Threads, "the weather's own end lifts it");
        }

        [TestMethod]
        public void AGameResetIsTakenOnceByOneOwner()
        {
            TimeService.Publish(new TimeRecord { GameResetCounter = 4711 });
            module.Tick(0.016f);
            int resets = WeatherHost.Initials.Resets;
            // a body's first build after the reset: a second taker would clear it again
            Assert.IsTrue(WeatherHost.Initials.TakeInitial("Testbody"));
            TicksWithTheCloudsOff(3);
            Assert.AreEqual(resets, WeatherHost.Initials.Resets);
            Assert.IsFalse(WeatherHost.Initials.TakeInitial("Testbody"), "the initial build of the session is counted once");
            TimeService.Publish(new TimeRecord { GameResetCounter = 4712 });
            TicksWithTheCloudsOff(2);
            Assert.AreEqual(resets + 1, WeatherHost.Initials.Resets, "seen with the clouds off as well");
        }

        [TestMethod]
        public void TheStartLogsTickIsClosedOnceByTheWeather()
        {
            var reader = new Reader();
            WeatherModule.Host.Attach(reader);
            try
            {
                FieldInfo acc = typeof(StartLog).GetField("frameAcc", Any);
                reader.OnPrepare = () =>
                {
                    var s = new StagedStart();
                    s.Add("test.step", () => System.Threading.Thread.Sleep(2), 0.0);
                    WeatherModule.Host.RunStart(s);
                };
                TicksWithTheCloudsOff(1);
                reader.OnPrepare = null;
                Assert.IsTrue((double)acc.GetValue(WeatherHost.StartSteps) > 0.0, "the readers' own ticks still belong to the frame");
                module.Tick(0.016f);
                Assert.AreEqual(0.0, (double)acc.GetValue(WeatherHost.StartSteps), "closed by the next tick of the weather");
            }
            finally
            {
                WeatherModule.Host.Detach(reader);
            }
        }

        // --- one owner --------------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void ThereIsOneHostAndOnlyItsModuleDrivesIt()
        {
            string root = Path.Combine(P17I1LayoutTests.RepoRoot(), "src");
            var made = new List<string>();
            var owner = new Regex(@"\bnew WeatherHost\(|\bWeatherModule\.Host\.(Tick|SwitchOff)\(|\bweather\.(Tick|SwitchOff)\(|\bTimeService\.SetLattice\(|\bWorkerCap\.(Set|Clear)\(");
            foreach (string f in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                if (f.IndexOf(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) >= 0) continue;
                if (owner.IsMatch(Code(f))) made.Add(Path.GetFileName(f));
            }
            made.Sort(StringComparer.Ordinal);
            CollectionAssert.AreEqual(new[] { "WeatherHost.cs", "WeatherModule.cs" }, made, string.Join(", ", made.ToArray()));
            Assert.AreEqual(1, Regex.Matches(Code(Path.Combine(root, "Atmospheres", "GameWeather", "WeatherModule.cs")), @"\bnew WeatherHost\(").Count);
        }

        [TestMethod]
        public void TheWeatherTicksAfterTheTerrainRastersAndBeforeEveryReader()
        {
            var order = new List<string>();
            foreach (Type t in ModuleRegistry.Discover(typeof(WeatherModule).Assembly)) order.Add(t.Name);
            int weather = order.IndexOf("WeatherModule");
            Assert.IsTrue(weather > order.IndexOf("TerrainRasterModule") && order.IndexOf("TerrainRasterModule") > order.IndexOf("TimeServiceModule"));
            foreach (Type t in typeof(WeatherModule).Assembly.GetTypes())
                if (t.IsClass && typeof(IWeatherReader).IsAssignableFrom(t) && typeof(IAtmospheresModule).IsAssignableFrom(t))
                    Assert.IsTrue(order.IndexOf(t.Name) > weather, t.Name + " ticks before the weather");
        }

        [TestMethod]
        public void ItsSourcesNameNothingOfTheDomeField()
        {
            string root = Path.Combine(P17I1LayoutTests.RepoRoot(), "src", "Atmospheres");
            var files = new List<string>();
            // the host and what makes its keyframes (the regime pass, the warp tier)
            foreach (string dir in new[] { "GameWeather", "Regime" }) files.AddRange(Directory.GetFiles(Path.Combine(root, dir), "*.cs"));
            Assert.IsTrue(files.Count > 11, files.Count + " files");
            var old = new Regex(@"\b(DensityField|CloudRender|MarchLibrary|FieldQuery|FieldHost\w*|FieldChain\w*|CoverUnion|StubPlace|StubI1|DensityFieldSlice|S0FieldHost)\b|\bSites\.");
            foreach (string f in files)
            {
                Match m = old.Match(Code(f));
                Assert.IsFalse(m.Success, Path.GetFileName(f) + " names " + m.Value);
            }
        }

        private static string Code(string file)
        {
            return Regex.Replace(File.ReadAllText(file), @"//[^\n]*", "");
        }

        // --- the readers ------------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void OffItRunsNothingAndTellsItsReaderOnce()
        {
            var reader = new Reader();
            var host = new WeatherHost();
            host.Attach(reader);
            host.Attach(reader);
            host.Tick(Ksc(), true, () => 16.0);
            Assert.AreEqual(1, reader.Prepared, "attached once, prepared in every tick");
            Assert.AreEqual(0, reader.Started, "no body, no producers, no starts");
            Assert.IsFalse(host.Runs || host.Starting);
            Assert.AreEqual(WeatherHost.BodyState.None, host.State);
            Assert.IsNull(host.Body);
            Assert.IsFalse(host.BracketsAt(0.0), "no generator, no bracket");
            Assert.IsFalse(host.Holds(false, 0, 1, 0.0, 1.0, null, null));
            Assert.AreEqual(0, reader.Ends.Count);
            for (int i = 0; i < 3; i++) host.Tick(default(WeatherScene), false, () => { throw new InvalidOperationException("off: no frame time is asked"); });
            CollectionAssert.AreEqual(new[] { "" }, reader.Ends, "told once, with no failure");
            Assert.AreEqual(4, reader.Prepared);
            host.Detach(reader);
            host.Tick(Ksc(), true, () => 16.0);
            Assert.AreEqual(4, reader.Prepared, "gone: not asked any more");
        }

        [TestMethod]
        public void AReaderThatIsOffOrGoneHoldsNothing()
        {
            var host = new WeatherHost();
            MethodInfo held = typeof(WeatherHost).GetMethod("Held", Any);
            var a = new Reader { Holds = true };
            var b = new Reader();
            host.Attach(a);
            host.Attach(b);
            Assert.IsTrue((bool)held.Invoke(host, null), "a reader that builds or binds holds the generator back");
            a.On = false;
            Assert.IsFalse((bool)held.Invoke(host, null), "switched off or failed it does not");
            a.On = true;
            host.Detach(a);
            Assert.IsFalse((bool)held.Invoke(host, null));
        }

        // a reader that throws in every call (an interface implemented by throws; Detached counts)
        private sealed class Broken : IWeatherReader
        {
            internal string LetGo;
            internal int Asked;
            private Exception No { get { Asked++; return new InvalidOperationException("broken reader"); } }
            public bool Reads { get { throw No; } }
            public bool HoldsWeather { get { throw No; } }
            public bool StartsDone { get { throw No; } }
            public bool LeavesBody(CelestialBody next) { throw No; }
            public void Prepare() { throw No; }
            public double ReserveMs(BackgroundGpuPot pot) { throw No; }
            public void RunStarts() { throw No; }
            public bool HasFront { get { throw No; } }
            public bool WantsNextAtOnce { get { throw No; } }
            public bool ShowsWarpTier { get { throw No; } }
            public void KeyframesRebuilt(bool forced) { throw No; }
            public void SourceEnds(string why) { throw No; }
            public void Detached(string why) { LetGo = why; throw No; }
            public I11Force OvercastDeck() { throw No; }
        }

        [TestMethod]
        public void AReaderThatThrowsIsDetachedAndTheOthersGoOn()
        {
            var host = new WeatherHost();
            var broken = new Broken();
            var good = new Reader();
            host.Attach(broken);
            host.Attach(good);
            for (int i = 0; i < 3; i++) host.Tick(Ksc(), true, () => 16.0);
            Assert.AreEqual(3, good.Prepared, "the weather and the other reader go on");
            Assert.AreEqual(2, broken.Asked, "the failing call and Detached, then never again");
            StringAssert.Contains(broken.LetGo, "Broken.Prepare");
            StringAssert.Contains(broken.LetGo, "broken reader");
            Assert.IsTrue(lines.Exists(l => l.Contains("reader detached") && l.Contains("Broken.Prepare")), "named in the log");
            Assert.IsNull(good.LetGo);
        }

        [TestMethod]
        public void TheWeatherIsReleasedBeforeTheReadersAreToldAndWhateverTheyDo()
        {
            var host = new WeatherHost();
            var broken = new Broken();
            host.Attach(broken);
            var good = new Reader();
            host.Attach(good);
            var lattice = new WeatherLattice(0.5 * WeatherLattice.Reference.KeyframeSeconds);
            TimeService.SetLattice(lattice);
            Set(null, typeof(WeatherHost), "StandInWanted", true);
            typeof(WeatherHost).GetMethod("Fail", Any).Invoke(host, new object[] { "why it ended" });
            typeof(WeatherHost).GetMethod("Release", Any).Invoke(host, new object[] { "off" });
            Assert.AreSame(WeatherLattice.Reference, core.Lattice, "released although the first reader throws");
            Assert.IsFalse(WeatherHost.StandInWanted);
            Assert.IsNotNull(broken.LetGo);
            CollectionAssert.AreEqual(new[] { "why it ended" }, good.Ends, "the reason survives the release");
            Assert.AreEqual("why it ended", host.Failure);
            // the order: the lattice is already the reference one when a reader hears of it
            TimeService.SetLattice(lattice);
            WeatherLattice seen = null;
            var late = new Late { Told = () => seen = core.Lattice };
            host.Attach(late);
            typeof(WeatherHost).GetMethod("Stop", Any).Invoke(host, null);
            Assert.AreSame(WeatherLattice.Reference, seen);
        }

        private sealed class Late : IWeatherReader
        {
            internal Action Told;
            public bool Reads { get { return true; } }
            public bool HoldsWeather { get { return false; } }
            public bool StartsDone { get { return true; } }
            public bool LeavesBody(CelestialBody next) { return true; }
            public void Prepare() { }
            public double ReserveMs(BackgroundGpuPot pot) { return 0.0; }
            public void RunStarts() { }
            public bool HasFront { get { return true; } }
            public bool WantsNextAtOnce { get { return false; } }
            public bool ShowsWarpTier { get { return false; } }
            public void KeyframesRebuilt(bool forced) { }
            public void SourceEnds(string why) { Told(); }
            public void Detached(string why) { }
            public I11Force OvercastDeck() { return null; }
        }

        // five failed ticks in a row: the registry switches the module off for the session; its readers are let go with the reason and the
        // field ends (it is not left hooked in a frozen phase)
        [TestMethod]
        public void AWeatherModuleTheRegistrySwitchesOffLetsItsReadersGoAndTheFieldEnds()
        {
            var reader = new Reader();
            WeatherModule.Host.Attach(reader);
            Func<WeatherScene> look = () => { throw new InvalidOperationException("no scene"); };
            var failing = new WeatherModule(look, () => 16.0);
            var registry = new ModuleRegistry(s => { });
            registry.Add(failing, 959);
            S0FieldHost.Enabled = true;
            Set(null, typeof(S0FieldHost), "Running", true);
            for (int i = 0; i < ModuleRegistry.TickFailureLimit; i++)
            {
                Assert.IsNull(reader.LetGo, "still counted, tick " + i);
                registry.Tick(i, 0.016f);
            }
            Assert.AreEqual(ModuleState.Failed, registry.StateOf(failing));
            StringAssert.Contains(reader.LetGo, "no scene");
            CollectionAssert.AreEqual(new[] { "the weather module failed: InvalidOperationException: no scene" }, reader.Ends);
            StringAssert.Contains(WeatherModule.Host.Failure, "no scene");
            StringAssert.StartsWith(S0FieldHost.Status, "FAILED: the weather let the field go");
            Assert.IsFalse(S0FieldHost.Running);
            clouds.Tick(0.016f);
            Assert.IsFalse(S0FieldHost.Running || S0FieldHost.BufferAttached);
            Assert.AreEqual(0, S0FieldHost.LastPasses.Length);
        }

        // --- C4: after an exception -------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void AfterAnExceptionTheReaderLearnsTheReasonAndTheNextLoadTriesOnceMore()
        {
            var reader = new Reader();
            var host = new WeatherHost();
            host.Attach(reader);
            TimeService.Publish(new TimeRecord { GameResetCounter = 5001 });
            host.Tick(Ksc(), true, () => 16.0);
            FieldInfo tried = typeof(WeatherHost).GetField("generatorTried", Any);
            // what a throwing generator step leaves behind (RunGenerator's catch)
            tried.SetValue(host, true);
            typeof(WeatherHost).GetMethod("Fail", Any).Invoke(host, new object[] { "the generator stopped: Test: why" });
            typeof(WeatherHost).GetMethod("Stop", Any).Invoke(host, null);
            CollectionAssert.AreEqual(new[] { "the generator stopped: Test: why" }, reader.Ends);
            int tries = WeatherHost.SecondTries;
            for (int i = 0; i < 5; i++) host.Tick(Ksc(), true, () => 16.0);
            Assert.AreEqual("the generator stopped: Test: why", host.Failure, "readable as long as nothing was tried again");
            Assert.IsTrue((bool)tried.GetValue(host), "no try every frame");
            Assert.AreEqual(tries, WeatherHost.SecondTries);
            TimeService.Publish(new TimeRecord { GameResetCounter = 5002 });
            host.Tick(Ksc(), true, () => 16.0);
            Assert.AreEqual("", host.Failure);
            Assert.IsFalse((bool)tried.GetValue(host), "the next load starts it anew");
            Assert.AreEqual(tries + 1, WeatherHost.SecondTries);
            TimeService.Publish(new TimeRecord { GameResetCounter = 5003 });
            host.Tick(Ksc(), true, () => 16.0);
            Assert.AreEqual(tries + 1, WeatherHost.SecondTries, "a load without a failure is no second try");
        }
    }
}
