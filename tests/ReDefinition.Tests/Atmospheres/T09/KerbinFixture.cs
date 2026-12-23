using System.Linq;
using AtmoSim.Core;
using ReDefinition.Atmospheres;
using ReDefinition.Core;
using ReDefinition.Tests.Atmospheres.C25;
using ReDefinition.Tests.Atmospheres.E41;

namespace ReDefinition.Tests.Atmospheres.T09
{
    // Kerbin's generator field as the game builds it: the shipped body rules, the stock body's facts and a seed (the game log's "body Kerbin ... seed" is 664216370).
    internal static class KerbinFixture
    {
        internal const double Day = 21549.425;

        internal static GeneratorField Field(int seed, bool stationaryCells)
        {
            BodyClimate climate;
            return Field(seed, out climate, stationaryCells);
        }

        internal static GeneratorField Field(int seed, out BodyClimate climate, bool? stationaryCells = null)
        {
            BodyClimate parsed = BodyConfigParser.Parse(E41Support.StockBodies().Single(s => s.Facts.Name == "Kerbin").Facts, E41Support.BodyNode("Kerbin"), null, 7).Climate;
            climate = new BodyClimate("Kerbin", FieldFixture.BodyIndex, 600000.0, FieldFixture.HomeYear, Day, BodyStatus.Full, seed,
                parsed.Seasons, parsed.Temperature, parsed.Precip, parsed.Covers, parsed.Ice, parsed.Generator, parsed.Clouds, parsed.Look, parsed.Sound, parsed.Wind, parsed.Gameplay,
                parsed.Aurora, parsed.LightMedium, parsed.Frost, parsed.Forecast);
            var field = new GeneratorField();
            field.Say = s => { };
            field.Maps.Synchronous = true;
            BodyParams p = FieldFixture.Params(climate, FieldFixture.HomeFacts("Kerbin"), "Kerbin");
            if (stationaryCells.HasValue) p.StationaryCells = stationaryCells.Value;
            field.SetState(FieldFixture.State(climate, p));
            return field;
        }
    }
}
