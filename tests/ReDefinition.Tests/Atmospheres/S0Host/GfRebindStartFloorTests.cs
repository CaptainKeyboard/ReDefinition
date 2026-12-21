using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // D-GF-64 (4) THE REBIND'S START FLOOR (owner "Kurzer Einbruch ok"): after a trip away the rebind's staged starts (the bind, the
    // generator's start, the chain's start, the terrain chain's upload) may take RebindStartFloor.FloorMs per frame regardless of the
    // view's headroom, so in a heavy view (h 0.13 ms) the clouds return in about 1 s instead of ~12 s. The scheduler model below uses the
    // steps of the k20b first load (20261221-035855, host.off_check rows host_tick_start_*): their estimates as the game sets them, their
    // run ms as measured (the pieces at the measured rate per piece), the rebind after the first load (the plain steps learned by name),
    // the session cache's hits for another body (billow, STBN, light volumes). Checked: the rebind's start time, every frame within base +
    // max(F, h) except a frame of one indivisible step whose own cost stands above F, the pot's headroom unchanged by the floor frames,
    // and the first load unchanged (no floor while its 45 fps allowance holds).
    [TestClass]
    public class GfRebindStartFloorTests
    {
        private const double Dt = 0.02;

        // one tick's start work: what ran (name, ms)
        private sealed class World
        {
            internal readonly double[] Clock = new double[1];
            internal readonly UploadCostModel Costs = new UploadCostModel();
            internal readonly List<KeyValuePair<string, double>> Ran = new List<KeyValuePair<string, double>>();

            internal StagedStart New() { return new StagedStart { NowMs = () => Clock[0], Costs = Costs }; }

            internal void Step(StagedStart s, string name, double runMs, double mb = 0.0)
            {
                s.Add(name, () =>
                {
                    Clock[0] += runMs;
                    Ran.Add(new KeyValuePair<string, double>(name, runMs));
                }, mb);
            }

            // a staged texture: target (estimate its MB), pieces (StagedUpload.Plan; each run fixed 0.05 + the measured upload ms per piece),
            // bind; a session-cache hit skips the pieces
            internal void Texture(StagedStart s, string name, int wd, int ht, int d, bool volume, int levels, int texelBytes, double uploadMs,
                double targetMs, double bindMs, bool hit)
            {
                int pieces = StagedUpload.Plan(wd, ht, d, volume, levels, texelBytes).Count;
                double mb = FieldHostRenderer.LevelBytes(wd, ht, d, volume, levels, texelBytes) / 1048576.0;
                double perPieceMs = uploadMs / pieces;
                Step(s, name + "_target", hit ? 0.05 : targetMs, mb);
                s.AddUnits(name + "_upload", pieces, StagedUpload.UnitMb, (a, c) =>
                {
                    double ms = StagedStart.StepBaseMs + c * perPieceMs;
                    Clock[0] += ms;
                    Ran.Add(new KeyValuePair<string, double>(name + "_upload", ms));
                }, () => hit);
                Step(s, name, bindMs);
            }
        }

        // one start of the model, with the host's work outside its steps (the generator's constructor before it in a tick of its own, the
        // bind's finish and the terrain's bind after their last step, each in a tick of its own)
        private sealed class Start
        {
            internal StagedStart S;
            internal double BeforeMs, AfterMs;
            internal bool AfterOwnTick;
            internal string BeforeName, AfterName;
        }

        private static List<Start> Starts(World w, bool rebind)
        {
            // [MEASURED k20b 035855] run ms per step and per piece; estimates as the game's steps give them
            var list = new List<Start>();
            StagedStart bind = w.New();
            w.Step(bind, "renderer.create", 19.818);
            w.Step(bind, "renderer.begin", 0.271);
            w.Texture(bind, "renderer.stbn", 64, 64, 32, true, 1, 4, 2.467, 1.870, 0.623, rebind);
            w.Texture(bind, "renderer.foot", 2048, 2048, 1, false, 12, 8, 30.812, 1.407, 0.508, false);
            w.Texture(bind, "renderer.mod", 1024, 1024, 1, false, 11, 2, 1.313, 0.217, 0.052, false);
            w.Texture(bind, "renderer.billow", 128, 128, 128, true, 8, 4, 8.697, 1.322, 0.467, rebind);
            w.Step(bind, "renderer.dome", 0.106);
            w.Step(bind, "renderer.tables", 0.989, 0.2);
            w.Texture(bind, "renderer.ceiling", 512, 512, 1, false, 1, 16, 2.690, 0.016, 0.417, false);
            w.Texture(bind, "renderer.map", 1024, 1024, 1, false, 1, 4, 2.842, 0.011, 0.266, false);
            w.Step(bind, "renderer.uniforms", 3.663);
            w.Step(bind, "renderer.light_volume#0", rebind ? 0.05 : 0.606, 24.0);
            w.Step(bind, "renderer.light_volume#1", rebind ? 0.05 : 0.021, 24.0);
            w.Step(bind, "renderer.light", 0.493);
            list.Add(new Start { S = bind, AfterMs = 0.873, AfterName = "bind.finish", AfterOwnTick = true });

            StagedStart gen = w.New();
            string[] small = { "rdf.slots", "rdf.raster", "rdf.tc", "rdf.state", "rdf.nodes", "rdf.column", "rdf.core", "rdf.list#0", "rdf.list#1",
                "rdf.list_args", "rdf.out#0", "rdf.out#1", "rdf.out#2", "rdf.water_create", "rdf.heff_create", "rdf.arrival_create" };
            foreach (string n in small) w.Step(gen, "generator." + n, 0.08, 0.01);
            for (int i = 0; i < 96; i++) w.Step(gen, "generator.rdf.water#" + i, 0.886 / 96, StagedUpload.UnitMb);
            for (int i = 0; i < 96; i++) w.Step(gen, "generator.rdf.heff#" + i, 3.612 / 96, StagedUpload.UnitMb);
            for (int i = 0; i < 22; i++) w.Step(gen, "generator.rdf.arrival#" + i, 1.206 / 22, StagedUpload.UnitMb);
            w.Step(gen, "generator.regime.slot", 0.09, 0.01);
            w.Step(gen, "generator.regime.latlon_create", 0.071, 0.2);
            for (int i = 0; i < 192; i++) w.Step(gen, "generator.regime.latlon#" + i, 9.728 / 192, StagedUpload.UnitMb);
            w.Step(gen, "generator.regime.tables", 0.078, 0.01);
            for (int i = 0; i < 3; i++) w.Step(gen, "generator.regime.packed#" + i, 0.054, 3.0);
            // the cell tables: 0.55 ms estimated, 53.6 ms measured (cold in the first load; the worst case: the same on the rebind)
            w.Step(gen, "generator.regime.cells", 53.586, 0.5);
            w.Step(gen, "generator.generator.cell_worker", 1.192);
            list.Add(new Start { S = gen, BeforeMs = 7.349, BeforeName = "generator.construct" });

            StagedStart chain = w.New();
            int side = FieldChainBake.Size(512);
            double half4 = 6.0 * side * side * 8 * 4 / 3 / 1048576.0;
            for (int k = 0; k < 3; k++)
            {
                w.Step(chain, "chain.cover#" + k, 0.092, half4);
                w.Step(chain, "chain.height#" + k, 0.049, half4);
                w.Step(chain, "chain.lift#" + k, 0.044, half4 / 2);
            }
            w.Step(chain, "chain.shown_cover", 0.124, half4);
            w.Step(chain, "chain.shown_height", 0.123, half4);
            w.Step(chain, "chain.lift_copy", 0.107, half4 / 2);
            w.Step(chain, "chain.warm_up", 0.998);
            list.Add(new Start { S = chain });

            StagedStart terrain = w.New();
            w.Texture(terrain, "chain.terrain", side, side, 6, false, FieldChainBake.Levels, 4, 7.254, 0.082, 0.089, false);
            list.Add(new Start { S = terrain, AfterMs = 17.540, AfterName = "chain.terrain_finish", AfterOwnTick = true });
            return list;
        }

        private sealed class Run
        {
            internal int Frames, FramesAboveFloor, LoneAbove;
            internal double Seconds, FrameMaxMs, StartMaxMs, HeadroomAfter;
            internal readonly List<string> Bad = new List<string>();
        }

        // the starts tick by tick as S0FieldHost runs them (one pot frame per tick; the starts first, then the producers take what is left);
        // frame = base + start ms + producers. floor: the host's RebindStartFloor (null: today's start without a floor)
        private static Run Drive(World w, BackgroundGpuPot pot, ref double t, double baseMs, List<Start> starts, RebindStartFloor floor, bool firstLoad)
        {
            var r = new Run();
            double last = baseMs;
            int at = 0;
            bool afterPending = false;
            if (firstLoad) pot.StartFirstLoad(t);
            if (floor != null) floor.Begin(t);
            while (at < starts.Count)
            {
                t += Dt;
                pot.BeginFrame(last, t);
                double headroom = pot.FrameHeadroomMs;
                w.Ran.Clear();
                double fl = floor != null ? floor.FloorFor(t, pot.FirstLoad) : 0.0;
                Start s = starts[at];
                double c0 = w.Clock[0];
                bool ranThisTick = false;
                if (afterPending)
                {
                    // the terrain's bind in a tick of its own
                    w.Clock[0] += s.AfterMs;
                    w.Ran.Add(new KeyValuePair<string, double>(s.AfterName, s.AfterMs));
                    afterPending = false;
                    at++;
                }
                else if (s.BeforeMs > 0.0 && s.S.Progress == 0 && s.BeforeName != null && !w.Ran.Any())
                {
                    // the generator's constructor (its tick: no other start ran, S0FieldHost.RunGenerator)
                    w.Clock[0] += s.BeforeMs;
                    w.Ran.Add(new KeyValuePair<string, double>(s.BeforeName, s.BeforeMs));
                    s.BeforeName = null;
                }
                else
                {
                    double spent = StagedStart.RunInTick(s.S, pot.StartBudgetMs(fl), null, ref ranThisTick, fl > 0.0);
                    if (s.S.Done)
                    {
                        if (s.AfterMs > 0.0 && s.AfterOwnTick && spent > 0.0) afterPending = true;
                        else
                        {
                            if (s.AfterMs > 0.0)
                            {
                                w.Clock[0] += s.AfterMs;
                                w.Ran.Add(new KeyValuePair<string, double>(s.AfterName, s.AfterMs));
                            }
                            at++;
                        }
                    }
                }
                double startMs = w.Clock[0] - c0;
                pot.NoteStart(startMs);
                pot.TrySpend(pot.Left());
                last = baseMs + startMs + pot.Spent;
                if (floor != null) floor.Tick(startMs, headroom, fl, t);
                r.Frames++;
                r.Seconds += last / 1000.0;
                r.StartMaxMs = Math.Max(r.StartMaxMs, startMs);
                // the upload cost model's learning lag (its first runs at the static rate, the measured rate a little above) within the
                // probe row's tolerance
                double bound = Math.Max(RebindStartFloor.FloorMs, headroom) + RebindStartFloor.OverToleranceMs;
                if (startMs > bound)
                {
                    // above the floor only as ONE indivisible step whose own cost is above it (or the first load's lone step above its h)
                    bool lone = w.Ran.Count == 1 && !w.Ran[0].Key.EndsWith("_upload", StringComparison.Ordinal);
                    if (lone) r.LoneAbove++;
                    else r.Bad.Add(string.Join(" + ", w.Ran.Select(x => x.Key + " " + x.Value.ToString("0.000"))) + " = " + startMs.ToString("0.000"));
                    r.FramesAboveFloor++;
                }
                else r.FrameMaxMs = Math.Max(r.FrameMaxMs, last);
            }
            if (floor != null) floor.End(t);
            r.HeadroomAfter = pot.HeadroomBase;
            return r;
        }

        private static BackgroundGpuPot Settled(double baseMs, ref double t)
        {
            var pot = new BackgroundGpuPot();
            for (int i = 0; i < 600; i++)
            {
                t += Dt;
                pot.BeginFrame(baseMs, t);
            }
            return pot;
        }

        [TestMethod]
        public void ARebindInHeavyViewsCompletesInAboutOneSecondWithinTheFloor()
        {
            foreach (double h in new[] { 0.13, 0.5, 2.0 })
            {
                double baseMs = BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs - h;
                // the session's first load (its 45 fps allowance) teaches the plain steps' cost by name; then the trip away and the rebind
                var w = new World();
                double t = 0.0;
                BackgroundGpuPot pot = Settled(baseMs, ref t);
                var floor = new RebindStartFloor();
                Run first = Drive(w, pot, ref t, baseMs, Starts(w, false), null, true);
                for (int i = 0; i < 300; i++)
                {
                    t += Dt;
                    pot.BeginFrame(baseMs, t);
                }
                double headroomBefore = pot.HeadroomBase;
                Run re = Drive(w, pot, ref t, baseMs, Starts(w, true), floor, false);

                // today's rebind (no floor) on the same learned model, for the row
                var w0 = new World();
                double t0 = 0.0;
                BackgroundGpuPot pot0 = Settled(baseMs, ref t0);
                Drive(w0, pot0, ref t0, baseMs, Starts(w0, false), null, true);
                for (int i = 0; i < 300; i++)
                {
                    t0 += Dt;
                    pot0.BeginFrame(baseMs, t0);
                }
                Run today = Drive(w0, pot0, ref t0, baseMs, Starts(w0, true), null, false);

                Console.WriteLine("h " + h.ToString("0.00") + " ms: rebind " + re.Frames + " frames " + re.Seconds.ToString("0.00") + " s (today "
                                  + today.Frames + " frames " + today.Seconds.ToString("0.0") + " s), frame max " + re.FrameMaxMs.ToString("0.00")
                                  + " ms (base " + baseMs.ToString("0.00") + " + F " + RebindStartFloor.FloorMs + "), " + re.LoneAbove
                                  + " lone steps above F, start max " + re.StartMaxMs.ToString("0.0") + " ms; floor rows: start "
                                  + floor.StartS.ToString("0.00") + " s, frames " + floor.StartFrames + ", above floor " + floor.FramesAboveFloor
                                  + ", floor used " + floor.FloorUsedFrames + "; first load " + first.Frames + " frames " + first.Seconds.ToString("0.00") + " s");
                Assert.AreEqual(0, re.Bad.Count, "h " + h + ": frames above the floor holding more than one step: " + string.Join(" | ", re.Bad.Take(5)));
                Assert.IsTrue(re.Seconds <= 1.2, "h " + h + ": the rebind took " + re.Seconds.ToString("0.00") + " s");
                Assert.IsTrue(re.FrameMaxMs <= baseMs + Math.Max(RebindStartFloor.FloorMs, h) + RebindStartFloor.OverToleranceMs, "h " + h + ": frame " + re.FrameMaxMs);
                // the lone steps above F: the renderer's creation, the uniforms (learned), the constructor, the cell tables, the terrain bind
                Assert.IsTrue(re.LoneAbove <= 6, "h " + h + ": " + re.LoneAbove + " lone frames above F");
                Assert.AreEqual(re.FramesAboveFloor, floor.FramesAboveFloor, "the probe row counts the same frames");
                Assert.AreEqual(1, floor.Completed);
                Assert.IsTrue(floor.StartS > 0.0 && floor.StartS <= re.Seconds + 1e-9);
                // the floor frames stay out of the pot's p95 (check F7 extended): the view's headroom is the same after the rebind
                Assert.AreEqual(headroomBefore, re.HeadroomAfter, 1e-9, "h " + h + ": the pot's headroom moved");
                Assert.IsTrue(pot.FloorFrames > 0);
                Assert.IsTrue(re.Seconds < today.Seconds);
            }
        }

        // the first load keeps its 45 fps / 3 s allowance: an open floor gives nothing while it holds, so its frames are the same as without
        [TestMethod]
        public void TheFirstLoadIsUnchanged()
        {
            foreach (double h in new[] { 0.13, 2.0 })
            {
                double baseMs = BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs - h;
                var wa = new World();
                double ta = 0.0;
                BackgroundGpuPot pa = Settled(baseMs, ref ta);
                Run a = Drive(wa, pa, ref ta, baseMs, Starts(wa, false), null, true);
                var wb = new World();
                double tb = 0.0;
                BackgroundGpuPot pb = Settled(baseMs, ref tb);
                var floor = new RebindStartFloor();
                Run b = Drive(wb, pb, ref tb, baseMs, Starts(wb, false), floor, true);
                Assert.AreEqual(a.Frames, b.Frames, "h " + h);
                Assert.AreEqual(a.Seconds, b.Seconds, 1e-9);
                Assert.AreEqual(0, floor.FloorUsedFrames, "no frame took the floor in the first load");
                Assert.AreEqual(0L, pb.FloorFrames);
                Console.WriteLine("h " + h.ToString("0.00") + ": first load " + a.Frames + " frames " + a.Seconds.ToString("0.00") + " s");
            }
            var f = new RebindStartFloor();
            Assert.AreEqual(0.0, f.FloorFor(0.0, false), "closed: no floor");
            f.Begin(0.0);
            Assert.AreEqual(0.0, f.FloorFor(0.1, true), "a first load's allowance: no floor");
            Assert.AreEqual(0.0, f.FloorFor(0.1, false), "check F2: a first load seen in this rebind keeps the floor off");
            f.Begin(1.0);
            Assert.AreEqual(RebindStartFloor.FloorMs, f.FloorFor(1.1, false));
        }

        // GF-REBIND check F2: a rebind to a body having its FIRST load gets no floor at all - not after its 3 s allowance either
        [TestMethod]
        public void ARebindThatIsAFirstLoadGetsNoFloorAfterItsAllowance()
        {
            var f = new RebindStartFloor();
            f.Begin(0.0);
            Assert.AreEqual(0.0, f.FloorFor(0.02, true), "the allowance holds");
            f.Tick(19.8, 2.3, 0.0, 0.04);
            Assert.AreEqual(0.0, f.FloorFor(3.03, false), "the allowance ended, the rebind still runs: no floor");
            Assert.AreEqual(0.0, f.FloorFor(3.5, false));
            f.End(3.6);
            Assert.AreEqual(0, f.FloorUsedFrames);
            // the next rebind (a body loaded before) has its floor again
            f.Begin(10.0);
            Assert.AreEqual(RebindStartFloor.FloorMs, f.FloorFor(10.02, false));
            // the host's model: a first load inside a rebind (Drive opens the allowance and the floor together) takes no floor frame
            double baseMs = BackgroundGpuPot.FrameTargetMs - BackgroundGpuPot.MarginMs - 0.13;
            var w = new World();
            double t = 0.0;
            BackgroundGpuPot pot = Settled(baseMs, ref t);
            var floor = new RebindStartFloor();
            Drive(w, pot, ref t, baseMs, Starts(w, false), floor, true);
            Assert.AreEqual(0, floor.FloorUsedFrames);
            Assert.AreEqual(0L, pot.FloorFrames);
        }

        // GF-REBIND check F6: CellSteering's static tables (53.6 ms in k20b 035855's regime.cells step) are built by WarmUp on a pool thread
        // (S0FieldHost.PrepareGenerator); a reader on another thread meanwhile never sees a half-built table (the runtime's class-constructor
        // lock), and a later WarmUp or first use on the main thread costs nothing
        [TestMethod]
        public void CellSteeringTablesAreBuiltOffTheMainThreadAndCompleteForEveryReader()
        {
            var warm = System.Threading.Tasks.Task.Run(() => CellSteering.WarmUp());
            // a concurrent reader: blocks until the constructor completed (if it is still running), then sees every list
            int[][] nb = CellSteering.Neighbours;
            for (int u = 0; u < nb.Length; u++)
            {
                Assert.IsNotNull(nb[u], "tile " + u + ": a neighbourhood missing");
                Assert.IsTrue(Array.IndexOf(nb[u], u) >= 0, "tile " + u + " is its own neighbour");
            }
            Assert.IsTrue(warm.Wait(TimeSpan.FromSeconds(30)));
            Assert.AreEqual(CellSteering.AllTiles.Length - 1, CellSteering.AllTiles[CellSteering.AllTiles.Length - 1]);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            CellSteering.WarmUp();
            double r = CellSteering.TexelRadiusM(600000.0, 512);
            sw.Stop();
            Assert.IsTrue(r > 0.0);
            Assert.IsTrue(sw.Elapsed.TotalMilliseconds < 5.0, "after the warm-up the first main-thread use took " + sw.Elapsed.TotalMilliseconds + " ms");
        }

        // the floor's own rules: it ends with the start, at most MaxFloorS after its first floored frame, and Abandon leaves no rows
        [TestMethod]
        public void TheFloorEndsWithTheStartOrAfterItsCap()
        {
            var f = new RebindStartFloor();
            f.Begin(10.0);
            Assert.AreEqual(RebindStartFloor.FloorMs, f.FloorFor(11.0, false), "before the first start frame: the floor (the field build is no start)");
            f.Tick(RebindStartFloor.FloorMs - 0.1, 0.13, RebindStartFloor.FloorMs, 12.0);
            f.Tick(20.0, 0.13, RebindStartFloor.FloorMs, 12.02);
            Assert.AreEqual(RebindStartFloor.FloorMs, f.FloorFor(12.0 + RebindStartFloor.MaxFloorS, false));
            Assert.AreEqual(0.0, f.FloorFor(12.0 + RebindStartFloor.MaxFloorS + 0.01, false), "the cap");
            f.End(12.5);
            Assert.IsFalse(f.Open);
            Assert.AreEqual(0.5, f.StartS, 1e-9);
            Assert.AreEqual(2.5, f.TotalS, 1e-9);
            Assert.AreEqual(2, f.StartFrames);
            Assert.AreEqual(20.0, f.StartFrameMaxMs, 1e-9);
            Assert.AreEqual(1, f.FramesAboveFloor);
            Assert.AreEqual(2, f.FloorUsedFrames);
            Assert.AreEqual(0.0, f.FloorFor(12.6, false), "ended: no floor");
            f.Begin(20.0);
            f.Abandon();
            Assert.AreEqual(0.0, f.FloorFor(20.1, false));
            f.End(21.0);
            Assert.AreEqual(1, f.Completed, "an abandoned rebind writes no rows");
            // the pot: the floor beyond the headroom marks a floor frame; within it nothing changes
            var pot = new BackgroundGpuPot();
            double t = 0.0;
            for (int i = 0; i < 100; i++) pot.BeginFrame(19.82, t += Dt);
            Assert.AreEqual(0.13, pot.StartBudgetMs(0.0), 1e-9);
            Assert.AreEqual(0.13, pot.StartBudgetMs(0.1), 1e-9, "a floor below the headroom: the headroom");
            Assert.AreEqual(4.0, pot.StartBudgetMs(4.0), 1e-9);
            pot.NoteStart(3.9);
            Assert.AreEqual(0.1, pot.StartBudgetMs(4.0), 1e-9, "the floor counts every start of the frame");
            Assert.AreEqual(0.0, pot.Left(), 1e-12, "the producers get nothing in a floor frame");
            double h0 = pot.HeadroomBase;
            pot.BeginFrame(19.82 + 3.9 + 1.5, t += Dt);
            Assert.AreEqual(1L, pot.FloorFrames);
            Assert.AreEqual(h0, pot.HeadroomBase, 1e-12, "the floor frame's sample (with the uploads' render-thread share) stays out");
        }
    }
}
