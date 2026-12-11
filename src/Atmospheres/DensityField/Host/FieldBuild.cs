using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.DensityField.Host
{
    // S0 P09 WHAT THE S0 FIELD WAS BUILT FROM (I11-S "the I1 state or (Seed, DefinitionHash, WeatherUt)"): the home body's facts the game
    // host's worker passes to the scale sheet, the game's surface temperature profile (S0FieldHost: SurfaceTemperatureFill from the game's
    // thermal curves) and the terrain raster hash. A capture carries these numbers; the weather player rebuilds the same product field from
    // them (Build: the steps of S0FieldHost's worker) and checks the definition hash against the game's. Engine-free.
    internal sealed class FieldBuildInputs
    {
        internal double RadiusM, SiderealDayS, SurfaceKpa;
        internal bool Solid, Ocean;
        internal double[] SurfaceK;
        internal ulong RasterHash;

        internal static double[] Values(SurfaceTemperatureProfile p)
        {
            var v = new double[p.Count];
            for (int i = 0; i < v.Length; i++) v[i] = p.ValueAt(i);
            return v;
        }

        // The product variant's sheet (ScaleSheet.ProductVariant, as the worker).
        internal ScaleSheet Sheet()
        {
            return ScaleSheet.ForHomeBody(RadiusM, SiderealDayS, Solid, Ocean, SurfaceKpa, ScaleSheet.ProductVariant);
        }

        internal SurfaceTemperatureProfile Surface()
        {
            return new SurfaceTemperatureProfile(SurfaceK);
        }

        internal ulong DefinitionHash()
        {
            return WeatherDefinitionPart.Compute(Sheet(), Surface(), RasterHash);
        }

        // S0 P17 THE FIELD'S VERTICAL MAP from the home body's raster (P11; null: no raster or no h_eff -> no map, the flat field): the
        // terrain transform with the stub's base offsets h_eff - ground and the stub's blend depth (FieldVerticalMap.FromTerrain,
        // StubBlendDepthM), on the field's weather-map grid about StubPlace on a sphere of the body's radius.
        internal static Terrain.FieldVerticalMap Vertical(DensityFieldSlice field, StubI1 stub, ScaleSheet sheet, TerrainRaster raster, double radiusM)
        {
            if (raster == null || raster.HEff == null) return null;
            float hb = Terrain.FieldVerticalMap.StubBlendDepthM(field.Types, stub.HEffM, sheet.Sv);
            return Terrain.FieldVerticalMap.FromTerrain(field.Map, raster.Heights, raster.HEff, raster.Ocean, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg,
                radiusM, stub.HEffM, hb);
        }

        // S0FieldHost's worker step by step: sheet, P03's stub at StubPlace, the definition hash, the product field with its tables from
        // the cache in tablesDir (null: no cache), the vertical map from the raster (P17; null: none), the STBN.
        internal FieldBuild Build(string tablesDir, TerrainRaster raster = null)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = Sheet();
            SurfaceTemperatureProfile surface = Surface();
            StubI1 stub = StubI1.Paint(sheet, surface.ColumnAt(StubPlace.LatitudeDeg));
            ulong hash = WeatherDefinitionPart.Compute(sheet, surface, RasterHash);
            string note;
            float[] ceiling;
            DensityFieldSlice field = FieldTables.BuildProduct(stub, hash, tablesDir, out ceiling, out note);
            field.Vertical = Vertical(field, stub, sheet, raster, RadiusM);
            SpatioTemporalBlueNoise noise = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
            return new FieldBuild(this, field, noise, ceiling, stub, hash, note, watch.Elapsed.TotalSeconds);
        }
    }

    // One built S0 field: the CPU field, the STBN, the dome ceiling bake, the stub, and what it was built from.
    internal sealed class FieldBuild
    {
        internal readonly FieldBuildInputs Inputs;
        internal readonly DensityFieldSlice Field;
        internal readonly SpatioTemporalBlueNoise Noise;
        internal readonly float[] Ceiling;
        internal readonly StubI1 Stub;
        internal readonly ulong DefinitionHash;
        internal readonly string TablesNote;
        internal readonly double Seconds;

        internal FieldBuild(FieldBuildInputs inputs, DensityFieldSlice field, SpatioTemporalBlueNoise noise, float[] ceiling, StubI1 stub, ulong hash,
            string note, double seconds)
        {
            Inputs = inputs;
            Field = field;
            Noise = noise;
            Ceiling = ceiling;
            Stub = stub;
            DefinitionHash = hash;
            TablesNote = note;
            Seconds = seconds;
        }

        // The stub place's frame on the build's body and the occupied region, as the host binds them.
        internal PlaceFrame Place()
        {
            return FieldHostFrame.PlaceOn(Inputs.RadiusM);
        }

        internal FieldHostFrame Core()
        {
            PlaceFrame place = Place();
            return new FieldHostFrame(place, FieldHostFrame.RegionOf(Field, place, Stub.HEffM), FieldHostFrame.ProductSettings(),
                CoverUnion.DecorrelationLengthM(Stub.Sheet));
        }
    }
}
