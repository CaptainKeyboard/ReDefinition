namespace ReDefinition.Atmospheres
{
    // Reads one tuning value: the key, the compiled default. The game passes Tuning.Get; the tests pass their own.
    internal delegate float TuningGet(string key, float compiledDefault);

    // The storm window under the rain shafts for one quality tier: how fine it is, how wide, and how often it is made again.
    internal struct RainShaftTier
    {
        // The local window: cells along east (as many along north) and up, and its half-width in metres.
        public int WindowXz;
        public int WindowY;
        public float HalfWidthM;
        // The window is made again after this many frames, and the work is spread over SpreadFrames frames. The weather it holds changes over
        // minutes; made four times as often (until the old cloud slab went) it cost 8.4 ms a second on the main thread (PRUEFPROTOKOLL 407).
        public int RebuildFrames;
        public int SpreadFrames;

        // The window's largest side, per axis.
        internal const int MaxWindowCells = 128;

        // The tier table (index = the numeric value of QualityTier: 1 Low, 2 Medium, 3 High, 4 Ultra, 5 Max; 0 Auto is read as Medium). The work is
        // spread so that one frame's share stays near 1.5 ms on the main thread (the player's Mono measured about 0.28 ms per 1000 voxels
        // [VERIFY in the game]).
        internal static RainShaftTier For(int tier)
        {
            switch (tier)
            {
                case 1: return new RainShaftTier { WindowXz = 32, WindowY = 16, HalfWidthM = 40000f, RebuildFrames = 360, SpreadFrames = 8 };
                case 3: return new RainShaftTier { WindowXz = 64, WindowY = 32, HalfWidthM = 60000f, RebuildFrames = 360, SpreadFrames = 32 };
                case 4: return new RainShaftTier { WindowXz = 64, WindowY = 32, HalfWidthM = 60000f, RebuildFrames = 240, SpreadFrames = 32 };
                case 5: return new RainShaftTier { WindowXz = 96, WindowY = 48, HalfWidthM = 80000f, RebuildFrames = 480, SpreadFrames = 96 };
                default: return new RainShaftTier { WindowXz = 48, WindowY = 24, HalfWidthM = 50000f, RebuildFrames = 360, SpreadFrames = 24 };
            }
        }
    }

    // The three look numbers of the storm window, read from the tuning table.
    internal struct StormCoreLook
    {
        // How high the anvil spreads, as a share of the core's depth, and how far (a factor on the core's radius).
        public float AnvilHeight, AnvilSpread;
        // The cloud water of a full byte of the window, g per m3.
        public float CloudWaterRef;

        internal static StormCoreLook Read(TuningGet get)
        {
            return new StormCoreLook
            {
                AnvilHeight = get("volume.anvilHeight", 0.18f),
                AnvilSpread = get("volume.anvilSpread", 1.8f),
                CloudWaterRef = get("volume.cloudWaterRef", 1.2f)
            };
        }
    }
}
