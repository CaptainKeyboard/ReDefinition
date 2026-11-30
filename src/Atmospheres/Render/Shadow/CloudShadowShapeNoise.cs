using System;

namespace ReDefinition.Atmospheres
{
    // The shape noise in the cloud shadow (E40, FL-FIX). The layer pass moves each layer's coverage threshold by the shape volume (CloudShapeModel.Share, the shader's
    // NoiseShare); a shadow that reads the map alone keeps the map's closed shape under a cell field the picture has broken into cells (the cumulus layer of the shipped
    // cfg, noise amount 1 at 500 m). With this switch on the shadow reads the same share: the shape noise alone, the way the pass's own light march reads it (no erosion:
    // gNoiseLod), from the same volume, scale, offsets and drift (LayerNoise), so that the shader's twin (ReDefinitionAtmospheresCloudShadow.shader includes
    // ReDefinitionAtmospheresNoise.cginc and calls NoiseShareNear) and this class are one definition. The types' height-shaped threshold (the LIFT of the cfg), the types'
    // cumuliform volumes (with the pass's blend), their edgePower exponents and their shapeSmoothing (the volume's mip) are read as the pass reads them. Not mirrored: the flow map of a body
    // that has one, and the height maps' ragged boundary (HeightDensity resolves the type's local base and top as before).
    //
    // The switch is the tuning key shadow.shapeNoise (OwnCloudOptions.ShadowShapeNoise): 1 reads the noise, 0 the map alone (the shadow before E40 FL-FIX).
    internal sealed class CloudShadowShapeNoise
    {
        internal const string TuneKey = "shadow.shapeNoise";
        // The compiled default of the switch: on, because the shader and this class agree with the pass's cell field within the old tolerance (tests CloudShadowShapeNoiseTests and
        // the player series e40-ff).
        internal const bool Default = true;

        private readonly NoiseLayerParams[] layerParams = new NoiseLayerParams[CloudLayerDef.MaxLayers];
        // The rotation from the world frame to the map frame (row-major, 3 x 3); the noise lattice is fixed in the world frame, the CPU readers work in the map frame.
        private readonly double[] worldToMap = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
        private NoiseVolumeSet volumes;
        private int layers;
        // CLOUD FIELD: the field's channels (CloudField.Build; null: not built yet, the types with a form read the map's threshold until it is), its size, and the street direction of
        // this frame (CloudLookTuning.FieldWindDeg), as the shader's _CloudField and _FieldP have them.
        private float[] field;   // the living field's first array (null: none yet); fieldLiving the whole (WOLKEN-KONZEPT F4)
        private CloudField.Living fieldLiving;
        private double fieldCos = 1.0, fieldSin;

        // The radius of each layer's middle in m (the field's map place in metres: the shaders' _PlanetR + half of inner + outer).
        private readonly double[] layerRm = new double[CloudLayerDef.MaxLayers];

        // Whether the readers have a shape to give: the shape noise (the switch is on and the volume is ready) or the cloud field. The field does not wait for the noise: the
        // shaders place a form type's clouds by it whether or not the shape noise is bound (their noise amount is then 0), and so does this twin.
        internal bool Active { get { return volumes != null || pending || field != null; } }

        // Whether the shape noise itself is read (the switch is on and the volumes are ready).
        internal bool NoiseReady { get { return volumes != null; } }

        // The switch is on and the layer pass has a noise, but its volumes are not ready (the first frames): the shaders then carry the layers' noise amount and the types'
        // lift already (the cloud shadow's _CsNoiseD and _CsParams2.z follow the switch and the noise object) while every noise read falls back to the plain threshold
        // (_NoiseP.x is 0). The readers do the same.
        private bool pending;

        // Takes the numbers of this frame from the layer pass's noise: the parameters of each layer (scale, offset, drift, seed), the volume, and the frame's rotation. on: the switch.
        // living: the living cloud field at the life clock (CloudFieldGpu.Field; its arrays null until the field is built).
        internal void Update(LayerNoise noise, ICloudLayerSource source, float[] worldToMapRows, bool on, CloudField.Living living)
        {
            SetField(living, CloudLookTuning.FieldWindDeg);
            layers = source == null ? 0 : Math.Min(source.LayerCount, CloudLayerDef.MaxLayers);
            for (int l = 0; l < layers; l++)
            {
                CloudLayerDef layer = source.LayerAt(l);
                layerRm[l] = source.BodyRadiusM + 0.5 * (layer.InnerAltitudeM + layer.OuterAltitudeM);
            }
            if (!on || noise == null || source == null || !noise.Switches.Enabled || !noise.Ready || noise.ShapeVolumes == null || worldToMapRows == null || worldToMapRows.Length < 9)
            {
                volumes = null;
                pending = on && noise != null && source != null;
                return;
            }
            pending = false;
            volumes = noise.ShapeVolumes;
            for (int i = 0; i < 9; i++) worldToMap[i] = worldToMapRows[i];
            for (int l = 0; l < layers; l++) layerParams[l] = noise.LayerParams(l, source.LayerAt(l).EffectiveNoiseScaleM, layerRm[l]);
        }

        // A given set for the tests and the player's scene: the parameters of a layer and the rotation (rows of the world-to-map matrix). A null set: no shape noise (the layers'
        // radii are still taken from the parameters).
        internal void Set(NoiseVolumeSet set, NoiseLayerParams[] parameters, double[] worldToMapRows)
        {
            volumes = set;
            pending = false;
            layers = parameters == null ? 0 : Math.Min(parameters.Length, CloudLayerDef.MaxLayers);
            for (int l = 0; l < layers; l++)
            {
                layerParams[l] = parameters[l];
                layerRm[l] = parameters[l].ReferenceRadiusM;
            }
            if (worldToMapRows != null) Array.Copy(worldToMapRows, worldToMap, 9);
        }

        // The living cloud field for the types with a form (its arrays null: none), and the street direction in degrees from east.
        internal void SetField(CloudField.Living living, double windDeg)
        {
            bool ok = living.F1 != null && living.F2 != null && living.N > 0 && living.F1.Length >= living.N * living.N * 4 && living.F2.Length >= living.N * living.N * 4;
            field = ok ? living.F1 : null;
            fieldLiving = living;
            double a = windDeg * Math.PI / 180.0;
            fieldCos = Math.Cos(a);
            fieldSin = Math.Sin(a);
        }

        // The coverage share of the layer at a place (x, y, z: planet-centred, map frame, metres) for the map value cov: the map moved by the shape noise through the soft edge.
        // Below 0: not given (the switch is off, the layer has no noise, or the volume is not ready), the caller uses the plain threshold.
        internal double Share(int layerIndex, CloudLayerDef layer, double x, double y, double z, double cov)
        {
            return Share(layerIndex, layer, x, y, z, cov, null, 0.0);
        }

        // The same for a type value of the layer's type table (CLOUDR1: the type's cumuliform preset and density exponent; a null table: the layer's, no cumuliform).
        internal double Share(int layerIndex, CloudLayerDef layer, double x, double y, double z, double cov, LayerTypeTable table, double typeValue)
        {
            return Share(layerIndex, layer, x, y, z, cov, table, typeValue, double.NaN);
        }

        // The same at a height of the layer (layerShare, 0 to 1 over the layer's thickness): the type's LIFT lowers the map there as the pass does (cov -= lift x the layer's headroom, after
        // the clear-sky rule), with or without noise in the layer; NaN: no height given, no lift (a null table has none either).
        internal double Share(int layerIndex, CloudLayerDef layer, double x, double y, double z, double cov, LayerTypeTable table, double typeValue, double layerShare)
        {
            return Share(layerIndex, layer, x, y, z, cov, table, typeValue, layerShare, double.NaN, double.NaN);
        }

        // The same with the type's LOCAL base and top at the place (shares of the layer, after the height maps: LayerGeometry.LocalBaseTop, as the shader's TypeSlab has them); NaN: the
        // type table's own. A type with a form takes its body's height and the point's height in it from them, as the shader does.
        internal double Share(int layerIndex, CloudLayerDef layer, double x, double y, double z, double cov, LayerTypeTable table, double typeValue, double layerShare, double localBase,
                              double localTop)
        {
            if (layerIndex < 0 || layerIndex >= layers) return -1.0;
            // The three states of the shaders. The noise read (volumes ready). Pending (the switch on, the volumes not ready): the layers' noise amount and the types' lift
            // as with the noise, every noise read the plain threshold. Off (the switch off, no noise): the noise amount 0 and no lift (_CsNoiseD, _CsParams2.z). In all
            // three the field places a form type's clouds; off, every other type reads the map's plain threshold (-1: the caller's).
            bool noiseRead = volumes != null, noiseOn = noiseRead || pending;
            if (!noiseOn && field == null) return -1.0;
            double layerAmount = noiseOn ? layer.EffectiveNoiseAmount : 0.0;
            // Master plan 43: the type's extra noise amount b at this height (channel b of the pass's profile; 0 without a height or a table); the erosion gain g has no erosion here.
            double typeH = table == null || double.IsNaN(layerShare) ? double.NaN : table.TypeHeightOf(typeValue, layerShare);
            double extra = double.IsNaN(typeH) ? 0.0 : table.NoiseAmountOf(typeValue, typeH);
            double amount = layerAmount * (1.0 + extra);
            double lift = !noiseOn || table == null || double.IsNaN(layerShare) ? 0.0 : table.LiftOf(typeValue, layerShare);
            // The map value after the clear-sky rule.
            double covMap = layer.ClearSkyMap(cov);
            CloudCells.CellRead read = default(CloudCells.CellRead);
            // CLOUD FIELD: a type with a form stands where the field puts it, as the layer pass and the cloud shadow's shader draw it (CloudField.Cloud, the twin of the shader's
            // FieldCloud). It needs the type and the height at the point; a caller without them, and the frames before the field is built, read the map's threshold below.
            int formType = 0;
            float[] form = field != null && table != null && !double.IsNaN(layerShare) ? table.FormAtTypeValue(typeValue, out formType) : null;
            // A SHEET (WOLKEN-KONZEPT F5): the field places the sheet and raises the map value of the map path below from the threshold at its outline to the full map inside.
            bool sheetPath = false;
            if (form != null)
            {
                // The shaders' coverage bound, asked before the field is read: where even the noise's highest value cannot lift the map above the threshold there is no cloud
                // (the cloud shadow shader's noiseBound with the layer's largest extra noise amount; without it the field's lowest ranks kept a body's rim at a share of 0).
                if (covMap + layer.EffectiveCoverage - 1.0 + 0.5 * Math.Abs(layerAmount) * (1.0 + table.MaxNoiseAmount) + 0.5 * Math.Max(layer.EffectiveEdgeSoftness, 1e-4f) <= 0.0)
                    return 0.0;
                double b, tp;
                table.InterpolatedHeights(typeValue, out b, out tp);
                if (!double.IsNaN(localBase) && !double.IsNaN(localTop))
                {
                    b = localBase;
                    tp = localTop;
                }
                if (layerShare < b || layerShare > tp || !(tp > b)) return 0.0;
                double r = Math.Sqrt(x * x + y * y + z * z);
                if (r > 0.0)
                {
                    double latDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, z / r))) * (180.0 / Math.PI);
                    double lonDeg = Math.Atan2(y, x) * (180.0 / Math.PI);
                    double u = (lonDeg - layer.MapShiftDeg + 180.0) / 360.0, v = (90.0 - latDeg) / 180.0;
                    // the clouds travel with their layer's wind (WOLKEN-KONZEPT F3): the sun at the vessel is dimmed by the cloud the picture shows there
                    double driftE, driftN;
                    CloudFieldDrift.Of(layerIndex, out driftE, out driftN);
                    // the form's axis from the local flow (WOLKEN-KONZEPT N3), as the shaders read it
                    double flowX = double.NaN, flowY = 0.0;
                    float[] flow = CloudFlow.Current;
                    if (flow != null && CloudLookTuning.FlowOn) CloudFlow.Sample(flow, u, v, CloudField.BandOf(form), out flowX, out flowY);
                    // carried by the band's wind at the place (WOLKEN-KONZEPT N2), as the shaders read it
                    double windE = double.NaN, windN = 0.0;
                    float[] wind = CloudFlow.CurrentWind;
                    if (wind != null && CloudLookTuning.CarryOn) CloudFlow.Sample(wind, u, v, CloudField.BandOf(form), out windE, out windN);
                    int cloud = CloudField.Cloud(fieldLiving, form, fieldCos, fieldSin, covMap, layer.EffectiveCoverage,
                                                 Math.Max(layer.EffectiveEdgeSoftness, 1e-4f), layerAmount, u, v, layerRm[layerIndex],
                                                 (tp - b) * (layer.OuterAltitudeM - layer.InnerAltitudeM), out read, driftE, driftN, flowX, flowY,
                                                 windE, windN, CloudFieldDrift.LifeSeconds);
                    if (cloud == 0) return 0.0;
                    // a sheet: no body; the map path below at the map value the field's distance raises it to (the shaders' FieldSheetCov)
                    if (CloudField.IsSheet(form))
                    {
                        double cRim = 1.0 - layer.EffectiveCoverage - 0.5 * Math.Max(layer.EffectiveEdgeSoftness, 1e-4f) - 0.5 * Math.Abs(amount);
                        covMap = CloudField.SheetCov(read, cRim, Math.Max(covMap, 1.0));
                        sheetPath = true;
                    }
                    else
                    {
                        // The point's height in the body by the type's outline, then the body's reach (the shaders' FormHeight and FieldBody).
                        cloud = CloudField.Body(ref read, table.FormHeight(formType, (layerShare - b) / (tp - b) / read.Top), (tp - b) * (layer.OuterAltitudeM - layer.InnerAltitudeM),
                                                CloudLookTuning.CellBulgeFor(layer), CloudLookTuning.CellBandFor(layer), CloudLookTuning.CellFineFor(layer));
                        // The field carries every share of a type with a form (the closed layer too): outside every body nothing, inside one the body.
                        return cloud == 0 ? 0.0 : BodyShare(layerIndex, layer, x, y, z, table, typeValue, layerShare, b, tp, amount, ref read);
                    }
                }
            }
            if (!noiseRead || !(amount > 0.0) || !(layer.EffectiveNoiseScaleM > 0f))
            {
                // a sheet's map path is never the caller's plain threshold: the caller's map value is not raised to the full map
                if (!(lift > 0.0) && !sheetPath) return -1.0;
                double plain = LayerDensity.Shape(covMap - lift, layer.EffectiveCoverage, layer.EffectiveEdgeSoftness);
                return CloudWater.Pow(plain, layer.EffectiveWaterPowerAt(table, typeValue));
            }
            // The lattice is fixed in the world frame: the map frame's point turned back (the transpose of the rotation).
            double wx = worldToMap[0] * x + worldToMap[3] * y + worldToMap[6] * z;
            double wy = worldToMap[1] * x + worldToMap[4] * y + worldToMap[7] * z;
            double wz = worldToMap[2] * x + worldToMap[5] * y + worldToMap[8] * z;
            NoiseLayerParams prm = TypeParams(layerIndex, table, typeValue);
            double share = CloudShapeModel.Share(volumes, ref prm, wx, wy, wz, covMap - lift, layer.EffectiveCoverage, layer.EffectiveEdgeSoftness, amount, 0.0, false);
            return CloudWater.Pow(share, table == null ? layer.EffectiveWaterPower : layer.EffectiveWaterPowerAt(table, typeValue));
        }

        // The layer's noise parameters for a type value: its cumuliform preset and the type's shapeSmoothing (the mip of the shape volume and the cumuliform read), as the shader's gCumuliformPreset and gNoiseSm
        // and CloudCoverOracle take them.
        private NoiseLayerParams TypeParams(int layerIndex, LayerTypeTable table, double typeValue)
        {
            NoiseLayerParams prm = layerParams[layerIndex];
            prm.CumuliformPreset = table == null ? 0 : table.CumuliformAtTypeValue(typeValue);
            if (table != null)
            {
                prm.SmoothingScales = table.SmoothingOf(typeValue);
                prm.ShapeLod = CloudShapeModel.SmoothingLod(prm.SmoothingScales, volumes.ShapeN);
            }
            return prm;
        }

        // The share of a cloud's body at a height of the layer, as the shader's LayerExtinction takes it where the field's read says "a body": CellBody on the bulges' rank (the threshold at the
        // noise's mean, a unit edge, the full swing: the share with cov 1 - coverage), the type's lift not asked. 0 outside the type's height. The type's density profile (pf.x) is not applied,
        // as in the other branches of Share.
        private double BodyShare(int layerIndex, CloudLayerDef layer, double x, double y, double z, LayerTypeTable table, double typeValue, double layerShare, double b, double tp, double amount,
                                 ref CloudCells.CellRead read)
        {
            if (layerShare < b || layerShare > tp || !(tp > b)) return 0.0;
            double wx = worldToMap[0] * x + worldToMap[3] * y + worldToMap[6] * z;
            double wy = worldToMap[1] * x + worldToMap[4] * y + worldToMap[7] * z;
            double wz = worldToMap[2] * x + worldToMap[5] * y + worldToMap[8] * z;
            double coverage = layer.EffectiveCoverage;
            double bulge = CloudLookTuning.CellBulgeFor(layer), band = CloudLookTuning.CellBandFor(layer), gain = CloudLookTuning.CellFineFor(layer);
            // Without the shape noise the bulges are at their mean (the shaders' rank with the amount 0 is 0.5): the bare body.
            if (volumes == null)
            {
                double bare = CloudCells.CellBody(read, 0.5, 0.0, 0.0, (tp - b) * (layer.OuterAltitudeM - layer.InnerAltitudeM), bulge, band, gain);
                return bare <= 0.0 ? 0.0 : CloudWater.Pow(bare, layer.EffectiveWaterPowerAt(table, typeValue));
            }
            NoiseLayerParams prm = TypeParams(layerIndex, table, typeValue);
            bool noise = amount > 0.0 && layer.EffectiveNoiseScaleM > 0f;
            // The rank of the bulge noise: the threshold at the noise's mean, a unit edge and the FULL swing (amount 1, whatever the layer's noise amount: the shaders pass 1 where
            // the layer has noise at all), so that the share is the noise's value itself. Until master plan 47.U stage 1 the layer's own amount was passed here: right only for a
            // layer of amount 1 (the cumulus layer), wrong for the cumulonimbus layer's 0.4 (the review of the stage found it).
            double rank = CloudShapeModel.Share(volumes, ref prm, wx, wy, wz, 1.0 - coverage, coverage, 1.0, noise ? 1.0 : 0.0, 0.0, false);
            // The finer bulges are not read, as in the shadow shader (PRUEFPROTOKOLL 408): the shadow's body is the one the layer pass's light march reads.
            double s = CloudCells.CellBody(read, rank, 0.0, 0.0, (tp - b) * (layer.OuterAltitudeM - layer.InnerAltitudeM), bulge, band, gain);
            if (s <= 0.0) return 0.0;
            return CloudWater.Pow(s, layer.EffectiveWaterPowerAt(table, typeValue));
        }
    }
}
