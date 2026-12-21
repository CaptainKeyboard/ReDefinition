namespace ReDefinition.Atmospheres.TimeBase
{
    // THE RATE CLASSES (P10-v4 2.2; INTEGRATION C4, C5 amendment, C28): R0..R3 = full detail on lattice level n (keyframes every
    // dk_n = 600 x 2^n s of game time), W = the warp tier. The numbers are the lattice level, so a consumer takes n as (int)RateClass.
    internal enum RateClass
    {
        R0 = 0,
        R1 = 1,
        R2 = 2,
        R3 = 3,
        W = 4,
    }

    // WHY THE TIME BASE WAS CUT IN A FRAME (P10-v4 5 I12 "Cut"; C28 canonical). Rate changes are never cuts. P15 raises SceneLoaded,
    // GameLoaded, Revert, TimeJump and OverrideChanged; SeedChanged, DefinitionChanged and SourceChanged are raised through
    // TimeService.RaiseCut by the packages that own them (persistence WP3, F13's source switch).
    internal enum CutReason
    {
        None = 0,
        SceneLoaded,
        GameLoaded,
        Revert,
        TimeJump,
        OverrideChanged,
        SeedChanged,
        DefinitionChanged,
        SourceChanged,
    }

    // I12 "Mode {None, Physics, Rails}": None = no warp (target rate 1, or no TimeWarp in the scene), Physics = KSP's LOW warp mode,
    // Rails = its HIGH mode.
    internal enum WarpMode
    {
        None = 0,
        Physics,
        Rails,
    }

    // I12 "Phase {Leaving, Loading, Ready}": Leaving in the frame a scene load was requested, Loading until KSP says the level was loaded.
    internal enum ScenePhase
    {
        Ready = 0,
        Leaving,
        Loading,
    }

    // THE I12 RECORD (P10-v4 5 "I12 TIME", names canonical per C28): published once per frame in Update before every consumer, read-only;
    // a value type, so a copy travels with every worker or GPU request. Every time is a double in seconds.
    // Fields of P10's I12 list that later packages fill are NOT here yet (named, not stood in for): ClassBlend and PaceMiss (P21's warp
    // tier and prefetch), Scene/MapView, Seed and DefinitionHash (WP3 persistence), Demand (WP5).
    internal struct TimeRecord
    {
        // Time.frameCount of the frame
        internal long Frame;
        // Unity's real time (unscaled) and game-frame time (Time.time) of the frame: the line fit's axis and the hysteresis clock
        internal double RealTime;
        internal double UnityTime;

        // KSP's UT at the frame (Planetarium) or the menu clock; the UTs before and after the last fixed step; that step's increment
        internal double GameUt;
        internal double UtPrevStep;
        internal double UtLastStep;
        internal double StepDelta;
        // the part of a step since the last one began (the main mod's StepInterpolator: clamp01((time - fixedTime) / fixedDelta))
        internal float Alpha;
        // RenderUt = UtPrevStep + Alpha x (UtLastStep - UtPrevStep): clouds and vessels share one time
        internal double RenderUt;
        // RenderUt, or the viewer's speed override Ut0 + s x (RenderUt - RenderUt0); its change since the last frame, 0 at a cut, while a
        // cut is pending and while the scene is not Ready (DECISIONS D-P15-1 (5))
        internal double WeatherUt;
        internal double DeltaWeatherUt;
        // the viewer's speed s while an override is active, else NaN
        internal double Speed;

        // KSP's current (ramping) rate and the target table rate the classes follow
        internal double Rate;
        internal double FilteredRate;
        internal WarpMode Mode;
        internal bool Paused;

        internal RateClass RateClass;
        // the class whose keyframes are fetched now: the slower class at once when the rate drops (P10-v4 2.2 "a class EXIT toward a slower
        // class starts the prefetch at once"), else RateClass
        internal RateClass PrefetchClass;
        // the class changed in this frame; and whether that change crosses the full-detail / warp-tier border (a blend >= 0.5 s, P10 2.2
        // (1)-(2)) or stays inside R0..R3 (no blend, no cut, 2.2 (3))
        internal bool ClassChanged;
        internal bool ClassChangeNeedsBlend;

        internal CutReason Cut;
        // LOAD PATH (check F3): the cut carries a content change (SeedChanged, DefinitionChanged or SourceChanged was raised for it), even
        // where a more specific reason (Revert, GameLoaded, SceneLoaded) is the one Cut names
        internal bool ContentChanged;
        internal long CutCounter;
        // the GameLoaded and Revert cuts so far (a game-state reset: rev 4 C.1 initial events); a consumer that misses the cut's own frame
        // still sees the reset by the count (AUDIT 2026-12-21 H4)
        internal long GameResetCounter;
        internal ScenePhase Phase;
        // the main menu / loading screen: no KSP UT, the menu clock runs (P10-v4 2.3)
        internal bool MenuClock;
        // fixed steps recorded since the last frame
        internal int Steps;

        // I13c "OnStateReset fired by GameLoaded, Revert, TimeJump cuts" (P10-v4 5, contract with F13)
        internal bool ResetsState
        {
            get { return Cut == CutReason.GameLoaded || Cut == CutReason.Revert || Cut == CutReason.TimeJump; }
        }
    }
}
