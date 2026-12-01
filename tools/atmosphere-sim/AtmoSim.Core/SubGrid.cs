using System;

namespace AtmoSim.Core
{
    // Maps and the local 3D window of the generator, both by point evaluation (nothing is stored in the generator).
    public static class SubGrid
    {
        // An equirectangular map (row 0 north, column 0 at longitude -180, texel centres): one Sample per texel.
        // fields are filled when not null: coverage, precipitation rate (mm/h), level01, temperature, wind speed, cell strength.
        public static void Map(WeatherGenerator g, double ut, int nx, int ny, float[] coverage, float[] precipMmH, float[] level01, float[] tempK, float[] windMs, float[] cell)
        {
            for (int j = 0; j < ny; j++)
            {
                double lat = (90.0 - (j + 0.5) * 180.0 / ny) * DMath.Pi / 180.0;
                for (int i = 0; i < nx; i++)
                {
                    double lon = (-180.0 + (i + 0.5) * 360.0 / nx) * DMath.Pi / 180.0;
                    Weather w;
                    g.Sample(lat, lon, 0.0, ut, out w);
                    int k = j * nx + i;
                    if (coverage != null) coverage[k] = (float)w.Coverage;
                    if (precipMmH != null) precipMmH[k] = (float)w.PrecipMmH;
                    if (level01 != null) level01[k] = (float)g.Level01(w.PrecipMmH);
                    if (tempK != null) tempK[k] = (float)w.TempK;
                    if (windMs != null) windMs[k] = (float)w.WindSpeed;
                    if (cell != null) cell[k] = (float)w.CellStrength;
                }
            }
        }

        // Round 4 (E43): the coverage map of one layer of clouds at a height (equirectangular as Map): the layer looked up with its own wind, thinned beneath towers (LayerCoupling.Coverage).
        // (12-01: the rows on up to four threads, as the weather maps' round (GeneratorMaps.RenderWeather, INTEGRATION B-11): a sample costs 1a + 1b's templates,
        // and the game's map worker waits on these layer maps before its next weather round; every row writes its own texels, so the bytes are the same)
        public static void LayerMap(WeatherGenerator g, double ut, int nx, int ny, double layerMidM, LayerOptions o, float[] coverage)
        {
            var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 2)) };
            System.Threading.Tasks.Parallel.For(0, ny, options, j =>
            {
                double lat = (90.0 - (j + 0.5) * 180.0 / ny) * DMath.Pi / 180.0;
                for (int i = 0; i < nx; i++)
                {
                    double lon = (-180.0 + (i + 0.5) * 360.0 / nx) * DMath.Pi / 180.0;
                    coverage[j * nx + i] = (float)LayerCoupling.Coverage(g, lat, lon, ut, layerMidM, o);
                }
            });
        }

        // Round 4 (E43): the local 3D window with the low stratiform layer carried by its own wind, growing and sinking towers, the anvil tilt and the consistency rule (LayerCoupling.Column).
        // updraft (may be null) receives the signed vertical speed of the towers.
        public static void WindowLayered(WeatherGenerator g, double centreLat, double centreLon, double ut, int nx, int ny, int nz, double dxyM, double dzM, double zBaseM, float[] density, float[] updraft, LayerOptions o)
        {
            double a = g.Body.RadiusM;
            double cosC = DMath.Cos(centreLat);
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    double east = (i - 0.5 * (nx - 1)) * dxyM, north = (j - 0.5 * (ny - 1)) * dxyM;
                    LayerCoupling.Column(g, centreLat + north / a, centreLon + east / (a * cosC), ut, zBaseM, dzM, nz, density, j * nx + i, nx * ny, updraft, o);
                }
        }

        // The local 3D window: nx x ny x nz cloud density points around a centre; spacing in metres; z from altitude zBase.
        public static void Window(WeatherGenerator g, double centreLat, double centreLon, double ut, int nx, int ny, int nz, double dxyM, double dzM, double zBaseM, float[] density)
        {
            double a = g.Body.RadiusM;
            double cosC = DMath.Cos(centreLat);
            // one point evaluation per column at the base altitude; the vertical profile of the column gives the levels
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    double east = (i - 0.5 * (nx - 1)) * dxyM, north = (j - 0.5 * (ny - 1)) * dxyM;
                    double lat = centreLat + north / a;
                    double lon = centreLon + east / (a * cosC);
                    Weather w;
                    g.Sample(lat, lon, zBaseM, ut, out w);
                    for (int k = 0; k < nz; k++) density[(k * ny + j) * nx + i] = (float)w.DensityAt(zBaseM + k * dzM);
                }
        }
    }
}
