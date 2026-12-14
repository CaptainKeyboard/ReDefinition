using System;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.B09;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.Modularity
{
    // THE STOCK BODIES' FACTS FOR THE MOD TESTS (test data only; the generator code holds no body name): the G0 census dumps
    // tests/data/census/dumps/full-facts-<body>.json (radius, sidereal day, ocean, sea-level pressure, the game's temperature table, as
    // ThermalProbe read it) and the 1-degree height dumps tests/data/recon/dumps/run1-heights-<body>.json where they exist (Kerbin, Laythe,
    // Eve, Duna). hasSolidSurface is not in the dump: Jool has no PQS in the game (no surface), every other stock body with an
    // atmosphere has one.
    internal sealed class StockBody
    {
        internal string Name;
        internal double RadiusM, SiderealDayS, SurfaceKpa, YearS, AtmosphereDepthM, GravityMs2, MolarMassKgMol;
        internal bool Solid, Ocean;
        internal SurfaceTemperatureProfile Surface;
        internal float[] Heights;

        internal TerrainRaster Raster()
        {
            return Heights == null ? null : new TerrainRaster(Name, Ocean, (float[])Heights.Clone());
        }
    }

    internal static class StockBodies
    {
        private static readonly Dictionary<string, StockBody> cache = new Dictionary<string, StockBody>();
        private static readonly object gate = new object();

        internal static readonly string[] WithAtmosphere = { "Kerbin", "Laythe", "Eve", "Duna", "Jool" };

        internal static StockBody Get(string name)
        {
            lock (gate)
            {
                StockBody b;
                if (cache.TryGetValue(name, out b)) return b;
                string root = P17I1LayoutTests.RepoRoot();
                var d = (Dictionary<string, object>)MiniJson.Parse(File.ReadAllText(Path.Combine(root, "tests", "data", "census", "dumps", "full-facts-" + name + ".json")));
                b = new StockBody
                {
                    Name = name, RadiusM = (double)d["radiusM"], SiderealDayS = (double)d["siderealDayS"], SurfaceKpa = (double)d["pressureSeaLevelKpa"],
                    Ocean = (bool)d["ocean"], Solid = name != "Jool", AtmosphereDepthM = (double)d["atmosphereDepthM"], GravityMs2 = (double)d["gMs2"],
                    MolarMassKgMol = (double)d["molarMassKgMol"],
                };
                // the orbital period from the semi-major axis around the parent is not in the dump; the year only drives seasons, and every
                // stock body has obliquity 0: one Kerbin year for all (no effect at obliquity 0)
                b.YearS = 9203544.6;
                var rows = (List<object>)d["tableByHourLatitude"];
                int hours = (int)(double)d["hours"];
                int lats = rows.Count / hours;
                ThermalSamples s = SurfaceTemperatureFill.DailyMeanLayout();
                s.Kelvin = new double[s.Phases * s.LongitudeDeg.Length * s.AltitudeM.Length * s.LatitudeDeg.Length];
                for (int h = 0; h < hours; h++)
                    for (int l = 0; l < lats; l++)
                        s.Kelvin[h * s.LatitudeDeg.Length + l] = (double)((List<object>)rows[h * lats + l])[0];
                b.Surface = SurfaceTemperatureFill.FromSamples(s);
                string hp = Path.Combine(root, "tests", "data", "recon", "dumps", "run1-heights-" + name + ".json");
                if (File.Exists(hp)) b.Heights = Heights(hp);
                cache[name] = b;
                return b;
            }
        }

        // the body's I6 generator record from its game surface temperature (Earth dynamics reference's troposphere top)
        internal static BodyWeather Weather(string name)
        {
            return BodyWeather.FromSurface(Get(name).Surface, ReDefinition.Atmospheres.Skeleton.DynamicsReferenceTable.Earth.TroposphereE);
        }

        // the 1 deg heights at the L0 texel centres (nearest cell; P11TerrainRasterTests.HomeHeights' rule)
        private static float[] Heights(string path)
        {
            var d = (Dictionary<string, object>)MiniJson.Parse(File.ReadAllText(path));
            int w = (int)(double)d["width"], h = (int)(double)d["height"];
            var list = (List<object>)d["heights_m"];
            var r = new float[L0Cube.Count];
            for (int i = 0; i < r.Length; i++)
            {
                double lat, lon;
                L0Cube.LatLon(i, out lat, out lon);
                int row = Math.Min(h - 1, (int)Math.Floor((lat + 90.0) / 180.0 * h));
                int col = Math.Min(w - 1, (int)Math.Floor((lon + 180.0) / 360.0 * w));
                r[i] = (float)(double)list[row * w + col];
            }
            return r;
        }
    }
}
