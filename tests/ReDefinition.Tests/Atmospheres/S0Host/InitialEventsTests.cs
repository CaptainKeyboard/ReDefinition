using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.S0Host
{
    // AUDIT 2026-12-21 H4 THE I3 INITIAL EVENTS (InitialEvents; DESIGN-GPU-FIELD-REV4 A I3, B3, C.1): "game / save load, revert, FIRST
    // entry to a body's flight or map view this session" are initial (B_init <= 3 s); an SOI return or off / on is not. Before H4 the
    // session's body sets were never cleared, so after a revert or a quickload the cold catch-up ran at the ordinary B (rev 4 C.3: up to
    // 50.7 s in the lowest pose instead of ~3 s). Checked: first entries once per body; a game-state reset (GameResetCounter moved) makes
    // the running generator's catch-up initial at once and every body's next entry initial again; a reset is taken once per count.
    [TestClass]
    public class InitialEventsTests
    {
        [TestMethod]
        public void OnlyTheFirstEntryOfABodyIsInitialWithinASession()
        {
            var e = new InitialEvents();
            Assert.IsTrue(e.OpenFirstLoad("Kerbin"), "first bind");
            Assert.IsTrue(e.TakeInitial("Kerbin"), "first generator build");
            Assert.IsFalse(e.OpenFirstLoad("Kerbin"), "SOI return / off-on: no first load");
            Assert.IsFalse(e.TakeInitial("Kerbin"), "no second initial build");
            Assert.IsTrue(e.OpenFirstLoad("Laythe"), "another body's first entry");
            Assert.IsFalse(e.OpenFirstLoad("Laythe"));
            Assert.IsFalse(e.OpenFirstLoad(null));
            Assert.IsFalse(e.TakeInitial(null));
            // no reset while the count stands
            Assert.IsFalse(e.ObserveReset(0, "Kerbin"));
            Assert.AreEqual(0, e.Resets);
        }

        [TestMethod]
        public void AGameStateResetMakesTheRunningCatchUpAndTheNextEntriesInitial()
        {
            var e = new InitialEvents();
            e.OpenFirstLoad("Kerbin");
            e.TakeInitial("Kerbin");
            e.OpenFirstLoad("Mun");
            // a revert (GameResetCounter 0 -> 1) while Kerbin's generator runs: its cold catch-up is the initial build
            Assert.IsTrue(e.ObserveReset(1, "Kerbin"));
            Assert.AreEqual(1, e.Resets);
            Assert.IsFalse(e.TakeInitial("Kerbin"), "taken by the reset");
            Assert.IsFalse(e.OpenFirstLoad("Kerbin"), "built after the reset: a later rebind to it is no first load");
            Assert.IsTrue(e.OpenFirstLoad("Mun"), "every other body's next entry is initial again");
            Assert.IsTrue(e.TakeInitial("Mun"));
            // the same count seen again (the frames after the cut): nothing
            Assert.IsFalse(e.ObserveReset(1, "Kerbin"));
            Assert.AreEqual(1, e.Resets);
            // a quickload loaded from the main menu (no generator running): the sets restart, no initial build now
            Assert.IsFalse(e.ObserveReset(2, null));
            Assert.AreEqual(2, e.Resets);
            Assert.IsTrue(e.OpenFirstLoad("Kerbin"), "the load's first bind of Kerbin is a first load");
            Assert.IsTrue(e.TakeInitial("Kerbin"), "and its build the initial build");
            // two resets the host missed in between (count 2 -> 4): one reset, taken once
            Assert.IsTrue(e.ObserveReset(4, "Kerbin"));
            Assert.AreEqual(3, e.Resets);
            // a new time core (count back to 0): a change, so a reset
            Assert.IsTrue(e.ObserveReset(0, "Kerbin"));
        }
    }
}
