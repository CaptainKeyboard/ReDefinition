using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Series
{
    // D-BATCH-1 (R3, GF3, budget gate), engine-free: the shell-wide bound, the k20b cell list and its plan.
    [TestClass]
    public class BatchTests
    {
        private const double Kerbin = 600000.0;

        // R3: the widened bound is the shell top's sphere about the body's centre (every shell point inside it; the region's sphere about the
        // chart left out points 2 000 km away).
        [TestMethod]
        public void TheWideBoundHoldsTheWholeShell()
        {
            var place = new PlaceFrame(0.0, 0.0, Kerbin);
            var region = new OccupiedRegion(500.0, 3000.0, place.Up * (Kerbin + 1750.0), Math.Sqrt(2.0) * 512000.0, 0.0);
            var cam = new MarchCamera(place.Up * (Kerbin + 300000.0), new Double3(0.0, 1.0, 0.0) - place.Up, new Double3(0.0, 0.0, 1.0), 60.0, 1920, 1080);
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium), 100f, 0);
            Double3 far = PlaceFrame.Direction(0.0, 100.0) * (Kerbin + k.ShellTopM);
            Assert.IsTrue(Inside(k.Bounds, cam.Position, far) > 0.0, "today's region sphere does not hold a point 100 deg away");
            k.WidenToShell(cam.Position);
            foreach (double lon in new[] { 0.0, 45.0, 100.0, 180.0 })
            {
                Double3 p = PlaceFrame.Direction(30.0, lon) * (Kerbin + k.ShellTopM - 1.0);
                Assert.IsTrue(Inside(k.Bounds, cam.Position, p) <= 0.0, "shell point at lon " + lon + " inside the widened bound");
            }
        }

        // GF-PKG-4 item 1 (the cause of V8's far cover loss): the shell-wide bound at the flat top cut every lifted segment at the flat top
        // (a cloud point 1 km above it was outside); with the lift the shader draws (FieldHostFrame.WideLiftM) and the float margin, a point
        // 1 m below the lifted top is inside it, in every direction, and the ray's bound entry lies above the lifted top
        [TestMethod]
        public void TheWideBoundReachesTheLiftedTop()
        {
            var place = new PlaceFrame(0.0, 0.0, Kerbin);
            var region = new OccupiedRegion(133.0, 383.0, place.Up * (Kerbin + 258.0), Math.Sqrt(2.0) * 512000.0, 0.0);
            var cam = new MarchCamera(place.Up * (Kerbin + 5.0e6), place.Up * -1.0, new Double3(0.0, 0.0, 1.0), 60.0, 1920, 1080);
            const double lift = 3300.0;
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium), 100f, 0);
            Double3 raised = place.Up * (Kerbin + k.ShellTopM + 1000.0);
            k.WidenToShell(cam.Position);
            Assert.IsTrue(Inside(k.Bounds, cam.Position, raised) > 0.0, "the flat top's bound leaves out a cloud point 1 km above the flat top");
            k.WidenToShell(cam.Position, lift + FieldHostFrame.WideBoundMarginM);
            foreach (double lon in new[] { 0.0, 45.0, 100.0, 180.0 })
            {
                Double3 p = PlaceFrame.Direction(30.0, lon) * (Kerbin + k.ShellTopM + lift - 1.0);
                Assert.IsTrue(Inside(k.Bounds, cam.Position, p) <= 0.0, "lifted point at lon " + lon + " inside the bound");
            }
            // the nadir ray's bound entry (the shader's lo = bb - bs) above the lifted top by the margin
            Double3 bc = new Double3(k.Bounds[0], k.Bounds[1], k.Bounds[2]), d = place.Up * -1.0;
            double bb = Double3.Dot(bc, d), bs = Math.Sqrt(k.Bounds[3] * (double)k.Bounds[3] - (Double3.Dot(bc, bc) - bb * bb));
            double entryAlt = (cam.Position + d * (bb - bs)).Length - Kerbin;
            Assert.IsTrue(entryAlt >= k.ShellTopM + lift + 0.5 * FieldHostFrame.WideBoundMarginM, "entry at " + entryAlt + " m");
            Assert.IsTrue(FieldHostFrame.WideBoundMarginM >= 4.0 * 6e-8 * Math.Pow(Kerbin + 5.0e6, 2) / (2.0 * Kerbin), "the margin holds the float error at 5 000 km");
        }

        // GF-PKG-3 item 1: the diagnosis's fine step rule changes only the step knobs (h_cell / 4, c_step 1, N_max 2 048, 16 remainder
        // samples); the product's settings are not touched, and the V8 cell of the natural weather runs the two diagnosis states
        [TestMethod]
        public void TheFineStepRuleChangesOnlyTheStepKnobs()
        {
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            MarchSettings f = FieldHostFrame.Fine(s);
            Assert.AreEqual(FieldHostFrame.FineVerticalCells, f.VerticalCells);
            Assert.AreEqual(4 * s.VerticalCells, f.VerticalCells);
            Assert.AreEqual(FieldHostFrame.FineCStep, f.CStep);
            Assert.AreEqual(FieldHostFrame.FineNMax, f.NMax);
            Assert.AreEqual(FieldHostFrame.FineCapSamples, f.CapSamples);
            Assert.AreEqual(s.AlphaMax, f.AlphaMax);
            Assert.AreEqual(s.MinStepM, f.MinStepM);
            Assert.AreEqual(s.ClearFloorM, f.ClearFloorM);
            Assert.AreEqual(s.TMin, f.TMin);
            Assert.AreEqual(s.Requeries, f.Requeries);
            Assert.AreEqual(4, s.VerticalCells, "the product's settings unchanged");
            Assert.IsFalse(FieldHostFrame.FineSteps, "off by default");
            S0Cell v8 = S0Cells.ForStart("k20b").Find(x => x.Id == "gf3.v8_5000km");
            Assert.IsTrue(Array.IndexOf(v8.States, "coarse_diag") >= 0 && Array.IndexOf(v8.States, "coarse_fine") >= 0);
        }

        // D-GF-88: the V8 one-cell start k20v8 is k20b's list under the series' -s0Cells gf3.v8_5000km: the two V8 cells (natural, overcast)
        // with the scene, host and weather cells, nothing else
        [TestMethod]
        public void TheV8OneCellStartRunsOnlyTheV8Cells()
        {
            List<S0Cell> cells = S0Follow.Filter(S0Cells.ForStart("k20v8"), "gf3.v8_5000km");
            var ids = cells.ConvertAll(x => x.Id);
            CollectionAssert.Contains(ids, "gf3.v8_5000km");
            CollectionAssert.Contains(ids, "gf3.v8_5000km" + S0Cells.OvercastSuffix);
            foreach (S0Cell c in cells)
            {
                bool kept = c.Kind == S0CellKind.Scene || c.Kind == S0CellKind.HostBuild || c.Kind == S0CellKind.HostOffCheck
                            || c.Kind == S0CellKind.FieldI1Wait || c.Kind == S0CellKind.OvercastForce || c.Kind == S0CellKind.DummyCalibrate;
                Assert.IsTrue(kept || c.Id.StartsWith("gf3.v8_5000km", StringComparison.Ordinal), c.Id);
            }
            Assert.AreEqual(S0Cells.ForStart("k20b").Count, S0Cells.ForStart("k20v8").Count, "k20v8 is k20b's list");
        }

        // D-GF-88 (k20v8 20261221-140419: RG16F cannot be read back): the in-game twin reads no RG16F texture. Its terrain chain is the host's
        // rebuilt from the same rasters (FieldTerrainChain.FromRasters is deterministic: bit for bit equal on a second build, as the uploaded
        // chain), and its lift is the lift pass's CPU twin at the drawn H_b alone, never above the host's lift over its H_b range (lo <= H_b
        // <= hi) on the same chain, texel by texel
        [TestMethod]
        public void TheTwinsTerrainChainIsTheHostsAndItsLiftStaysWithinTheHostsRange()
        {
            const int n = 32, rn = 16;
            var heights = new float[6 * rn * rn];
            var hEff = new float[6 * rn * rn];
            var rng = new Random(5);
            for (int i = 0; i < heights.Length; i++)
            {
                hEff[i] = (float)(1000.0 * rng.NextDouble() - 100.0);
                heights[i] = hEff[i] + (float)(600.0 * (rng.NextDouble() - 0.5));
            }
            FieldTerrainChain a = FieldTerrainChain.FromRasters(n, heights, hEff, true);
            FieldTerrainChain b = FieldTerrainChain.FromRasters(n, heights, hEff, true);
            for (int l = 0; l < a.Levels; l++) CollectionAssert.AreEqual(a.Terrain[l], b.Terrain[l], "terrain level " + l);
            FieldChainRead w = FieldChainRead.FromFunction(n, (x, y, z, c, h) =>
            {
                c[0] = 0.3 + 0.2 * x;
                c[1] = 0.1;
                h[0] = c[0] * (150.0 + 40.0 * y);
                h[1] = c[1] * 200.0;
            });
            var types = new[] { new ReDefinition.Atmospheres.DensityField.FieldType(), new ReDefinition.Atmospheres.DensityField.FieldType() };
            types[0].BaseM = 133f;
            types[0].TopM = 383f;
            types[1].BaseM = 197f;
            types[1].TopM = 286f;
            a.BakeLift(w, FieldTerrainChain.Params(types, 700f, 1200f));
            b.BakeLift(w, FieldTerrainChain.Params(types, 900f, 900f));
            Assert.IsTrue(b.LiftMaxM > 0f, "the test chain lifts something at the drawn H_b");
            Assert.IsTrue(b.LiftMaxM <= a.LiftMaxM, "the twin's largest lift " + b.LiftMaxM + " above the host's " + a.LiftMaxM);
            for (int l = 0; l < a.Levels; l++)
                for (int k = 0; k < a.Lift[l].Length; k++)
                    Assert.IsTrue(ReDefinition.Atmospheres.FieldQuery.HalfPrecision.FromBits(b.Lift[l][k])
                                  <= ReDefinition.Atmospheres.FieldQuery.HalfPrecision.FromBits(a.Lift[l][k]), "level " + l + " texel " + k);
        }

        // GF-PKG-3 item 4: the tracking station cell runs last before the off check (the start does not go back to the flight), and the
        // overcast pass's R3 cells run without the "wide" state (the start's plan)
        [TestMethod]
        public void TheTrackingStationCellComesLastBeforeTheOffCheck()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20b");
            Assert.AreEqual(S0CellKind.TrackingStation, cells[cells.Count - 2].Kind);
            Assert.AreEqual("gf4.ts", cells[cells.Count - 2].Id);
            Assert.AreEqual(1, cells.FindAll(x => x.Kind == S0CellKind.TrackingStation).Count);
            foreach (string id in S0Cells.WideViews)
            {
                Assert.IsTrue(Array.IndexOf(cells.Find(x => x.Id == "r3." + id).States, "wide") >= 0, id);
                Assert.IsTrue(Array.IndexOf(cells.Find(x => x.Id == "r3." + id + S0Cells.OvercastSuffix).States, "wide") < 0, id);
            }
        }

        // GF-PKG-3 check F1: in the tracking station (no vessel) the track is known and still, so the host's chart guards let a reset or a
        // move through: from a fresh game loaded into the space centre and then the tracking station (0 samples, no jump), and from a
        // flight left in a jump (samples 0, a jump pending)
        [TestMethod]
        public void TheTrackingStationTrackNeverHoldsTheChart()
        {
            foreach (bool jumpBefore in new[] { false, true })
            {
                int samples = 0;
                bool jump = jumpBefore;
                Double3 vel = new Double3(5000.0, 0.0, 0.0);
                Assert.IsFalse(FieldChart.TrackKnown(samples), "before: the guard holds");
                FieldChart.StillTrack(out samples, out jump, out vel);
                Assert.IsTrue(FieldChart.TrackKnown(samples), "the reset / move guard passes");
                Assert.IsFalse(jump, "no jump pending");
                Assert.AreEqual(0.0, vel.Length, "still: the anchor's pole is the local north");
            }
        }

        // > 0: outside the bound sphere (xyz centre - o, w radius) by that many metres
        private static double Inside(float[] b, Double3 o, Double3 p)
        {
            Double3 c = o + new Double3(b[0], b[1], b[2]);
            return (p - c).Length - b[3];
        }

        [TestMethod]
        public void K20bFitsItsHardEndAndRunsEachCompareCellInBothWeatherPasses()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20b");
            var ids = new HashSet<string>();
            foreach (S0Cell c in cells) Assert.IsTrue(ids.Add(c.Id), "unique " + c.Id);
            int force = cells.FindIndex(c => c.Kind == S0CellKind.OvercastForce);
            foreach (S0Cell c in cells.FindAll(x => x.Kind == S0CellKind.SwitchCompare))
            {
                Assert.AreEqual("off", c.States[0], c.Id + ": the base state first");
                if (c.Id.EndsWith(S0Cells.OvercastSuffix, StringComparison.Ordinal)) Assert.IsTrue(cells.IndexOf(c) > force, c.Id);
                else Assert.IsTrue(ids.Contains(c.Id + S0Cells.OvercastSuffix), c.Id + " has its overcast twin");
            }
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind);
            // the budget gate at every pose: the far ones at the worst geometry (coarse_stubs in the r3 cells, code check fix 1), the rest bg
            foreach (string id in S0Views.PoseIds)
            {
                bool far = Array.IndexOf(S0Cells.WideViews, id) >= 0;
                foreach (string s in new[] { "", S0Cells.OvercastSuffix })
                {
                    if (far) Assert.IsTrue(Array.IndexOf(cells.Find(x => x.Id == "r3." + id + s).States, "coarse_stubs") >= 0, "worst-geometry gate at " + id + s);
                    else Assert.IsTrue(ids.Contains("bg." + id + s), "budget gate at " + id + s);
                }
            }
            foreach (string s in new[] { "", S0Cells.OvercastSuffix })
                Assert.IsTrue(Array.IndexOf(cells.Find(x => x.Id == "gf3.v8_5000km" + s).States, "coarse_stubs") >= 0, "V8 at the worst geometry" + s);
            Assert.AreEqual(1, cells.FindAll(x => x.Kind == S0CellKind.WarpPass).Count, "one warp pass");
            Assert.IsTrue(cells.FindIndex(x => x.Kind == S0CellKind.WarpPass) < force, "the warp pass on the natural weather");
            double planned = S0Cells.PlannedTotal(cells), hard = S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds;
            Console.WriteLine("k20b planned " + planned.ToString("0.0") + " s of " + hard + " s");
            Assert.IsTrue(planned <= hard - 30.0, "planned " + planned + " s: >= 30 s before the hard end");
        }

        // gf-pkg-5 item 3 (GF-PKG-4 code check F7): GF5 in game in its own start k20c: the host built and on the generator's I1 at home first,
        // then the rebind cell (its wait budgets the first visit's tables), the off check last, inside the hard end with >= 30 s margin
        [TestMethod]
        public void K20cRunsTheRebindCellAfterTheHomeFieldAndFitsItsHardEnd()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20c");
            int rebind = cells.FindIndex(x => x.Kind == S0CellKind.BodyRebind);
            Assert.IsTrue(rebind > cells.FindIndex(x => x.Kind == S0CellKind.FieldI1Wait), "the home field on the generator's I1 first");
            Assert.IsTrue(cells.FindIndex(x => x.Kind == S0CellKind.FieldI1Wait) > cells.FindIndex(x => x.Kind == S0CellKind.HostBuild));
            Assert.AreEqual("gf5.rebind", cells[rebind].Id);
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind);
            Assert.IsTrue(S0Cells.RebindWaitSeconds >= 255.0 + 60.0, "the first visit's tables (about 255 s) and the build");
            double planned = S0Cells.PlannedTotal(cells), hard = S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds;
            Console.WriteLine("k20c planned " + planned.ToString("0.0") + " s of " + hard + " s");
            Assert.IsTrue(planned <= hard - 30.0, "planned " + planned + " s: >= 30 s before the hard end");
        }

        // D-GF-39: k20m, the map and warp start: the map cell before and after one warp pass over every rate class (R1 50x, R2 100x, W),
        // the host off last, inside the hard end with >= 30 s margin; k20b's own pass keeps the two W gate rates
        [TestMethod]
        public void K20mRunsEveryRateClassBetweenTheMapCellsAndFitsItsHardEnd()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20m");
            int warp = cells.FindIndex(x => x.Kind == S0CellKind.WarpPass);
            Assert.IsTrue(warp > cells.FindIndex(x => x.Id == "gf4.map_300km_pre") && warp < cells.FindIndex(x => x.Id == "gf4.map_300km"));
            CollectionAssert.AreEqual(S0Cells.WarpRates, cells[warp].Rates);
            CollectionAssert.IsSubsetOf(new[] { 50.0, 100.0 }, cells[warp].Rates, "R1 and R2 under warp");
            CollectionAssert.AreEqual(S0Cells.GateWarpRates, S0Cells.ForStart("k20b").Find(x => x.Kind == S0CellKind.WarpPass).Rates);
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind);
            double planned = S0Cells.PlannedTotal(cells), hard = S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds;
            Console.WriteLine("k20m planned " + planned.ToString("0.0") + " s of " + hard + " s");
            Assert.IsTrue(planned <= hard - 30.0, "planned " + planned + " s: >= 30 s before the hard end");
        }

        // gf-pkg-5 item 4: the lever's 4 x 4 slot order visits every slot once per 16 frames and each 2 x 2 quarter once per 4; the default
        // cell keeps its 9-slot order
        [TestMethod]
        public void TheSparseCellVisitsEverySlot()
        {
            var seen = new HashSet<int>();
            for (int i = 0; i < 16; i++) Assert.IsTrue(seen.Add(FieldHostFrame.SlotOf(i, FieldHostFrame.SparseCell)), "slot repeated at " + i);
            for (int g = 0; g < 4; g++)
            {
                var quarters = new HashSet<int>();
                for (int i = 4 * g; i < 4 * g + 4; i++)
                {
                    int s = FieldHostFrame.SlotOf(i, FieldHostFrame.SparseCell);
                    quarters.Add((s % 4) / 2 + 2 * ((s / 4) / 2));
                }
                Assert.AreEqual(4, quarters.Count, "frames " + 4 * g + ".." + (4 * g + 3));
            }
            for (int i = 0; i < 9; i++) Assert.AreEqual(FieldHostFrame.SlotOrder[i], FieldHostFrame.SlotOf(i, FieldHostFrame.Cell));
            // D-GF-80 (OWNER): cell 4 is the product default (was cell 3 until the SAV-1 measurements); cell 3 is the compare switch
            Assert.IsTrue(FieldHostFrame.SparseRaysDefault);
            Assert.AreEqual(FieldHostFrame.SparseCell, FieldHostFrame.ActiveCell, "default: the product's cell 4");
        }

        // SAV-1 item 0 (a) / (b): the sav0 start: the non-field cells (host off) before the weather, then field.i1_wait and the overcast
        // force, then per kill-rule pose (re-check R1: low_above joins) the product, cell 3 and cell 4 with the pot idle, with the product's
        // lane setting, its own window and the work rows; inside the hard end with >= 30 s margin
        [TestMethod]
        public void Sav0MeasuresTheCellPairAtEveryKillRulePoseAndFitsItsHardEnd()
        {
            List<S0Cell> cells = S0Cells.ForStart("sav0");
            int force = cells.FindIndex(x => x.Kind == S0CellKind.OvercastForce), i1 = cells.FindIndex(x => x.Kind == S0CellKind.FieldI1Wait);
            Assert.IsTrue(i1 > cells.FindIndex(x => x.Kind == S0CellKind.HostBuild) && force > i1);
            foreach (string key in new[] { "n89_5", "n70", "flight_20km", "low_above" })
            {
                S0Cell off = cells.Find(x => x.Id == "sav.nonfield." + key);
                S0Cell pair = cells.Find(x => x.Id == "sav." + key + S0Cells.OvercastSuffix);
                Assert.IsNotNull(off, key);
                Assert.IsNotNull(pair, key);
                Assert.IsTrue(cells.IndexOf(off) < i1, key + ": the non-field frame before the weather");
                Assert.IsTrue(cells.IndexOf(pair) > force, key + ": under the overcast force");
                CollectionAssert.AreEqual(new[] { S0Cells.HostOffState }, off.States);
                // D-GF-80: the product (cell 4 + V1b) live and idle, the cell 3 compare switch idle
                CollectionAssert.AreEqual(new[] { "coarse", "coarse_idle", "coarse_cell3_idle" }, pair.States);
                Assert.AreEqual(key, off.PoseKey);
                Assert.AreEqual(key, pair.PoseKey);
                Assert.IsTrue(pair.KeepLanes && pair.WorkRows && !off.WorkRows);
                Assert.AreEqual(S0Cells.SavWindowFrames, pair.WindowFrames);
                bool place = key.StartsWith("n", StringComparison.Ordinal);
                Assert.AreEqual(place ? key : null, pair.FollowPlaceId);
                Assert.AreEqual(place ? null : key, pair.ViewId);
                if (place) S0Follow.ById(pair.FollowPlaceId);
                else Assert.IsTrue(Array.IndexOf(S0Views.PoseIds, pair.ViewId) >= 0);
            }
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind);
            double planned = S0Cells.PlannedTotal(cells), hard = S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds;
            Console.WriteLine("sav0 planned " + planned.ToString("0.0") + " s of " + hard + " s");
            Assert.IsTrue(planned <= hard - 30.0, "planned " + planned + " s: >= 30 s before the hard end");
        }

        // SAV-1 THE KILL RULE's arithmetic (D-GF-66 (b) / (f), SAVINGS-DESIGN-CHECK REV 2 F4): budget 0.47 + 0.7 + 1.5 = 2.67 ms, bar
        // 2.67 + 0.2 - h3 = 2.77 ms at n89_5's h 0.10, 2.59 at n70's 0.28, 2.46 at flight_20km's 0.41; h = 20 - frame - 0.05; the state's
        // pot-idle suffix
        [TestMethod]
        public void TheKillBarFundsTheBudget()
        {
            Assert.AreEqual(2.67, S0Cells.KillBudgetMs, 1e-12);
            Assert.AreEqual(2.77, S0Cells.KillBarMs(0.10), 1e-12);
            Assert.AreEqual(2.59, S0Cells.KillBarMs(0.28), 1e-12);
            Assert.AreEqual(2.46, S0Cells.KillBarMs(0.41), 1e-12);
            Assert.AreEqual(0.10, S0Cells.HeadroomMs(19.85), 1e-12);
            // a saving at the bar leaves exactly the budget after the fix
            double h3 = 0.10;
            Assert.AreEqual(S0Cells.KillBudgetMs, h3 + S0Cells.KillBarMs(h3) - S0Cells.FixMs, 1e-12);
            bool idle;
            Assert.AreEqual(S0Cells.Cell3State, S0Cells.BaseState(S0Cells.Cell3State + S0Cells.IdleSuffix, out idle));
            Assert.IsTrue(idle);
            Assert.AreEqual("coarse", S0Cells.BaseState("coarse", out idle));
            Assert.IsFalse(idle);
        }

        // SAV-1 item 0 (d): the motion tool's reference cell 1 marches every pixel every frame (slot 0), over the sparse switch; off by default
        [TestMethod]
        public void TheReferenceCellMarchesEveryPixel()
        {
            for (int i = 0; i < 20; i++) Assert.AreEqual(0, FieldHostFrame.SlotOf(i, FieldHostFrame.FullCell));
            Assert.AreEqual(1920, FieldHostRenderer.LatticeSize(1920, FieldHostFrame.FullCell));
            Assert.IsFalse(FieldHostFrame.FullRays, "off by default");
            try
            {
                FieldHostFrame.SparseRays = true;
                FieldHostFrame.FullRays = true;
                Assert.AreEqual(FieldHostFrame.FullCell, FieldHostFrame.ActiveCell);
            }
            finally
            {
                FieldHostFrame.FullRays = false;
                FieldHostFrame.SparseRays = FieldHostFrame.SparseRaysDefault;
            }
            Assert.AreEqual(FieldHostFrame.SparseCell, FieldHostFrame.ActiveCell, "D-GF-80: the product's cell 4");
            // the cause split's switches: off = the product's _FsTemporalMotion
            UnityEngine.Vector4 m = FieldHostRenderer.TemporalMotion(false, false);
            Assert.AreEqual(FieldHostFrame.MotionWeight, m.y);
            Assert.AreEqual(FieldHostFrame.MotionPx, m.z);
            Assert.AreEqual(0f, m.w);
            Assert.AreEqual(0f, FieldHostRenderer.TemporalMotion(true, false).y, "motion weight off: wNew = NewWeight");
            Assert.AreEqual(1f, FieldHostRenderer.TemporalMotion(false, true).w, "clamp off");
            Assert.AreEqual(0f, m.x, "the cell 3 compare switch: the 3 x 3 min / max box");
            Assert.AreEqual(1f, FieldHostRenderer.TemporalMotion(false, false, true).x, "V1b: the variance clip");
            // D-GF-80 (OWNER): V1b is the product's clip with cell 4
            Assert.IsTrue(FieldHostRenderer.ReconVarianceClip, "V1b on by default");
            Assert.AreEqual(1f, FieldHostRenderer.TemporalMotion(false, false, FieldHostRenderer.ReconVarianceClipDefault).x);
        }

        // D-GF-71 (SAV1-METRIC-CHECK F7): a projection whose P22 rounded to -1 (far / near beyond float, the player's 1e7 / 0.5) gives a
        // finite far plane, so the composite's depth decode stays finite; an ordinary projection is unchanged
        [TestMethod]
        public void AFarPlaneBeyondFloatStaysFinite()
        {
            float near, far;
            DepthPlanes.FromProjection(-1f, -1f, out near, out far);
            Assert.IsFalse(float.IsInfinity(far) || float.IsNaN(far), "far " + far);
            Assert.AreEqual(0.5f, near, 1e-6f);
            double n = 0.5, f = 1e6;
            DepthPlanes.FromProjection((float)(-(f + n) / (f - n)), (float)(-2.0 * f * n / (f - n)), out near, out far);
            Assert.AreEqual(n, near, 1e-3);
            // the float P22 carries the far plane to ~5 % at f / n 2e6 (the effective plane the GPU decodes with, by design)
            Assert.AreEqual(f, far, 0.1 * f);
        }

        // SAV-1 item 0 (a): the sidecar's numeric rows (object "numbers"): every metric once with its last value, NaN as null
        [TestMethod]
        public void TheSidecarCarriesTheNumericRows()
        {
            var rows = new List<KeyValuePair<string, double>>
            {
                new KeyValuePair<string, double>("S0.cell.x.seg.march_ms", 10.5),
                new KeyValuePair<string, double>("S0.cell.x.fps", 50.25),
                new KeyValuePair<string, double>("S0.cell.x.seg.march_ms", 9.75),
                new KeyValuePair<string, double>("S0.cell.x.work.cloudy_per_px", double.NaN),
            };
            var json = new ReDefinition.Atmospheres.ReconJson().BeginObject();
            ReDefinition.Atmospheres.S0Probe.NumberRows(json, rows);
            string s = json.EndObject().ToString();
            Assert.AreEqual("{\"numbers\":{\"S0.cell.x.fps\":50.25,\"S0.cell.x.seg.march_ms\":9.75,\"S0.cell.x.work.cloudy_per_px\":null}}", s);
        }

        // gf-pkg-5 item 3: the GPU byte count of the leak row (FieldHostRenderer.LevelBytes): a 2D texture with its mips, an array keeps its
        // slices per level, a 3D volume halves its depth
        [TestMethod]
        public void TheGpuByteCountSumsEveryMipLevel()
        {
            Assert.AreEqual(1024L * 1024 * 4, FieldHostRenderer.LevelBytes(1024, 1024, 1, false, 1, 4));
            Assert.AreEqual((4L * 4 + 2 * 2 + 1) * 8, FieldHostRenderer.LevelBytes(4, 4, 1, false, 3, 8));
            Assert.AreEqual(258L * 258 * 6 * 4, FieldHostRenderer.LevelBytes(258, 258, 6, false, 1, 4));
            Assert.AreEqual((8L * 8 * 8 + 4 * 4 * 4 + 2 * 2 * 2 + 1) * 4, FieldHostRenderer.LevelBytes(8, 8, 8, true, 4, 4));
        }
    }
}
