namespace ReDefinition.Atmospheres.DensityField.Host
{
    // D-GF-105 THE LOAD PATH (OWNER "Vorab rechnen + einblenden"; .local/work/s0/global-feed/LOAD-PATH-DESIGN.md). Engine-free: the field
    // host (S0FieldHost) asks it which scene does what and when the coarse stand-in is wanted.
    //   PRE-WARM  every save of a normal game starts in the Space Center (KSP Game.Updated: startScene SPACECENTER; the main menu's load
    //             fires onGameStatePostLoad and Game.Start), so the host builds the CPU field and binds already in the main menu and runs
    //             the generator and the chain in the Space Center and the editors once the save's UT runs (TimeService: no MenuClock). It
    //             draws only in the flight and the tracking station. The first flight frame then finds the shown pair the Space Center baked.
    //   STAND-IN  while the generator has no bracket at the weather UT and the chain shows no current front (none yet, a cut or a force
    //             pending, or the shown front is the warp tier's), the warp tier builds its coarse bracket at any rate class (rev 4 C.4 "the
    //             warp-tier state is drawn first", C.5 step 1); the chain bakes it, and the generator's detail fades in over it
    //             (FieldChainClock's fade) once its bracket lands.
    internal static class LoadPath
    {
        internal enum HostScene
        {
            // nothing is built or drawn (the loading screens, the settings, the credits)
            None,
            // built, bound and (with a game clock) run, never drawn: the main menu, the Space Center, the editors
            Prewarm,
            // built, bound, run and drawn: the flight and the tracking station
            Draw,
        }

        internal static HostScene SceneOf(bool flight, bool trackingStation, bool mainMenu, bool spaceCenter, bool editor)
        {
            if (flight || trackingStation) return HostScene.Draw;
            return mainMenu || spaceCenter || editor ? HostScene.Prewarm : HostScene.None;
        }

        // the game's thermal code is asked only where the scene has a Planetarium and its Sun (ThermalProbe: "inside a scene that has a
        // Planetarium"); else the host waits in Idle (in the main menu that may hold the build until the Space Center)
        internal static bool ThermalReady(bool planetarium, bool sun)
        {
            return planetarium && sun;
        }

        // check F5 (a): a rebind to another body that would wait for a running field build abandons it when it is a pre-warm build (the
        // menu / KSC / editors built the home body ahead; the flight wants another body now); a build the flight itself started is waited
        // for as before (S0BodyBinding Wait: a worker is never abandoned mid-build there)
        internal static bool AbandonsBuild(bool prewarmBuild)
        {
            return prewarmBuild;
        }

        // the coarse stand-in is wanted: the generator has no bracket at the weather UT, and the chain has no front, a jump pending, or
        // shows the warp tier's front
        internal static bool StandIn(bool generatorBrackets, bool chainHasFront, bool forceNext, bool showsTier)
        {
            return !generatorBrackets && (!chainHasFront || forceNext || showsTier);
        }
    }
}
