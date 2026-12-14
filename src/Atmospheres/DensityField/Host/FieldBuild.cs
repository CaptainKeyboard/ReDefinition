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

        // The body's sheet with its s_v from I6 (BodyWeather.SheetOf, as the worker; D-MOD-1 G4).
        internal ScaleSheet Sheet()
        {
            return BodyWeather.SheetOf(new GeneratorFacts
            {
                RadiusM = RadiusM, SiderealDayS = SiderealDayS, HasSolidSurface = Solid, HasOcean = Ocean, SurfacePressureKpa = SurfaceKpa,
            });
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
            Terrain.FieldVerticalMap vm = Terrain.FieldVerticalMap.FromTerrain(field.Map, raster.Heights, raster.HEff, raster.Ocean, StubPlace.LatitudeDeg,
                StubPlace.LongitudeDeg, radiusM, stub.HEffM, hb);
            // P17-CHECK C1 / F4: the lift tiles (every cell's real slab) here, on the build worker
            vm.PrepareLift(field.Types);
            return vm;
        }

        // S0 P17 (P17-CHECK C3): the home body's raster from a terrain cache folder (the game's PluginData/terrain or the runner's store),
        // h_eff derived for the sheet; null with the reason in note (the player's FieldScene binds the map from it, -terrainDir).
        internal static TerrainRaster HomeRasterFromCache(string dir, ScaleSheet sheet, out string note)
        {
            string path = TerrainRasterCache.HomeFile(dir);
            if (path == null)
            {
                note = "no home body raster in " + (dir ?? "(none)");
                return null;
            }
            TerrainRasterCache.Entry e;
            string why;
            if (!TerrainRasterCache.TryLoad(path, out e, out why) || e.Raster == null)
            {
                note = System.IO.Path.GetFileName(path) + " unreadable (" + why + ")";
                return null;
            }
            e.Raster.Derive(sheet);
            note = e.Raster.HEff == null ? e.Raster.HEffNote : "raster " + e.BodyName + " from " + System.IO.Path.GetFileName(path);
            return e.Raster.HEff == null ? null : e.Raster;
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
