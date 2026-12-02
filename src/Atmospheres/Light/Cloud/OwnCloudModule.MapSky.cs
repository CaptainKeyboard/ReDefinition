using System;
using ReDefinition.Core;

namespace ReDefinition.Atmospheres
{
    // The sky drawn from the weather map. Where a round has no weather data the layers take the layer maps of today's chain until the next round. Once per map round the package B
    // maps are fetched and cut into the layers' parts (MapSkyRegions.Plan); each layer the map drives then takes its cover and type from them instead of today's chain (the meso stage's cover pattern follows, its types do not;
    // no combination with the field's cover), and the next height build puts the convective base into the cumuliform and tall layers' root offsets.
    internal sealed partial class OwnCloudModule
    {
        // The maps of a round, in this order (MapSkyKinds); a map the field cannot give yet ends the round's map sky (today's chain draws until the next round).
        private static readonly WeatherMapKind[] MapSkyKinds =
        {
            WeatherMapKind.ConvectiveAmount, WeatherMapKind.StratiformAmount, WeatherMapKind.LowStratiformAmount, WeatherMapKind.ConvectiveBase, WeatherMapKind.ConvectiveTop,
            WeatherMapKind.StableShare, WeatherMapKind.LevelLow, WeatherMapKind.LevelMid, WeatherMapKind.LevelHigh, WeatherMapKind.CellReach,
            WeatherMapKind.MidSheetKind, WeatherMapKind.HighSheetKind
        };

        private readonly WeatherMap[] mapSkyMaps = new WeatherMap[12];
        // item 9 step 4.2: the towers' share, their stage and the systems' weight (GeneratorField.GetTowerMaps)
        private readonly WeatherMap[] mapSkyTowerMaps = new WeatherMap[4];
        private readonly MapSkyRegions.Inputs mapSkyInputs = new MapSkyRegions.Inputs();
        private MapSkyRegions.Parts mapSkyParts;
        // Whether this round draws the map sky (decided at its fog step), and the parts' time.
        private bool mapSkyRound;
        private double mapSkyUt = double.NaN;
        private readonly byte[][] mapSkyCover = new byte[CloudLayerDef.MaxLayers][], mapSkyType = new byte[CloudLayerDef.MaxLayers][], mapSkyFogCover = new byte[CloudLayerDef.MaxLayers][],
            mapSkyFogType = new byte[CloudLayerDef.MaxLayers][];
        private readonly WeatherMap[] mapSkyCoverMaps = new WeatherMap[CloudLayerDef.MaxLayers];
        // The last parts and their layers' root offsets for the height build (null: today's heights).
        private volatile MapSkyRegions.Parts mapSkyPartsForHeights;
        private string mapSkyState;
        // Whether the last height build began with the map sky's bases (BuildHeights builds again when that changes), and whether the last APPLIED one had them.
        private bool heightsHadMapSky, heightsBuildingMapSky, heightsAppliedMapSky;

        // The proof of what the pass drew (pass.json "mapSky", the probe's row T09.pin.<label>.map_sky): the number of finished map rounds that published the map sky, and the
        // last finished round's state: -1 today's chain, 1 the sky from the weather map (until 2026-11-25 the rules' number, stratiform rule x 10 + depth rule; master plan 45).
        internal int MapSkyRounds { get; private set; }
        private int lastRoundMapSky = -1;
        internal int LastRoundMapSky { get { return lastRoundMapSky; } private set { lastRoundMapSky = value; } }

        // The state the pass asks for, in the form of LastRoundMapSky: the sky from the weather map.
        internal const int MapSkyWanted = 1;

        // N3 (WOLKEN-KONZEPT, the forms' orientation from the local flow): the flow maps of a round, in CloudFlow.Build's order; the texture keeps the last round's flow until
        // the field has the maps (the first rounds after a body change: the global street direction).
        private static readonly WeatherMapKind[] FlowKinds =
        {
            WeatherMapKind.FlowLowEast, WeatherMapKind.FlowLowNorth, WeatherMapKind.FlowHighEast, WeatherMapKind.FlowHighNorth,
            WeatherMapKind.DeformationLow, WeatherMapKind.DeformationAxisLow, WeatherMapKind.DeformationHigh, WeatherMapKind.DeformationAxisHigh
        };

        private readonly WeatherMap[] flowMaps = new WeatherMap[8];
        // Two buffers: the round (on the map round's worker thread) builds one while the main thread may still upload the other; the texture is made and written on the
        // main thread only (ApplyFlow; a Texture2D touched from the worker crashed Unity, PRUEFPROTOKOLL 454).
        private readonly float[][] flowBuffers = new float[2][];
        // N2 (WOLKEN-KONZEPT, the clouds carried by the local flow): the band winds of the same round (CloudFlow.BuildWind), written before flowPending and taken with it.
        private readonly float[][] windBuffers = new float[2][];
        private volatile float[] windPending;
        private int flowNext;
        private volatile float[] flowPending;
        private string flowState;

        // Main thread: uploads the flow the last round built.
        private void ApplyFlow()
        {
            float[] data = flowPending;
            if (data == null) return;
            flowPending = null;
            float[] wind = windPending;
            windPending = null;
            CloudFieldGpu.SetFlow(data, wind);
        }

        private void FetchFlow(CelestialBody b, IWeatherField field, double ut)
        {
            string why = null;
            for (int k = 0; why == null && k < FlowKinds.Length; k++)
            {
                WeatherMap m = flowMaps[k] ?? (flowMaps[k] = new WeatherMap());
                if (!field.GetMap(b.flightGlobalsIndex, FlowKinds[k], ut, m) || m.Width != CloudFlow.Width || m.Height != CloudFlow.Height) why = "the field has no " + FlowKinds[k] + " map yet";
            }
            if (why != null)
            {
                if (flowState != why) AtmospheresLog.Say("own clouds: the forms' flow waits (" + why + ")");
                flowState = why;
                return;
            }
            int slot = flowNext;
            flowNext ^= 1;
            flowBuffers[slot] = CloudFlow.Build(flowMaps[0].Values, flowMaps[1].Values, flowMaps[2].Values, flowMaps[3].Values, flowMaps[4].Values, flowMaps[5].Values,
                flowMaps[6].Values, flowMaps[7].Values, flowBuffers[slot]);
            windBuffers[slot] = CloudFlow.BuildWind(flowMaps[0].Values, flowMaps[1].Values, flowMaps[2].Values, flowMaps[3].Values, windBuffers[slot]);
            windPending = windBuffers[slot];
            flowPending = flowBuffers[slot];
            if (flowState != "on") AtmospheresLog.Say("own clouds: the forms' flow is on (" + b.bodyName + ")");
            flowState = "on";
        }

        private void MapSkyRoundEnded()
        {
            LastRoundMapSky = mapSkyRound && mapSkyParts != null ? MapSkyWanted : -1;
            if (LastRoundMapSky >= 0) MapSkyRounds++;
        }

        // Whether the last map round and the applied heights are those the pass asks for (why: the first that is not).
        internal bool MapSkySettled(out string why)
        {
            why = null;
            int wanted = MapSkyWanted;
            if (LastRoundMapSky != wanted) why = "the last map round drew sky state " + LastRoundMapSky + ", the pass asks for " + wanted + " (-1: today's chain; 1: the sky from the weather map)";
            else if (heightsAppliedMapSky != (wanted >= 0)) why = "the applied height maps were built " + (heightsAppliedMapSky ? "with" : "without") + " the map's bases";
            return why == null;
        }

        private string MapSkyJson()
        {
            return ",\n \"mapSky\": {\"wanted\": " + MapSkyWanted + ", \"lastRound\": " + LastRoundMapSky + ", \"rounds\": " + MapSkyRounds + ", \"heightsWithBases\": "
                   + (heightsAppliedMapSky ? "true" : "false") + ", \"partsUt\": " + (double.IsNaN(mapSkyUt) ? "null" : mapSkyUt.ToString("R", System.Globalization.CultureInfo.InvariantCulture)) + "}";
        }

        // The round's map sky: the maps and the parts. Called at the round's fog step, after the coverage and the precipitation level were fetched.
        private void FetchMapSky(CelestialBody b, IWeatherField field, double ut)
        {
            mapSkyRound = false;
            if (!fetchHaveShared || !fetchHaveType) return;
            GeneratorField gf = GeneratorModule.Current;
            GeneratorState gs = gf != null ? gf.StateOf(b.flightGlobalsIndex) : null;
            string why = null;
            if (gs == null || gs.Broken) why = "no generator state for " + b.bodyName;
            for (int k = 0; why == null && k < MapSkyKinds.Length; k++)
            {
                WeatherMap m = mapSkyMaps[k] ?? (mapSkyMaps[k] = new WeatherMap());
                if (!field.GetMap(b.flightGlobalsIndex, MapSkyKinds[k], ut, m) || m.Width != MapWidth || m.Height != MapHeight) why = "the field has no " + MapSkyKinds[k] + " map yet";
            }
            if (why != null)
            {
                if (mapSkyState != why) AtmospheresLog.Say("own clouds: the sky from the weather map waits (" + why + "); today's maps draw meanwhile");
                mapSkyState = why;
                return;
            }
            MapSkyRegions.Inputs m0 = mapSkyInputs;
            m0.Width = MapWidth;
            m0.Height = MapHeight;
            m0.Cover = coverageMap.Values;
            m0.Cumuliform = mapSkyMaps[0].Values;
            m0.Stratiform = mapSkyMaps[1].Values;
            m0.LowStratiform = mapSkyMaps[2].Values;
            m0.BaseShare = mapSkyMaps[3].Values;
            m0.TopShare = mapSkyMaps[4].Values;
            m0.StableShare = mapSkyMaps[5].Values;
            m0.LevelLow = mapSkyMaps[6].Values;
            m0.LevelMid = mapSkyMaps[7].Values;
            m0.LevelHigh = mapSkyMaps[8].Values;
            m0.Reach = mapSkyMaps[9].Values;
            m0.MidSheetKind = mapSkyMaps[10].Values;
            m0.HighSheetKind = mapSkyMaps[11].Values;
            m0.PrecipLevel = typeMap.Values;
            // item 9 step 4.2: the systems' towers (null where the field has none yet: the cells' tall share alone, as before)
            for (int k = 0; k < mapSkyTowerMaps.Length; k++) if (mapSkyTowerMaps[k] == null) mapSkyTowerMaps[k] = new WeatherMap();
            bool towers = gf.GetTowerMaps(b.flightGlobalsIndex, ut, mapSkyTowerMaps[0], mapSkyTowerMaps[1], mapSkyTowerMaps[2], mapSkyTowerMaps[3])
                          && mapSkyTowerMaps[0].Width == MapWidth && mapSkyTowerMaps[0].Height == MapHeight;
            m0.TowerShare = towers ? mapSkyTowerMaps[0].Values : null;
            m0.TowerStage = towers ? mapSkyTowerMaps[1].Values : null;
            m0.SystemWeight = towers ? mapSkyTowerMaps[2].Values : null;
            // item 9 step 4.2b: their shields
            m0.ShieldShare = towers && mapSkyTowerMaps[3].Width == MapWidth && mapSkyTowerMaps[3].Height == MapHeight ? mapSkyTowerMaps[3].Values : null;
            m0.TropopauseM = gs.Parameters.TropopauseM;
            m0.Ut = ut;
            CloudLayerDef cumuliform = null, tall = null;
            for (int l = 0; l < stack.LayerCount; l++)
            {
                WeatherMapSky.Role role = WeatherMapSky.RoleOf(stack.LayerAt(l));
                if (role == WeatherMapSky.Role.Cumuliform && cumuliform == null) cumuliform = stack.LayerAt(l);
                if (role == WeatherMapSky.Role.Tall && tall == null) tall = stack.LayerAt(l);
            }
            // A new Parts each round: the height build of the last round may still read the one before on its worker.
            mapSkyParts = MapSkyRegions.Plan(m0, cumuliform, tall);
            mapSkyPartsForHeights = mapSkyParts;
            mapSkyUt = ut;
            mapSkyRound = true;
            const string state = "on";
            if (mapSkyState != state) AtmospheresLog.Say("own clouds: the sky from the weather map " + state + " at ut " + ut.ToString("0"));
            mapSkyState = state;
        }

        // A layer of a map-sky round: its cover and type from the parts (the low stratiform layer keeps today's fog part). False where the map does not drive the layer (it keeps today's chain).
        private bool MapSkyLayer(int l, CloudLayerDef def, WeatherLowStratiformRule lowStratiformRule, byte[] rawCover, byte[] todayType, ref byte[] cover, ref byte[] typeBytes, ref WeatherMap coverSource)
        {
            if (!mapSkyRound || mapSkyParts == null) return false;
            WeatherMapSky.Role role = WeatherMapSky.RoleOf(def);
            if (role == WeatherMapSky.Role.None) return false;
            // The tall layer with the cell list: each cell painted as one tower (AnvilMap.PaintCells), not the map's single tower texel; the map's tall share comes from the same cells.
            if (role == WeatherMapSky.Role.Tall && cellLayerNow[l]) return false;
            int n = MapWidth * MapHeight;
            byte[] c = mapSkyCover[l] ?? (mapSkyCover[l] = new byte[n]);
            byte[] t = mapSkyType[l] ?? (mapSkyType[l] = new byte[n]);
            byte[] fogC = null, fogT = null;
            if (role == WeatherMapSky.Role.LowStratiform && lowStratiformRule != null && rawCover != null)
            {
                fogC = mapSkyFogCover[l] ?? (mapSkyFogCover[l] = new byte[n]);
                fogT = mapSkyFogType[l] ?? (mapSkyFogType[l] = new byte[n]);
                // The low stratiform rule's FOG part alone (the dew-point spread and the wind). Its rain part is not asked (the level handed is 0, unless the probe forces one):
                // until 2026-11-28 the rule drew a sheet, with a floor, wherever the field's precipitation fell, because the field rained from columns without a low
                // cloud (a skirt of drizzle under thin cloud, on half the planet): the cloud followed the rain. Now the rain follows the cloud at the source (the generator's
                // round 7: rain only from a column the lift has saturated, and it saturates the low level where it falls), so the low sheet under rain is the map sky's own
                // (MapSkyRegions: the saturated low level) and nothing is forced here (the owner: it rains only under rain clouds; clouds are like clouds).
                float forcedLevel = CloudLookTuning.LowStratiformPrecipOf(def.Name);
                lowStratiformRule.Apply(rawCover, typeMap.Values, fogSpreadK, fogWind, fogC, fogT, forcedLevel >= 0f ? forcedLevel : 0f, CloudLookTuning.LowStratiformFogOf(def.Name), fogWeight);
                float lowStratiformRain = def.RainType;
                if (lowStratiformRain < 1f)
                    for (int i = 0; i < n; i++) fogT[i] = (byte)Math.Round(fogT[i] * lowStratiformRain);
            }
            if (!MapSkyRegions.Layer(def, role, mapSkyParts, todayType, fogC, fogT, c, t)) return false;
            WeatherMap cm = mapSkyCoverMaps[l] ?? (mapSkyCoverMaps[l] = new WeatherMap());
            cm.Resize(MapWidth, MapHeight);
            for (int i = 0; i < n; i++) cm.Values[i] = c[i] / 255f;
            cover = c;
            typeBytes = t;
            coverSource = cm;
            return true;
        }

        // The height build's root offsets of a layer from the last map-sky parts (null: the layer keeps today's heights), and the range they are encoded in.
        // l: the layer's index in the stack (the low stratiform layer's type map of the round is read from it).
        internal float[] MapSkyRoots(int l, CloudLayerDef def, out float rangeM)
        {
            rangeM = 0f;
            MapSkyRegions.Parts p = mapSkyPartsForHeights;
            if (p == null || def == null) return null;
            WeatherMapSky.Role role = WeatherMapSky.RoleOf(def);
            // The low stratiform layer follows the field's base too (owner 2026-11-23, MapSkyRegions.LowStratiformRoots).
            if (role == WeatherMapSky.Role.LowStratiform)
            {
                rangeM = MapSkyRegions.LowStratiformRootRangeM(def);
                byte[] lowStratiformType = l >= 0 && l < mapSkyType.Length ? mapSkyType[l] : null;
                // A forced type (cloud.typeOverride.<name>, the probe's tool) is the type of every texel for the lift too: the layer then draws that type, and its base must be that
                // type's (forced fog was drawn at the field's base, not on the ground: PRUEFPROTOKOLL 234).
                float forcedType = CloudLookTuning.TypeOverrideOf(def.Name);
                if (forcedType >= 0f)
                {
                    byte forced = (byte)Math.Min(255.0, Math.Round(forcedType * 255.0, MidpointRounding.ToEven));
                    lowStratiformType = new byte[p.N];
                    for (int i = 0; i < p.N; i++) lowStratiformType[i] = forced;
                }
                return MapSkyRegions.LowStratiformRoots(def, p, lowStratiformType);
            }
            if (role != WeatherMapSky.Role.Cumuliform && role != WeatherMapSky.Role.Tall) return null;
            rangeM = MapSkyRegions.RootRangeM(def);
            return MapSkyRegions.Roots(def, p);
        }

        // The pinned capture's map patches: the field's cover, cumuliform and stratiform amounts and the base, top and cells' reach as bytes (0..1 of their range) into the dump folder.
        private void WriteMapSkyDump(string dir)
        {
            // Only the published parts and the map copies they hold: the fetch buffers may be refilled by a round in flight.
            MapSkyRegions.Parts p = mapSkyParts;
            if (p == null) return;
            try
            {
                if (p.MapCover != null) WriteScaled(dir, "wms-cover.u8", p.MapCover, 1f);
                if (p.MapCumuliform != null) WriteScaled(dir, "wms-ConvectiveAmount.u8", p.MapCumuliform, 1f);
                if (p.MapStratiform != null) WriteScaled(dir, "wms-StratiformAmount.u8", p.MapStratiform, 1f);
                if (p.MapBase != null) WriteScaled(dir, "wms-ConvectiveBase.u8", p.MapBase, 1f);
                if (p.MapTop != null) WriteScaled(dir, "wms-ConvectiveTop.u8", p.MapTop, 1f);
                if (p.MapReach != null) WriteScaled(dir, "wms-CellReach.u8", p.MapReach, 1f);
                {
                    WriteScaled(dir, "wms-part-rising.u8", p.Rising, 1f);
                    WriteScaled(dir, "wms-part-tall.u8", p.Tall, 1f);
                    WriteScaled(dir, "wms-part-sc.u8", p.Sc, 1f);
                    WriteScaled(dir, "wms-part-ac.u8", p.Ac, 1f);
                    WriteScaled(dir, "wms-part-low.u8", p.Low, 1f);
                    WriteScaled(dir, "wms-part-high.u8", p.High, 1f);
                    WriteScaled(dir, "wms-part-depth.u8", p.DepthM, 1f / 12000f);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "wms.json"), "{\"ut\": " + p.Ut.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                        + ", \"tropopauseM\": "
                        + p.TropopauseM.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ", \"depthScaleM\": 12000, \"lastRound\": " + LastRoundMapSky
                        + ", \"rounds\": " + MapSkyRounds + "}\n");
                }
            }
            catch (Exception e)
            {
                AtmospheresLog.Say("own clouds: the map sky dump failed: " + e.Message);
            }
        }

        private static void WriteScaled(string dir, string name, float[] values, float scale)
        {
            var bytes = new byte[values.Length];
            for (int i = 0; i < values.Length; i++) bytes[i] = (byte)Math.Min(255.0, Math.Max(0.0, Math.Round(values[i] * scale * 255.0)));
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, name), bytes);
        }
    }
}
