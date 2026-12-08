using System;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Atmospheres.FieldQuery
{
    // Variant (i) assembled for a weather state (the S0 genera Sc and Cu, own S0 parameters): tiles, genus textures, the knee table on
    // the tiles' own residual distribution, and the maps. Used by the tests and the player's T3 scene; P07's host takes the same assembly.
    internal sealed class ProceduralField
    {
        // Coarse tile period (body metres; own value): octave wavelengths 64-512 m coarse, 4-32 m fine at a 128^3 tile.
        internal const float CoarsePeriodM = 2048f;
        // Partition zone half-width in texels and the texel size (own values).
        internal const int ZoneTexels = 1;
        internal const float TexelM = 125f;
        // The knee table's residual distribution: the reference texture at lods 2 / 2 (a footprint of 4 cells of each tile).
        internal const float KneeLod = 2f;

        internal readonly TextureOctaves Octaves;
        internal readonly GenusTexture[] Genera;
        internal readonly KneeTable Knee;
        internal readonly FieldMaps Maps;
        internal readonly ProceduralQuery Query;

        private ProceduralField(TextureOctaves octaves, GenusTexture[] genera, KneeTable knee, FieldMaps maps)
        {
            Octaves = octaves;
            Genera = genera;
            Knee = knee;
            Maps = maps;
            Query = new ProceduralQuery(maps, octaves, genera, knee);
        }

        internal static GenusTexture[] S0Genera(TextureOctaves octaves, int quantileSamples)
        {
            var g = new GenusTexture[WeatherTexel.GenusCount];
            g[(int)Genus.Sc] = GenusTexture.Make(Genus.Sc, GenusKind.Sheet, octaves, 1f, 1f, 200f, quantileSamples, 0x5c0de5u);
            g[(int)Genus.Cu] = GenusTexture.Make(Genus.Cu, GenusKind.Sites, octaves, 1f, 1f, 0f, quantileSamples, 0xc0c0a5u);
            return g;
        }

        // The stub's region (StubI1: 40 x 20 km centred on the place) plus one zone of margin.
        internal static ProceduralField ForStub(StubI1 stub, int tileSize, int residualSamples, int quantileSamples, uint seed)
        {
            TextureOctaves octaves = TextureOctaves.Build(tileSize, CoarsePeriodM, seed);
            GenusTexture[] genera = S0Genera(octaves, quantileSamples);
            KneeTable knee = KneeTable.Build(KneeTable.ResidualSamples(octaves, KneeLod, KneeLod, residualSamples, seed ^ 0x6b6e6565u));
            float margin = 2f * ZoneTexels * TexelM;
            float x0 = -StubI1.PatchSideM - margin, y0 = -0.5f * StubI1.PatchSideM - margin;
            int nx = (int)((2f * StubI1.PatchSideM + 2f * margin) / TexelM);
            int ny = (int)((StubI1.PatchSideM + 2f * margin) / TexelM);
            FieldMaps maps = FieldMaps.Build(stub, stub, stub.Sheet, genera, x0, y0, TexelM, nx, ny, ZoneTexels);
            var field = new ProceduralField(octaves, genera, knee, maps);
            // D3-P05: the stub's cloud shell is its painted genera's range; ground = h_eff (sea).
            field.Query.VerticalFilterMaxM = StubShellM(stub) / ProceduralQuery.ShellVerticalCells;
            field.Query.GroundM = stub.HEffM;
            return field;
        }

        // Thickness of the stub's cloud shell: lowest base to highest top of the painted genera.
        internal static float StubShellM(StubI1 stub)
        {
            return Math.Max(stub.Cu.TopM, stub.Sc.TopM) - Math.Min(stub.Cu.BaseM, stub.Sc.BaseM);
        }
    }
}
