using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Atmospheres.Regime
{
    // ONE TEXEL'S DIAGNOSIS FROM THE GENERATOR'S PARTS (engine-free): the skeleton sampled at the keyframe's snapshot, the RDF arrival RH per
    // level (CPU twin or a GPU readback), the body's raster and the climatological steering as u_p (D-P19-1). Used by the P20 tests and the
    // player's amount-parity scene; the GPU keyframe pass (P20b, ReDefinitionAtmospheresRegime.compute) does the same per texel. forces: the
    // active I11 forced regimes blend the RH and w inputs (I11Force.Apply; the kernel's _RegForce twin). cells: the keyframe's packed alive
    // cell list (CellSteering.Gather; the kernel's _RegCells twin; null: no steered cells). rain: the rain breakdown (RegimeDiagnosis.RainArea).
    internal static class RegimeTexel
    {
        internal static void Diagnose(Skeleton.Skeleton sk, SkeletonSnapshot snap, double latRad, double lonRad, double rhLow, double rhMid, double rhHigh,
            SkeletonSample scratch, I1Record o, double lvBodyM, RainParts rain = null, I11Force[] forces = null,
            ReDefinition.Atmospheres.Moisture.ClimateTable climate = null, CellSteeringPack cells = null)
        {
            SkeletonBody b = sk.Body;
            sk.Sample(snap, latRad, lonRad, scratch);
            double dValue = 0.0, dWeight = 0.0, eValue = 0.0, eWeight = 0.0;
            I11Force.Blend blend = I11Force.Apply(forces, b, latRad, lonRad, snap.Ut, ref rhLow, ref rhMid, ref rhHigh, scratch,
                ref dValue, ref dWeight, ref eValue, ref eWeight);
            double ue, un;
            sk.Catalogue.Steering.AtLatitude(latRad, out ue, out un);
            var x = new RegimeInput
            {
                LatRad = latRad, LonRad = lonRad, Water = b.WaterAt(latRad, lonRad), HEffBodyM = b.HEffAt(latRad, lonRad),
                ForceBlend = blend,
                RhLow = rhLow, RhMid = rhMid, RhHigh = rhHigh, Skeleton = scratch, Sv = b.Sv, St = b.St, WFactor = b.WFactor,
                SpeedFactor = b.SpeedFactor, UpEast = ue, UpNorth = un, LvBodyM = lvBodyM, Weather = b.RequiredWeather,
                ForcedDecoupled = dValue, ForcedDecoupledWeight = dWeight, ForcedDeep = eValue, ForcedDeepWeight = eWeight, Climate = climate ?? b.Climate,
                Cells = CellSteering.Gather(cells, latRad, lonRad),
                Dsst = b.DsstAt(latRad, lonRad),
            };
            RegimeDiagnosis.Diagnose(ref x, o, rain);
        }
    }
}
