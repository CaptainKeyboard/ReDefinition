using System.Collections.Generic;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // THE I3 INITIAL EVENTS OF THE FIELD HOST (DESIGN-GPU-FIELD-REV4 A I3, B3, C.1; AUDIT 2026-12-21 H4). Engine-free. Initial (B_init,
    // the 45 fps frame for <= 3 s): "game / save load, revert, FIRST entry to a body's flight or map view this session". Everything else
    // (SOI return to a body built before, host off / on, scene switch flight <-> KSC <-> TS with the field resident) is non-initial (B).
    // The session's bodies:
    //   FirstLoad  the body's first bind this session opens the start's 45 fps allowance (BackgroundGpuPot.StartFirstLoad);
    //   Initial    the body's first generator build this session is the initial build (BackgroundGpuPot.StartInitial).
    // A GAME-STATE RESET (a TimeService GameLoaded or Revert cut: quickload, a save loaded from the main menu or the pause menu, revert to
    // launch / prelaunch; TimeCore holds the cut until the scene that follows is loaded, TimeRecord.GameResetCounter counts them) starts the
    // session's bodies anew: every body's next bind and build are initial again, and the body whose generator is running now (its keyframes
    // were dropped by the cut: a cold catch-up) gets its initial build at once (ObserveReset returns true).
    internal sealed class InitialEvents
    {
        private readonly HashSet<string> initial = new HashSet<string>(), firstLoad = new HashSet<string>();
        private long resetsSeen;

        // the game-state resets taken so far (a row)
        internal int Resets { get; private set; }

        // the body's first load this session (true once per body and session): the caller opens the pot's first load
        internal bool OpenFirstLoad(string body)
        {
            return body != null && !initial.Contains(body) && firstLoad.Add(body);
        }

        // the body's first build this session (true once per body and session): the caller starts the pot's initial build
        internal bool TakeInitial(string body)
        {
            return body != null && initial.Add(body);
        }

        // the frame's game-reset count (TimeRecord.GameResetCounter). A change is a reset: both sets are cleared. Returns true when the
        // running generator's body (runningBody, null: none runs) takes its initial build now (the caller starts the pot's initial build);
        // that body is then counted as built, so its next bind in this session is not a first load
        internal bool ObserveReset(long gameResetCounter, string runningBody)
        {
            if (gameResetCounter == resetsSeen) return false;
            resetsSeen = gameResetCounter;
            initial.Clear();
            firstLoad.Clear();
            Resets++;
            return TakeInitial(runningBody);
        }
    }
}
