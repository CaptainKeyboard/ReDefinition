using System;
using System.Collections.Generic;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // The runtime knobs of the cloud look (E40 plan 2026-11, Phase O step 3): every constant the look sweeps want to change inside ONE game start, as Tuning keys that
    // default to today's behaviour (a default changes no output, tests/ReDefinition.Tests/Atmospheres/T09/CloudLookTuningTests.cs). The pattern of CloudCoverShift:
    // CloudLayerDef's Effective* getters and the module read these, never the configured numbers, so the layer pass, the cloud shadows and the CPU readers see one value.
    //   cloud.layerSigmaScale             factor on every layer's sigma per m (1)
    //   cloud.layerSoftnessScale          factor on every layer's edge softness (1)
    //   cloud.layerNoiseSizeScale         factor on every layer's noise scale in m (1)
    //   cloud.mapOverride.<name>          a constant coverage-map value for the layer everywhere, 0 to 1 (-1: the field's map); tells a map that varies over the view from the pass
    //   cloud.layerSigmaScale.<name>, cloud.layerSoftnessScale.<name>, cloud.layerNoiseSizeScale.<name>
    //                                     the same for the layer of that name only, multiplied with the general key (1)
    //   cloud.layerCoverageShift.<name>   added to the coverage of the layer of that name, on top of cloud.coverageShift (0)
    //   cloud.typeFair.<name>             the type value of the layer at no precipitation, rising linearly to 1 at full precipitation (-1: the precipitation level itself)
    //   cloud.typeOverride.<name>         a constant type value for the layer (-1: none; wins over typeFair)
    //   cloud.lowStratiformRule.<name>    1 forces the layer's low stratiform rule on (the cfg's numbers, else WeatherLowStratiformRule.Defaults), 0 gives the old rule back (the type is the
    //                                     precipitation level and the layer draws wherever its map passes), -1 (default): the layer's cfg (lowStratiformRule = 1 on the low stratiform weather layers)
    //   cloud.lowStratiformPrecip.<name>  the probe's: a precipitation level the layer's low stratiform rule sees everywhere, 0 to 1 (-1: the field's)
    //   cloud.lowStratiformFog.<name>     the probe's: a fog share the layer's low stratiform rule sees everywhere, 0 to 1 (-1: the field's dew-point spread and wind)
    //   cloud.coverCombine                0 to 1: how far the layer maps are scaled so that their random-overlap union equals the field's cover (0: maps as they are; default 1, E40 F1: each
    //                                     layer map the generator makes carries about the field's whole cover, the four closed the sky twice over)
    //   cloud.fadeFarM                    m: a distance fade for the layers that have none (0: none), starting at cloud.fadeNearShare of it
    //   cloud.fadeNearShare               share of cloud.fadeFarM where the fade starts (0.5)
    //   cloud.aerialPerspective           -1: the cloudAerialPerspective setting decides, 0 / 1 forces the aerial perspective off / on, 2 automatic (on where the pass is behind Scatterer's scattering; AerialPerspectivePlan)
    //   cloud.aerialPerspectiveStrength   factor on the aerial perspective's strength (1)
    //   cloud.soloLayer                   solo mode (E40 SOLO): the 1-based index of the only layer the pass draws (0: every layer); the layers' maps and types are the per-layer keys above
    //   cloud.cellKm, cloud.cellLat, cloud.cellLon
    //                                     a forced map (cloud.mapOverride.<name>) as ONE cell instead of a constant: a Gaussian of this e-folding radius in km round the point (degrees),
    //                                     the override's value at its centre, 0 outside (0: the constant map); the one cumulonimbus cell whose tower spreads an anvil (AnvilMap)
    internal static class CloudLookTuning
    {
        // The default of cloud.coverCombine (E40 F1): the layer maps meet the field's cover.
        internal const float DefaultCoverCombine = 1f;

        internal const string TuneSigma = "cloud.layerSigmaScale", TuneSoftness = "cloud.layerSoftnessScale",
            TuneNoiseSize = "cloud.layerNoiseSizeScale", TuneLayerShift = "cloud.layerCoverageShift.", TuneTypeFair = "cloud.typeFair.", TuneTypeOverride = "cloud.typeOverride.",
            TuneCoverCombine = "cloud.coverCombine", TuneFadeFar = "cloud.fadeFarM",
            TuneFadeNearShare = "cloud.fadeNearShare", TuneAerialPerspective = "cloud.aerialPerspective", TuneAerialPerspectiveStrength = "cloud.aerialPerspectiveStrength", TuneMapOverride = "cloud.mapOverride.",
            TuneLowStratiformRule = "cloud.lowStratiformRule.",
            TuneLowStratiformPrecip = "cloud.lowStratiformPrecip.", TuneLowStratiformFog = "cloud.lowStratiformFog.",
            TuneSoloLayer = "cloud.soloLayer", TuneCellKm = "cloud.cellKm", TuneCellLat = "cloud.cellLat", TuneCellLon = "cloud.cellLon";

        private static long seenVersion = -1;
        private static float sigma = 1f, softness = 1f, noiseSize = 1f, combine = DefaultCoverCombine, fadeFar, fadeNearShare = 0.5f, aerialPerspective = -1f, aerialPerspectiveStrength = 1f;
        private static float cellKm, cellLat, cellLon;
        private static float cumuliformForce = -1f, edgeForce, cumuliformFoot = 1f, cumuliformIso = 1f;
        private static long stamp;
        private static readonly Dictionary<string, float> LayerShift = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> TypeFairByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> TypeOverrideByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> MapOverrideByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> LowStratiformRuleByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> LowStratiformPrecipByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> LowStratiformFogByName = new Dictionary<string, float>(StringComparer.Ordinal);
        // The per-layer factors (cloud.layerSigmaScale.<name> and the two like it), multiplied with the general ones.
        private static readonly Dictionary<string, float> SigmaByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> SoftnessByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> NoiseSizeByName = new Dictionary<string, float>(StringComparer.Ordinal);

        // Rises each time any of the keys that reach the layers' uploaded numbers changed.
        internal static long Stamp
        {
            get
            {
                Refresh();
                return stamp;
            }
        }

        // The readers run on the main thread and on the height worker; the caches are guarded.
        private static readonly object Gate = new object();

        private static void Refresh()
        {
            long version = Tuning.Version;
            if (version == System.Threading.Volatile.Read(ref seenVersion)) return;
            lock (Gate)
            {
                if (version == seenVersion) return;
                Load();
                // Published after the load: a reader that sees the new version sees the loaded values.
                System.Threading.Volatile.Write(ref seenVersion, version);
            }
        }

        private static void Load()
        {
            float s = Scale(Tuning.Get(TuneSigma, 1f)), e = Scale(Tuning.Get(TuneSoftness, 1f)), z = Scale(Tuning.Get(TuneNoiseSize, 1f));
            float c = Unit(Tuning.Get(TuneCoverCombine, DefaultCoverCombine));
            float f = Clean(Tuning.Get(TuneFadeFar, 0f), 0f, 0f, 1e7f), n = Clean(Tuning.Get(TuneFadeNearShare, 0.5f), 0.5f, 0f, 1f);
            float h = Tuning.Get(TuneAerialPerspective, -1f);
            h = float.IsNaN(h) || float.IsInfinity(h) ? -1f : h < 0f ? -1f : h > 1.5f ? 2f : h > 0f ? 1f : 0f;
            float hs = Clean(Tuning.Get(TuneAerialPerspectiveStrength, 1f), 1f, 0f, 100f);
            float ck = Clean(Tuning.Get(TuneCellKm, 0f), 0f, 0f, 1e5f), cla = Clean(Tuning.Get(TuneCellLat, 0f), 0f, -90f, 90f), clo = Clean(Tuning.Get(TuneCellLon, 0f), 0f, -360f, 360f);
            float hf = Clean(Tuning.Get(TuneCumuliform, -1f), -1f, -1f, CumuliformModel.PresetCount), ef = Clean(Tuning.Get(TuneEdgePower, 0f), 0f, 0f, 6f);
            float ft = Clean(Tuning.Get(TuneCumuliformFootLod, 1f), 1f, 0f, 1f), hi = Clean(Tuning.Get(TuneCumuliformIso, 1f), 1f, 0f, 1f);
            hf = hf < 0f ? -1f : (float)Math.Round(hf);
            bool changed = hf != cumuliformForce || ef != edgeForce || ft != cumuliformFoot || hi != cumuliformIso;
            cumuliformIso = hi;
            cumuliformForce = hf;
            edgeForce = ef;
            cumuliformFoot = ft;
            changed |= s != sigma || e != softness || z != noiseSize || c != combine || f != fadeFar || n != fadeNearShare
                           || h != aerialPerspective || hs != aerialPerspectiveStrength || ck != cellKm || cla != cellLat || clo != cellLon;
            cellKm = ck;
            cellLat = cla;
            cellLon = clo;
            sigma = s;
            softness = e;
            noiseSize = z;
            combine = c;
            fadeFar = f;
            fadeNearShare = n;
            aerialPerspective = h;
            aerialPerspectiveStrength = hs;
            // The per-layer keys of the names asked for so far are read again in place; a value that moved counts as a change.
            changed |= Reread(LayerShift, TuneLayerShift, 0f, -1f, 1f);
            changed |= Reread(TypeFairByName, TuneTypeFair, -1f, -1f, 1f);
            changed |= Reread(TypeOverrideByName, TuneTypeOverride, -1f, -1f, 1f);
            changed |= Reread(MapOverrideByName, TuneMapOverride, -1f, -1f, 1f);
            changed |= Reread(LowStratiformRuleByName, TuneLowStratiformRule, -1f, -1f, 1f);
            changed |= Reread(LowStratiformPrecipByName, TuneLowStratiformPrecip, -1f, -1f, 1f);
            changed |= Reread(LowStratiformFogByName, TuneLowStratiformFog, -1f, -1f, 1f);
            changed |= Reread(CumuliformByName, TuneCumuliformLayer, -1f, -1f, CumuliformModel.PresetCount);
            changed |= Reread(EdgeByName, TuneEdgePowerLayer, 0f, 0f, 6f);
            changed |= Reread(SigmaByName, TuneSigma + ".", 1f, 0.01f, 100f);
            changed |= Reread(SoftnessByName, TuneSoftness + ".", 1f, 0.01f, 100f);
            changed |= Reread(NoiseSizeByName, TuneNoiseSize + ".", 1f, 0.01f, 100f);
            if (changed) stamp++;
        }

        // A per-layer key through a cache (the caller holds no lock; this takes it).
        private static float Named(Dictionary<string, float> cache, string prefix, string layerName, float fallback, float lo, float hi)
        {
            Refresh();
            if (string.IsNullOrEmpty(layerName)) return fallback;
            lock (Gate)
            {
                float v;
                if (cache.TryGetValue(layerName, out v)) return v;
                v = ReadKey(prefix + layerName, fallback, lo, hi);
                cache[layerName] = v;
                return v;
            }
        }

        private static bool Reread(Dictionary<string, float> cache, string prefix, float fallback, float lo, float hi)
        {
            bool changed = false;
            foreach (string name in new List<string>(cache.Keys))
            {
                float v = ReadKey(prefix + name, fallback, lo, hi);
                if (v != cache[name]) changed = true;
                cache[name] = v;
            }
            return changed;
        }

        // A per-layer key: NaN and infinity give the fallback, a negative value below the lower bound the fallback too where the key means "off" (fallback = lo).
        private static float ReadKey(string key, float fallback, float lo, float hi)
        {
            float v = Tuning.Get(key, fallback);
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            if (fallback == lo && lo < 0f && v < 0f) return lo;
            return Math.Max(lo, Math.Min(hi, v));
        }

        private static float Scale(float v)
        {
            return Clean(v, 1f, 0.01f, 100f);
        }

        private static float Unit(float v)
        {
            return Clean(v, 0f, 0f, 1f);
        }

        private static float Clean(float v, float fallback, float lo, float hi)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return Math.Max(lo, Math.Min(hi, v));
        }

        // --- The per-layer numbers (CloudLayerDef reads these) ---------------------------------------------------------------------------

        internal static float SigmaScale { get { Refresh(); return sigma; } }
        internal static float SoftnessScale { get { Refresh(); return softness; } }
        internal static float NoiseSizeScale { get { Refresh(); return noiseSize; } }
        internal static float CoverCombine { get { Refresh(); return combine; } }
        internal static float AerialPerspectiveForce { get { Refresh(); return aerialPerspective; } }
        internal static float AerialPerspectiveStrengthScale { get { Refresh(); return aerialPerspectiveStrength; } }
        // The forced map as one cell (cloud.cellKm above 0): its e-folding radius in km and its centre in degrees.
        internal static float CellKm { get { Refresh(); return cellKm; } }
        internal static float CellLat { get { Refresh(); return cellLat; } }
        internal static float CellLon { get { Refresh(); return cellLon; } }

        // --- Bulge detail (package PUFF): the small-scale detail of the cloud's surface. Every key is neutral at its default, so the pass is as it was. ---------------------------------
        //   (cloud.bulge.light, the bulge shading of the direct light, went in WOLKEN-KONZEPT F7, 2026-11-29: a crease is darker by its optical depth alone.)
        //   cloud.bulge.contrast     the erosion detail's contrast about its mean (1)
        //   cloud.bulge.top          the erosion's gain toward the cloud's top: erosion x (1 + gain x height in the cloud) (0)
        //   cloud.bulge.fine         the weight of the fine octave of the detail (-1: the compiled NoiseModel.FineDetailWeight)
        //   cloud.bulge.fineFreq     the fine octave's frequency over the first read (-1: the compiled NoiseModel.FineDetailFrequency)
        internal const string TuneBulgeContrast = "cloud.bulge.contrast", TuneBulgeTop = "cloud.bulge.top",
            TuneBulgeFine = "cloud.bulge.fine", TuneBulgeFineFreq = "cloud.bulge.fineFreq";

        internal static float BulgeContrast { get { return Clean(Tuning.Get(TuneBulgeContrast, 1f), 1f, 0f, 8f); } }
        internal static float BulgeTop { get { return Clean(Tuning.Get(TuneBulgeTop, 0f), 0f, 0f, 8f); } }

        // The weight of the fine octave: the key, or `compiled` where it is below 0.
        internal static float BulgeFine(float compiled)
        {
            float v = Clean(Tuning.Get(TuneBulgeFine, -1f), -1f, -1f, 1f);
            return v < 0f ? compiled : v;
        }

        // The frequency of the fine octave: the key, or `compiled` where it is not above 0.
        internal static float BulgeFineFreq(float compiled)
        {
            float v = Clean(Tuning.Get(TuneBulgeFineFreq, -1f), -1f, -1f, 16f);
            return v > 0f ? v : compiled;
        }

        // --- The cumuliform volume (package CLOUDR1): global overrides of the per-type cfg keys cumuliform and edgePower, for the A/B of the player and the viewer. Every key is neutral at its default. ---
        //   cloud.cumuliform            -1: each type's cfg key cumuliform; 0: no cumuliform anywhere (the shape volume of today); 1, 2: that preset for every type
        //   cloud.edgePower       0: each type's cfg key edgePower (else the layer's waterPower); above 0: this exponent of the density rim for every type of a soft layer
        //   (cloud.cavity, the crease darkening, went in WOLKEN-KONZEPT F7, 2026-11-29: no light factor that is not scattering.)
        //   cloud.cumuliform.iso       1: the cumuliform is read at the lattice's true vertical scale, so a layer's verticalScale does not stretch the rounded mounds into columns; 0: as the shape volume is read
        //   cloud.cumuliform.footLod    1: the march's sample spacing raises the cumuliform volume's mip level (an octave is dropped only where it is below the footprint); 0: only the smoothing does
        internal const string TuneCumuliform = "cloud.cumuliform", TuneEdgePower = "cloud.edgePower", TuneCumuliformFootLod = "cloud.cumuliform.footLod", TuneCumuliformIso = "cloud.cumuliform.iso", TuneCumuliformDetail = "cloud.cumuliform.detail", TuneNoiseBlend = "cloud.noise.blend", TuneNoiseBlendExp = "cloud.noise.blendExp", TuneNoiseBlendCell = "cloud.noise.blendCell";

        // The same per layer (the layer's name after the prefix): the layer's own value wins over the global key, so a look can be tried on one layer (the cumulus layer) and the low stratiform layers stay as they were.
        internal const string TuneCumuliformLayer = "cloud.cumuliform.layer.", TuneEdgePowerLayer = "cloud.edgePower.layer.";
        private static readonly Dictionary<string, float> CumuliformByName = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> EdgeByName = new Dictionary<string, float>(StringComparer.Ordinal);

        internal static int CumuliformOverrideFor(string layerName)
        {
            float v = Named(CumuliformByName, TuneCumuliformLayer, layerName, -1f, -1f, CumuliformModel.PresetCount);
            return v >= 0f ? (int)Math.Round(v) : CumuliformOverride;
        }

        internal static float EdgePowerOverrideFor(string layerName)
        {
            float v = Named(EdgeByName, TuneEdgePowerLayer, layerName, 0f, 0f, 6f);
            return v > 0f ? v : EdgePowerOverride;
        }

        internal static int CumuliformOverride { get { Refresh(); return (int)cumuliformForce; } }
        internal static float EdgePowerOverride { get { Refresh(); return edgeForce; } }
        internal static bool CumuliformFootLod { get { Refresh(); return cumuliformFoot > 0.5f; } }
        // cloud.cumuliform.detail: the Hurst exponent of the erosion detail volume's octaves (2^(-H k): the cumuliform's cascade continued; 0: the compiled weights, whose finest octave is the heaviest). Read when the
        // volumes are generated (the first frame of a scene), not live.
        // cloud.noise.blend (the layer pass reads it since the compile budget package CLOUDR2 P4: the earlier builds with it crashed the Unity 2019.4 shader compiler at 1190 s and 833 s): 1 hides the tiling of the shape and cumuliform volumes by blending (random offset per lattice cell, variance-preserving, back to a rank: NoiseBlend, the local strain is exactly 1)
        // instead of the untiling displacement, which pulls the pattern (1, the default; 0: the displacement). cloud.noise.blendExp is the exponent of the weights (8), cloud.noise.blendCell the lattice
        // cell in periods (1). The erosion detail keeps its displacement.
        // cloud.light.erosion (CLOUDR2 P3): how many of the first taps of the sun's light march read the density with its erosion detail (2, the default; 0: the shape only). The eroded taps are what
        // makes the lobes shade each other; the tap count is whole.
        internal const string TuneLightErosion = "cloud.light.erosion";
        internal const float LightErosionDefault = 2f;
        internal const float NoiseBlendDefault = 1f;
        internal static float LightErosionTaps { get { float v = Tuning.Get(TuneLightErosion, LightErosionDefault); return float.IsNaN(v) || float.IsInfinity(v) ? LightErosionDefault : (float)Math.Floor(Math.Max(0f, Math.Min(v, 8f))); } }
        internal static bool NoiseBlend { get { return Tuning.Get(TuneNoiseBlend, NoiseBlendDefault) > 0.5f; } }
        internal static float NoiseBlendExp { get { return Clean(Tuning.Get(TuneNoiseBlendExp, 8f), 8f, 1f, 32f); } }
        internal static float NoiseBlendCell { get { return Clean(Tuning.Get(TuneNoiseBlendCell, 1f), 1f, 0.25f, 16f); } }
        // THE CLOUD FIELD (owner 2026-11-19): the types with a cloud form (cfg key form: the cumulus family, altocumulus, stratocumulus, cumulonimbus calvus and the incus tower) are
        // drawn as clouds arranged by the weather map's share and one multi-scale field (CloudField.cs). The map's smoothed texels as the clouds were rejected (owner 2026-11-19:
        // "ICH WILL DIE RAUS HABEN"). The first placement (a lattice of discs: cloud.cells, cellPitch) and the switch cloud.field went with master plan 47.U stage 1 (owner 2026-11-27:
        // no code for one kind of cloud only; the lattice was a test tool since 2026-11-22).
        // cloud.field.wind: the direction of the streets in degrees from east, counter-clockwise, in the map's frame (the class's stretch lengthens the field along it).
        // WOLKEN-KONZEPT N3: cloud.flow 0 reads the field along the global street direction (the forms' axes from the local flow off); the probe's comparison noflow.
        internal const string TuneFlow = "cloud.flow";
        internal static bool FlowOn { get { return Tuning.Get(TuneFlow, 1f) > 0.5f; } }
        // The anchor cells' border half width as a share of a cell (CloudFlow.BorderShare).
        internal const string TuneFlowBorder = "cloud.flowBorder";
        internal static float FlowBorder { get { return Clean(Tuning.Get(TuneFlowBorder, (float)CloudFlow.DefaultBorderShare), (float)CloudFlow.DefaultBorderShare, 0.02f, 0.5f); } }
        // WOLKEN-KONZEPT N2: cloud.flowCarry 0 moves the field by the layer's drift (the wind at the camera) instead of carrying it by the band's wind at each place; the
        // probe's comparison nocarry. cloud.flowCarryFade 1 holds both phases at an even blend (the worst case of the cost: two reads everywhere, always); the probe's carryfade.
        internal const string TuneCarry = "cloud.flowCarry";
        internal static bool CarryOn { get { return Tuning.Get(TuneCarry, 1f) > 0.5f; } }
        internal const string TuneCarryFade = "cloud.flowCarryFade";
        internal static bool CarryFadeForced { get { return Tuning.Get(TuneCarryFade, 0f) > 0.5f; } }
        // A test (PRUEFPROTOKOLL 460): cloud.light.deckOff 1 lights every sample as a single body, the deck read from the map's share off (the light's sbF), to
        // tell whether the angular facets of the dense sky from above follow that share; the probe's nodeck.
        internal const string TuneDeckOff = "cloud.light.deckOff";
        internal static bool DeckFromShareOff { get { return Tuning.Get(TuneDeckOff, 0f) > 0.5f; } }
        internal const string TuneFieldWind = "cloud.field.wind";
        internal static float FieldWindDeg { get { return Clean(Tuning.Get(TuneFieldWind, 0f), 0f, -360f, 360f); } }        // The body of a cloud in the viewer (CloudLayerDef.CellBulge, CellBandM, CellFine): cloud.cellBulge, cloud.cellBand and cloud.cellFine set it on every layer where
        // they are set (below 0, the default: each layer's own). Read every frame (LayerRenderer.Apply and CloudShadowRenderer, _CellE).
        internal const string TuneCellBulge = "cloud.cellBulge", TuneCellBand = "cloud.cellBand", TuneCellFine = "cloud.cellFine";
        internal static float CellBulgeFor(CloudLayerDef layer) { return Layered(TuneCellBulge, layer.CellBulge, 2f); }
        internal static float CellBandFor(CloudLayerDef layer) { return Math.Max(Layered(TuneCellBand, layer.CellBandM, 1000f), 1f); }
        internal static float CellFineFor(CloudLayerDef layer) { return Layered(TuneCellFine, layer.CellFine, 4f); }

        private static float Layered(string key, float own, float max)
        {
            float v = Tuning.Get(key, -1f);
            return float.IsNaN(v) || float.IsInfinity(v) || v < 0f ? own : Math.Min(v, max);
        }

        // The light volume (cloud.lightVolume and its levers, LightVolume.cs) was removed on 2026-11-25 (owner, master plan 44 step 5, PRUEFPROTOKOLL 261): every preset lights
        // the clouds with the full sun march.

        // _CellE of a layer (CloudCells.cginc): x the bulges' reach, y the band in m, z the finer octaves' gain, w unused.
        internal static UnityEngine.Vector4 CellBodyVector(CloudLayerDef layer)
        {
            float bulge = layer == null ? CloudLayerDef.DefaultCellBulge : CellBulgeFor(layer);
            float band = layer == null ? CloudLayerDef.DefaultCellBandM : CellBandFor(layer);
            float fine = layer == null ? CloudLayerDef.DefaultCellFine : CellFineFor(layer);
            return new UnityEngine.Vector4(bulge, band, fine, 0f);
        }
        internal static float CumuliformDetailHurst { get { return Clean(Tuning.Get(TuneCumuliformDetail, 0f), 0f, 0f, 2f); } }
        internal static bool CumuliformIso { get { Refresh(); return cumuliformIso > 0.5f; } }

        // The layer mask of the solo key (cloud.soloLayer): bit n - 1 for a value n from 1 to the largest stack; 0 (every layer) otherwise.
        internal static int SoloMask()
        {
            return SoloMaskOf(Tuning.Get(TuneSoloLayer, 0f));
        }

        internal static int SoloMaskOf(float key)
        {
            if (float.IsNaN(key) || float.IsInfinity(key)) return 0;
            int n = (int)Math.Round(key);
            return n >= 1 && n <= CloudLayerDef.MaxLayers ? 1 << (n - 1) : 0;
        }

        // The extra coverage shift of the layer of that name (0: none).
        internal static float ShiftOf(string layerName)
        {
            return Named(LayerShift, TuneLayerShift, layerName, 0f, -1f, 1f);
        }

        // The type value of the layer at no precipitation (-1: the precipitation itself is the type value).
        internal static float TypeFairOf(string layerName)
        {
            return Named(TypeFairByName, TuneTypeFair, layerName, -1f, -1f, 1f);
        }

        // A constant type value for the layer (-1: none).
        internal static float TypeOverrideOf(string layerName)
        {
            return Named(TypeOverrideByName, TuneTypeOverride, layerName, -1f, -1f, 1f);
        }

        // The low stratiform rule of a layer (WeatherLowStratiformRule): the tuning key where it is set (0 off, 1 on with the cfg's numbers or the defaults), else the layer's own (null: none).
        internal static WeatherLowStratiformRule LowStratiformRuleOf(string layerName, WeatherLowStratiformRule own)
        {
            float k = Named(LowStratiformRuleByName, TuneLowStratiformRule, layerName, -1f, -1f, 1f);
            if (k < 0f) return own;
            if (k < 0.5f) return null;
            return own ?? WeatherLowStratiformRule.Defaults;
        }

        // The probe's forced inputs of the low stratiform rule: a precipitation level and a fog share, 0 to 1, the same everywhere (-1: the field's).
        internal static float LowStratiformPrecipOf(string layerName)
        {
            return Named(LowStratiformPrecipByName, TuneLowStratiformPrecip, layerName, -1f, -1f, 1f);
        }

        internal static float LowStratiformFogOf(string layerName)
        {
            return Named(LowStratiformFogByName, TuneLowStratiformFog, layerName, -1f, -1f, 1f);
        }

        // A constant coverage-map value for the layer everywhere (-1: the field's map).
        internal static float MapOverrideOf(string layerName)
        {
            return Named(MapOverrideByName, TuneMapOverride, layerName, -1f, -1f, 1f);
        }

        // The factors of one layer: the general key times the key of that name (cloud.layerSigmaScale.<name> and the like), 1 by default.
        internal static float SigmaScaleOf(string layerName)
        {
            return SigmaScale * Named(SigmaByName, TuneSigma + ".", layerName, 1f, 0.01f, 100f);
        }

        internal static float SoftnessScaleOf(string layerName)
        {
            return SoftnessScale * Named(SoftnessByName, TuneSoftness + ".", layerName, 1f, 0.01f, 100f);
        }

        internal static float NoiseSizeScaleOf(string layerName)
        {
            return NoiseSizeScale * Named(NoiseSizeByName, TuneNoiseSize + ".", layerName, 1f, 0.01f, 100f);
        }

        // The distance fade for a layer that has none of its own: (near, far) in m from cloud.fadeFarM and cloud.fadeNearShare; false where the key is 0.
        internal static bool FadeFor(out float nearM, out float farM)
        {
            Refresh();
            farM = fadeFar;
            nearM = fadeFar * fadeNearShare;
            return fadeFar > 0f;
        }

        // --- Pure functions (the module and the tests call these) ------------------------------------------------------------------------

        // The fair type a layer's type bytes are made with: the tuning key's (cloud.typeFair.<name>) where it is set (0 to 1), else the layer's own (cfg key fairType, -1: none).
        internal static float FairType(float tuningFair, float layerFair)
        {
            return tuningFair >= 0f ? tuningFair : layerFair;
        }

        // The type value of a layer at a place from the precipitation level there (0 to 1): the override, else the fair-weather curve fair + (1 - fair) p, else p itself.
        // With rain below 1 (E40 B3, the layer's cfg key rainType) the curve ends at that type value at full precipitation instead of the last type: fair + (rain - fair) p, and p itself
        // times rain where there is no fair value.
        internal static float TypeValue(float precipitation, float fair, float overrideValue, float rain = 1f)
        {
            if (overrideValue >= 0f) return overrideValue;
            if (fair >= 0f) return fair + (rain - fair) * precipitation;
            return precipitation * rain;
        }

        // The type bytes of a layer from the precipitation bytes. With no override, no fair value and no rain type the source array itself is returned (no copy, no change).
        internal static byte[] TypeBytes(byte[] precipitation, float fair, float overrideValue, ref byte[] scratch, float rain = 1f)
        {
            if (fair < 0f && overrideValue < 0f && rain >= 1f) return precipitation;
            if (scratch == null || scratch.Length != precipitation.Length) scratch = new byte[precipitation.Length];
            for (int i = 0; i < precipitation.Length; i++)
            {
                float v = TypeValue(precipitation[i] / 255f, fair, overrideValue, rain);
                scratch[i] = (byte)Math.Min(255.0, Math.Max(0.0, Math.Round(v * 255.0, MidpointRounding.ToEven)));
            }
            return scratch;
        }

        // The share (0 to 1) of the mid-level sheet in a texel (E40 L2 D1): how much more cloud the generator makes at the sheet's height than at the fair-weather type's height (map values
        // 0 to 1), smoothly from `from` (none) to `full` (all). A sheet shows where the air aloft is moist and the low air is not: the low cumulus is what the low map says.
        internal static float AltoShare(float mid, float low, float from, float full)
        {
            float d = mid - low;
            if (!(full > from)) return d >= from ? 1f : 0f;
            float x = (d - from) / (full - from);
            x = x <= 0f ? 0f : x >= 1f ? 1f : x;
            return x * x * (3f - 2f * x);
        }

        // The type bytes of a layer with the mid-level sheet's rule applied: where the generator makes the sheet (AltoShare of the maps at the sheet's and at the low type's height) and
        // it does not rain (the share goes out by the precipitation from 0 to 0.4: a rain cloud hides the sheet), the type value runs from the type bytes' value to `alto`. mid, low:
        // the layer maps at those heights as bytes. alto < 0, or a map that is missing or of another size: the type bytes themselves (no copy). The source arrays are not changed.
        internal static byte[] ApplyAlto(byte[] type, byte[] precipitation, byte[] mid, byte[] low, float alto, float from, float full, ref byte[] scratch)
        {
            if (alto < 0f || type == null || precipitation == null || mid == null || low == null
                || mid.Length != type.Length || low.Length != type.Length || precipitation.Length != type.Length) return type;
            if (scratch == null || scratch.Length != type.Length) scratch = new byte[type.Length];
            for (int i = 0; i < type.Length; i++)
            {
                float rain = precipitation[i] / 255f / 0.4f;
                rain = rain >= 1f ? 1f : rain;
                float share = AltoShare(mid[i] / 255f, low[i] / 255f, from, full) * (1f - rain * rain * (3f - 2f * rain));
                float v = type[i] / 255f + (alto - type[i] / 255f) * share;
                scratch[i] = (byte)Math.Min(255.0, Math.Max(0.0, Math.Round(v * 255.0, MidpointRounding.ToEven)));
            }
            return scratch;
        }

        // The factor k with 1 - prod(1 - k m_l) = cover for the layer values m (0 to 1) of one texel, by bisection; 1 where the union is already at or under the cover, 0 where
        // the cover is 0.
        internal static float CombineFactor(float[] m, int count, float cover)
        {
            if (cover <= 0f) return 0f;
            if (Union(m, count, 1f) <= cover) return 1f;
            float lo = 0f, hi = 1f;
            // 12 halvings: the factor to 0.0003, far under the byte of the map it scales (E40 F1: the combination runs on every map round)
            for (int i = 0; i < 12; i++)
            {
                float mid = 0.5f * (lo + hi);
                if (Union(m, count, mid) < cover) lo = mid;
                else hi = mid;
            }
            return 0.5f * (lo + hi);
        }

        private static float Union(float[] m, int count, float k)
        {
            double keep = 1.0;
            for (int i = 0; i < count; i++) keep *= 1.0 - Math.Min(1.0, k * m[i]);
            return (float)(1.0 - keep);
        }

        // The layers' maps of one round brought to the field (E40 F1): every layer map the generator makes carries about the whole cover of the field, so the four together close the sky
        // twice over (the union of the 24 maps of the type-mix audit: 0.75 visible against the field's 0.40). CombineCover scales them so that their union is the field's cover, and a
        // low stratiform weather layer that has a rain floor is lifted to it again where it rains (rain falls from a cloud, whatever share of the cover the layer took). rules: the rule of each layer or
        // null; level: the precipitation level map (null: no floors). weight 0 changes nothing.
        internal static void MeetTheField(byte[][] layers, int count, byte[] shared, float weight, WeatherLowStratiformRule[] rules, float[] level)
        {
            MeetTheFieldRange(layers, count, shared, weight, rules, level, 0, shared.Length);
        }

        // The same for the texels from to to - 1 (the module does a round's combination in slices over several frames: the whole map costs 100 ms).
        internal static void MeetTheFieldRange(byte[][] layers, int count, byte[] shared, float weight, WeatherLowStratiformRule[] rules, float[] level, int from, int to)
        {
            if (weight <= 0f) return;
            CombineCoverRange(layers, count, shared, weight, from, to);
            if (rules == null || level == null) return;
            for (int l = 0; l < count; l++)
                if (rules[l] != null) rules[l].RaiseToFloor(layers[l], level, from, to);
        }

        // Scales the layers' coverage bytes in place so that the union of their maps (independent layers overlap at random) meets the shared coverage byte of each texel,
        // by weight (0: unchanged, 1: the full factor). Layers is [layer][texel].
        internal static void CombineCover(byte[][] layers, int count, byte[] shared, float weight)
        {
            if (shared == null) return;
            CombineCoverRange(layers, count, shared, weight, 0, shared.Length);
        }

        internal static void CombineCoverRange(byte[][] layers, int count, byte[] shared, float weight, int from, int to)
        {
            if (weight <= 0f || layers == null || count <= 0) return;
            var m = new float[count];
            for (int t = Math.Max(0, from); t < to; t++)
            {
                bool any = false;
                for (int l = 0; l < count; l++)
                {
                    m[l] = layers[l][t] / 255f;
                    any |= m[l] > 0f;
                }
                if (!any) continue;
                float k = CombineFactor(m, count, shared[t] / 255f);
                float scale = 1f + weight * (k - 1f);
                if (scale == 1f) continue;
                for (int l = 0; l < count; l++)
                    layers[l][t] = (byte)Math.Min(255.0, Math.Max(0.0, Math.Round(m[l] * scale * 255.0, MidpointRounding.ToEven)));
            }
        }
    }
}
