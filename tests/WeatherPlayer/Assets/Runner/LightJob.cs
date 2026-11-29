using System;

namespace ReDefinition.WeatherPlayer
{
    // The jobs of the light scene (package T03, -mode scene -scene light -in <folder>): a jobs.json that tools/weather_metrics/light.py writes.
    // A job is one layer-pass job (the T01 job: camera, stack, sun) plus the light's numbers; the scene draws the march into a float target and
    // writes its four channels as arrays. A value of 0 in a number the job may leave out keeps the compiled default of CloudLightSettings,
    // except where the field says otherwise.
    [Serializable]
    public sealed class LightJobFile
    {
        public LightJob[] jobs;
    }

    [Serializable]
    public sealed class LightJob
    {
        public string id;
        // "lum": the march (rgb, alpha).
        public string mode = "lum";
        // 1: the light's numbers are the compiled defaults of CloudLightSettings (the cell, the extra lights and the cache still come from the job).
        public int useDefaults;
        public LayersJob layerJob;
        // The albedo (the phase function is the droplets', CloudLightMath.Droplets, WOLKEN-KONZEPT F7a).
        public float albedo = 0.999f;
        // The Cheap and Fog kinds' sky gain. (The octaves', the diffusion's and the powder's numbers went with that model, 2026-11-28: the light's law has none;
        // the floor, the tint and the per-layer scales went in WOLKEN-KONZEPT F7, 2026-11-29.)
        public float ambientGain = 1f;
        // The light march: taps towards the sun, the step ratio, taps for the moons and straight up.
        public int sunSteps = 3, moonSteps = 2, upSteps = 2;
        public float tapRatio = 2f;
        // Extra lights: direction towards and colour (rgb) of up to two.
        public float[] moonDir0, moonCol0, moonDir1, moonCol1;
        // The bolts: positions (xyz each, flat), ranges and colours (rgb each, flat).
        public float[] boltPos, boltRange, boltCol;
        // The test cell: centre (planet frame), horizontal radius, vertical radius, extinction; radius 0: none.
        public float[] cellCentre;
        public float cellRadius, cellVertical, cellSigma;
        // The light cache: on, its box (minimum corner and size in the planet frame) and the taps of its fill.
        public int cache;
        public float[] cacheMin, cacheSize;
        public int cacheFillSteps = 12;
        // The ambient occlusion by taps straight up (1) or from the local density (0, the compiled default), and the sun's colour through the air
        // (extinction rgb at the zenith, scale height; height 0: the job's sun colour as is). Applied whatever useDefaults says.
        public int aoTaps;
        // The reuse of the up taps with aoTaps (T14; 0 march at every lit step, 1 reuse the sun march's result, 2 reuse it moved by the ray's progress).
        public int upReuse;
        // The sun colour's white balance (1: the frame's colour is the zenith colour). Applied whatever useDefaults says.
        public int sunAirBalance;
        public float[] sunAirTau;
        public float sunAirHeight;
    }
}
