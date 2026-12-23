using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;

namespace ReDefinition.Tests.Atmospheres.S0Probe
{
    // The start k20n (the merge of old-out): its cell list and what it counts in the log. Harness: tests the probe, not the product.
    [TestClass, TestCategory("Harness")]
    public class ModuleStartTests
    {
        [TestMethod]
        public void TheStartFitsItsHardEndAtTheMeasuredSeconds()
        {
            List<S0Cell> cells = S0Cells.ForStart("k20n");
            double hard = S0Clock.ScenarioHardEndSeconds - S0Clock.TailReserveSeconds, at = 0.0;
            var ids = new HashSet<string>();
            foreach (S0Cell c in cells)
            {
                Assert.IsTrue(ids.Add(c.Id), "unique " + c.Id);
                Assert.IsTrue(c.Built && c.PlannedSeconds > 0.0 && !string.IsNullOrEmpty(c.PlanSource), c.Id);
                // the clock lets a cell begin only while its PLAN still fits (S0Clock.CanStart)
                Assert.IsTrue(at + c.PlannedSeconds <= hard, c.Id + " would be left out at " + at + " s");
                double took;
                if (!S0Cells.K20nMeasured.TryGetValue(c.Id, out took)) took = S0Cells.K20nMeasured["pose."];
                at += took;
            }
            Assert.IsTrue(at <= hard - 30.0, "ends at " + at + " s of " + hard);
            Assert.AreEqual(S0CellKind.HostOffCheck, cells[cells.Count - 1].Kind, "the clouds off last");
            Assert.AreEqual(S0CellKind.TrackingStation, cells[cells.Count - 2].Kind, "no way back to the flight is needed after it");
        }

        [TestMethod]
        public void TheLogWatchCountsFailuresAndTheWeathersOrder()
        {
            const string P = "[ReDefinition] Atmospheres: ";
            var w = new S0LogWatch();
            Assert.IsFalse(w.WeatherInOrder, "nothing seen yet");
            w.Add(P + "weather host: systems' mean read", "", false);
            w.Add(P + "weather host: generator I1 starting (40 staged steps)", "", false);
            w.Add(P + "weather host: generator I1 started (VRAM 500 MB)", "", false);
            Assert.IsFalse(w.WeatherInOrder);
            w.Add(P + "weather host: generator I1 first I1 keyframe ready (3 snapshots on the worker, 0 overflowed)", "", false);
            Assert.IsTrue(w.WeatherInOrder);
            // a later start (a rebind) does not undo the order of the first
            w.Add(P + "weather host: generator I1 starting (40 staged steps)", "", false);
            Assert.IsTrue(w.WeatherInOrder);
            Assert.AreEqual(0, w.ModuleFailures + w.OurExceptions + w.ShaderFailures + w.WeatherFailures);
            Assert.AreEqual("none", w.First);

            w.Add(P + "weather host: game-state reset (GameLoaded): the catch-up of Kerbin is an initial build (H4)", "", false);
            Assert.AreEqual(1, w.GameResetLines);
            w.Add(P + "module RainShafts failed in Tick (gone)", "", false);
            w.Add(P + "rain shafts: the praecipitatio is not drawn: the bundle has no ReDefinition/Atmospheres/StormVolume", "", false);
            w.Add(P + "weather host: generator I1 stopped: Exception: x (tried once more at the next load or on the next body)", "", false);
            w.Add("NullReferenceException", "at ReDefinition.Atmospheres.Something ()", true);
            w.Add("NullReferenceException", "at OtherMod.Something ()", true);
            Assert.AreEqual(1, w.ModuleFailures);
            Assert.AreEqual(1, w.ShaderFailures);
            Assert.AreEqual(1, w.WeatherFailures);
            Assert.AreEqual(1, w.OurExceptions, "another mod's exception is not ours");
            StringAssert.Contains(w.First, "failed in Tick");
        }

        [TestMethod]
        public void OutOfOrderIsNotInOrder()
        {
            var w = new S0LogWatch();
            for (int i = S0LogWatch.WeatherOrder.Length - 1; i >= 0; i--) w.Add("Atmospheres: " + S0LogWatch.WeatherOrder[i], "", false);
            Assert.IsFalse(w.WeatherInOrder);
        }
    }
}
