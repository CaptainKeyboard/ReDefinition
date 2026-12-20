using System;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE FACTS OF A BODY the generator's I6 record is resolved from (read live from the game by the host; no body name).
    internal sealed class GeneratorFacts
    {
        internal double RadiusM, SiderealDayS, SurfacePressureKpa;
        internal bool HasSolidSurface, HasOcean;
        // the game's daily-mean sea-level temperature per latitude (SurfaceTemperatureFill)
        internal SurfaceTemperatureProfile Surface;
        // the body's own s_v and width rule where its G-SV run (P1-v3 2.2) or an override node (P1 WP5) set them; NaN / null: the default
        internal double SvOverride = double.NaN;
        internal WidthRule? WidthOverride;
    }

    // I6 BODY PARAMETERS, THE GENERATOR'S PART (D-MOD-1; P1-v3 2.8 "I6(body) = Resolve(Facts(body), ReferenceTables, OverrideNode(body)?)
    // is pure; no body name in code"; P1-v3 5 I6 "references", "column"). One immutable record per body; SkeletonBody carries it to the RDF
    // and the regime diagnosis.
    //   G2: the temperature column (GeneratorColumn, A3 anchored at the game's daily-mean surface temperature per latitude).
    //   G3: the composition analogue and its table (condensable, air); the refusal of what the S0 generator cannot compute yet.
    //   G4: the body's own s_v and scale sheet (SvOf / SheetOf).
    internal sealed class BodyWeather
    {
        internal readonly DynamicsReference Dynamics;
        internal readonly CompositionAnalogue Analogue;
        internal readonly CompositionTable Composition;
        internal readonly SurfaceModel Surface;
        // the generator's column of the body (reference heights; T, p); null when refused
        internal readonly GeneratorColumn Column;
        // null: the generator runs; else why it refuses the body (the host's status row, "refused: <reason>")
        internal readonly string Refusal;
        // the body's scale sheet with its own s_v (G4); null for a record made from a surface profile or a column alone
        internal readonly ScaleSheet Sheet;

        private BodyWeather(DynamicsReference dynamics, CompositionAnalogue analogue, SurfaceModel surface, GeneratorColumn column, string refusal,
            ScaleSheet sheet = null, string gpuRefusal = null)
        {
            Sheet = sheet;
            GpuRefusal = gpuRefusal;
            Dynamics = dynamics;
            Analogue = analogue;
            Composition = CompositionTable.For(analogue);
            Surface = surface;
            Column = column;
            Refusal = refusal;
        }

        // G4: THE BODY'S s_v (I6 "scale"; P1-v3 2.2 G-SV per body). Until a body has its own G-SV result (an override), every body takes the
        // frozen home value of D9-FREEZE-1 / FS13 (2) (W-v, s_v 3.5; ScaleSheet.ProductVariant) [SRC-plan: audit G4 "default = the frozen
        // home value until run"]. This resolver is the only reader of the product variant on the generator path.
        internal static double SvOf(GeneratorFacts f)
        {
            return double.IsNaN(f.SvOverride) ? DefaultSv : f.SvOverride;
        }

        // the s_v of a body without its own G-SV result (the frozen home value). The S0 field is the home body's only; its design lengths
        // (FieldLightVolume voxel, FieldSlicePoses, FieldI1Reader's stub blend depth without terrain, S0Probe rows) read it here, so no
        // code but this resolver reads the product variant; per-body field lengths come with the planet-wide field (F3, audit G9).
        internal static double DefaultSv { get { return ScaleSheet.VerticalScale(ScaleSheet.ProductVariant); } }

        internal static WidthRule WidthOf(GeneratorFacts f)
        {
            return f.WidthOverride ?? ScaleSheet.WidthRuleOf(ScaleSheet.ProductVariant);
        }

        // the body's scale sheet from its facts and its own s_v (G4)
        internal static ScaleSheet SheetOf(GeneratorFacts f)
        {
            if (f == null) throw new ArgumentNullException("f");
            return ScaleSheet.ForBody(f.RadiusM, f.SiderealDayS, f.HasSolidSurface, f.HasOcean, f.SurfacePressureKpa, SvOf(f), WidthOf(f));
        }

        // the condensable the generator's moisture and regime read (G3)
        internal Condensable Condensable { get { return Composition.Condensable; } }

        // null: the GPU generator fits; else why the game host refuses it (D-MOD-2 2: the slot ring). The CPU chain still runs such a body
        // (SkeletonBody takes its record); the host does not start the GPU generator, no silent cut.
        internal readonly string GpuRefusal;

        // the host's status row for the generator
        internal string StatusRow
        {
            get
            {
                string r = Refusal ?? GpuRefusal;
                return r == null ? "ok" : "refused: " + r;
            }
        }

        // THE RESOLVER (pure; facts only): the dynamics reference and the composition analogue by P1-v3 2.8's rules, their tables, the
        // surface model, the column; a body whose dynamics reference or composition has no generator table yet is refused by name.
        internal static BodyWeather Resolve(GeneratorFacts f)
        {
            if (f == null) throw new ArgumentNullException("f");
            if (f.Surface == null) throw new ArgumentException("the facts carry no surface temperature profile", "f");
            DynamicsReference dyn = DynamicsReferences.For(f.HasSolidSurface, f.HasOcean, f.SurfacePressureKpa);
            CompositionAnalogue comp = CompositionAnalogues.For(f.HasSolidSurface, f.HasOcean, f.SurfacePressureKpa, CompositionAnalogues.MeanSurfaceK(f.Surface));
            SurfaceModel surface = SurfaceModels.For(f.HasSolidSurface, f.HasOcean);
            string refusal = null;
            if (!DynamicsReferenceTable.Exists(dyn)) refusal = "the " + dyn + " dynamics reference has no generator table yet (P2 WP13)";
            else refusal = CompositionTable.For(comp).Refusal;
            GeneratorColumn column = refusal == null ? GeneratorColumn.From(f.Surface, DynamicsReferenceTable.For(dyn).TroposphereE) : null;
            ScaleSheet sheet = SheetOf(f);
            // D-MOD-2 2: the GPU keyframe must fit the slot ring; no silent cut. Since G6 (reference-equivalent lattice) every body needs
            // ~498 of 544, so this guard is a backstop that no stock body reaches (D-GF-39)
            string gpu = null;
            int need = Moisture.RdfSchedule.SlotNeed(sheet.St);
            if (need >= Moisture.RdfPackLayout.SlotCount)
                gpu = "the GPU keyframe needs " + need + " snapshot slots of the ring's " + Moisture.RdfPackLayout.SlotCount
                      + " (s_t " + sheet.St.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)
                      + ")";
            return new BodyWeather(dyn, comp, surface, column, refusal, sheet, gpu);
        }

        // an Earth-dynamics, Earth-composition record from a surface profile alone (the S0 home body's players and tests; topE: the parcel
        // ceiling of the dynamics reference, reference m)
        internal static BodyWeather FromSurface(SurfaceTemperatureProfile surface, double topE)
        {
            return new BodyWeather(DynamicsReference.Earth, CompositionAnalogue.Earth, SurfaceModel.OceanAndLand, GeneratorColumn.From(surface, topE), null);
        }

        // the same with a given column (tests: a fixed column)
        internal static BodyWeather FromColumn(GeneratorColumn column)
        {
            if (column == null) throw new ArgumentNullException("column");
            return new BodyWeather(DynamicsReference.Earth, CompositionAnalogue.Earth, SurfaceModel.OceanAndLand, column, null);
        }
    }
}
