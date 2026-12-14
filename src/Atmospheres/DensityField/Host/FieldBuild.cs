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

        // P03's stub at StubPlace for the sheet (the column of the surface profile at the place's latitude).
        internal StubI1 Stub(ScaleSheet sheet)
        {
            return StubI1.Paint(sheet, Surface().ColumnAt(StubPlace.LatitudeDeg));
        }

        // ---------------------------------------------------------------- the record (S0 P20 R3: the tables key of the warm-up = the game's)

        // The game host writes the inputs of its field build into its tables folder; the runner keeps the file in its store; the tables
        // warm-up builds from it, so the warm-up's definition hash and tables key are the game's (the game's surface temperatures come from
        // its own thermal code, which no test can call: the census dump's 1 mK values differ from them in one sample at +-50 deg).
        internal const string RecordFile = "field-inputs.txt";
        internal const string RecordMagic = "S0 field build inputs v1";

        // ASCII, invariant, doubles G17 (exact round trip); the definition hash for a check on reading.
        internal void Save(string path)
        {
            var w = new System.Text.StringBuilder();
            w.Append(RecordMagic).Append('\n');
            w.Append("build.body\t").Append(D(RadiusM)).Append(' ').Append(D(SiderealDayS)).Append(' ').Append(D(SurfaceKpa)).Append(' ')
                .Append(Solid ? 1 : 0).Append(' ').Append(Ocean ? 1 : 0).Append('\n');
            w.Append("build.surface_k\t");
            for (int i = 0; i < SurfaceK.Length; i++) w.Append(i > 0 ? " " : "").Append(D(SurfaceK[i]));
            w.Append('\n');
            w.Append("build.raster_hash\t").Append(RasterHash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            w.Append("build.definition_hash\t").Append(DefinitionHash().ToString("x16", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
            string tmp = path + ".tmp";
            System.IO.File.WriteAllText(tmp, w.ToString(), System.Text.Encoding.ASCII);
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            System.IO.File.Move(tmp, path);
        }

        // The record of Save, or null with the reason (no file, a wrong magic, a missing or malformed line, a definition hash that does
        // not follow from the numbers).
        internal static FieldBuildInputs TryLoad(string path, out string why)
        {
            try
            {
                if (path == null || !System.IO.File.Exists(path))
                {
                    why = "no " + RecordFile + " in " + (path == null ? "(none)" : System.IO.Path.GetDirectoryName(path));
                    return null;
                }
                string[] lines = System.IO.File.ReadAllLines(path, System.Text.Encoding.ASCII);
                if (lines.Length == 0 || lines[0] != RecordMagic)
                {
                    why = RecordFile + " has no '" + RecordMagic + "' header";
                    return null;
                }
                var map = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 1; i < lines.Length; i++)
                {
                    int tab = lines[i].IndexOf('\t');
                    if (tab > 0) map[lines[i].Substring(0, tab)] = lines[i].Substring(tab + 1);
                }
                string body, surface, raster, definition;
                if (!map.TryGetValue("build.body", out body) || !map.TryGetValue("build.surface_k", out surface) ||
                    !map.TryGetValue("build.raster_hash", out raster) || !map.TryGetValue("build.definition_hash", out definition))
                {
                    why = RecordFile + " lacks a line";
                    return null;
                }
                double[] b = Numbers(body);
                if (b.Length != 5)
                {
                    why = RecordFile + ": build.body needs 5 numbers";
                    return null;
                }
                var r = new FieldBuildInputs
                {
                    RadiusM = b[0], SiderealDayS = b[1], SurfaceKpa = b[2], Solid = b[3] != 0.0, Ocean = b[4] != 0.0,
                    SurfaceK = Numbers(surface),
                    RasterHash = ulong.Parse(raster.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture),
                };
                ulong stated = ulong.Parse(definition.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                ulong computed = r.DefinitionHash();
                if (stated != computed)
                {
                    why = RecordFile + ": its numbers give the definition hash " + computed.ToString("x16") + ", the file states " + stated.ToString("x16");
                    return null;
                }
                why = "";
                return r;
            }
            catch (Exception e)
            {
                why = RecordFile + " unreadable (" + e.GetType().Name + ": " + e.Message + ")";
                return null;
            }
        }

        private static string D(double v)
        {
            return v.ToString("G17", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static double[] Numbers(string s)
        {
            string[] w = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var v = new double[w.Length];
            for (int i = 0; i < w.Length; i++) v[i] = double.Parse(w[i], System.Globalization.CultureInfo.InvariantCulture);
            return v;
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
            StubI1 stub = Stub(sheet);
            ulong hash = DefinitionHash();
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

        // The frame core at a quality tier (FieldHostFrame.NMaxForTier: the tier's N_max).
        internal FieldHostFrame Core(int tier)
        {
            PlaceFrame place = Place();
            return new FieldHostFrame(place, FieldHostFrame.RegionOf(Field, place, Stub.HEffM), FieldHostFrame.ProductSettings(tier),
                CoverUnion.DecorrelationLengthM(Stub.Sheet));
        }
    }
}
