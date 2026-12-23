using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.GameWeather;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // D-GF-105 THE LOAD PATH (LoadPath, LOAD-PATH-DESIGN.md): the scene roles (pre-warm in the main menu / Space Center / editors, draw in
    // the flight / tracking station), the coarse stand-in rule, the generator's keyframes across a cut (RdfKeyframePlan.KeepsAcrossCut:
    // kept when the content stays and the bracket is local, so the KSC -> flight switch is warm), and the chain clock's FADE instead of the
    // jump (FieldChainClock with FadeS: from clear sky or from the shown front, by real time, no bake or swap while it runs, the windows
    // follow it) with the mix twin's fade from clear (cover and premultiplied height scale alike).
    [TestClass]
    public class LoadPathTests
    {
        [TestMethod]
        public void TheMenuSpaceCenterAndEditorsPreWarmTheFlightAndStationDraw()
        {
            Assert.AreEqual(LoadPath.HostScene.Draw, LoadPath.SceneOf(true, false, false, false, false));
            Assert.AreEqual(LoadPath.HostScene.Draw, LoadPath.SceneOf(false, true, false, false, false));
            Assert.AreEqual(LoadPath.HostScene.Prewarm, LoadPath.SceneOf(false, false, true, false, false), "main menu");
            Assert.AreEqual(LoadPath.HostScene.Prewarm, LoadPath.SceneOf(false, false, false, true, false), "Space Center");
            Assert.AreEqual(LoadPath.HostScene.Prewarm, LoadPath.SceneOf(false, false, false, false, true), "editors");
            Assert.AreEqual(LoadPath.HostScene.None, LoadPath.SceneOf(false, false, false, false, false), "loading screens, settings, credits");
            Assert.IsFalse(LoadPath.ThermalReady(false, false));
            Assert.IsFalse(LoadPath.ThermalReady(true, false), "a Planetarium without its Sun waits");
            Assert.IsTrue(LoadPath.ThermalReady(true, true));
            // check F5 (a): a pre-warm build is abandoned for a rebind, a build the flight started is waited for
            Assert.IsTrue(LoadPath.AbandonsBuild(true));
            Assert.IsFalse(LoadPath.AbandonsBuild(false));
        }

        // the KSC baseline start (k20lb): k20l's menu and Space Center cells with the host off, nothing else; k20l keeps its pre-warm
        [TestMethod]
        public void TheBaselineStartIsTheLoadStartsMenuAndSpaceCentreWithTheHostOff()
        {
            var b = ReDefinition.Atmospheres.S0Cells.ForStart("k20lb");
            CollectionAssert.AreEqual(new[] { "lp.menu", "lp.ksc", "host.off_check" }, b.ConvertAll(c => c.Id));
            Assert.IsTrue(ReDefinition.Atmospheres.S0Cells.LoadBaseline("k20lb"));
            Assert.IsFalse(ReDefinition.Atmospheres.S0Cells.LoadBaseline("k20l"));
            Assert.IsTrue(ReDefinition.Atmospheres.S0Cells.ForStart("k20l").Exists(c => c.Id == "lp.standin"));
        }

        // KSC contention (k20l 221842 vs k20lb 221550): the pre-warm's CPU work keeps to the physical cores less the game's own (3 busy in
        // the KSC); capped, the snapshot worker still builds every request (threads past the cap wait) and a capped loop gives the same bits
        [TestMethod]
        public void TheWorkerCapLeavesTheGameItsCoresAndLosesNoWork()
        {
            Assert.AreEqual(3, ReDefinition.Atmospheres.WorkerCap.For(12), "12 logical = 6 physical, less the game's 3");
            Assert.AreEqual(1, ReDefinition.Atmospheres.WorkerCap.For(4), "at least one");
            Assert.AreEqual(5, ReDefinition.Atmospheres.WorkerCap.For(16));
            try
            {
                var sums = new double[2];
                for (int pass = 0; pass < 2; pass++)
                {
                    if (pass == 1) ReDefinition.Atmospheres.WorkerCap.Set(1);
                    var a = new double[1000];
                    ReDefinition.Atmospheres.DensityField.FieldParallel.For(0, a.Length, i => a[i] = Math.Sqrt(i) * 1.5);
                    foreach (double x in a) sums[pass] += x;
                }
                Assert.AreEqual(sums[0], sums[1], "the same bits capped");
                ReDefinition.Atmospheres.Skeleton.Skeleton s0 = MoistureTests.P19RdfTests.Kerbin();
                var sks = new[] { new ReDefinition.Atmospheres.Skeleton.Skeleton(s0.Body), new ReDefinition.Atmospheres.Skeleton.Skeleton(s0.Body) };
                using (var w = new RdfSnapshotWorker(sks))
                {
                    long li = 1000000;
                    for (int i = 0; i < 6; i++) w.Request(li + i);
                    w.WaitIdle(120000);
                    Assert.AreEqual(6, w.Built, "every request built with one thread of two");
                }
            }
            finally
            {
                ReDefinition.Atmospheres.WorkerCap.Clear();
            }
        }

        // KSC GC (k20l 222945 vs k20lb 222655): the footprint bake's FFT keeps per-thread row buffers and the normal quantile no longer
        // allocates per call; the bake gives the same bits whatever the threads (one thread, the pool, a size change between bakes)
        [TestMethod]
        public void TheFootprintBakeGivesTheSameBitsWithReusedBuffers()
        {
            const int n = 256;
            ReDefinition.Atmospheres.DensityField.FootprintField a, b, c;
            try
            {
                a = ReDefinition.Atmospheres.DensityField.FootprintField.Bake(0.3, n, ReDefinition.Atmospheres.DensityField.FootprintField.Seed, 0.5, 1.0,
                    double.NaN, double.NaN, true);
                ReDefinition.Atmospheres.DensityField.FootprintField.Bake(0.3, 128);
                ReDefinition.Atmospheres.WorkerCap.Set(1);
                b = ReDefinition.Atmospheres.DensityField.FootprintField.Bake(0.3, n, ReDefinition.Atmospheres.DensityField.FootprintField.Seed, 0.5, 1.0,
                    double.NaN, double.NaN, true);
            }
            finally
            {
                ReDefinition.Atmospheres.WorkerCap.Clear();
            }
            c = ReDefinition.Atmospheres.DensityField.FootprintField.Bake(0.3, n, ReDefinition.Atmospheres.DensityField.FootprintField.Seed, 0.5, 1.0,
                double.NaN, double.NaN, true);
            Assert.AreEqual(a.Mips.Length, b.Mips.Length);
            for (int l = 0; l < a.Mips.Length; l++)
            {
                CollectionAssert.AreEqual(a.Mips[l], b.Mips[l], "level " + l + ", one thread");
                CollectionAssert.AreEqual(a.Mips[l], c.Mips[l], "level " + l + ", again");
            }
            Assert.AreEqual(a.GradMax, b.GradMax);
            for (int i = 0; i < 1000; i++)
            {
                double p = (i + 0.5) / 1000.0;
                Assert.AreEqual(-ReDefinition.Atmospheres.FieldQuery.KneeTable.InverseNormal(p), ReDefinition.Atmospheres.FieldQuery.KneeTable.InverseNormal(1.0 - p),
                    1e-9, "symmetric");
            }
        }

        // check F3: a GameLoaded cut that also carries a content change (TimeRecord.ContentChanged) drops the keyframes
        [TestMethod]
        public void ALoadThatAlsoChangesTheContentDropsTheKeyframes()
        {
            double dk = WeatherLattice.Reference.KeyframeStep(0), ut = 1e6 + 0.3 * dk;
            TimeRecord load = Rec(ut, CutReason.GameLoaded);
            Assert.IsTrue(ReadyAt(ut).KeepsAcrossCut(load), "a plain load inside the bracket keeps");
            load.ContentChanged = true;
            Assert.IsFalse(ReadyAt(ut).KeepsAcrossCut(load), "the same load with a seed / definition / source change drops");
        }

        // check F2: where the pot holds no mix (B < MixMs) the fade still shows its course: a required mix whenever the weight moved by
        // MaxFrameW since the last one, and at its end - ~1 / MaxFrameW mixes per fade, never a weight step above MaxFrameW + one frame's
        [TestMethod]
        public void WithoutRoomForMixesTheFadeStillMixesInStepsOfTheFrameCap()
        {
            var c = new FieldChainClock(MinWindowS, FieldChainClock.FieldFadeS);
            double ut = 1000.0, dt = 1.0 / 60.0, target;
            c.Frame(ut, 0.5, dt);
            c.WantsBake(ut, 0.5, out target);
            c.Swapped(target, ut);
            // the first mix after the swap (required anyway) at w 0
            double mixedW = c.W, maxStep = 0.0;
            int mixes = 0, frames = 0;
            Assert.IsFalse(FieldChainFeed.FadeMixDue(false, 0.5, 0.0), "no fade, no fade mix");
            while (c.Fading && frames < 1000)
            {
                ut += dt;
                c.Frame(ut, 0.5, dt);
                frames++;
                if (FieldChainFeed.FadeMixDue(c.Fading, c.W, mixedW))
                {
                    maxStep = Math.Max(maxStep, c.W - mixedW);
                    mixedW = c.W;
                    mixes++;
                }
                if (c.W >= 1.0 && mixedW >= 1.0) c.EndFade();
            }
            Console.WriteLine("fade frames " + frames + ", required mixes " + mixes + ", largest step " + maxStep.ToString("0.000"));
            Assert.IsFalse(c.Fading, "the fade ends with its end mix");
            Assert.AreEqual(1.0, mixedW, "the last mix is the front exactly");
            Assert.IsTrue(mixes >= 15 && mixes <= 1.0 / FieldChainClock.MaxFrameW + 1, "about 1 / MaxFrameW mixes: " + mixes);
            Assert.IsTrue(maxStep <= FieldChainClock.MaxFrameW + dt / FieldChainClock.FieldFadeS + 1e-9, "step " + maxStep);
        }

        [TestMethod]
        public void TheStandInRunsOnlyWhileTheGeneratorHasNoBracketAndNoCurrentFrontIsShown()
        {
            // generator warm: never
            Assert.IsFalse(LoadPath.StandIn(true, false, true, true));
            // cold: no front yet, a jump pending, or the tier's front shown
            Assert.IsTrue(LoadPath.StandIn(false, false, false, false), "no front yet");
            Assert.IsTrue(LoadPath.StandIn(false, true, true, false), "a cut / force pending");
            Assert.IsTrue(LoadPath.StandIn(false, true, false, true), "the stand-in's own front, the generator not there yet");
            // cold but a current generator front shown (the bracket ran out ahead): the shown weather holds, no stand-in
            Assert.IsFalse(LoadPath.StandIn(false, true, false, false));
        }

        // ---------------------------------------------------------------- keyframes across a cut

        private static TimeRecord Rec(double ut, CutReason cut = CutReason.None, RateClass c = RateClass.R0)
        {
            return new TimeRecord { WeatherUt = ut, RateClass = c, PrefetchClass = c, Cut = cut };
        }

        // a plan whose three keyframes are Ready at ut (slices completed in order)
        private static RdfKeyframePlan ReadyAt(double ut)
        {
            var plan = new RdfKeyframePlan(WeatherLattice.Reference, 4, 1);
            for (int i = 0; i < 3; i++)
            {
                RdfSliceWork w = plan.Update(Rec(ut));
                Assert.IsTrue(w.Any);
                plan.Completed(w);
            }
            Assert.IsFalse(plan.Update(Rec(ut)).Any, "all three built");
            return plan;
        }

        [TestMethod]
        public void AContentKeepingCutWithALocalBracketKeepsTheKeyframes()
        {
            double dk = WeatherLattice.Reference.KeyframeStep(0), ut = 1e6 + 0.3 * dk;
            // KSC -> flight: a SceneLoaded cut, the UT continuous
            RdfKeyframePlan plan = ReadyAt(ut);
            TimeRecord scene = Rec(ut + 2.0, CutReason.SceneLoaded);
            Assert.IsTrue(plan.KeepsAcrossCut(scene));
            Assert.IsFalse(plan.Update(scene, true).Any, "nothing to rebuild");
            int a, b;
            double al;
            Assert.IsTrue(plan.TryBracket(ut + 2.0, out a, out b, out al), "the bracket stands on the first flight frame");
            // a quickload 10 s back inside the same bracket, a 900 s noon step forward (inside the held window)
            Assert.IsTrue(ReadyAt(ut).KeepsAcrossCut(Rec(ut - 10.0, CutReason.GameLoaded)));
            Assert.IsTrue(ReadyAt(ut).KeepsAcrossCut(Rec(ut + 900.0, CutReason.TimeJump)));
            Assert.IsTrue(ReadyAt(ut).KeepsAcrossCut(Rec(ut, CutReason.Revert)));
            // the old rule without the keep: the same cut drops everything
            RdfKeyframePlan drop = ReadyAt(ut);
            Assert.IsTrue(drop.Update(Rec(ut + 2.0, CutReason.SceneLoaded)).Any, "Update(t) still resets at a cut");
        }

        [TestMethod]
        public void AContentCutALevelChangeOrAFarBracketDropsTheKeyframes()
        {
            double dk = WeatherLattice.Reference.KeyframeStep(0), ut = 1e6 + 0.3 * dk;
            foreach (CutReason r in new[] { CutReason.SeedChanged, CutReason.DefinitionChanged, CutReason.SourceChanged })
            {
                Assert.IsTrue(RdfKeyframePlan.ChangesContent(r), r.ToString());
                Assert.IsFalse(ReadyAt(ut).KeepsAcrossCut(Rec(ut, r)), r + " changes the content");
            }
            foreach (CutReason r in new[] { CutReason.SceneLoaded, CutReason.GameLoaded, CutReason.Revert, CutReason.TimeJump, CutReason.OverrideChanged })
                Assert.IsFalse(RdfKeyframePlan.ChangesContent(r), r.ToString());
            Assert.IsFalse(ReadyAt(ut).KeepsAcrossCut(Rec(ut - dk, CutReason.GameLoaded)), "one keyframe step back: a bracket the plan did not need");
            Assert.IsFalse(ReadyAt(ut).KeepsAcrossCut(Rec(ut + 3.0 * dk, CutReason.TimeJump)), "beyond the held window");
            Assert.IsFalse(ReadyAt(ut).KeepsAcrossCut(Rec(ut, CutReason.SceneLoaded, RateClass.R1)), "another level");
            Assert.IsFalse(ReadyAt(ut).KeepsAcrossCut(Rec(ut, CutReason.SceneLoaded, RateClass.W)), "the warp tier's class");
            Assert.IsFalse(new RdfKeyframePlan(WeatherLattice.Reference, 4, 1).KeepsAcrossCut(Rec(ut, CutReason.SceneLoaded)), "nothing planned yet");
            Assert.IsTrue(ReadyAt(ut).KeepsAcrossCut(Rec(ut)), "no cut");
        }

        // ---------------------------------------------------------------- the fade

        private const double MinWindowS = 0.25 * (0.5 * Math.PI * 600000.0 / 512) / 30.0;

        [TestMethod]
        public void TheFirstFrontFadesInFromClearOverTheFadeLengthByRealTime()
        {
            var c = new FieldChainClock(MinWindowS, FieldChainClock.FieldFadeS);
            double ut = 1000.0, dt = 1.0 / 60.0, target;
            c.Frame(ut, 0.5, dt);
            Assert.IsTrue(c.WantsBake(ut, 0.5, out target));
            c.Swapped(target, ut);
            Assert.IsTrue(c.Fading && c.FadeFromClear, "the first front fades in from clear sky");
            Assert.AreEqual(0, c.Jumps, "the first front is no jump");
            Assert.AreEqual(1, c.Fades);
            Assert.AreEqual(0.0, c.W, "clear at the swap");
            int frames = 0;
            double prev = 0.0;
            while (c.W < 1.0 && frames < 1000)
            {
                ut += dt;
                c.Frame(ut, 0.5, dt);
                Assert.IsFalse(c.WantsBake(ut, 0.5, out target), "no bake starts during the fade");
                Assert.IsFalse(c.CanSwap(target + 1.0), "no swap during the fade");
                Assert.IsFalse(c.CanStart(target + 1.0));
                Assert.IsTrue(c.W >= prev, "the weight only rises");
                prev = c.W;
                frames++;
            }
            Assert.AreEqual(FieldChainClock.FieldFadeS * 60.0, frames, 1.0, "1.5 s at 60 fps");
            Assert.IsTrue(c.FadeMaxStepW <= FieldChainClock.MaxFrameW + 1e-12);
            Assert.IsTrue(c.Fading, "the feed ends it after the mix at 1");
            c.EndFade();
            Assert.IsFalse(c.Fading);
            Assert.AreEqual(FieldChainClock.FieldFadeS, c.LastFadeRealS, 2.0 * dt);
            Assert.AreEqual(1.0, c.W, "the newer front");
            Assert.IsTrue(c.WantsBake(ut, 0.5, out target), "the windows go on after the fade");
        }

        [TestMethod]
        public void ACutFadesFromTheShownFrontAndALongFrameMovesItByTheFrameCapOnly()
        {
            var c = new FieldChainClock(MinWindowS, FieldChainClock.FieldFadeS);
            double ut = 1000.0, target;
            c.Frame(ut, 0.5, 0.02);
            c.WantsBake(ut, 0.5, out target);
            c.Swapped(target, ut);
            while (c.Fading)
            {
                ut += 0.02;
                c.Frame(ut, 0.5, 0.02);
                if (c.W >= 1.0) c.EndFade();
            }
            // a quickload: the UT goes back
            Assert.IsTrue(c.Frame(900.0, 0.5, 0.02));
            Assert.IsTrue(c.ForceNext);
            Assert.IsTrue(c.WantsBake(900.0, 0.5, out target));
            c.Swapped(target, 900.0);
            Assert.AreEqual(1, c.Jumps, "counted as the jump it replaces");
            Assert.AreEqual(2, c.Fades);
            Assert.IsTrue(c.Fading && !c.FadeFromClear, "a cross-fade from the old weather");
            // a 400 ms hitch moves the weight by MaxFrameW, not by 0.4 / 1.5
            c.Frame(900.4, 0.5, 0.4);
            Assert.AreEqual(FieldChainClock.MaxFrameW, c.W, 1e-12);
            // FadeS 0 (the clock's own tests): the jump as before
            var j = new FieldChainClock(MinWindowS);
            j.Frame(1000.0, 0.5, 0.02);
            j.WantsBake(1000.0, 0.5, out target);
            j.Swapped(target, 1000.0);
            Assert.IsFalse(j.Fading);
            Assert.AreEqual(1.0, j.W);
        }

        [TestMethod]
        public void AtOneXTheFadeDelaysTheWindowsByAtMostItsLengthAndABake()
        {
            // the simulated feed of the clock's tests at 1x, 60 fps, a bake of 13 frames, a revert after 20 s
            var c = new FieldChainClock(MinWindowS, FieldChainClock.FieldFadeS);
            double ut = 1e6, dt = 1.0 / 60.0, bakeUt = double.NaN, maxLagAfter = 0.0;
            const int bakeFrames = 13;
            int left = -1, fadeFrames = 0;
            for (int k = 0; k < 60 * 60; k++)
            {
                if (k == 20 * 60) ut -= 300.0;
                ut += dt;
                double d = bakeFrames * dt;
                // a cut drops the bake in progress (FieldChainFeed.Advance)
                if (c.Frame(ut, d, dt)) left = -1;
                double target;
                if (left < 0 && c.WantsBake(ut, d, out target) && c.CanStart(target))
                {
                    bakeUt = target;
                    left = bakeFrames;
                }
                if (left > 0) left--;
                if (left == 0 && c.CanSwap(bakeUt))
                {
                    c.Swapped(bakeUt, ut);
                    left = -1;
                }
                if (c.Fading)
                {
                    fadeFrames++;
                    if (c.W >= 1.0) c.EndFade();
                }
                if (k > 20 * 60 + 10 && c.HasFront) maxLagAfter = Math.Max(maxLagAfter, c.LagS(ut));
            }
            Console.WriteLine("fades " + c.Fades + ", jumps " + c.Jumps + ", fade frames " + fadeFrames + ", max lag after the revert " + maxLagAfter.ToString("0.00") + " s");
            Assert.AreEqual(2, c.Fades, "the first front and the revert's");
            Assert.AreEqual(1, c.Jumps);
            Assert.AreEqual(2.0 * FieldChainClock.FieldFadeS * 60.0, fadeFrames, 4.0);
            // the shown UT waits at the new front for the fade and the next bake, then catches up: never more behind than that
            Assert.IsTrue(maxLagAfter <= FieldChainClock.FieldFadeS + 2.0 * (bakeFrames + 2) * dt + c.Window(bakeFrames * dt), "lag " + maxLagAfter);
        }

        [TestMethod]
        public void TheFadeFromClearScalesCoverAndHeightAlikeAndEndsOnTheFront()
        {
            var rng = new Random(11);
            for (int i = 0; i < 10000; i++)
            {
                float o = HalfPrecision.FromBits(HalfPrecision.ToBits((float)(rng.NextDouble() * 4000.0)));
                float c = HalfPrecision.FromBits(HalfPrecision.ToBits((float)rng.NextDouble()));
                float h = HalfPrecision.FromBits(HalfPrecision.ToBits(c * (float)(500.0 + rng.NextDouble() * 3000.0)));
                float w = (float)rng.NextDouble();
                Assert.AreEqual(0f, FieldChainMix.Texel(o, c, 0f, true), "clear at w 0, whatever the older front holds");
                Assert.AreEqual(c, FieldChainMix.Texel(o, c, 1f, true), "the front exactly at w 1");
                float cw = FieldChainMix.Texel(o, c, w, true), hw = FieldChainMix.Texel(o, h, w, true);
                if (c > 1e-3f && w > 1e-3f) Assert.AreEqual(h / c, hw / cw, 1e-3 * h / c, "the texel's height (premultiplied / cover) stays the front's");
                Assert.AreEqual(FieldChainMix.Texel(o, c, w), FieldChainMix.Texel(o, c, w, false), "without the flag the plain mix");
            }
        }
    }
}
