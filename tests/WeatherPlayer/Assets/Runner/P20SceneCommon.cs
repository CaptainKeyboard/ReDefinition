using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;

namespace ReDefinition.WeatherPlayer
{
    // the home raster of -terrainDir (the game's PluginData/terrain or the runner's store), derived for the sheet; null without it.
    // Kept in its own file: D-GF-38 removed P20AmountParityScene, which held it, while field-chain-parity, p20b-i1-parity, rdf-res-cost,
    // rdf-grid-gates and p22-round2 still use it (the player did not compile).
    internal static class P20SceneCommon
    {
        // D-MOD-1 G2: the generator's column is the body's A3 column from the game's daily-mean sea-level temperature per latitude. The
        // home body's profile of the G0 census dump (tests/data/census/dumps/full-facts-Kerbin.json, -90..90 every 10 deg; the same numbers
        // as ScaleSheetAndColumnTests.HomeSurfaceK), so the scenes' CPU twins and GPU read the game host's column.
        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        internal static BodyWeather HomeWeather(ScaleSheet sheet)
        {
            return BodyWeather.FromSurface(new SurfaceTemperatureProfile(HomeSurfaceK), DynamicsReferenceTable.For(sheet.Reference).TroposphereE);
        }

        internal static TerrainRaster Raster(ScaleSheet sheet)
        {
            string path = TerrainRasterCache.HomeFile(WeatherPass.Argument("-terrainDir"));
            TerrainRasterCache.Entry entry;
            string why;
            if (path == null || !TerrainRasterCache.TryLoad(path, out entry, out why) || entry.Raster == null) return null;
            entry.Raster.Derive(sheet);
            Debug.Log("WEATHERPLAYER p20: raster " + Path.GetFileName(path) + " key " + entry.Key.ToString("X16"));
            return entry.Raster;
        }
    }
}
